package com.everyonesoftware.storage.service.pairing

import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress

internal interface AutomaticRouteEndpoint : AutoCloseable {
    val route: SavedConnection
}

internal object AutomaticRouteSetup {
    const val PORT = 48555
    private const val READY = 0x52
    private const val DONE = 0x44

    class Outcome {
        var completed = false
            private set
        var saved: List<SavedConnection>? = null
            private set

        fun record(exchange: () -> List<SavedConnection>, publish: (List<SavedConnection>) -> Unit) {
            val verified = exchange()
            completed = true
            saved = emptyList()
            if (verified.isNotEmpty()) {
                publish(verified)
                saved = verified
            }
        }
    }

    fun join(input: InputStream, output: OutputStream, cancellation: PairingCancellation,
        open: (List<SavedConnection>) -> AutomaticRouteEndpoint?,
        probe: (SavedConnection, PairingCancellation) -> Unit): List<SavedConnection> {
        cancellation.check()
        val remote = readReady(DataInputStream(input))
        cancellation.check()
        return open(remote).use { endpoint ->
            val ready = DataOutputStream(output)
            ready.writeByte(READY)
            ready.writeByte(if (endpoint == null) 0 else 1)
            if (endpoint != null) {
                val local = endpoint.route
                val address = local.target().address ?: throw invalid()
                if (local.mode != PairingMode.LAN || local.port != PORT) throw invalid()
                ready.writeByte(1)
                ready.write(address.address)
                ready.writeShort(PORT)
            }
            ready.flush()
            val verified = mutableListOf<SavedConnection>()
            for (route in remote) {
                cancellation.check()
                try {
                    cancellation.withChild { probe(route, it) }
                    verified += route
                } catch (_: ConnectionUnavailable) {
                    cancellation.check()
                } catch (_: IOException) {
                    // Unlike an unavailable transport, a rejected check cannot justify trying a different endpoint.
                    cancellation.check()
                    break
                }
            }
            cancellation.check()
            ready.writeByte(DONE)
            ready.flush()
            if (input.read() != DONE) throw invalid()
            cancellation.check()
            verified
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
            val transport = if (mode == 1 && PairingLan.minimumPrefix(address) <= 31) PairingMode.LAN
                else if (mode == 2 && PairingTailnet.isDeviceAddress(address)) PairingMode.TAILSCALE
                else throw invalid()
            SavedConnection(transport, address.hostAddress ?: throw invalid(), port)
        }
    }

    private fun invalid() = IOException("Invalid automatic Storage route setup.")
}
