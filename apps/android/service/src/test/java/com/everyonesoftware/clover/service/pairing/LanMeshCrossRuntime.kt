package com.everyonesoftware.clover.service.pairing

import java.io.File
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.Base64

/** Opt-in interoperable harness. The disposable fixture listener binds only host loopback. */
object LanMeshCrossRuntime {
    @JvmStatic fun main(args: Array<String>) {
        val loopback = InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))
        if (args.firstOrNull() == "avd") {
            require(args.size == 5) { "avd ANDROID-PIN ANDROID-IP INVITATION-FILE ADMIN-PIN-FILE" }
            val (pin, address, invitePath, adminPath) = args.drop(1)
            val invite = MeshFixture.packet(2, joiningPin = pin, adminAddress = "10.0.2.2", memberAddress = address)
            val initial = LanMeshWire.decode(invite)
            val extra = mapOf(MeshFixture.memberPin to ("Offline member" to "10.0.2.222"))
            val current = LanMeshWire.decode(MeshFixture.packet(3, joiningPin = pin, adminAddress = "10.0.2.2",
                memberAddress = address, extra = extra))
            val removedThird = LanMeshWire.decode(MeshFixture.packet(4, joiningPin = pin, adminAddress = "10.0.2.2", memberAddress = address))
            val excludesJoiner = MeshFixture.packet(3, includeMember = false, adminAddress = "10.0.2.2")
            val wrongSource = MeshFixture.packet(2, joiningPin = pin, adminAddress = "10.0.2.2", memberAddress = "192.168.88.91")
            // Test-only bundle, not a production invitation format.
            File(invitePath).writeText(listOf(invite, excludesJoiner, wrongSource).joinToString("\n") {
                "clover-mesh-v1:" + Base64.getEncoder().encodeToString(it)
            })
            File(adminPath).writeText(MeshFixture.adminPin)
            val (certificate, key) = MeshFixture.admin
            val manager = MeshFixture.keyManager(certificate to key)
            ServerSocket(LanMeshWire.PORT, 4, loopback).use { server ->
                server.soTimeout = 60_000
                println("READY")
                val wrongLeaf = MeshFixture.member
                server.accept().use { raw ->
                    raw.soTimeout = 4_000
                    check(runCatching {
                        LanMeshProtocol.serve(raw, MeshFixture.keyManager(wrongLeaf), wrongLeaf.first, { it == pin }) { _, _, _ ->
                            error("Wrong leaf reached the roster exchange")
                        }
                    }.exceptionOrNull() is MeshAuthenticationFailed)
                }
                server.accept().use { raw ->
                    raw.soTimeout = 4_000
                    LanMeshProtocol.serve(raw, manager, certificate, { it == pin }) { _, _, reply -> reply(LanMeshWire.decode(excludesJoiner)) }
                }
                val revisions = listOf(initial, current, removedThird)
                revisions.forEachIndexed { index, answer ->
                    server.accept().use { raw ->
                        raw.soTimeout = 4_000
                        LanMeshProtocol.serve(raw, manager, certificate, { it == pin }) { remote, incoming, reply ->
                            check(incoming.revision == if (index < 2) 2L else 3L)
                            if (index == 2) Thread.sleep(250) // Let the emulator observe the explicit Check phase.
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
