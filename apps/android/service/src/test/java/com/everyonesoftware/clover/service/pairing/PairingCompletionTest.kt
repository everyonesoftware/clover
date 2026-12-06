package com.everyonesoftware.clover.service.pairing

import java.io.IOException
import java.util.concurrent.CancellationException
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.FutureTask
import java.util.concurrent.Semaphore
import java.util.concurrent.TimeUnit.*
import java.util.concurrent.TimeoutException
import org.junit.Assert.*
import org.junit.Test

class PairingCompletionTest {
    @Test fun timedWaitReportsTheOriginalDeclineAndOtherWorkerFailures() {
        for (failure in listOf(PairingDeclined(), PairingUncertain(IllegalStateException()), TimeoutException())) {
            val completed = CompletableFuture<Unit>().apply { completeExceptionally(failure) }
            val actual = assertThrows(failure.javaClass) { PairingCancellation().awaitUntil(completed, 100) }
            assertSame(failure, actual)
        }
    }

    @Test fun timedWaitPreservesCancellationAndIgnoresOnlyItsOwnTimeout() {
        val cancellation = PairingCancellation()
        val pending = CompletableFuture<Unit>()
        cancellation.awaitUntil(pending, 0)
        assertFalse(pending.isDone)
        cancellation.cancel()
        assertThrows(CancellationException::class.java) { cancellation.awaitUntil(pending, 0) }
    }

    @Test fun qrAdmissionOutlivesCleanupDeadlineWhileSaveIsInFlight() {
        val uncertain = PairingUncertain(IOException("Fixture lost final acknowledgement"))
        settleQr(uncertain, hold = true)
    }

    @Test fun qrConfirmedResultWinsOverRacingCancellation() {
        settleQr(null, hold = false)
    }

    private fun settleQr(outcome: PairingUncertain?, hold: Boolean) {
        val admission = Semaphore(1)
        val worker = Executors.newSingleThreadExecutor { work -> Thread(work).apply { isDaemon = true } }
        val saving = CountDownLatch(1)
        val release = CountDownLatch(1)
        val stopped = CountDownLatch(1)
        val result = CompletableFuture<Unit>()
        val host = FutureTask {
            admission.acquire()
            try {
                runCatching {
                    runPeerQrWorkers(worker, result, stop = { stopped.countDown() }, hide = {}, shutdownWaitMs = 10) {
                        worker.execute {
                            saving.countDown()
                            release.await(5, SECONDS)
                            if (outcome == null) result.complete(Unit) else result.completeExceptionally(outcome)
                        }
                        assertTrue(saving.await(5, SECONDS))
                        if (!hold) { release.countDown(); result.get(5, SECONDS) }
                        throw CancellationException()
                    }
                }.exceptionOrNull()
            } finally {
                admission.release()
            }
        }
        Thread(host).apply { isDaemon = true; start() }
        try {
            assertTrue(stopped.await(5, SECONDS))
            if (hold) {
                assertThrows(TimeoutException::class.java) { host.get(150, MILLISECONDS) }
                assertFalse(admission.tryAcquire())
            }
        } finally { release.countDown() }
        assertSame(outcome, host.get(5, SECONDS))
        assertTrue(admission.tryAcquire())
    }
}