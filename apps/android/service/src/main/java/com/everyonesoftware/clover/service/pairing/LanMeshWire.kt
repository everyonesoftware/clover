package com.everyonesoftware.clover.service.pairing

import java.io.ByteArrayInputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.security.GeneralSecurityException
import java.security.NoSuchAlgorithmException
import java.security.Signature
import java.security.cert.CertificateFactory
import java.security.cert.X509Certificate
import java.security.interfaces.RSAPublicKey
import java.security.spec.MGF1ParameterSpec
import java.security.spec.PSSParameterSpec
import java.util.Base64
import java.util.Collections

internal data class LanMeshMember(val name: String, val address: InetAddress)
internal class LanMeshRoster internal constructor(val network: String, val revision: Long, val adminPin: String,
    val members: Map<String, LanMeshMember>, private val packet: ByteArray) {
    fun bytes() = packet.copyOf()
    fun samePacket(other: LanMeshRoster) = packet.contentEquals(other.packet)
}

/** Shared JVM/Android wire codec. No Android networking or trust state. */
internal object LanMeshWire {
    const val PORT = 48558
    const val ALPN = "clover-lan-mesh/1"
    const val LIMIT = 8192
    private const val PREFIX = "clover-mesh-v1:"
    const val MAX_INVITATION = PREFIX.length + ((LIMIT + 2) / 3) * 4
    private const val MAGIC = 0x434c4d31
    private val pss = PSSParameterSpec("SHA-256", "MGF1", MGF1ParameterSpec.SHA256, 32, 1)

    fun invitation(text: String): LanMeshRoster {
        if (!text.startsWith(PREFIX) || text.length !in (PREFIX.length + 4)..MAX_INVITATION) throw invalid()
        val encoded = text.substring(PREFIX.length)
        val packet = try { Base64.getDecoder().decode(encoded) } catch (_: IllegalArgumentException) { throw invalid() }
        if (Base64.getEncoder().encodeToString(packet) != encoded) throw invalid()
        return decode(packet)
    }

    fun decode(packet: ByteArray): LanMeshRoster {
        if (packet.size !in 1..LIMIT) throw invalid()
        val stable = packet.copyOf()
        val input = DataInputStream(ByteArrayInputStream(stable))
        fun bytes(size: Int) = ByteArray(size).also(input::readFully)
        fun identifier(size: Int) = bytes(size).also { if (it.all { b -> b == 0.toByte() }) throw invalid() }.hex()
        if (input.readInt() != MAGIC) throw invalid()
        val network = identifier(16)
        val revision = input.readInt().toLong() and 0xffffffffL
        if (revision == 0L) throw invalid()
        val der = bytes(input.readUnsignedShort().also { if (it !in 1..4096) throw invalid() })
        val admin = try {
            val source = ByteArrayInputStream(der)
            (CertificateFactory.getInstance("X.509").generateCertificate(source) as X509Certificate).also {
                if (source.available() != 0 || !it.encoded.contentEquals(der)) throw invalid()
            }
        } catch (_: GeneralSecurityException) { throw invalid() }
        val key = (admin.publicKey as? RSAPublicKey)?.takeIf { it.modulus.bitLength() >= 2048 } ?: throw invalid()
        val adminPin = sha256(der).hex()
        val count = input.readUnsignedByte().also { if (it !in 1..16) throw invalid() }
        val members = LinkedHashMap<String, LanMeshMember>(count)
        var previous = ""
        repeat(count) {
            val pin = identifier(32)
            if (pin <= previous) throw invalid()
            previous = pin
            val length = input.readUnsignedByte().also { if (it !in 1..128) throw invalid() }
            val name = PairingWire.decodeName(byteArrayOf(length.toByte()) + bytes(length))
            val address = InetAddress.getByAddress(bytes(4))
            if (!usable(address)) throw invalid()
            members[pin] = LanMeshMember(name, address)
        }
        if (adminPin !in members) throw invalid()
        val bodySize = stable.size - input.available()
        val signatureLength = input.readUnsignedShort()
        if (signatureLength != (key.modulus.bitLength() + 7) / 8 || signatureLength != input.available()) throw invalid()
        val signature = bytes(signatureLength)
        val valid = try {
            // Android providers may expose the digest-specific name for these same explicit parameters.
            val verifier = try { Signature.getInstance("RSASSA-PSS") }
                catch (_: NoSuchAlgorithmException) { Signature.getInstance("SHA256withRSA/PSS") }
            verifier.initVerify(key)
            verifier.setParameter(pss)
            verifier.update(stable, 0, bodySize)
            verifier.verify(signature)
        } catch (_: GeneralSecurityException) { false }
        if (!valid) throw invalid()
        return LanMeshRoster(network, revision, adminPin, Collections.unmodifiableMap(members), stable)
    }

    fun requireMembers(roster: LanMeshRoster, local: String, remote: String) {
        if (local == remote || local !in roster.members || remote !in roster.members) throw invalid()
    }

    fun effective(current: LanMeshRoster, incoming: LanMeshRoster, local: String, remote: String): LanMeshRoster {
        if (current.network != incoming.network || current.adminPin != incoming.adminPin) throw invalid()
        requireMembers(current, local, remote)
        requireMembers(incoming, local, remote)
        if (incoming.revision == current.revision && !incoming.samePacket(current)) throw invalid()
        return if (incoming.revision > current.revision) incoming else current
    }

    fun read(input: InputStream): LanMeshRoster {
        val data = DataInputStream(input)
        val size = data.readInt()
        if (size !in 1..LIMIT) throw invalid()
        return decode(ByteArray(size).also(data::readFully))
    }

    fun write(output: OutputStream, roster: LanMeshRoster) {
        val packet = roster.bytes()
        DataOutputStream(output).apply { writeInt(packet.size); write(packet); flush() }
    }

    fun usable(address: InetAddress): Boolean {
        val raw = address.address
        if (raw.size != 4) return false
        val first = raw[0].toInt() and 255
        val second = raw[1].toInt() and 255
        return first in 1..223 && first != 127 && !(first == 169 && second == 254) &&
            !(first == 100 && second in 64..127)
    }

    private fun invalid() = IOException("Invalid network invitation or mesh roster.")
}
