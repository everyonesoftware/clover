package com.everyonesoftware.clover.service.pairing

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.IOException
import java.net.InetAddress
import java.security.Signature
import java.util.Base64
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class PairedLanTest {
    @get:Rule val folder = TemporaryFolder()
    private val binary = File(checkNotNull(System.getProperty("clover.pairedLanVectors"))).readLines().associate { line ->
        val (name, encoded) = line.split('\t')
        name to Base64.getDecoder().decode(encoded)
    }

    @Test fun validatesSharedSignedVectors() {
        val valid = setOf("initial", "sameBody", "conflict", "removed", "reverse")
        assertEquals(valid, binary.keys.filter { runCatching { PairedLanWire.decode(binary.getValue(it)) }.isSuccess }.toSet())
    }

    @Test fun equalSequenceRequiresEqualBodyButNotIdenticalSignature() {
        val initial = PairedLanWire.decode(binary.getValue("initial"))
        val alternate = PairedLanWire.decode(binary.getValue("sameBody"))
        val conflicting = PairedLanWire.decode(binary.getValue("conflict"))
        assertTrue(initial.sameBody(alternate))
        assertFalse(initial.bytes().contentEquals(alternate.bytes()))
        assertFalse(initial.sameBody(conflicting))
        val durable = PairedLanGraph.merge(emptyMap(), listOf(initial), local, setOf(initial.pin))
        assertSame(initial, PairedLanGraph.merge(durable, listOf(alternate), local, setOf(initial.pin)).getValue(initial.pin))
        assertThrows(IOException::class.java) { PairedLanGraph.merge(durable, listOf(conflicting), local, setOf(initial.pin)) }
    }

    @Test fun requiresBothEndpointsAndDoesNotRestoreRemovedEdgesFromReplay() {
        val first = PairedLanWire.decode(binary.getValue("initial"))
        val reverse = PairedLanWire.decode(binary.getValue("reverse"))
        val removed = PairedLanWire.decode(binary.getValue("removed"))
        val roots = setOf(first.pin)
        val incomplete = PairedLanGraph.merge(emptyMap(), listOf(reverse), local, roots)
        assertFalse(reverse.pin in incomplete)
        val connected = PairedLanGraph.merge(incomplete, listOf(first, reverse), local, roots)
        assertEquals(roots + reverse.pin, PairedLanGraph.members(connected, local, roots))
        val disconnected = PairedLanGraph.merge(connected, listOf(removed), local, roots)
        val replay = PairedLanGraph.merge(disconnected, listOf(first), local, roots)
        assertEquals(roots, PairedLanGraph.members(replay, local, roots))
        assertEquals(removed.sequence, replay.getValue(first.pin).sequence)
        assertEquals(emptySet<String>(), PairedLanGraph.members(replay, local, emptySet()))
    }

    @Test fun stateRestartsWithIdenticalLocalBytesAndRejectsIdentitySwap() {
        val leaf = MeshFixture.admin
        val root = MeshFixture.memberPin
        val address = InetAddress.getByAddress(byteArrayOf(10, 0, 0, 2))
        val files = PairedLanMemoryFiles()
        fun local(store: PairedLanStore, name: String) = store.local(leaf.first, name, listOf(address), setOf(root)) { body ->
            Signature.getInstance("RSASSA-PSS").run { initSign(leaf.second); setParameter(PairedLanWire.pss); update(body); sign() }
        }
        val first = local(files.reopen(), "A")
        assertArrayEquals(first.bytes(), local(files.reopen(), "A").bytes())
        assertEquals(first.sequence + 1, local(files.reopen(), "B").sequence)
        assertThrows(IOException::class.java) { files.reopen().read(MeshFixture.member.first) }
        files.state = checkNotNull(files.state) + byteArrayOf(0)
        assertThrows(IOException::class.java) { local(files.reopen(), "B") }
    }

    @Test fun missingInitializedStateCannotResetTheLocalSequenceOrPeerReplayFloors() {
        val files = PairedLanMemoryFiles()
        val keys = MeshFixture.admin
        val root = MeshFixture.memberPin
        var signatures = 0
        fun local(name: String) = files.reopen().local(keys.first, name, emptyList(), setOf(root)) { body ->
            signatures++
            pairedLanTestSign(keys.second, body)
        }
        local("First")
        local("Second")
        val remote = PairedLanWire.decode(binary.getValue("removed"))
        files.reopen().merge(keys.first, setOf(root), root, listOf(remote)) { it() }
        val saved = checkNotNull(files.state)
        files.state = null

        assertThrows(IOException::class.java) { files.reopen().read(keys.first) }
        assertThrows(IOException::class.java) { local("Third") }
        assertEquals(2, signatures)
        assertNull(files.state)

        files.state = saved
        val restored = files.reopen().read(keys.first)
        assertEquals(2L, restored.getValue(MeshFixture.adminPin).sequence)
        assertEquals(remote.sequence, restored.getValue(root).sequence)
    }

    @Test fun abandonedLegacyNewFileCannotResetSequenceWhenCommittedStateIsMissing() {
        val keys = MeshFixture.admin
        val dir = folder.newFolder()
        val state = File(dir, "state")
        val legacyStage = File(dir, "state.new").apply { writeText("Interrupted legacy write") }
        val store = PairedLanStore(state) { }
        assertThrows(IOException::class.java) { store.read(keys.first) }
        assertThrows(IOException::class.java) {
            store.local(keys.first, "Must not initialize", emptyList(), emptySet()) { body -> pairedLanTestSign(keys.second, body) }
        }
        assertFalse(state.exists())
        assertFalse(File(dir, "state.initialized").exists())
        assertEquals("Interrupted legacy write", legacyStage.readText())
    }

    @Test fun canFinishInitializationAfterStatePublicationWithoutResigningTheStatement() {
        val keys = MeshFixture.admin
        val dir = folder.newFolder()
        val state = File(dir, "state")
        val marker = File(dir, "state.initialized")
        val interrupted = PairedLanStore(state) {
            assertEquals(dir, it)
            assertTrue(state.isFile)
            assertFalse(marker.exists())
            throw IOException("Interrupted before initialization was sealed")
        }
        val failure = assertThrows(IOException::class.java) {
            interrupted.local(keys.first, "Fixture", emptyList(), setOf(MeshFixture.memberPin)) { body ->
                pairedLanTestSign(keys.second, body)
            }
        }
        assertEquals("Interrupted before initialization was sealed", failure.message)
        val saved = state.readBytes()
        assertFalse(marker.exists())

        val markerAtSync = mutableListOf<Boolean>()
        val reopened = PairedLanStore(state) { markerAtSync.add(marker.exists()) }
        val recovered = reopened.local(keys.first, "Fixture", emptyList(), setOf(MeshFixture.memberPin)) {
            error("Recovery must reuse the already persisted signature")
        }
        assertEquals(1L, recovered.sequence)
        assertEquals(listOf(false, true), markerAtSync)
        assertArrayEquals(saved, state.readBytes())
        assertArrayEquals(sha256(keys.first.encoded), marker.readBytes())
    }

    @Test fun rejectsASealedStateWhenItsMarkerHasADifferentIdentity() {
        val files = PairedLanMemoryFiles()
        val keys = MeshFixture.admin
        files.reopen().local(keys.first, "Fixture", emptyList(), setOf(MeshFixture.memberPin)) { body ->
            pairedLanTestSign(keys.second, body)
        }
        val saved = checkNotNull(files.state)
        files.marker = sha256(MeshFixture.member.first.encoded)
        assertThrows(IOException::class.java) { files.reopen().read(keys.first) }
        assertArrayEquals(saved, files.state)
    }

    @Test fun removingAnEdgeKeepsAnIndependentlyMutualAlternatePath() {
        val b = MeshFixture.admin
        val c = MeshFixture.member
        val d = MeshFixture.identity("transit")
        val pinB = MeshFixture.adminPin
        val pinC = MeshFixture.memberPin
        val pinD = sha256(d.first.encoded).hex()
        fun signed(keys: Pair<java.security.cert.X509Certificate, java.security.PrivateKey>, sequence: Long, vararg peers: String) =
            PairedLanWire.signed(PairedLanWire.body(keys.first, sequence, "Fixture", emptyList(), peers.toSet())) { bytes ->
                Signature.getInstance("RSASSA-PSS").run { initSign(keys.second); setParameter(PairedLanWire.pss); update(bytes); sign() }
            }
        val roots = setOf(pinB, pinC)
        val initial = PairedLanGraph.merge(emptyMap(), listOf(signed(b, 1, pinD), signed(c, 1, pinD), signed(d, 1, pinB, pinC)), local, roots)
        val alternate = PairedLanGraph.merge(initial, listOf(signed(b, 2)), local, roots)
        assertEquals(roots + pinD, PairedLanGraph.members(alternate, local, roots))
        val neither = PairedLanGraph.merge(alternate, listOf(signed(c, 2)), local, roots)
        assertEquals(roots, PairedLanGraph.members(neither, local, roots))
        assertTrue("An offline identity keeps its replay floor", neither.containsKey(pinD))
    }

    @Test fun pairedBootstrapHintCannotBecomeAnOverviewEndpoint() {
        val pin = MeshFixture.adminPin
        val query = RecoveryPackets.query()
        val answer = checkNotNull(RecoveryPackets.pairedAnswer(query.encode(), pin))
        assertNull(RecoveryPackets.hint(answer, query) { true })
        assertNull(RecoveryPackets.pairedHint(answer, RecoveryPackets.query()) { true })
        assertNull(RecoveryPackets.pairedHint(answer, query) { false })
        assertEquals(pin, RecoveryPackets.pairedHint(answer, query) { it == pin })
    }

    @Test fun bundleRejectsDuplicateAndTruncatedStatements() {
        val one = binary.getValue("initial")
        val bytes = ByteArrayOutputStream().also { PairedLanWire.writeBundle(it, listOf(PairedLanWire.decode(one))) }.toByteArray()
        assertEquals(1, PairedLanWire.readBundle(ByteArrayInputStream(bytes)).size)
        assertThrows(IOException::class.java) { PairedLanWire.readBundle(ByteArrayInputStream(byteArrayOf(2) + bytes.drop(1).toByteArray() + bytes.drop(1).toByteArray())) }
        assertThrows(IOException::class.java) { PairedLanWire.readBundle(ByteArrayInputStream(bytes.copyOf(bytes.size - 1))) }
    }

    private val local = "01".repeat(32)
}

internal class PairedLanMemoryFiles {
    var state: ByteArray? = null
    var marker: ByteArray? = null

    fun reopen() = PairedLanStore({ state?.inputStream() }, { encode ->
        state = ByteArrayOutputStream().also(encode).toByteArray()
    }, { marker?.inputStream() }, { pin ->
        marker = pin.copyOf()
    })
}

private fun pairedLanTestSign(key: java.security.PrivateKey, body: ByteArray) =
    Signature.getInstance("RSASSA-PSS").run { initSign(key); setParameter(PairedLanWire.pss); update(body); sign() }
