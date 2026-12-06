package com.everyonesoftware.clover.service.pairing

import android.os.ParcelFileDescriptor
import android.system.ErrnoException
import android.system.Os
import android.system.OsConstants.*
import android.system.StructPollfd
import androidx.annotation.RequiresApi
import com.everyonesoftware.clover.service.DescriptorIo
import java.io.FileDescriptor
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ExecutorService
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/** This port accepts only QR sessions, and only on the interface verified by the kernel. */
@RequiresApi(29)
internal class PeerQrListener private constructor(private val fd: FileDescriptor, val endpoint: PeerQrEndpoint,
    private val bindingIsLive: () -> Boolean, private val scope: (InetAddress) -> (() -> Boolean)?,
    val watchPeer: (InetAddress, () -> Unit) -> AutoCloseable) : AutoCloseable {
    private val gate = Any()
    private val closed = AtomicBoolean()
    private val active = AtomicReference<Pair<Socket, () -> Boolean>?>()

    fun live() = !closed.get() && runCatching(bindingIsLive).getOrDefault(false)

    fun scopeIsLive() = active.get()?.second?.invoke() ?: live()

    fun retireLostScope() {
        if (!scopeIsLive()) close()
    }

    fun serve(exchange: (Socket, () -> Boolean) -> Unit) {
        try {
            while (live()) {
                val accepted = synchronized(gate) {
                    if (closed.get()) return
                    val poll = StructPollfd().apply { this.fd = this@PeerQrListener.fd; events = POLLIN.toShort() }
                    if (Os.poll(arrayOf(poll), 100) == 0) return@synchronized null
                    if (poll.revents.toInt() and POLLIN == 0) return
                    try { Os.accept(fd, InetSocketAddress(0)) }
                    catch (e: ErrnoException) {
                        if (e.errno == EINTR || e.errno == EAGAIN) null else throw e
                    }
                } ?: continue
                var delegated = false
                try {
                    val remote = (Os.getpeername(accepted) as? InetSocketAddress)?.address ?: continue
                    val scoped = scope(remote) ?: continue
                    if (!scoped()) continue
                    delegated = true
                    val socket = adoptLanCheckSocket(accepted, endpoint.address, endpoint.port, remote) ?: continue
                    socket.use {
                        val check = { live() && runCatching(scoped).getOrDefault(false) }
                        active.set(socket to check)
                        try { if (check()) exchange(socket, check) }
                        finally { active.set(null) }
                    }
                } finally {
                    if (!delegated) runCatching { Os.close(accepted) }
                }
            }
        } catch (_: ErrnoException) {
            // Loss of this interface retires this listener, not another bound address.
        } finally {
            close()
        }
    }

    override fun close() {
        if (!closed.compareAndSet(false, true)) return
        active.get()?.let { runCatching { it.first.close() } }
        synchronized(gate) { runCatching { Os.close(fd) } }
    }

    companion object {
        fun open(endpoint: PeerQrEndpoint, device: String, live: () -> Boolean,
            watchPeer: (InetAddress, () -> Unit) -> AutoCloseable = { _, _ -> AutoCloseable {} },
            scope: (InetAddress) -> (() -> Boolean)?): PeerQrListener? {
            var fd: FileDescriptor? = null
            try {
                if (!live()) return null
                val listener = Os.socket(AF_INET, SOCK_STREAM or SOCK_CLOEXEC or SOCK_NONBLOCK, IPPROTO_TCP)
                fd = listener
                ParcelFileDescriptor.dup(listener).use {
                    if (DescriptorIo.bindIngressInterface(it.fd, device) != 0) return null
                }
                Os.setsockoptInt(listener, SOL_SOCKET, SO_REUSEADDR, 1)
                Os.bind(listener, endpoint.address, endpoint.port)
                Os.listen(listener, 4)
                if (!live()) return null
                return PeerQrListener(listener, endpoint, live, scope, watchPeer).also { fd = null }
            } catch (_: Exception) {
                return null
            } catch (_: LinkageError) {
                return null
            } finally {
                fd?.let { runCatching { Os.close(it) } }
            }
        }
    }
}

internal fun runPeerQrWorkers(workers: ExecutorService, result: CompletableFuture<Unit>, stop: () -> Unit,
    hide: () -> Unit, shutdownWaitMs: Long = 12_000, listen: () -> Unit) {
    val failure = try {
        listen()
        null
    } catch (error: Exception) {
        if (error is InterruptedException) Thread.currentThread().interrupt()
        error
    } finally {
        try {
            stop()
            hide()
        } finally {
            workers.shutdown()
            // Socket teardown cannot interrupt a durable write. Keep admission (and the offer)
            // until the worker settles, including after an interrupt of the owning thread.
            var interrupted = false
            try {
                while (!workers.isTerminated) {
                    try { workers.awaitTermination(shutdownWaitMs, TimeUnit.MILLISECONDS) }
                    catch (_: InterruptedException) { interrupted = true }
                }
            } finally { if (interrupted) Thread.currentThread().interrupt() }
        }
    }
    // A claimed exchange owns its final outcome; an earlier cancellation is not proof of no write.
    if (result.isDone) pairingFutureResult { result.get() }
    else if (failure != null) throw failure
}

/** Only a positively classified pre-certificate transport failure permits another address. */
internal fun connectPeerQr(endpoints: List<PeerQrEndpoint>, nowMs: () -> Long, checkCurrent: () -> Unit = {},
    connect: (PeerQrEndpoint, Long) -> Unit) {
    val tails = endpoints.filter { it.mode == PairingMode.TAILSCALE }
    val lan = endpoints.filter { it.mode == PairingMode.LAN }
    val lanEnd = nowMs() + if (tails.isEmpty()) 5_000 else 1_000
    for (endpoint in lan + tails) {
        val limit = if (endpoint.mode == PairingMode.LAN) lanEnd - nowMs() else 5_000L
        if (limit <= 0) continue
        checkCurrent()
        try { connect(endpoint, limit); return } catch (_: ConnectionUnavailable) { }
    }
    checkCurrent()
    throw ConnectionUnavailable()
}
