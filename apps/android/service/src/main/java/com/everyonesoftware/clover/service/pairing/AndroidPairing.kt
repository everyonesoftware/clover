package com.everyonesoftware.clover.service.pairing

import android.annotation.TargetApi
import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.os.Build
import android.os.SystemClock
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
import java.util.concurrent.CompletableFuture
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ScheduledThreadPoolExecutor
import java.util.concurrent.Semaphore
import java.util.concurrent.SynchronousQueue
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLException
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

internal typealias OpenOverviewListener = (PairingMode, InetAddress, String, (InetAddress) -> Boolean,
    () -> Boolean, (Socket, (() -> Unit) -> Unit) -> Unit) -> OverviewListener?

/** Blocking, service-private enrollment and connections. Call from a background executor. */
internal class AndroidPairing(context: Context) {
    private val appContext = context.applicationContext
    private val trust = PairingTrust(appContext)
    private val peerTrust = PeerTrust(appContext)
    private val connections = ConnectionStore(appContext)
    private val network = appContext.getSystemService(ConnectivityManager::class.java)
    private val vpn = PairingVpn(network)
    private val automaticLan = AutomaticLanPath(network, vpn)
    @Volatile private var overviewBlocked: Set<Network> = emptySet()

    @TargetApi(29)
    fun watchOverviewNetworks(changed: () -> Unit): AutoCloseable {
        if (Build.VERSION.SDK_INT < 29) return AutoCloseable {}
        val blocked = ConcurrentHashMap.newKeySet<Network>()
        overviewBlocked = blocked
        return observeOverviewNetworks(network, blocked, changed)
    }

    private fun currentIdentity() = DeviceIdentity.load(createIfMissing = false)

    fun list(): List<PairingPeer> = listDevices().peers

    fun listDevices(): PairingDevices = peerTrust.devices(trust.read(::currentIdentity)?.peer) { currentIdentity().fingerprint }

    private fun currentPin() = currentIdentity().fingerprint

    fun routes(peer: PairingPeer): List<SavedConnection> {
        if (!peer.isRoleFree) return connections.read(knownCoordinator(peer).first)
        val enrollment = peerTrust.enrollment(peer, ::currentPin)
        if (enrollment.generation == null) return emptyList()
        return peerTrust.withCurrent(enrollment, ::currentPin) { connections.readPeer(enrollment) }
    }

    @TargetApi(29)
    fun requestOverview(peer: PairingPeer, cancellation: PairingCancellation): OverviewReply {
        if (Build.VERSION.SDK_INT < 29) throw ConnectionUnavailable()
        val identity = currentIdentity()
        val enrollment = overviewEnrollment(peer, identity)
        val saved = withOverviewEnrollment(enrollment, identity) { overviewRoutes(enrollment) }
        var reply: OverviewReply? = null
        TrustedConnection.check(saved, cancellation) { route, attempt ->
            val target = overviewTarget(route) ?: throw ConnectionUnavailable()
            val tunnel = if (route.mode == PairingMode.TAILSCALE) {
                vpn.ingress(checkNotNull(target.address)) ?: throw ConnectionUnavailable()
            } else null
            connectTrusted(target, attempt, DeviceOverview.DEADLINE_MS, automatic = true, exactVpn = tunnel,
                scopedLanDns = true) { socket, _, path, verification ->
                fun recheck() = withOverviewEnrollment(enrollment, identity) {
                    if (route !in overviewRoutes(enrollment)) throw ConnectionRejected()
                    attempt.check()
                    path()
                }
                reply = TrustedConnection.overview(socket, identity.keyManager(), identity.certificate, enrollment.peer,
                    attempt, verification, ::recheck)
            }
        }
        return checkNotNull(reply)
    }

    @TargetApi(29)
    fun recoverPeerOverview(peer: PairingPeer, session: ForegroundOverview, cancellation: PairingCancellation,
        report: (OverviewRecoveryReport) -> Unit) = recoverPeerOverview(peer, session, cancellation,
            expected = null, scan = { true }, report = report)

    @TargetApi(29)
    private fun recoverPeerOverview(peer: PairingPeer, session: ForegroundOverview, cancellation: PairingCancellation,
        expected: PairingEnrollment?, scan: () -> Boolean, discoveryOnly: Boolean = false,
        cohort: Set<String> = setOf(peer.fingerprint),
        report: (OverviewRecoveryReport) -> Unit) {
        if (Build.VERSION.SDK_INT < 29 || !session.isOpen) throw ConnectionUnavailable()
        val identity = currentIdentity()
        val enrollment = overviewEnrollment(peer, identity)
        if (expected != null && enrollment != expected) throw ConnectionRejected()
        val key = identity.keyManager()
        // A damaged recovery record must not make previously installed manual routes unusable.
        fun learned() = try { connections.readRecovery(enrollment) } catch (_: IOException) { emptyList() }
        fun saved() = (learned() + overviewRoutes(enrollment).map { it.copy(port = DeviceOverview.PORT) }).distinct()
        val initial = withOverviewEnrollment(enrollment, identity, ::saved)
        fun current() {
            cancellation.check()
            if (!session.isOpen) throw ConnectionRejected()
        }
        current()
        // Maintenance starts a new scoped discovery request, not a fallback from a rejected saved route.
        // The old address may now belong to someone else. Keep the foreground saved-route chain unchanged.
        recoverOverview(if (discoveryOnly) emptyList() else initial, cancellation, discover = {
            current()
            withOverviewEnrollment(enrollment, identity) {}
            cancellation.awaitUntil(session.lanRecovery, 700)
            session.lanRecovery.getNow(null)?.find(peer.fingerprint, initial, cancellation, cohort = cohort, scan = scan).orEmpty()
        }, probe = { route, candidate, exactLan, attempt ->
            current()
            withOverviewEnrollment(enrollment, identity) { attempt.check() }
            val target = overviewTarget(route) ?: throw ConnectionUnavailable()
            val exactVpn = if (route.mode == PairingMode.TAILSCALE)
                vpn.ingress(checkNotNull(target.address)) ?: throw ConnectionUnavailable() else null
            val lan = exactLan ?: if (candidate && route.mode == PairingMode.LAN)
                automaticLan.select(checkNotNull(target.address)) ?: throw ConnectionUnavailable() else null
            connectTrusted(target, attempt, DeviceOverview.DEADLINE_MS, automatic = true, exactVpn = exactVpn,
                scopedLanDns = !candidate, exactLan = lan) { socket, _, path, verification ->
                fun check() {
                    current()
                    attempt.check()
                    path()
                    if (!candidate && route !in saved()) throw ConnectionRejected()
                }
                val exchange = TrustedConnection.overviewWithOffers(socket, key, identity.certificate, enrollment.peer,
                    attempt, verification) { withOverviewEnrollment(enrollment, identity, ::check) }
                val reusable = exchange.recovery && exchange.reply != OverviewReply.SharingOff && DeviceOverview.recoveryAddress(route) != null
                if (candidate && !reusable) throw ConnectionRejected()
                if (reusable) {
                    try {
                        withOverviewEnrollment(enrollment, identity) {
                            // Do not turn a removable explicit route into an undeletable duplicate.
                            val explicit = overviewRoutes(enrollment).any { it.copy(port = DeviceOverview.PORT) == route }
                            if ((candidate && !explicit) || route in learned()) {
                                connections.recover(enrollment, route, attempt) { commit ->
                                    session.publish { check(); commit() }
                                }
                            }
                        }
                    } catch (error: IOException) {
                        if (candidate || error is ConnectionRejected) throw error
                        // A known route's valid snapshot does not depend on refreshing the cache ordering.
                        withOverviewEnrollment(enrollment, identity, ::check)
                    }
                }
                if (discoveryOnly) exchange.copy(offers = exchange.offers.filter { it.mode == PairingMode.LAN }) else exchange
            }.also { attempt.checkNetwork() }
        }, report = { current(); withOverviewEnrollment(enrollment, identity) { report(it) } })
    }

    private fun overviewEnrollment(peer: PairingPeer, identity: DeviceIdentity): PairingEnrollment =
        if (peer.isRoleFree) peerTrust.enrollment(peer) { identity.fingerprint }.also {
            if (it.generation == null) throw ConnectionRejected()
        } else knownCoordinator(peer).first

    private fun <T> withOverviewEnrollment(enrollment: PairingEnrollment, identity: DeviceIdentity, body: () -> T): T =
        if (enrollment.peer.isRoleFree) peerTrust.withCurrent(enrollment, { requireSessionIdentity(identity).fingerprint }, body)
        else trust.withCurrent(enrollment, { requireSessionIdentity(identity) }, body)

    private fun overviewRoutes(enrollment: PairingEnrollment): List<SavedConnection> =
        if (enrollment.peer.isRoleFree) connections.readPeer(enrollment) else connections.read(enrollment)

    internal fun overviewTarget(route: SavedConnection): PairingTarget? = route.copy(port = DeviceOverview.PORT)
        .target().takeIf { it.mode == PairingMode.LAN || it.address?.hostAddress == route.host }

    private data class OverviewIngress(val live: () -> Boolean,
        val monitor: (() -> Unit) -> AutoCloseable)

    @TargetApi(29)
    fun serveOverviews(session: ForegroundOverview, open: OpenOverviewListener = ScopedRouteListener::openOverview,
        recover: ((PairingEnrollment, PairingCancellation) -> Unit)? = null, collect: () -> DeviceHardware?) {
        if (Build.VERSION.SDK_INT < 29 || !session.isOpen) return
        val peers = listDevices().peers
        if (peers.isEmpty() || !session.isOpen) { session.lanRecovery.complete(null); return }
        val identity = currentIdentity()
        val enrolled = peers.mapNotNull { peer ->
            if (!session.isOpen) return
            runCatching {
                val enrollment = overviewEnrollment(peer, identity)
                withOverviewEnrollment(enrollment, identity) { enrollment }
            }.getOrNull()
        }.groupBy { it.peer.fingerprint }.mapNotNull { (pin, matches) ->
            matches.singleOrNull()?.let { pin to it }
        }.toMap()
        // Older role-free pairings without route generations can use LAN address hints for the
        // paired statement protocol, not the overview protocol or its route/hardware permissions.
        val hintOnly = peers.filter { it.isRoleFree && it.fingerprint !in enrolled }.mapTo(hashSetOf()) { it.fingerprint }
        if (enrolled.isEmpty() && hintOnly.isEmpty()) { session.lanRecovery.complete(null); return }
        val key = identity.keyManager(serveChecks = true)
        fun knownHint(pin: String): Boolean = pin in hintOnly && runCatching {
            peerTrust.enrollment(peers.single { it.fingerprint == pin }) { requireSessionIdentity(identity).fingerprint }.generation == null
        }.getOrDefault(false)
        val recovery = LanRecovery(session, automaticLan, vpn, identity.fingerprint.hex(),
            allowedNetwork = { it !in overviewBlocked }) { pin ->
            enrolled[pin]?.let { runCatching { withOverviewEnrollment(it, identity) {} }.isSuccess } == true || knownHint(pin)
        }
        if (!session.ownResource(recovery)) return
        // Queue other workers before trust/path validation, not inside the foreground publication gate.
        val replyGate = Any()
        // Incoming reachability is independent of any route this device saved to the caller.
        // Admit a source only on the accepted socket's exact link, then identify it by its TLS leaf.
        fun listen(mode: PairingMode, local: InetAddress, device: String, live: () -> Boolean,
            ingress: (InetAddress) -> OverviewIngress?): OverviewListener? {
            if (!session.isOpen) return null
            val listener = open(mode, local, device, { remote -> session.isOpen && ingress(remote) != null },
                { session.isOpen && live() }) respond@{ socket, withPath ->
                val path = ingress(socket.inetAddress)?.takeIf { it.live() } ?: return@respond
                val cancellation = PairingCancellation()
                val watch = path.monitor { cancellation.networkLost(ConnectionRejected()) }
                watch.use {
                    TrustedConnection.serveOverview(socket, key, identity.certificate, cancellation,
                        peerForPin = { pin ->
                            enrolled[pin]?.takeIf { session.isOpen }?.let { enrollment ->
                                runCatching { withOverviewEnrollment(enrollment, identity) { enrollment.peer } }.getOrNull()
                            }
                        }, collect = collect, offers = session::ownedOffers, hardwareGrant = session::hardwareGrant) { peer, answer ->
                        synchronized(replyGate) {
                            withOverviewEnrollment(enrolled.getValue(peer.fingerprint), identity) {
                                withPath {
                                    if (!path.live()) throw ConnectionRejected()
                                    session.publish(answer)
                                }
                            }
                        }
                    }
                }
            }
            if (listener != null) session.own(listener) {
                val offer = SavedConnection(mode, checkNotNull(local.hostAddress), DeviceOverview.PORT)
                offer.takeIf { live() && !listener.finished.isDone && DeviceOverview.recoveryAddress(it) != null }
            }
            return listener
        }
        for (binding in automaticLan.bindings().take(6)) {
            val listener = if (enrolled.isEmpty()) null else listen(PairingMode.LAN, binding.local, binding.device,
                { binding.network !in overviewBlocked && binding in automaticLan.bindings() }) { remote ->
                val scope = automaticLan.select(remote)?.takeIf(binding::matches) ?: return@listen null
                OverviewIngress({ automaticLan.select(remote) == scope }, { lost -> automaticLan.monitorIngress(scope, remote, lost) })
            }
            if (listener != null || hintOnly.isNotEmpty()) recovery.respond(binding, listener) { hintOnly.any(::knownHint) }
        }
        vpn.binding()?.takeIf { enrolled.isNotEmpty() }?.let { binding ->
            listen(PairingMode.TAILSCALE, binding.local, binding.device,
                { binding.network !in overviewBlocked && vpn.binding() == binding }) { remote ->
                val scope = vpn.ingress(remote)?.takeIf(binding::matches) ?: return@listen null
                OverviewIngress({ vpn.ingress(remote) == scope }, { lost -> vpn.monitorIngress(scope, remote, lost) })
            }
        }
        session.lanRecovery.complete(recovery)
        if (enrolled.isEmpty()) return
        val entries = enrolled.values.toList()
        val batchSize = minOf(entries.size, if (session.maintainRoutes) 4 else 16)
        var position = 0
        var first = true
        session.startRecovery { cancel ->
            // Preserve entry/rebind verification of saved paths. Later service rounds independently look for LAN
            // peers, including peers that were offline or moved without a network event on this device.
            val discoveryOnly = session.maintainRoutes && !first
            first = false
            val scan = AtomicBoolean(true)
            val batch = List(batchSize) { entries[(position + it) % entries.size] }
            position = (position + batchSize) % entries.size
            val cohort = batch.mapTo(hashSetOf()) { it.peer.fingerprint }
            for (enrollment in batch) {
                if (!session.isOpen) return@startRecovery
                cancel.check()
                try {
                    if (recover != null) recover(enrollment, cancel)
                    else recoverPeerOverview(enrollment.peer, session, cancel, enrollment,
                        { session.maintainRoutes || scan.getAndSet(false) }, discoveryOnly, cohort) {}
                } catch (_: Exception) { /* One failed peer cannot retire the others or the surface. */ }
            }
        }
    }

    @TargetApi(29)
    fun addPeers(update: (LanDiscoverySnapshot, List<PeerCandidate>) -> Unit, select: () -> NearbyLanRequest?,
        manual: () -> ManualLanRequest?,
        confirm: (PairingChallenge) -> Boolean, cancellation: PairingCancellation): Unit = withPairingAdmission {
        cancellation.check()
        val state: EnrollmentSnapshot
        val identity: DeviceIdentity
        try {
            state = enrollmentSnapshot()
            cancellation.check()
            identity = state.identity ?: DeviceIdentity.load(createIfMissing = true)
        } catch (error: IOException) {
            // These are interface hints only; no pairing or discovery sockets opened.
            update(LanDiscoverySnapshot(
                interfaces = runCatching { PeerLanSession.eligibleInterfaces(appContext) }.getOrDefault(emptyList()),
                issues = setOf(LanDiscoveryIssue.PREPARE)), emptyList())
            throw error
        }
        PeerLanSession.run(appContext, identity, state.known, update, select, manual, confirm, { peer ->
            cancellation.check()
            try {
                val persisted = requireSessionIdentity(identity)
                val legacy = trust.read { persisted }?.peer
                peerTrust.save(persisted.fingerprint, peer, legacy)
            } catch (e: SecurityException) {
                throw IOException("Could not save peer trust.", e)
            }
        }, cancellation) { control, enrollment -> peerRouteExchange(control, enrollment, identity) }
    }

    @TargetApi(29)
    fun showPeerQr(display: (String?) -> Unit, confirm: (PairingChallenge) -> Boolean,
        cancellation: PairingCancellation): Unit = withPairingAdmission {
        val state = enrollmentSnapshot()
        val identity = state.identity ?: DeviceIdentity.load(createIfMissing = true)
        val pin = identity.fingerprint.hex()
        val opened = mutableListOf<PeerQrListener>()
        try {
            vpn.binding()?.let { binding ->
                PeerQrListener.open(PeerQrEndpoint(PairingMode.TAILSCALE, binding.local, PAIRING_PORT), binding.device,
                    live = { vpn.binding() == binding }, watchPeer = { remote, lost ->
                        val exact = vpn.ingress(remote)?.takeIf(binding::matches) ?: throw ConnectionUnavailable()
                        vpn.monitorIngress(exact, remote, lost)
                    }) { remote ->
                    vpn.ingress(remote)?.takeIf(binding::matches)?.let { exact -> { vpn.ingress(remote) == exact } }
                }?.let(opened::add)
            }
            for (binding in automaticLan.bindings()) {
                cancellation.check()
                if (opened.size == 8) break
                PeerQrListener.open(PeerQrEndpoint(PairingMode.LAN, binding.local, PAIRING_PORT), binding.device,
                    live = { binding in automaticLan.bindings() }) { remote ->
                    automaticLan.select(remote)?.takeIf(binding::matches)?.let { exact -> { automaticLan.select(remote) == exact } }
                }?.let(opened::add)
            }
            val end = SystemClock.elapsedRealtime() + PeerQr.OFFER_SECONDS * 1000
            PeerQr.publish(pin, opened.filter { it.live() }.map { it.endpoint }, Instant.now().epochSecond).use { offer ->
                receivePeerQr(offer, opened, end, identity, state.known, display, confirm, cancellation)
            }
        } finally { opened.forEach { it.close() } }
    }

    @TargetApi(29)
    private fun receivePeerQr(offer: PeerQr, opened: List<PeerQrListener>, end: Long, identity: DeviceIdentity,
        known: Set<String>, display: (String?) -> Unit, confirm: (PairingChallenge) -> Boolean,
        cancellation: PairingCancellation) {
        val advertised = opened.filter { it.endpoint in offer.endpoints }
        val claim = PeerQrClaim(offer, { SystemClock.elapsedRealtime() < end },
            advertisedScopesLive = { advertised.all { it.scopeIsLive() } })
        val result = CompletableFuture<Unit>()
        val workers = Executors.newFixedThreadPool(8) { work -> Thread(work, "clover-peer-qr-ingress").apply { isDaemon = true } }
        runPeerQrWorkers(workers, result, stop = { opened.forEach { it.close() } }, hide = { display(null) }) {
            cancellation.withChildren(advertised.size) { sessions ->
                advertised.zip(sessions).forEach { (listener, parent) ->
                    workers.execute {
                        listener.serve { socket, live ->
                            var won = false
                            try {
                                parent.withChild { session ->
                                    try {
                                        listener.watchPeer(socket.inetAddress) { session.networkLost(); listener.close() }.use {
                                            val control = PeerLanRouteControl(true, socket.localAddress, socket.inetAddress) {
                                                if (!live()) throw ConnectionUnavailable()
                                            }
                                            exchangeQr(socket, control, listener.endpoint.mode, identity, known, session,
                                                PeerQrAuthentication.Receive { proof ->
                                                    claim.claim(proof).also { won = it }
                                                }, confirm)
                                        }
                                    } finally {
                                        if (session.confirmedEnrollment) cancellation.markEnrollmentConfirmed()
                                    }
                                }
                                if (won) result.complete(Unit)
                            } catch (failure: Exception) {
                                if (won) {
                                    if (cancellation.confirmedEnrollment) result.complete(Unit)
                                    else result.completeExceptionally(failure)
                                }
                            }
                        }
                    }
                }
                display(offer.encode())
                var visible = true
                while (!result.isDone) {
                    opened.forEach { it.retireLostScope() }
                    when (claim.refresh()) {
                        PeerQrClaim.State.RETIRED -> throw PeerQr.invalid()
                        PeerQrClaim.State.PROVEN -> if (visible) {
                            display(null)
                            visible = false
                        }
                        PeerQrClaim.State.OPEN -> Unit
                    }
                    cancellation.awaitUntil(result, 100)
                }
                cancellation.await(result)
            }
        }
    }

    @TargetApi(29)
    fun scanPeerQr(offer: PeerQr, confirm: (PairingChallenge) -> Boolean,
        cancellation: PairingCancellation): Unit = offer.use { withPairingAdmission {
        val state = enrollmentSnapshot()
        val identity = state.identity ?: DeviceIdentity.load(createIfMissing = true)
        if (offer.pin in state.known || offer.pin == identity.fingerprint.hex()) throw PeerQr.invalid()
        val ranked = offer.endpoints.filter { endpoint ->
            endpoint.mode != PairingMode.TAILSCALE || vpn.ingress(endpoint.address) != null
        }.sortedByDescending { endpoint ->
            if (endpoint.mode == PairingMode.LAN) automaticLan.select(endpoint.address)?.prefix ?: -1 else -1
        }
        connectPeerQr(ranked, SystemClock::elapsedRealtime, checkCurrent = {
            cancellation.check()
            if (!offer.isCurrent(Instant.now().epochSecond)) throw PeerQr.invalid()
        }) { endpoint, limit ->
            cancellation.withChild { path ->
                val verification = ConnectionVerification()
                val prePin = AtomicBoolean(true)
                val deadline = qrTimer.schedule({
                    if (prePin.compareAndSet(true, false)) path.networkLost(ConnectionUnavailable())
                }, limit, TimeUnit.MILLISECONDS)
                Socket(Proxy.NO_PROXY).use { socket ->
                    try {
                        path.run(socket) {
                            fun exchange(local: InetAddress, check: () -> Unit) {
                                try {
                                    socket.bind(InetSocketAddress(local, 0))
                                    check()
                                    socket.connect(InetSocketAddress(endpoint.address, endpoint.port), limit.toInt())
                                } catch (_: SocketException) { throw ConnectionUnavailable() }
                                catch (_: SocketTimeoutException) { throw ConnectionUnavailable() }
                                check()
                                path.withChild { session ->
                                    val control = PeerLanRouteControl(false, local, endpoint.address, check)
                                    try {
                                        exchangeQr(socket, control, endpoint.mode, identity, state.known, session,
                                            PeerQrAuthentication.Scan(offer) {
                                                verification.sawCertificate()
                                                prePin.set(false)
                                                deadline.cancel(false)
                                            }, confirm)
                                    } catch (_: SSLException) { throw ConnectionRejected() }
                                    if (session.confirmedEnrollment) cancellation.markEnrollmentConfirmed()
                                }
                            }
                            when (endpoint.mode) {
                                PairingMode.LAN -> automaticLan.bind(endpoint.address, socket, path, verification, exchange = ::exchange)
                                PairingMode.TAILSCALE -> {
                                    val exact = vpn.ingress(endpoint.address) ?: throw ConnectionUnavailable()
                                    vpn.bindExact(exact, endpoint.address, socket, path, verification) { check ->
                                        exchange(exact.local, check)
                                    }
                                }
                            }
                        }
                    } catch (failure: ConnectionUnavailable) {
                        cancellation.check()
                        throw verification.interrupted()
                    } finally {
                        prePin.set(false)
                        deadline.cancel(false)
                    }
                }
            }
        }
    } }

    @TargetApi(29)
    private fun exchangeQr(socket: Socket, control: PeerLanRouteControl, mode: PairingMode, identity: DeviceIdentity,
        known: Set<String>, session: PairingCancellation, authentication: PeerQrAuthentication,
        confirm: (PairingChallenge) -> Boolean) {
        lateinit var enrollment: PairingEnrollment
        PeerExchange.run(socket, identity, deviceName(), control.receiver, (authentication as? PeerQrAuthentication.Scan)?.offer?.pin,
            session, admit = { it !in known }, confirm = { control.checkScope(); confirm(it) }, save = { peer ->
                control.checkScope()
                val persisted = requireSessionIdentity(identity)
                val legacy = trust.read { persisted }?.peer
                enrollment = peerTrust.save(persisted.fingerprint, peer, legacy)
            }, routes = { input, output, phase -> peerRouteExchange(control, enrollment, identity, mode, qr = true)(input, output, phase) },
            qr = authentication, checkScope = control.checkScope)
    }

    @TargetApi(29)
    private fun peerRouteExchange(control: PeerLanRouteControl, enrollment: PairingEnrollment,
        identity: DeviceIdentity, enrollmentMode: PairingMode = PairingMode.LAN, qr: Boolean = false): PeerRouteExchange = { input, output, phase ->
        fun current() = peerTrust.withCurrent(enrollment, ::currentPin) { phase.check() }
        fun checkControl() { phase.check(); control.checkScope(); current() }
        val lanHint = if (qr && enrollmentMode != PairingMode.LAN) automaticLan.bindings().firstOrNull()?.local else control.local
        val peerLanHint = if (qr) {
            checkControl()
            exchangePeerLanHint(input, output, lanHint)
        } else null
        val hint = if (qr && enrollmentMode == PairingMode.TAILSCALE) control.local else vpn.localHint()
        val verifiedScopes = ConcurrentHashMap<SavedConnection, () -> Boolean>()
        val responder = TrustedConnection.Responder(identity.keyManager(serveChecks = true), identity.certificate, enrollment.peer)
        val result = AutomaticRouteSetup.peer(input, output, phase, control.receiver, hint,
            open = { peerHint ->
                checkControl()
                fun open(mode: PairingMode, remote: InetAddress, local: InetAddress) = openScopedListener(
                    mode, remote, AutomaticRouteSetup.PORT, live = { runCatching { checkControl() }.isSuccess },
                    exactLocal = local) { socket, withPath ->
                    responder.respond(socket) { answer ->
                        peerTrust.withCurrent(enrollment, ::currentPin) { phase.check(); withPath(answer) }
                    }
                }
                val lanPeer = if (enrollmentMode == PairingMode.LAN) control.remote else peerLanHint
                val tailPeer = if (qr && enrollmentMode == PairingMode.TAILSCALE) control.remote else peerHint
                listOfNotNull(if (lanPeer != null && lanHint != null) open(PairingMode.LAN, lanPeer, lanHint) else null,
                    if (tailPeer != null && hint != null) open(PairingMode.TAILSCALE, tailPeer, hint) else null)
            }, probe = { route, child ->
                try {
                    current()
                    verifiedScopes[route] = probePeerRoute(enrollment.peer, identity, route, child)
                    current()
                } catch (error: ConnectionRejected) { throw error }
                catch (_: IOException) { throw ConnectionUnavailable() }
                catch (_: SecurityException) { throw ConnectionUnavailable() }
            }, checkControl = ::checkControl)
        val live = result.verified.filter { verifiedScopes[it]?.invoke() == true }
        if (live.isNotEmpty()) peerTrust.withCurrent(enrollment, ::currentPin) {
            connections.savePeer(enrollment, phase, live) {
                checkControl()
                if (live.any { verifiedScopes[it]?.invoke() != true }) throw ConnectionUnavailable()
            }
        }
    }

    @TargetApi(29)
    private fun probePeerRoute(peer: PairingPeer, identity: DeviceIdentity, route: SavedConnection,
        cancellation: PairingCancellation): () -> Boolean {
        val target = route.target()
        val remote = target.address ?: throw ConnectionUnavailable()
        val local: InetAddress
        val isLive: () -> Boolean
        val exactVpn = if (route.mode == PairingMode.TAILSCALE) vpn.ingress(remote) ?: throw ConnectionUnavailable() else null
        when (route.mode) {
            PairingMode.LAN -> {
                val scope = automaticLan.select(remote) ?: throw ConnectionUnavailable()
                local = scope.local
                isLive = { automaticLan.select(remote) == scope }
            }
            PairingMode.TAILSCALE -> {
                val scope = checkNotNull(exactVpn)
                local = scope.local
                isLive = { vpn.ingress(remote) == scope }
            }
        }
        connectTrusted(target, cancellation, TrustedConnection.ROUTE_DEADLINE_MS, automatic = true, exactVpn = exactVpn) { socket, _, _, verification ->
            if (socket.localAddress != local || !isLive()) throw ConnectionUnavailable()
            TrustedConnection.authenticate(socket, identity.keyManager(), identity.certificate, peer, cancellation, verification)
        }
        if (!isLive()) throw ConnectionUnavailable()
        return isLive
    }

    fun addConnection(peer: PairingPeer, target: PairingTarget, cancellation: PairingCancellation): SavedConnection =
        withConnectionAdmission {
            require(target.offer == null)
            val (stored, identity) = knownCoordinator(peer)
            val route = SavedConnection(target.mode, target.host, target.port)
            cancellation.withChild { child -> probe(stored.peer, identity, route, child) }
            trust.withCurrent(stored, ::currentIdentity) {
                connections.update(stored, cancellation) { current -> current.filterNot { it.mode == route.mode } + route }
            }
            route
        }

    fun removeConnection(peer: PairingPeer, route: SavedConnection) = withConnectionAdmission {
        val (stored, _) = knownCoordinator(peer)
        trust.withCurrent(stored, ::currentIdentity) { connections.update(stored) { it - route } }
    }

    fun removePairing(peer: PairingPeer) {
        if (peer.isRoleFree) {
            val removed = peerTrust.remove(::currentPin, peer.fingerprint)
            try { connections.retirePeer(removed) } catch (_: SecurityException) { }
            return
        }
        val (stored, _) = knownCoordinator(peer)
        trust.retire(stored, ::currentIdentity)
        // Logical retirement is already durable; old route bytes are now unreachable.
        try { connections.retire(stored) } catch (_: SecurityException) { }
    }

    fun checkConnection(peer: PairingPeer, cancellation: PairingCancellation): SavedConnection = withConnectionAdmission {
        val (stored, identity) = knownCoordinator(peer)
        TrustedConnection.check(connections.read(stored), cancellation) { route, child ->
            trust.withCurrent(stored, ::currentIdentity) { child.check() }
            probe(stored.peer, identity, route, child)
            trust.withCurrent(stored, ::currentIdentity) { child.check() }
        }
    }

    @TargetApi(29)
    fun refreshRoutes(peer: PairingPeer, target: PairingTarget, cancellation: PairingCancellation): AutomaticRouteSetup.Exchange =
        withConnectionAdmission {
            require(target.offer == null && target.port != AutomaticRouteSetup.PORT)
            val (enrollment, identity) = knownCoordinator(peer)
            val saved = connections.read(enrollment)
            val result = cancellation.withChild { child ->
                connectTrusted(target, child, TrustedConnection.REFRESH_DEADLINE_MS, automatic = true) { socket, remote, path, verify ->
                    TrustedConnection.refresh(socket, identity.keyManager(), identity.certificate,
                        enrollment.peer, child, verify) { input, output ->
                        path()
                        trust.withCurrent(enrollment, ::currentIdentity) { child.check() }
                        AutomaticRouteSetup.join(input, output, child,
                            open = { offers -> openRouteOffers(target.mode, remote, offers, saved, enrollment, identity, child) },
                            probe = routeProbe(enrollment, identity))
                    }
                }
            }
            publishRoutes(enrollment, cancellation, result.verified)
            result
        }

    @TargetApi(29)
    fun reopenTrustedLan(peer: PairingPeer, host: String, cancellation: PairingCancellation,
        opened: (SavedConnection) -> Unit) {
        reopenTrusted(peer, PairingMode.LAN, host, AutomaticRouteSetup.PORT, cancellation, opened)
    }

    @TargetApi(29)
    fun reopenTrusted(peer: PairingPeer, mode: PairingMode, host: String, port: Int, cancellation: PairingCancellation,
        opened: (SavedConnection) -> Unit): AutomaticRouteSetup.Exchange? = withConnectionAdmission {
        val remote = PairingTarget.manual(host, "", mode).address
            ?.takeIf { it.hostAddress == host } ?: throw ConnectionUnavailable()
        val (stored, identity) = knownCoordinator(peer)
        cancellation.check()
        val deadline = SystemClock.elapsedRealtime() + REOPEN_MS
        fun requireCurrent() {
            cancellation.check()
            trust.withCurrent(stored, ::currentIdentity) { cancellation.check() }
        }
        val allowed = { SystemClock.elapsedRealtime() < deadline && runCatching { requireCurrent() }.isSuccess }
        val control = port != AutomaticRouteSetup.PORT
        val completed = CompletableFuture<AutomaticRouteSetup.Exchange>()
        val listener = if (!control) openCheckListener(mode, remote, port, stored, identity, cancellation, allowed) else {
            val saved = connections.read(stored)
            val responder = TrustedConnection.Responder(identity.keyManager(serveChecks = true), identity.certificate, stored.peer)
            openScopedListener(mode, remote, port, live = allowed, control = true) respond@{ socket, withPath ->
                if (completed.isDone) return@respond
                cancellation.withChild { child ->
                    responder.respond(socket, cancellation = child, refresh = { input, output, scope ->
                        try {
                            withPath { requireCurrent() }
                            val result = AutomaticRouteSetup.receive(input, output, scope,
                                open = { openRouteOffers(mode, remote, emptyList(), saved, stored, identity, scope) },
                                probe = routeProbe(stored, identity))
                            withPath { completed.complete(result) }
                        } catch (failure: Exception) {
                            // Only the pinned peer with the correct UUID can consume the refresh offer.
                            completed.completeExceptionally(failure)
                            throw failure
                        }
                    }) { answer -> trust.withCurrent(stored, ::currentIdentity) { withPath(answer) } }
                }
            }
        }
        if (listener == null) throw ConnectionUnavailable()
        listener.use {
            requireCurrent()
            opened(listener.readyRoute() ?: throw ConnectionUnavailable())
            cancellation.awaitUntil(CompletableFuture.anyOf(listener.finished, completed), deadline - SystemClock.elapsedRealtime())
            requireCurrent()
            if (completed.isDone) {
                val result = cancellation.await(completed)
                if (listener.readyRoute() == null) throw ConnectionUnavailable()
                publishRoutes(stored, cancellation, result.verified)
                return@withConnectionAdmission result
            }
            if (control) cancellation.networkLost(ConnectionUnavailable())
            if (SystemClock.elapsedRealtime() < deadline) throw ConnectionUnavailable()
            null
        }
    }

    private fun publishRoutes(enrollment: PairingEnrollment, cancellation: PairingCancellation, verified: List<SavedConnection>) {
        trust.withCurrent(enrollment, ::currentIdentity) {
            cancellation.check()
            if (verified.isNotEmpty()) connections.update(enrollment, cancellation) { previous ->
                previous.filter { old -> verified.none { it.mode == old.mode } } + verified
            }
        }
    }

    @TargetApi(29)
    private fun openCheckListener(mode: PairingMode, remote: InetAddress, port: Int, enrollment: PairingEnrollment,
        identity: DeviceIdentity, cancellation: PairingCancellation, allowed: () -> Boolean = { true }): ScopedRouteListener? {
        require(port == AutomaticRouteSetup.PORT)
        fun permitted() = runCatching { cancellation.check(); allowed() }.getOrDefault(false)
        val responder = TrustedConnection.Responder(identity.keyManager(serveChecks = true), identity.certificate, enrollment.peer)
        return openScopedListener(mode, remote, port, ::permitted) { socket, withPath ->
            responder.respond(socket) { answer -> trust.withCurrent(enrollment, ::currentIdentity) { withPath(answer) } }
        }
    }

    @TargetApi(29)
    private fun openScopedListener(mode: PairingMode, remote: InetAddress, port: Int, live: () -> Boolean,
        control: Boolean = false, exactLocal: InetAddress? = null,
        respond: (Socket, (() -> Unit) -> Unit) -> Unit): ScopedRouteListener? {
        return when (mode) {
            PairingMode.LAN -> {
                val scope = automaticLan.select(remote)?.takeIf { exactLocal == null || it.local == exactLocal } ?: return null
                ScopedRouteListener.open(mode, scope.local, scope.device, remote, port,
                    live = { live() && automaticLan.select(remote) == scope }, control = control, respond = respond)
            }
            PairingMode.TAILSCALE -> {
                val scope = vpn.ingress(remote)?.takeIf { exactLocal == null || it.local == exactLocal } ?: return null
                ScopedRouteListener.open(mode, scope.local, scope.device, remote, port,
                    live = { live() && vpn.ingress(remote) == scope }, control = control,
                    monitor = { lost -> vpn.monitorIngress(scope, remote, lost) }, respond = respond)
            }
        }
    }

    private fun knownCoordinator(expected: PairingPeer): Pair<PairingEnrollment, DeviceIdentity> {
        if (expected.isRoleFree) throw ConnectionRejected()
        lateinit var identity: DeviceIdentity
        val stored = trust.read { currentIdentity().also { identity = it } }
        if (stored == null || stored.peer.networkId != expected.networkId || stored.peer.fingerprint != expected.fingerprint) {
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
    private fun probe(peer: PairingPeer, identity: DeviceIdentity, route: SavedConnection, cancellation: PairingCancellation,
        automatic: Boolean = false) = connectTrusted(route.target(), cancellation, TrustedConnection.ROUTE_DEADLINE_MS, automatic) {
            socket, _, _, verification ->
        TrustedConnection.authenticate(socket, identity.keyManager(), identity.certificate, peer, cancellation, verification)
    }

    @TargetApi(29)
    private fun <T> connectTrusted(target: PairingTarget, cancellation: PairingCancellation, timeout: Long, automatic: Boolean,
        exactVpn: PairingVpn.Ingress? = null, scopedLanDns: Boolean = false, exactLan: AutomaticLanPath.Scope? = null,
        operation: (Socket, InetAddress, () -> Unit, ConnectionVerification) -> T): T {
        val verification = ConnectionVerification()
        return Socket(Proxy.NO_PROXY).use { socket ->
            cancellation.run(socket, timeout, verification::interrupted) {
                fun exchange(remote: InetAddress, local: InetAddress, checkPath: () -> Unit): T {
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
                    return operation(socket, remote, checkPath, verification).also {
                        checkPath()
                        cancellation.check()
                    }
                }
                if (automatic && target.mode == PairingMode.LAN) {
                    val named = if (scopedLanDns && target.address == null) resolveOverviewLan(target, cancellation) else null
                    val remote = when {
                        named != null -> named.first
                        target.address != null -> target.address
                        else -> resolveLan(target, cancellation, checking = true).first
                    }
                    automaticLan.bind(remote, socket, cancellation, verification, exactLan ?: named?.second) { local, check ->
                        exchange(remote, local, check)
                    }
                } else withTrustedPairingPath(legacy = { scoped(socket, target, cancellation, verification, ::exchange) },
                    exact = exactVpn?.let { selected ->
                        {
                            val remote = checkNotNull(target.address)
                            vpn.bindExact(selected, remote, socket, cancellation, verification) { check ->
                                exchange(remote, selected.local, check)
                            }
                        }
                    })
            }
        }
    }

    /** The confirmation callback runs once on a worker and must release its decision wait when cancelled. */
    fun join(target: PairingTarget, onChallenge: (PairingChallenge) -> Boolean, cancellation: PairingCancellation): PairingPeer =
        joinWithOutcome(target, onChallenge, cancellation).peer

    fun joinWithOutcome(target: PairingTarget, onChallenge: (PairingChallenge) -> Boolean,
        cancellation: PairingCancellation): PairingOutcome {
        try {
            return withPairingAdmission {
                Socket(Proxy.NO_PROXY).use { socket ->
                    cancellation.run(socket) { connect(socket, target, cancellation, onChallenge) }
                }
            }
        } finally {
            target.offer?.secret?.fill(0)
        }
    }

    internal fun <T> withPairingAdmission(action: () -> T): T {
        if (Build.VERSION.SDK_INT < 29) throw IOException("Device pairing requires Android 10 (API 29) or newer.")
        if (!admission.tryAcquire()) throw IOException("Another pairing attempt is in progress.")
        try { return action() } finally { admission.release() }
    }

    private data class EnrollmentSnapshot(val legacy: PairingPeer?, val known: Set<String>, val identity: DeviceIdentity?)

    private fun enrollmentSnapshot(): EnrollmentSnapshot {
        // Even an empty but persisted trust snapshot requires its original protected identity.
        var identity: DeviceIdentity? = null
        fun existing() = identity ?: currentIdentity().also { identity = it }
        val legacy = trust.read(::existing)?.peer
        val known = peerTrust.known(legacy) { existing().fingerprint }
        return EnrollmentSnapshot(legacy, known, identity)
    }

    private fun requireSessionIdentity(session: DeviceIdentity): DeviceIdentity = currentIdentity().also {
        if (!MessageDigest.isEqual(it.fingerprint, session.fingerprint)) {
            throw IOException("The local Clover device identity changed during pairing.")
        }
    }

    @TargetApi(29)
    private fun connect(socket: Socket, target: PairingTarget, cancellation: PairingCancellation,
        onChallenge: (PairingChallenge) -> Boolean): PairingOutcome {
        val offer = target.offer
        val state = enrollmentSnapshot()
        val stored = state.legacy
        val knownPin = stored?.fingerprint?.unhex()
        if (offer != null && stored != null && (offer.networkId != stored.networkId ||
                !MessageDigest.isEqual(offer.fingerprint, knownPin))) {
            throw IOException("This device already belongs to a different Clover network.")
        }
        val roleFreePins = if (stored == null) state.known else state.known - stored.fingerprint
        if (offer != null && offer.fingerprint.hex() in roleFreePins) throw IOException("This device is already paired.")
        fun exchange(peer: InetAddress, local: InetAddress, checkPath: () -> Unit): PairingOutcome {
            val identity = state.identity ?: DeviceIdentity.load(createIfMissing = true)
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
                val protocols = PairingWire.protocols(qr = offer != null)
                tls.sslParameters = tls.sslParameters.apply { applicationProtocols = protocols }
                tls.startHandshake()
                cancellation.check()
                val alpn = tls.applicationProtocol
                val session = tls.session
                val leaf = session.peerCertificates.firstOrNull() as? X509Certificate
                    ?: throw IOException("Missing pairing host certificate.")
                val localCert = session.localCertificates?.firstOrNull()
                if (alpn !in protocols || localCert == null ||
                    !MessageDigest.isEqual(localCert.encoded, identity.certificate.encoded)) {
                    throw IOException("Pairing requires the selected TLS protocol and both device certificates.")
                }
                val hostPin = sha256(leaf.encoded)
                if (!candidate.matchesAuthenticatedLeaf(hostPin)) throw IOException("Could not verify the pairing host certificate.")
                if (hostPin.hex() in roleFreePins) throw IOException("This device is already paired.")
                tls.soTimeout = 0 // the absolute deadline still covers the exchange and local decision
                val routeSetup = AutomaticRouteSetup.Outcome()
                val version2 = alpn == protocols.first()
                lateinit var enrollment: PairingEnrollment
                val paired = JoinExchange.run(tls.inputStream, tls.outputStream, hostPin, identity.fingerprint,
                    deviceName(), offer, stored, cancellation, onChallenge,
                    afterSaved = if (version2) ({
                        routeSetup.record(exchange = {
                            setupRoutes(socket, tls, target, peer, enrollment, identity, cancellation)
                        }, publish = { verified ->
                            trust.withCurrent(enrollment, ::currentIdentity) {
                                connections.update(enrollment, cancellation) { previous ->
                                    previous.filter { old -> verified.none { it.mode == old.mode } } + verified
                                }
                            }
                        })
                    }) else null) { approved ->
                        val persisted = requireSessionIdentity(identity)
                        peerTrust.checkLegacyCandidate(approved.fingerprint) { persisted.fingerprint }
                        enrollment = trust.save(persisted, approved)
                    }
                return PairingOutcome(paired, routeSetup.saved, version2, routeSetup.completed, routeSetup.checks)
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

    @TargetApi(29)
    private fun setupRoutes(socket: Socket, tls: SSLSocket, target: PairingTarget, peer: InetAddress,
        enrollment: PairingEnrollment, identity: DeviceIdentity, cancellation: PairingCancellation): AutomaticRouteSetup.Exchange =
        cancellation.withChild { setup ->
            setup.run(socket, 12_000, { SocketTimeoutException("Automatic route setup timed out.") }) {
                AutomaticRouteSetup.join(tls.inputStream, tls.outputStream, setup,
                    open = { offers -> openRouteOffers(target.mode, peer, offers, emptyList(), enrollment, identity, setup) },
                    probe = routeProbe(enrollment, identity))
            }
        }

    @TargetApi(29)
    private fun openRouteOffers(bootstrapMode: PairingMode, bootstrapPeer: InetAddress, offers: List<SavedConnection>,
        saved: List<SavedConnection>, enrollment: PairingEnrollment, identity: DeviceIdentity,
        cancellation: PairingCancellation): List<AutomaticRouteEndpoint> = PairingMode.entries.mapNotNull { mode ->
        // The receiver writes Ready first. Another transport can be restricted to the peer
        // only when it has an existing literal address for that peer.
        val remote = offers.firstOrNull { it.mode == mode }?.target()?.address ?: bootstrapPeer.takeIf { bootstrapMode == mode }
            ?: saved.firstOrNull { it.mode == mode }?.target()?.address
        remote?.let { openCheckListener(mode, it, AutomaticRouteSetup.PORT, enrollment, identity, cancellation) }
    }

    @TargetApi(29)
    private fun routeProbe(enrollment: PairingEnrollment, identity: DeviceIdentity): (SavedConnection, PairingCancellation) -> Unit =
        { route, child ->
            trust.withCurrent(enrollment, ::currentIdentity) { child.check() }
            probe(enrollment.peer, identity, route, child, automatic = true)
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
        val candidates = target.address?.let { arrayOf(it) } ?: resolveLanName(cancellation, checking) {
            InetAddress.getAllByName(target.host)
        }
        for (peer in candidates) {
            cancellation.check()
            val local = PairingLan.permittedLocalAddress(peer)
            if (local != null && (target.offer != null || !vpn.lanDestinationCaptured(peer))) return peer to local
        }
        throw if (checking) ConnectionUnavailable() else IOException("The pairing host must be on the same private IPv4 LAN.")
    }

    @TargetApi(29)
    internal fun resolveOverviewLan(target: PairingTarget, cancellation: PairingCancellation,
        lookup: (Network, String) -> Array<InetAddress> = Network::getAllByName): Pair<InetAddress, AutomaticLanPath.Scope> {
        if (target.mode != PairingMode.LAN || target.address != null) throw ConnectionUnavailable()
        for ((network, bindings) in automaticLan.bindings().groupBy { it.network }) {
            cancellation.check()
            val answers = try {
                resolveLanName(cancellation, checking = true) { lookup(network, target.host) }
            } catch (_: ConnectionUnavailable) {
                cancellation.check()
                continue
            }
            for (remote in answers) {
                cancellation.check()
                val scope = automaticLan.select(remote) ?: continue
                if (bindings.any { it.matches(scope) }) return remote to scope
            }
        }
        throw ConnectionUnavailable()
    }

    private fun resolveLanName(cancellation: PairingCancellation, checking: Boolean,
        lookup: () -> Array<InetAddress>): Array<InetAddress> = try {
        PairingWork("pairing-lan-dns", resolver, lookup).use { cancellation.await(it.result) }
    } catch (_: RejectedExecutionException) {
        throw if (checking) ConnectionUnavailable() else IOException("Another pairing address lookup is still finishing.")
    } catch (_: java.net.UnknownHostException) {
        throw if (checking) ConnectionUnavailable() else IOException("Could not resolve the pairing host name.")
    }

    private fun deviceName(): String = Build.MODEL.orEmpty().trim().let { name ->
        if (runCatching { PairingWire.namePayload(name) }.isSuccess) name else "Android device"
    }

    private companion object {
        const val REOPEN_MS = 60_000L
        val admission = Semaphore(1)
        val qrTimer = ScheduledThreadPoolExecutor(1) { work -> Thread(work, "clover-peer-qr-deadline").apply { isDaemon = true } }
            .apply { removeOnCancelPolicy = true }
        // A system resolver may not respond to interrupt. Bound abandoned LAN lookups;
        // numeric Tailscale fallback never queues here.
        val resolver = ThreadPoolExecutor(0, 1, 20, TimeUnit.SECONDS, SynchronousQueue()) {
            Thread(it, "clover-pairing-lan-dns").apply { isDaemon = true }
        }
    }
}

internal fun <T> withTrustedPairingPath(legacy: () -> T, exact: (() -> T)?): T = (exact ?: legacy)()



internal data class PairingOutcome(val peer: PairingPeer, val automaticallySaved: List<SavedConnection>?,
    val automaticNegotiated: Boolean = false, val automaticCompleted: Boolean = false,
    val automaticChecks: AutomaticRouteSetup.Exchange? = null)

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
