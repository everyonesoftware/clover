package com.everyonesoftware.storage.service.pairing

import java.net.InetAddress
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
    private val vpn = SavedConnection(PairingMode.TAILSCALE, "pc.example.ts.net", 48553)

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

    @Test fun fallbackAfterARealPreCertificateHandshakeTimeout() {
        ServerSocket(0, 1, loopback).use { stalled ->
            withCoordinator(true, reply) { healthyPort ->
                val selected = TrustedConnection.check(listOf(vpn, lan), PairingCancellation()) { route, child ->
                    val first = route == lan
                    probe(if (first) stalled.localPort else healthyPort, host.pin, child,
                        timeoutMs = if (first) 400 else 2_500)
                }
                assertEquals(vpn, selected)
            }
        }
    }

    private fun rejectsWithoutFallback(action: () -> Unit) {
        var fallback = false
        assertThrows(ConnectionRejected::class.java) {
            TrustedConnection.check(listOf(vpn, lan), PairingCancellation()) { route, _ ->
                if (route == lan) action() else fallback = true
            }
        }
        assertFalse(fallback)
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

    private fun withCoordinator(enrolled: Boolean, response: ByteArray, expectRequest: Boolean = true, action: (Int) -> Unit) {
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
                    tls.sslParameters = tls.sslParameters.apply { applicationProtocols = arrayOf("storage-connection/1") }
                    if (expectRequest) {
                        tls.startHandshake()
                        assertEquals("storage-connection/1", tls.applicationProtocol)
                        assertArrayEquals(reply, tls.inputStream.readNBytes(17))
                        tls.outputStream.write(response)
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
            directory = Files.createTempDirectory("storage-connection-tls")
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
