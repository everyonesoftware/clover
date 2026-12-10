package com.everyonesoftware.clover.service.pairing

import java.io.File
import java.io.FileNotFoundException
import java.io.IOException
import java.nio.file.Files
import java.nio.file.StandardCopyOption.ATOMIC_MOVE
import java.nio.file.StandardCopyOption.REPLACE_EXISTING

/** Separate, bounded, identity-bound roster. No invitations or route evidence are saved. */
internal class LanMeshStore(private val file: File, private val peers: PeerTrust) {
    fun read(local: () -> ByteArray): LanMeshRoster? = synchronized(gate) {
        val roster = readPacket() ?: return null
        val pin = local()
        LanMeshWire.requireMembers(roster, pin.hex(), roster.adminPin)
        peers.withMeshAdmin(roster.adminPin, pin) { roster }
    }

    fun prepareJoin(invitation: LanMeshRoster, local: ByteArray): PairingEnrollment = synchronized(gate) {
        if (readPacket() != null) throw IOException("This device already joined a network.")
        LanMeshWire.requireMembers(invitation, local.hex(), invitation.adminPin)
        peers.withMeshAdmin(invitation.adminPin, local) { it }
    }

    fun join(invitation: LanMeshRoster, confirmed: LanMeshRoster, local: ByteArray, expected: PairingEnrollment,
        publish: (() -> Unit) -> Unit): LanMeshRoster = synchronized(gate) {
        if (readPacket() != null || confirmed.revision < invitation.revision) throw IOException("Cannot join this network.")
        val localPin = local.hex()
        val adminPin = invitation.adminPin
        LanMeshWire.effective(invitation, confirmed, localPin, adminPin)
        // The TLS exchange used the invitation's exact source and destination.
        if (listOf(localPin, adminPin).any { invitation.members[it]?.address != confirmed.members[it]?.address }) {
            throw IOException("The mesh join endpoints changed.")
        }
        peers.withMeshAdmin(invitation.adminPin, local) {
            if (it != expected) throw IOException("The administrator pairing changed.")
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

    private companion object { val gate = Any() }
}
