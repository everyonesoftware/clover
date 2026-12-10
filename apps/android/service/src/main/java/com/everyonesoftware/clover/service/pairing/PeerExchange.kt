package com.everyonesoftware.clover.service.pairing

import android.annotation.TargetApi
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.Socket
import java.net.SocketException
import java.net.SocketTimeoutException
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.ScheduledThreadPoolExecutor
import java.util.concurrent.TimeUnit.MILLISECONDS
import java.util.concurrent.atomic.AtomicBoolean
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLHandshakeException
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

internal typealias PeerRouteExchange = (InputStream, OutputStream, PairingCancellation) -> Unit

internal sealed interface PeerQrAuthentication {
    class Receive(val claim: (ByteArray) -> Boolean) : PeerQrAuthentication
    class Scan(val offer: PeerQr, val certificateSeen: () -> Unit = {}) : PeerQrAuthentication
}

internal object PeerExchange {
    private const val INTRODUCTION_TIMEOUT_MS = 5_000L
    private val random = SecureRandom()
    private val timer = ScheduledThreadPoolExecutor(1) { task ->
        Thread(task, "peer-introduction-deadline").apply { isDaemon = true }
    }.apply { removeOnCancelPolicy = true }

    /** Takes ownership of the connected socket, which the caller has already scoped to an eligible path. */
    @TargetApi(29)
    fun run(socket: Socket, identity: DeviceIdentity, name: String, receiver: Boolean, expectedFingerprint: String?,
        cancellation: PairingCancellation, admit: (String) -> Boolean, confirm: (PairingChallenge) -> Boolean,
        save: (PairingPeer) -> Unit): Unit =
        run(socket, identity, name, receiver, expectedFingerprint, cancellation, admit, confirm, save, null)

    @TargetApi(29)
    fun run(socket: Socket, identity: DeviceIdentity, name: String, receiver: Boolean, expectedFingerprint: String?,
        cancellation: PairingCancellation, admit: (String) -> Boolean, confirm: (PairingChallenge) -> Boolean,
        save: (PairingPeer) -> Unit, routes: PeerRouteExchange?, qr: PeerQrAuthentication? = null,
        checkScope: () -> Unit = {}): Unit = cancellation.run(socket) {
        val expected = expectedFingerprint?.takeIf(fingerprintPattern::matches)?.unhex()
        if (!receiver && expected == null) throw IOException("Expected a canonical pairing fingerprint.")
        val scan = qr as? PeerQrAuthentication.Scan
        val certificateSeen = AtomicBoolean()
        val candidate = Candidate(receiver, expected, identity.fingerprint) {
            certificateSeen.set(true)
            scan?.certificateSeen?.invoke()
        }
        // A fresh context and a single socket per attempt prevent resuming another exchange.
        val context = SSLContext.getInstance("TLS").apply {
            init(arrayOf(identity.keyManager(serveChecks = receiver)), arrayOf(candidate), null)
        }
        val introducing = AtomicBoolean(true)
        val deadline = timer.schedule({
            if (introducing.compareAndSet(true, false)) {
                cancellation.networkLost(SocketTimeoutException("The peer did not complete the pairing introduction in time."))
            }
        }, INTRODUCTION_TIMEOUT_MS, MILLISECONDS)
        var layered: SSLSocket? = null
        try {
            val tls = (context.socketFactory.createSocket(socket, socket.inetAddress.hostAddress, socket.port, false)
                as SSLSocket).also { layered = it }
            tls.useClientMode = !receiver
            if (receiver) tls.needClientAuth = true
            tls.enabledProtocols = tls.supportedProtocols.filter { it == "TLSv1.2" || it == "TLSv1.3" }.toTypedArray()
            // The existing AndroidKeyStore private key can sign, not decrypt a static RSA key exchange.
            tls.enabledCipherSuites = tls.enabledCipherSuites.filterNot { it.startsWith("TLS_RSA_") }.toTypedArray()
            val protocols = if (qr != null) arrayOf(PairingWire.PEER_QR_ALPN)
                else if (routes == null) arrayOf(PairingWire.PEER_ALPN)
                else arrayOf(PairingWire.PEER_ALPN_V2, PairingWire.PEER_ALPN)
            tls.sslParameters = tls.sslParameters.apply { applicationProtocols = protocols }
            checkScope()
            try { tls.startHandshake() }
            catch (failure: IOException) {
                // Alerts and certificate errors remain terminal, even before the certificate callback.
                if (scan != null && !certificateSeen.get() && (failure is SocketTimeoutException ||
                        failure is SocketException || failure is EOFException ||
                        (failure is SSLHandshakeException && failure.cause is EOFException))) throw ConnectionUnavailable()
                if (scan != null && failure is javax.net.ssl.SSLException) throw ConnectionRejected()
                throw failure
            }
            val session = tls.session
            val peerLeaf = session.peerCertificates.firstOrNull() ?: throw SSLHandshakeException("Missing pairing peer certificate.")
            val localLeaf = session.localCertificates?.firstOrNull() ?: throw SSLHandshakeException("Missing local pairing certificate.")
            val pin = sha256(peerLeaf.encoded)
            if (tls.applicationProtocol !in protocols || !candidate.matches(pin) ||
                !MessageDigest.isEqual(identity.certificate.encoded, localLeaf.encoded)) {
                throw SSLHandshakeException("Pairing requires the configured identities and peer enrollment protocol.")
            }
            // Disallow session reuse and new handshakes on this socket after the initial authentication.
            session.invalidate()
            tls.enableSessionCreation = false
            cancellation.check()
            checkScope()
            val fingerprint = pin.hex()
            if (receiver && !admit(fingerprint)) throw IOException("Pairing request was not admitted.")
            val input = tls.inputStream
            val output = tls.outputStream
            when (qr) {
                is PeerQrAuthentication.Receive -> {
                    val proof = PairingWire.read(input, 11, 32)
                    try {
                        checkScope()
                        if (!qr.claim(proof)) throw PeerQr.invalid()
                    } finally { proof.fill(0) }
                    PairingWire.write(output, 12)
                }
                is PeerQrAuthentication.Scan -> {
                    if (!qr.offer.isCurrent(java.time.Instant.now().epochSecond)) throw PeerQr.invalid()
                    qr.offer.send(output)
                    PairingWire.read(input, 12)
                }
                null -> Unit
            }
            val (peer, challenge) = introduce(input, output, identity.fingerprint, pin, name, receiver, fingerprint, qr != null)
            // If the deadline won, don't open a prompt while the timer closes the underlying socket.
            if (!introducing.compareAndSet(true, false)) throw SocketTimeoutException("The pairing introduction timed out.")
            deadline.cancel(false)
            cancellation.check()
            approve(input, output, receiver, peer, challenge, cancellation, confirm, save)
            if ((tls.applicationProtocol == PairingWire.PEER_ALPN_V2 || qr != null) && routes != null) {
                try {
                    cancellation.withChild { phase ->
                        phase.run(socket, TrustedConnection.REFRESH_DEADLINE_MS,
                            { SocketTimeoutException("Automatic peer route setup timed out.") }) {
                            routes(input, output, phase)
                        }
                    }
                } catch (error: Exception) {
                    // JoinSaved already settled enrollment. The optional phase cannot undo it.
                    if (error is InterruptedException) Thread.currentThread().interrupt()
                }
            }
        } finally {
            introducing.set(false)
            deadline.cancel(false)
            // Unblock any decision reader before closing the SSL layer, including for native accepted sockets.
            runCatching { socket.close() }
            runCatching { layered?.close() }
        }
    }

    /** The transport already authenticated both exact leaves and selected introduced pairing. */
    fun introduced(input: InputStream, output: OutputStream, localPin: ByteArray, fingerprint: String,
        name: String, receiver: Boolean, cancellation: PairingCancellation, readyForApproval: () -> Unit,
        checkBeforeSave: () -> Unit, checkScope: () -> Unit, confirm: (PairingChallenge) -> Boolean,
        save: (PairingPeer) -> Unit) {
        checkBeforeSave()
        val (peer, challenge) = introduce(input, output, localPin, fingerprint.unhex(), name, receiver, fingerprint, qr = false)
        readyForApproval()
        approve(input, output, receiver, peer, challenge, cancellation, confirm, save, checkBeforeSave, checkScope)
    }

    private fun introduce(input: InputStream, output: OutputStream, localPin: ByteArray, peerPin: ByteArray,
        name: String, receiver: Boolean, fingerprint: String, qr: Boolean): Pair<PairingPeer, PairingChallenge> = with(PairingWire) {
        val localHello = namePayload(name)
        val peerHello: ByteArray
        if (receiver) {
            write(output, HOST_HELLO, localHello)
            peerHello = read(input, JOIN_HELLO, 2, MAX_NAME_HELLO)
        } else {
            peerHello = read(input, HOST_HELLO, 2, MAX_NAME_HELLO)
            write(output, JOIN_HELLO, localHello)
        }
        val peerName = decodeName(peerHello)
        val transcript = if (receiver) peerTranscript(localPin, peerPin, localHello, peerHello, qr)
            else peerTranscript(peerPin, localPin, peerHello, localHello, qr)
        val nonce = ByteArray(DIGEST_BYTES).also(random::nextBytes)
        val commitment = commit(receiver, transcript, nonce)
        val peerCommitment: ByteArray
        val peerNonce: ByteArray
        if (receiver) {
            write(output, HOST_COMMIT, commitment)
            peerCommitment = read(input, JOIN_COMMIT, DIGEST_BYTES)
            write(output, HOST_REVEAL, nonce)
            peerNonce = read(input, JOIN_REVEAL, DIGEST_BYTES)
        } else {
            peerCommitment = read(input, HOST_COMMIT, DIGEST_BYTES)
            write(output, JOIN_COMMIT, commitment)
            peerNonce = read(input, HOST_REVEAL, DIGEST_BYTES)
        }
        if (!MessageDigest.isEqual(peerCommitment, commit(!receiver, transcript, peerNonce))) {
            throw IOException("The pairing peer did not honor its commitment.")
        }
        if (!receiver) write(output, JOIN_REVEAL, nonce)
        val comparison = if (receiver) code(transcript, nonce, peerNonce) else code(transcript, peerNonce, nonce)
        PairingPeer(peerName, fingerprint, emptyNetwork) to PairingChallenge(peerName, comparison)
    }

    private fun approve(input: InputStream, output: OutputStream, receiver: Boolean, peer: PairingPeer,
        challenge: PairingChallenge, cancellation: PairingCancellation, confirm: (PairingChallenge) -> Boolean,
        save: (PairingPeer) -> Unit, beforeSave: () -> Unit = {}, afterSave: () -> Unit = {}): Unit = with(PairingWire) {
        val sendingApproval = AtomicBoolean()
        val remote = PairingWork("peer-remote-decision") {
            read(input, if (receiver) JOIN_APPROVED else HOST_SAVED)
            if (!receiver && !sendingApproval.get()) throw IOException("The receiver claimed trust before initiator approval.")
        }
        val decision = PairingWork("peer-local-decision") { cancellation.check(); beforeSave(); confirm(challenge) }
        try {
            cancellation.awaitEither(decision.result, remote.result)
            if (remote.result.isDone) cancellation.await(remote.result)
            if (!cancellation.await(decision.result)) {
                write(output, REJECTED)
                throw PairingDeclined()
            }
            beforeSave() // Recheck after the local approval, even if the peer has not approved yet.

            if (receiver) {
                cancellation.await(remote.result)
                cancellation.check()
                beforeSave()
                save(peer)
                uncertainOnFailure {
                    cancellation.check()
                    afterSave()
                    write(output, HOST_SAVED)
                    read(input, JOIN_SAVED)
                    cancellation.check()
                    afterSave()
                }
            } else {
                if (remote.result.isDone) cancellation.await(remote.result)
                cancellation.check()
                // The receiver might commit as soon as any portion of this write is delivered.
                uncertainOnFailure {
                    sendingApproval.set(true)
                    write(output, JOIN_APPROVED)
                    cancellation.await(remote.result)
                }
                uncertainOnFailure {
                    cancellation.check()
                    beforeSave()
                    save(peer)
                    cancellation.check()
                    afterSave()
                    write(output, JOIN_SAVED)
                }
            }
            cancellation.markEnrollmentConfirmed()
        } finally {
            decision.close()
            remote.close()
        }
    }

    private inline fun uncertainOnFailure(action: () -> Unit) {
        try { action() }
        catch (e: PairingDeclined) { throw e }
        catch (e: Exception) {
            if (e is InterruptedException) Thread.currentThread().interrupt()
            throw PairingUncertain(e)
        }
    }

    /** This trust manager is private to one enrollment handshake and cannot grant application trust. */
    private class Candidate(private val receiver: Boolean, private val expected: ByteArray?,
        private val local: ByteArray, private val onCertificate: () -> Unit) : X509TrustManager {
        private var authenticated: ByteArray? = null
        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
        override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            if (receiver) throw CertificateException("Expected the initiator certificate.")
            checkLeaf(chain)
        }
        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
            if (!receiver) throw CertificateException("Expected the receiver certificate.")
            checkLeaf(chain)
        }
        @Synchronized private fun checkLeaf(chain: Array<out X509Certificate>?) {
            onCertificate()
            if (authenticated != null) throw CertificateException("Pairing does not allow another TLS handshake.")
            val leaf = chain?.firstOrNull() ?: throw CertificateException("Missing pairing peer certificate.")
            val digest = sha256(leaf.encoded)
            if (MessageDigest.isEqual(digest, local)) throw CertificateException("Cannot pair a device with itself.")
            if (expected != null && !MessageDigest.isEqual(digest, expected)) {
                throw CertificateException("The pairing peer does not match the selected fingerprint.")
            }
            authenticated = digest
        }
        @Synchronized fun matches(pin: ByteArray): Boolean = authenticated?.let { MessageDigest.isEqual(it, pin) } == true
    }
}
