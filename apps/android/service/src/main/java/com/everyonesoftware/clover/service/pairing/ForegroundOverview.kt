package com.everyonesoftware.clover.service.pairing

import java.util.concurrent.CompletableFuture
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.locks.ReentrantLock
import kotlin.concurrent.withLock

internal class OverviewListener(val finished: CompletableFuture<Unit>, private val release: () -> Unit) : AutoCloseable {
    override fun close() = release()
}

internal enum class OverviewSharing { UNAVAILABLE, OFF, ON }

/** One resumed Devices surface. Nothing in this object is durable. */
internal class ForegroundOverview(private val availabilityChanged: (ForegroundOverview) -> Unit = {}) {
    private val active = AtomicBoolean(true)
    private val listeners = mutableMapOf<OverviewListener, Set<PairingPeer>>()
    private val grants = mutableMapOf<PairingPeer, Any>()
    // Give a waiting pause/toggle priority over later replies.
    private val consent = ReentrantLock(true)
    val isOpen: Boolean get() = active.get()

    fun setSharing(peer: PairingPeer, allowed: Boolean) = consent.withLock {
        if (!allowed || !canServe(peer)) grants.remove(peer) else grants.getOrPut(peer) { Any() }
        Unit
    }

    fun sharing(peer: PairingPeer): OverviewSharing = consent.withLock {
        when {
            !canServe(peer) -> OverviewSharing.UNAVAILABLE
            grants.containsKey(peer) -> OverviewSharing.ON
            else -> OverviewSharing.OFF
        }
    }

    fun token(peer: PairingPeer): Any? = consent.withLock { grants[peer].takeIf { canServe(peer) } }

    private fun canServe(peer: PairingPeer) = isOpen && listeners.any { (listener, peers) ->
        !listener.finished.isDone && peer in peers
    }

    /** Final grant read and bounded frame write share the revocation gate. No trust, path or inventory I/O here. */
    fun publish(answer: () -> Unit) = consent.withLock {
        if (!isOpen) throw ConnectionRejected()
        answer()
    }

    fun own(listener: OverviewListener, peers: Set<PairingPeer>) {
        val adopted = consent.withLock {
            // Drop grants from finished paths before a newly opened listener can serve them.
            grants.keys.removeAll { !canServe(it) }
            if (!isOpen || listener.finished.isDone) false else {
                listeners[listener] = peers
                true
            }
        }
        if (!adopted) {
            listener.close()
            return
        }
        listener.finished.whenComplete { _, _ ->
            val removed = consent.withLock {
                val removed = listeners.remove(listener) != null
                grants.keys.removeAll { !canServe(it) }
                removed
            }
            if (removed) availabilityChanged(this)
        }
        availabilityChanged(this)
    }

    /** Retire under the write gate, then release descriptors off the UI thread. */
    fun retire(): () -> Unit {
        val retired = consent.withLock {
            active.set(false)
            grants.clear()
            listeners.keys.toList().also { listeners.clear() }
        }
        return { retired.forEach { runCatching { it.close() } } }
    }
}
