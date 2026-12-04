package com.everyonesoftware.storage.service.pairing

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
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLException
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509KeyManager
import javax.net.ssl.X509TrustManager

internal data class SavedConnection(val mode: PairingMode, val host: String, val port: Int) {
    fun target(): PairingTarget = PairingTarget.saved(host, port, mode)
}

internal class ConnectionUnavailable : IOException("The saved connection is unreachable.")
internal class ConnectionRejected : IOException("The connection did not authenticate the paired Windows PC and Storage network.")

/** After TLS presents a certificate, an unfinished check is no longer safe to retry elsewhere. */
internal class ConnectionVerification {
    private val certificateSeen = AtomicBoolean()
    fun sawCertificate() { certificateSeen.set(true) }
    fun interrupted(): IOException = if (certificateSeen.get()) ConnectionRejected() else ConnectionUnavailable()
}

internal object TrustedConnection {
    const val ALPN = "storage-connection/1"
    const val REFRESH_ALPN = "storage-route-refresh/1"
    const val REFRESH_PORT = 48553
    const val REFRESH_DEADLINE_MS = 12_000L
    const val ROUTE_DEADLINE_MS = 2_500L

    /** Client only. The connected socket has already been scoped by the Android transport. */
    @TargetApi(29)
    fun authenticate(socket: Socket, key: X509KeyManager, certificate: X509Certificate,
        coordinator: PairingPeer, cancellation: PairingCancellation, verification: ConnectionVerification) =
        authenticated(socket, key, certificate, coordinator, cancellation, verification, ALPN) { input, output ->
            exchange(input, output, coordinator.networkId)
        }

    @TargetApi(29)
    fun <T> refresh(socket: Socket, key: X509KeyManager, certificate: X509Certificate, coordinator: PairingPeer,
        cancellation: PairingCancellation, verification: ConnectionVerification,
        setup: (InputStream, OutputStream) -> T): T =
        authenticated(socket, key, certificate, coordinator, cancellation, verification, REFRESH_ALPN) { input, output ->
            echo(input, output, coordinator.networkId)
            setup(input, output)
        }

    @TargetApi(29)
    private fun <T> authenticated(socket: Socket, key: X509KeyManager, certificate: X509Certificate,
        coordinator: PairingPeer, cancellation: PairingCancellation, verification: ConnectionVerification, alpn: String,
        operation: (InputStream, OutputStream) -> T): T {
        val pin = coordinator.fingerprint.unhex()
        val candidate = PairingCandidate(pin, verification::sawCertificate)
        val context = SSLContext.getInstance("TLS").apply { init(arrayOf(key), arrayOf(candidate), null) }
        val tls = context.socketFactory.createSocket(socket, socket.inetAddress.hostAddress, socket.port, false) as SSLSocket
        try {
            tls.useClientMode = true
            tls.enabledProtocols = tls.supportedProtocols.filter { it == "TLSv1.3" || it == "TLSv1.2" }.toTypedArray()
            tls.sslParameters = tls.sslParameters.apply { applicationProtocols = arrayOf(alpn) }
            tls.startHandshake()
            val session = tls.session
            val leaf = session.peerCertificates.firstOrNull() ?: throw ConnectionRejected()
            val local = session.localCertificates?.firstOrNull() ?: throw ConnectionRejected()
            if (tls.applicationProtocol != alpn || !candidate.matchesAuthenticatedLeaf(sha256(leaf.encoded)) ||
                !MessageDigest.isEqual(local.encoded, certificate.encoded)) throw ConnectionRejected()
            cancellation.check()
            return operation(tls.inputStream, tls.outputStream).also { cancellation.check() }
        } catch (_: SocketTimeoutException) {
            throw verification.interrupted()
        } catch (_: SocketException) {
            throw verification.interrupted()
        } catch (_: SSLException) {
            // A TLS alert, certificate rejection or invalid TLS is not route unreachability.
            throw ConnectionRejected()
        } finally {
            runCatching { socket.close() }
            runCatching { tls.close() }
        }
    }

    private fun request(network: UUID) = ByteBuffer.allocate(17).put(1).putLong(network.mostSignificantBits)
        .putLong(network.leastSignificantBits).array()

    fun exchange(input: InputStream, output: OutputStream, network: UUID) {
        echo(input, output, network)
        try {
            if (input.read() != -1) throw ConnectionRejected()
        } catch (_: IOException) {
            throw ConnectionRejected()
        }
    }

    private fun echo(input: InputStream, output: OutputStream, network: UUID) {
        val frame = request(network)
        try {
            output.write(frame)
            output.flush()
            // Reject a known mismatch immediately, even if the peer then stalls.
            for (expected in frame) if (input.read() != (expected.toInt() and 0xff)) throw ConnectionRejected()
        } catch (_: IOException) {
            throw ConnectionRejected()
        }
    }

    /** A scoped ingress endpoint for this coordinator only, never an enrollment listener. */
    internal class Responder(key: X509KeyManager, private val certificate: X509Certificate, private val coordinator: PairingPeer) {
        private val pin = coordinator.fingerprint.unhex()
        private val context = SSLContext.getInstance("TLS").apply {
            init(arrayOf(key), arrayOf(object : X509TrustManager {
                override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
                override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                    throw CertificateException("Inbound connection check only.")
                }
                override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                    val leaf = chain?.firstOrNull() ?: throw CertificateException("Missing certificate.")
                    if (!MessageDigest.isEqual(sha256(leaf.encoded), pin)) throw CertificateException("Wrong device.")
                }
            }), null)
        }

        @TargetApi(29)
        fun respond(socket: Socket, refresh: ((InputStream, OutputStream, PairingCancellation) -> Unit)? = null,
            cancellation: PairingCancellation = PairingCancellation(),
            recheck: (() -> Unit) -> Unit) {
            val alpn = if (refresh == null) ALPN else REFRESH_ALPN
            val timeout = if (refresh == null) ROUTE_DEADLINE_MS else REFRESH_DEADLINE_MS
            cancellation.run(socket, timeout, { ConnectionUnavailable() }) {
                val tls = context.socketFactory.createSocket(socket, socket.inetAddress.hostAddress, socket.port, false) as SSLSocket
                tls.use {
                    tls.useClientMode = false
                    tls.needClientAuth = true
                    tls.enabledProtocols = tls.supportedProtocols.filter { it == "TLSv1.3" || it == "TLSv1.2" }.toTypedArray()
                    // The existing AndroidKeyStore identity can sign, not decrypt RSA key exchanges.
                    tls.enabledCipherSuites = tls.enabledCipherSuites.filterNot { it.startsWith("TLS_RSA_") }.toTypedArray()
                    tls.sslParameters = tls.sslParameters.apply { applicationProtocols = arrayOf(alpn) }
                    tls.startHandshake()
                    val leaf = tls.session.peerCertificates.firstOrNull() ?: throw ConnectionRejected()
                    val local = tls.session.localCertificates?.firstOrNull() ?: throw ConnectionRejected()
                    if (tls.applicationProtocol != alpn || !MessageDigest.isEqual(sha256(leaf.encoded), pin) ||
                        !MessageDigest.isEqual(local.encoded, certificate.encoded)) throw ConnectionRejected()
                    val frame = request(coordinator.networkId)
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
    }

    fun check(routes: List<SavedConnection>, cancellation: PairingCancellation,
        attempt: (SavedConnection, PairingCancellation) -> Unit): SavedConnection {
        cancellation.check()
        // There is at most one endpoint of each kind in the persisted record.
        for (mode in listOf(PairingMode.LAN, PairingMode.TAILSCALE)) {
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
