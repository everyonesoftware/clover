package com.everyonesoftware.storage.service.pairing

import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
/** Loopback subprocess entry point for Storage.Pairing.Protocol.Tests; uses a test-only identity. */
internal object PeerExchangeCrossRuntime {
    @JvmStatic fun main(args: Array<String>) {
        require(args.size == 3)
        val receiver = args[0].toBooleanStrict()
        val port = args[1].toInt()
        val expected = args[2]
        val identity = PeerExchangeTest.fixture(if (receiver) "receiver" else "initiator")
        run {
            val loopback = InetAddress.getByName("127.0.0.1")
            val input = System.`in`.bufferedReader()
            var saved: PairingPeer? = null
            val cancellation = PairingCancellation()
            fun exchange(socket: Socket) = PeerExchange.run(socket, identity, "Android 🚀", receiver,
                if (receiver) null else expected, cancellation, { it == expected }, confirm = {
                    check(it.peerName == "Windows 📁")
                    println("PROMPT ${it.code}")
                    check(input.readLine() == "APPROVE")
                    true
                }, save = { saved = it })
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
        }
    }
}
