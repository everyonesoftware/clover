package com.everyonesoftware.clover.service.pairing

import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketTimeoutException

import java.util.concurrent.TimeUnit

internal class ManualLanPortError : IllegalArgumentException("Use a UDP port from 1 through 65535.")

internal class ManualLanTarget private constructor(val address: InetAddress, val port: Int) {
    companion object {
        fun parse(host: String, port: String): ManualLanTarget {
            val address = canonicalIpv4Literal(host)?.takeIf { PairingLan.minimumPrefix(it) <= 31 }
                ?: throw IllegalArgumentException("Enter a local IPv4 address.")
            val udp = if (port.isEmpty()) PeerLanSession.DISCOVERY_PORT else
                port.takeIf { it.length in 1..5 && it.all { c -> c in '0'..'9' } }
                    ?.toIntOrNull()?.takeIf { it in 1..65535 } ?: throw ManualLanPortError()
            return ManualLanTarget(address, udp)
        }
    }
}

internal enum class ManualLanStatus { UNAVAILABLE, NO_REPLY, PEER_INITIATOR_ONLY, CONNECTING, CONNECTION_FAILED }
internal class ManualLanRequest(val target: ManualLanTarget, val update: (ManualLanStatus) -> Unit)

/** The caller supplies a dedicated interface-scoped socket. Do not connect it: the responder's port can differ. */
internal fun probeManualLan(socket: DatagramSocket, target: InetSocketAddress, rejectedPins: Set<String>,
    checkScope: () -> Unit, timeoutMs: Long = 1_800, sent: () -> Unit = {}): PeerCandidate? {
    val probes = PeerLanPackets.probes()
    val deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(timeoutMs)
    for (probe in probes.values) {
        checkScope()
        val query = probe.encode()
        socket.send(DatagramPacket(query, query.size, target))
        sent()
    }
    // A legacy response may arrive before the version that says not to connect.
    var legacy: PeerCandidate? = null
    val bytes = ByteArray(PeerLanPackets.SIZE + 1)
    while (true) {
        checkScope()
        val remaining = deadline - System.nanoTime()
        if (remaining <= 0) return legacy
        socket.soTimeout = TimeUnit.NANOSECONDS.toMillis(remaining).coerceIn(1, 100).toInt()
        val reply = DatagramPacket(bytes, bytes.size)
        try { socket.receive(reply) } catch (_: SocketTimeoutException) { continue }
        if (deadline - System.nanoTime() <= 0) { checkScope(); return legacy }
        if (reply.address != target.address) continue
        val (name, pin, capability) = PeerLanPackets.readReply(bytes.copyOf(reply.length), probes) ?: continue
        if (pin in rejectedPins) continue
        checkScope()
        val candidate = PeerCandidate(name, pin, reply.address, acceptsIncomingPairing = capability)
        if (capability != null) return candidate
        if (legacy == null) legacy = candidate
    }
}
