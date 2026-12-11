package com.everyonesoftware.clover.service.pairing

import com.everyonesoftware.clover.service.pairing.AutomaticRouteSetup.Status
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
    @Test fun mixedReadyKeepsLanAndTheFixedHintIsZero() {
        val sent = ByteArrayOutputStream()
        val route = SavedConnection(PairingMode.LAN, "192.168.20.8", 48555)
        val result = AutomaticRouteSetup.peer(
            ByteArrayInputStream("4864401002520201C0A81408BDAB0264401002BDAB44".unhex()),
            sent, PairingCancellation(), receiver = false, open = { emptyList() },
            probe = { candidate, _ -> assertEquals(route, candidate) }, checkControl = {})
        assertEquals(listOf(route), result.verified)
        assertArrayEquals("4800000000520044".unhex(), sent.toByteArray())
    }

    @Test fun reservedReadyRecordMustStillUseTheFixedCheckPort() {
        val sent = ByteArrayOutputStream()
        assertThrows(IOException::class.java) {
            AutomaticRouteSetup.peer(ByteArrayInputStream("480000000052010264401002BDAC44".unhex()),
                sent, PairingCancellation(), receiver = false, open = { emptyList() },
                probe = { _, _ -> error("reserved routes are never probed") }, checkControl = {})
        }
        assertArrayEquals("4800000000".unhex(), sent.toByteArray())
    }

    private data class FixtureBinding(val local: String, val adapter: String)

    private fun assertEnrollmentScopedOffer(expected: Status, readyAddress: String, available: FixtureBinding) {
        val enrollmentRemote = InetAddress.getByAddress("C0A81408".unhex())
        val enrollmentBinding = FixtureBinding("192.168.20.9", "wlan0")
        var lookedUp = false
        var dialed = false
        val sent = ByteArrayOutputStream()
        val result = AutomaticRouteSetup.peer(
            ByteArrayInputStream("4800000000520101${readyAddress}BDAB44".unhex()), sent,
            PairingCancellation(), receiver = false, open = { emptyList() }, probe = { route, _ ->
                selectPeerProbeScope(route, enrollmentRemote, select = {
                    lookedUp = true
                    available
                }, matchesEnrollment = { it == enrollmentBinding })
                dialed = true
            }, checkControl = {})
        assertEquals(expected, result.status(PairingMode.LAN))
        assertEquals(readyAddress == "C0A81408", lookedUp)
        assertEquals(expected == Status.VERIFIED, dialed)
        assertArrayEquals("4800000000520044".unhex(), sent.toByteArray())
    }

    @Test fun peerSetupDoesNotDialAnotherOnLinkPeer() =
        assertEnrollmentScopedOffer(Status.UNAVAILABLE, "C0A81407", FixtureBinding("192.168.20.9", "wlan0"))

    @Test fun peerSetupDoesNotDialFromAnotherSourceAddress() =
        assertEnrollmentScopedOffer(Status.UNAVAILABLE, "C0A81408", FixtureBinding("192.168.20.10", "wlan0"))

    @Test fun peerSetupDoesNotDialThroughAnotherAdapterAtTheSameAddress() =
        assertEnrollmentScopedOffer(Status.UNAVAILABLE, "C0A81408", FixtureBinding("192.168.20.9", "eth0"))

    @Test fun peerSetupProbesTheExactEnrollmentPath() =
        assertEnrollmentScopedOffer(Status.VERIFIED, "C0A81408", FixtureBinding("192.168.20.9", "wlan0"))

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

    @Test fun cancelClosesTheProbeWithoutPublishingOrSendingDone() {
        val cancellation = PairingCancellation()
        val connected = CountDownLatch(1)
        val retired = CountDownLatch(1)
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
                    run {
                        first.soTimeout = 2_000
                        assertTrue(connected.await(2, SECONDS))
                        cancellation.cancel()
                        assertEquals(-1, first.inputStream.read())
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
