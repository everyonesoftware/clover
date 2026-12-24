package com.everyonesoftware.clover.service.pairing

import android.os.SystemClock
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.ScheduledThreadPoolExecutor
import java.util.concurrent.TimeUnit.MILLISECONDS
import kotlin.random.Random

internal data class RouteHealthPath(val remote: java.net.InetAddress, val scope: AutomaticLanPath.Scope)
internal data class RouteHealthAttempt(val overview: Boolean, val preferred: SavedConnection?, val failures: Int, val manual: Boolean)
internal data class RouteHealthResult(val route: SavedConnection?, val path: RouteHealthPath?,
    val evidence: List<OverviewRouteEvidence>, val reply: OverviewReply? = null, val searching: Boolean = false)
internal data class RouteHealthUpdate(val evidence: List<OverviewRouteEvidence>, val checking: Boolean,
    val retryAt: Long? = null, val lost: Boolean = false, val used: SavedConnection? = null, val reply: OverviewReply? = null)

/** One queued or running job per enrollment. Activities hold only an observer, never a probe timer. */
internal class RouteHealth(private val open: () -> Boolean, private val clock: () -> Long = SystemClock::elapsedRealtime,
    private val workers: ScheduledThreadPoolExecutor = io, private val jitter: () -> Int = { Random.nextInt(0, 101) }) : AutoCloseable {

    private val entries = mutableMapOf<String, Entry>()
    private val observers = mutableMapOf<String, (RouteHealthUpdate) -> Unit>()
    private val diagnostics = mutableMapOf<String, PingLease>()
    private var closed = false
    private var initialized = false

    internal class PingLease(val cancel: PairingCancellation, private val release: (PingLease) -> Unit) : AutoCloseable {
        val ready = CompletableFuture<Unit>()
        override fun close() = release(this)
    }

    private class Entry(val pin: String, val eligible: (SavedConnection, RouteHealthPath) -> Boolean,
        val work: (RouteHealthAttempt, PairingCancellation, (RouteHealthResult) -> Unit) -> Unit) {
        var wake: ScheduledFuture<*>? = null
        var epoch = 0L
        var selection = 0L
        var cancel: PairingCancellation? = null
        var reading = false
        var pendingOverview = false
        var force = false
        var failures = 0
        var nextAt: Long? = null
        var route: SavedConnection? = null
        var path: RouteHealthPath? = null
        var returned: RouteHealthPath? = null
        var lastReceipt = Long.MIN_VALUE
        var lastOutbound = Long.MIN_VALUE
        var evidence = emptyList<OverviewRouteEvidence>()
    }

    @Synchronized fun start(pin: String, eligible: (SavedConnection, RouteHealthPath) -> Boolean = { _, _ -> false },
        work: (RouteHealthAttempt, PairingCancellation, (RouteHealthResult) -> Unit) -> Unit) {
        if (!live() || entries.containsKey(pin)) return
        val entry = Entry(pin, eligible, work).also { entries[pin] = it }
        entry.pendingOverview = pin in observers
        queue(entry, if (entry.pendingOverview) 0 else jitter() * 12L)
    }

    @Synchronized fun ready() {
        if (!live()) return
        initialized = true
        observers.filterKeys { it !in entries }.values.forEach { it(unavailable()) }
    }

    private fun unavailable() = RouteHealthUpdate(emptyList(), checking = !initialized, lost = initialized)

    @Synchronized fun watch(pin: String, listener: (RouteHealthUpdate) -> Unit): AutoCloseable {
        if (!live()) return AutoCloseable {}
        observers[pin] = listener
        entries[pin]?.let { entry ->
            entry.selection++
            entry.pendingOverview = true
            if (entry.cancel == null) queue(entry, 0)
            emit(entry, checking = entry.route == null && entry.failures < 2)
        } ?: listener(unavailable())
        return AutoCloseable {
            synchronized(this) {
                if (observers[pin] !== listener) return@synchronized
                observers.remove(pin)
                entries[pin]?.let { entry ->
                    entry.selection++
                    entry.pendingOverview = false
                    if (entry.reading) entry.cancel?.cancel()
                    if (entry.cancel == null && entry.failures == 0 && entry.route != null) {
                        queue(entry, RouteHealthSchedule.delay(0, false, jitter()))
                    }
                }
            }
        }
    }

    @Synchronized fun retry(pin: String) {
        if (!live()) return
        entries[pin]?.let { entry ->
            if (entry.cancel != null) return
            entry.force = true
            queue(entry, 0)
        }
    }

    @Synchronized fun addressesChanged(pin: String, retiredHost: String?) {
        if (!live()) return
        entries[pin]?.let { entry ->
            entry.selection++
            if (retiredHost != null) {
                entry.evidence = entry.evidence.filterNot { it.route.host == retiredHost }
                if (entry.route?.host == retiredHost || entry.path?.remote?.hostAddress == retiredHost) {
                    entry.route = null
                    entry.path = null
                    entry.returned = null
                }
            }
            entry.force = true
            entry.cancel?.cancel()
            if (entry.cancel == null) queue(entry, 0)
        }
    }

    /** Wait for the current peer job to drain; do not occupy a periodic worker during a manual run. */
    @Synchronized fun holdForPing(pin: String, cancel: PairingCancellation): PingLease? {
        if (!live() || pin in diagnostics) return null
        val lease = PingLease(cancel) { releasePing(pin, it) }
        diagnostics[pin] = lease
        val entry = entries[pin]
        entry?.wake?.cancel(false)
        if (entry?.cancel == null) lease.ready.complete(Unit)
        return lease
    }

    @Synchronized private fun releasePing(pin: String, lease: PingLease) {
        if (diagnostics[pin] !== lease) return
        diagnostics.remove(pin)
        entries[pin]?.takeIf { it.cancel == null }?.let { entry ->
            val visible = pin in observers
            queue(entry, if (entry.force || (visible && entry.pendingOverview)) 0 else
                (entry.nextAt?.minus(clock()) ?: 0L).coerceAtLeast(0))
        }
    }

    /** Not an outbound proof and never clears a local failure. The caller checked trust and exact ingress. */
    @Synchronized fun receipt(pin: String, path: RouteHealthPath) {
        if (!live()) return
        entries[pin]?.takeIf { it.failures == 0 && it.path == path }?.let {
            it.returned = path
            it.lastReceipt = clock()
        }
    }

    private fun live() = !closed && open()

    private fun queue(entry: Entry, delay: Long) {
        if (!live()) return
        entry.wake?.cancel(false)
        val epoch = ++entry.epoch
        entry.nextAt = clock() + delay
        if (entry.pin in diagnostics) return
        entry.wake = workers.schedule({ run(entry, epoch) }, delay, MILLISECONDS)
    }

    private fun run(entry: Entry, epoch: Long) {
        val selection: Long
        val cancel = PairingCancellation()
        fun canDefer(now: Long) = !entry.force && RouteHealthSchedule.defer(now, entry.lastOutbound, entry.lastReceipt,
            entry.path, entry.returned, entry.pin in observers, entry.failures)
        val candidate = synchronized(this) {
            if (!live() || entry.epoch != epoch || entry.cancel != null || entry.pin in diagnostics) return
            if (canDefer(clock())) checkNotNull(entry.route) to checkNotNull(entry.path) else null
        }
        // Trust/disk/scope reads must never run under the scheduler gate (inbound takes trust first).
        val stillSaved = candidate?.let { (route, path) -> runCatching { entry.eligible(route, path) }.getOrDefault(false) } == true
        val attempt = synchronized(this) {
            if (!live() || entry.epoch != epoch || entry.cancel != null || entry.pin in diagnostics) return
            val visible = entry.pin in observers
            val now = clock()
            if (stillSaved && candidate == (entry.route to entry.path) && canDefer(now)) {
                queue(entry, minOf(15_000, entry.lastOutbound + RouteHealthSchedule.OUTBOUND_CEILING - now))
                return
            }
            selection = entry.selection
            val manual = entry.force
            // A deliberate read can use a legacy saved peer even when v2-only health has failed.
            val read = !manual && entry.pendingOverview && visible
            if (read) entry.pendingOverview = false
            entry.force = false
            entry.cancel = cancel
            entry.reading = read
            entry.nextAt = null
            // Do not replace Verified with Checking on every routine healthy exchange.
            if (manual || entry.failures > 0 || entry.route == null) emit(entry, checking = true)
            RouteHealthAttempt(read, entry.route, entry.failures, manual)
        }
        try {
            entry.work(attempt, cancel) { result ->
                if (result.searching) progress(entry, cancel, selection, result)
                else finish(entry, cancel, selection, result)
            }
        } catch (_: Exception) {
            // Enrollments, scopes and addresses can retire underneath a worker.
        } finally {
            finish(entry, cancel, selection, null)
        }
    }

    @Synchronized private fun progress(entry: Entry, cancel: PairingCancellation, selection: Long, result: RouteHealthResult) {
        if (!live() || entry.cancel !== cancel || selection != entry.selection || result.reply == null ||
            runCatching { cancel.check() }.isFailure) return
        // Publish the already verified snapshot without releasing the peer's worker slot
        // or letting later probes change the route named as the source of these readings.
        observers[entry.pin]?.invoke(RouteHealthUpdate(result.evidence, checking = true, used = result.route, reply = result.reply))
    }

    @Synchronized private fun finish(entry: Entry, cancel: PairingCancellation, selection: Long, result: RouteHealthResult?) {
        if (!live() || entry.cancel !== cancel) return
        entry.cancel = null
        entry.reading = false
        val visible = entry.pin in observers
        val now = clock()
        val cancelled = runCatching { cancel.check() }.exceptionOrNull() is java.util.concurrent.CancellationException
        val previous = entry.route
        if (!cancelled) {
            if (result != null) {
                val previousRows = entry.evidence.associateBy { it.route }
                // A discovery round with no hint did not test the saved path.
                entry.evidence = result.evidence.map { row ->
                    if (row.health == OverviewRouteHealth.NEVER_VERIFIED) previousRows[row.route] ?: row else row
                }
            }
            if (result?.route != null) {
                val changed = entry.failures >= 2 || previous != result.route
                entry.route = result.route
                entry.path = result.path
                entry.lastOutbound = now
                entry.failures = 0
                if (entry.returned != result.path) entry.returned = null
                if (visible && changed && result.reply == null) entry.pendingOverview = true
                if (selection == entry.selection && result.reply != null) entry.pendingOverview = false
            } else {
                // Keep alternating saved-path checks and independent rediscovery at the slow cadence.
                entry.failures = if (entry.failures == 11) 10 else entry.failures + 1
                entry.returned = null

            }
        }
        val delay = if (entry.force || (entry.pendingOverview && visible)) 0L
            else RouteHealthSchedule.delay(entry.failures, visible, jitter())
        queue(entry, delay)
        emit(entry, checking = entry.failures == 1,
            reply = result?.reply.takeIf { !cancelled && selection == entry.selection }, used = result?.route)
        diagnostics[entry.pin]?.ready?.complete(Unit)
    }

    private fun emit(entry: Entry, checking: Boolean = false, reply: OverviewReply? = null, used: SavedConnection? = null) {
        if (!live()) return
        // Protocol/identity rejection is route evidence, not proof of transport loss.
        // In particular, a successful explicit overview remains valid as a snapshot.
        val rejected = entry.evidence.any { it.health == OverviewRouteHealth.REJECTED &&
            (entry.route == null || it.route == entry.route) }
        val lost = entry.failures >= 2 && !rejected && (entry.route == null ||
            entry.evidence.any { it.health == OverviewRouteHealth.UNAVAILABLE })
        val rows = if (entry.failures == 1 || checking) entry.evidence.map { evidence ->
            if (evidence.health in setOf(OverviewRouteHealth.UNAVAILABLE, OverviewRouteHealth.REJECTED) || evidence.route == entry.route) {
                evidence.copy(health = OverviewRouteHealth.SEARCHING)
            } else evidence
        } else entry.evidence
        observers[entry.pin]?.invoke(RouteHealthUpdate(rows, checking, entry.nextAt.takeIf { lost && !checking }, lost, used, reply))
    }

    @Synchronized override fun close() {
        closed = true
        entries.values.forEach { it.wake?.cancel(false); it.cancel?.cancel() }
        diagnostics.values.forEach { it.cancel.cancel() }
        diagnostics.clear()
        entries.clear()
        observers.clear()
    }

    private companion object {
        val io = ScheduledThreadPoolExecutor(4) { work -> Thread(work, "clover-route-health").apply { isDaemon = true } }
            .apply { removeOnCancelPolicy = true }
    }
}
