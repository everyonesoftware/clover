package com.everyonesoftware.clover.service.pairing

import android.annotation.SuppressLint
import androidx.annotation.RequiresApi
import java.io.IOException
import java.net.Socket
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

    fun <T> client(socket: Socket, key: X509KeyManager, certificate: X509Certificate, target: String,
        sent: LanMeshRoster, configure: (SSLSocket) -> Unit = {}, recheck: () -> Unit = {},
        accept: (LanMeshRoster) -> T): T {
        val local = sha256(certificate.encoded).hex()
        LanMeshWire.requireMembers(sent, local, target)
        return exchange(socket, key, certificate, true, { it == target }, configure) { tls, remote ->
            recheck()
            LanMeshWire.write(tls.outputStream, sent)
            val incoming = LanMeshWire.read(tls.inputStream)
            LanMeshWire.effective(sent, incoming, local, remote)
            // A responder must return its latest durable view, never a revision older than the request.
            if (incoming.revision < sent.revision) throw IOException("Mesh responder sent an older revision.")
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
    private fun <T> exchange(socket: Socket, key: X509KeyManager, certificate: X509Certificate,
        client: Boolean, admits: (String) -> Boolean, configure: (SSLSocket) -> Unit,
        operate: (SSLSocket, String) -> T): T {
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
        val context = SSLContext.getInstance("TLS").apply { init(arrayOf(key), arrayOf(trust), null) }
        val tls = context.socketFactory.createSocket(socket, socket.inetAddress.hostAddress, socket.port, false) as SSLSocket
        tls.use {
            tls.useClientMode = client
            if (!client) tls.needClientAuth = true
            tls.enabledProtocols = tls.supportedProtocols.filter { it == "TLSv1.2" || it == "TLSv1.3" }.toTypedArray()
            // The protected Android RSA key can sign, not decrypt a static RSA exchange.
            tls.enabledCipherSuites = tls.enabledCipherSuites.filterNot { it.startsWith("TLS_RSA_") }.toTypedArray()
            tls.sslParameters = tls.sslParameters.apply { applicationProtocols = arrayOf(LanMeshWire.ALPN) }
            configure(tls)
            tls.startHandshake()
            val session = tls.session
            val remote = session.peerCertificates.firstOrNull()?.encoded?.let { sha256(it).hex() }
                ?: throw IOException("Missing mesh peer identity.")
            val ours = session.localCertificates?.firstOrNull() ?: throw IOException("Missing local mesh identity.")
            if (!authenticated.get() || !allowed(remote) || tls.applicationProtocol != LanMeshWire.ALPN ||
                !MessageDigest.isEqual(ours.encoded, certificate.encoded)) throw IOException("Mesh TLS authentication failed.")
            session.invalidate()
            return operate(tls, remote)
        }
    }
}
