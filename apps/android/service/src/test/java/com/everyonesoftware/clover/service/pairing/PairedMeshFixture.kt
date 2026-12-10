package com.everyonesoftware.clover.service.pairing

import java.io.DataInputStream
import java.io.DataOutputStream
import java.net.Socket
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509TrustManager

/** Independent server for the bootstrap wire, never packaged in the product APK. */
internal object PairedMeshFixture {
    fun serve(raw: Socket, expected: String, packet: ByteArray, identity: Pair<X509Certificate, java.security.PrivateKey> = MeshFixture.admin,
        alpn: String = "clover-lan-mesh-join/1") {
        val trust = object : X509TrustManager {
            override fun getAcceptedIssuers() = emptyArray<X509Certificate>()
            override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) = throw CertificateException()
            override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                if (chain?.firstOrNull()?.let { sha256(it.encoded).hex() } != expected) throw CertificateException()
            }
        }
        val context = SSLContext.getInstance("TLS").apply { init(arrayOf(MeshFixture.keyManager(identity)), arrayOf(trust), null) }
        val tls = context.socketFactory.createSocket(raw, raw.inetAddress.hostAddress, raw.port, false) as SSLSocket
        tls.use {
            tls.useClientMode = false
            tls.needClientAuth = true
            tls.enabledProtocols = arrayOf("TLSv1.3")
            tls.sslParameters = tls.sslParameters.apply { applicationProtocols = arrayOf(alpn) }
            tls.startHandshake()
            check(tls.applicationProtocol == alpn)
            val input = DataInputStream(tls.inputStream)
            check(input.readInt() == 0) { "Bootstrap request was not four zero bytes" }
            val output = DataOutputStream(tls.outputStream)
            output.writeInt(packet.size)
            output.write(packet)
            output.flush()
            check(input.read() == -1) { "Unexpected extra bootstrap request data" }
        }
    }
}
