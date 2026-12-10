package com.everyonesoftware.clover.service.pairing

import androidx.annotation.RequiresApi
import java.net.InetAddress
import java.util.concurrent.CompletableFuture
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ScheduledThreadPoolExecutor
import java.util.concurrent.TimeUnit

internal enum class MeshOutgoing { UNKNOWN, CHECKING, VERIFIED, UNAVAILABLE }
internal data class MeshRow(val pin: String, val name: String, val local: Boolean, val admin: Boolean,
    val outgoing: MeshOutgoing, val inbound: Boolean)
internal data class MeshView(val loading: Boolean = true, val unavailable: Boolean = false, val revision: Long? = null,
    val listening: Boolean = false, val rows: List<MeshRow> = emptyList(), val joinChoices: List<PairingEnrollment> = emptyList())
internal enum class MeshJoinResult { JOINED, ROUTE_NEEDED, NOT_ADMITTED, ADMIN_PAIRING_MISSING, UNAVAILABLE, AUTHENTICATION, CONFIRMATION, STATE_ERROR }

internal interface LanMeshBackend {
    fun watch(changed: () -> Unit): AutoCloseable
    fun localPin(): String
    fun read(): LanMeshRoster?
    fun leave()
    fun joinChoices(): List<PairingEnrollment>
    fun join(selected: PairingEnrollment, cancellation: PairingCancellation, recheck: () -> Unit,
        publish: (() -> Unit) -> Unit): MeshJoinPublication
    fun check(sent: LanMeshRoster, target: String, cancellation: PairingCancellation, recheck: () -> Unit,
        publish: (() -> Unit) -> Unit): LanMeshRoster
    fun listen(roster: LanMeshRoster, live: () -> Boolean, publish: (() -> Unit) -> Unit,
        observed: (LanMeshRoster, String) -> Unit): OverviewListener?
}

private val meshCleanup = Executors.newSingleThreadExecutor { work ->
    Thread(work, "clover-lan-mesh-close").apply { isDaemon = true }
}

/** All foreground owners of the process's single durable mesh. */
@RequiresApi(29)
internal object LanMeshSessions {
    private val gate = Any()
    // Include sessions closed by a prior Activity until their workers and listeners really finish.
    private val sessions = mutableSetOf<LanMeshSession>()
    @Volatile var leaving: CompletableFuture<Boolean>? = null
        private set

    fun start(create: () -> LanMeshBackend, changed: () -> Unit): LanMeshSession? = synchronized(gate) {
        if (leaving != null) return null
        LanMeshSession(create(), changed).also { session ->
            sessions.add(session)
            session.retired.whenComplete { _, _ -> synchronized(gate) { sessions.remove(session) } }
        }
    }

    fun leave(session: LanMeshSession): CompletableFuture<Boolean> = synchronized(gate) {
        leaving?.let { return it }
        if (session !in sessions || !session.isOpen) return CompletableFuture.completedFuture(false)
        val result = CompletableFuture<Boolean>()
        leaving = result
        val retiring = sessions.toList()
        retiring.forEach { it.close() }
        CompletableFuture.allOf(*retiring.map { it.retired }.toTypedArray()).whenCompleteAsync({ _, failure ->
            val cleared = failure == null && runCatching { session.clearLocalRoster() }.isSuccess
            synchronized(gate) { leaving = null }
            result.complete(cleared)
        }, meshCleanup)
        result
    }
}

/** One foreground lifetime. Serialized outgoing work and an independent bounded native listener. */
@RequiresApi(29)
internal class LanMeshSession(private val mesh: LanMeshBackend, private val changed: () -> Unit) : AutoCloseable {
    private val worker = ScheduledThreadPoolExecutor(1) { Thread(it, "clover-lan-mesh").apply { isDaemon = true } }.apply {
        setExecuteExistingDelayedTasksAfterShutdownPolicy(false)
        setContinueExistingPeriodicTasksAfterShutdownPolicy(false)
    }
    private val gate = Any()
    private var open = true
    val isOpen get() = synchronized(gate) { open }
    val retired = CompletableFuture<Unit>()
    private var scope = 0L
    private var watcher: AutoCloseable? = null
    private var listener: OverviewListener? = null
    private var listenerAt: InetAddress? = null
    private var localPin: String? = null
    private var roster: LanMeshRoster? = null
    private var joinChoices = emptyList<PairingEnrollment>()
    private var active: PairingCancellation? = null
    private var userJob = false
    private var repairing = false
    private var syncIndex = 0
    private val outgoing = mutableMapOf<String, MeshOutgoing>()
    private val verified = mutableSetOf<String>()
    private val inbound = mutableSetOf<String>()
    @Volatile var view = MeshView()
        private set

    init {
        worker.execute {
            val subscription = runCatching { mesh.watch(::networkChanged) }.getOrNull()
            val ok = synchronized(gate) {
                if (open) watcher = subscription
                open && subscription != null
            }
            if (!ok) {
                subscription?.close()
                synchronized(gate) { if (open) update(unavailable = true) }
            } else refresh()
        }
        worker.scheduleWithFixedDelay(::periodic, 5, 5, TimeUnit.SECONDS)
    }

    private fun submit(work: () -> Unit) {
        try { worker.execute(work) } catch (_: RejectedExecutionException) { /* Closed by the UI. */ }
    }

    fun join(selected: PairingEnrollment, complete: (MeshJoinResult) -> Unit): Boolean = enqueueUser { epoch ->
        val result = try {
            val joined = attempt(epoch) { cancel ->
                mesh.join(selected, cancel, { check(epoch) }, { write -> publish(epoch, write) })
            }
            synchronized(gate) {
                if (current(epoch)) {
                    adopt(joined.roster, joined.localPin)
                    if (joined.pathVerified) {
                        outgoing[joined.roster.adminPin] = MeshOutgoing.VERIFIED
                        verified.add(joined.roster.adminPin)
                    }
                    update()
                }
            }
            MeshJoinResult.JOINED
        } catch (_: MeshRouteNeeded) { MeshJoinResult.ROUTE_NEEDED }
        catch (_: MeshNotAdmitted) { MeshJoinResult.NOT_ADMITTED }
        catch (_: MeshAdminPairingMissing) { MeshJoinResult.ADMIN_PAIRING_MISSING }
        catch (_: MeshUnavailable) { MeshJoinResult.UNAVAILABLE }
        catch (_: MeshAuthenticationFailed) { MeshJoinResult.AUTHENTICATION }
        catch (_: MeshConfirmationRejected) { MeshJoinResult.CONFIRMATION }
        catch (_: Exception) { MeshJoinResult.STATE_ERROR }
        complete(result)
    }

    fun checkPeer(pin: String): Boolean = enqueueUser { epoch -> checkPeer(epoch, pin, manual = true) }

    private fun enqueueUser(work: (Long) -> Unit): Boolean {
        val epoch = synchronized(gate) {
            if (!open || watcher == null || userJob) return false
            userJob = true
            scope.also { active?.cancel() } // Explicit work takes precedence over a periodic probe.
        }
        submit {
            try { work(epoch) }
            finally {
                synchronized(gate) { userJob = false }
                refresh()
            }
        }
        return true
    }

    private fun current(epoch: Long) = open && scope == epoch
    private fun check(epoch: Long) = synchronized(gate) { if (!current(epoch)) throw MeshUnavailable() }
    private fun publish(epoch: Long, write: () -> Unit) = synchronized(gate) {
        if (!current(epoch)) throw MeshUnavailable()
        write()
    }

    private fun <T> attempt(epoch: Long, action: (PairingCancellation) -> T): T {
        val cancellation = PairingCancellation()
        synchronized(gate) {
            if (!current(epoch)) throw MeshUnavailable()
            active = cancellation
        }
        return try { action(cancellation) }
        finally { synchronized(gate) { if (active === cancellation) active = null } }
    }

    private fun periodic() {
        refresh()
        val target = synchronized(gate) {
            val current = roster ?: return
            if (!open || watcher == null || userJob) return
            val pins = (listOf(current.adminPin) + verified).distinct().filter { it != localPin && it in current.members }
            if (pins.isEmpty()) return
            val index = syncIndex % pins.size
            val pin = pins[index]
            syncIndex = (index + 1) % pins.size
            scope to pin
        }
        checkPeer(target.first, target.second, manual = false)
    }

    private fun checkPeer(epoch: Long, pin: String, manual: Boolean) {
        val selected = synchronized(gate) {
            val sent = roster ?: return
            if (!current(epoch) || pin == localPin || pin !in sent.members || (!manual && userJob)) return
            if (manual) { outgoing[pin] = MeshOutgoing.CHECKING; update() }
            sent
        }
        // Re-read durable authorization immediately before egress; the UI snapshot is only a choice.
        val stable = runCatching { mesh.read() }.getOrNull()
        val confirmed = if (stable == null || selected.network != stable.network || pin !in stable.members) null
        else runCatching {
            attempt(epoch) { cancel -> mesh.check(stable, pin, cancel, { check(epoch) }, { write -> publish(epoch, write) }) }
        }.getOrNull()
        synchronized(gate) {
            if (!current(epoch)) return
            if (confirmed != null) {
                adopt(confirmed, checkNotNull(localPin))
            }
            if (roster?.members?.containsKey(pin) != true) { update(); return }
            val own = localPin
            val sameEndpoint = confirmed != null && stable != null && own != null &&
                stable.members[pin]?.address == roster?.members?.get(pin)?.address &&
                stable.members[own]?.address == roster?.members?.get(own)?.address
            if (sameEndpoint) verified.add(pin)
            outgoing[pin] = when {
                confirmed == null -> MeshOutgoing.UNAVAILABLE
                sameEndpoint -> MeshOutgoing.VERIFIED
                else -> MeshOutgoing.UNKNOWN
            }
            update()
        }
    }

    private fun refresh() {
        val epoch = synchronized(gate) { if (!open || watcher == null) return else scope }
        val current = try { mesh.read()?.let { it to mesh.localPin() } }
        catch (_: Exception) {
            synchronized(gate) {
                if (current(epoch)) { roster = null; joinChoices = emptyList(); clearEvidence(); detachListener(); update(unavailable = true) }
            }
            return
        }
        val choices = if (current == null) runCatching { mesh.joinChoices() }.getOrDefault(emptyList()) else emptyList()
        val address = synchronized(gate) {
            if (!current(epoch)) return
            joinChoices = choices
            if (current != null) adopt(current.first, current.second)
            else { roster = null; localPin = null; clearEvidence() }
            val target = localPin?.let { roster?.members?.get(it)?.address }
            if (listenerAt != target || listener?.finished?.isDone == true) detachListener()
            update(unavailable = false)
            if (listener != null || current == null) return
            target ?: return
        }
        val started = runCatching {
            mesh.listen(current!!.first, { synchronized(gate) { current(epoch) } }, { write -> publish(epoch, write) }) { durable, pin ->
                synchronized(gate) {
                    if (current(epoch)) {
                        adopt(durable, current.second)
                        if (roster?.members?.containsKey(pin) == true) inbound.add(pin)
                        update()
                    }
                }
            }
        }.getOrNull() ?: return
        val adopted = synchronized(gate) {
            if (!current(epoch)) false else {
                listener = started
                listenerAt = address
                started.finished.whenComplete { _, _ -> synchronized(gate) {
                    if (open && listener === started) { listener = null; listenerAt = null; inbound.clear(); update() }
                } }
                update()
                true
            }
        }
        // Await on this worker so its termination also accounts for an unadopted, late bind.
        if (!adopted) closeListener(started)
    }

    private fun adopt(current: LanMeshRoster, pin: String) {
        val previous = roster
        if (previous != null && previous.network == current.network && previous.revision > current.revision) return
        if (previous?.members?.get(pin)?.address != current.members[pin]?.address) clearEvidence()
        val unchanged = current.members.keys.filter { previous?.members?.get(it)?.address == current.members[it]?.address }.toSet()
        outgoing.keys.retainAll(unchanged)
        inbound.retainAll(unchanged)
        verified.retainAll(unchanged)
        if (roster?.members?.size != current.members.size) syncIndex = 0
        roster = current
        localPin = pin
    }

    private fun clearEvidence() { outgoing.clear(); verified.clear(); inbound.clear(); syncIndex = 0 }

    private fun networkChanged() {
        synchronized(gate) {
            if (!open) return
            scope++
            active?.cancel()
            detachListener()
            clearEvidence()
            update()
            if (repairing) return
            repairing = true
            try { worker.schedule({ synchronized(gate) { repairing = false }; refresh() }, 180, TimeUnit.MILLISECONDS) }
            catch (_: RejectedExecutionException) { }
        }
    }

    private fun detachListener() {
        listener?.let { detached -> meshCleanup.execute { closeListener(detached) } }
        listener = null
        listenerAt = null
    }

    private fun update(unavailable: Boolean = view.unavailable) {
        val current = roster
        val next = MeshView(loading = false, unavailable = unavailable, revision = current?.revision,
            listening = listener != null, rows = current?.members?.map { (pin, member) ->
                MeshRow(pin, member.name, pin == localPin, pin == current.adminPin,
                    outgoing[pin] ?: MeshOutgoing.UNKNOWN, pin in inbound)
            }.orEmpty(), joinChoices = if (current == null && !unavailable) joinChoices else emptyList())
        if (next != view) { view = next; changed() }
    }

    override fun close() {
        val subscription = synchronized(gate) {
            if (!open) return
            open = false
            active?.cancel()
            detachListener()
            clearEvidence()
            watcher.also { watcher = null }
        }
        worker.shutdownNow()
        meshCleanup.execute {
            runCatching { subscription?.close() }
            // Detached listeners were queued ahead of this task, but the worker may still be
            // shutting down a listener that started after close took the publication gate.
            worker.awaitTermination(Long.MAX_VALUE, TimeUnit.NANOSECONDS)
            retired.complete(Unit)
        }
        changed()
    }

    fun clearLocalRoster() = mesh.leave()

    private fun closeListener(endpoint: OverviewListener) {
        runCatching { endpoint.close() }
        // close() is only a request when the native listener's serve thread won the close CAS.
        endpoint.finished.join()
    }
}
