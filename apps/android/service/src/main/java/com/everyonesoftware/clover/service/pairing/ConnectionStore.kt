package com.everyonesoftware.clover.service.pairing

import android.content.Context
import android.util.AtomicFile
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.File
import java.io.FileNotFoundException
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.util.UUID

/** Separate from enrollment. Endpoints are route hints, never a source of identity. */
internal object ConnectionRecord {
    private const val MAGIC = 0x53524301 // SRC v1
    private const val PEER_MAGIC = 0x53525001 // SRP v1

    fun write(output: OutputStream, coordinator: PairingPeer, routes: List<SavedConnection>) {
        if (!fingerprintPattern.matches(coordinator.fingerprint) || coordinator.networkId == emptyNetwork ||
            routes.map { it.mode }.distinct().size != routes.size) throw invalid()
        val data = DataOutputStream(output)
        data.writeInt(MAGIC)
        data.write(coordinator.fingerprint.unhex())
        data.writeLong(coordinator.networkId.mostSignificantBits)
        data.writeLong(coordinator.networkId.leastSignificantBits)
        writeRoutes(data, routes)
    }

    fun writePeer(output: OutputStream, enrollment: PairingEnrollment, routes: List<SavedConnection>) {
        val generation = peerGeneration(enrollment)
        validatePeerRoutes(routes)
        val data = DataOutputStream(output)
        data.writeInt(PEER_MAGIC)
        data.write(enrollment.localPin.unhex())
        data.write(enrollment.peer.fingerprint.unhex())
        data.writeLong(generation.mostSignificantBits)
        data.writeLong(generation.leastSignificantBits)
        writeRoutes(data, routes)
    }

    private fun writeRoutes(data: DataOutputStream, routes: List<SavedConnection>) {
        if (routes.distinctBy { it.mode }.size != routes.size) throw invalid()
        data.writeByte(routes.size)
        for (route in routes) {
            if (route.target().host != route.host) throw invalid()
            data.writeByte(if (route.mode == PairingMode.LAN) 1 else 2)
            data.writeByte(route.host.length)
            data.write(route.host.toByteArray(Charsets.US_ASCII))
            data.writeShort(route.port)
        }
    }

    fun read(input: InputStream, coordinator: PairingPeer): List<SavedConnection> {
        val data = DataInputStream(input)
        if (data.readInt() != MAGIC) throw invalid()
        val pin = ByteArray(32).also { data.readFully(it) }.hex()
        val network = UUID(data.readLong(), data.readLong())
        if (network == emptyNetwork) throw invalid()
        val routes = readRoutes(data)
        return if (pin == coordinator.fingerprint && network == coordinator.networkId) routes else emptyList()
    }

    fun readPeer(input: InputStream, enrollment: PairingEnrollment): List<SavedConnection> {
        val generation = peerGeneration(enrollment)
        val data = DataInputStream(input)
        fun pin() = ByteArray(32).also(data::readFully).hex()
        if (data.readInt() != PEER_MAGIC || pin() != enrollment.localPin || pin() != enrollment.peer.fingerprint ||
            UUID(data.readLong(), data.readLong()) != generation) throw invalid()
        return readRoutes(data).also(::validatePeerRoutes)
    }

    private fun validatePeerRoutes(routes: List<SavedConnection>) {
        if (routes.any { it.port != AutomaticRouteSetup.PORT || it.target().address == null }) throw invalid()
    }

    private fun peerGeneration(enrollment: PairingEnrollment): UUID {
        if (!enrollment.peer.isRoleFree || !fingerprintPattern.matches(enrollment.peer.fingerprint) ||
            !fingerprintPattern.matches(enrollment.localPin) || enrollment.generation == emptyNetwork) throw invalid()
        return enrollment.generation ?: throw invalid()
    }

    private fun readRoutes(data: DataInputStream): List<SavedConnection> {
        val count = data.readUnsignedByte()
        if (count > 2) throw invalid()
        val routes = List(count) {
            val mode = when (data.readUnsignedByte()) {
                1 -> PairingMode.LAN
                2 -> PairingMode.TAILSCALE
                else -> throw invalid()
            }
            val host = ByteArray(data.readUnsignedByte()).also { data.readFully(it) }.toString(Charsets.US_ASCII)
            val route = SavedConnection(mode, host, data.readUnsignedShort())
            // Only canonical host and separate port are stored, never an invitation or endpoint URL.
            if (route.target().host != host) throw invalid()
            route
        }
        if (routes.map { it.mode }.distinct().size != count || data.read() != -1) throw invalid()
        return routes
    }

    private fun invalid() = IOException("Invalid saved Clover connections.")
}

internal class ConnectionStore(context: Context,
    private val finishWrite: (AtomicFile, FileOutputStream) -> Unit = AtomicFile::finishWrite) {
    private val root = context.noBackupFilesDir
    private val legacy = File(root, "clover-trusted-connections-v1")

    private fun base(enrollment: PairingEnrollment): File =
        File(root, "clover-trusted-connections-${enrollment.localPin}-${enrollment.generation ?: "legacy"}")

    private fun peerFile(enrollment: PairingEnrollment): File =
        File(root, "clover-peer-routes-${enrollment.localPin}-${enrollment.peer.fingerprint}-${enrollment.generation}")

    fun readPeer(enrollment: PairingEnrollment): List<SavedConnection> = synchronized(lock) {
        require(enrollment.peer.isRoleFree)
        if (enrollment.generation == null) emptyList()
        else readFile(peerFile(enrollment)) { ConnectionRecord.readPeer(it, enrollment) }.orEmpty()
    }

    fun savePeer(enrollment: PairingEnrollment, cancellation: PairingCancellation, routes: List<SavedConnection>,
        beforePublish: () -> Unit) = synchronized(lock) {
        val base = peerFile(enrollment)
        write(base, cancellation, { ConnectionRecord.writePeer(it, enrollment, routes) }, beforePublish)
        if (readFile(base) { ConnectionRecord.readPeer(it, enrollment) } != routes) throw IOException("Could not save peer routes.")
    }

    fun retirePeer(enrollment: PairingEnrollment) = synchronized(lock) {
        require(enrollment.peer.isRoleFree)
        if (enrollment.generation != null) AtomicFile(peerFile(enrollment)).delete()
    }

    fun read(coordinator: PairingPeer): List<SavedConnection> = synchronized(lock) {
        readFile(legacy, coordinator).orEmpty()
    }

    fun read(enrollment: PairingEnrollment): List<SavedConnection> = synchronized(lock) {
        readFile(base(enrollment), enrollment.peer) ?:
            if (enrollment.generation == null) readFile(legacy, enrollment.peer).orEmpty() else emptyList()
    }

    private fun readFile(base: File, coordinator: PairingPeer): List<SavedConnection>? =
        readFile(base) { ConnectionRecord.read(it, coordinator) }

    private fun readFile(base: File, decode: (InputStream) -> List<SavedConnection>): List<SavedConnection>? {
        val stream = try { AtomicFile(base).openRead() } catch (e: FileNotFoundException) {
            if (base.exists() || File("$base.bak").exists()) throw IOException("Could not read saved connections.", e)
            return null
        }
        return stream.use(decode)
    }

    fun update(coordinator: PairingPeer, cancellation: PairingCancellation? = null,
        edit: (List<SavedConnection>) -> List<SavedConnection>) =
        update(legacy, coordinator, cancellation, { read(coordinator) }, edit)

    fun update(enrollment: PairingEnrollment, cancellation: PairingCancellation? = null,
        edit: (List<SavedConnection>) -> List<SavedConnection>) =
        update(base(enrollment), enrollment.peer, cancellation, { read(enrollment) }, edit)

    fun retire(enrollment: PairingEnrollment) = synchronized(lock) {
        AtomicFile(base(enrollment)).delete()
        if (enrollment.generation == null) AtomicFile(legacy).delete()
    }

    private fun update(base: File, coordinator: PairingPeer, cancellation: PairingCancellation?,
        read: () -> List<SavedConnection>, edit: (List<SavedConnection>) -> List<SavedConnection>) = synchronized(lock) {
        cancellation?.check()
        val desired = edit(read())
        write(base, cancellation, { ConnectionRecord.write(it, coordinator, desired) })
        if (readFile(base, coordinator) != desired) throw IOException("Could not save Clover connections.")
    }

    private fun write(base: File, cancellation: PairingCancellation?, encode: (OutputStream) -> Unit,
        beforePublish: () -> Unit = {}) {
        cancellation?.check()
        val file = AtomicFile(base)
        val stream = file.startWrite()
        try {
            encode(stream)
            stream.fd.sync()
            val publish = { beforePublish(); finishWrite(file, stream) }
            if (cancellation == null) publish() else cancellation.publish(publish)
        } catch (e: Exception) {
            file.failWrite(stream)
            throw e
        }
    }

    private companion object { val lock = Any() }
}
