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

internal data class LearnedPairedDevice(val pin: String, val name: String, val verified: Boolean)

/** One foreground Devices lifetime. Transitive pins never enter the pairing or saved-route stores. */
@RequiresApi(29)
internal class AndroidPairedLan(context: Context, private val overview: () -> ForegroundOverview?,
    private val changed: (List<LearnedPairedDevice>) -> Unit) : AutoCloseable {
    private val connectivity = context.getSystemService(ConnectivityManager::class.java)
    private val lan = AutomaticLanPath(connectivity, PairingVpn(connectivity))
    private val trust = PeerTrust(context)
    private val connections = ConnectionStore(context)
    private val store = PairedLanStore(File(context.noBackupFilesDir, "clover-paired-lan-v1"))
    private val open = AtomicBoolean(true)
    private val wakeQueued = AtomicBoolean()
    private val cancellation = PairingCancellation()
    private val blocked = ConcurrentHashMap.newKeySet<Network>()
    private val listeners = mutableMapOf<AutomaticLanPath.Binding, OverviewListener>()
    private val verified = mutableMapOf<String, Proof>()
    private var watch: AutoCloseable? = null
    private var position = 0
    private var view: List<LearnedPairedDevice>? = null
    private val periodic = worker.scheduleWithFixedDelay(::tick, 0, 4, TimeUnit.SECONDS)

    private data class Proof(val address: InetAddress, val scope: AutomaticLanPath.Scope, val expires: Long)
    private data class State(val local: String, val direct: List<PairingEnrollment>, val statements: Map<String, PairedLanStatement>) {
        val roots = direct.mapTo(hashSetOf()) { it.peer.fingerprint }
        val members = PairedLanGraph.members(statements, local, roots)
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
        val current = DeviceIdentity.load(createIfMissing = false).fingerprint
        if (!current.contentEquals(identity.fingerprint)) throw IOException("The local pairing identity changed.")
        return trust.withPairedLanRoots({ current }) { direct ->
            if (direct.size > PairedLanWire.AUTHORS || direct.any { !PairedLanWire.validPin(it.peer.fingerprint) }) {
                throw IOException("Invalid or oversized paired LAN direct-neighbor set.")
            }
            action(direct, current.hex())
        }
    }

    private fun state(identity: DeviceIdentity, refresh: Boolean = false): State {
        val addresses = if (refresh) bindings().map { it.local } else emptyList()
        return withDirect(identity) { direct, pin ->
            val stored = store.read(identity.certificate)
            if (refresh && (direct.isNotEmpty() || stored.isNotEmpty())) {
                val name = PeerLanPackets.displayName(listOf(Build.MANUFACTURER, Build.MODEL).filter { it.isNotBlank() }.distinct().joinToString(" "))
                store.local(identity.certificate, name, addresses, direct.mapTo(hashSetOf()) { it.peer.fingerprint }, identity::signPairedLan)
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

    private fun accept(identity: DeviceIdentity, remote: String, bundle: List<PairedLanStatement>, check: () -> Unit) =
        withDirect(identity) { direct, _ ->
            check()
            store.merge(identity.certificate, direct.mapTo(hashSetOf()) { it.peer.fingerprint }, remote, bundle) { write ->
                check()
                write()
            }
        }

    private fun outgoing(identity: DeviceIdentity, remote: String): List<PairedLanStatement> {
        val current = state(identity, refresh = true)
        if (remote !in current.members || current.local !in current.statements) throw ConnectionRejected()
        return current.statements.values.toList()
    }

    private fun requireOpen() {
        if (!open.get()) throw ConnectionRejected()
    }

    private fun wake() {
        if (open.get() && wakeQueued.compareAndSet(false, true)) worker.execute {
            wakeQueued.set(false)
            tick()
        }
    }

    private fun tick() {
        if (!open.get()) return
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
            var scan = true
            for (pin in batch) {
                requireOpen()
                val current = state(identity)
                if (pin !in current.members) continue
                val enrollment = direct[pin]
                val previous = if (enrollment != null) savedLan(enrollment) else emptyList()
                val hints = if (enrollment != null) discover(pin, previous, scan) else emptyList()
                if (enrollment != null) scan = false
                val candidates = (hints + current.statements[pin]?.addresses.orEmpty() +
                    previous.mapNotNull { canonicalIpv4Literal(it.host) }).distinct().take(8)
                val proof = probe(identity, pin, candidates)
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
        return (runCatching { connections.readRecovery(enrollment) }.getOrDefault(emptyList()) +
            runCatching { connections.readPeer(enrollment) }.getOrDefault(emptyList()))
            .filter { it.mode == PairingMode.LAN }
    }

    private fun discover(pin: String, previous: List<SavedConnection>, scan: Boolean): List<InetAddress> = try {
        cancellation.withChild { attempt ->
            overview()?.lanRecovery?.getNow(null)?.find(pin, previous, attempt, pairedHints = true) { scan }.orEmpty()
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
        show(state.members.asSequence().filterNot { it in state.roots }.mapNotNull { pin ->
            state.statements[pin]?.let { LearnedPairedDevice(pin, it.name, pin in verified) }
        }.sortedWith(compareBy<LearnedPairedDevice> { it.name }.thenBy { it.pin }).toList())
    }

    private fun show(devices: List<LearnedPairedDevice>) {
        if (open.get() && view != devices) {
            view = devices
            changed(devices)
        }
    }

    private fun probe(identity: DeviceIdentity, pin: String, addresses: List<InetAddress>): Proof? {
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
                                ::scoped, { outgoing(identity, pin) }, { author, bundle -> accept(identity, author, bundle, ::scoped) })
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

    private fun updateListeners(identity: DeviceIdentity?, current: List<AutomaticLanPath.Binding>) {
        listeners.entries.removeAll { (binding, listener) ->
            (binding !in current || listener.finished.isDone).also { if (it) listener.close() }
        }
        if (identity == null || !open.get()) return
        for (binding in current.filterNot { it in listeners }) {
            fun ready() = open.get() && binding.network !in blocked && binding in bindings()
            fun source(remote: InetAddress) = scope(remote)?.takeIf(binding::matches)
            val listener = ScopedRouteListener.openPairedLan(binding.local, binding.device, { source(it) != null }, ::ready) { socket, answer ->
                try {
                    val remote = socket.inetAddress
                    val original = source(remote) ?: throw ConnectionRejected()
                    val attempt = PairingCancellation()
                    attempt.run(socket, PairedLanProtocol.DEADLINE, { SocketTimeoutException() }) {
                        lan.monitorIngress(original, remote) { attempt.networkLost(ConnectionRejected()) }.use {
                            fun scoped() {
                                attempt.check()
                                if (!ready() || source(remote) != original || socket.isClosed || socket.localAddress != binding.local) {
                                    throw ConnectionRejected()
                                }
                            }
                            socket.soTimeout = PairedLanProtocol.DEADLINE.toInt()
                            PairedLanProtocol.server(socket, identity.keyManager(serveChecks = true), identity.certificate,
                                { admit(identity, it) }, ::scoped, accept = { author, bundle, reply ->
                                accept(identity, author, bundle, ::scoped)
                                val response = outgoing(identity, author)
                                answer { scoped(); reply(response) }
                            })
                        }
                    }
                } catch (failure: Exception) {
                    // Rejection is per connection, not listener ownership.
                    throw IOException("Paired LAN request did not complete.", failure)
                }
            }
            if (listener != null) listeners[binding] = listener
        }
    }

    override fun close() {
        if (!open.compareAndSet(true, false)) return
        periodic.cancel(false)
        cancellation.cancel()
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
    }
}
