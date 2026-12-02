package com.everyonesoftware.storage.service.pairing

import android.annotation.TargetApi
import android.content.Context
import android.net.ConnectivityManager
import android.os.Build
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Proxy
import java.net.Socket
import java.net.SocketException
import java.net.SocketTimeoutException
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.time.Instant
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.Semaphore
import java.util.concurrent.SynchronousQueue
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLException
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

/** Blocking, service-private joiner. Call from a background executor, never Binder or the UI thread. */
internal class AndroidPairing(context: Context) {
    private val trust = PairingTrust(context.applicationContext)
    private val connections = ConnectionStore(context.applicationContext)
    private val vpn = PairingVpn(context.getSystemService(ConnectivityManager::class.java))

    fun list(): List<PairingPeer> = listOfNotNull(trust.read { DeviceIdentity.load(createIfMissing = false) })

    fun routes(peer: PairingPeer): List<SavedConnection> = connections.read(knownCoordinator(peer).first)

    fun addConnection(peer: PairingPeer, target: PairingTarget, cancellation: PairingCancellation): SavedConnection =
        withConnectionAdmission {
            require(target.offer == null)
            val (stored, identity) = knownCoordinator(peer)
            val route = SavedConnection(target.mode, target.host, target.port)
            cancellation.withChild { child -> probe(stored, identity, route, child) }
            connections.update(stored, cancellation) { current ->
                current.filterNot { it.mode == route.mode } + route
            }
            route
        }

    fun removeConnection(peer: PairingPeer, route: SavedConnection) = withConnectionAdmission {
        val (stored, _) = knownCoordinator(peer)
        connections.update(stored) { it - route }
    }

    fun checkConnection(peer: PairingPeer, cancellation: PairingCancellation): SavedConnection = withConnectionAdmission {
        val (stored, identity) = knownCoordinator(peer)
        TrustedConnection.check(connections.read(stored), cancellation) { route, child -> probe(stored, identity, route, child) }
    }

    private fun knownCoordinator(expected: PairingPeer): Pair<PairingPeer, DeviceIdentity> {
        lateinit var identity: DeviceIdentity
        val stored = trust.read { DeviceIdentity.load(createIfMissing = false).also { identity = it } }
        if (stored == null || stored.networkId != expected.networkId || stored.fingerprint != expected.fingerprint) {
            throw ConnectionRejected()
        }
        return stored to identity
    }

    private fun <T> withConnectionAdmission(action: () -> T): T {
        if (Build.VERSION.SDK_INT < 29) throw IOException("Device connections require Android 10 (API 29) or newer.")
        if (!admission.tryAcquire()) throw IOException("Another device operation is in progress.")
        try { return action() } finally { admission.release() }
    }

    @TargetApi(29)
    private fun probe(peer: PairingPeer, identity: DeviceIdentity, route: SavedConnection, cancellation: PairingCancellation) {
        val target = route.target()
        val timeout = TrustedConnection.ROUTE_DEADLINE_MS
        val verification = ConnectionVerification()
        Socket(Proxy.NO_PROXY).use { socket ->
            cancellation.run(socket, timeout, verification::interrupted) {
                scoped(socket, target, cancellation, verification) { remote, local, checkPath ->
                    try {
                        socket.bind(InetSocketAddress(local, 0))
                        checkPath()
                        socket.connect(InetSocketAddress(remote, target.port), timeout.toInt())
                    } catch (_: SocketException) {
                        throw ConnectionUnavailable()
                    } catch (_: SocketTimeoutException) {
                        throw ConnectionUnavailable()
                    }
                    checkPath()
                    socket.soTimeout = timeout.toInt()
                    TrustedConnection.authenticate(socket, identity.keyManager(), identity.certificate, peer, cancellation, verification)
                    checkPath()
                    cancellation.check()
                }
            }
        }
    }

    /** The confirmation callback runs once on a worker and must release its decision wait when cancelled. */
    fun join(target: PairingTarget, onChallenge: (PairingChallenge) -> Boolean, cancellation: PairingCancellation): PairingPeer {
        try {
            if (Build.VERSION.SDK_INT < 29) throw IOException("Device pairing requires Android 10 (API 29) or newer.")
            if (!admission.tryAcquire()) throw IOException("Another pairing attempt is in progress.")
            try {
                return Socket(Proxy.NO_PROXY).use { socket ->
                    cancellation.run(socket) { connect(socket, target, cancellation, onChallenge) }
                }
            } finally {
                admission.release()
            }
        } finally {
            target.offer?.secret?.fill(0)
        }
    }

    @TargetApi(29)
    private fun connect(socket: Socket, target: PairingTarget, cancellation: PairingCancellation,
        onChallenge: (PairingChallenge) -> Boolean): PairingPeer {
        val offer = target.offer
        val stored = list().singleOrNull()
        val knownPin = stored?.fingerprint?.unhex()
        if (offer != null && stored != null && (offer.networkId != stored.networkId ||
                !MessageDigest.isEqual(offer.fingerprint, knownPin))) {
            throw IOException("This device already belongs to a different Storage network.")
        }
        fun exchange(peer: InetAddress, local: InetAddress, checkPath: () -> Unit): PairingPeer {
            val identity = DeviceIdentity.load(createIfMissing = stored == null)
            cancellation.check()
            offer?.checkExpiry(Instant.now().epochSecond)
            socket.bind(InetSocketAddress(local, 0))
            checkPath()
            socket.connect(InetSocketAddress(peer, target.port), 8_000)
            checkPath()
            socket.soTimeout = 12_000
            val candidate = PairingCandidate(offer?.fingerprint ?: knownPin)
            val context = SSLContext.getInstance("TLS").apply { init(arrayOf(identity.keyManager()), arrayOf(candidate), null) }
            // The address is already resolved and scoped; creating TLS cannot trigger another DNS lookup.
            val tls = context.socketFactory.createSocket(socket, peer.hostAddress, target.port, false) as SSLSocket
            try {
                tls.useClientMode = true
                tls.enabledProtocols = tls.supportedProtocols.filter { it == "TLSv1.3" || it == "TLSv1.2" }.toTypedArray()
                val alpn = if (offer == null) PairingWire.MANUAL_ALPN else PairingWire.QR_ALPN
                tls.sslParameters = tls.sslParameters.apply { applicationProtocols = arrayOf(alpn) }
                tls.startHandshake()
                cancellation.check()
                val session = tls.session
                val leaf = session.peerCertificates.firstOrNull() as? X509Certificate
                    ?: throw IOException("Missing pairing host certificate.")
                val localCert = session.localCertificates?.firstOrNull()
                if (tls.applicationProtocol != alpn || localCert == null ||
                    !MessageDigest.isEqual(localCert.encoded, identity.certificate.encoded)) {
                    throw IOException("Pairing requires the selected TLS protocol and both device certificates.")
                }
                val hostPin = sha256(leaf.encoded)
                if (!candidate.matchesAuthenticatedLeaf(hostPin)) throw IOException("Could not verify the pairing host certificate.")
                tls.soTimeout = 0 // the absolute deadline still covers the exchange and local decision
                return JoinExchange.run(tls.inputStream, tls.outputStream, hostPin, identity.fingerprint,
                    deviceName(), offer, stored, cancellation, onChallenge) { trust.save(identity, it) }
            } catch (_: SSLException) {
                throw IOException("Could not establish the required secure pairing connection.")
            } finally {
                // Abort the transport first: waiting for an idle TLS read/close could hang cancellation.
                runCatching { socket.close() }
                runCatching { tls.close() }
            }
        }
        return scoped(socket, target, cancellation, verification = null, exchange = ::exchange)
    }

    private fun <T> scoped(socket: Socket, target: PairingTarget, cancellation: PairingCancellation,
        verification: ConnectionVerification?,
        exchange: (InetAddress, InetAddress, () -> Unit) -> T): T = when (target.mode) {
            PairingMode.LAN -> {
                val (peer, local) = resolveLan(target, cancellation, verification != null)
                exchange(peer, local) {
                    if (verification != null && PairingLan.permittedLocalAddress(peer) != local) throw verification.interrupted()
                    if (target.offer == null && vpn.lanDestinationCaptured(peer)) {
                        throw verification?.interrupted()
                            ?: IOException("The pairing host is routed through a VPN, not the local network.")
                    }
                }
            }
            PairingMode.TAILSCALE -> {
                try {
                    // Never send a Tailscale name to Android's resolver: VPN routing/DNS can
                    // change between a LinkProperties check and the resolver's network selection.
                    val peer = target.address ?: throw PairingVpnUnavailable("Enter the PC's Tailscale IPv4 address.")
                    val network = vpn.activeNetwork() ?: throw PairingVpn.unavailable()
                    val link = vpn.requireLink(network)
                    val local = vpn.source(link, peer) ?: throw PairingVpn.unavailable()
                    vpn.bind(network, peer, local, socket, cancellation, verification) { checkPath -> exchange(peer, local, checkPath) }
                } catch (failure: PairingVpnUnavailable) {
                    cancellation.check()
                    throw verification?.interrupted() ?: failure
                }
            }
        }

    private fun resolveLan(target: PairingTarget, cancellation: PairingCancellation, checking: Boolean): Pair<InetAddress, InetAddress> {
        val candidates = target.address?.let { arrayOf(it) } ?: resolveLanName(target.host, cancellation, checking)
        for (peer in candidates) {
            cancellation.check()
            val local = PairingLan.permittedLocalAddress(peer)
            if (local != null && (target.offer != null || !vpn.lanDestinationCaptured(peer))) return peer to local
        }
        throw if (checking) ConnectionUnavailable() else IOException("The pairing host must be on the same private IPv4 LAN.")
    }

    private fun resolveLanName(host: String, cancellation: PairingCancellation, checking: Boolean): Array<InetAddress> = try {
        PairingWork("pairing-lan-dns", resolver) { InetAddress.getAllByName(host) }.use { cancellation.await(it.result) }
    } catch (_: RejectedExecutionException) {
        throw if (checking) ConnectionUnavailable() else IOException("Another pairing address lookup is still finishing.")
    } catch (_: java.net.UnknownHostException) {
        throw if (checking) ConnectionUnavailable() else IOException("Could not resolve the pairing host name.")
    }

    private fun deviceName(): String = Build.MODEL.orEmpty().trim().let { name ->
        if (runCatching { PairingWire.namePayload(name) }.isSuccess) name else "Android device"
    }

    private companion object {
        val admission = Semaphore(1)
        // A system resolver may not respond to interrupt. Bound abandoned LAN lookups;
        // numeric Tailscale fallback never queues here.
        val resolver = ThreadPoolExecutor(0, 1, 20, TimeUnit.SECONDS, SynchronousQueue()) {
            Thread(it, "storage-pairing-lan-dns").apply { isDaemon = true }
        }
    }
}

/** Private to the pairing TLS context; never use this trust model for repository traffic. */
internal class PairingCandidate(private val pinned: ByteArray?, private val onCertificate: () -> Unit = {}) : X509TrustManager {
    private var authenticated: ByteArray? = null
    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        throw CertificateException("Pairing transport is client-only.")
    }
    @Synchronized override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
        val cert = chain?.firstOrNull() ?: throw CertificateException("Missing pairing host certificate.")
        onCertificate()
        val digest = sha256(cert.encoded)
        val expected = pinned ?: authenticated
        if (expected != null && !MessageDigest.isEqual(digest, expected)) {
            throw CertificateException("Pairing host certificate does not match.")
        }
        authenticated = digest
    }
    @Synchronized fun matchesAuthenticatedLeaf(pin: ByteArray): Boolean =
        authenticated?.let { MessageDigest.isEqual(it, pin) } == true
}
