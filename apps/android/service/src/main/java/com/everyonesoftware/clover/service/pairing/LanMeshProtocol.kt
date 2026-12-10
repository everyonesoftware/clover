package com.everyonesoftware.clover.service.pairing

import android.annotation.SuppressLint
import androidx.annotation.RequiresApi
import java.io.DataOutputStream
import java.io.IOException
import java.net.Socket
import java.net.SocketTimeoutException
import java.security.GeneralSecurityException
import java.security.MessageDigest
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509KeyManager
import javax.net.ssl.X509TrustManager

/** One request and one reply over a caller-owned scoped socket and deadline. Also runs on the JVM. */
@RequiresApi(29) // JSSE ALPN APIs also exist on the portable JDK.
internal object LanMeshProtocol {
    const val DEADLINE_MS = 3_500L
    private const val JOIN_ALPN = "clover-lan-mesh-join/1"

    fun <T> join(socket: Socket, key: X509KeyManager, certificate: X509Certificate, target: String,
        configure: (SSLSocket) -> Unit = {}, recheck: () -> Unit = {}, accept: (LanMeshRoster) -> T): T =
        exchange(socket, key, certificate, true, { it == target }, configure, JOIN_ALPN) { tls, _ ->
            recheck()
            val roster = meshConfirmation {
                DataOutputStream(tls.outputStream).apply { writeInt(0); flush() }
                LanMeshWire.read(tls.inputStream)
            }
            recheck()
            accept(roster)
        }

    fun <T> client(socket: Socket, key: X509KeyManager, certificate: X509Certificate, target: String,
        sent: LanMeshRoster, configure: (SSLSocket) -> Unit = {}, recheck: () -> Unit = {},
        accept: (LanMeshRoster) -> T): T {
        val local = sha256(certificate.encoded).hex()
        LanMeshWire.requireMembers(sent, local, target)
        return exchange(socket, key, certificate, true, { it == target }, configure) { tls, remote ->
            recheck()
            val incoming = meshConfirmation {
                LanMeshWire.write(tls.outputStream, sent)
                LanMeshWire.read(tls.inputStream).also {
                    LanMeshWire.effective(sent, it, local, remote)
                    // A responder must return its latest durable view, never an older revision.
                    if (it.revision < sent.revision) throw MeshConfirmationRejected()
                }
            }
            recheck()
            accept(incoming)
        }
    }

    fun serve(socket: Socket, key: X509KeyManager, certificate: X509Certificate, admits: (String) -> Boolean,
        configure: (SSLSocket) -> Unit = {}, recheck: () -> Unit = {},
        receive: (String, LanMeshRoster, (LanMeshRoster) -> Unit) -> Unit) {
        val local = sha256(certificate.encoded).hex()
        exchange(socket, key, certificate, false, admits, configure) { tls, remote ->
            recheck()
            val incoming = LanMeshWire.read(tls.inputStream)
            LanMeshWire.requireMembers(incoming, local, remote)
            recheck()
            receive(remote, incoming) { durable ->
                recheck()
                LanMeshWire.write(tls.outputStream, durable)
            }
        }
    }

    @SuppressLint("CustomX509TrustManager") // Admission is pinned to an exact leaf, not a public CA identity.
    internal fun <T> exchange(socket: Socket, key: X509KeyManager, certificate: X509Certificate,
        client: Boolean, admits: (String) -> Boolean, configure: (SSLSocket) -> Unit, alpn: String = LanMeshWire.ALPN,
        alternateServerAlpn: String? = null,
        operate: (SSLSocket, String) -> T): T {
        require(!client || alternateServerAlpn == null)
        val protocols = listOfNotNull(alpn, alternateServerAlpn)
        val local = sha256(certificate.encoded).hex()
        fun allowed(pin: String) = pin != local && admits(pin)
        val authenticated = AtomicBoolean()
        val trust = object : X509TrustManager {
            override fun getAcceptedIssuers() = emptyArray<X509Certificate>()
            override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) = verify(!client, chain)
            override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) = verify(client, chain)
            private fun verify(direction: Boolean, chain: Array<out X509Certificate>?) {
                val leaf = chain?.firstOrNull() ?: throw CertificateException("Missing mesh leaf.")
                if (!direction || !allowed(sha256(leaf.encoded).hex()) || !authenticated.compareAndSet(false, true)) {
                    throw CertificateException("Mesh leaf or handshake rejected.")
                }
            }
        }
        // The context is never reused; no TLS session can be resumed across mesh sockets.
        val tls = meshAuthentication {
            val context = SSLContext.getInstance("TLS").apply { init(arrayOf(key), arrayOf(trust), null) }
            context.socketFactory.createSocket(socket, socket.inetAddress.hostAddress, socket.port, false) as SSLSocket
        }
        tls.use {
            val remote = meshAuthentication {
                tls.useClientMode = client
                if (!client) tls.needClientAuth = true
                tls.enabledProtocols = tls.supportedProtocols.filter { it == "TLSv1.2" || it == "TLSv1.3" }.toTypedArray()
                // The protected Android RSA key can sign, not decrypt a static RSA exchange.
                tls.enabledCipherSuites = tls.enabledCipherSuites.filterNot { it.startsWith("TLS_RSA_") }.toTypedArray()
                tls.sslParameters = tls.sslParameters.apply { applicationProtocols = protocols.toTypedArray() }
                configure(tls)
                tls.startHandshake()
                val session = tls.session
                val peer = session.peerCertificates.firstOrNull()?.encoded?.let { sha256(it).hex() }
                    ?: throw MeshAuthenticationFailed()
                val ours = session.localCertificates?.firstOrNull() ?: throw MeshAuthenticationFailed()
                if (!authenticated.get() || !allowed(peer) || tls.applicationProtocol !in protocols ||
                    !MessageDigest.isEqual(ours.encoded, certificate.encoded)) throw MeshAuthenticationFailed()
                session.invalidate()
                peer
            }
            return operate(tls, remote)
        }
    }
}

private inline fun <T> meshAuthentication(handshake: () -> T): T = try { handshake() }
catch (_: SocketTimeoutException) { throw MeshUnavailable() }
catch (e: MeshUnavailable) { throw e }
catch (_: IOException) { throw MeshAuthenticationFailed() }
catch (_: GeneralSecurityException) { throw MeshAuthenticationFailed() }

internal inline fun <T> meshConfirmation(verify: () -> T): T = try { verify() }
catch (_: SocketTimeoutException) { throw MeshUnavailable() }
catch (_: IOException) { throw MeshConfirmationRejected() }
