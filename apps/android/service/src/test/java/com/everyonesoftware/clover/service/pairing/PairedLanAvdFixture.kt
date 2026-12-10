package com.everyonesoftware.clover.service.pairing

import java.io.File
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.SocketTimeoutException
import java.security.Signature

/** Host half of the opt-in, scoped emulator egress test; binds host loopback only. */
object PairedLanAvdFixture {
    @JvmStatic fun main(args: Array<String>) {
        val android = args[0]
        require(PairedLanWire.validPin(android))
        val next = File(args[1])
        val introducer = MeshFixture.admin
        val learned = MeshFixture.member
        val b = MeshFixture.adminPin
        val c = MeshFixture.memberPin
        val gateway = InetAddress.getByAddress(byteArrayOf(10, 0, 2, 2))
        fun statement(keys: Pair<java.security.cert.X509Certificate, java.security.PrivateKey>, name: String, roots: Set<String>) =
            PairedLanWire.signed(PairedLanWire.body(keys.first, 1, name, listOf(gateway), roots)) { body ->
                Signature.getInstance("RSASSA-PSS").run { initSign(keys.second); setParameter(PairedLanWire.pss); update(body); sign() }
            }
        val bStatement = statement(introducer, "Fixture introducer", setOf(android, c))
        val cStatement = statement(learned, "Fixture learned", setOf(b))
        var aStatement: PairedLanStatement? = null
        val end = System.nanoTime() + java.util.concurrent.TimeUnit.SECONDS.toNanos(45)
        ServerSocket().use { server ->
            server.reuseAddress = true
            server.bind(InetSocketAddress(InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1)), PairedLanProtocol.PORT))
            server.soTimeout = 250
            println("READY paired LAN host fixture")
            while (System.nanoTime() < end) {
                val socket = try { server.accept() } catch (_: SocketTimeoutException) { continue }
                val direct = next.exists()
                val phase = if (direct) learned else introducer
                val graph = listOfNotNull(aStatement, bStatement, cStatement).associateBy { it.pin }
                try {
                    socket.use {
                        it.soTimeout = 4_000
                        PairedLanProtocol.server(it, MeshFixture.keyManager(phase), phase.first,
                            { pin -> pin == android && (!direct || android in PairedLanGraph.members(graph, c, setOf(b))) }, {},
                            accept = { author, packet, reply ->
                                val own = packet.single { it.pin == author }
                                check(b in own.neighbors && c !in own.neighbors)
                                aStatement = own
                                reply(listOf(bStatement, cStatement))
                            }, configure = {})
                    }
                    if (direct) { println("PASS scoped Android direct TLS after introducer retired"); return }
                    println("PASS scoped Android introducer exchange")
                } catch (_: java.io.IOException) { /* Another candidate may be using the pin of the retired listener. */ }
            }
        }
        error("Timed out waiting for direct Android TLS")
    }
}
