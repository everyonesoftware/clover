package com.everyonesoftware.storage.service.pairing

import android.content.Context
import android.util.AtomicFile
import java.io.DataInputStream
import java.io.File
import java.io.FileNotFoundException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.security.MessageDigest
import java.util.UUID

internal data class PairingEnrollment(val peer: PairingPeer, val localPin: String, val generation: UUID?)

/** A bounded, binary record. Never contains the invitation, address, or SAS. */
internal object PairingTrustRecord {
    private val magic = byteArrayOf(0x53, 0x50, 0x54)

    fun write(output: OutputStream, localPin: ByteArray, peer: PairingPeer, generation: UUID? = null) {
        val peerPin = peer.fingerprint.takeIf(fingerprintPattern::matches)?.unhex()
            ?: throw IOException("Invalid paired device identity.")
        if (localPin.size != 32 || peer.networkId == emptyNetwork || MessageDigest.isEqual(localPin, peerPin)) {
            throw IOException("Invalid paired device identity.")
        }
        val network = ByteBuffer.allocate(16).putLong(peer.networkId.mostSignificantBits)
            .putLong(peer.networkId.leastSignificantBits).array()
        val name = PairingWire.namePayload(peer.name)
        output.write(magic)
        output.write(if (generation == null) 1 else 2)
        output.write(localPin)
        if (generation != null) {
            if (generation == emptyNetwork) throw IOException("Invalid pairing generation.")
            output.write(ByteBuffer.allocate(16).putLong(generation.mostSignificantBits).putLong(generation.leastSignificantBits).array())
        }
        output.write(peerPin + network + name)
    }

    fun writeRetired(output: OutputStream, localPin: ByteArray) {
        output.write(magic + byteArrayOf(3) + localPin)
    }

    fun read(input: InputStream, localPin: ByteArray): PairingPeer =
        readEnrollment(input, localPin)?.peer ?: throw IOException("The pairing was retired.")

    fun readEnrollment(input: InputStream, localPin: ByteArray): PairingEnrollment? {
        val data = DataInputStream(input)
        fun bytes(length: Int) = ByteArray(length).also { data.readFully(it) }
        val header = bytes(magic.size)
        val version = data.readUnsignedByte()
        if (!header.contentEquals(magic) || version !in 1..3 || !MessageDigest.isEqual(bytes(32), localPin)) {
            throw IOException("Stored pairing trust does not match the local identity.")
        }
        if (version == 3) {
            if (data.read() != -1) throw IOException("Invalid retired pairing trust.")
            return null
        }
        val generation = if (version == 2) UUID(data.readLong(), data.readLong()) else null
        if (generation == emptyNetwork) throw IOException("Invalid pairing generation.")
        val peerPin = bytes(32)
        val network = UUID(data.readLong(), data.readLong())
        val nameSize = data.readUnsignedByte()
        if (nameSize !in 1..128 || network == emptyNetwork || MessageDigest.isEqual(localPin, peerPin)) {
            throw IOException("Invalid stored pairing trust.")
        }
        val name = PairingWire.decodeName(byteArrayOf(nameSize.toByte()) + bytes(nameSize))
        if (data.read() != -1) throw IOException("Invalid stored pairing trust.")
        return PairingEnrollment(PairingPeer(name, peerPin.hex(), network), localPin.hex(), generation)
    }
}

internal class PairingTrust(context: Context) {
    private val base = File(context.noBackupFilesDir, "storage-pairing-trust-v1")
    private val file = AtomicFile(base)

    fun read(identity: () -> DeviceIdentity): PairingEnrollment? = synchronized(lock) {
        val stream = try { file.openRead() } catch (e: FileNotFoundException) {
            if (base.exists() || File("$base.bak").exists()) throw IOException("Could not read saved pairing trust.", e)
            return@synchronized null
        }
        stream.use { PairingTrustRecord.readEnrollment(it, identity().fingerprint) }
    }

    fun save(identity: DeviceIdentity, peer: PairingPeer): PairingEnrollment = synchronized(lock) {
        val previous = read { identity }
        if (previous != null && (previous.peer.fingerprint != peer.fingerprint || previous.peer.networkId != peer.networkId)) {
            throw IOException("Refusing to replace the trusted coordinator.")
        }
        val generation = if (previous != null) previous.generation else UUID.randomUUID()
        val desired = PairingEnrollment(peer, identity.fingerprint.hex(), generation)
        write { PairingTrustRecord.write(it, identity.fingerprint, peer, generation) }
        if (read { identity } != desired) throw IOException("Could not save pairing trust.")
        desired
    }

    fun retire(enrollment: PairingEnrollment, identity: () -> DeviceIdentity) = withCurrent(enrollment, identity) {
        write { PairingTrustRecord.writeRetired(it, enrollment.localPin.unhex()) }
        if (!base.isFile || read(identity) != null) throw IOException("Could not retire pairing trust.")
    }

    fun <T> withCurrent(enrollment: PairingEnrollment, identity: () -> DeviceIdentity, action: () -> T): T = synchronized(lock) {
        val current = read(identity)
        if (current == null || current.copy(peer = current.peer.copy(name = enrollment.peer.name)) != enrollment) {
            throw ConnectionRejected()
        }
        action()
    }

    private fun write(encode: (OutputStream) -> Unit) {
        val stream = file.startWrite()
        try {
            encode(stream)
            stream.fd.sync()
        } catch (e: Exception) {
            file.failWrite(stream)
            throw e
        }
        file.finishWrite(stream)
        // AtomicFile reports certain I/O failures through logging rather than exceptions.
    }

    private companion object { val lock = Any() }
}
