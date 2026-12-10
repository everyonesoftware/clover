package com.everyonesoftware.clover.service.pairing

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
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
import java.util.Collections

internal class PairedLanStatement internal constructor(val pin: String, val sequence: Long, val name: String,
    val addresses: List<InetAddress>, val neighbors: Set<String>, private val packet: ByteArray, private val bodySize: Int) {
    fun bytes() = packet.copyOf()
    fun sameBody(other: PairedLanStatement) = bodySize == other.bodySize && prefix(other.packet)
    fun matchesBody(body: ByteArray) = bodySize == body.size && prefix(body)
    private fun prefix(bytes: ByteArray) = (0 until bodySize).all { packet[it] == bytes[it] }
}

internal object PairedLanWire {
    const val LIMIT = 8192
    const val AUTHORS = 16
    private const val MAGIC = 0x434c5031 // CLP1
    private val zero = "00".repeat(32)
    val pss = PSSParameterSpec("SHA-256", "MGF1", MGF1ParameterSpec.SHA256, 32, 1)

    fun decode(packet: ByteArray): PairedLanStatement {
        if (packet.size !in 1..LIMIT) throw invalid()
        val stable = packet.copyOf()
        val input = DataInputStream(ByteArrayInputStream(stable))
        if (input.readInt() != MAGIC) throw invalid()
        val sequence = input.readLong().also { if (it <= 0) throw invalid() }
        val der = input.bytes(input.readUnsignedShort().also { if (it !in 1..4096) throw invalid() })
        val key = try {
            val source = ByteArrayInputStream(der)
            val leaf = CertificateFactory.getInstance("X.509").generateCertificate(source) as X509Certificate
            if (source.available() != 0 || !leaf.encoded.contentEquals(der)) throw invalid()
            rsa(leaf)
        } catch (_: GeneralSecurityException) { throw invalid() }
        val pin = sha256(der).hex()
        if (!validPin(pin)) throw invalid()
        val nameLength = input.readUnsignedByte().also { if (it !in 1..128) throw invalid() }
        val name = PairingWire.decodeName(byteArrayOf(nameLength.toByte()) + input.bytes(nameLength))
        val addresses = readOrdered(input, 4, 4).map { InetAddress.getByAddress(it) }
        if (addresses.any { !usable(it) }) throw invalid()
        val neighbors = readOrdered(input, AUTHORS, 32).map { it.hex() }.toSet()
        if (pin in neighbors || neighbors.any { !validPin(it) }) throw invalid()
        val bodySize = stable.size - input.available()
        val sigLength = input.readUnsignedShort()
        if (sigLength != (key.modulus.bitLength() + 7) / 8 || sigLength != input.available()) throw invalid()
        val signature = input.bytes(sigLength)
        val verified = try {
            val verifier = try { Signature.getInstance("RSASSA-PSS") }
                catch (_: NoSuchAlgorithmException) { Signature.getInstance("SHA256withRSA/PSS") }
            verifier.initVerify(key)
            verifier.setParameter(pss)
            verifier.update(stable, 0, bodySize)
            verifier.verify(signature)
        } catch (_: GeneralSecurityException) { false }
        if (!verified) throw invalid()
        return PairedLanStatement(pin, sequence, name, Collections.unmodifiableList(addresses),
            Collections.unmodifiableSet(neighbors), stable, bodySize)
    }

    private fun readOrdered(input: DataInputStream, limit: Int, size: Int): List<ByteArray> {
        var previous = ""
        return List(input.readUnsignedByte().also { if (it > limit) throw invalid() }) {
            input.bytes(size).also {
                val value = it.hex()
                if (value <= previous) throw invalid()
                previous = value
            }
        }
    }

    fun body(leaf: X509Certificate, sequence: Long, name: String, addresses: List<InetAddress>, roots: Set<String>): ByteArray {
        val der = leaf.encoded
        val pin = sha256(der).hex()
        rsa(leaf)
        val locals = addresses.distinct().sortedBy { it.address.hex() }
        if (sequence <= 0 || der.size !in 1..4096 || !validPin(pin) || pin in roots || roots.size > AUTHORS ||
            roots.any { !validPin(it) } || locals.size > 4 || locals.any { !usable(it) }) throw invalid()
        return ByteArrayOutputStream().also { bytes ->
            DataOutputStream(bytes).apply {
                writeInt(MAGIC)
                writeLong(sequence)
                writeShort(der.size)
                write(der)
                write(PairingWire.namePayload(name))
                writeByte(locals.size)
                locals.forEach { write(it.address) }
                writeByte(roots.size)
                roots.sorted().forEach { write(it.unhex()) }
            }
        }.toByteArray()
    }

    fun signed(body: ByteArray, sign: (ByteArray) -> ByteArray): PairedLanStatement {
        val signature = try { sign(body) } catch (ex: GeneralSecurityException) { throw IOException("Could not sign LAN statement", ex) }
        if (signature.isEmpty() || body.size > LIMIT - 2 - signature.size) throw invalid()
        return decode(ByteArrayOutputStream().also { bytes ->
            DataOutputStream(bytes).apply { write(body); writeShort(signature.size); write(signature) }
        }.toByteArray())
    }

    fun readBundle(input: InputStream): List<PairedLanStatement> {
        val data = DataInputStream(input)
        val count = data.readUnsignedByte().also { if (it !in 1..AUTHORS) throw invalid() }
        var previous = ""
        return List(count) {
            val length = data.readUnsignedShort().also { if (it !in 1..LIMIT) throw invalid() }
            decode(data.bytes(length)).also {
                if (it.pin <= previous) throw invalid()
                previous = it.pin
            }
        }
    }

    fun writeBundle(output: OutputStream, values: Collection<PairedLanStatement>) {
        if (values.size !in 1..AUTHORS || values.map { it.pin }.toSet().size != values.size) throw invalid()
        DataOutputStream(output).apply {
            writeByte(values.size)
            values.sortedBy { it.pin }.forEach {
                val bytes = it.bytes()
                writeShort(bytes.size)
                write(bytes)
            }
            flush()
        }
    }

    fun usable(address: InetAddress): Boolean {
        val raw = address.address
        if (raw.size != 4) return false
        val first = raw[0].toInt() and 255
        val second = raw[1].toInt() and 255
        return first in 1..223 && first != 127 && !(first == 169 && second == 254) && !(first == 100 && second in 64..127)
    }

    fun validPin(pin: String) = fingerprintPattern.matches(pin) && pin != zero
    private fun rsa(leaf: X509Certificate) = (leaf.publicKey as? RSAPublicKey)?.takeIf { it.modulus.bitLength() >= 2048 } ?: throw invalid()
    private fun DataInputStream.bytes(size: Int) = ByteArray(size).also(::readFully)
    private fun invalid() = IOException("Invalid signed paired LAN statement or bundle.")
}

internal object PairedLanGraph {
    fun members(statements: Map<String, PairedLanStatement>, local: String, roots: Set<String>): Set<String> =
        firstHops(statements, local, roots).keys

    /** Multi-source BFS. Sorted root pins win ties before descending to the next depth. */
    fun firstHops(statements: Map<String, PairedLanStatement>, local: String, roots: Set<String>): Map<String, String> {
        val found = roots.filter { it != local }.sorted().associateWithTo(linkedMapOf()) { it }
        val pending = ArrayDeque(found.keys)
        while (pending.isNotEmpty()) {
            val from = pending.removeFirst()
            for (to in statements[from]?.neighbors.orEmpty()) {
                if (to != local && to !in found && from in statements[to]?.neighbors.orEmpty()) {
                    found[to] = found.getValue(from)
                    pending.addLast(to)
                }
            }
        }
        return found
    }

    /** Decide on the whole bundle before changing durable state. Keep replay floors after disconnect. */
    fun merge(current: Map<String, PairedLanStatement>, incoming: List<PairedLanStatement>, local: String, roots: Set<String>): Map<String, PairedLanStatement> {
        val next = current.toMutableMap()
        for (statement in incoming) {
            val known = current[statement.pin]
            if (statement.pin == local && (known == null || statement.sequence > known.sequence)) throw invalidMerge()
            if (known != null && statement.sequence == known.sequence && !known.sameBody(statement)) throw invalidMerge()
            if (known == null || statement.sequence > known.sequence) next[statement.pin] = statement
        }
        val live = members(next, local, roots)
        val retained = next.filterKeys { it in current || it in live }
        if (retained.keys.count { it != local } >= PairedLanWire.AUTHORS) throw IOException("Paired LAN statement capacity reached.")
        return retained
    }

    private fun invalidMerge() = IOException("Conflicting paired LAN statement sequence.")
}
