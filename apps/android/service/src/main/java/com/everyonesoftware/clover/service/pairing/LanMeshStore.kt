package com.everyonesoftware.clover.service.pairing

import java.io.File
import java.io.FileNotFoundException
import java.io.IOException
import java.net.InetAddress
import java.nio.file.Files
import java.nio.file.StandardCopyOption.ATOMIC_MOVE
import java.nio.file.StandardCopyOption.REPLACE_EXISTING

internal class MeshJoinPreparation(val enrollment: PairingEnrollment, val resetEpoch: Any)

/** Separate, bounded, identity-bound roster. No invitations or route evidence are saved. */
internal class LanMeshStore(private val file: File, private val peers: PeerTrust) {
    fun read(local: () -> ByteArray): LanMeshRoster? = synchronized(gate) {
        val roster = readPacket() ?: return null
        val pin = local()
        LanMeshWire.requireMembers(roster, pin.hex(), roster.adminPin)
        peers.withMeshAdmin(roster.adminPin, pin) { roster }
    }

    fun prepareJoin(selected: PairingEnrollment, local: ByteArray): MeshJoinPreparation = synchronized(gate) {
        if (readPacket() != null) throw IOException("This device already joined a network.")
        withSelected(selected, local) { MeshJoinPreparation(selected, resetEpoch) }
    }

    fun requireJoin(expected: MeshJoinPreparation, local: ByteArray) = synchronized(gate) {
        requireEmpty(expected)
        withSelected(expected.enrollment, local) { }
    }

    private fun requireEmpty(expected: MeshJoinPreparation) {
        if (expected.resetEpoch !== resetEpoch || readPacket() != null) throw IOException("Cannot join this network.")
    }

    private fun <T> withSelected(expected: PairingEnrollment, local: ByteArray, action: () -> T): T {
        if (!expected.peer.isRoleFree || expected.generation == null || expected.localPin != local.hex() ||
            expected.peer.fingerprint == expected.localPin) throw MeshAdminPairingMissing()
        return peers.withMeshAdmin(expected.peer.fingerprint, local) {
            if (it != expected) throw MeshAdminPairingMissing()
            action()
        }
    }

    fun clear() = synchronized(gate) {
        // Invalidate pre-clear join preparations even across a reopened store. This app has one mesh.
        resetEpoch = Any()
        Files.deleteIfExists(file.toPath())
        if (!Files.notExists(file.toPath())) throw IOException("Could not clear the LAN network.")
    }

    fun join(confirmed: LanMeshRoster, local: ByteArray, expected: MeshJoinPreparation,
        localAddress: InetAddress, remoteAddress: InetAddress, currentLocal: () -> ByteArray = { local },
        publish: (() -> Unit) -> Unit): LanMeshRoster = synchronized(gate) {
        requireEmpty(expected)
        val localPin = local.hex()
        val adminPin = expected.enrollment.peer.fingerprint
        if (confirmed.adminPin != adminPin) throw MeshConfirmationRejected()
        val localMember = confirmed.members[localPin] ?: throw MeshNotAdmitted()
        if (localPin == adminPin || localMember.address != localAddress || confirmed.members[adminPin]?.address != remoteAddress) {
            throw MeshConfirmationRejected()
        }
        save(confirmed) { write ->
            withSelected(expected.enrollment, currentLocal()) { publish(write) }
        }
        confirmed
    }

    /** The same merge runs in either TLS direction. Servers answer while the durable view is still current. */
    fun <T> exchange(incoming: LanMeshRoster, local: ByteArray, remote: String, publish: (() -> Unit) -> Unit,
        finish: (LanMeshRoster) -> T): T = synchronized(gate) {
        val current = readPacket() ?: throw IOException("No joined network.")
        val effective = LanMeshWire.effective(current, incoming, local.hex(), remote)
        peers.withMeshAdmin(current.adminPin, local) {
            if (current !== effective) save(effective, publish)
            finish(effective)
        }
    }

    private fun readPacket(): LanMeshRoster? {
        val input = try { file.inputStream() } catch (error: FileNotFoundException) {
            if (file.exists()) throw error
            return null
        }
        return input.use {
            val bytes = ByteArray(LanMeshWire.LIMIT + 1)
            var size = 0
            while (size < bytes.size) {
                val count = it.read(bytes, size, bytes.size - size)
                if (count < 0) break
                size += count
            }
            LanMeshWire.decode(bytes.copyOf(size))
        }
    }

    private fun save(roster: LanMeshRoster, publish: (() -> Unit) -> Unit) {
        val directory = checkNotNull(file.parentFile)
        val staged = File.createTempFile("clover-mesh-", ".stage", directory)
        try {
            staged.outputStream().use { stream ->
                stream.write(roster.bytes())
                stream.fd.sync()
            }
            // The live scope plus foreground gate run after staging, directly at the atomic rename.
            publish { Files.move(staged.toPath(), file.toPath(), ATOMIC_MOVE, REPLACE_EXISTING) }
            if (readPacket()?.samePacket(roster) != true) throw IOException("Could not read back the saved mesh roster.")
        } finally {
            Files.deleteIfExists(staged.toPath())
        }
    }

    private companion object {
        val gate = Any()
        var resetEpoch = Any()
    }
}
