package com.everyonesoftware.storage.service.pairing

import android.annotation.TargetApi
import android.os.ParcelFileDescriptor
import android.system.ErrnoException
import android.system.Os
import android.system.OsConstants.*
import android.system.StructPollfd
import androidx.annotation.RequiresApi
import com.everyonesoftware.storage.service.DescriptorIo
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
internal class LanRouteListener private constructor(
    private val descriptor: FileDescriptor, private val scope: AutomaticLanPath.Scope, private val remote: InetAddress,
    private val live: () -> Boolean, private val responder: TrustedConnection.Responder,
    private val withTrust: (() -> Unit) -> Unit,
) : AutomaticRouteEndpoint {
    override val route = SavedConnection(PairingMode.LAN, checkNotNull(scope.local.hostAddress), AutomaticRouteSetup.PORT)
    private val gate = Any()
    private val closed = AtomicBoolean()
    val finished = CompletableFuture<Unit>()
    private var active: Socket? = null

    private fun serve() {
        try {
            while (!closed.get() && live()) {
                // Serialize access to the listener descriptor with close; no blocking accept under the gate.
                val socket = synchronized(gate) {
                    if (closed.get()) return
                    val poll = StructPollfd().apply { fd = descriptor; events = POLLIN.toShort() }
                    if (Os.poll(arrayOf(poll), 100) == 0) return@synchronized null
                    if (poll.revents.toInt() and POLLIN == 0) throw IOException("LAN listener stopped.")
                    // API 29 libcore's native accept implementation expects non-null peer storage.
                    val accepted = try { Os.accept(descriptor, InetSocketAddress(0)) }
                    catch (e: ErrnoException) { if (e.errno == EAGAIN || e.errno == EINTR) return@synchronized null; throw e }
                    adoptLanCheckSocket(accepted, scope.local, route.port, remote)?.also { active = it }
                } ?: continue
                try {
                    socket.use {
                        if (!live()) return
                        // The result is useful only if live trust and the exact LAN path still match after mTLS.
                        responder.respond(it) { answer -> withTrust {
                            if (!live() || socket.isClosed) throw ConnectionRejected()
                            answer()
                        } }
                    }
                } catch (_: IOException) {
                    // An invalid/stalled peer never receives a check result or consumes the offer.
                } finally {
                    synchronized(gate) { active = null }
                }
            }
        } catch (_: Exception) {
            // A disappeared network or OS failure retires this endpoint, not the pairing.
        } finally {
            close()
        }
    }

    override fun close() {
        if (!closed.compareAndSet(false, true)) return
        synchronized(gate) {
            active?.let { runCatching { it.close() } }
            runCatching { Os.close(descriptor) }
        }
        finished.complete(Unit)
    }

    companion object {
        private val worker = ThreadPoolExecutor(0, 1, 10, TimeUnit.SECONDS, SynchronousQueue()) {
            Thread(it, "storage-pairing-lan-check").apply { isDaemon = true }
        }

        fun open(lan: AutomaticLanPath, remote: InetAddress, identity: DeviceIdentity, coordinator: PairingPeer,
            allowed: () -> Boolean = { true }, withTrust: (() -> Unit) -> Unit): LanRouteListener? {
            var fd: FileDescriptor? = null
            try {
                val scope = lan.select(remote) ?: return null
                fun live() = allowed() && lan.select(remote) == scope
                val responder = TrustedConnection.Responder(identity.keyManager(serveChecks = true), identity.certificate, coordinator)
                val listener = Os.socket(AF_INET, SOCK_STREAM or SOCK_CLOEXEC or SOCK_NONBLOCK, IPPROTO_TCP)
                fd = listener
                ParcelFileDescriptor.dup(listener).use {
                    if (DescriptorIo.bindIngressInterface(it.fd, scope.device) != 0) return null
                }
                Os.setsockoptInt(listener, SOL_SOCKET, SO_REUSEADDR, 1)
                Os.bind(listener, scope.local, AutomaticRouteSetup.PORT)
                if (!live()) return null
                Os.listen(listener, 2)
                val endpoint = LanRouteListener(listener, scope, remote, ::live, responder, withTrust)
                worker.execute(endpoint::serve)
                fd = null
                return endpoint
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

/** Adapt only an already accepted descriptor to the public JSSE layered-socket API. */
@RequiresApi(29)
internal fun adoptLanCheckSocket(fd: FileDescriptor, local: InetAddress, port: Int, remote: InetAddress): Socket? {
    var transferred = false
    try {
        val source = Os.getpeername(fd) as? InetSocketAddress ?: return null
        val destination = Os.getsockname(fd) as? InetSocketAddress ?: return null
        if (source.address != remote || destination.address != local || destination.port != port) return null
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
