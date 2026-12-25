package com.everyonesoftware.clover.service.pairing

import android.annotation.TargetApi
import android.os.ParcelFileDescriptor
import android.system.ErrnoException
import android.system.Os
import android.system.OsConstants.*
import android.system.StructPollfd
import androidx.annotation.RequiresApi
import com.everyonesoftware.clover.service.DescriptorIo
import java.io.FileDescriptor
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketAddress
import java.net.SocketException
import java.net.SocketImpl
import java.net.SocketOptions
import java.util.concurrent.CompletableFuture
import java.util.concurrent.SynchronousQueue
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

/** Both the IPv4 destination and the Linux ingress interface must be bound, or no Ready record is sent. */
@RequiresApi(29)
internal class ScopedRouteListener private constructor(
    private val descriptor: FileDescriptor, private val local: InetAddress, private val admitsRemote: (InetAddress) -> Boolean,
    override val route: SavedConnection, private val live: () -> Boolean,
    private val respond: (Socket, (() -> Unit) -> Unit) -> Unit,
    private val requests: ThreadPoolExecutor?,
) : AutomaticRouteEndpoint {
    private val gate = Any()
    private val closed = AtomicBoolean()
    val finished = CompletableFuture<Unit>()
    private val servingFinished = CompletableFuture<Unit>()
    private val active = mutableSetOf<Socket>()
    private var watch: AutoCloseable? = null

    override fun readyRoute(): SavedConnection? = route.takeIf { !closed.get() && live() && !closed.get() }

    private fun serve() {
        try {
            while (!closed.get() && live()) {
                // Serialize access to the listener descriptor with close; no blocking accept under the gate.
                val socket = synchronized(gate) {
                    if (closed.get()) return
                    val poll = StructPollfd().apply { fd = descriptor; events = POLLIN.toShort() }
                    if (Os.poll(arrayOf(poll), 100) == 0) return@synchronized null
                    if (poll.revents.toInt() and POLLIN == 0) throw IOException("Scoped listener stopped.")
                    // API 29 libcore's native accept implementation expects non-null peer storage.
                    val accepted = try { Os.accept(descriptor, InetSocketAddress(0)) }
                    catch (e: ErrnoException) { if (e.errno == EAGAIN || e.errno == EINTR) return@synchronized null; throw e }
                    adoptScopedSocket(accepted, local, route.port, admitsRemote)?.also { active.add(it) }
                } ?: continue
                if (requests == null) handle(socket) else try {
                    requests.execute { handle(socket) }
                } catch (_: java.util.concurrent.RejectedExecutionException) {
                    release(socket)
                }
            }
        } catch (_: Exception) {
            // A disappeared network or OS failure retires this endpoint, not the pairing.
        } finally {
            try { close() }
            finally { servingFinished.complete(Unit) }
        }
    }

    private fun handle(socket: Socket) {
        try {
            if (closed.get() || !live()) return
            respond(socket) { answer ->
                if (closed.get() || !live() || closed.get() || socket.isClosed) throw ConnectionRejected()
                answer()
            }
        } catch (_: IOException) {
            // A rejected request cannot consume the listener.
        } finally { release(socket) }
    }

    private fun release(socket: Socket) {
        synchronized(gate) { active.remove(socket) }
        runCatching { socket.close() }
    }

    override fun close() {
        if (!closed.compareAndSet(false, true)) return
        val subscription = synchronized(gate) {
            active.forEach { runCatching { it.close() } }
            runCatching { Os.close(descriptor) }
            watch.also { watch = null }
        }
        runCatching { subscription?.close() }
        finished.complete(Unit)
    }

    companion object {
        private val workers = listOf(false, true).associateWith { control ->
            PairingMode.entries.associateWith { mode ->
                val purpose = if (control) "refresh" else "check"
                ThreadPoolExecutor(0, 1, 10, TimeUnit.SECONDS, SynchronousQueue()) {
                    Thread(it, "clover-pairing-${mode.name.lowercase()}-$purpose").apply { isDaemon = true }
                }
            }
        }

        private val overviewWorkers = ThreadPoolExecutor(0, 8, 10, TimeUnit.SECONDS, SynchronousQueue()) {
            Thread(it, "clover-device-overview-listener").apply { isDaemon = true }
        }

        private val meshWorkers = ThreadPoolExecutor(0, 2, 10, TimeUnit.SECONDS, SynchronousQueue()) {
            Thread(it, "clover-lan-mesh-listener").apply { isDaemon = true }
        }

        private val pairedLanWorkers = ThreadPoolExecutor(0, 8, 10, TimeUnit.SECONDS, SynchronousQueue()) {
            Thread(it, "clover-paired-lan-listener").apply { isDaemon = true }
        }

        // An approval prompt cannot block the accept loop or routine bundle exchanges.
        private val pairedLanRequests = ThreadPoolExecutor(0, 8, 10, TimeUnit.SECONDS, SynchronousQueue()) {
            Thread(it, "clover-paired-lan-request").apply { isDaemon = true }
        }

        fun openPairedLan(local: InetAddress, device: String, admitsRemote: (InetAddress) -> Boolean, live: () -> Boolean,
            respond: (Socket, (() -> Unit) -> Unit) -> Unit): OverviewListener? =
            openScoped(PairingMode.LAN, local, device, admitsRemote, PairedLanProtocol.PORT, live, null, pairedLanWorkers, respond, pairedLanRequests)
                ?.let { OverviewListener(it.finished.thenCombine(it.servingFinished) { _, _ -> Unit }, it::close) }

        fun openMesh(local: InetAddress, device: String, admitsRemote: (InetAddress) -> Boolean, live: () -> Boolean,
            respond: (Socket, (() -> Unit) -> Unit) -> Unit): OverviewListener? =
            openScoped(PairingMode.LAN, local, device, admitsRemote, LanMeshWire.PORT, live, null, meshWorkers, respond)
                ?.let { endpoint ->
                    // Resource close can finish before the handler exits, or the serve thread can
                    // lose the close CAS and exit while the other closer still owns the resources.
                    OverviewListener(endpoint.finished.thenCombine(endpoint.servingFinished) { _, _ -> Unit }, endpoint::close)
                }

        fun open(mode: PairingMode, local: InetAddress, device: String, remote: InetAddress, port: Int,
            live: () -> Boolean, monitor: ((() -> Unit) -> AutoCloseable)? = null, control: Boolean = false,
            respond: (Socket, (() -> Unit) -> Unit) -> Unit): ScopedRouteListener? =
            if (remote.address.size != 4 || remote.isAnyLocalAddress) null else
                openScoped(mode, local, device, { it == remote }, port, live, monitor, workers.getValue(control).getValue(mode), respond)

        fun openOverview(mode: PairingMode, local: InetAddress, device: String, admitsRemote: (InetAddress) -> Boolean,
            live: () -> Boolean, respond: (Socket, (() -> Unit) -> Unit) -> Unit, logStartup: Boolean = false): OverviewListener? =
            openScoped(mode, local, device, admitsRemote, DeviceOverview.PORT, live, null, overviewWorkers, respond,
                logStartup = logStartup)
                ?.let { OverviewListener(it.finished, it::close) }

        private fun openScoped(mode: PairingMode, local: InetAddress, device: String, admitsRemote: (InetAddress) -> Boolean, port: Int,
            live: () -> Boolean, monitor: ((() -> Unit) -> AutoCloseable)?, executor: ThreadPoolExecutor,
            respond: (Socket, (() -> Unit) -> Unit) -> Unit, requests: ThreadPoolExecutor? = null,
            logStartup: Boolean = false): ScopedRouteListener? {
            var stage = "endpoint"
            fun unavailable(reason: String, errno: Int? = null): ScopedRouteListener? {
                if (logStartup) OverviewStartupLog.failed(stage, reason, errno)
                return null
            }
            if (local.address.size != 4 || local.isAnyLocalAddress || port !in 1..65535) return unavailable("invalid_endpoint")
            var fd: FileDescriptor? = null
            var opening: ScopedRouteListener? = null
            try {
                stage = "scope_check"
                if (!live()) return unavailable("scope_inactive")
                stage = "socket"
                val listener = Os.socket(AF_INET, SOCK_STREAM or SOCK_CLOEXEC or SOCK_NONBLOCK, IPPROTO_TCP)
                fd = listener
                stage = "descriptor_dup"
                val scopeResult = ParcelFileDescriptor.dup(listener).use {
                    stage = "ingress_scope"
                    val result = if (logStartup) DescriptorIo.bindIngressInterfaceDiagnostic(it.fd, device)
                        else DescriptorIo.bindIngressInterface(it.fd, device).toLong()
                    stage = "descriptor_close"
                    result
                }
                if (scopeResult != 0L) {
                    stage = "ingress_scope"
                    // Diagnostic stage codes from descriptor_io.c; other callers still return plain errno.
                    val reason = when (scopeResult ushr 32) {
                        1L -> "setsockopt"
                        2L -> "getsockopt"
                        3L -> "readback_mismatch"
                        4L -> "invalid_input"
                        5L -> "jni_string"
                        else -> "native_errno"
                    }
                    return unavailable(reason, scopeResult.toInt())
                }
                stage = "reuse_address"
                Os.setsockoptInt(listener, SOL_SOCKET, SO_REUSEADDR, 1)
                stage = "bind"
                Os.bind(listener, local, port)
                stage = "scope_after_bind"
                if (!live()) return unavailable("scope_inactive")
                stage = "listen"
                Os.listen(listener, 2)
                stage = "listener_setup"
                val route = SavedConnection(mode, checkNotNull(local.hostAddress), port)
                val endpoint = ScopedRouteListener(listener, local, { it.address.size == 4 && !it.isAnyLocalAddress && admitsRemote(it) },
                    route, live, respond, requests)
                opening = endpoint
                fd = null
                val subscription = monitor?.invoke(endpoint::close)
                synchronized(endpoint.gate) {
                    if (endpoint.closed.get()) {
                        subscription?.close()
                        return unavailable("retired")
                    }
                    endpoint.watch = subscription
                }
                stage = "scope_before_dispatch"
                if (endpoint.readyRoute() == null) return unavailable("scope_inactive")
                stage = "worker_dispatch"
                executor.execute(endpoint::serve)
                opening = null
                if (logStartup) OverviewStartupLog.ready()
                return endpoint
            } catch (e: ErrnoException) {
                return unavailable("os_errno", e.errno)
            } catch (_: Exception) {
                return unavailable("exception")
            } catch (_: LinkageError) {
                return unavailable("linkage_error")
            } finally {
                opening?.close()
                fd?.let { runCatching { Os.close(it) } }
            }
        }
    }
}

/** Adapt only an already accepted descriptor to the public JSSE layered-socket API. */
@RequiresApi(29)
internal fun adoptLanCheckSocket(fd: FileDescriptor, local: InetAddress, port: Int, remote: InetAddress): Socket? =
    adoptScopedSocket(fd, local, port) { it == remote }

@RequiresApi(29)
private fun adoptScopedSocket(fd: FileDescriptor, local: InetAddress, port: Int, admit: (InetAddress) -> Boolean): Socket? {
    var transferred = false
    try {
        val source = Os.getpeername(fd) as? InetSocketAddress ?: return null
        val destination = Os.getsockname(fd) as? InetSocketAddress ?: return null
        if (source.address == null || !admit(source.address) || destination.address != local || destination.port != port) return null
        val socket = AcceptedSocket(AcceptedSocketImpl(fd, source, destination), destination.address)
        socket.connect(source) // Marks the Java wrapper connected; the adapter never initiates a connection.
        transferred = true
        return socket
    } finally {
        if (!transferred) runCatching { Os.close(fd) }
    }
}

private class AcceptedSocket(impl: AcceptedSocketImpl, private val local: InetAddress) : Socket(impl) {
    override fun getLocalAddress(): InetAddress = local
}

@TargetApi(29)
private class AcceptedSocketImpl(descriptor: FileDescriptor, private val source: InetSocketAddress,
    destination: InetSocketAddress) : SocketImpl() {
    init {
        fd = descriptor
        address = source.address
        port = source.port
        localport = destination.port
    }
    private val input = FileInputStream(descriptor)
    private val output = FileOutputStream(descriptor)
    private var readTimeout = 0
    override fun create(stream: Boolean) { if (!stream) throw SocketException("TCP required.") }
    override fun connect(endpoint: SocketAddress?, timeout: Int) {
        if (endpoint != source) throw SocketException("Not the accepted endpoint.")
    }
    override fun connect(host: String?, port: Int) = unsupported()
    override fun connect(address: InetAddress?, port: Int) = unsupported()
    override fun bind(host: InetAddress?, port: Int) = unsupported()
    override fun listen(backlog: Int) = unsupported()
    override fun accept(socket: SocketImpl?) = unsupported()
    override fun getInputStream() = input
    override fun getOutputStream() = output
    override fun available() = input.available()
    override fun sendUrgentData(data: Int) = unsupported()
    override fun close() {
        // Closing the stream wrapper alone does not wake a blocked descriptor operation.
        runCatching { Os.shutdown(fd, SHUT_RDWR) }
        runCatching { Os.close(fd) }
    }
    override fun getOption(option: Int): Any = when (option) {
        SocketOptions.SO_TIMEOUT -> readTimeout
        else -> unsupported()
    }
    override fun setOption(option: Int, value: Any?) {
        when (option) {
            SocketOptions.SO_TIMEOUT -> {
                val millis = value as Int
                try { Os.setsockoptTimeval(fd, SOL_SOCKET, SO_RCVTIMEO, android.system.StructTimeval.fromMillis(millis.toLong())) }
                catch (e: ErrnoException) { throw SocketException(e.message) }
                readTimeout = millis
            }
            else -> unsupported()
        }
    }
    private fun unsupported(): Nothing = throw SocketException("Unsupported operation on accepted socket.")
}
