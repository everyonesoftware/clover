package com.everyonesoftware.clover.service.pairing

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.nsd.NsdManager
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

internal enum class LanDiscoveryMethod { BROADCAST, MDNS }
internal data class PeerCandidate(val name: String, val fingerprint: String, val address: InetAddress,
    val methods: Set<LanDiscoveryMethod> = emptySet(), val sourceInterface: String? = null) {
    fun sameEndpoint(other: PeerCandidate): Boolean = fingerprint == other.fingerprint && address == other.address &&
        sourceInterface == other.sourceInterface
}
internal data class PeerLanRouteControl(val receiver: Boolean, val local: InetAddress, val remote: InetAddress,
    val checkScope: () -> Unit)

internal class NearbyLanRequest(val peer: PeerCandidate, val rejected: () -> Unit)

private class StaleLanSelection : IOException("The selected device is no longer nearby.")

internal fun <T> uniqueLanEndpoints(endpoints: List<T>, device: (T) -> String, address: (T) -> InetAddress): List<T> =
    endpoints.groupBy(device).values.mapNotNull { it.singleOrNull() }
        .groupBy(address).values.mapNotNull { it.singleOrNull() }

// A unique route to this peer is not enough: another eligible address can make
// the listener's interface ambiguous without changing that route.
internal fun <T> matchesLanEndpoint(endpoint: T, eligible: List<T>, routeMatches: Boolean): Boolean =
    routeMatches && endpoint in eligible

internal fun tryNearbyLanSelection(cancellation: PairingCancellation, pathLive: () -> Boolean, proofLive: () -> Boolean,
    connect: (checkPath: () -> Unit, beforeConnect: () -> Unit) -> Unit): Boolean {
    var started = false
    fun checkPath() {
        val live = pathLive()
        cancellation.check()
        if (!live) throw StaleLanSelection()
    }
    return try {
        if (!proofLive()) return false
        checkPath()
        connect(::checkPath) {
            if (!proofLive()) throw StaleLanSelection()
            // Proof lookup can wait on discovery. Read the live path after it, not before.
            checkPath()
            started = true
        }
        true
    } catch (error: Exception) {
        // A scoped bind can itself fail if the network vanishes between the checks.
        // Never treat failures once TCP starts (including TLS and saves) as stale discovery.
        if (!started && (error is StaleLanSelection ||
                ((error is IOException || error is SecurityException) && !pathLive()))) false else throw error
    }
}

/** Owns discovery and pairing sockets for exactly one foreground Add Device session. */
internal object PeerLanSession {
    const val PORT = 48553
    const val DISCOVERY_PORT = 48554
    private const val MAX_BINDINGS = 4
    private const val MAX_RESULTS = 64
    private const val SESSION_MS = 180_000L
    private data class Endpoint(val network: Network, val device: String, val address: InetAddress, val prefix: Int, val adapter: LanAdapter) {
        fun broadcast(): InetAddress? = if (prefix >= 31) null else InetAddress.getByAddress(
            ByteBuffer.allocate(4).putInt(ByteBuffer.wrap(address.address).int or (-1 ushr prefix)).array())
        fun reading() = LanDiscoveryInterface(device, address.hostAddress.orEmpty(), adapter)
    }

    fun run(context: Context, identity: DeviceIdentity, known: Set<String>,
        update: (LanDiscoverySnapshot, List<PeerCandidate>) -> Unit, select: () -> NearbyLanRequest?,
        manual: () -> ManualLanRequest?,
        confirm: (PairingChallenge) -> Boolean, save: (PairingPeer) -> PairingEnrollment, cancellation: PairingCancellation,
        routes: (PeerLanRouteControl, PairingEnrollment) -> PeerRouteExchange) {
        if (Build.VERSION.SDK_INT < 29) throw IOException("LAN pairing requires Android 10 or later.")
        runLan(context, identity, known, update, select, manual, confirm, save, cancellation, routes)
    }

    fun eligibleInterfaces(context: Context): List<LanDiscoveryInterface> =
        endpoints(context.getSystemService(ConnectivityManager::class.java)).map(Endpoint::reading)

    @RequiresApi(29)
    private fun runLan(context: Context, identity: DeviceIdentity, known: Set<String>,
        update: (LanDiscoverySnapshot, List<PeerCandidate>) -> Unit, select: () -> NearbyLanRequest?,
        manual: () -> ManualLanRequest?,
        confirm: (PairingChallenge) -> Boolean, save: (PairingPeer) -> PairingEnrollment, cancellation: PairingCancellation,
        routes: (PeerLanRouteControl, PairingEnrollment) -> PeerRouteExchange) {
        val connectivity = context.getSystemService(ConnectivityManager::class.java)
        val path = AutomaticLanPath(connectivity, PairingVpn(connectivity))
        val name = PeerLanPackets.displayName(listOf(Build.MANUFACTURER, Build.MODEL).filter { it.isNotBlank() }.distinct().joinToString(" "))
        val pin = sha256(identity.certificate.encoded).hex()
        val opened = mutableListOf<Binding>()
        val progress = LanDiscoveryProgress()
        val gate = Any()
        var requested: PeerCandidate? = null
        var probing = false
        var receiving = false
        val result = CompletableFuture<Unit>()
        val uncertainty = AtomicReference<PairingUncertain>()
        val confirmed = CompletableFuture<Unit>()
        val end = SystemClock.elapsedRealtime() + SESSION_MS
        var failure: Throwable? = null
        val executor = Executors.newFixedThreadPool(MAX_BINDINGS * 4 + 1) { work -> Thread(work, "clover-peer-lan").apply { isDaemon = true } }
        try {
            cancellation.check()
            val eligible = endpoints(connectivity)
            val interfaces = eligible.map(Endpoint::reading)
            if (Build.VERSION.SDK_INT < 34) progress.mdnsState("", MdnsBrowseState.UNSUPPORTED, SystemClock.elapsedRealtime())
            for (endpoint in eligible.take(MAX_BINDINGS)) {
                try {
                    opened += Binding(endpoint)
                    progress.opened(endpoint.reading(), broadcasts = endpoint.prefix < 31)
                } catch (_: IOException) { progress.issue(LanDiscoveryIssue.OPEN) }
                catch (_: ErrnoException) { progress.issue(LanDiscoveryIssue.OPEN) }
                catch (_: SecurityException) { progress.issue(LanDiscoveryIssue.OPEN) }
                catch (_: LinkageError) { progress.issue(LanDiscoveryIssue.OPEN) }
            }
            var previousProgress = progress.snapshot(SystemClock.elapsedRealtime(), interfaces)
            update(previousProgress, emptyList())
            if (opened.isEmpty()) throw IOException("No LAN pairing address could be opened. Connect to Wi-Fi or Ethernet and check local network access.")
            val local = endpoints(connectivity).map { it.address }.toSet()
            val candidates = LanCandidates(MAX_RESULTS)
            fun currentEndpoints(): List<Endpoint> = try { endpoints(connectivity) } catch (_: RuntimeException) { emptyList() }

            fun inScope(endpoint: Endpoint, peer: InetAddress): Boolean = peer !in local &&
                PairingLan.contains(endpoint.address, endpoint.prefix, peer) && path.select(peer)?.let {
                    it.network == endpoint.network && it.device == endpoint.device && it.local == endpoint.address && it.prefix == endpoint.prefix
                } == true
            fun ensure(endpoint: Endpoint, peer: InetAddress) {
                if (!inScope(endpoint, peer)) throw IOException("The LAN pairing address changed or is no longer available.")
            }
            fun exchange(connection: Socket, endpoint: Endpoint, receiver: Boolean, expected: String?,
                session: PairingCancellation, admit: (String) -> Boolean, prompted: () -> Unit = {},
                checkScope: () -> Unit = { ensure(endpoint, connection.inetAddress) }) {
                val remote = connection.inetAddress
                lateinit var enrollment: PairingEnrollment
                val control = PeerLanRouteControl(receiver, endpoint.address, remote, checkScope)
                PeerExchange.run(connection, identity, name, receiver, expected, session, admit,
                    confirm = { challenge -> control.checkScope(); prompted(); confirm(challenge) },
                    save = { peer -> control.checkScope(); enrollment = save(peer) },
                    routes = { input, output, phase -> routes(control, enrollment)(input, output, phase) },
                    checkScope = checkScope)
            }
            fun report(error: Throwable) {
                if (error is PairingUncertain) uncertainty.compareAndSet(null, error)
                result.completeExceptionally(error)
            }
            fun success() {
                confirmed.complete(Unit)
                result.complete(Unit)
            }
            fun connect(binding: Binding, choice: PeerCandidate, outbound: PairingCancellation,
                checkScope: () -> Unit, beforeConnect: () -> Unit = { checkScope(); outbound.check() }, prompted: () -> Unit = {}) {
                val endpoint = binding.endpoint
                Socket().use { socket ->
                    outbound.run(socket) {
                        outbound.check()
                        checkScope()
                        endpoint.network.bindSocket(socket)
                        socket.bind(InetSocketAddress(endpoint.address, 0))
                        beforeConnect()
                        socket.connect(InetSocketAddress(choice.address, PORT), 4000)
                        checkScope()
                        outbound.withChild { session ->
                            exchange(socket, endpoint, receiver = false, expected = choice.fingerprint,
                                session = session, admit = { true }, prompted = prompted, checkScope = checkScope)
                        }
                    }
                }
            }
            fun awaitCompetingInbound(choice: PeerCandidate, outbound: PairingCancellation, error: Exception): Boolean {
                if (error is PairingUncertain || error is PairingDeclined || pin <= choice.fingerprint || error !is IOException) return false
                try {
                    outbound.awaitUntil(result, 2000)
                    while (synchronized(gate) { receiving } && !result.isDone) outbound.awaitUntil(result, 150)
                } catch (_: CancellationException) { }
                return result.isDone
            }
            cancellation.withChildren(opened.size + 1) { workers ->
                if (Build.VERSION.SDK_INT >= 34) {
                    val manager = context.getSystemService(NsdManager::class.java)
                    for (binding in opened) {
                        val endpoint = binding.endpoint
                        fun state(value: MdnsBrowseState) = progress.mdnsState(endpoint.device, value, SystemClock.elapsedRealtime())
                        if (manager == null) { state(MdnsBrowseState.FAILED); continue }
                        val browser = binding.ownDiscovery(ScopedLanMdns(manager, endpoint.network,
                            { binding.isOpen && !result.isDone }, ::state))
                        executor.execute {
                            try {
                                while (!result.isDone && binding.stillOpen(connectivity)) {
                                    cancellation.check()
                                    val hint = browser.nextHint()
                                    if (hint != null && inScope(endpoint, hint.address)) {
                                        val address = hint.address
                                        fun observationLive() = browser.contains(hint)
                                        fun verify() {
                                            cancellation.check()
                                            if (!observationLive() || !binding.matches(currentEndpoints(), path.select(address)))
                                                throw IOException("The scoped mDNS address is no longer available.")
                                        }
                                        try {
                                            binding.withProbeSocket { socket ->
                                                probeManualLan(socket, InetSocketAddress(address, DISCOVERY_PORT), known + pin,
                                                    ::verify, timeoutMs = 500, sent = progress::mdnsProbeSent)?.let {
                                                    progress.mdnsReply()
                                                    candidates.observe(it.copy(sourceInterface = endpoint.device), LanDiscoveryMethod.MDNS,
                                                        SystemClock.elapsedRealtime(), ::observationLive)
                                                }
                                            }
                                        } catch (_: IOException) { /* An mDNS hint can be stale or unreachable. */ }
                                    }
                                    Thread.sleep(if (hint == null) 250 else 300)
                                }
                            } catch (_: CancellationException) { }
                            catch (_: InterruptedException) { Thread.currentThread().interrupt() }
                            catch (_: SecurityException) { binding.releaseDiscovery(browser); if (binding.isOpen) state(MdnsBrowseState.FAILED) }
                            catch (_: LinkageError) { binding.releaseDiscovery(browser); if (binding.isOpen) state(MdnsBrowseState.FAILED) }
                            finally { binding.releaseDiscovery(browser) }
                        }
                    }
                }
                for ((index, binding) in opened.withIndex()) {
                    val endpoint = binding.endpoint
                    executor.execute {
                        val bytes = ByteArray(PeerLanPackets.SIZE + 1)
                        try {
                            while (!result.isDone && binding.isOpen) {
                                cancellation.check()
                                val packet = receive(binding.discovery, bytes) ?: continue
                                if (!binding.isOpen || !inScope(endpoint, packet.address)) continue
                                val nonce = PeerLanPackets.readQuery(bytes.copyOf(packet.length)) ?: continue
                                progress.requestReceived()
                                val reply = PeerLanPackets.reply(nonce, name, pin)
                                binding.scanner.send(DatagramPacket(reply, reply.size, packet.address, packet.port))
                                progress.replySent()
                            }
                        } catch (_: IOException) { if (binding.isOpen) progress.issue(LanDiscoveryIssue.RESPOND) }
                        catch (_: CancellationException) { }
                    }
                    executor.execute {
                        val bytes = ByteArray(PeerLanPackets.SIZE + 1)
                        try {
                            while (!result.isDone && binding.isOpen) {
                                cancellation.check()
                                val nonce = UUID.randomUUID()
                                val query = PeerLanPackets.query(nonce)
                                val target = endpoint.broadcast() ?: break
                                binding.scanner.send(DatagramPacket(query, query.size, target, DISCOVERY_PORT))
                                progress.requestSent(SystemClock.elapsedRealtime(), System.currentTimeMillis())
                                val until = SystemClock.elapsedRealtime() + 850
                                while (SystemClock.elapsedRealtime() < until && !result.isDone && binding.isOpen) {
                                    val packet = receive(binding.scanner, bytes) ?: continue
                                    if (!inScope(endpoint, packet.address)) continue
                                    val (label, digest) = PeerLanPackets.readReply(bytes.copyOf(packet.length), nonce) ?: continue
                                    progress.replyReceived()
                                    if (digest == pin || digest in known) continue
                                    candidates.observe(PeerCandidate(label, digest, packet.address, sourceInterface = endpoint.device),
                                        LanDiscoveryMethod.BROADCAST, SystemClock.elapsedRealtime()) { binding.isOpen }
                                }
                                Thread.sleep(350)
                            }
                        } catch (_: IOException) { if (binding.isOpen) progress.scannerStopped(endpoint.device) }
                        catch (_: CancellationException) { }
                        catch (_: InterruptedException) { Thread.currentThread().interrupt() }
                    }
                    executor.execute {
                        val parent = workers[index]
                        try {
                            while (!result.isDone && binding.isOpen) {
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
                                                        if (receiving || probing || remote in known || (pending != null &&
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
                        } catch (_: ErrnoException) { binding.retireListener(); progress.listenerStopped(endpoint.device) }
                        catch (_: IOException) { binding.retireListener(); progress.listenerStopped(endpoint.device) }
                        catch (_: CancellationException) { }
                        catch (error: Exception) { report(error) }
                    }
                }
                val outbound = workers.last()
                var previous = emptyList<PeerCandidate>()
                var queuedChoice: NearbyLanRequest? = null
                while (!result.isDone) {
                    cancellation.check()
                    if (SystemClock.elapsedRealtime() >= end) throw SocketTimeoutException("Pairing timed out.")
                    val selectPath by lazy(LazyThreadSafetyMode.NONE) { path.snapshot() }
                    val current by lazy(LazyThreadSafetyMode.NONE) { currentEndpoints() }
                    val live = candidates.live(SystemClock.elapsedRealtime()) { peer ->
                        val binding = opened.singleOrNull { it.endpoint.device == peer.sourceInterface && it.isOpen }
                        binding != null && peer.address !in local &&
                            binding.matches(current, selectPath(peer.address))
                    }
                    val readings = progress.snapshot(SystemClock.elapsedRealtime(), interfaces)
                    if (live != previous || readings != previousProgress) {
                        previous = live
                        previousProgress = readings
                        update(readings, live)
                    }
                    manual()?.let { request ->
                        val reserved = synchronized(gate) {
                            if (receiving || probing || requested != null || queuedChoice != null) false
                            else { probing = true; true }
                        }
                        if (!reserved) request.update(ManualLanStatus.UNAVAILABLE)
                        else executor.execute {
                            var choice: PeerCandidate? = null
                            var shown = false
                            var feedback: ManualLanStatus? = null
                            try {
                                val remote = request.target.address
                                val current = currentEndpoints()
                                val scope = path.select(remote) ?: throw IOException("No scoped LAN path.")
                                val binding = opened.singleOrNull { it.matches(current, scope) }
                                    ?: throw IOException("No open LAN listener for this target.")
                                fun verify() {
                                    outbound.check()
                                    val eligible = currentEndpoints()
                                    val live = path.select(remote)
                                    if (!binding.matches(eligible, live) || remote in local || live != scope)
                                        throw IOException("The selected LAN pairing path changed.")
                                }
                                verify()
                                val selected = binding.withProbeSocket { socket ->
                                    probeManualLan(socket, InetSocketAddress(remote, request.target.port), known + pin, ::verify)
                                }
                                if (selected == null) feedback = ManualLanStatus.NO_REPLY
                                else {
                                    choice = selected
                                    synchronized(gate) { requested = selected; probing = false }
                                    request.update(ManualLanStatus.CONNECTING)
                                    outbound.withChild { attempt ->
                                        connect(binding, selected, attempt, ::verify) { shown = true }
                                    }
                                    success()
                                }
                            } catch (error: Exception) {
                                val selected = choice
                                if (selected != null && awaitCompetingInbound(selected, outbound, error)) return@execute
                                if (shown || error is PairingUncertain) report(error)
                                else if (error !is CancellationException) feedback = if (selected == null)
                                    ManualLanStatus.UNAVAILABLE else ManualLanStatus.CONNECTION_FAILED
                            } catch (_: LinkageError) {
                                feedback = ManualLanStatus.UNAVAILABLE
                            } finally {
                                synchronized(gate) { probing = false; if (requested === choice) requested = null }
                                if (!result.isDone) feedback?.let(request.update)
                            }
                        }
                    }
                    if (queuedChoice == null) queuedChoice = select()
                    val request = queuedChoice
                    val choice = request?.peer
                    if (request != null && choice != null && synchronized(gate) {
                            if (receiving || probing || requested != null) false else { requested = choice; true }
                        }) {
                        queuedChoice = null
                        executor.execute {
                            var stale = false
                            var shown = false
                            try {
                                outbound.check()
                                val binding = opened.singleOrNull { it.endpoint.device == choice.sourceInterface }
                                stale = binding == null || !outbound.withChild { attempt ->
                                    tryNearbyLanSelection(attempt, pathLive = {
                                        choice.address !in local && binding.matches(currentEndpoints(), path.select(choice.address))
                                    }, proofLive = {
                                        candidates.isSelectable(choice, SystemClock.elapsedRealtime())
                                    }) { checkPath, beforeConnect ->
                                        connect(binding, choice, attempt, checkPath, beforeConnect, prompted = { shown = true })
                                    }
                                }
                                if (!stale) success()
                            } catch (error: Exception) {
                                if (!shown && awaitCompetingInbound(choice, outbound, error)) return@execute
                                report(error)
                            } finally {
                                synchronized(gate) { if (requested === choice) requested = null }
                                if (stale && !result.isDone) request.rejected()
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

    @Suppress("DEPRECATION")
    private fun endpoints(connectivity: ConnectivityManager): List<Endpoint> {
        val endpoints = connectivity.allNetworks.flatMap { network ->
            val caps = connectivity.getNetworkCapabilities(network) ?: return@flatMap emptyList()
            if (!caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) ||
                !(caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))) return@flatMap emptyList()
            val link = connectivity.getLinkProperties(network) ?: return@flatMap emptyList()
            val device = link.interfaceName ?: return@flatMap emptyList()
            val adapter = if (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI)) LanAdapter.WIFI else LanAdapter.ETHERNET
            link.linkAddresses.mapNotNull { addr ->
                if (addr.address !is Inet4Address || addr.prefixLength !in PairingLan.minimumPrefix(addr.address)..31) null
                else Endpoint(network, device, addr.address, addr.prefixLength, adapter)
            }
        }
        return uniqueLanEndpoints(endpoints, Endpoint::device, Endpoint::address)
    }

    private fun receive(socket: DatagramSocket, buffer: ByteArray): DatagramPacket? = try {
        DatagramPacket(buffer, buffer.size).also { socket.receive(it) }
    } catch (_: SocketTimeoutException) { null }

    @RequiresApi(29)
    private class Binding(val endpoint: Endpoint) : AutoCloseable {
        private val gate = Any()
        private val index = Os.if_nametoindex(endpoint.device)
        @Volatile private var tcp: FileDescriptor? = null
        val discovery = DatagramSocket(null)
        val scanner = DatagramSocket(null)
        private val resources = LanBindingResources(::closeTcp, discovery, scanner)
        val isOpen get() = resources.isOpen
        init {
            try {
                if (index <= 0) throw IOException("LAN pairing interface is no longer available.")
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
                discovery.bind(InetSocketAddress(DISCOVERY_PORT))
                scanner.broadcast = true
                scanner.soTimeout = 180
                bindDatagram(scanner)
            } catch (error: Throwable) { close(); throw error }
        }

        private val listening get() = isOpen && tcp != null && !discovery.isClosed

        fun matches(eligible: List<Endpoint>, scope: AutomaticLanPath.Scope?) = listening &&
            matchesLanEndpoint(endpoint, eligible, routeMatches = scope != null && index == scope.index &&
                endpoint.network == scope.network && endpoint.device == scope.device &&
                endpoint.address == scope.local && endpoint.prefix == scope.prefix)

        fun stillOpen(connectivity: ConnectivityManager) = listening &&
            index == Os.if_nametoindex(endpoint.device) && endpoint in endpoints(connectivity)

        fun <T : AutoCloseable> ownDiscovery(resource: T): T = resources.own(resource)
        fun releaseDiscovery(resource: AutoCloseable) = resources.release(resource)

        fun <T> withProbeSocket(probe: (DatagramSocket) -> T): T {
            val socket = resources.own(DatagramSocket(null))
            try {
                bindDatagram(socket)
                return probe(socket)
            } finally { resources.release(socket) }
        }

        private fun bindDatagram(socket: DatagramSocket) {
            endpoint.network.bindSocket(socket)
            ParcelFileDescriptor.fromDatagramSocket(socket).use {
                if (DescriptorIo.bindIngressInterface(it.fd, endpoint.device) != 0) throw IOException("Could not scope LAN discovery.")
            }
            socket.bind(InetSocketAddress(endpoint.address, 0))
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

        private fun closeTcp() = synchronized(gate) { tcp?.let { runCatching { Os.close(it) } }; tcp = null }
        fun retireListener() = resources.retireListener()
        override fun close() = resources.close()
    }
}
