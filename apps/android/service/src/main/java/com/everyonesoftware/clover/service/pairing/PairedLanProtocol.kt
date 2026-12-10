package com.everyonesoftware.clover.service.pairing

import android.net.ssl.SSLSockets
import androidx.annotation.RequiresApi
import java.net.Socket
import java.security.cert.X509Certificate
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509KeyManager

/** Application framing runs only inside the exact-leaf mutual TLS transport. */
@RequiresApi(29)
internal object PairedLanProtocol {
    const val PORT = 48558
    const val ALPN = "clover-paired-lan/1"
    const val DEADLINE = 3_500L

    fun client(socket: Socket, key: X509KeyManager, leaf: X509Certificate, expected: String,
        admits: (String) -> Boolean, scoped: () -> Unit, outgoing: () -> List<PairedLanStatement>,
        accept: (String, List<PairedLanStatement>) -> Unit, configure: (SSLSocket) -> Unit = ::androidTls) {
        LanMeshProtocol.exchange(socket, key, leaf, true, { it == expected && admits(it) }, configure, ALPN) { tls, pin ->
            val sent = outgoing()
            if (!admits(pin)) throw ConnectionRejected()
            scoped()
            PairedLanWire.writeBundle(tls.outputStream, sent)
            val incoming = PairedLanWire.readBundle(tls.inputStream)
            scoped()
            if (incoming.none { it.pin == pin }) throw ConnectionRejected()
            accept(pin, incoming)
            scoped()
            if (!admits(pin)) throw ConnectionRejected()
        }
    }

    fun server(socket: Socket, key: X509KeyManager, leaf: X509Certificate, admits: (String) -> Boolean,
        scoped: () -> Unit, accept: (String, List<PairedLanStatement>, (List<PairedLanStatement>) -> Unit) -> Unit,
        configure: (SSLSocket) -> Unit = ::androidTls) {
        LanMeshProtocol.exchange(socket, key, leaf, false, admits, configure, ALPN) { tls, pin ->
            scoped()
            val incoming = PairedLanWire.readBundle(tls.inputStream)
            scoped()
            if (incoming.none { it.pin == pin }) throw ConnectionRejected()
            accept(pin, incoming) { reply ->
                if (!admits(pin)) throw ConnectionRejected()
                scoped()
                PairedLanWire.writeBundle(tls.outputStream, reply)
            }
        }
    }

    private fun androidTls(socket: SSLSocket) {
        // Android's TLS 1.2 provider exposes no per-socket renegotiation opt-out.
        if ("TLSv1.3" !in socket.supportedProtocols) throw MeshAuthenticationFailed()
        socket.enabledProtocols = arrayOf("TLSv1.3")
        if (SSLSockets.isSupportedSocket(socket)) SSLSockets.setUseSessionTickets(socket, false)
    }
}
