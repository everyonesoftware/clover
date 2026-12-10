package com.everyonesoftware.clover.service.pairing

import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit
import org.junit.Assert.*
import org.junit.Test

class PairedMeshProtocolTest {
    @Test fun onlyJoinAlpnSendsFourZeroBytesAndReceivesOneRoster() {
        val packet = MeshFixture.packet()
        exchange(packet) { socket ->
            assertArrayEquals(packet, join(socket).bytes())
        }.getOrThrow()
    }

    @Test fun ordinaryMeshAlpnIsNotAFallback() {
        val result = exchange(MeshFixture.packet(), alpn = "clover-lan-mesh/1") { socket ->
            assertThrows(MeshAuthenticationFailed::class.java) { join(socket) }
        }
        assertTrue(result.isFailure)
    }

    @Test fun wrongSelectedCertificateCannotReachTheBootstrapRequest() {
        val result = exchange(MeshFixture.packet(), identity = MeshFixture.member) { socket ->
            assertThrows(MeshAuthenticationFailed::class.java) { join(socket) }
        }
        assertTrue(result.isFailure)
    }

    @Test fun corruptSignedReplyIsRejected() {
        val packet = MeshFixture.packet().also { it[it.lastIndex] = (it.last().toInt() xor 1).toByte() }
        exchange(packet) { socket ->
            assertThrows(MeshConfirmationRejected::class.java) { join(socket) }
        }.getOrThrow()
    }

    private fun join(raw: Socket) = LanMeshProtocol.join(raw, MeshFixture.keyManager(MeshFixture.member),
        MeshFixture.member.first, MeshFixture.adminPin, { it.enabledProtocols = arrayOf("TLSv1.3") }) { it }

    private fun exchange(packet: ByteArray, identity: Pair<java.security.cert.X509Certificate, java.security.PrivateKey> = MeshFixture.admin,
        alpn: String = "clover-lan-mesh-join/1", client: (Socket) -> Unit): Result<Unit> {
        val loopback = InetAddress.getLoopbackAddress()
        return ServerSocket(0, 1, loopback).use { server ->
            server.soTimeout = 3_000
            val handled = CompletableFuture.supplyAsync {
                runCatching {
                    server.accept().use { raw ->
                        raw.soTimeout = 3_000
                        PairedMeshFixture.serve(raw, MeshFixture.memberPin, packet, identity, alpn)
                    }
                }
            }
            Socket(loopback, server.localPort).use { socket ->
                socket.soTimeout = 3_000
                client(socket)
            }
            handled.get(4, TimeUnit.SECONDS)
        }
    }
}
