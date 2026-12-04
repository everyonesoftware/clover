package com.everyonesoftware.storage.service.pairing

import com.everyonesoftware.storage.service.pairing.AutomaticRouteSetup.Status
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.CancellationException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.ExecutionException
import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit.SECONDS
import java.util.concurrent.atomic.AtomicBoolean
import org.junit.Assert.*
import org.junit.Test

class AutomaticRouteSetupTest {
    @Test fun dualReadyIsSortedAndClosesBothListenersOnMissingDone() {
        val sent = ByteArrayOutputStream()
        val closed = mutableListOf<PairingMode>()
        fun endpoint(mode: PairingMode, address: String) = object : AutomaticRouteEndpoint {
            override val route = SavedConnection(mode, address, 48555)
            override fun close() { closed += mode }
        }
        assertThrows(IOException::class.java) {
            AutomaticRouteSetup.join(ByteArrayInputStream("5200".unhex()), sent, PairingCancellation(),
                open = { listOf(endpoint(PairingMode.TAILSCALE, "100.64.16.9"), endpoint(PairingMode.LAN, "192.168.20.9")) },
                probe = { _, _ -> error("no advertised routes") })
        }
        assertArrayEquals("520201C0A81409BDAB0264401009BDAB44".unhex(), sent.toByteArray())
        assertEquals(listOf(PairingMode.TAILSCALE, PairingMode.LAN), closed)
    }

    @Test fun readyAdvertisesBoundTailnetWithoutLan() {
        val sent = ByteArrayOutputStream()
        var closed = false
        val exchange = AutomaticRouteSetup.join(ByteArrayInputStream("520044".unhex()), sent,
            PairingCancellation(), open = {
                listOf(object : AutomaticRouteEndpoint {
                    override val route = SavedConnection(PairingMode.TAILSCALE, "100.64.16.9", 48555)
                    override fun close() { closed = true }
                })
            }, probe = { _, _ -> error("no advertised routes") })
        assertTrue(closed)
        assertTrue(exchange.verified.isEmpty())
        assertArrayEquals("52010264401009BDAB44".unhex(), sent.toByteArray())
    }

    @Test fun completedEmptyExchangeIsDifferentFromMissingDone() {
        val result = AutomaticRouteSetup.Outcome()
        val sent = ByteArrayOutputStream()
        fun record(host: String) = result.record(exchange = {
            AutomaticRouteSetup.join(ByteArrayInputStream(host.unhex()), sent, PairingCancellation(),
                open = { emptyList() }, probe = { _, _ -> error("no advertised routes") })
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
                            listOf(object : AutomaticRouteEndpoint {
                                override val route = local
                                override fun close() { retired.set(true) }
                            })
                        }, probe = { candidate, _ -> assertEquals(route, candidate); verified.set(true) })
                    task.get(4, SECONDS)
                    assertTrue(retired.get())
                    assertEquals(listOf(route), result.verified)
                    assertEquals(Status.NOT_OFFERED, result.status(PairingMode.TAILSCALE))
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
                open = { listOf(object : AutomaticRouteEndpoint {
                    override val route = SavedConnection(PairingMode.LAN, "192.168.20.9", 48555)
                    override fun close() { closed = true }
                }) }, probe = { _, _ -> error("an empty advertisement must not be probed") })
        }
        assertTrue(closed)
        assertArrayEquals("520101C0A81409BDAB44".unhex(), result.toByteArray())
    }

    @Test fun unavailableLanStillChecksAdvertisedPrivateRouteAndSendsDone() {
        val sent = ByteArrayOutputStream()
        val privateProbed = AtomicBoolean()
        val verified = AutomaticRouteSetup.join(ByteArrayInputStream("520201C0A81408BDAB0264401002BDAB44".unhex()),
            sent, PairingCancellation(), open = { emptyList() }, probe = { route, _ ->
                if (route.mode == PairingMode.LAN) throw ConnectionUnavailable()
                privateProbed.set(true)
            })
        assertTrue(privateProbed.get())
        assertEquals(Status.UNAVAILABLE, verified.status(PairingMode.LAN))
        assertEquals(Status.VERIFIED, verified.status(PairingMode.TAILSCALE))
        assertEquals(listOf(SavedConnection(PairingMode.TAILSCALE, "100.64.16.2", 48555)), verified.verified)
        assertArrayEquals("520044".unhex(), sent.toByteArray())
    }

    @Test fun authenticationFailureNeverVerifiesItsAddressButDoesNotSuppressAnIndependentOffer() {
        val sent = ByteArrayOutputStream()
        val outcome = AutomaticRouteSetup.Outcome()
        var published: List<SavedConnection>? = null
        outcome.record(exchange = {
            AutomaticRouteSetup.join(ByteArrayInputStream("520201C0A81408BDAB0264401002BDAB44".unhex()),
                sent, PairingCancellation(), open = { emptyList() }, probe = { route, _ ->
                    if (route.mode == PairingMode.LAN) throw ConnectionRejected()
                })
        }, publish = { published = it })
        assertEquals(Status.AUTHENTICATION_REJECTED, outcome.checks?.status(PairingMode.LAN))
        assertEquals(Status.VERIFIED, outcome.checks?.status(PairingMode.TAILSCALE))
        assertEquals(listOf(SavedConnection(PairingMode.TAILSCALE, "100.64.16.2", 48555)), published)
        assertEquals(published, outcome.saved)
        assertArrayEquals("520044".unhex(), sent.toByteArray())
    }

    @Test fun privateOfferIsProbedWhileLanIsStillInFlight() {
        val lanStarted = CountDownLatch(1)
        val privateProbed = CountDownLatch(1)
        val sent = ByteArrayOutputStream()
        val verified = AutomaticRouteSetup.join(ByteArrayInputStream("520201C0A81408BDAB0264401002BDAB44".unhex()),
            sent, PairingCancellation(), open = { emptyList() }, probe = { route, _ ->
                when (route.mode) {
                    PairingMode.LAN -> {
                        lanStarted.countDown()
                        assertTrue("The LAN check must not delay the private check", privateProbed.await(2, SECONDS))
                    }
                    PairingMode.TAILSCALE -> {
                        assertTrue(lanStarted.await(2, SECONDS))
                        privateProbed.countDown()
                    }
                }
            })
        assertEquals(listOf(PairingMode.LAN, PairingMode.TAILSCALE), verified.verified.map { it.mode })
        assertArrayEquals("520044".unhex(), sent.toByteArray())
    }

    @Test fun stalledLanSocketReachesItsDeadlineWithoutLosingThePrivateOffer() {
        ServerSocket(0, 1, InetAddress.getLoopbackAddress()).use { listener ->
            listener.soTimeout = 2_000
            val ready = CountDownLatch(1)
            val task = FutureTask {
                AutomaticRouteSetup.join(ByteArrayInputStream("520201C0A81408BDAB0264401002BDAB44".unhex()),
                    ByteArrayOutputStream(), PairingCancellation(), open = { emptyList() }, probe = { route, child ->
                        if (route.mode == PairingMode.LAN) {
                            Socket(listener.inetAddress, listener.localPort).use { stalled ->
                                child.run(stalled, 500, ::ConnectionUnavailable) {
                                    ready.countDown()
                                    stalled.inputStream.read()
                                }
                            }
                        } else {
                            assertTrue(ready.await(2, SECONDS))
                        }
                    })
            }
            Thread(task).apply { isDaemon = true; start() }
            listener.accept().use { peer ->
                peer.soTimeout = 2_000
                assertEquals(-1, peer.inputStream.read())
                val checked = task.get(2, SECONDS)
                assertEquals(Status.UNAVAILABLE, checked.status(PairingMode.LAN))
                assertEquals(Status.VERIFIED, checked.status(PairingMode.TAILSCALE))
            }
        }
    }

    @Test fun cancelClosesBothProbeSocketsWithoutPublishingOrSendingDone() {
        val cancellation = PairingCancellation()
        val connected = CountDownLatch(2)
        val retired = CountDownLatch(2)
        val sent = ByteArrayOutputStream()
        val outcome = AutomaticRouteSetup.Outcome()
        ServerSocket(0, 2, InetAddress.getLoopbackAddress()).use { listener ->
            listener.soTimeout = 2_000
            val task = FutureTask {
                outcome.record(exchange = {
                    AutomaticRouteSetup.join(ByteArrayInputStream("520201C0A81408BDAB0264401002BDAB44".unhex()),
                        sent, cancellation, open = { emptyList() }, probe = { _, child ->
                            val probe = Socket(listener.inetAddress, listener.localPort)
                            try {
                                child.run(probe, 10_000, ::ConnectionUnavailable) {
                                    connected.countDown()
                                    probe.inputStream.read()
                                }
                            } finally {
                                assertTrue(probe.isClosed)
                                retired.countDown()
                            }
                        })
                }, publish = { error("cancelled exchange must not publish") })
            }
            Thread(task).apply { isDaemon = true; start() }
            try {
                listener.accept().use { first ->
                    listener.accept().use { second ->
                        first.soTimeout = 2_000
                        second.soTimeout = 2_000
                        assertTrue(connected.await(2, SECONDS))
                        cancellation.cancel()
                        assertEquals(-1, first.inputStream.read())
                        assertEquals(-1, second.inputStream.read())
                    }
                }
                assertTrue(retired.await(2, SECONDS))
                assertTrue(assertThrows(ExecutionException::class.java) { task.get(2, SECONDS) }.cause is CancellationException)
                assertFalse(outcome.completed)
                assertArrayEquals("5200".unhex(), sent.toByteArray())
            } finally {
                cancellation.cancel()
            }
        }
    }
}
