package com.everyonesoftware.clover.service.pairing

import java.io.IOException
import java.util.concurrent.CancellationException
import java.util.concurrent.CompletableFuture

internal enum class PingStatus { READY, RUNNING, COMPLETE, INCOMPLETE, STOPPED, NO_ROUTE, ROUTE_RETIRED, UNAVAILABLE, REJECTED, BUSY }

internal data class PingProgress(val samples: List<Long?>, val status: PingStatus) {
    private val replies = samples.filterNotNull()
    val bestNanos: Long? get() = replies.minOrNull()
    val averageNanos: Double? get() = if (replies.isEmpty()) null else replies.average()
    val unansweredPercent: Int? get() = if (samples.isEmpty()) null else
        (100 * (samples.size - replies.size) + samples.size / 2) / samples.size
}

internal class PingNoReply : IOException("The ping timed out without a reply.")
internal class PingIncomplete : IOException("The paired device replied but the exchange did not complete.")
internal class PingRouteRetired : IOException("The saved LAN path is no longer available.")

internal const val PING_COUNT = 10
private const val INTERVAL_NS = 1_000_000_000L

/** A prepared probe owns one exact saved path for the entire run, including timeout gaps. */
internal fun runPeerPing(cancel: PairingCancellation, prepare: () -> ((PairingCancellation) -> Long)?,
    update: (PingProgress) -> Unit, clock: () -> Long = System::nanoTime,
    wait: (PairingCancellation, Long) -> Unit = { token, delay -> token.awaitUntil(CompletableFuture<Unit>(), delay) }) {
    val samples = mutableListOf<Long?>()
    fun emit(status: PingStatus) {
        cancel.check()
        update(PingProgress(samples.toList(), status))
    }
    try {
        cancel.check()
        val probe = prepare() ?: return emit(PingStatus.NO_ROUTE)
        repeat(PING_COUNT) { index ->
            cancel.check()
            val started = clock()
            val sample = try { cancel.withChild(probe) } catch (_: PingNoReply) { null }
            cancel.check()
            samples.add(sample)
            val last = index == PING_COUNT - 1
            emit(if (last) PingStatus.COMPLETE else PingStatus.RUNNING)
            if (!last) {
                val remaining = INTERVAL_NS - (clock() - started)
                if (remaining > 0) wait(cancel, (remaining + 999_999L) / 1_000_000L)
            }
        }
    } catch (_: CancellationException) {
        // The owner retires the run and its UI, not an unanswered sample.
    } catch (failure: IOException) {
        val status = when (failure) {
            is PingRouteRetired -> PingStatus.ROUTE_RETIRED
            is PingIncomplete -> PingStatus.INCOMPLETE
            is ConnectionUnavailable -> PingStatus.UNAVAILABLE
            else -> PingStatus.REJECTED
        }
        if (runCatching { cancel.check() }.isSuccess) update(PingProgress(samples.toList(), status))
    }
}
