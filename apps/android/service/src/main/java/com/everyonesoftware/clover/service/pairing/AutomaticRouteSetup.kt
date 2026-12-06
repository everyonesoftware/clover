package com.everyonesoftware.clover.service.pairing

import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress

internal interface AutomaticRouteEndpoint : AutoCloseable {
    val route: SavedConnection
    fun readyRoute(): SavedConnection? = route
}

internal object AutomaticRouteSetup {
    const val PORT = 48555
    private const val READY = 0x52
    private const val DONE = 0x44
    private const val TAILNET_HINT = 0x48

    enum class Status { NOT_OFFERED, UNAVAILABLE, AUTHENTICATION_REJECTED, VERIFIED }

    class Exchange(private val checked: List<Pair<SavedConnection, Status>>) {
        val verified: List<SavedConnection> = checked.filter { it.second == Status.VERIFIED }.map { it.first }

        fun status(mode: PairingMode): Status = checked.firstOrNull { it.first.mode == mode }?.second ?: Status.NOT_OFFERED
    }

    class Outcome {
        var checks: Exchange? = null
            private set
        val completed: Boolean get() = checks != null
        var saved: List<SavedConnection>? = null
            private set

        fun record(exchange: () -> Exchange, publish: (List<SavedConnection>) -> Unit) {
            val result = exchange()
            checks = result
            saved = emptyList()
            if (result.verified.isNotEmpty()) {
                publish(result.verified)
                saved = result.verified
            }
        }
    }

    fun join(input: InputStream, output: OutputStream, cancellation: PairingCancellation,
        open: (List<SavedConnection>) -> List<AutomaticRouteEndpoint>,
        probe: (SavedConnection, PairingCancellation) -> Unit): Exchange =
        run(input, output, cancellation, receiver = false, open, probe)

    fun receive(input: InputStream, output: OutputStream, cancellation: PairingCancellation,
        open: () -> List<AutomaticRouteEndpoint>,
        probe: (SavedConnection, PairingCancellation) -> Unit): Exchange =
        run(input, output, cancellation, receiver = true, { open() }, probe)

    fun peer(input: InputStream, output: OutputStream, cancellation: PairingCancellation, receiver: Boolean,
        localHint: InetAddress?, open: (InetAddress?) -> List<AutomaticRouteEndpoint>,
        probe: (SavedConnection, PairingCancellation) -> Unit, checkControl: () -> Unit): Exchange {
        cancellation.check()
        checkControl()
        output.write(TAILNET_HINT)
        output.write(localHint?.takeIf(PairingTailnet::isDeviceAddress)?.address ?: ByteArray(4))
        output.flush()
        val wire = DataInputStream(input)
        if (wire.readUnsignedByte() != TAILNET_HINT) throw invalid()
        val bytes = ByteArray(4).also(wire::readFully)
        val peerHint = if (bytes.all { it == 0.toByte() }) null else
            InetAddress.getByAddress(bytes).takeIf(PairingTailnet::isDeviceAddress) ?: throw invalid()
        return run(input, output, cancellation, receiver, { open(peerHint) }, probe, checkControl)
    }

    private fun run(input: InputStream, output: OutputStream, cancellation: PairingCancellation, receiver: Boolean,
        open: (List<SavedConnection>) -> List<AutomaticRouteEndpoint>,
        probe: (SavedConnection, PairingCancellation) -> Unit, checkControl: () -> Unit = {}): Exchange {
        cancellation.check()
        val initiatorOffers = if (receiver) null else readReady(DataInputStream(input))
        cancellation.check()
        val endpoints = open(initiatorOffers.orEmpty())
        try {
            checkControl()
            val ready = DataOutputStream(output)
            val local = endpoints.mapNotNull { it.readyRoute() }.sortedBy { mode(it.mode) }
            if (local.size > 2 || local.distinctBy { it.mode }.size != local.size) throw invalid()
            ready.writeByte(READY)
            ready.writeByte(local.size)
            for (route in local) {
                val address = route.target().address ?: throw invalid()
                if (route.port != PORT || !eligibleAddress(route.mode, address)) throw invalid()
                ready.writeByte(mode(route.mode))
                ready.write(address.address)
                ready.writeShort(PORT)
            }
            ready.flush()
            val remote = initiatorOffers ?: readReady(DataInputStream(input))
            val checked = verifyOffers(remote, cancellation, probe)
            cancellation.check()
            checkControl()
            ready.writeByte(DONE)
            ready.flush()
            if (input.read() != DONE) throw invalid()
            cancellation.check()
            checkControl()
            return Exchange(checked)
        } finally {
            endpoints.forEach { runCatching { it.close() } }
        }
    }

    private fun verifyOffers(routes: List<SavedConnection>, cancellation: PairingCancellation,
        probe: (SavedConnection, PairingCancellation) -> Unit): List<Pair<SavedConnection, Status>> =
        cancellation.withChildren(routes.size) { children ->
            // Ready admits at most two offers. Start both fresh pinned checks before awaiting either;
            // this is not the preferred-route fallback used by a routine connectivity check.
            val workers = mutableListOf<PairingWork<Pair<SavedConnection, Status>>>()
            try {
                routes.zip(children).forEach { (route, child) ->
                    workers += PairingWork("clover-automatic-route-${route.mode}") {
                        child.check()
                        val status = try {
                            probe(route, child)
                            Status.VERIFIED
                        } catch (_: ConnectionUnavailable) {
                            Status.UNAVAILABLE
                        } catch (_: ConnectionRejected) {
                            Status.AUTHENTICATION_REJECTED
                        }
                        route to status
                    }
                }
                workers.map { cancellation.await(it.result) }
            } finally {
                workers.forEach { it.close() }
            }
        }

    private fun readReady(input: DataInputStream): List<SavedConnection> {
        if (input.readUnsignedByte() != READY) throw invalid()
        val count = input.readUnsignedByte()
        if (count > 2) throw invalid()
        var previous = 0
        return List(count) {
            val mode = input.readUnsignedByte()
            if (mode !in 1..2 || mode <= previous) throw invalid()
            previous = mode
            val address = InetAddress.getByAddress(ByteArray(4).also(input::readFully))
            val port = input.readUnsignedShort()
            if (port != PORT) throw invalid()
            val transport = if (mode == 1) PairingMode.LAN else PairingMode.TAILSCALE
            if (!eligibleAddress(transport, address)) throw invalid()
            SavedConnection(transport, address.hostAddress ?: throw invalid(), port)
        }
    }

    private fun mode(transport: PairingMode) = when (transport) {
        PairingMode.LAN -> 1
        PairingMode.TAILSCALE -> 2
    }

    private fun eligibleAddress(transport: PairingMode, address: InetAddress) = when (transport) {
        PairingMode.LAN -> PairingLan.minimumPrefix(address) <= 31
        PairingMode.TAILSCALE -> PairingTailnet.isDeviceAddress(address)
    }

    private fun invalid() = IOException("Invalid automatic Clover route setup.")
}
