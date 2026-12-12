package com.everyonesoftware.clover.service.pairing

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CountDownLatch
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.ScheduledThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

class RouteHealthScheduleTest {
    @Test fun visibleAndUnattendedCadencesConfirmAndBackOff() {
        fun delay(failures: Int, visible: Boolean) = RouteHealthSchedule.delay(failures, visible, 0)
        assertEquals(60_000L, delay(0, false))
        assertEquals(5_000L, delay(0, true))
        assertEquals(listOf(250L, 1_000L, 2_000L, 5_000L, 10_000L), (1..5).map { delay(it, false) })
        assertEquals(60_000L, delay(10, false))
        assertEquals(10_000L, delay(10, true))
    }

    @Test fun incomingRoundTripOnlyDefersIdleOnThePreviouslyProvedPathAndHasAHardCeiling() {
        val path = "exact path"
        assertTrue(RouteHealthSchedule.defer(70_000, 0, 69_999, path, path, false, 0))
        assertFalse(RouteHealthSchedule.defer(70_000, 0, 69_999, path, "other path", false, 0))
        assertFalse(RouteHealthSchedule.defer(70_000, 0, 69_999, null, null, false, 0))
        assertFalse(RouteHealthSchedule.defer(70_000, 0, 69_999, path, path, true, 0))
        assertFalse(RouteHealthSchedule.defer(70_000, 0, 69_999, path, path, false, 1))
        assertFalse(RouteHealthSchedule.defer(119_000, 0, 118_999, path, path, false, 0))
    }

    @Test fun visibleMissConfirmsThenManualRecoveryReadsHardwareOnce() {
        val executor = ScheduledThreadPoolExecutor(2)
        val health = RouteHealth({ true }, { System.nanoTime() / 1_000_000 }, executor, { 0 })
        val route = SavedConnection(PairingMode.LAN, "192.168.20.8", 48556)
        val attempts = LinkedBlockingQueue<RouteHealthAttempt>()
        val updates = LinkedBlockingQueue<RouteHealthUpdate>()
        val recovered = AtomicBoolean()
        val reading = OverviewReply.Snapshot(DeviceHardware(model = "Fresh hardware"))
        try {
            health.watch("selected") { updates.add(it) }.use {
                health.start("selected") { attempt, _, publish ->
                    attempts.add(attempt)
                    val reachable = recovered.get()
                    publish(RouteHealthResult(route.takeIf { reachable }, null,
                        listOf(OverviewRouteEvidence(route, if (reachable) OverviewRouteHealth.VERIFIED else OverviewRouteHealth.UNAVAILABLE)),
                        reading.takeIf { reachable && attempt.overview }))
                }
                assertTrue(checkNotNull(attempts.poll(3, TimeUnit.SECONDS)).overview)
                assertEquals(1, checkNotNull(attempts.poll(3, TimeUnit.SECONDS)).failures)
                val lost = generateSequence { updates.poll(3, TimeUnit.SECONDS) }.first { it.lost && it.retryAt != null }
                assertEquals(OverviewRouteHealth.UNAVAILABLE, lost.evidence.single().health)
                recovered.set(true)
                health.retry("selected")
                assertTrue(checkNotNull(attempts.poll(3, TimeUnit.SECONDS)).manual)
                assertTrue(checkNotNull(attempts.poll(3, TimeUnit.SECONDS)).overview)
                val snapshot = generateSequence { updates.poll(3, TimeUnit.SECONDS) }.first { it.reply != null }
                assertEquals(reading, snapshot.reply)
                assertEquals(null, snapshot.retryAt)
                // A manual check on an already healthy route is not another inventory request.
                health.retry("selected")
                assertFalse(checkNotNull(attempts.poll(3, TimeUnit.SECONDS)).overview)
            }
        } finally {
            health.close()
            executor.shutdownNow()
        }
    }

    @Test fun coalescesRepeatedRetriesAndLetsOtherPeersStartWhileOneIsHeld() {
        val executor = ScheduledThreadPoolExecutor(2)
        val health = RouteHealth({ true }, { System.nanoTime() / 1_000_000 }, executor, { 0 })
        val selected = LinkedBlockingQueue<PairingCancellation>()
        val others = LinkedBlockingQueue<String>()
        val cancelled = CountDownLatch(1)
        try {
            val watch = health.watch("selected") {}
            health.start("selected") { _, cancel, _ ->
                selected.add(cancel)
                try { cancel.await(CompletableFuture<Unit>()) }
                catch (_: java.util.concurrent.CancellationException) { cancelled.countDown() }
            }
            assertTrue(selected.poll(3, TimeUnit.SECONDS) != null)
            repeat(4) { health.retry("selected") }
            listOf("second", "late").forEach { pin ->
                health.start(pin) { _, _, publish ->
                    others.add(pin)
                    publish(RouteHealthResult(SavedConnection(PairingMode.LAN, "192.168.20.8", 48556), null, emptyList()))
                }
            }
            assertEquals(setOf("second", "late"), List(2) { others.poll(3, TimeUnit.SECONDS) }.toSet())
            assertTrue(selected.isEmpty())
            watch.close()
            assertTrue(cancelled.await(3, TimeUnit.SECONDS))
        } finally {
            health.close()
            executor.shutdownNow()
        }
    }

    @Test fun openingInspectorReadsOverviewDespiteEstablishedHealthFailures() {
        val executor = ScheduledThreadPoolExecutor(1)
        val health = RouteHealth({ true }, { System.nanoTime() / 1_000_000 }, executor, { 0 })
        val attempts = LinkedBlockingQueue<RouteHealthAttempt>()
        val updates = LinkedBlockingQueue<RouteHealthUpdate>()
        val legacy = SavedConnection(PairingMode.LAN, "192.168.20.8", 48556)
        val transportLost = AtomicBoolean()
        try {
            health.start("legacy") { attempt, _, publish ->
                attempts.add(attempt)
                publish(if (attempt.overview) RouteHealthResult(legacy, null,
                    listOf(OverviewRouteEvidence(legacy, OverviewRouteHealth.VERIFIED)), OverviewReply.InventoryUnavailable)
                else RouteHealthResult(null, null, listOf(OverviewRouteEvidence(legacy, when {
                    !attempt.manual && attempt.failures >= 2 && attempt.failures % 2 == 0 -> OverviewRouteHealth.NEVER_VERIFIED
                    transportLost.get() -> OverviewRouteHealth.UNAVAILABLE
                    else -> OverviewRouteHealth.REJECTED
                }))))
            }
            repeat(2) { assertFalse(checkNotNull(attempts.poll(3, TimeUnit.SECONDS)).overview) }
            health.watch("legacy", updates::add).use {
                assertTrue("Explicit read must survive health failures", checkNotNull(attempts.poll(3, TimeUnit.SECONDS)).overview)
                assertEquals(OverviewReply.InventoryUnavailable,
                    generateSequence { updates.poll(3, TimeUnit.SECONDS) }.first { it.reply != null }.reply)
                health.retry("legacy")
                assertFalse(checkNotNull(attempts.poll(3, TimeUnit.SECONDS)).overview)
                assertFalse(checkNotNull(attempts.poll(3, TimeUnit.SECONDS)).overview)
                val rejection = generateSequence { updates.poll(3, TimeUnit.SECONDS) }
                    .first { !it.checking && it.evidence.singleOrNull()?.health == OverviewRouteHealth.REJECTED }
                assertFalse("Health rejection must not invalidate independently authenticated hardware", rejection.lost)
                assertEquals(null, rejection.retryAt)
                assertEquals(2, checkNotNull(attempts.poll(3, TimeUnit.SECONDS)).failures)
                val noHint = generateSequence { updates.poll(3, TimeUnit.SECONDS) }.first { !it.checking }
                assertEquals(OverviewRouteHealth.REJECTED, noHint.evidence.single().health)
                assertFalse(noHint.lost)
                transportLost.set(true)
                health.retry("legacy")
                val unavailable = generateSequence { updates.poll(3, TimeUnit.SECONDS) }.first { it.lost && !it.checking }
                assertEquals(OverviewRouteHealth.UNAVAILABLE, unavailable.evidence.single().health)
            }
        } finally {
            health.close()
            executor.shutdownNow()
        }
    }
}
