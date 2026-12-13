package com.everyonesoftware.clover.service.pairing

import java.net.InetAddress
import java.io.IOException
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.nio.file.Files
import java.nio.file.Path
import java.security.KeyStore
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.UUID
import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLServerSocket
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509KeyManager
import javax.net.ssl.X509TrustManager
import org.junit.AfterClass
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.BeforeClass
import org.junit.Test

class TrustedConnectionTlsTest {
    private val network = UUID.fromString("00112233-4455-6677-8899-aabbccddeeff")
    private val reply = "0100112233445566778899aabbccddeeff".unhex()
    private val lan = SavedConnection(PairingMode.LAN, "pc.local", 48553)

    @Test fun mutualTlsVerifiesExactNetworkAndCloses() = withCoordinator(true, reply) { port ->
        probe(port, host.pin)
    }

    @Test fun wrongPinnedCertificateStopsFallback() = withCoordinator(true, reply, expectRequest = false) { port ->
        rejectsWithoutFallback { probe(port, client.pin) }
    }

    @Test fun wrongAuthenticatedNetworkStopsFallback() = withCoordinator(true, reply.copyOf().also { it[16] = 0 }) { port ->
        rejectsWithoutFallback { probe(port, host.pin) }
    }

    @Test fun unenrolledClientCertificateStopsFallback() = withCoordinator(false, reply, expectRequest = false) { port ->
        rejectsWithoutFallback { probe(port, host.pin) }
    }

    @Test fun androidResponderReturnsExactReplyAndEofWithBothTlsVersions() {
        for (version in listOf("TLSv1.2", "TLSv1.3")) {
            withAndroidResponder { port ->
                androidResponderClient(port, host, TrustedConnection.ALPN, version) { tls ->
                    tls.outputStream.write(reply)
                    assertArrayEquals(reply, tls.inputStream.readNBytes(17))
                    assertEquals(-1, tls.inputStream.read())
                }
            }
        }
    }

    @Test fun overviewUsesOwnAlpnMutualPinsAndExactFrames() {
        val snapshot = "01002a0007466978747572650000000000000000000000000000000000000000000000000000000000000000ff".unhex()
        for (version in listOf("TLSv1.2", "TLSv1.3")) {
            for (id in listOf(network, UUID(0, 0))) {
                val request = if (id == network) reply else "0100000000000000000000000000000000".unhex()
                withOverviewResponder(id) { port ->
                    androidResponderClient(port, host, "clover-device-overview/1", version) { tls ->
                        tls.outputStream.write(request)
                        assertArrayEquals(snapshot, tls.inputStream.readNBytes(snapshot.size))
                        assertEquals(-1, tls.inputStream.read())
                    }
                }
            }
        }
        withOverviewResponder(network) { port ->
            Socket(loopback, port).use { raw ->
                raw.soTimeout = 3_000
                assertEquals(OverviewReply.Snapshot(DeviceHardware(model = "Fixture")),
                    TrustedConnection.overview(raw, host.manager, host.certificate, PairingPeer("Android", client.pin, network),
                        PairingCancellation(), ConnectionVerification()) {})
            }
        }
    }

    @Test fun overviewResponderNegotiatesV2WithTheSameRequestAndAnOfferCount() {
        withOverviewResponder(network) { port ->
            androidResponderClient(port, host, DeviceOverview.RECOVERY_ALPN, "TLSv1.3") { tls ->
                tls.outputStream.write(reply)
                val (hardware, offers) = DeviceOverview.receiveRecovery(tls.inputStream)
                assertEquals(OverviewReply.Snapshot(DeviceHardware(model = "Fixture")), hardware)
                assertEquals(emptyList<SavedConnection>(), offers)
            }
        }
    }

    @Test fun overviewClientReadsV1OnTheSameTlsConnection() = withCoordinator(true, byteArrayOf(2, 0, 0),
        protocol = "clover-device-overview/1") { port ->
        Socket(loopback, port).use { raw ->
            raw.soTimeout = 3_000
            val result = TrustedConnection.overviewWithOffers(raw, client.manager, client.certificate,
                PairingPeer("Legacy", host.pin, network), PairingCancellation(), ConnectionVerification()) {}
            assertEquals(OverviewReply.InventoryUnavailable, result.reply)
            assertFalse(result.recovery)
            assertEquals(emptyList<SavedConnection>(), result.offers)
        }
    }

    @Test fun independentlyDiscoveredOverviewDoesNotSendAnInventoryRequestToV1() =
        withCoordinator(true, byteArrayOf(), protocol = DeviceOverview.ALPN, expectRequest = false) { port ->
            Socket(loopback, port).use { raw ->
                raw.soTimeout = 3_000
                assertThrows(ConnectionRejected::class.java) {
                    TrustedConnection.overviewWithOffers(raw, client.manager, client.certificate,
                        PairingPeer("Legacy", host.pin, network), PairingCancellation(), ConnectionVerification(),
                        requireRecovery = true) { error("Legacy handshake reached the request") }
                }
            }
        }

    @Test fun overviewRejectsWrongUuidPinsAndCheckAlpn() {
        withOverviewResponder(network, reject = true) { port ->
            androidResponderClient(port, host, DeviceOverview.ALPN, "TLSv1.2") { tls ->
                tls.outputStream.write("0100000000000000000000000000000000".unhex())
                assertEquals(-1, tls.inputStream.read())
            }
        }
        for ((identity, protocol) in listOf(client to DeviceOverview.ALPN, host to TrustedConnection.ALPN)) {
            withOverviewResponder(network, reject = true) { port ->
                assertThrows(IOException::class.java) {
                    androidResponderClient(port, identity, protocol, "TLSv1.2") { error("Unexpected handshake success") }
                }
            }
        }
        withOverviewResponder(network, reject = true) { port ->
            rejectsWithoutFallback {
                Socket(loopback, port).use { raw ->
                    raw.soTimeout = 3_000
                    TrustedConnection.overview(raw, host.manager, host.certificate, PairingPeer("Wrong peer", host.pin, network),
                        PairingCancellation(), ConnectionVerification()) {}
                }
            }
        }
    }

    @Test fun sharedOverviewListenerServesBothDirectPeersWithoutLocalAction() {
        val serverIdentity = generate("overview-server")
        val legacy = PairingPeer("Same display name", host.pin, network)
        val roleFree = PairingPeer("Same display name", client.pin, emptyNetwork)
        val peers = listOf(legacy, roleFree).associateBy { it.fingerprint }
        val foreground = ForegroundOverview()
        val hardware = DeviceHardware(model = "Foreground hardware")
        ServerSocket(0, 1, loopback).use { server ->
            server.soTimeout = 3_000
            val task = FutureTask {
                repeat(3) { index ->
                    server.accept().use { socket ->
                        val serve = {
                            TrustedConnection.serveOverview(socket, serverIdentity.manager, serverIdentity.certificate,
                                PairingCancellation(), peers::get,
                                { hardware }) { _, publish -> foreground.publish(publish) }
                        }
                        if (index == 2) assertThrows(ConnectionRejected::class.java) { serve() } else serve()
                    }
                }
            }
            Thread(task).apply { isDaemon = true; start() }
            fun request(identity: Identity, id: UUID): OverviewReply = Socket(loopback, server.localPort).use { raw ->
                raw.soTimeout = 3_000
                TrustedConnection.overview(raw, identity.manager, identity.certificate, PairingPeer("Server", serverIdentity.pin, id),
                    PairingCancellation(), ConnectionVerification()) {}
            }
            try {
                val legacyReply = request(host, network)
                val roleFreeReply = request(client, emptyNetwork)
                assertThrows(ConnectionRejected::class.java) { request(host, emptyNetwork) }
                assertEquals(OverviewReply.Snapshot(hardware), legacyReply)
                assertEquals(OverviewReply.Snapshot(hardware), roleFreeReply)
            } finally {
                foreground.retire()()
                task.get(10, TimeUnit.SECONDS)
            }
        }
    }

    @Test fun v2HealthAcknowledgesOnlyTheExactEnrollmentAndRequiresReceipt() {
        for ((protocol, correctScope, receipt) in listOf(
            Triple(DeviceOverview.RECOVERY_ALPN, true, 3),
            Triple(DeviceOverview.RECOVERY_ALPN, true, 4),
            Triple(DeviceOverview.RECOVERY_ALPN, false, 3),
            Triple(DeviceOverview.ALPN, true, 3))) {
            val acknowledged = protocol == DeviceOverview.RECOVERY_ALPN && correctScope
            val success = acknowledged && receipt == 3
            val counted = java.util.concurrent.atomic.AtomicInteger()
            withOverviewResponder(network, reject = !success, collect = { error("Health read inventory") },
                offers = { error("Health read route offers") }, receipt = { counted.incrementAndGet() }) { port ->
                androidResponderClient(port, host, protocol, "TLSv1.2") { tls ->
                    val frame = DeviceOverview.request(if (correctScope) network else emptyNetwork)
                    frame[0] = 2
                    tls.outputStream.write(frame)
                    tls.outputStream.flush()
                    assertEquals(if (acknowledged) 2 else -1, tls.inputStream.read())
                    if (acknowledged) {
                        tls.outputStream.write(receipt)
                        tls.outputStream.flush()
                        // The client stays write-open; the server must close first.
                        if (success) assertEquals(4, tls.inputStream.read())
                        assertEquals(-1, tls.inputStream.read())
                    }
                }
            }
            assertEquals(if (success) 1 else 0, counted.get())
        }
    }

    @Test fun healthClientRequiresCompletionThenEofAndOffersOnlyV2() {
        fun health(port: Int, recheck: () -> Unit = {}) = Socket(loopback, port).use { raw ->
            raw.soTimeout = 3_000
            TrustedConnection.health(raw, client.manager, client.certificate, PairingPeer("Peer", host.pin, network),
                PairingCancellation(), ConnectionVerification(), recheck)
        }
        val checks = java.util.concurrent.atomic.AtomicInteger()
        var elapsed: Any? = null
        withCoordinator(true, byteArrayOf(2), protocol = DeviceOverview.RECOVERY_ALPN, health = true,
            completion = byteArrayOf(4)) { port ->
            elapsed = health(port) {
                // Neither the initial authorization nor the post-response authorization is RTT.
                Thread.sleep(if (checks.incrementAndGet() == 1) 700 else 350)
            }
        }
        org.junit.Assert.assertTrue("Successful health must return a measured RTT below the post-reply delay: $elapsed",
            (elapsed as? Long)?.let { it in 0 until 700_000_000L } == true)
        assertEquals(3, checks.get())
        for (completion in listOf(byteArrayOf(), byteArrayOf(5), byteArrayOf(4, 0))) {
            withCoordinator(true, byteArrayOf(2), protocol = DeviceOverview.RECOVERY_ALPN, health = true,
                completion = completion) { port ->
                assertThrows(ConnectionRejected::class.java) { health(port) }
            }
        }
        withCoordinator(true, byteArrayOf(), protocol = DeviceOverview.ALPN, expectRequest = false) { port ->
            assertThrows(ConnectionRejected::class.java) { health(port) }
        }
        withCoordinator(true, byteArrayOf(2), protocol = DeviceOverview.RECOVERY_ALPN, health = true,
            completion = byteArrayOf(4)) { port ->
            var authorization = 0
            assertThrows(ConnectionRejected::class.java) {
                health(port) { if (++authorization == 3) throw ConnectionRejected() }
            }
            assertEquals(3, authorization)
        }
    }

    @Test fun pingStopsWithoutRttOrLossWhenTheAuthenticatedReplyNeverCompletes() {
        for ((completion, holdOpen) in listOf(byteArrayOf() to false, byteArrayOf() to true, byteArrayOf(4) to true)) {
            withCoordinator(true, byteArrayOf(2), protocol = DeviceOverview.RECOVERY_ALPN, health = true,
                completion = completion, holdCompletionOpen = holdOpen) { port ->
                val updates = mutableListOf<PingProgress>()
                runPeerPing(PairingCancellation(), prepare = { { sample ->
                    val verification = ConnectionVerification(diagnostic = true)
                    Socket(loopback, port).use { raw ->
                        sample.run(raw, 2_000, verification::timedOut) {
                            TrustedConnection.health(raw, client.manager, client.certificate,
                                PairingPeer("Peer", host.pin, network), sample, verification) {}
                        }
                    }
                } }, update = updates::add)
                val end = updates.single()
                assertEquals(PingStatus.INCOMPLETE, end.status)
                assertEquals(emptyList<Long?>(), end.samples)
                assertEquals(null, end.unansweredPercent)
            }
        }
    }

    @Test fun healthRejectsEofWhenResponderRevokesAuthorizationAtReceipt() {
        var authorizations = 0
        withOverviewResponder(network, reject = true, collect = { error("Health read inventory") },
            offers = { error("Health read route offers") }, receipt = { error("Revoked receipt committed") },
            authorize = { respond -> if (++authorizations == 2) throw ConnectionRejected() else respond() }) { port ->
            Socket(loopback, port).use { raw ->
                raw.soTimeout = 3_000
                assertThrows(ConnectionRejected::class.java) {
                    TrustedConnection.health(raw, host.manager, host.certificate, PairingPeer("Peer", client.pin, network),
                        PairingCancellation(), ConnectionVerification()) {}
                }
            }
        }
        assertEquals(2, authorizations)
    }

    private fun withOverviewResponder(id: UUID, reject: Boolean = false,
        collect: () -> DeviceHardware? = { DeviceHardware(model = "Fixture") }, offers: () -> List<SavedConnection> = { emptyList() },
        receipt: (PairingPeer) -> Unit = {}, authorize: (() -> Unit) -> Unit = { it() }, clientWork: (Int) -> Unit) {
        val peer = PairingPeer("Peer", host.pin, id)
        ServerSocket(0, 1, loopback).use { server ->
            server.soTimeout = 3_000
            val task = FutureTask {
                server.accept().use { socket ->
                    val answer = {
                        TrustedConnection.serveOverview(socket, client.manager, client.certificate, PairingCancellation(),
                            { pin -> peer.takeIf { it.fingerprint == pin } }, collect, offers, receipt = receipt) { authenticated, respond ->
                            assertEquals(peer, authenticated)
                            authorize(respond)
                        }
                    }
                    if (reject) assertThrows(IOException::class.java) { answer() } else answer()
                }
            }
            Thread(task).apply { isDaemon = true; start() }
            try { clientWork(server.localPort) } finally { task.get(4, TimeUnit.SECONDS) }
        }
    }

    @Test fun androidResponderNeverRepliesToWrongNetworkOrRetiredTrust() {
        val checked = java.util.concurrent.atomic.AtomicInteger()
        val authorization: (() -> Unit) -> Unit = { checked.incrementAndGet(); throw ConnectionRejected() }
        withAndroidResponder(authorization, succeeds = false) { port ->
            androidResponderClient(port, host, TrustedConnection.ALPN, "TLSv1.2") { tls ->
                tls.outputStream.write(reply.copyOf().also { it[16] = 0 })
                assertEquals(-1, tls.inputStream.read())
            }
        }
        assertEquals(0, checked.get())
        withAndroidResponder(authorization, succeeds = false) { port ->
            androidResponderClient(port, host, TrustedConnection.ALPN, "TLSv1.2") { tls ->
                tls.outputStream.write(reply)
                assertEquals(-1, tls.inputStream.read())
            }
        }
        assertEquals(1, checked.get())
    }

    @Test fun androidResponderRejectsWrongCertificateAndEnrollmentAlpn() {
        for ((identity, protocol) in listOf(client to TrustedConnection.ALPN, host to PairingWire.QR_ALPN)) {
            withAndroidResponder(succeeds = false) { port ->
                assertThrows(IOException::class.java) {
                    androidResponderClient(port, identity, protocol, "TLSv1.2") { error("Unauthenticated handshake accepted") }
                }
            }
        }
    }

    @Test fun enrollmentOffersOnlySelectedModeAndNegotiatesV2OrMatchingV1OnOneConnection() {
        for (qr in listOf(false, true)) {
            val stem = if (qr) "storage-pairing-qr/" else "storage-pairing/"
            for (hostProtocols in listOf(arrayOf(stem + "2", stem + "1"), arrayOf(stem + "1"))) {
                val ssl = SSLContext.getInstance("TLS").apply { init(arrayOf(host.manager), null, null) }
                (ssl.serverSocketFactory.createServerSocket(0, 1, loopback) as SSLServerSocket).use { server ->
                    server.soTimeout = 3_000
                    val hostTask = FutureTask {
                        (server.accept() as SSLSocket).use { tls ->
                            tls.soTimeout = 3_000
                            tls.sslParameters = tls.sslParameters.apply { applicationProtocols = hostProtocols }
                            tls.handshakeApplicationProtocolSelector = java.util.function.BiFunction { _, offered ->
                                assertEquals(listOf(stem + "2", stem + "1"), offered)
                                hostProtocols.firstOrNull { it in offered }
                            }
                            tls.startHandshake()
                            assertEquals(hostProtocols.first(), tls.applicationProtocol)
                        }
                    }
                    Thread(hostTask).apply { isDaemon = true; start() }
                    val join = SSLContext.getInstance("TLS").apply { init(null, arrayOf(PairingCandidate(host.pin.unhex())), null) }
                    (join.socketFactory.createSocket(loopback, server.localPort) as SSLSocket).use { tls ->
                        tls.soTimeout = 3_000
                        tls.sslParameters = tls.sslParameters.apply { applicationProtocols = PairingWire.protocols(qr) }
                        tls.startHandshake()
                        assertEquals(hostProtocols.first(), tls.applicationProtocol)
                    }
                    hostTask.get(4, TimeUnit.SECONDS)
                }
            }
        }
    }

    @Test fun explicitRefreshEchoesTheNetworkBeforeSendingReceiverReady() {
        val lanReady = "520101c0a81408bdab".unhex()
        val verified = SavedConnection(PairingMode.LAN, "192.168.20.8", 48555)
        withAndroidResponder(refresh = { input, output, cancel ->
            val exchange = AutomaticRouteSetup.receive(input, output, cancel, open = { emptyList() }, probe = { route, _ ->
                assertEquals(verified, route)
            })
            assertEquals(listOf(verified), exchange.verified)
        }) { port ->
            androidResponderClient(port, host, "storage-route-refresh/1", "TLSv1.2") { tls ->
                tls.outputStream.write(reply)
                tls.outputStream.flush()
                assertArrayEquals(reply + byteArrayOf(0x52, 0x00), tls.inputStream.readNBytes(19))
                tls.outputStream.write(lanReady)
                tls.outputStream.flush()
                assertEquals(0x44, tls.inputStream.read())
                tls.outputStream.write(0x44)
                tls.outputStream.flush()
            }
        }
    }

    @Test fun explicitRefreshReceiverDoesNotCompleteWithoutPeerDone() {
        withAndroidResponder(succeeds = false, refresh = { input, output, cancel ->
            AutomaticRouteSetup.receive(input, output, cancel, open = { emptyList() }, probe = { _, _ -> error("No offer") })
        }) { port ->
            androidResponderClient(port, host, "storage-route-refresh/1", "TLSv1.3") { tls ->
                tls.outputStream.write(reply + byteArrayOf(0x52, 0x00))
                tls.outputStream.flush()
                assertArrayEquals(reply + byteArrayOf(0x52, 0x00, 0x44), tls.inputStream.readNBytes(20))
            }
        }
    }

    @Test fun refreshUsesDedicatedAlpnAndCompletesWithThePinnedPeer() {
        withAndroidResponder(refresh = { input, output, cancel ->
            AutomaticRouteSetup.receive(input, output, cancel, open = { emptyList() }, probe = { _, _ -> error("No offer") })
        }) { port ->
            val verify = ConnectionVerification()
            val cancellation = PairingCancellation()
            Socket(loopback, port).use { socket ->
                cancellation.run(socket, 3_000, verify::interrupted) {
                    val result = TrustedConnection.refresh(socket, host.manager, host.certificate,
                        PairingPeer("Android", client.pin, network), cancellation, verify) { input, output ->
                        AutomaticRouteSetup.join(input, output, cancellation, open = { emptyList() },
                            probe = { _, _ -> error("No offer") })
                    }
                    assertEquals(emptyList<SavedConnection>(), result.verified)
                }
            }
        }
    }

    @Test fun checkOnlyListenerRejectsRefreshAndRefreshRejectsWrongNetworkOrLeaf() {
        withAndroidResponder(succeeds = false) { port ->
            assertThrows(IOException::class.java) {
                androidResponderClient(port, host, "storage-route-refresh/1", "TLSv1.2") { error("Refresh reached check port") }
            }
        }
        val noSetup: (java.io.InputStream, java.io.OutputStream, PairingCancellation) -> Unit = { _, _, _ ->
            error("Unauthenticated refresh reached Ready")
        }
        withAndroidResponder(succeeds = false, refresh = noSetup) { port ->
            androidResponderClient(port, host, "storage-route-refresh/1", "TLSv1.2") { tls ->
                tls.outputStream.write(reply.copyOf().also { it[16] = 0 })
                assertEquals(-1, tls.inputStream.read())
            }
        }
        withAndroidResponder(succeeds = false, refresh = noSetup) { port ->
            assertThrows(IOException::class.java) {
                androidResponderClient(port, client, "storage-route-refresh/1", "TLSv1.2") { error("Unexpected certificate accepted") }
            }
        }
    }

    private fun withAndroidResponder(authorize: (() -> Unit) -> Unit = { it() }, succeeds: Boolean = true,
        refresh: ((java.io.InputStream, java.io.OutputStream, PairingCancellation) -> Unit)? = null,
        action: (Int) -> Unit) {
        val responder = TrustedConnection.Responder(client.manager, client.certificate, PairingPeer("PC", host.pin, network))
        ServerSocket(0, 1, loopback).use { server ->
            server.soTimeout = 3_000
            val task = FutureTask {
                server.accept().use { socket ->
                    if (succeeds) responder.respond(socket, refresh, recheck = authorize)
                    else assertThrows(IOException::class.java) { responder.respond(socket, refresh, recheck = authorize) }
                }
            }
            Thread(task).apply { isDaemon = true; start() }
            try { action(server.localPort) } finally { task.get(4, TimeUnit.SECONDS) }
        }
    }

    private fun androidResponderClient(port: Int, identity: Identity, alpn: String, version: String, action: (SSLSocket) -> Unit) {
        val ssl = SSLContext.getInstance("TLS").apply { init(arrayOf(identity.manager), arrayOf(PairingCandidate(client.pin.unhex())), null) }
        (ssl.socketFactory.createSocket(loopback, port) as SSLSocket).use { tls ->
            tls.soTimeout = 3_000
            tls.enabledProtocols = arrayOf(version)
            tls.sslParameters = tls.sslParameters.apply { applicationProtocols = arrayOf(alpn) }
            tls.startHandshake()
            assertEquals(alpn, tls.applicationProtocol)
            action(tls)
        }
    }

    @Test fun realPreCertificateHandshakeTimeoutIsUnavailable() {
        ServerSocket(0, 1, loopback).use { stalled ->
            assertThrows(ConnectionUnavailable::class.java) {
                TrustedConnection.check(listOf(lan), PairingCancellation()) { _, child ->
                    probe(stalled.localPort, host.pin, child, timeoutMs = 400)
                }
            }
        }
    }

    private fun rejectsWithoutFallback(action: () -> Unit) {
        assertThrows(ConnectionRejected::class.java) {
            TrustedConnection.check(listOf(lan), PairingCancellation()) { _, _ -> action() }
        }
    }

    private fun probe(port: Int, pin: String, cancellation: PairingCancellation = PairingCancellation(), timeoutMs: Long = 2_500) {
        val verification = ConnectionVerification()
        Socket().use { socket ->
            cancellation.run(socket, timeoutMs, verification::interrupted) {
                socket.connect(InetSocketAddress(loopback, port), timeoutMs.toInt())
                socket.soTimeout = timeoutMs.toInt()
                TrustedConnection.authenticate(socket, client.manager, client.certificate,
                    PairingPeer("Fixture coordinator", pin, network), cancellation, verification)
            }
        }
    }

    private fun withCoordinator(enrolled: Boolean, response: ByteArray, expectRequest: Boolean = true,
        protocol: String = "storage-connection/1", health: Boolean = false, completion: ByteArray = byteArrayOf(),
        holdCompletionOpen: Boolean = false, action: (Int) -> Unit) {
        val trust = object : X509TrustManager {
            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
            override fun checkClientTrusted(chain: Array<out X509Certificate>?, type: String?) {
                val cert = chain?.firstOrNull()
                if (!enrolled || cert == null || sha256(cert.encoded).hex() != client.pin) throw CertificateException()
            }
            override fun checkServerTrusted(chain: Array<out X509Certificate>?, type: String?) = error("Server-only fixture")
        }
        val ssl = SSLContext.getInstance("TLS").apply { init(arrayOf(host.manager), arrayOf(trust), null) }
        (ssl.serverSocketFactory.createServerSocket(0, 1, loopback) as SSLServerSocket).use { server ->
            server.soTimeout = 4_000
            val task = FutureTask {
                (server.accept() as SSLSocket).use { tls ->
                    tls.soTimeout = 4_000
                    tls.enabledProtocols = arrayOf("TLSv1.2")
                    tls.needClientAuth = true
                    tls.sslParameters = tls.sslParameters.apply { applicationProtocols = arrayOf(protocol) }
                    if (expectRequest) {
                        tls.startHandshake()
                        assertEquals(protocol, tls.applicationProtocol)
                        assertArrayEquals(if (health) reply.copyOf().also { it[0] = 2 } else reply, tls.inputStream.readNBytes(17))
                        tls.outputStream.write(response)
                        if (health) {
                            tls.outputStream.flush()
                            assertEquals(3, tls.inputStream.read())
                            tls.outputStream.write(completion)
                            tls.outputStream.flush()
                            if (holdCompletionOpen) assertEquals(-1, tls.inputStream.read())
                        }
                    } else {
                        assertThrows(java.io.IOException::class.java) { tls.startHandshake() }
                    }
                }
            }
            Thread(task, "trusted-connection-test-host").apply { isDaemon = true; start() }
            try { action(server.localPort) } finally { task.get(6, TimeUnit.SECONDS) }
        }
    }

    private class Identity(val certificate: X509Certificate, val manager: X509KeyManager) {
        val pin = sha256(certificate.encoded).hex()
    }

    companion object {
        private val loopback = InetAddress.getByName("127.0.0.1")
        private lateinit var directory: Path
        private lateinit var host: Identity
        private lateinit var client: Identity

        @JvmStatic @BeforeClass fun generateFixtureIdentities() {
            directory = Files.createTempDirectory("clover-connection-tls")
            host = generate("coordinator")
            client = generate("joiner")
        }

        @JvmStatic @AfterClass fun removeFixtureIdentities() {
            if (::directory.isInitialized) directory.toFile().deleteRecursively()
        }

        private fun generate(alias: String): Identity {
            val file = directory.resolve("$alias.p12")
            val password = "fixture-only"
            val executable = if (System.getProperty("os.name").orEmpty().startsWith("Windows")) "keytool.exe" else "keytool"
            val keytool = Path.of(System.getProperty("java.home"), "bin", executable).toString()
            val process = ProcessBuilder(keytool, "-genkeypair", "-keyalg", "RSA", "-keysize", "2048", "-dname", "CN=$alias",
                "-storetype", "PKCS12", "-keystore", file.toString(), "-storepass", password, "-alias", alias)
                .redirectErrorStream(true).start()
            if (!process.waitFor(20, TimeUnit.SECONDS)) {
                process.destroyForcibly()
                error("Timed out generating the TLS fixture identity")
            }
            check(process.exitValue() == 0) { process.inputStream.bufferedReader().use { it.readText() } }
            val store = KeyStore.getInstance("PKCS12").apply { Files.newInputStream(file).use { load(it, password.toCharArray()) } }
            val managers = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm()).apply { init(store, password.toCharArray()) }
            return Identity(store.getCertificate(alias) as X509Certificate, managers.keyManagers.filterIsInstance<X509KeyManager>().single())
        }
    }
}
