package com.everyonesoftware.clover.service.pairing

import android.os.ParcelFileDescriptor
import android.os.SystemClock
import android.net.Network
import android.system.OsConstants.EACCES
import android.system.OsConstants.EPERM
import androidx.annotation.RequiresApi
import com.everyonesoftware.clover.service.DescriptorIo
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.nio.ByteBuffer
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.SynchronousQueue
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit

/** Shared interface binding for enrollment and recovery datagrams (not usable for TCP). */
internal fun scopedUdpIngress(fd: Int, device: String, index: Int, allowFilter: Boolean): Pair<Int, Int?> {
    val status = DescriptorIo.bindIngressInterface(fd, device)
    val filter = if (allowFilter && (status == EPERM || status == EACCES)) DescriptorIo.filterUdpIngressInterface(fd, index) else null
    return status to filter
}

internal object RecoveryPackets {
    const val PORT = 48557
    private val version = PeerLanPackets.Version.CAPABILITY
    private const val PAIRED_HINT = "Clover paired LAN"
    fun query() = PeerLanPackets.Query(UUID.randomUUID(), version)
    fun answer(bytes: ByteArray, pin: String): ByteArray? = PeerLanPackets.readQuery(bytes)
        ?.takeIf { it.version == version }?.let { PeerLanPackets.answer(it, "Clover", pin, true) }
    fun pairedAnswer(bytes: ByteArray, pin: String): ByteArray? = PeerLanPackets.readQuery(bytes)
        ?.takeIf { it.version == version }?.let { PeerLanPackets.answer(it, PAIRED_HINT, pin, true) }
    fun hint(bytes: ByteArray, query: PeerLanPackets.Query, allowed: (String) -> Boolean): String? =
        PeerLanPackets.readReply(bytes, mapOf(version to query))?.takeIf {
            it.name == "Clover" && it.acceptsIncomingPairing == true && allowed(it.fingerprint)
        }?.fingerprint
    fun pairedHint(bytes: ByteArray, query: PeerLanPackets.Query, allowed: (String) -> Boolean): String? =
        PeerLanPackets.readReply(bytes, mapOf(version to query))?.takeIf {
            it.name == PAIRED_HINT && it.acceptsIncomingPairing == true && allowed(it.fingerprint)
        }?.fingerprint
}

/** Reserve independent hint slots for every peer and protocol in this bounded scan cohort. */
internal class RecoveryHintBatch<T>(private val cohort: Set<String>, private val allowed: (String) -> Boolean) {
    data class Hint<T>(val pin: String, val endpoint: T, val pairedOnly: Boolean)
    private val found = linkedSetOf<Hint<T>>()
    val isFull: Boolean get() = found.size == cohort.size * 2 * RECOVERY_HINTS_PER_PEER
    val hints: List<Hint<T>> get() = found.toList()

    fun accept(payload: ByteArray, query: PeerLanPackets.Query, scopedEndpoint: () -> T?) {
        fun eligible(pin: String) = pin in cohort && allowed(pin)
        val recovery = RecoveryPackets.hint(payload, query, ::eligible)
        val peer = recovery ?: RecoveryPackets.pairedHint(payload, query, ::eligible) ?: return
        val pairedOnly = recovery == null
        if (found.count { it.pin == peer && it.pairedOnly == pairedOnly } >= RECOVERY_HINTS_PER_PEER) return
        val endpoint = scopedEndpoint() ?: return
        found.add(Hint(peer, endpoint, pairedOnly))
    }
}

private const val RECOVERY_HINTS_PER_PEER = 3

internal fun enableRecoveryPacketInfo(fd: Int) {
    if (DescriptorIo.enableRecoveryPacketInfo(fd) != 0) throw ConnectionUnavailable()
}

internal fun receiveRecoveryDatagram(socket: DatagramSocket, bytes: ByteArray, index: Int,
    local: InetAddress, broadcast: InetAddress? = null): DatagramPacket? {
    val endpoint = ByteArray(6)
    val timeout = socket.soTimeout
    val localAddress = ByteBuffer.wrap(local.address).int
    val broadcastAddress = broadcast?.let { ByteBuffer.wrap(it.address).int } ?: 0
    val size = ParcelFileDescriptor.fromDatagramSocket(socket).use {
        DescriptorIo.receiveRecoveryDatagram(it.fd, timeout, index, localAddress, broadcastAddress, bytes, endpoint)
    }
    if (size < 0) throw IOException("Scoped recovery UDP receive failed.")
    if (size == 0) return null
    val port = ByteBuffer.wrap(endpoint, 4, 2).short.toInt() and 0xffff
    return DatagramPacket(bytes, size, InetAddress.getByAddress(endpoint.copyOf(4)), port)
}

/** One bounded LAN scanner per overview owner. Hints never trigger a TCP dial by themselves. */
@RequiresApi(29)
internal class LanRecovery(private val session: ForegroundOverview, private val path: AutomaticLanPath,
    private val vpn: LanRouteExclusions, private val localPin: String, private val allowedNetwork: (Network) -> Boolean,
    private val collectHints: ((List<SavedConnection>, PairingCancellation, RecoveryHintBatch<Endpoint>) -> Unit)? = null,
    private val allowed: (String) -> Boolean) : AutoCloseable {
    private val sockets = mutableSetOf<DatagramSocket>()
    private val scanGate = Any()
    private val retired = CompletableFuture<Unit>()
    data class Endpoint(val address: InetAddress, val binding: AutomaticLanPath.Binding)
    data class Candidate(val route: SavedConnection, val path: AutomaticLanPath.Scope)
    private data class Coverage(val expires: Long, val hints: List<RecoveryHintBatch.Hint<Endpoint>>)
    private val coverage = mutableMapOf<String, Coverage>()
    private var nextScanAt = 0L

    private fun bindings() = path.bindings().groupBy { it.device }.values.mapNotNull { it.singleOrNull() }.take(MAX_BINDINGS)
    private fun live(binding: AutomaticLanPath.Binding) = session.isOpen && !retired.isDone &&
        allowedNetwork(binding.network) && binding in bindings()

    private fun openSocket(binding: AutomaticLanPath.Binding, receiver: Boolean): DatagramSocket {
        val socket = DatagramSocket(null)
        synchronized(sockets) {
            if (retired.isDone) { socket.close(); throw ConnectionUnavailable() }
            sockets.add(socket)
        }
        try {
            if (!live(binding)) throw ConnectionUnavailable()
            // Always use the selected physical Network for egress; never fall back on bind refusal.
            if (!receiver) binding.network.bindSocket(socket)
            // A wildcard receiver must support device-specific demultiplexing. An exact-source scanner
            // can use the existing locked UDP filter if the kernel refuses device binding.
            ParcelFileDescriptor.fromDatagramSocket(socket).use {
                val (status, filter) = scopedUdpIngress(it.fd, binding.device, binding.index, allowFilter = !receiver)
                if (status != 0 && filter != 0) throw ConnectionUnavailable()
                enableRecoveryPacketInfo(it.fd)
            }
            socket.soTimeout = if (receiver) 200 else 30
            if (receiver) socket.reuseAddress = true else socket.broadcast = true
            socket.bind(if (receiver) InetSocketAddress(RecoveryPackets.PORT) else InetSocketAddress(binding.local, 0))
            return socket
        } catch (failure: Throwable) {
            release(socket)
            throw failure
        }
    }

    private fun release(socket: DatagramSocket) {
        synchronized(sockets) { sockets.remove(socket) }
        socket.close()
    }

    fun respond(binding: AutomaticLanPath.Binding, listener: OverviewListener?,
        pairedLanHint: () -> Boolean = { false }) {
        fun available() = live(binding) && (listener?.finished?.isDone == false || pairedLanHint())
        if (!available()) return
        val receiver = runCatching { openSocket(binding, true) }.getOrNull() ?: return
        val sender = runCatching { openSocket(binding, false) }.getOrElse { release(receiver); return }
        val stop = { release(receiver); release(sender) }
        if (listener != null && !pairedLanHint()) listener.finished.whenComplete { _, _ -> stop() }
        try {
            responders.execute {
                val bytes = ByteArray(PeerLanPackets.SIZE + 1)
                var window = 0L
                var sent = 0
                val broadcast = broadcast(binding)
                try {
                    while (available()) {
                        val packet = receiveRecoveryDatagram(receiver, bytes, binding.index, binding.local, broadcast) ?: continue
                        if (packet.length != PeerLanPackets.SIZE) continue
                        val query = bytes.copyOf(packet.length)
                        // Recovery's existing `Clover` capability must continue to mean TCP 48556.
                        val hasOverview = listener?.finished?.isDone == false
                        val reply = if (hasOverview) RecoveryPackets.answer(query, localPin)
                            else if (pairedLanHint()) RecoveryPackets.pairedAnswer(query, localPin) else null
                        if (reply == null) continue
                        val now = SystemClock.elapsedRealtime()
                        if (now - window >= 1000) { window = now; sent = 0 }
                        if (sent >= 8 || !binding.matches(path.select(packet.address))) continue
                        if (live(binding) && (if (hasOverview) listener?.finished?.isDone == false else pairedLanHint())) {
                            sender.send(DatagramPacket(reply, reply.size, packet.address, packet.port))
                            sent++
                        }
                    }
                } catch (_: IOException) {
                    // A UDP failure cannot enable enrollment or retire a still-live overview listener.
                } finally { stop() }
            }
        } catch (_: java.util.concurrent.RejectedExecutionException) { stop() }
    }

    /** Coalesce only covered peers; all cohorts still share one scanner and one rate limit. */
    fun find(pin: String, previous: List<SavedConnection>, cancel: PairingCancellation, pairedHints: Boolean = false,
        cohort: Set<String> = setOf(pin), scan: () -> Boolean): List<Candidate> = synchronized(scanGate) {
        fun checkActive() {
            cancel.check()
            if (!session.isOpen || retired.isDone) throw ConnectionRejected()
        }
        checkActive()
        val refresh = scan()
        while (true) {
            checkActive()
            val now = SystemClock.elapsedRealtime()
            coverage.entries.removeAll { (peer, result) -> result.expires <= now || !allowed(peer) }
            val eligible = cohort.filterTo(hashSetOf(), allowed)
            if (pin !in eligible) return@synchronized emptyList()
            val delay = nextScanAt - SystemClock.elapsedRealtime()
            if (eligible.all(coverage::containsKey) && (!refresh || delay > 0)) break
            if (delay > 0) {
                // Reserve the next globally permitted slot instead of mistaking another cohort's
                // scan for a miss. Cancellation or retirement wakes the wait without sending.
                cancel.awaitUntil(retired, delay)
                continue
            }
            checkActive()
            nextScanAt = SystemClock.elapsedRealtime() + SCAN_INTERVAL_MS
            val found = RecoveryHintBatch<Endpoint>(eligible, allowed)
            (collectHints ?: ::scanLan)(previous, cancel, found)
            checkActive()
            val expires = SystemClock.elapsedRealtime() + HINT_LIFETIME_MS
            val byPeer = found.hints.groupBy { it.pin }
            // Only covered peers get a new result (including an empty one) for this nonce.
            for (peer in eligible) {
                if (allowed(peer)) coverage[peer] = Coverage(expires, byPeer[peer].orEmpty())
                else coverage.remove(peer)
            }
            break
        }
        val cached = coverage[pin]?.takeIf { it.expires > SystemClock.elapsedRealtime() }
        val candidates = cached?.hints.orEmpty().asSequence()
            .filter { (pairedHints || !it.pairedOnly) && allowed(pin) && live(it.endpoint.binding) }
            .mapNotNull { hint ->
                val (address, binding) = hint.endpoint
                val scope = path.select(address)?.takeIf(binding::matches) ?: return@mapNotNull null
                val port = if (hint.pairedOnly) PairedLanProtocol.PORT else DeviceOverview.PORT
                Candidate(SavedConnection(PairingMode.LAN, checkNotNull(address.hostAddress), port), scope)
            }.distinctBy { it.route }.take(RECOVERY_HINTS_PER_PEER).toList()
        checkActive()
        candidates
    }

    private fun scanLan(previous: List<SavedConnection>, cancel: PairingCancellation, found: RecoveryHintBatch<Endpoint>) {
        val scanners = mutableListOf<Triple<AutomaticLanPath.Binding, DatagramSocket, PeerLanPackets.Query>>()
        try {
            for (binding in bindings()) {
                cancel.check()
                val socket = runCatching { openSocket(binding, false) }.getOrNull() ?: continue
                val query = RecoveryPackets.query()
                scanners.add(Triple(binding, socket, query))
                val broadcast = broadcast(binding)?.takeUnless(vpn::lanDestinationCaptured)
                val targets = previous.asSequence().filter { it.mode == PairingMode.LAN }
                    .mapNotNull { canonicalIpv4Literal(it.host) }.distinct()
                    .filter { binding.matches(path.select(it)) }.take(2).toList()
                val payload = query.encode()
                for (target in listOfNotNull(broadcast) + targets) {
                    cancel.check()
                    if (live(binding) && !vpn.lanDestinationCaptured(target)) runCatching {
                        socket.send(DatagramPacket(payload, payload.size, target, RecoveryPackets.PORT))
                    }
                }
            }
            val deadline = SystemClock.elapsedRealtime() + 500
            val bytes = ByteArray(PeerLanPackets.SIZE + 1)
            var budget = 64
            while (scanners.isNotEmpty() && SystemClock.elapsedRealtime() < deadline &&
                session.isOpen && !retired.isDone && !found.isFull && budget > 0) {
                cancel.check()
                for ((binding, socket, query) in scanners) {
                    val packet = try {
                        receiveRecoveryDatagram(socket, bytes, binding.index, binding.local)
                    } catch (_: IOException) { null } ?: continue
                    if (--budget < 0) break
                    if (packet.length != PeerLanPackets.SIZE) continue
                    val payload = bytes.copyOf(packet.length)
                    found.accept(payload, query) {
                        if (live(binding) && binding.matches(path.select(packet.address))) Endpoint(packet.address, binding) else null
                    }
                }
            }
        } finally { scanners.forEach { release(it.second) } }
    }


    private fun broadcast(binding: AutomaticLanPath.Binding): InetAddress? = if (binding.prefix >= 31) null else
        InetAddress.getByAddress(ByteBuffer.allocate(4).putInt(ByteBuffer.wrap(binding.local.address).int or (-1 ushr binding.prefix)).array())

    override fun close() {
        val closing = synchronized(sockets) { retired.complete(Unit); sockets.toList().also { sockets.clear() } }
        closing.forEach(DatagramSocket::close)
    }

    companion object {
        private const val MAX_BINDINGS = 4
        private const val SCAN_INTERVAL_MS = 1500L
        private const val HINT_LIFETIME_MS = 3000L
        private val responders = ThreadPoolExecutor(0, 8, 10, TimeUnit.SECONDS, SynchronousQueue()) { work ->
            Thread(work, "clover-route-recovery-lan").apply { isDaemon = true }
        }
    }
}
