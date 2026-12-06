package com.everyonesoftware.clover.service.pairing

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.os.Build
import android.os.ParcelFileDescriptor
import android.os.SystemClock
import android.system.ErrnoException
import android.system.Os
import android.system.OsConstants.*
import android.system.StructPollfd
import androidx.annotation.RequiresApi
import com.everyonesoftware.clover.service.DescriptorIo
import java.io.FileDescriptor
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketTimeoutException
import java.nio.ByteBuffer
import java.util.UUID
import java.util.concurrent.CancellationException
import java.util.concurrent.CompletableFuture
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference

internal data class PeerCandidate(val name: String, val fingerprint: String, val address: InetAddress)
internal data class PeerLanRouteControl(val receiver: Boolean, val local: InetAddress, val remote: InetAddress,
    val checkScope: () -> Unit)

/** Owns discovery and pairing sockets for exactly one foreground Add Device session. */
internal object PeerLanSession {
    const val PORT = 48553
    private const val DISCOVERY = 48554
    private const val MAX_BINDINGS = 4
    private const val MAX_RESULTS = 64
    private const val SESSION_MS = 180_000L
    private data class Endpoint(val network: Network, val device: String, val address: InetAddress, val prefix: Int) {
        fun broadcast(): InetAddress? = if (prefix >= 31) null else InetAddress.getByAddress(
            ByteBuffer.allocate(4).putInt(ByteBuffer.wrap(address.address).int or (-1 ushr prefix)).array())
    }

    fun run(context: Context, identity: DeviceIdentity, known: Set<String>,
        update: (List<String>, List<PeerCandidate>) -> Unit, select: () -> PeerCandidate?,
        confirm: (PairingChallenge) -> Boolean, save: (PairingPeer) -> PairingEnrollment, cancellation: PairingCancellation,
        routes: (PeerLanRouteControl, PairingEnrollment) -> PeerRouteExchange) {
        if (Build.VERSION.SDK_INT < 29) throw IOException("LAN pairing requires Android 10 or later.")
        runLan(context, identity, known, update, select, confirm, save, cancellation, routes)
    }

    @RequiresApi(29)
    private fun runLan(context: Context, identity: DeviceIdentity, known: Set<String>,
        update: (List<String>, List<PeerCandidate>) -> Unit, select: () -> PeerCandidate?,
        confirm: (PairingChallenge) -> Boolean, save: (PairingPeer) -> PairingEnrollment, cancellation: PairingCancellation,
        routes: (PeerLanRouteControl, PairingEnrollment) -> PeerRouteExchange) {
        val connectivity = context.getSystemService(ConnectivityManager::class.java)
        val path = AutomaticLanPath(connectivity, PairingVpn(connectivity))
        val name = PeerLanPackets.displayName(listOf(Build.MANUFACTURER, Build.MODEL).filter { it.isNotBlank() }.distinct().joinToString(" "))
        val pin = sha256(identity.certificate.encoded).hex()
        val opened = mutableListOf<Binding>()
        val gate = Any()
        var requested: PeerCandidate? = null
        var receiving = false
        val result = CompletableFuture<Unit>()
        val uncertainty = AtomicReference<PairingUncertain>()
        val confirmed = CompletableFuture<Unit>()
        val end = SystemClock.elapsedRealtime() + SESSION_MS
        var failure: Throwable? = null
        val executor = Executors.newFixedThreadPool(MAX_BINDINGS * 3 + 1) { work -> Thread(work, "clover-peer-lan").apply { isDaemon = true } }
        try {
            cancellation.check()
            for (endpoint in endpoints(connectivity).take(MAX_BINDINGS)) {
                try { opened += Binding(endpoint) } catch (_: IOException) { } catch (_: ErrnoException) { }
                catch (_: SecurityException) { } catch (_: LinkageError) { }
            }
            if (opened.isEmpty()) throw IOException("No LAN pairing address could be opened. Connect to Wi-Fi or Ethernet and check local network access.")
            val addresses = opened.mapNotNull { it.endpoint.address.hostAddress }
            val local = endpoints(connectivity).map { it.address }.toSet()
            val candidates = linkedMapOf<String, Pair<PeerCandidate, Long>>()
            update(addresses, emptyList())
            fun inScope(endpoint: Endpoint, peer: InetAddress): Boolean = peer !in local &&
                PairingLan.contains(endpoint.address, endpoint.prefix, peer) && path.select(peer)?.let {
                    it.network == endpoint.network && it.device == endpoint.device && it.local == endpoint.address && it.prefix == endpoint.prefix
                } == true
            fun ensure(endpoint: Endpoint, peer: InetAddress) {
                if (!inScope(endpoint, peer)) throw IOException("The LAN pairing address changed or is no longer available.")
            }
            fun exchange(connection: Socket, endpoint: Endpoint, receiver: Boolean, expected: String?,
                session: PairingCancellation, admit: (String) -> Boolean, prompted: () -> Unit = {}) {
                val remote = connection.inetAddress
                lateinit var enrollment: PairingEnrollment
                val control = PeerLanRouteControl(receiver, endpoint.address, remote) { ensure(endpoint, remote) }
                PeerExchange.run(connection, identity, name, receiver, expected, session, admit,
                    confirm = { challenge -> control.checkScope(); prompted(); confirm(challenge) },
                    save = { peer -> control.checkScope(); enrollment = save(peer) },
                    routes = { input, output, phase -> routes(control, enrollment)(input, output, phase) })
            }
            fun report(error: Throwable) {
                if (error is PairingUncertain) uncertainty.compareAndSet(null, error)
                result.completeExceptionally(error)
            }
            fun success() {
                confirmed.complete(Unit)
                result.complete(Unit)
            }
            cancellation.withChildren(opened.size + 1) { workers ->
                for ((index, binding) in opened.withIndex()) {
                    val endpoint = binding.endpoint
                    executor.execute {
                        val bytes = ByteArray(PeerLanPackets.SIZE + 1)
                        try {
                            while (!result.isDone) {
                                cancellation.check()
                                val packet = receive(binding.discovery, bytes) ?: continue
                                if (!inScope(endpoint, packet.address)) continue
                                val nonce = PeerLanPackets.readQuery(bytes.copyOf(packet.length)) ?: continue
                                val reply = PeerLanPackets.reply(nonce, name, pin)
                                binding.scanner.send(DatagramPacket(reply, reply.size, packet.address, packet.port))
                            }
                        } catch (_: IOException) { /* A failed interface does not retire the other listeners. */ }
                        catch (_: CancellationException) { }
                    }
                    executor.execute {
                        val bytes = ByteArray(PeerLanPackets.SIZE + 1)
                        try {
                            while (!result.isDone) {
                                cancellation.check()
                                val nonce = UUID.randomUUID()
                                val query = PeerLanPackets.query(nonce)
                                val target = endpoint.broadcast() ?: break
                                binding.scanner.send(DatagramPacket(query, query.size, target, DISCOVERY))
                                val until = SystemClock.elapsedRealtime() + 850
                                while (SystemClock.elapsedRealtime() < until && !result.isDone) {
                                    val packet = receive(binding.scanner, bytes) ?: continue
                                    if (!inScope(endpoint, packet.address)) continue
                                    val (label, digest) = PeerLanPackets.readReply(bytes.copyOf(packet.length), nonce) ?: continue
                                    if (digest == pin || digest in known) continue
                                    synchronized(candidates) {
                                        expire(candidates)
                                        if (digest in candidates || candidates.size < MAX_RESULTS) {
                                            candidates[digest] = PeerCandidate(label, digest, packet.address) to SystemClock.elapsedRealtime()
                                        }
                                    }
                                }
                                Thread.sleep(350)
                            }
                        } catch (_: IOException) { }
                        catch (_: CancellationException) { }
                        catch (_: InterruptedException) { Thread.currentThread().interrupt() }
                    }
                    executor.execute {
                        val parent = workers[index]
                        try {
                            while (!result.isDone) {
                                parent.check()
                                val socket = binding.accept { inScope(endpoint, it) } ?: continue
                                var admitted = false
                                var shown = false
                                socket.use { connection ->
                                    try {
                                        parent.withChild { session ->
                                            exchange(connection, endpoint, receiver = true, expected = null,
                                                session = session, admit = { remote ->
                                                    synchronized(gate) {
                                                        val pending = requested
                                                        if (receiving || remote in known || (pending != null &&
                                                                (pending.fingerprint != remote || pin < remote))) false
                                                        else { receiving = true; admitted = true; true }
                                                    }
                                                }, prompted = { shown = true })
                                        }
                                        success()
                                    } catch (error: PairingUncertain) { report(error) }
                                    catch (error: IOException) { if (shown) report(error) }
                                    catch (error: java.security.GeneralSecurityException) { if (shown) report(error) }
                                    catch (error: CancellationException) { if (shown) report(error) }
                                    finally { if (admitted) synchronized(gate) { receiving = false } }
                                }
                            }
                        } catch (_: ErrnoException) { }
                        catch (_: IOException) { }
                        catch (_: CancellationException) { }
                        catch (error: Exception) { report(error) }
                    }
                }
                val outbound = workers.last()
                var previous = emptyList<PeerCandidate>()
                var queuedChoice: PeerCandidate? = null
                while (!result.isDone) {
                    cancellation.check()
                    if (SystemClock.elapsedRealtime() >= end) throw SocketTimeoutException("Pairing timed out.")
                    val live = synchronized(candidates) {
                        expire(candidates)
                        candidates.values.map { it.first }.sortedWith(compareBy({ it.name }, { it.fingerprint }))
                    }
                    if (live != previous) { previous = live; update(addresses, live) }
                    if (queuedChoice == null) queuedChoice = select()
                    val choice = queuedChoice
                    if (choice != null && choice !in live && !synchronized(gate) { receiving })
                        throw IOException("The selected device is no longer nearby. Open Add Device on both devices and try again.")
                    if (choice != null && choice in live && synchronized(gate) {
                            if (receiving || requested != null) false else { requested = choice; true }
                        }) {
                        queuedChoice = null
                        executor.execute {
                            try {
                                val binding = opened.singleOrNull { inScope(it.endpoint, choice.address) }
                                    ?: throw IOException("The selected device is no longer reachable on the LAN.")
                                val endpoint = binding.endpoint
                                Socket().use { socket ->
                                    outbound.run(socket) {
                                        endpoint.network.bindSocket(socket)
                                        socket.bind(InetSocketAddress(endpoint.address, 0))
                                        socket.connect(InetSocketAddress(choice.address, PORT), 4000)
                                        ensure(endpoint, choice.address)
                                        outbound.withChild { session ->
                                            exchange(socket, endpoint, receiver = false, expected = choice.fingerprint,
                                                session = session, admit = { true })
                                        }
                                    }
                                }
                                success()
                            } catch (error: Exception) {
                                if (error !is PairingUncertain && error !is PairingDeclined && pin > choice.fingerprint && error is IOException) {
                                    try {
                                        outbound.awaitUntil(result, 2000)
                                        // Wait for the winning inbound attempt to finish, not just to be admitted.
                                        while (synchronized(gate) { receiving } && !result.isDone)
                                            outbound.awaitUntil(result, 150)
                                    } catch (_: CancellationException) { }
                                    if (result.isDone) return@execute
                                }
                                report(error)
                            }
                        }
                    }
                    cancellation.awaitUntil(result, 150)
                }
                result.join()
            }
        } catch (error: Exception) {
            failure = if (error is java.util.concurrent.CompletionException) error.cause ?: error else error
        } finally {
            for (binding in opened) binding.close()
            executor.shutdown()
            if (!executor.awaitTermination(8, TimeUnit.SECONDS)) {
                executor.shutdownNow()
                if (!executor.awaitTermination(2, TimeUnit.SECONDS) && failure == null) failure = IOException("LAN pairing did not stop cleanly.")
            }
        }
        if (confirmed.isDone) { cancellation.markEnrollmentConfirmed(); return }
        uncertainty.get()?.let { throw it }
        failure?.let { throw it }
    }

    private fun expire(candidates: MutableMap<String, Pair<PeerCandidate, Long>>) {
        val now = SystemClock.elapsedRealtime()
        candidates.entries.removeIf { now - it.value.second > 3500 }
    }

    @Suppress("DEPRECATION")
    private fun endpoints(connectivity: ConnectivityManager): List<Endpoint> {
        val endpoints = connectivity.allNetworks.flatMap { network ->
            val caps = connectivity.getNetworkCapabilities(network) ?: return@flatMap emptyList()
            if (!caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) ||
                !(caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))) return@flatMap emptyList()
            val link = connectivity.getLinkProperties(network) ?: return@flatMap emptyList()
            val device = link.interfaceName ?: return@flatMap emptyList()
            link.linkAddresses.mapNotNull { addr ->
                if (addr.address !is Inet4Address || addr.prefixLength !in PairingLan.minimumPrefix(addr.address)..31) null
                else Endpoint(network, device, addr.address, addr.prefixLength)
            }
        }
        return endpoints.groupBy { it.device }.values.mapNotNull { it.singleOrNull() }
            .groupBy { it.address }.values.mapNotNull { it.singleOrNull() }
    }

    private fun receive(socket: DatagramSocket, buffer: ByteArray): DatagramPacket? = try {
        DatagramPacket(buffer, buffer.size).also { socket.receive(it) }
    } catch (_: SocketTimeoutException) { null }

    @RequiresApi(29)
    private class Binding(val endpoint: Endpoint) : AutoCloseable {
        private val gate = Any()
        private var tcp: FileDescriptor? = null
        val discovery = DatagramSocket(null)
        val scanner = DatagramSocket(null)
        init {
            try {
                val fd = Os.socket(AF_INET, SOCK_STREAM or SOCK_NONBLOCK or SOCK_CLOEXEC, IPPROTO_TCP)
                tcp = fd
                bindDevice(fd)
                Os.setsockoptInt(fd, SOL_SOCKET, SO_REUSEADDR, 1)
                Os.bind(fd, endpoint.address, PORT)
                Os.listen(fd, 4)
                discovery.reuseAddress = true
                discovery.soTimeout = 200
                ParcelFileDescriptor.fromDatagramSocket(discovery).use {
                    if (DescriptorIo.bindIngressInterface(it.fd, endpoint.device) != 0) throw IOException("Could not scope LAN discovery.")
                }
                discovery.bind(InetSocketAddress(DISCOVERY))
                scanner.broadcast = true
                scanner.soTimeout = 180
                endpoint.network.bindSocket(scanner)
                ParcelFileDescriptor.fromDatagramSocket(scanner).use {
                    if (DescriptorIo.bindIngressInterface(it.fd, endpoint.device) != 0) throw IOException("Could not scope LAN discovery.")
                }
                scanner.bind(InetSocketAddress(endpoint.address, 0))
            } catch (error: Throwable) { close(); throw error }
        }

        private fun bindDevice(fd: FileDescriptor) {
            ParcelFileDescriptor.dup(fd).use {
                if (DescriptorIo.bindIngressInterface(it.fd, endpoint.device) != 0) throw IOException("Could not scope LAN pairing.")
            }
        }

        fun accept(admit: (InetAddress) -> Boolean): Socket? = synchronized(gate) {
            val fd = tcp ?: return@synchronized null
            val poll = StructPollfd().apply { this.fd = fd; events = POLLIN.toShort() }
            if (Os.poll(arrayOf(poll), 100) == 0) return@synchronized null
            if (poll.revents.toInt() and POLLIN == 0) throw IOException("LAN pairing listener stopped.")
            val accepted = try { Os.accept(fd, InetSocketAddress(0)) }
            catch (error: ErrnoException) {
                if (error.errno == EAGAIN || error.errno == EINTR) return@synchronized null
                throw error
            }
            var handedOff = false
            try {
                val remote = (Os.getpeername(accepted) as? InetSocketAddress)?.address ?: return@synchronized null
                if (!admit(remote)) return@synchronized null
                handedOff = true
                adoptLanCheckSocket(accepted, endpoint.address, PORT, remote)
            } finally { if (!handedOff) runCatching { Os.close(accepted) } }
        }

        override fun close() {
            discovery.close()
            scanner.close()
            synchronized(gate) { tcp?.let { runCatching { Os.close(it) } }; tcp = null }
        }
    }
}
