package com.everyonesoftware.storage.service.pairing

import java.io.File
import java.io.IOException
import java.util.UUID
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class PeerTrustTest {
    @get:Rule val directory = TemporaryFolder()

    private val local = ByteArray(32) { 1 }
    private val replacement = ByteArray(32) { 2 }
    private val first = PairingPeer("Windows 📁", "AA".repeat(32), emptyNetwork)
    private val second = PairingPeer("Windows 📁", "BB".repeat(32), emptyNetwork)

    @Test fun durablePeerSnapshotRemainsBoundToItsLocalIdentityAfterLastRemoval() {
        val path = File(directory.root, "peers")
        store(path).save(local, first, legacy = null)
        store(path).save(local, second, legacy = null)
        assertEquals(listOf(first, second), store(path).read { local })
        assertThrows(IOException::class.java) { store(path).read { replacement } }
        store(path).remove({ local }, first.fingerprint)
        assertEquals(listOf(second), store(path).read { local })
        store(path).remove({ local }, second.fingerprint)
        assertEquals(emptyList<PairingPeer>(), store(path).read { local })
        assertThrows(IOException::class.java) { store(path).read { replacement } }
    }

    @Test fun unreadablePeerSnapshotStillListsLegacyButBlocksEnrollment() {
        val path = directory.newFile().apply { writeBytes(byteArrayOf(1, 2, 3)) }
        val original = path.readBytes()
        val legacy = first.copy(networkId = UUID(0, 1))
        assertEquals(PairingDevices(listOf(legacy), peerStoreUnavailable = true), store(path).devices(legacy) { local })
        assertThrows(IOException::class.java) { store(path).known(legacy) { local } }
        assertThrows(IOException::class.java) { store(path).save(local, second, legacy) }
        assertArrayEquals(original, path.readBytes())
    }

    @Test fun theSameFingerprintCannotEnrollThroughBothFormats() {
        val path = File(directory.root, "peers")
        val legacy = first.copy(networkId = UUID(0, 1))
        store(path).save(local, second, legacy)
        val original = path.readBytes()
        assertEquals(setOf(first.fingerprint, second.fingerprint), store(path).known(legacy) { local })
        assertThrows(IOException::class.java) { store(path).save(local, first, legacy) }
        assertThrows(IOException::class.java) { store(path).save(local, second.copy(name = "Other label"), legacy) }
        assertThrows(IOException::class.java) { store(path).checkLegacyCandidate(second.fingerprint) { local } }
        store(path).checkLegacyCandidate(first.fingerprint) { local }
        assertArrayEquals(original, path.readBytes())
    }

    // File publication is supplied by Android AtomicFile in the APK. The JVM fixture
    // exercises the same store and codec from fresh instances over a temporary file.
    private fun store(path: File) = PeerTrust(
        open = { if (path.exists()) path.inputStream() else null },
        publish = { encode -> path.outputStream().use(encode) },
    )
}
