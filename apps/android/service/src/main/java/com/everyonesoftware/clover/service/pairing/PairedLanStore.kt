package com.everyonesoftware.clover.service.pairing

import android.system.ErrnoException
import android.system.Os
import android.system.OsConstants
import androidx.annotation.RequiresApi
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.nio.file.Files
import java.nio.file.LinkOption.NOFOLLOW_LINKS
import java.nio.file.NoSuchFileException
import java.nio.file.StandardCopyOption.ATOMIC_MOVE
import java.nio.file.StandardCopyOption.REPLACE_EXISTING
import java.security.cert.X509Certificate

/** Separate durability namespace. Reading or writing it never opens the retired roster file. */
internal class PairedLanStore(private val open: () -> InputStream?, private val publish: ((OutputStream) -> Unit, (() -> Unit) -> Unit) -> Unit,
    private val openMarker: () -> InputStream?, private val publishMarker: (ByteArray) -> Unit,
    private val syncDirectory: () -> Unit = {}) {
    @RequiresApi(27)
    constructor(base: File) : this(base, ::syncPairedLanDirectory)
    constructor(base: File, syncDirectory: (File) -> Unit) : this(
        PairedLanFile(base), PairedLanFile(File("$base.initialized")), { syncDirectory(base.absoluteFile.parentFile!!) })
    private constructor(file: PairedLanFile, marker: PairedLanFile, syncDirectory: () -> Unit) : this(
        file::open, file::publish, marker::open, { pin -> marker.publish({ it.write(pin) }) { it() } }, syncDirectory)

    fun read(leaf: X509Certificate): Map<String, PairedLanStatement> = synchronized(gate) {
        read(sha256(leaf.encoded).hex())
    }

    fun local(leaf: X509Certificate, name: String, addresses: List<InetAddress>, roots: Set<String>,
        commit: (() -> Unit) -> Unit = { it() }, sign: (ByteArray) -> ByteArray): PairedLanStatement = synchronized(gate) {
        val pin = sha256(leaf.encoded).hex()
        val current = read(pin)
        val previous = current[pin]
        val sequence = previous?.sequence ?: 1
        val sameSequence = PairedLanWire.body(leaf, sequence, name, addresses, roots)
        if (previous?.matchesBody(sameSequence) == true) return@synchronized previous
        val body = if (previous == null) sameSequence else {
            if (sequence == Long.MAX_VALUE) throw IOException("Paired LAN sequence exhausted.")
            PairedLanWire.body(leaf, sequence + 1, name, addresses, roots)
        }
        val statement = PairedLanWire.signed(body, sign)
        save(pin, current + (pin to statement), commit)
        statement
    }

    fun merge(leaf: X509Certificate, roots: Set<String>, remote: String, incoming: List<PairedLanStatement>,
        commit: (() -> Unit) -> Unit): Map<String, PairedLanStatement> = synchronized(gate) {
        val pin = sha256(leaf.encoded).hex()
        val current = read(pin)
        val before = PairedLanGraph.members(current, pin, roots)
        if (pin !in current || remote !in before || incoming.none { it.pin == remote }) {
            throw IOException("Paired LAN exchange not authorized.")
        }
        val next = PairedLanGraph.merge(current, incoming, pin, roots)
        val after = PairedLanGraph.members(next, pin, roots)
        if (remote !in after) {
            // Preserve authenticated withdrawals and their replay floors, but not new membership from a rejected exchange.
            if (before.containsAll(after) && next != current) save(pin, next, commit)
            throw IOException("Paired LAN peer is no longer authorized.")
        }
        if (next != current) save(pin, next, commit)
        next
    }

    private fun read(pin: String): Map<String, PairedLanStatement> {
        val marker = readMarker(pin)
        val stored = readState(pin)
        if (stored == null) {
            if (marker) throw invalid()
            return emptyMap()
        }
        seal(pin, marker)
        return stored
    }

    private fun readState(pin: String): Map<String, PairedLanStatement>? = open()?.use { stream ->
        val data = DataInputStream(stream)
        if (data.readInt() != MAGIC || ByteArray(32).also(data::readFully).hex() != pin) throw invalid()
        val states = PairedLanWire.readBundle(data).associateBy { it.pin }
        if (pin !in states || data.read() != -1) throw invalid()
        states
    }

    private fun readMarker(pin: String): Boolean = openMarker()?.use { stream ->
        val data = DataInputStream(stream)
        if (ByteArray(32).also(data::readFully).hex() != pin || data.read() != -1) throw invalid()
        true
    } ?: false

    private fun seal(pin: String, marked: Boolean) {
        // Make the snapshot name durable first. If interrupted before the marker, only a validated
        // snapshot can finish initialization; no statement is returned for use before both are durable.
        syncDirectory()
        if (!marked) {
            publishMarker(pin.unhex())
            if (!readMarker(pin)) throw invalid()
            syncDirectory()
        }
    }

    private fun save(pin: String, statements: Map<String, PairedLanStatement>, commit: (() -> Unit) -> Unit) {
        val marker = readMarker(pin)
        publish({ output ->
            val data = DataOutputStream(output)
            data.writeInt(MAGIC)
            data.write(pin.unhex())
            PairedLanWire.writeBundle(data, statements.values)
        }, commit)
        val durable = readState(pin)
        if (durable == null || durable.keys != statements.keys || durable.any { (key, value) ->
                !value.bytes().contentEquals(statements.getValue(key).bytes())
            }) throw IOException("Could not save paired LAN statements.")
        seal(pin, marker)
    }

    private fun invalid() = IOException("Invalid durable paired LAN identity or sequence state.")

    private companion object {
        const val MAGIC = 0x43505331 // CPS1
        val gate = Any()
    }
}

private class PairedLanFile(private val base: File) {
    private val stage = File("$base.stage")
    private val oldBackup = File("$base.bak")
    private val oldStage = File("$base.new")

    fun open(): InputStream? {
        // A stage left by an interrupted write is not committed; never promote a backup over the sequence floor.
        if (!Files.notExists(oldBackup.toPath(), NOFOLLOW_LINKS)) throw IOException("Unexpected paired LAN backup.")
        return try { Files.newInputStream(base.toPath(), NOFOLLOW_LINKS) } catch (_: NoSuchFileException) {
            // A legacy AtomicFile write without its base is not proof of a fresh store.
            if (!Files.notExists(oldStage.toPath(), NOFOLLOW_LINKS)) throw IOException("Uncommitted legacy paired LAN state.")
            null
        }
    }

    fun publish(encode: (OutputStream) -> Unit, commit: (() -> Unit) -> Unit) {
        try {
            FileOutputStream(stage).use { stream ->
                encode(stream)
                stream.fd.sync()
            }
            commit { Files.move(stage.toPath(), base.toPath(), ATOMIC_MOVE, REPLACE_EXISTING) }
        } finally {
            stage.delete()
        }
    }
}

@RequiresApi(27)
private fun syncPairedLanDirectory(directory: File) {
    try {
        val descriptor = Os.open(directory.absolutePath, OsConstants.O_RDONLY or OsConstants.O_CLOEXEC, 0)
        try {
            if (!OsConstants.S_ISDIR(Os.fstat(descriptor).st_mode)) throw IOException("Invalid paired LAN directory.")
            Os.fsync(descriptor)
        } finally { Os.close(descriptor) }
    } catch (failure: ErrnoException) {
        throw IOException("Could not sync paired LAN directory.", failure)
    }
}
