package com.everyonesoftware.clover.service.pairing

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.os.Build
import android.os.SystemClock
import androidx.annotation.RequiresApi
import java.io.File
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.ScheduledThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.locks.ReentrantLock
import kotlin.concurrent.withLock

internal data class LearnedPairedDevice(val pin: String, val name: String, val verified: Boolean, val introducer: String? = null)

internal interface PairedLanSurface : AutoCloseable {
    fun pair(pin: String, attempt: PairingCancellation)
}

internal class IntroducedApproval(val confirm: (PairingCancellation, PairingChallenge) -> Boolean,
    val received: (PairingCancellation, Exception?) -> Unit)

/** Stop and the final publication of staged graph/trust bytes must have one ordering. */
internal class PairedLanPublication {
    private val gate = ReentrantLock(true)
    private val open = AtomicBoolean(true)
    val isOpen get() = open.get()

    fun retire() = gate.withLock { open.compareAndSet(true, false) }

    fun commit(recheck: () -> Unit, write: () -> Unit) = gate.withLock {
        if (!isOpen) throw ConnectionRejected()
        recheck()
        write()
    }

    // Trust/store -> owner -> socket. The path callback only takes the socket gate;
    // keep scope reads outside it, then order any recorded loss against the rename.
    fun commitGraph(attempt: PairingCancellation, recheck: () -> Unit, write: () -> Unit) =
        commit(recheck) { attempt.renameWhileSocketLive(write) }
}

/** One Devices or availability-service lifetime. A graph edge alone never writes direct trust. */
@RequiresApi(29)
internal class AndroidPairedLan(context: Context, private val overview: () -> ForegroundOverview?,
    private val changed: (List<LearnedPairedDevice>) -> Unit, private val approval: IntroducedApproval) : PairedLanSurface {
    private val connectivity = context.getSystemService(ConnectivityManager::class.java)
    private val lan = AutomaticLanPath(connectivity, LanRouteExclusions(connectivity))
    private val trust = PeerTrust(context)
    private val legacy = PairingTrust(context)
    private val pairing = AndroidPairing(context)
    private val connections = ConnectionStore(context)
    private val store = PairedLanStore(File(context.noBackupFilesDir, "clover-paired-lan-v1"))
    private val publication = PairedLanPublication()
    private val wakeQueued = AtomicBoolean()
    private val cancellation = PairingCancellation()
    private val blocked = ConcurrentHashMap.newKeySet<Network>()
    private val listeners = mutableMapOf<AutomaticLanPath.Binding, OverviewListener>()
    private val verified = ConcurrentHashMap<String, Proof>()
    private val operations = ConcurrentHashMap.newKeySet<PairingCancellation>()
    private var watch: AutoCloseable? = null
    private var position = 0
    private var view: List<LearnedPairedDevice>? = null
    private val periodic = worker.scheduleWithFixedDelay(::tick, 0, 4, TimeUnit.SECONDS)

    private data class Proof(val address: InetAddress, val scope: AutomaticLanPath.Scope, val expires: Long)
    private data class State(val local: String, val direct: List<PairingEnrollment>, val statements: Map<String, PairedLanStatement>) {
        val roots = direct.mapTo(hashSetOf()) { it.peer.fingerprint }
        val firstHops = PairedLanGraph.firstHops(statements, local, roots)
        val members = firstHops.keys
        fun introduced(pin: String) = local in statements && pin in members && pin !in roots
    }

    private fun bindings() = lan.bindings().asSequence().filter { it.network !in blocked && PairedLanWire.usable(it.local) &&
        physical(it.device, it.index) }.take(4).toList()

    private fun physical(device: String, index: Int) = runCatching {
        NetworkInterface.getByName(device)?.let { it.index == index && it.isUp && !it.isLoopback &&
            !it.isVirtual && !it.isPointToPoint } == true
    }.getOrDefault(false)

    private fun scope(remote: InetAddress) = lan.select(remote)?.takeIf {
        it.network !in blocked && PairedLanWire.usable(remote) && PairedLanWire.usable(it.local) && physical(it.device, it.index)
    }

    private fun <T> withDirect(identity: DeviceIdentity, action: (List<PairingEnrollment>, String) -> T): T {
        requireOpen()
        val current = verifyIdentity(identity)
        return trust.withPairedLanRoots({ current }) { direct ->
            if (direct.size > PairedLanWire.AUTHORS || direct.any { !PairedLanWire.validPin(it.peer.fingerprint) }) {
                throw IOException("Invalid or oversized paired LAN direct-neighbor set.")
            }
            action(direct, current.hex())
        }
    }

    private fun verifyIdentity(identity: DeviceIdentity): ByteArray = DeviceIdentity.load(createIfMissing = false).fingerprint.also {
        if (!it.contentEquals(identity.fingerprint)) throw IOException("The local pairing identity changed.")
    }

    private fun state(identity: DeviceIdentity, refresh: Boolean = false): State {
        val addresses = if (refresh) bindings().map { it.local } else emptyList()
        return withDirect(identity) { direct, pin ->
            val stored = store.read(identity.certificate)
            if (refresh && (direct.isNotEmpty() || stored.isNotEmpty())) {
                val name = PeerLanPackets.displayName(listOf(Build.MANUFACTURER, Build.MODEL).filter { it.isNotBlank() }.distinct().joinToString(" "))
                store.local(identity.certificate, name, addresses, direct.mapTo(hashSetOf()) { it.peer.fingerprint }, commit = { write ->
                    publication.commit({
                        verifyIdentity(identity)
                        if (addresses.toSet() != bindings().mapTo(hashSetOf()) { it.local }) throw ConnectionRejected()
                    }, write)
                }, sign = identity::signPairedLan)
                State(pin, direct, store.read(identity.certificate))
            } else State(pin, direct, stored)
        }
    }

    private fun admit(identity: DeviceIdentity, target: String) = try {
        val current = state(identity)
        current.local in current.statements && target in current.members
    } catch (_: Exception) { false }

    private fun candidate(identity: DeviceIdentity, target: String, address: InetAddress): Boolean {
        val current = state(identity)
        return current.local in current.statements && target in current.members &&
            (target in current.roots || address in current.statements[target]?.addresses.orEmpty())
    }

    private fun accept(identity: DeviceIdentity, remote: String, bundle: List<PairedLanStatement>,
        attempt: PairingCancellation, check: () -> Unit) =
        withDirect(identity) { direct, _ ->
            check()
            store.merge(identity.certificate, direct.mapTo(hashSetOf()) { it.peer.fingerprint }, remote, bundle) { write ->
                publication.commitGraph(attempt, { verifyIdentity(identity); check() }, write)
            }
        }

    private fun outgoing(identity: DeviceIdentity, remote: String): List<PairedLanStatement> {
        val current = state(identity, refresh = true)
        if (remote !in current.members || current.local !in current.statements) throw ConnectionRejected()
        return current.statements.values.toList()
    }

    private fun requireOpen() {
        if (!publication.isOpen) throw ConnectionRejected()
    }

    private fun wake() {
        if (publication.isOpen && wakeQueued.compareAndSet(false, true)) worker.execute {
            wakeQueued.set(false)
            tick()
        }
    }

    private fun tick() {
        if (!publication.isOpen) return
        try {
            if (watch == null) watch = observeOverviewNetworks(connectivity, blocked, ::wake)
            val identity = DeviceIdentity.load(createIfMissing = false)
            val initial = state(identity, refresh = true)
            updateListeners(identity, if (initial.members.isEmpty()) emptyList() else bindings())
            render(initial)
            val direct = initial.direct.associateBy { it.peer.fingerprint }
            val targets = initial.members.sortedWith(compareBy<String> { it !in direct }.thenBy { it })
            if (targets.isEmpty()) return
            // Bound each round and rotate through the room so one slow peer cannot starve others.
            val batch = List(minOf(4, targets.size)) { targets[(position + it) % targets.size] }
            position = (position + batch.size) % targets.size
            val cohort = batch.filterTo(hashSetOf()) { it in direct }
            var scan = true
            for (pin in batch) {
                requireOpen()
                val current = state(identity)
                if (pin !in current.members) continue
                val enrollment = direct[pin]
                val previous = if (enrollment != null) savedLan(enrollment) else emptyList()
                val hints = if (enrollment != null) discover(pin, previous, scan, cohort) else emptyList()
                if (enrollment != null) scan = false
                val candidates = (hints + current.statements[pin]?.addresses.orEmpty() +
                    previous.mapNotNull { canonicalIpv4Literal(it.host) }).distinct()
                    .filter { enrollment == null || savedAddressAllowed(enrollment, it) }.take(8)
                val proof = probe(identity, pin, candidates, enrollment)
                if (enrollment == null && proof != null) verified[pin] = proof else verified.remove(pin)
                render(state(identity))
            }
        } catch (_: Exception) {
            updateListeners(null, emptyList())
            verified.clear()
            show(emptyList())
        }
    }

    private fun savedLan(enrollment: PairingEnrollment): List<SavedConnection> {
        if (enrollment.generation == null) return emptyList()
        return runCatching { connections.readOverviewRoutes(enrollment) }.getOrDefault(emptyList())
            .filter { it.mode == PairingMode.LAN }
    }

    private fun savedAddressAllowed(enrollment: PairingEnrollment, address: InetAddress) = runCatching {
        connections.overviewRouteAllowed(enrollment, checkNotNull(address.hostAddress))
    }.getOrDefault(false)

    private fun discover(pin: String, previous: List<SavedConnection>, scan: Boolean, cohort: Set<String>): List<InetAddress> = try {
        cancellation.withChild { attempt ->
            overview()?.lanRecovery?.getNow(null)?.find(pin, previous, attempt, pairedHints = true, cohort = cohort) { scan }.orEmpty()
                .mapNotNull { canonicalIpv4Literal(it.route.host) }
        }
    } catch (_: Exception) {
        // Overview and its optional hint scanner may rebind independently of this surface.
        cancellation.check()
        emptyList()
    }

    private fun render(state: State) {
        val now = SystemClock.elapsedRealtime()
        verified.entries.removeAll { (pin, proof) -> pin !in state.members || proof.expires <= now ||
            proof.address !in state.statements[pin]?.addresses.orEmpty() || scope(proof.address) != proof.scope }
        val names = state.direct.associate { it.peer.fingerprint to it.peer.name }
        show(state.members.asSequence().filterNot { it in state.roots }.mapNotNull { pin ->
            state.statements[pin]?.let { LearnedPairedDevice(pin, it.name, verified.containsKey(pin), names[state.firstHops[pin]]) }
        }.sortedWith(compareBy<LearnedPairedDevice> { it.name }.thenBy { it.pin }).toList())
    }

    private fun show(devices: List<LearnedPairedDevice>) {
        if (publication.isOpen && view != devices) {
            view = devices
            changed(devices)
        }
    }

    private fun probe(identity: DeviceIdentity, pin: String, addresses: List<InetAddress>, enrollment: PairingEnrollment?): Proof? {
        val end = SystemClock.elapsedRealtime() + PairedLanProtocol.DEADLINE
        for (remote in addresses) {
            val selected = scope(remote) ?: continue
            val remaining = end - SystemClock.elapsedRealtime()
            if (remaining <= 0 || !admit(identity, pin)) return null
            var connected = false
            try {
                return cancellation.withChild { attempt ->
                    val raw = Socket()
                    attempt.run(raw, remaining, { SocketTimeoutException() }) {
                        lan.bind(remote, raw, attempt, ConnectionVerification(), expected = selected) { source, path ->
                            fun scoped() {
                                requireOpen()
                                if (enrollment != null && !savedAddressAllowed(enrollment, remote)) throw ConnectionRejected()
                                path()
                                if (selected.network in blocked || !physical(selected.device, selected.index) ||
                                    (connected && (raw.isClosed || raw.localAddress != source || raw.inetAddress != remote))) throw ConnectionRejected()
                            }
                            raw.bind(InetSocketAddress(source, 0))
                            scoped()
                            if (!candidate(identity, pin, remote)) throw ConnectionRejected()
                            scoped()
                            raw.soTimeout = remaining.toInt()
                            raw.connect(InetSocketAddress(remote, PairedLanProtocol.PORT), minOf(1_400L, remaining).toInt())
                            connected = true
                            PairedLanProtocol.client(raw, identity.keyManager(), identity.certificate, pin, { admit(identity, it) },
                                ::scoped, { outgoing(identity, pin) }, { author, bundle ->
                                    accept(identity, author, bundle, attempt, ::scoped)
                                })
                            if (!candidate(identity, pin, remote)) throw ConnectionRejected()
                            scoped()
                            Proof(remote, selected, SystemClock.elapsedRealtime() + 60_000)
                        }
                    }
                }
            } catch (_: Exception) {
                cancellation.check()
                // No fallback once TCP connected and authentication/application checks began.
                if (connected) return null
            }
        }
        return null
    }

    override fun pair(pin: String, attempt: PairingCancellation) = withOperation(attempt) {
        val identity = DeviceIdentity.load(createIfMissing = false)
        val proof = verified[pin]?.takeIf { it.expires > SystemClock.elapsedRealtime() } ?: throw ConnectionRejected()
        val remote = proof.address
        val selected = proof.scope
        val raw = Socket(java.net.Proxy.NO_PROXY)
        attempt.run(raw, PairedLanProtocol.APPROVAL_MS + PairedLanProtocol.DEADLINE + 1_400, { SocketTimeoutException() }) {
            lan.bind(remote, raw, attempt, ConnectionVerification(), expected = selected) { source, path ->
                fun scoped() {
                    requireOpen()
                    attempt.checkPublicationPath()
                    path()
                    if (scope(remote) != selected || raw.isClosed || raw.localAddress != source ||
                        (raw.isConnected && raw.inetAddress != remote)) throw ConnectionRejected()
                }
                raw.bind(InetSocketAddress(source, 0))
                fun freshProof(): Boolean = verified[pin]?.let { latest ->
                    latest.address == remote && latest.scope == selected && latest.expires > SystemClock.elapsedRealtime()
                } == true
                val control = enrollment(identity, pin, remote, attempt, ::scoped, freshProof = ::freshProof)
                if (!control.admits(pin)) throw ConnectionRejected()
                scoped()
                if (!freshProof()) throw ConnectionRejected()
                raw.soTimeout = PairedLanProtocol.DEADLINE.toInt()
                raw.connect(InetSocketAddress(remote, PairedLanProtocol.PORT), 1_400)
                PairedLanProtocol.introduce(raw, identity.keyManager(), identity.certificate, pin, attempt, ::scoped, control)
            }
        }
    }

    private fun <T> withOperation(attempt: PairingCancellation, operate: () -> T): T = pairing.withPairingAdmission {
        operations.add(attempt)
        try {
            requireOpen()
            attempt.check()
            operate()
        } finally {
            operations.remove(attempt)
            wake()
        }
    }

    private fun enrollment(identity: DeviceIdentity, pin: String, remote: InetAddress, attempt: PairingCancellation,
        scoped: () -> Unit, freshProof: (() -> Boolean)? = null, onPrompt: () -> Unit = {}): IntroducedEnrollment {
        fun authorized(state: State) = state.introduced(pin) &&
            (freshProof == null || (remote in state.statements[pin]?.addresses.orEmpty() && freshProof()))
        val name = PeerLanPackets.displayName(listOf(Build.MANUFACTURER, Build.MODEL).filter { it.isNotBlank() }.distinct().joinToString(" "))
        fun stillIntroduced() = authorized(state(identity)) && legacy.read { identity }?.peer?.fingerprint != pin
        val watching = AtomicBoolean(true)
        val authorizationWatch = java.util.concurrent.atomic.AtomicReference<java.util.concurrent.ScheduledFuture<*>?>()
        fun endWatch() {
            watching.set(false)
            authorizationWatch.getAndSet(null)?.cancel(false)
        }
        return IntroducedEnrollment(name, { candidate -> candidate == pin && stillIntroduced() }, { challenge ->
            scoped()
            if (!stillIntroduced()) throw ConnectionRejected()
            onPrompt()
            // The user may never open the notification. Retire a revoked approval while it is
            // waiting, independently of the paired-LAN round (which may be busy in another dial).
            val watch = approvalWatch.scheduleWithFixedDelay({
                if (!runCatching { scoped(); stillIntroduced() }.getOrDefault(false) && watching.compareAndSet(true, false)) {
                    attempt.cancel()
                }
            }, 500, 500, TimeUnit.MILLISECONDS)
            authorizationWatch.set(watch)
            if (!watching.get()) endWatch()
            approval.confirm(attempt, challenge)
        }, { peer ->
            endWatch() // The durable write below rechecks under the trust gate, before the local edge changes.
            withDirect(identity) { direct, local ->
                if (peer.fingerprint != pin || !authorized(State(local, direct, store.read(identity.certificate)))) throw ConnectionRejected()
                val legacyPeer = legacy.read { identity }?.peer
                scoped()
                // The trust gate excludes concurrent root and statement changes. The final scope
                // callback runs after staging and just before the durable trust file is replaced.
                trust.save(identity.fingerprint, peer, legacyPeer, commit = { write ->
                    publication.commit({
                        verifyIdentity(identity)
                        scoped()
                        if (freshProof?.invoke() == false) throw ConnectionRejected()
                        // Cancellation wins before the final publication boundary; later loss is uncertain.
                        attempt.publish {}
                    }, write)
                })
            }
        }, ::endWatch)
    }

    private fun updateListeners(identity: DeviceIdentity?, current: List<AutomaticLanPath.Binding>) {
        listeners.entries.removeAll { (binding, listener) ->
            (binding !in current || listener.finished.isDone).also { if (it) listener.close() }
        }
        if (identity == null || !publication.isOpen) return
        for (binding in current.filterNot { it in listeners }) {
            fun ready() = publication.isOpen && binding.network !in blocked && binding in bindings()
            fun source(remote: InetAddress) = scope(remote)?.takeIf(binding::matches)
            val listener = ScopedRouteListener.openPairedLan(binding.local, binding.device, { source(it) != null }, ::ready) { socket, answer ->
                val attempt = PairingCancellation()
                val prompted = AtomicBoolean()
                try {
                    val remote = socket.inetAddress
                    val original = source(remote) ?: throw ConnectionRejected()
                    attempt.run(socket, PairedLanProtocol.APPROVAL_MS + PairedLanProtocol.DEADLINE, { SocketTimeoutException() }) {
                        lan.monitorIngress(original, remote) { attempt.networkLost(ConnectionRejected()) }.use {
                            fun scoped() {
                                attempt.checkPublicationPath()
                                if (!ready() || source(remote) != original || socket.isClosed || socket.localAddress != binding.local) {
                                    throw ConnectionRejected()
                                }
                            }
                            socket.soTimeout = PairedLanProtocol.DEADLINE.toInt()
                            PairedLanProtocol.server(socket, identity.keyManager(serveChecks = true), identity.certificate,
                                { admit(identity, it) }, ::scoped, accept = { author, bundle, reply ->
                                accept(identity, author, bundle, attempt, ::scoped)
                                val response = outgoing(identity, author)
                                answer { scoped(); reply(response) }
                            }, attempt = attempt, introduced = { pin, exchange ->
                                withOperation(attempt) {
                                    exchange(enrollment(identity, pin, remote, attempt, ::scoped, onPrompt = { prompted.set(true) }))
                                }
                            })
                        }
                    }
                    attempt.cancel() // An approval callback posted just before EOF may not have run yet.
                    if (attempt.confirmedEnrollment) approval.received(attempt, null)
                } catch (failure: Exception) {
                    attempt.cancel()
                    if (prompted.get() || failure is PairingUncertain) approval.received(attempt, failure)
                    // Rejection is per connection, not listener ownership.
                    throw IOException("Paired LAN request did not complete.", failure)
                }
            }
            if (listener != null) listeners[binding] = listener
        }
    }

    override fun close() {
        if (!publication.retire()) return
        periodic.cancel(false)
        cancellation.cancel()
        operations.forEach { it.cancel() }
        worker.execute {
            watch?.close()
            watch = null
            updateListeners(null, emptyList())
            verified.clear()
        }
    }

    private companion object {
        val worker = ScheduledThreadPoolExecutor(1) { Thread(it, "clover-paired-lan").apply { isDaemon = true } }
            .apply { removeOnCancelPolicy = true }
        val approvalWatch = ScheduledThreadPoolExecutor(1) { Thread(it, "clover-introduced-authorization").apply { isDaemon = true } }
            .apply { removeOnCancelPolicy = true }
    }
}
