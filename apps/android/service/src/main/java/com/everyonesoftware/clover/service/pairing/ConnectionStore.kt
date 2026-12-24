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
import java.nio.ByteBuffer
import java.nio.file.Files
import java.nio.file.StandardCopyOption.ATOMIC_MOVE
import java.nio.file.StandardCopyOption.REPLACE_EXISTING
import java.util.UUID

/** Separate from enrollment. Endpoints are route hints, never a source of identity. */
internal object ConnectionRecord {
    private const val MAGIC = 0x53524301 // SRC v1
    private const val PEER_MAGIC = 0x53525001 // SRP v1
    const val RECOVERY_LIMIT_PER_MODE = 4
    private const val RECOVERY_MAGIC = 0x53524f01 // SRO v1, only TCP 48556 proof

    fun boundHeader(enrollment: PairingEnrollment, magic: Int) = ByteBuffer.allocate(100)
        .putInt(magic).put(enrollment.localPin.unhex()).put(enrollment.peer.fingerprint.unhex())
        .putLong(enrollment.peer.networkId.mostSignificantBits).putLong(enrollment.peer.networkId.leastSignificantBits)
        .putLong(enrollment.generation?.mostSignificantBits ?: 0).putLong(enrollment.generation?.leastSignificantBits ?: 0)
        .array()

    private fun recoveryHeader(enrollment: PairingEnrollment) = boundHeader(enrollment, RECOVERY_MAGIC)

    fun writeRecovery(output: OutputStream, enrollment: PairingEnrollment, routes: List<SavedConnection>,
        reserved: List<ByteArray> = emptyList()) {
        if (routes.distinct().size != routes.size || routes.groupingBy { it.mode }.eachCount().values.any {
                it > RECOVERY_LIMIT_PER_MODE }) throw invalid()
        output.write(recoveryHeader(enrollment))
        output.write(routes.size + reserved.size)
        for (route in routes) {
            val address = DeviceOverview.recoveryAddress(route) ?: throw invalid()
            output.write(1)
            output.write(address.address)
        }
        reserved.forEach { output.write(it) }
    }

    fun readRecovery(input: InputStream, enrollment: PairingEnrollment,
        retain: (ByteArray) -> Unit = {}): List<SavedConnection> {
        val data = DataInputStream(input)
        val header = recoveryHeader(enrollment)
        if (!header.contentEquals(ByteArray(header.size).also(data::readFully))) throw invalid()
        val count = data.readUnsignedByte()
        if (count > 2 * RECOVERY_LIMIT_PER_MODE) throw invalid()
        val seen = mutableSetOf<Pair<Int, String>>()
        val routes = (0 until count).mapNotNull {
            val mode = data.readUnsignedByte()
            if (mode !in 1..2) throw invalid()
            val address = ByteArray(4).also(data::readFully)
            val host = java.net.InetAddress.getByAddress(address).hostAddress ?: throw invalid()
            if (!seen.add(mode to host)) throw invalid()
            if (mode == 2) {
                retain(byteArrayOf(2) + address)
                return@mapNotNull null
            }
            SavedConnection(PairingMode.LAN, host, DeviceOverview.PORT).also {
                if (DeviceOverview.recoveryAddress(it) == null) throw invalid()
            }
        }
        if (data.read() != -1 || seen.groupingBy { it.first }.eachCount().values.any { it > RECOVERY_LIMIT_PER_MODE }) throw invalid()
        return routes
    }

    fun write(output: OutputStream, coordinator: PairingPeer, routes: List<SavedConnection>,
        reserved: List<ByteArray> = emptyList()) {
        if (!fingerprintPattern.matches(coordinator.fingerprint) || coordinator.networkId == emptyNetwork ||
            routes.map { it.mode }.distinct().size != routes.size) throw invalid()
        val data = DataOutputStream(output)
        data.writeInt(MAGIC)
        data.write(coordinator.fingerprint.unhex())
        data.writeLong(coordinator.networkId.mostSignificantBits)
        data.writeLong(coordinator.networkId.leastSignificantBits)
        writeRoutes(data, routes, reserved)
    }

    fun writePeer(output: OutputStream, enrollment: PairingEnrollment, routes: List<SavedConnection>,
        reserved: List<ByteArray> = emptyList()) {
        val generation = peerGeneration(enrollment)
        validatePeerRoutes(routes)
        val data = DataOutputStream(output)
        data.writeInt(PEER_MAGIC)
        data.write(enrollment.localPin.unhex())
        data.write(enrollment.peer.fingerprint.unhex())
        data.writeLong(generation.mostSignificantBits)
        data.writeLong(generation.leastSignificantBits)
        writeRoutes(data, routes, reserved)
    }

    private fun writeRoutes(data: DataOutputStream, routes: List<SavedConnection>, reserved: List<ByteArray>) {
        if (routes.distinctBy { it.mode }.size != routes.size) throw invalid()
        data.writeByte(routes.size + reserved.size)
        for (route in routes) {
            if (route.target().host != route.host) throw invalid()
            data.writeByte(1)
            data.writeByte(route.host.length)
            data.write(route.host.toByteArray(Charsets.US_ASCII))
            data.writeShort(route.port)
        }
        reserved.forEach { data.write(it) }
    }

    fun read(input: InputStream, coordinator: PairingPeer, retain: (ByteArray) -> Unit = {}): List<SavedConnection> {
        val data = DataInputStream(input)
        if (data.readInt() != MAGIC) throw invalid()
        val pin = ByteArray(32).also { data.readFully(it) }.hex()
        val network = UUID(data.readLong(), data.readLong())
        if (network == emptyNetwork) throw invalid()
        val current = pin == coordinator.fingerprint && network == coordinator.networkId
        val routes = readRoutes(data) { if (current) retain(it) }
        return if (current) routes else emptyList()
    }

    fun readPeer(input: InputStream, enrollment: PairingEnrollment, retain: (ByteArray) -> Unit = {}): List<SavedConnection> {
        val generation = peerGeneration(enrollment)
        val data = DataInputStream(input)
        fun pin() = ByteArray(32).also(data::readFully).hex()
        if (data.readInt() != PEER_MAGIC || pin() != enrollment.localPin || pin() != enrollment.peer.fingerprint ||
            UUID(data.readLong(), data.readLong()) != generation) throw invalid()
        return readRoutes(data, retain).also(::validatePeerRoutes)
    }

    private fun validatePeerRoutes(routes: List<SavedConnection>) {
        if (routes.any { it.port != AutomaticRouteSetup.PORT || it.target().address == null }) throw invalid()
    }

    private fun peerGeneration(enrollment: PairingEnrollment): UUID {
        if (!enrollment.peer.isRoleFree || !fingerprintPattern.matches(enrollment.peer.fingerprint) ||
            !fingerprintPattern.matches(enrollment.localPin) || enrollment.generation == emptyNetwork) throw invalid()
        return enrollment.generation ?: throw invalid()
    }

    private fun readRoutes(data: DataInputStream, retain: (ByteArray) -> Unit): List<SavedConnection> {
        val count = data.readUnsignedByte()
        if (count > 2) throw invalid()
        val seen = mutableSetOf<Int>()
        val routes = (0 until count).mapNotNull {
            val mode = data.readUnsignedByte()
            if (mode !in 1..2 || !seen.add(mode)) throw invalid()
            val bytes = ByteArray(data.readUnsignedByte()).also { data.readFully(it) }
            val port = data.readUnsignedShort()
            if (mode == 2) {
                // Keep historical bytes on LAN updates without interpreting them as an endpoint.
                retain(byteArrayOf(2, bytes.size.toByte()) + bytes + byteArrayOf((port ushr 8).toByte(), port.toByte()))
                return@mapNotNull null
            }
            val host = bytes.toString(Charsets.US_ASCII)
            val route = SavedConnection(PairingMode.LAN, host, port)
            // Only canonical host and separate port are stored, never an invitation or endpoint URL.
            if (route.target().host != host) throw invalid()
            route
        }
        if (data.read() != -1) throw invalid()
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

    // The protected enrollment uniquely owns this record, including an original legacy pairing with no generation.
    private fun recoveryFile(enrollment: PairingEnrollment) = File(root,
        "clover-overview-routes-${enrollment.localPin}-${enrollment.peer.fingerprint}-${enrollment.generation ?: "legacy"}")

    // The final publication gate may re-read the committed route through AtomicFile.openRead(),
    // which can delete a sibling named .new. Keep our manually synced staging file separate.
    private fun recoveryStage(base: File) = File("$base.stage")

    private fun preferencesFile(enrollment: PairingEnrollment) = File(root,
        "clover-overview-ip-preferences-${enrollment.localPin}-${enrollment.peer.fingerprint}-${enrollment.generation ?: "legacy"}")

    private fun preferences(enrollment: PairingEnrollment): Map<String, IpPreference> =
        readFile(preferencesFile(enrollment)) { IpPreferenceRecord.read(it, enrollment) }.orEmpty()

    fun overviewRouteAllowed(enrollment: PairingEnrollment, host: String): Boolean = synchronized(lock) {
        preferences(enrollment)[host] != IpPreference.SUPPRESSED
    }

    private fun overviewRoutes(enrollment: PairingEnrollment, preferred: Map<String, IpPreference>): List<SavedConnection> {
        val bootstrap = if (enrollment.peer.isRoleFree) readPeer(enrollment) else read(enrollment)
        val recovered = try { readRecovery(enrollment) } catch (_: IOException) { emptyList() }
        val manual = preferred.filterValues { it == IpPreference.MANUAL }.keys.map(::overviewIpRoute)
        return (manual + recovered + bootstrap).filter { preferred[it.host] != IpPreference.SUPPRESSED }.distinctBy { it.host }
    }

    fun readOverviewRoutes(enrollment: PairingEnrollment): List<SavedConnection> = synchronized(lock) {
        overviewRoutes(enrollment, preferences(enrollment))
    }

    fun readTrustedRoutes(enrollment: PairingEnrollment): List<SavedConnection> = synchronized(lock) {
        val preferred = preferences(enrollment)
        read(enrollment).filter { preferred[it.host] != IpPreference.SUPPRESSED }
    }

    private fun ipRows(routes: List<SavedConnection>, preferred: Map<String, IpPreference>) = routes.mapNotNull { route ->
        if (overviewIpAddress(route.host) == null) null else PeerIpRow(route.host, preferred[route.host] == IpPreference.MANUAL)
    }

    fun readOverviewIps(enrollment: PairingEnrollment): PeerIpSnapshot = synchronized(lock) {
        val preferred = preferences(enrollment)
        PeerIpSnapshot(enrollment, ipRows(overviewRoutes(enrollment, preferred), preferred))
    }

    private fun planIpChange(rows: List<PeerIpRow>, preferred: Map<String, IpPreference>, old: String?, new: String?): Map<String, IpPreference> {
        require(old != null || new != null)
        if (old != null && rows.none { it.host == old }) throw PeerIpEditError(PeerIpProblem.CHANGED)
        if (new != null && overviewIpAddress(new) == null) throw PeerIpEditError(PeerIpProblem.INVALID)
        if (new != null && new != old && rows.any { it.host == new }) throw PeerIpEditError(PeerIpProblem.DUPLICATE)
        return preferred.toMutableMap().apply {
            if (old != null && old != new) this[old] = IpPreference.SUPPRESSED
            if (new != null) this[new] = IpPreference.MANUAL
            if (size > IpPreferenceRecord.LIMIT || values.count { it == IpPreference.MANUAL } > IpPreferenceRecord.MANUAL_LIMIT) {
                throw PeerIpEditError(PeerIpProblem.LIMIT)
            }
        }
    }

    fun checkOverviewIpChange(enrollment: PairingEnrollment, old: String?, new: String?) = synchronized(lock) {
        val preferred = preferences(enrollment)
        planIpChange(ipRows(overviewRoutes(enrollment, preferred), preferred), preferred, old, new)
        Unit
    }

    // The service verifies the exact address first. Replacement and suppression share one atomic record.
    fun changeOverviewIp(enrollment: PairingEnrollment, old: String?, new: String?, cancel: PairingCancellation,
        publish: (() -> Unit) -> Unit): PeerIpSnapshot = synchronized(lock) {
        val base = preferencesFile(enrollment)
        val preferred = preferences(enrollment)
        val updated = planIpChange(ipRows(overviewRoutes(enrollment, preferred), preferred), preferred, old, new)
        val result = PeerIpSnapshot(enrollment, ipRows(overviewRoutes(enrollment, updated), updated))
        val staged = recoveryStage(base)
        cancel.check()
        try {
            FileOutputStream(staged).use {
                IpPreferenceRecord.write(it, enrollment, updated)
                it.fd.sync()
            }
            cancel.publish {
                publish { cancel.renameWhileSocketLive { Files.move(staged.toPath(), base.toPath(), ATOMIC_MOVE, REPLACE_EXISTING) } }
            }
        } finally { staged.delete() }
        if (preferences(enrollment) != updated) throw IOException("Could not save IP address preferences.")
        result
    }

    fun readRecovery(enrollment: PairingEnrollment): List<SavedConnection> = synchronized(lock) {
        readFile(recoveryFile(enrollment)) { ConnectionRecord.readRecovery(it, enrollment) }.orEmpty()
    }

    fun recover(enrollment: PairingEnrollment, route: SavedConnection, cancel: PairingCancellation,
        publish: (() -> Unit) -> Unit) = synchronized(lock) {
        fun recheck() {
            if (!overviewRouteAllowed(enrollment, route.host)) throw ConnectionRejected()
            cancel.checkNetwork()
        }
        recheck()
        val base = recoveryFile(enrollment)
        val reserved = mutableListOf<ByteArray>()
        val old = readFile(base) { ConnectionRecord.readRecovery(it, enrollment) { raw -> reserved.add(raw) } }.orEmpty()
        val updated = (listOf(route) + old).distinct()
        val ordered = PairingMode.entries.flatMap { mode ->
            updated.filter { it.mode == mode }.take(ConnectionRecord.RECOVERY_LIMIT_PER_MODE)
        }
        if (old == ordered) publish { cancel.check(); recheck() } else {
            // Finish all slow staging I/O before the final foreground and path gates. AtomicFile.finishWrite
            // would sync again between the final scope check and the rename.
            val staged = recoveryStage(base)
            cancel.check()
            try {
                FileOutputStream(staged).use {
                    ConnectionRecord.writeRecovery(it, enrollment, ordered, reserved)
                    it.fd.sync()
                }
                cancel.publish {
                    publish {
                        recheck()
                        Files.move(staged.toPath(), base.toPath(), ATOMIC_MOVE, REPLACE_EXISTING)
                    }
                }
            } finally { staged.delete() }
            if (readRecovery(enrollment) != ordered) throw IOException("Could not save verified overview route.")
        }
    }

    fun readPeer(enrollment: PairingEnrollment): List<SavedConnection> = synchronized(lock) {
        require(enrollment.peer.isRoleFree)
        if (enrollment.generation == null) emptyList()
        else readFile(peerFile(enrollment)) { ConnectionRecord.readPeer(it, enrollment) }.orEmpty()
    }

    fun savePeer(enrollment: PairingEnrollment, cancellation: PairingCancellation, routes: List<SavedConnection>,
        beforePublish: () -> Unit) = synchronized(lock) {
        val base = peerFile(enrollment)
        val reserved = mutableListOf<ByteArray>()
        readFile(base) { ConnectionRecord.readPeer(it, enrollment) { raw -> reserved.add(raw) } }
        write(base, cancellation, { ConnectionRecord.writePeer(it, enrollment, routes, reserved) }, beforePublish)
        if (readFile(base) { ConnectionRecord.readPeer(it, enrollment) } != routes) throw IOException("Could not save peer routes.")
    }

    fun retirePeer(enrollment: PairingEnrollment) = synchronized(lock) {
        require(enrollment.peer.isRoleFree)
        if (enrollment.generation != null) AtomicFile(peerFile(enrollment)).delete()
        retireRecovery(enrollment)
    }

    private fun retireRecovery(enrollment: PairingEnrollment) {
        val base = recoveryFile(enrollment)
        AtomicFile(base).delete()
        recoveryStage(base).delete()
        val preferred = preferencesFile(enrollment)
        AtomicFile(preferred).delete()
        recoveryStage(preferred).delete()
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

    private fun <T> readFile(base: File, decode: (InputStream) -> T): T? {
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
        retireRecovery(enrollment)
        if (enrollment.generation == null) AtomicFile(legacy).delete()
    }

    private fun update(base: File, coordinator: PairingPeer, cancellation: PairingCancellation?,
        read: () -> List<SavedConnection>, edit: (List<SavedConnection>) -> List<SavedConnection>) = synchronized(lock) {
        cancellation?.check()
        val desired = edit(read())
        val reserved = mutableListOf<ByteArray>()
        readFile(base) { ConnectionRecord.read(it, coordinator) { raw -> reserved.add(raw) } }
        write(base, cancellation, { ConnectionRecord.write(it, coordinator, desired, reserved) })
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
