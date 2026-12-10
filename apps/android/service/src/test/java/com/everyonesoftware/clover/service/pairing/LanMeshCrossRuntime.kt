package com.everyonesoftware.clover.service.pairing

import java.io.File
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket


/** Opt-in interoperable harness. The disposable fixture listener binds only host loopback. */
object LanMeshCrossRuntime {
    @JvmStatic fun main(args: Array<String>) {
        val loopback = InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))
        if (args.firstOrNull() == "avd") {
            require(args.size == 4) { "avd ANDROID-PIN ANDROID-IP ADMIN-PIN-FILE" }
            val (pin, address, adminPath) = args.drop(1)
            val initial = LanMeshWire.decode(MeshFixture.packet(2, joiningPin = pin, adminAddress = "10.0.2.2", memberAddress = address))
            val extra = mapOf(MeshFixture.memberPin to ("Offline member" to "10.0.2.222"))
            val current = LanMeshWire.decode(MeshFixture.packet(3, joiningPin = pin, adminAddress = "10.0.2.2",
                memberAddress = address, extra = extra))
            val removedThird = LanMeshWire.decode(MeshFixture.packet(4, joiningPin = pin, adminAddress = "10.0.2.2", memberAddress = address))
            val excludesJoiner = MeshFixture.packet(3, includeMember = false, adminAddress = "10.0.2.2")
            val wrongSource = MeshFixture.packet(2, joiningPin = pin, adminAddress = "10.0.2.2", memberAddress = "192.168.88.91")
            val wrongRemote = MeshFixture.packet(2, joiningPin = pin, adminAddress = "10.0.2.3", memberAddress = address)
            File(adminPath).writeText(MeshFixture.adminPin)
            val (certificate, key) = MeshFixture.admin
            val manager = MeshFixture.keyManager(certificate to key)
            ServerSocket(LanMeshWire.PORT, 4, loopback).use { server ->
                server.soTimeout = 60_000
                println("READY")
                server.accept().use { raw ->
                    raw.soTimeout = 4_000
                    check(runCatching {
                        PairedMeshFixture.serve(raw, pin, initial.bytes(), alpn = "clover-lan-mesh/1")
                    }.isFailure)
                }
                server.accept().use { raw ->
                    raw.soTimeout = 4_000
                    check(runCatching { PairedMeshFixture.serve(raw, pin, initial.bytes(), MeshFixture.member) }.isFailure)
                }
                for (packet in listOf(excludesJoiner, wrongSource, wrongRemote, initial.bytes())) {
                    server.accept().use { raw ->
                        raw.soTimeout = 4_000
                        PairedMeshFixture.serve(raw, pin, packet)
                    }
                }
                val revisions = listOf(current, removedThird)
                revisions.forEachIndexed { index, answer ->
                    server.accept().use { raw ->
                        raw.soTimeout = 4_000
                        LanMeshProtocol.serve(raw, manager, certificate, { it == pin }) { remote, incoming, reply ->
                            check(incoming.revision == if (index == 0) 2L else 3L)
                            if (index == 1) Thread.sleep(250) // Let the emulator observe the explicit Check phase.
                            reply(LanMeshWire.effective(answer, incoming, MeshFixture.adminPin, remote))
                        }
                    }
                }
                println("PASS Android mesh diagnostics, protected identity join, periodic sync, and signed third-member removal")
            }
            return
        }
        require(args.size == 7) { "client|server PORT P12 PASSWORD TARGET-PIN ROSTER-FILE EXPECTED-REVISION" }
        val (role, port, keyPath, password, target) = args.toList()
        val keys = java.security.KeyStore.getInstance("PKCS12")
        File(keyPath).inputStream().use { keys.load(it, password.toCharArray()) }
        val alias = keys.aliases().nextElement()
        val certificate = keys.getCertificate(alias) as java.security.cert.X509Certificate
        val local = sha256(certificate.encoded).hex()
        val manager = MeshFixture.keyManager(certificate to (keys.getKey(alias, password.toCharArray()) as java.security.PrivateKey))
        val durable = LanMeshWire.decode(File(args[5]).readBytes())
        val expected = args[6].toLong()
        when (role) {
            "client" -> Socket(loopback, port.toInt()).use { raw ->
                raw.soTimeout = 4_000
                check(LanMeshProtocol.client(raw, manager, certificate, target, durable) { it.revision } == expected)
            }
            "server" -> ServerSocket(port.toInt(), 1, loopback).use { server ->
                server.soTimeout = 12_000
                println("READY")
                server.accept().use { raw ->
                    raw.soTimeout = 4_000
                    LanMeshProtocol.serve(raw, manager, certificate, { it == target }) { remote, packet, reply ->
                        check(packet.revision == expected)
                        reply(LanMeshWire.effective(durable, packet, local, remote))
                    }
                }
            }
            else -> error("Expected client or server")
        }
        println("PASS Kotlin mesh $role")
    }
}
