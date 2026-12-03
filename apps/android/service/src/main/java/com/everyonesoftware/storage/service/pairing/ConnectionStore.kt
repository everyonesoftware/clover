package com.everyonesoftware.storage.service.pairing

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

    fun write(output: OutputStream, coordinator: PairingPeer, routes: List<SavedConnection>) {
        if (!fingerprintPattern.matches(coordinator.fingerprint) || coordinator.networkId == emptyNetwork ||
            routes.map { it.mode }.distinct().size != routes.size) throw invalid()
        val data = DataOutputStream(output)
        data.writeInt(MAGIC)
        data.write(coordinator.fingerprint.unhex())
        data.writeLong(coordinator.networkId.mostSignificantBits)
        data.writeLong(coordinator.networkId.leastSignificantBits)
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
        val count = data.readUnsignedByte()
        if (count > 2 || network == emptyNetwork) throw invalid()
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
        return if (pin == coordinator.fingerprint && network == coordinator.networkId) routes else emptyList()
    }

    private fun invalid() = IOException("Invalid saved Storage connections.")
}

internal class ConnectionStore(context: Context,
    private val finishWrite: (AtomicFile, FileOutputStream) -> Unit = AtomicFile::finishWrite) {
    private val root = context.noBackupFilesDir
    private val legacy = File(root, "storage-trusted-connections-v1")

    private fun base(enrollment: PairingEnrollment): File =
        File(root, "storage-trusted-connections-${enrollment.localPin}-${enrollment.generation ?: "legacy"}")

    fun read(coordinator: PairingPeer): List<SavedConnection> = synchronized(lock) {
        readFile(legacy, coordinator).orEmpty()
    }

    fun read(enrollment: PairingEnrollment): List<SavedConnection> = synchronized(lock) {
        readFile(base(enrollment), enrollment.peer) ?:
            if (enrollment.generation == null) readFile(legacy, enrollment.peer).orEmpty() else emptyList()
    }

    private fun readFile(base: File, coordinator: PairingPeer): List<SavedConnection>? {
        val stream = try { AtomicFile(base).openRead() } catch (e: FileNotFoundException) {
            if (base.exists() || File("$base.bak").exists()) throw IOException("Could not read saved connections.", e)
            return null
        }
        return stream.use { ConnectionRecord.read(it, coordinator) }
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
        val file = AtomicFile(base)
        val stream = file.startWrite()
        try {
            ConnectionRecord.write(stream, coordinator, desired)
            stream.fd.sync()
            val publish = { finishWrite(file, stream) }
            if (cancellation == null) publish() else cancellation.publish(publish)
        } catch (e: Exception) {
            file.failWrite(stream)
            throw e
        }
        if (readFile(base, coordinator) != desired) throw IOException("Could not save Storage connections.")
    }

    private companion object { val lock = Any() }
}
