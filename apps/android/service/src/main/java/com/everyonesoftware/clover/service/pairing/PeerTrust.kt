package com.everyonesoftware.clover.service.pairing

import android.content.Context
import android.util.AtomicFile
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.File
import java.io.FileNotFoundException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.security.MessageDigest
import java.util.UUID

internal val PairingPeer.isRoleFree: Boolean get() = networkId == emptyNetwork

internal data class PairingDevices(val peers: List<PairingPeer>, val peerStoreUnavailable: Boolean = false)

internal class PeerTrust private constructor(
    private val open: () -> InputStream?,
    private val publish: ((OutputStream) -> Unit, (() -> Unit) -> Unit) -> Unit,
) {
    constructor(open: () -> InputStream?, publish: ((OutputStream) -> Unit) -> Unit) :
        this(open, { encode, commit -> commit { publish(encode) } })
    constructor(context: Context) : this(AtomicPeerTrust(File(context.noBackupFilesDir, "clover-peer-trust-v1")))
    private constructor(file: AtomicPeerTrust) : this(file::open, file::publish)

    fun enrollments(identity: () -> ByteArray): List<PairingEnrollment> = synchronized(lock) {
        open()?.use { PeerTrustRecord.read(it, identity()) }.orEmpty()
    }

    fun read(identity: () -> ByteArray): List<PairingPeer> = enrollments(identity).map { it.peer }

    // The signed direct-neighbor set must never race an ordinary pairing save or removal.
    fun <T> withPairedLanRoots(identity: () -> ByteArray, use: (List<PairingEnrollment>) -> T): T = synchronized(lock) {
        use(enrollments(identity).filter { it.peer.isRoleFree })
    }

    fun enrollment(peer: PairingPeer, identity: () -> ByteArray): PairingEnrollment = synchronized(lock) {
        if (!peer.isRoleFree) throw ConnectionRejected()
        enrollments(identity).singleOrNull { it.peer.fingerprint == peer.fingerprint } ?: throw ConnectionRejected()
    }

    fun <T> withCurrent(expected: PairingEnrollment, identity: () -> ByteArray, action: () -> T): T = synchronized(lock) {
        if (expected.generation == null || enrollment(expected.peer, identity) != expected) throw ConnectionRejected()
        action()
    }

    /** Durable mesh reads still recognize older role-free records without route generations. */
    fun <T> withMeshAdmin(adminPin: String, localPin: ByteArray, action: (PairingEnrollment) -> T): T = synchronized(lock) {
        val admin = enrollments { localPin }.singleOrNull { it.peer.isRoleFree && it.peer.fingerprint == adminPin }
            ?: throw MeshAdminPairingMissing()
        action(admin)
    }

    fun devices(legacy: PairingPeer?, identity: () -> ByteArray): PairingDevices {
        val legacyPeers = listOfNotNull(legacy)
        return try {
            PairingDevices(legacyPeers + readSeparate(legacy, identity))
        } catch (_: IOException) {
            PairingDevices(legacyPeers, peerStoreUnavailable = true)
        } catch (_: SecurityException) {
            PairingDevices(legacyPeers, peerStoreUnavailable = true)
        }
    }

    fun known(legacy: PairingPeer?, identity: () -> ByteArray): Set<String> =
        (listOfNotNull(legacy) + readSeparate(legacy, identity)).mapTo(hashSetOf()) { it.fingerprint }

    fun checkLegacyCandidate(fingerprint: String, identity: () -> ByteArray) {
        if (read(identity).any { it.fingerprint == fingerprint }) throw duplicate()
    }

    private fun readSeparate(legacy: PairingPeer?, identity: () -> ByteArray): List<PairingPeer> = read(identity).also { peers ->
        if (peers.any { it.fingerprint == legacy?.fingerprint }) throw duplicate()
    }

    fun save(identity: ByteArray, peer: PairingPeer, legacy: PairingPeer?, commit: (() -> Unit) -> Unit = { it() }): PairingEnrollment = synchronized(lock) {
        val peers = enrollments { identity }
        // The discovery result may be stale. Recheck both stores at publication.
        if (peer.fingerprint == legacy?.fingerprint || peers.any { it.peer.fingerprint in setOf(peer.fingerprint, legacy?.fingerprint) }) {
            throw duplicate()
        }
        val enrollment = PairingEnrollment(peer, identity.hex(), UUID.randomUUID())
        write(identity, peers + enrollment, commit)
        enrollment
    }

    fun remove(identity: () -> ByteArray, fingerprint: String): PairingEnrollment = synchronized(lock) {
        val pin = identity()
        val previous = enrollments { pin }
        val removed = previous.singleOrNull { it.peer.fingerprint == fingerprint }
            ?: throw IOException("The paired device is no longer saved.")
        // Keep an empty snapshot bound to the old identity, rather than resetting trust.
        write(pin, previous - removed)
        removed
    }

    private fun write(identity: ByteArray, peers: List<PairingEnrollment>, commit: (() -> Unit) -> Unit = { it() }) {
        publish({ PeerTrustRecord.write(it, identity, peers) }, commit)
        // AtomicFile.finishWrite logs some errors rather than throwing them.
        if (open()?.use { PeerTrustRecord.read(it, identity) } != peers) throw IOException("Could not save peer trust.")
    }

    private companion object {
        val lock = Any()
        fun duplicate() = IOException("This device is already paired.")
    }
}

private class AtomicPeerTrust(private val base: File) {
    private val file = AtomicFile(base)

    fun open(): InputStream? = try { file.openRead() } catch (e: FileNotFoundException) {
        if (base.exists() || File("$base.bak").exists()) throw IOException("Could not read saved peer trust.", e)
        null
    }

    fun publish(encode: (OutputStream) -> Unit, commit: (() -> Unit) -> Unit) {
        val stream = file.startWrite()
        try {
            encode(stream)
            stream.fd.sync()
            commit { file.finishWrite(stream) }
        } catch (e: Exception) {
            file.failWrite(stream)
            throw e
        }
    }
}

/** Bounded identity-bound snapshot. V1 entries have no route generation or automatic backfill. */
private object PeerTrustRecord {
    private const val MAGIC = 0x53505450 // SPTP
    private const val VERSION = 2
    private const val PIN_BYTES = 32
    private const val MAX_PEERS = 64

    fun write(output: OutputStream, identity: ByteArray, peers: List<PairingEnrollment>) {
        if (identity.size != PIN_BYTES || peers.size > MAX_PEERS) throw invalid()
        val pins = hashSetOf(identity.hex())
        val entries = peers.map { (peer, localPin, generation) ->
            if (!peer.isRoleFree || !fingerprintPattern.matches(peer.fingerprint) || !pins.add(peer.fingerprint)) throw invalid()
            if (localPin != identity.hex() || generation == emptyNetwork) throw invalid()
            Triple(peer.fingerprint.unhex(), generation ?: emptyNetwork, PairingWire.namePayload(peer.name))
        }
        val data = DataOutputStream(output)
        data.writeInt(MAGIC)
        data.writeByte(VERSION)
        data.write(identity)
        data.writeByte(entries.size)
        for ((pin, generation, name) in entries) {
            data.write(pin)
            data.writeLong(generation.mostSignificantBits)
            data.writeLong(generation.leastSignificantBits)
            data.write(name)
        }
    }

    fun read(input: InputStream, identity: ByteArray): List<PairingEnrollment> {
        val data = DataInputStream(input)
        fun bytes(size: Int) = ByteArray(size).also { data.readFully(it) }
        if (data.readInt() != MAGIC) throw invalid()
        val version = data.readUnsignedByte()
        if (version !in 1..VERSION) throw invalid()
        if (!MessageDigest.isEqual(bytes(PIN_BYTES), identity)) throw IOException("Saved peer trust does not match the local identity.")
        val count = data.readUnsignedByte()
        if (count > MAX_PEERS) throw invalid()
        val pins = hashSetOf(identity.hex())
        val peers = List(count) {
            val fingerprint = bytes(PIN_BYTES).hex()
            val generation = if (version == 1) null else UUID(data.readLong(), data.readLong()).takeUnless { it == emptyNetwork }
            val size = data.readUnsignedByte()
            if (!pins.add(fingerprint) || size !in 1..128) throw invalid()
            val peer = PairingPeer(PairingWire.decodeName(byteArrayOf(size.toByte()) + bytes(size)), fingerprint, emptyNetwork)
            PairingEnrollment(peer, identity.hex(), generation)
        }
        if (data.read() != -1) throw invalid()
        return peers
    }

    private fun invalid() = IOException("Invalid saved peer trust.")
}
