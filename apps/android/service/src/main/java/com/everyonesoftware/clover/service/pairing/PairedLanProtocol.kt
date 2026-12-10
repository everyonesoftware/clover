package com.everyonesoftware.clover.service.pairing

import android.net.ssl.SSLSockets
import androidx.annotation.RequiresApi
import java.net.Socket
import java.net.SocketTimeoutException
import java.security.cert.X509Certificate
import java.util.concurrent.ScheduledThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509KeyManager

internal class IntroducedEnrollment(val name: String, val admits: (String) -> Boolean,
    val confirm: (PairingChallenge) -> Boolean, val save: (PairingPeer) -> Unit,
    val finished: () -> Unit = {})

/** Application framing runs only inside the exact-leaf mutual TLS transport. */
@RequiresApi(29)
internal object PairedLanProtocol {
    const val PORT = 48558
    const val ALPN = "clover-paired-lan/1"
    const val INTRODUCED_ALPN = "clover-introduced-pair/1"
    const val DEADLINE = 3_500L
    const val APPROVAL_MS = 90_000L
    private val timer = ScheduledThreadPoolExecutor(1) { Thread(it, "clover-introduced-deadline").apply { isDaemon = true } }
        .apply { removeOnCancelPolicy = true }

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
        configure: (SSLSocket) -> Unit = ::androidTls, attempt: PairingCancellation? = null,
        introduced: ((String, (IntroducedEnrollment) -> Unit) -> Unit)? = null) {
        fun exchange(ready: () -> Unit) {
            LanMeshProtocol.exchange(socket, key, leaf, false, admits, configure, ALPN,
                alternateServerAlpn = INTRODUCED_ALPN.takeIf { introduced != null }) { tls, pin ->
                scoped()
                if (tls.applicationProtocol == INTRODUCED_ALPN) {
                    checkNotNull(introduced)(pin) { enrollment ->
                        introducedFrames(tls, leaf, pin, true, checkNotNull(attempt), scoped, ready, enrollment)
                    }
                } else {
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
        }
        if (attempt == null) exchange {} else shortPhase(attempt, ::exchange)
    }

    fun introduce(socket: Socket, key: X509KeyManager, leaf: X509Certificate, expected: String,
        attempt: PairingCancellation, scoped: () -> Unit, enrollment: IntroducedEnrollment,
        configure: (SSLSocket) -> Unit = ::androidTls) {
        shortPhase(attempt) { ready ->
            scoped()
            LanMeshProtocol.exchange(socket, key, leaf, true, { it == expected && enrollment.admits(it) },
                configure, INTRODUCED_ALPN) { tls, pin ->
                introducedFrames(tls, leaf, pin, false, attempt, scoped, ready, enrollment)
            }
        }
    }

    private fun introducedFrames(tls: SSLSocket, leaf: X509Certificate, pin: String, receiver: Boolean,
        attempt: PairingCancellation, scoped: () -> Unit, ready: () -> Unit, enrollment: IntroducedEnrollment) {
        if (tls.session.protocol != "TLSv1.3") throw MeshAuthenticationFailed()
        fun current() {
            attempt.check()
            scoped()
            if (!enrollment.admits(pin)) throw ConnectionRejected()
        }
        var approvalDeadline: java.util.concurrent.ScheduledFuture<*>? = null
        try {
            PeerExchange.introduced(tls.inputStream, tls.outputStream, sha256(leaf.encoded), pin, enrollment.name,
                receiver, attempt, {
                    ready()
                    tls.soTimeout = APPROVAL_MS.toInt()
                    approvalDeadline = timer.schedule({ attempt.networkLost(SocketTimeoutException("Pairing timed out.")) },
                        APPROVAL_MS, TimeUnit.MILLISECONDS)
                }, ::current, scoped, enrollment.confirm, enrollment.save)
        } finally {
            approvalDeadline?.cancel(false)
            enrollment.finished()
        }
    }

    private fun shortPhase(attempt: PairingCancellation, exchange: (() -> Unit) -> Unit) {
        val pending = AtomicBoolean(true)
        val deadline = timer.schedule({
            if (pending.compareAndSet(true, false)) attempt.networkLost(SocketTimeoutException("Paired LAN handshake timed out."))
        }, DEADLINE, TimeUnit.MILLISECONDS)
        try {
            exchange {
                if (!pending.compareAndSet(true, false)) throw SocketTimeoutException("Paired LAN handshake timed out.")
                deadline.cancel(false)
            }
        } finally {
            pending.set(false)
            deadline.cancel(false)
        }
    }

    private fun androidTls(socket: SSLSocket) {
        // Android's TLS 1.2 provider exposes no per-socket renegotiation opt-out.
        if ("TLSv1.3" !in socket.supportedProtocols) throw MeshAuthenticationFailed()
        socket.enabledProtocols = arrayOf("TLSv1.3")
        if (SSLSockets.isSupportedSocket(socket)) SSLSockets.setUseSessionTickets(socket, false)
    }
}
