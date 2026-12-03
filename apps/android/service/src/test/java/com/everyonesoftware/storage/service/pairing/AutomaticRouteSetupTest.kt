package com.everyonesoftware.storage.service.pairing

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit.SECONDS
import java.util.concurrent.atomic.AtomicBoolean
import org.junit.Assert.*
import org.junit.Test

class AutomaticRouteSetupTest {
    @Test fun completedEmptyExchangeIsDifferentFromMissingDone() {
        val result = AutomaticRouteSetup.Outcome()
        val sent = ByteArrayOutputStream()
        fun record(host: String) = result.record(exchange = {
            AutomaticRouteSetup.join(ByteArrayInputStream(host.unhex()), sent, PairingCancellation(),
                open = { null }, probe = { _, _ -> error("no advertised routes") })
        }, publish = { error("no routes to publish") })
        assertThrows(IOException::class.java) { record("5200") }
        assertNull("Missing peer Done is not a completed empty setup", result.saved)
        assertFalse(result.completed)
        sent.reset()
        record("520044")
        assertEquals(emptyList<SavedConnection>(), result.saved)
        assertTrue(result.completed)
        assertArrayEquals("520044".unhex(), sent.toByteArray())
    }
    @Test fun readyReturnsBoundLanAndListenerSurvivesUntilRemoteDone() {
        val route = SavedConnection(PairingMode.LAN, "192.168.20.8", 48555)
        val local = SavedConnection(PairingMode.LAN, "192.168.20.9", 48555)
        val retired = AtomicBoolean()
        val verified = AtomicBoolean()
        ServerSocket(0, 1, InetAddress.getLoopbackAddress()).use { server ->
            Socket(server.inetAddress, server.localPort).use { client ->
                server.accept().use { host ->
                    client.soTimeout = 2_000
                    host.soTimeout = 2_000
                    val task = FutureTask {
                        host.getOutputStream().write("520101C0A81408BDAB".unhex())
                        assertArrayEquals("520101C0A81409BDAB".unhex(), host.getInputStream().readNBytes(9))
                        assertEquals(0x44, host.getInputStream().read())
                        assertTrue(verified.get())
                        assertFalse(retired.get())
                        host.getOutputStream().write(0x44)
                    }
                    Thread(task).apply { isDaemon = true; start() }
                    val result = AutomaticRouteSetup.join(client.getInputStream(), client.getOutputStream(), PairingCancellation(),
                        open = { routes ->
                            assertEquals(listOf(route), routes)
                            object : AutomaticRouteEndpoint {
                                override val route = local
                                override fun close() { retired.set(true) }
                            }
                        }, probe = { candidate, _ -> assertEquals(route, candidate); verified.set(true) })
                    task.get(4, SECONDS)
                    assertTrue(retired.get())
                    assertEquals(listOf(route), result)
                }
            }
        }
    }

    @Test fun malformedReadyNeverOpensAnEndpointOrProbes() {
        for (wire in listOf("5300", "5203", "520103C0A81408BDAB", "52010108080808BDAB", "520101C0A81408BDAC",
            "520101C0A81408BD", "520201C0A81408BDAB01C0A81409BDAB", "52020264401002BDAB01C0A81408BDAB")) {
            val sent = ByteArrayOutputStream()
            assertThrows(IOException::class.java) {
                AutomaticRouteSetup.join(ByteArrayInputStream(wire.unhex()), sent, PairingCancellation(),
                    open = { error("no admission for invalid Ready") }, probe = { _, _ -> error("no probe") })
            }
            assertEquals(0, sent.size())
        }
    }

    @Test fun missingDoneClosesTheEndpointWithoutClaimingCompletion() {
        var closed = false
        val result = ByteArrayOutputStream()
        assertThrows(IOException::class.java) {
            AutomaticRouteSetup.join(ByteArrayInputStream("5200".unhex()), result, PairingCancellation(),
                open = { object : AutomaticRouteEndpoint {
                    override val route = SavedConnection(PairingMode.LAN, "192.168.20.9", 48555)
                    override fun close() { closed = true }
                } }, probe = { _, _ -> error("an empty advertisement must not be probed") })
        }
        assertTrue(closed)
        assertArrayEquals("520101C0A81409BDAB44".unhex(), result.toByteArray())
    }

    @Test fun unavailableLanStillChecksAdvertisedPrivateRouteAndSendsDone() {
        val sent = ByteArrayOutputStream()
        val attempts = mutableListOf<PairingMode>()
        val verified = AutomaticRouteSetup.join(ByteArrayInputStream("520201C0A81408BDAB0264401002BDAB44".unhex()),
            sent, PairingCancellation(), open = { null }, probe = { route, _ ->
                attempts += route.mode
                if (route.mode == PairingMode.LAN) throw ConnectionUnavailable()
            })
        assertEquals(listOf(PairingMode.LAN, PairingMode.TAILSCALE), attempts)
        assertEquals(listOf(SavedConnection(PairingMode.TAILSCALE, "100.64.16.2", 48555)), verified)
        assertArrayEquals("520044".unhex(), sent.toByteArray())
    }

    @Test fun authenticationFailureDoesNotTryAnotherAddressAndStillSendsDone() {
        val sent = ByteArrayOutputStream()
        val attempts = mutableListOf<PairingMode>()
        val verified = AutomaticRouteSetup.join(ByteArrayInputStream("520201C0A81408BDAB0264401002BDAB44".unhex()),
            sent, PairingCancellation(), open = { null }, probe = { route, _ ->
                attempts += route.mode
                throw ConnectionRejected()
            })
        assertEquals(listOf(PairingMode.LAN), attempts)
        assertTrue(verified.isEmpty())
        assertArrayEquals("520044".unhex(), sent.toByteArray())
    }
}
