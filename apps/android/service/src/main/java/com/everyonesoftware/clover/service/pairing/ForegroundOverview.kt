package com.everyonesoftware.clover.service.pairing

import java.util.concurrent.CompletableFuture
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.locks.ReentrantLock
import kotlin.concurrent.withLock

internal class OverviewListener(val finished: CompletableFuture<Unit>, private val release: () -> Unit) : AutoCloseable {
    override fun close() = release()
}

/** One resumed Devices surface. Nothing in this object is durable. */
internal class ForegroundOverview {
    private val active = AtomicBoolean(true)
    private val listeners = mutableSetOf<OverviewListener>()
    // Give an already-waiting retirement priority over later replies.
    private val publication = ReentrantLock(true)
    val isOpen: Boolean get() = active.get()

    /** Final foreground check and bounded frame write share the retirement gate. */
    fun publish(answer: () -> Unit) = publication.withLock {
        if (!isOpen) throw ConnectionRejected()
        answer()
    }

    fun own(listener: OverviewListener) {
        val adopted = publication.withLock {
            if (!isOpen || listener.finished.isDone) false else {
                listeners.add(listener)
                true
            }
        }
        if (!adopted) {
            listener.close()
            return
        }
        listener.finished.whenComplete { _, _ ->
            publication.withLock { listeners.remove(listener) }
        }
    }

    /** Retire under the write gate, then release descriptors off the UI thread. */
    fun retire(): () -> Unit {
        val retired = publication.withLock {
            active.set(false)
            listeners.toList().also { listeners.clear() }
        }
        return { retired.forEach { runCatching { it.close() } } }
    }
}
