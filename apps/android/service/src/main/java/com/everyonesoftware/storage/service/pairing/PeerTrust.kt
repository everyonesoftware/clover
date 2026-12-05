package com.everyonesoftware.storage.service.pairing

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

internal val PairingPeer.isRoleFree: Boolean get() = networkId == emptyNetwork

internal data class PairingDevices(val peers: List<PairingPeer>, val peerStoreUnavailable: Boolean = false)

internal class PeerTrust(
    private val open: () -> InputStream?,
    private val publish: ((OutputStream) -> Unit) -> Unit,
) {
    constructor(context: Context) : this(AtomicPeerTrust(File(context.noBackupFilesDir, "storage-peer-trust-v1")))
    private constructor(file: AtomicPeerTrust) : this(file::open, file::publish)

    fun read(identity: () -> ByteArray): List<PairingPeer> = synchronized(lock) {
        open()?.use { PeerTrustRecord.read(it, identity()) }.orEmpty()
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

    fun save(identity: ByteArray, peer: PairingPeer, legacy: PairingPeer?) = synchronized(lock) {
        val peers = readSeparate(legacy) { identity }
        // The discovery result may be stale. Recheck both stores at publication.
        if (peer.fingerprint == legacy?.fingerprint || peers.any { it.fingerprint == peer.fingerprint }) {
            throw duplicate()
        }
        write(identity, peers + peer)
    }

    fun remove(identity: () -> ByteArray, fingerprint: String) = synchronized(lock) {
        val pin = identity()
        val previous = read { pin }
        val remaining = previous.filterNot { it.fingerprint == fingerprint }
        if (remaining.size == previous.size) throw IOException("The paired device is no longer saved.")
        // Keep an empty snapshot bound to the old identity, rather than resetting trust.
        write(pin, remaining)
    }

    private fun write(identity: ByteArray, peers: List<PairingPeer>) {
        publish { PeerTrustRecord.write(it, identity, peers) }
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

    fun publish(encode: (OutputStream) -> Unit) {
        val stream = file.startWrite()
        try {
            encode(stream)
            stream.fd.sync()
        } catch (e: Exception) {
            file.failWrite(stream)
            throw e
        }
        file.finishWrite(stream)
    }
}

/** Bounded snapshot; only the local identity and approved peer names and pins are recorded. */
private object PeerTrustRecord {
    private const val MAGIC = 0x53505450 // SPTP
    private const val VERSION = 1
    private const val PIN_BYTES = 32
    private const val MAX_PEERS = 64

    fun write(output: OutputStream, identity: ByteArray, peers: List<PairingPeer>) {
        if (identity.size != PIN_BYTES || peers.size > MAX_PEERS) throw invalid()
        val pins = hashSetOf(identity.hex())
        val entries = peers.map { peer ->
            if (!peer.isRoleFree || !fingerprintPattern.matches(peer.fingerprint) || !pins.add(peer.fingerprint)) throw invalid()
            peer.fingerprint.unhex() to PairingWire.namePayload(peer.name)
        }
        val data = DataOutputStream(output)
        data.writeInt(MAGIC)
        data.writeByte(VERSION)
        data.write(identity)
        data.writeByte(entries.size)
        for ((pin, name) in entries) {
            data.write(pin)
            data.write(name)
        }
    }

    fun read(input: InputStream, identity: ByteArray): List<PairingPeer> {
        val data = DataInputStream(input)
        fun bytes(size: Int) = ByteArray(size).also { data.readFully(it) }
        if (data.readInt() != MAGIC || data.readUnsignedByte() != VERSION) throw invalid()
        if (!MessageDigest.isEqual(bytes(PIN_BYTES), identity)) throw IOException("Saved peer trust does not match the local identity.")
        val count = data.readUnsignedByte()
        if (count > MAX_PEERS) throw invalid()
        val pins = hashSetOf(identity.hex())
        val peers = List(count) {
            val fingerprint = bytes(PIN_BYTES).hex()
            val size = data.readUnsignedByte()
            if (!pins.add(fingerprint) || size !in 1..128) throw invalid()
            PairingPeer(PairingWire.decodeName(byteArrayOf(size.toByte()) + bytes(size)), fingerprint, emptyNetwork)
        }
        if (data.read() != -1) throw invalid()
        return peers
    }

    private fun invalid() = IOException("Invalid saved peer trust.")
}
