package com.everyonesoftware.clover.service.pairing

import java.io.File
import java.io.FileNotFoundException
import java.io.IOException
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

    fun prepareJoin(invitation: LanMeshRoster, local: ByteArray): MeshJoinPreparation = synchronized(gate) {
        if (readPacket() != null) throw IOException("This device already joined a network.")
        val localPin = local.hex()
        if (localPin == invitation.adminPin || localPin !in invitation.members) throw MeshNotAdmitted()
        peers.withMeshAdmin(invitation.adminPin, local) { MeshJoinPreparation(it, resetEpoch) }
    }

    fun clear() = synchronized(gate) {
        // Invalidate pre-clear join preparations even across a reopened store. This app has one mesh.
        resetEpoch = Any()
        Files.deleteIfExists(file.toPath())
        if (!Files.notExists(file.toPath())) throw IOException("Could not clear the LAN network.")
    }

    fun join(invitation: LanMeshRoster, confirmed: LanMeshRoster, local: ByteArray, expected: MeshJoinPreparation,
        publish: (() -> Unit) -> Unit): LanMeshRoster = synchronized(gate) {
        if (expected.resetEpoch !== resetEpoch || readPacket() != null) throw IOException("Cannot join this network.")
        val localPin = local.hex()
        val adminPin = invitation.adminPin
        meshConfirmation {
            LanMeshWire.effective(invitation, confirmed, localPin, adminPin)
            // The TLS exchange used the invitation's exact source and destination.
            if (confirmed.revision < invitation.revision || listOf(localPin, adminPin).any {
                    invitation.members[it]?.address != confirmed.members[it]?.address
                }) throw MeshConfirmationRejected()
        }
        peers.withMeshAdmin(invitation.adminPin, local) {
            if (it != expected.enrollment) throw MeshAdminPairingMissing()
            save(confirmed, publish)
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
