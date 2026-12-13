package com.everyonesoftware.clover.service.pairing

import java.util.concurrent.CompletableFuture
import java.util.concurrent.CountDownLatch
import java.util.concurrent.ScheduledThreadPoolExecutor
import java.util.concurrent.TimeUnit.SECONDS
import org.junit.Assert.*
import org.junit.Test

class PeerPingTest {
    @Test fun onePreparedPathIsSampledTenTimesWithSequentialCadenceAndTimeoutGaps() {
        var now = 0L
        var prepared = 0
        val begins = mutableListOf<Long>()
        val states = mutableListOf<PingProgress>()
        runPeerPing(PairingCancellation(), prepare = {
            prepared++
            { _: PairingCancellation ->
                begins += now
                now += 25_000_000L
                if (begins.size == 2) throw PingNoReply()
                begins.size * 1_000_000L
            }
        }, update = states::add, clock = { now }, wait = { _, millis -> now += millis * 1_000_000L })
        assertEquals(1, prepared)
        assertEquals((0L..9L).map { it * 1_000_000_000L }, begins)
        val result = states.last()
        assertEquals(PingStatus.COMPLETE, result.status)
        assertEquals(listOf(1_000_000L, null) + (3L..10L).map { it * 1_000_000L }, result.samples)
        assertEquals(1_000_000L, result.bestNanos)
        assertEquals(53_000_000.0 / 9, result.averageNanos!!, 0.001)
        assertEquals(10, result.unansweredPercent)
    }

    @Test fun unavailableRoutePathRetirementAndRejectionAreNotTimeouts() {
        for ((failure, expected) in listOf(
            PingRouteRetired() to PingStatus.ROUTE_RETIRED,
            ConnectionUnavailable() to PingStatus.UNAVAILABLE,
            ConnectionRejected() to PingStatus.REJECTED,
        )) {
            val states = mutableListOf<PingProgress>()
            runPeerPing(PairingCancellation(), prepare = { { throw failure } }, update = states::add)
            assertEquals(PingProgress(emptyList(), expected), states.last())
        }
        val states = mutableListOf<PingProgress>()
        runPeerPing(PairingCancellation(), prepare = { null }, update = states::add)
        assertEquals(PingProgress(emptyList(), PingStatus.NO_ROUTE), states.last())
    }

    @Test fun userCancellationDoesNotPublishALateReading() {
        val cancel = PairingCancellation()
        val states = mutableListOf<PingProgress>()
        runPeerPing(cancel, prepare = { { cancel.cancel(); 10L } }, update = states::add)
        assertTrue(states.all { it.samples.isEmpty() })
        assertTrue(states.none { it.status == PingStatus.COMPLETE })
    }

    @Test fun timeoutClassificationDoesNotHideScopeFailureOrMissingCompletion() {
        val diagnostic = ConnectionVerification(diagnostic = true)
        assertTrue(diagnostic.timedOut() is ConnectionUnavailable)
        diagnostic.dialing()
        assertTrue(diagnostic.timedOut() is PingNoReply)
        diagnostic.sawCertificate()
        assertTrue(diagnostic.timedOut() is ConnectionRejected)
        diagnostic.requestingHealth()
        assertTrue(diagnostic.timedOut() is PingNoReply)
        assertTrue(diagnostic.interrupted() is ConnectionRejected)
        diagnostic.receivedHealth()
        assertTrue(diagnostic.timedOut() is PingIncomplete)

        val scheduled = ConnectionVerification()
        scheduled.sawCertificate()
        scheduled.requestingHealth()
        assertTrue(scheduled.timedOut() is ConnectionRejected)
    }

    @Test fun diagnosticWaitsForInFlightPeerAndDefersRetriesWithoutBlockingAnotherPeer() {
        val executor = ScheduledThreadPoolExecutor(2)
        val health = RouteHealth({ true }, { 0L }, executor, { 0 })
        val started = CountDownLatch(1)
        val release = CompletableFuture<Unit>()
        val other = CountDownLatch(1)
        val resumed = CountDownLatch(1)
        try {
            health.start("selected") { _, cancel, _ ->
                if (started.count != 0L) { started.countDown(); cancel.await(release) }
                else resumed.countDown()
            }
            assertTrue(started.await(5, SECONDS))
            val token = PairingCancellation()
            val hold = checkNotNull(health.holdForPing("selected", token))
            hold.use {
                assertFalse(hold.ready.isDone)
                assertNull(health.holdForPing("selected", PairingCancellation()))
                health.start("other") { _, _, _ -> other.countDown() }
                assertTrue(other.await(5, SECONDS))
                release.complete(Unit)
                hold.ready.get(5, SECONDS)
                repeat(4) { health.retry("selected") }
                assertFalse(resumed.await(300, java.util.concurrent.TimeUnit.MILLISECONDS))
            }
            assertTrue(resumed.await(5, SECONDS))
        } finally {
            release.complete(Unit)
            health.close()
            executor.shutdownNow()
        }
    }
}
