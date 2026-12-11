package com.everyonesoftware.clover.service.pairing

import java.util.concurrent.CompletableFuture
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledFuture
import java.util.concurrent.ScheduledThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.locks.ReentrantLock
import kotlin.concurrent.withLock

internal class OverviewListener(val finished: CompletableFuture<Unit>, private val release: () -> Unit) : AutoCloseable {
    override fun close() = release()
}

/** One scoped listener and recovery lifetime. Nothing in this object is durable. */
internal class ForegroundOverview(val maintainRoutes: Boolean = false) {
    private val active = AtomicBoolean(true)
    private val listeners = mutableSetOf<OverviewListener>()
    private val offers = mutableMapOf<OverviewListener, () -> SavedConnection?>()
    private val resources = mutableSetOf<AutoCloseable>()
    val lanRecovery = CompletableFuture<LanRecovery?>()
    // Give an already-waiting retirement priority over later replies.
    private val publication = ReentrantLock(true)
    private var hardwareAllowed = true
    private var hardwareEpoch = 0L
    val isOpen: Boolean get() = active.get()

    /** Final foreground check and bounded frame write share the retirement gate. */
    fun publish(answer: () -> Unit) = publication.withLock {
        if (!isOpen) throw ConnectionRejected()
        answer()
    }

    fun allowHardware(allowed: Boolean) = publication.withLock {
        if (hardwareAllowed != allowed) {
            hardwareAllowed = allowed
            hardwareEpoch++
        }
    }

    fun hardwareGrant(): Long? = publication.withLock { hardwareEpoch.takeIf { isOpen && hardwareAllowed } }

    fun own(listener: OverviewListener, offer: (() -> SavedConnection?)? = null) {
        val adopted = publication.withLock {
            if (!isOpen || listener.finished.isDone) false else {
                listeners.add(listener)
                if (offer != null) offers[listener] = offer
                true
            }
        }
        if (!adopted) {
            listener.close()
            return
        }
        listener.finished.whenComplete { _, _ ->
            publication.withLock { listeners.remove(listener); offers.remove(listener) }
        }
    }

    fun ownedOffers(): List<SavedConnection> {
        val snapshot = publication.withLock {
            if (!isOpen) return emptyList()
            offers.filterKeys { !it.finished.isDone }.values.toList()
        }
        return snapshot.mapNotNull { it() }
    }

    fun ownResource(resource: AutoCloseable): Boolean {
        val adopted = publication.withLock { isOpen && resources.add(resource) }
        if (!adopted) resource.close()
        return adopted
    }

    /** One batch at a time. A replacement scope starts at the quick cadence again. */
    fun startRecovery(work: (PairingCancellation) -> Unit) {
        val lifetime = PairingCancellation()
        val gate = Any()
        var scheduled: ScheduledFuture<*>? = null
        val batch = object : Runnable {
            private var step = 0
            override fun run() {
                if (!isOpen) return
                try {
                    lifetime.withChild(work)
                } finally {
                    synchronized(gate) {
                        if (maintainRoutes && isOpen) {
                            scheduled = recoveryIo.schedule(this, recoveryDelaySeconds[step], TimeUnit.SECONDS)
                            step = minOf(step + 1, recoveryDelaySeconds.lastIndex)
                        }
                    }
                }
            }
        }
        if (!ownResource(AutoCloseable {
            synchronized(gate) { scheduled?.cancel(false) }
            lifetime.cancel()
        })) return
        synchronized(gate) {
            if (isOpen) scheduled = recoveryIo.schedule(batch, 0, TimeUnit.SECONDS)
        }
    }

    /** Retire under the write gate, then release descriptors off the UI thread. */
    fun retire(): () -> Unit {
        val retired = publication.withLock {
            active.set(false)
            (listeners.toList() + resources).also { listeners.clear(); offers.clear(); resources.clear() }
        }
        lanRecovery.complete(null)
        return { retired.forEach { runCatching { it.close() } } }
    }

    companion object {
        // Serialize listener release and startup across Activity/service ownership transfers.
        val servingIo = Executors.newSingleThreadExecutor()
        private val recoveryDelaySeconds = longArrayOf(2, 4, 8, 16, 30, 60)
        private val recoveryIo = ScheduledThreadPoolExecutor(2) { work ->
            Thread(work, "clover-overview-recovery").apply { isDaemon = true }
        }.apply { removeOnCancelPolicy = true }
    }
}
