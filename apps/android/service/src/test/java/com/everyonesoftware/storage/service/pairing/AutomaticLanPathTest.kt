package com.everyonesoftware.storage.service.pairing

import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import org.junit.Assert.*
import org.junit.Test

class AutomaticLanPathTest {
    @Test fun bindsSelectedNetworkBeforeLocalBindAndConnect() {
        ServerSocket(0, 1, InetAddress.getLoopbackAddress()).use { server ->
            Socket().use { socket ->
                var pinned: String? = null
                withAutomaticLanPath(socket, "ethernet", { "ethernet" }, { network, raw ->
                    assertSame(socket, raw)
                    assertFalse(raw.isBound)
                    assertFalse(raw.isConnected)
                    pinned = network
                }, PairingCancellation(), ConnectionVerification()) { check ->
                    assertEquals("ethernet", pinned)
                    socket.bind(InetSocketAddress(server.inetAddress, 0))
                    check()
                    socket.connect(server.localSocketAddress, 1_000)
                    server.accept().close()
                }
            }
        }
    }

    @Test fun refusesToConnectIfBindingFailsOrScopeChangesDuringBind() {
        for (bindingFails in listOf(false, true)) Socket().use { socket ->
            var scope: String? = "wifi"
            assertThrows(ConnectionUnavailable::class.java) {
                withAutomaticLanPath(socket, "wifi", { scope }, { _, _ ->
                    if (bindingFails) throw IOException("network binding failed")
                    scope = "cellular"
                }, PairingCancellation(), ConnectionVerification()) { fail("must not reach connect") }
            }
            assertFalse(socket.isBound)
        }
    }

    @Test fun rejectsResultIfScopeChangesAfterCertificateVerification() = Socket().use { socket ->
        val verification = ConnectionVerification()
        var scope: String? = "wifi"
        assertThrows(ConnectionRejected::class.java) {
            withAutomaticLanPath(socket, "wifi", { scope }, { _, _ -> }, PairingCancellation(), verification) {
                verification.sawCertificate()
                scope = null
            }
        }
        Unit
    }
}