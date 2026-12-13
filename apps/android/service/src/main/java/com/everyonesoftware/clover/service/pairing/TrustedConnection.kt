package com.everyonesoftware.clover.service.pairing

import android.annotation.TargetApi
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.Socket
import java.net.SocketException
import java.net.SocketTimeoutException
import java.nio.ByteBuffer
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLException
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509KeyManager
import javax.net.ssl.X509TrustManager

internal data class SavedConnection(val mode: PairingMode, val host: String, val port: Int) {
    fun target(): PairingTarget = PairingTarget.saved(host, port, mode)
}

internal class ConnectionUnavailable : IOException("The saved connection is unreachable.")
internal class ConnectionRejected : IOException("The connection did not authenticate the paired Windows PC and Clover network.")

/** After TLS presents a certificate, an unfinished check is no longer safe to retry elsewhere. */
internal class ConnectionVerification(private val diagnostic: Boolean = false) {
    private enum class Phase { SCOPING, DIALING, REQUESTED, REPLIED }
    private val certificateSeen = AtomicBoolean()
    private val phase = AtomicReference(Phase.SCOPING)
    fun sawCertificate() { certificateSeen.set(true) }
    fun interrupted(): IOException = if (certificateSeen.get()) ConnectionRejected() else ConnectionUnavailable()
    fun dialing() { phase.set(Phase.DIALING) }
    fun requestingHealth() { phase.set(Phase.REQUESTED) }
    fun receivedHealth() { phase.set(Phase.REPLIED) }
    fun checkDiagnosticStop(cancellation: PairingCancellation) { if (diagnostic) cancellation.check() }
    fun incompleteHealth(): IOException = if (diagnostic) PingIncomplete() else ConnectionRejected()
    fun timedOut(): IOException = if (!diagnostic) interrupted() else when (phase.get()) {
        Phase.SCOPING -> interrupted()
        Phase.DIALING -> if (certificateSeen.get()) interrupted() else PingNoReply()
        Phase.REQUESTED -> PingNoReply()
        Phase.REPLIED -> PingIncomplete()
    }
}

internal object TrustedConnection {
    const val ALPN = "storage-connection/1"
    const val PEER_ALPN = "storage-peer-connection/1"
    const val REFRESH_ALPN = "storage-route-refresh/1"
    const val REFRESH_PORT = 48553
    const val REFRESH_DEADLINE_MS = 12_000L
    const val ROUTE_DEADLINE_MS = 2_500L

    /** Client only. The connected socket has already been scoped by the Android transport. */
    @TargetApi(29)
    fun authenticate(socket: Socket, key: X509KeyManager, certificate: X509Certificate,
        coordinator: PairingPeer, cancellation: PairingCancellation, verification: ConnectionVerification) =
        authenticated(socket, key, certificate, coordinator, cancellation, verification, arrayOf(checkProtocol(coordinator))) { input, output, _ ->
            exchange(input, output, checkRequest(coordinator))
        }

    @TargetApi(29)
    fun <T> refresh(socket: Socket, key: X509KeyManager, certificate: X509Certificate, coordinator: PairingPeer,
        cancellation: PairingCancellation, verification: ConnectionVerification,
        setup: (InputStream, OutputStream) -> T): T =
        authenticated(socket, key, certificate, coordinator, cancellation, verification, arrayOf(REFRESH_ALPN)) { input, output, _ ->
            echo(input, output, request(coordinator.networkId))
            setup(input, output)
        }

    @TargetApi(29)
    fun overview(socket: Socket, key: X509KeyManager, certificate: X509Certificate, peer: PairingPeer,
        cancellation: PairingCancellation, verification: ConnectionVerification, recheck: () -> Unit): OverviewReply =
        overviewWithOffers(socket, key, certificate, peer, cancellation, verification, recheck = recheck).reply

    data class OverviewExchange(val reply: OverviewReply, val offers: List<SavedConnection>, val recovery: Boolean)

    @TargetApi(29)
    fun overviewWithOffers(socket: Socket, key: X509KeyManager, certificate: X509Certificate, peer: PairingPeer,
        cancellation: PairingCancellation, verification: ConnectionVerification, requireRecovery: Boolean = false,
        recheck: () -> Unit): OverviewExchange =
        authenticated(socket, key, certificate, peer, cancellation, verification,
            if (requireRecovery) arrayOf(DeviceOverview.RECOVERY_ALPN) else overviewProtocols()) { input, output, protocol ->
            recheck()
            output.write(DeviceOverview.request(peer.networkId))
            output.flush()
            val recovery = protocol == DeviceOverview.RECOVERY_ALPN
            val (reply, offers) = if (recovery) DeviceOverview.receiveRecovery(input) else DeviceOverview.receive(input) to emptyList()
            OverviewExchange(reply, offers, recovery).also { recheck() }
        }

    private fun overviewProtocols() = arrayOf(DeviceOverview.RECOVERY_ALPN, DeviceOverview.ALPN)

    @TargetApi(29)
    fun health(socket: Socket, key: X509KeyManager, certificate: X509Certificate, peer: PairingPeer,
        cancellation: PairingCancellation, verification: ConnectionVerification, recheck: () -> Unit): Long =
        authenticated(socket, key, certificate, peer, cancellation, verification, arrayOf(DeviceOverview.RECOVERY_ALPN)) { input, output, _ ->
            recheck()
            val request = DeviceOverview.request(peer.networkId, DeviceOverview.HEALTH)
            verification.requestingHealth()
            val started = System.nanoTime()
            output.write(request)
            output.flush()
            val response = input.read()
            val elapsed = System.nanoTime() - started
            if (response != DeviceOverview.HEALTH) {
                if (response == -1 && socket.isClosed) verification.checkDiagnosticStop(cancellation)
                throw ConnectionRejected()
            }
            verification.receivedHealth()
            recheck()
            output.write(DeviceOverview.RECEIPT)
            output.flush()
            val completion = input.read()
            if (completion == -1) throw verification.incompleteHealth()
            if (completion != DeviceOverview.HEALTH_COMPLETE || input.read() != -1) throw ConnectionRejected()
            recheck()
            elapsed
        }

    @TargetApi(29)
    private fun <T> authenticated(socket: Socket, key: X509KeyManager, certificate: X509Certificate,
        coordinator: PairingPeer, cancellation: PairingCancellation, verification: ConnectionVerification, protocols: Array<String>,
        operation: (InputStream, OutputStream, String) -> T): T {
        if (coordinator.isRoleFree && protocols.any { it != PEER_ALPN && it !in overviewProtocols() }) throw ConnectionRejected()
        val pin = coordinator.fingerprint.unhex()
        val candidate = PairingCandidate(pin, verification::sawCertificate)
        val context = SSLContext.getInstance("TLS").apply { init(arrayOf(key), arrayOf(candidate), null) }
        val tls = context.socketFactory.createSocket(socket, socket.inetAddress.hostAddress, socket.port, false) as SSLSocket
        try {
            tls.useClientMode = true
            tls.enabledProtocols = tls.supportedProtocols.filter { it == "TLSv1.3" || it == "TLSv1.2" }.toTypedArray()
            tls.sslParameters = tls.sslParameters.apply { applicationProtocols = protocols }
            tls.startHandshake()
            val session = tls.session
            val leaf = session.peerCertificates.firstOrNull() ?: throw ConnectionRejected()
            val local = session.localCertificates?.firstOrNull() ?: throw ConnectionRejected()
            val protocol = tls.applicationProtocol
            if (protocol !in protocols || !candidate.matchesAuthenticatedLeaf(sha256(leaf.encoded)) ||
                !MessageDigest.isEqual(local.encoded, certificate.encoded)) throw ConnectionRejected()
            cancellation.check()
            return operation(tls.inputStream, tls.outputStream, protocol).also { cancellation.check() }
        } catch (_: SocketTimeoutException) {
            verification.checkDiagnosticStop(cancellation)
            throw verification.timedOut()
        } catch (_: SocketException) {
            verification.checkDiagnosticStop(cancellation)
            throw verification.interrupted()
        } catch (_: SSLException) {
            // A TLS alert, certificate rejection or invalid TLS is not route unreachability.
            // Conscrypt can report an SSL error when our deadline closes its underlying socket.
            if (socket.isClosed) verification.checkDiagnosticStop(cancellation)
            throw ConnectionRejected()
        } finally {
            runCatching { socket.close() }
            runCatching { tls.close() }
        }
    }

    private fun request(network: UUID) = ByteBuffer.allocate(17).put(1).putLong(network.mostSignificantBits)
        .putLong(network.leastSignificantBits).array()

    private fun checkProtocol(peer: PairingPeer) = if (peer.isRoleFree) PEER_ALPN else ALPN

    private fun checkRequest(peer: PairingPeer) = if (peer.isRoleFree) ByteArray(17).apply { this[0] = 1 }
        else request(peer.networkId)

    fun exchange(input: InputStream, output: OutputStream, network: UUID) = exchange(input, output, request(network))

    private fun exchange(input: InputStream, output: OutputStream, frame: ByteArray) {
        echo(input, output, frame)
        try {
            if (input.read() != -1) throw ConnectionRejected()
        } catch (_: IOException) {
            throw ConnectionRejected()
        }
    }

    private fun echo(input: InputStream, output: OutputStream, frame: ByteArray) {
        try {
            output.write(frame)
            output.flush()
            // Reject a known mismatch immediately, even if the peer then stalls.
            for (expected in frame) if (input.read() != (expected.toInt() and 0xff)) throw ConnectionRejected()
        } catch (_: IOException) {
            throw ConnectionRejected()
        }
    }

    /** A scoped ingress endpoint for this enrolled peer only, never an enrollment listener. */
    internal class Responder(private val key: X509KeyManager, private val certificate: X509Certificate, private val coordinator: PairingPeer) {
        private val pin = coordinator.fingerprint.unhex()


        @TargetApi(29)
        fun respond(socket: Socket, refresh: ((InputStream, OutputStream, PairingCancellation) -> Unit)? = null,
            cancellation: PairingCancellation = PairingCancellation(),
            recheck: (() -> Unit) -> Unit) {
            if (refresh != null && coordinator.isRoleFree) throw ConnectionRejected()
            val alpn = if (refresh == null) checkProtocol(coordinator) else REFRESH_ALPN
            val timeout = if (refresh == null) ROUTE_DEADLINE_MS else REFRESH_DEADLINE_MS
            serve(socket, key, certificate, cancellation, arrayOf(alpn), timeout, { MessageDigest.isEqual(it, pin) }) { tls, _ ->
                val frame = checkRequest(coordinator)
                for (expected in frame) if (tls.inputStream.read() != (expected.toInt() and 0xff)) throw ConnectionRejected()
                recheck {
                    cancellation.check()
                    tls.outputStream.write(frame)
                    tls.outputStream.flush()
                }
                refresh?.invoke(tls.inputStream, tls.outputStream, cancellation)
            }
        }
    }

    @TargetApi(29)
    fun serveOverview(socket: Socket, key: X509KeyManager, certificate: X509Certificate, cancellation: PairingCancellation,
        peerForPin: (String) -> PairingPeer?, collect: () -> DeviceHardware?, offers: () -> List<SavedConnection> = { emptyList() },
        hardwareGrant: () -> Long? = { 0L }, receipt: (PairingPeer) -> Unit = {},
        recheck: (PairingPeer, () -> Unit) -> Unit) {
        serve(socket, key, certificate, cancellation, overviewProtocols(), DeviceOverview.DEADLINE_MS,
            { peerForPin(it.hex()) != null }) { tls, pin ->
            val peer = peerForPin(pin.hex()) ?: throw ConnectionRejected()
            val readOffers = offers.takeIf { tls.applicationProtocol == DeviceOverview.RECOVERY_ALPN }
            DeviceOverview.respond(tls.inputStream, tls.outputStream, peer.networkId, collect, readOffers, hardwareGrant,
                { receipt(peer) }) { answer ->
                recheck(peer) { cancellation.check(); answer() }
            }
        }
    }

    @TargetApi(29)
    private fun serve(socket: Socket, key: X509KeyManager, certificate: X509Certificate, cancellation: PairingCancellation,
        protocols: Array<String>, timeout: Long, acceptsPin: (ByteArray) -> Boolean, operation: (SSLSocket, ByteArray) -> Unit) {
        cancellation.run(socket, timeout, { ConnectionUnavailable() }) {
            val context = SSLContext.getInstance("TLS").apply {
                init(arrayOf(key), arrayOf(object : X509TrustManager {
                    override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
                    override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                        throw CertificateException("Inbound connection check only.")
                    }
                    override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                        val leaf = chain?.firstOrNull() ?: throw CertificateException("Missing certificate.")
                        if (!acceptsPin(sha256(leaf.encoded))) throw CertificateException("Wrong device.")
                    }
                }), null)
            }
            val tls = context.socketFactory.createSocket(socket, socket.inetAddress.hostAddress, socket.port, false) as SSLSocket
            tls.use {
                tls.useClientMode = false
                tls.needClientAuth = true
                tls.enabledProtocols = tls.supportedProtocols.filter { it == "TLSv1.3" || it == "TLSv1.2" }.toTypedArray()
                // The existing AndroidKeyStore identity can sign, not decrypt RSA key exchanges.
                tls.enabledCipherSuites = tls.enabledCipherSuites.filterNot { it.startsWith("TLS_RSA_") }.toTypedArray()
                tls.sslParameters = tls.sslParameters.apply { applicationProtocols = protocols }
                tls.startHandshake()
                val leaf = tls.session.peerCertificates.firstOrNull() ?: throw ConnectionRejected()
                val local = tls.session.localCertificates?.firstOrNull() ?: throw ConnectionRejected()
                val pin = sha256(leaf.encoded)
                if (tls.applicationProtocol !in protocols || !acceptsPin(pin) ||
                    !MessageDigest.isEqual(local.encoded, certificate.encoded)) throw ConnectionRejected()
                cancellation.check()
                operation(tls, pin)
            }
        }
    }

    fun check(routes: List<SavedConnection>, cancellation: PairingCancellation,
        attempt: (SavedConnection, PairingCancellation) -> Unit): SavedConnection {
        cancellation.check()
        // There is at most one endpoint of each kind in the persisted record.
        for (mode in PairingMode.entries) {
            val route = routes.singleOrNull { it.mode == mode } ?: continue
            try {
                cancellation.withChild { child -> attempt(route, child) }
                cancellation.check()
                return route
            } catch (_: ConnectionUnavailable) {
                cancellation.check()
            }
        }
        throw ConnectionUnavailable()
    }
}
