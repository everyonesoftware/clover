package com.everyonesoftware.clover.service.pairing

import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
/** Loopback subprocess entry point for Clover.Pairing.Protocol.Tests; uses a test-only identity. */
internal object PeerExchangeCrossRuntime {
    @JvmStatic fun main(args: Array<String>) {
        require(args.size == 3 || (args.size == 4 && args[3] in setOf("v2", "qr")))
        val receiver = args[0].toBooleanStrict()
        val port = args[1].toInt()
        val expected = args[2]
        val identity = PeerExchangeTest.fixture(if (receiver) "receiver" else "initiator")
        val qr = args.getOrNull(3) == "qr"
        val offer = if (qr) {
            val pin = if (receiver) identity.fingerprint.hex() else expected
            val now = java.time.Instant.now().epochSecond
            PeerQr.parse("clover-peer-qr-v1:$pin:${now + 120}:${"12".repeat(32)}:L@192.168.1.10@48553", now)
        } else null
        val authentication = offer?.let {
            if (receiver) PeerQrAuthentication.Receive(PeerQrClaim(it, { true })::claim) else PeerQrAuthentication.Scan(it)
        }
        run {
            val loopback = InetAddress.getByName("127.0.0.1")
            val input = System.`in`.bufferedReader()
            var saved: PairingPeer? = null
            var completed = false
            val cancellation = PairingCancellation()
            val routes: PeerRouteExchange? = if (args.size == 4) ({ source, sink, phase ->
                check(saved != null)
                if (qr) exchangePeerLanHint(source, sink, null)
                val result = AutomaticRouteSetup.peer(source, sink, phase, receiver, localHint = null,
                    open = { emptyList() }, probe = { _, _ -> throw ConnectionUnavailable() }, checkControl = {})
                check(result.verified.isEmpty())
                completed = true
            }) else null
            fun exchange(socket: Socket) = PeerExchange.run(socket, identity, "Android 🚀", receiver,
                if (receiver) null else expected, cancellation, { it == expected }, confirm = {
                    check(it.peerName == "Windows 📁")
                    println("PROMPT ${it.code}")
                    check(input.readLine() == "APPROVE")
                    true
                }, save = { saved = it }, routes = routes, qr = authentication)
            if (receiver) {
                ServerSocket(0, 1, loopback).use { listener ->
                    listener.soTimeout = 12_000
                    println("READY ${listener.localPort} ${identity.fingerprint.hex()}")
                    listener.accept().use(::exchange)
                }
            } else {
                println("READY $port ${identity.fingerprint.hex()}")
                Socket(loopback, port).use(::exchange)
            }
            check(cancellation.confirmedEnrollment && saved == PairingPeer("Windows 📁", expected, emptyNetwork))
            println("SAVED")
            if (routes != null) {
                check(completed) { "Peer route setup did not reach Done" }
                println("DONE")
            }
        }
    }
}
