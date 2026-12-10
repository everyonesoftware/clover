package com.everyonesoftware.clover.service.pairing

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import java.io.IOException
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.security.KeyStore
import java.security.PrivateKey
import java.security.Signature
import java.security.cert.X509Certificate
import java.security.spec.MGF1ParameterSpec
import java.security.spec.PSSParameterSpec
import java.util.Base64
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

internal object MeshFixture {
    fun identity(name: String): Pair<X509Certificate, PrivateKey> {
        val store = KeyStore.getInstance("PKCS12")
        val password = "fixture-pass".toCharArray()
        checkNotNull(javaClass.getResourceAsStream("/peer-exchange/$name.p12")).use { store.load(it, password) }
        val alias = store.aliases().nextElement()
        return store.getCertificate(alias) as X509Certificate to store.getKey(alias, password) as PrivateKey
    }

    fun keyManager(identity: Pair<X509Certificate, PrivateKey>): javax.net.ssl.X509KeyManager {
        val store = KeyStore.getInstance("PKCS12").apply { load(null) }
        val password = "test-fixture".toCharArray()
        store.setKeyEntry("mesh", identity.second, password, arrayOf(identity.first))
        return javax.net.ssl.KeyManagerFactory.getInstance(javax.net.ssl.KeyManagerFactory.getDefaultAlgorithm()).run {
            init(store, password)
            keyManagers.filterIsInstance<javax.net.ssl.X509KeyManager>().single()
        }
    }

    val admin by lazy { identity("receiver") }
    val member by lazy { identity("initiator") }
    val adminPin get() = sha256(admin.first.encoded).hex()
    val memberPin get() = sha256(member.first.encoded).hex()

    fun packet(revision: Int = 1, memberName: String = "Phone", includeMember: Boolean = true,
        joiningPin: String = memberPin, adminAddress: String = "192.168.1.2", memberAddress: String = "192.168.1.3",
        extra: Map<String, Pair<String, String>> = emptyMap()): ByteArray {
        val body = ByteArrayOutputStream()
        DataOutputStream(body).apply {
            writeBytes("CLM1")
            write(ByteArray(16) { 7 })
            writeInt(revision)
            writeShort(admin.first.encoded.size)
            write(admin.first.encoded)
            val members = mapOf(adminPin to ("Admin" to adminAddress)) + extra +
                if (includeMember) mapOf(joiningPin to (memberName to memberAddress)) else emptyMap()
            writeByte(members.size)
            members.toSortedMap().forEach { (pin, value) ->
                val (name, address) = value
                write(pin.unhex())
                val text = name.encodeToByteArray()
                writeByte(text.size)
                write(text)
                write(address.split('.').map { it.toInt().toByte() }.toByteArray())
            }
        }
        val signature = Signature.getInstance("RSASSA-PSS").apply {
            setParameter(PSSParameterSpec("SHA-256", "MGF1", MGF1ParameterSpec.SHA256, 32, 1))
            initSign(admin.second)
            update(body.toByteArray())
        }.sign()
        DataOutputStream(body).apply { writeShort(signature.size); write(signature) }
        return body.toByteArray()
    }
}

class LanMeshTest {
    @get:Rule val directory = TemporaryFolder()

    @Test fun rosterIsOnlyPublishedAfterCurrentAdmissionAndFinalGate() {
        var trustBytes: ByteArray? = null
        val trust = PeerTrust({ trustBytes?.inputStream() }) { encode ->
            trustBytes = ByteArrayOutputStream().also(encode).toByteArray()
        }
        val file = directory.root.resolve("mesh")
        val local = MeshFixture.memberPin.unhex()
        val admin = PairingPeer("Admin", MeshFixture.adminPin, emptyNetwork)
        val v1 = LanMeshWire.decode(MeshFixture.packet())
        val v2 = LanMeshWire.decode(MeshFixture.packet(2))
        val v3 = LanMeshWire.decode(MeshFixture.packet(3))
        val store = LanMeshStore(file, trust)
        val first = trust.save(local, admin, null)
        val stale = store.prepareJoin(first, local)
        trust.remove({ local }, admin.fingerprint)
        assertThrows(MeshAdminPairingMissing::class.java) { store.prepareJoin(first, local) }
        val selected = trust.save(local, admin, null)
        assertThrows(MeshAdminPairingMissing::class.java) { store.prepareJoin(first, local) }
        assertThrows(IOException::class.java) { store.join(v1, v2, local, stale) { it() } }
        val admitted = store.prepareJoin(selected, local)
        assertThrows(IOException::class.java) { store.join(v1, v2, local, admitted) { throw IOException("Scope retired") } }
        assertFalse(file.exists())
        assertTrue(directory.root.listFiles()!!.isEmpty())
        store.join(v1, v2, local, admitted) { it() }
        assertThrows(IOException::class.java) { store.prepareJoin(selected, local) }
        val reopened = LanMeshStore(file, trust)
        assertTrue(reopened.read { local }!!.samePacket(v2))
        assertThrows(IOException::class.java) { reopened.read { MeshFixture.adminPin.unhex() } }
        reopened.exchange(v1, local, admin.fingerprint, { fail("Stale revision must not write") }) {
            assertTrue(it.samePacket(v2))
        }
        reopened.exchange(v3, local, admin.fingerprint, { it() }) { assertTrue(it.samePacket(v3)) }
        assertTrue(store.read { local }!!.samePacket(v3))
        trust.remove({ local }, admin.fingerprint)
        assertThrows(IOException::class.java) { store.read { local } }
        assertArrayEquals(v3.bytes(), file.readBytes())
    }

    @Test fun signedJoinConfirmationCannotChangeAdminAddress() {
        assertJoinRejectsChangedAddress(MeshFixture.packet(2, adminAddress = "192.168.1.4"))
    }

    @Test fun signedJoinConfirmationCannotChangeLocalAddress() {
        assertJoinRejectsChangedAddress(MeshFixture.packet(2, memberAddress = "192.168.1.4"))
    }

    private fun assertJoinRejectsChangedAddress(packet: ByteArray) {
        val (store, file, local, selected) = enrolledStore()
        val invitation = LanMeshWire.decode(MeshFixture.packet())
        val confirmed = LanMeshWire.decode(packet)
        val expected = store.prepareJoin(selected, local)
        assertThrows(MeshConfirmationRejected::class.java) {
            store.join(invitation, confirmed, local, expected) { it() }
        }
        assertFalse(file.exists())
        assertNull(store.read { local })
    }

    private fun LanMeshStore.join(path: LanMeshRoster, confirmed: LanMeshRoster, local: ByteArray,
        expected: MeshJoinPreparation, publish: (() -> Unit) -> Unit): LanMeshRoster =
        join(confirmed, local, expected, path.members.getValue(local.hex()).address,
            path.members.getValue(expected.enrollment.peer.fingerprint).address, publish = publish)

    private data class Enrolled(val store: LanMeshStore, val file: java.io.File, val local: ByteArray, val selected: PairingEnrollment)

    private fun enrolledStore(): Enrolled {
        var trustBytes: ByteArray? = null
        val trust = PeerTrust({ trustBytes?.inputStream() }) { encode ->
            trustBytes = ByteArrayOutputStream().also(encode).toByteArray()
        }
        val file = directory.root.resolve("mesh")
        val local = MeshFixture.memberPin.unhex()
        val selected = trust.save(local, PairingPeer("Admin", MeshFixture.adminPin, emptyNetwork), null)
        return Enrolled(LanMeshStore(file, trust), file, local, selected)
    }

    @Test fun joinPathLossBeforeRenameLeavesNoRoster() {
        assertThrows(ConnectionUnavailable::class.java) { joinWithPathLoss(afterRename = false) }
        assertFalse(directory.root.resolve("mesh").exists())
        assertTrue(directory.root.listFiles()!!.isEmpty())
    }

    @Test fun joinPathLossAfterRenameKeepsMembershipWithoutVerifiedEvidence() {
        val joined = joinWithPathLoss(afterRename = true)
        assertFalse(joined.pathVerified)
        assertArrayEquals(joined.roster.bytes(), directory.root.resolve("mesh").readBytes())
    }

    @Test fun joinCancellationAtFinalPublicationGateLeavesNoRoster() {
        val (store, file, local, selected) = enrolledStore()
        val invitation = LanMeshWire.decode(MeshFixture.packet())
        val expected = store.prepareJoin(selected, local)
        val cancellation = PairingCancellation()
        assertThrows(MeshUnavailable::class.java) {
            store.join(invitation, invitation, local, expected) { write ->
                publishMeshJoin(cancellation, { cancellation.networkLost(MeshUnavailable()) }, write)
            }
        }
        assertFalse(file.exists())
    }

    @Test fun joinPublicationWinnerKeepsMembershipWithoutEvidenceAfterCancellation() {
        val (store, file, local, selected) = enrolledStore()
        val invitation = LanMeshWire.decode(MeshFixture.packet())
        val expected = store.prepareJoin(selected, local)
        val cancellation = PairingCancellation()
        val joined = settleMeshJoin(local.hex(), cancellation) { committed ->
            committed(store.join(invitation, invitation, local, expected) { write ->
                publishMeshJoin(cancellation, {}) { cancellation.cancel(); write() }
            })
        }
        assertFalse(joined.pathVerified)
        assertArrayEquals(invitation.bytes(), file.readBytes())
    }

    private fun joinWithPathLoss(afterRename: Boolean): MeshJoinPublication {
        val (store, _, local, selected) = enrolledStore()
        val invitation = LanMeshWire.decode(MeshFixture.packet())
        val confirmed = LanMeshWire.decode(MeshFixture.packet(2))
        val expected = store.prepareJoin(selected, local)
        val cancellation = PairingCancellation()
        var scope: String? = "wifi"
        return Socket().use { raw ->
            settleMeshJoin(local.hex(), cancellation) { committed ->
                withAutomaticLanPath(raw, "wifi", { scope }, { _, _ -> }, cancellation, ConnectionVerification()) { path ->
                    committed(store.join(invitation, confirmed, local, expected) { write ->
                        if (!afterRename) scope = null
                        path()
                        write()
                        if (afterRename) scope = null
                    })
                }
            }
        }
    }

    @Test fun joinDeadlineAfterRenameKeepsMembershipWithoutVerifiedEvidence() {
        val (store, file, local, selected) = enrolledStore()
        val invitation = LanMeshWire.decode(MeshFixture.packet())
        val confirmed = LanMeshWire.decode(MeshFixture.packet(2))
        val expected = store.prepareJoin(selected, local)
        val published = CountDownLatch(1)
        val timedOut = CountDownLatch(1)
        val raw = object : Socket() {
            override fun close() { super.close(); timedOut.countDown() }
        }
        val cancellation = PairingCancellation()
        val joined = settleMeshJoin(local.hex(), cancellation) { committed ->
            cancellation.run(raw, 0, { published.await(5, TimeUnit.SECONDS); MeshUnavailable() }) {
                committed(store.join(invitation, confirmed, local, expected) { cancellation.check(); it() })
                published.countDown()
                assertTrue("Deadline did not close the socket", timedOut.await(5, TimeUnit.SECONDS))
            }
        }
        assertFalse(joined.pathVerified)
        assertTrue(joined.roster.samePacket(confirmed))
        assertArrayEquals(confirmed.bytes(), file.readBytes())
    }

    @Test fun pinnedMutualTlsExchangesCurrentRosterOnBothSupportedVersions() {
        for (version in listOf("TLSv1.2", "TLSv1.3")) {
            val initial = LanMeshWire.decode(MeshFixture.packet(2))
            val latest = LanMeshWire.decode(MeshFixture.packet(3))
            val admin = MeshFixture.admin
            val member = MeshFixture.member
            val loopback = InetAddress.getLoopbackAddress()
            ServerSocket(0, 1, loopback).use { server ->
                server.soTimeout = 3_000
                val handled = CompletableFuture.runAsync {
                    server.accept().use { raw ->
                        raw.soTimeout = 3_000
                        LanMeshProtocol.serve(raw, MeshFixture.keyManager(admin), admin.first, { it == MeshFixture.memberPin },
                            { it.enabledProtocols = arrayOf(version) }) { pin, incoming, reply ->
                            assertEquals(MeshFixture.memberPin, pin)
                            assertTrue(incoming.samePacket(initial))
                            reply(latest)
                        }
                    }
                }
                Socket(loopback, server.localPort).use { raw ->
                    raw.soTimeout = 3_000
                    val result = LanMeshProtocol.client(raw, MeshFixture.keyManager(member), member.first, MeshFixture.adminPin,
                        initial, { it.enabledProtocols = arrayOf(version) }) { it }
                    assertTrue(result.samePacket(latest))
                }
                handled.get(4, TimeUnit.SECONDS)
            }
        }
    }

    @Test fun wrongTlsIdentityAndRejectedSignedReplyAreDistinct() {
        val invitation = LanMeshWire.decode(MeshFixture.packet(3))
        val notAdmitted = LanMeshWire.decode(MeshFixture.packet(4, includeMember = false))
        for (wrongIdentity in listOf(true, false)) {
            val serverIdentity = if (wrongIdentity) MeshFixture.member else MeshFixture.admin
            val loopback = InetAddress.getLoopbackAddress()
            ServerSocket(0, 1, loopback).use { server ->
                server.soTimeout = 3_000
                val handled = CompletableFuture.supplyAsync {
                    runCatching {
                        server.accept().use { raw ->
                            raw.soTimeout = 3_000
                            LanMeshProtocol.serve(raw, MeshFixture.keyManager(serverIdentity), serverIdentity.first,
                                { it == MeshFixture.memberPin }) { _, _, reply -> reply(notAdmitted) }
                        }
                    }
                }
                Socket(loopback, server.localPort).use { raw ->
                    raw.soTimeout = 3_000
                    assertThrows(if (wrongIdentity) MeshAuthenticationFailed::class.java else MeshConfirmationRejected::class.java) {
                        LanMeshProtocol.client(raw, MeshFixture.keyManager(MeshFixture.member), MeshFixture.member.first,
                            MeshFixture.adminPin, invitation) { fail("Rejected reply was accepted") }
                    }
                }
                assertEquals(!wrongIdentity, handled.get(4, TimeUnit.SECONDS).isSuccess)
            }
        }
    }

    @Test fun independentlySignedSharedVectorsMatchExactStateRules() {
        val vectors = java.io.File(checkNotNull(System.getProperty("clover.meshVectors"))).readLines().associate { row ->
            val (name, base64) = row.split('\t')
            name to Base64.getDecoder().decode(base64)
        }
        val v2 = LanMeshWire.decode(vectors.getValue("v2"))
        val v3 = LanMeshWire.decode(vectors.getValue("v3"))
        assertTrue(v3.members.values.any { it.name == "Pixel 🌱" })
        val member = (v2.members.keys - v2.adminPin).first()
        assertSame(v3, LanMeshWire.effective(v2, v3, member, v2.adminPin))
        for (name in listOf("differentNetwork", "conflictingRevision")) {
            val signed = LanMeshWire.decode(vectors.getValue(name))
            assertThrows(name, IOException::class.java) { LanMeshWire.effective(v3, signed, member, v2.adminPin) }
        }
        for ((name, packet) in vectors.filterKeys { it !in setOf("v2", "v3", "differentNetwork", "conflictingRevision") }) {
            assertThrows(name, IOException::class.java) { LanMeshWire.decode(packet) }
        }
    }

    @Test fun signedCanonicalRosterPreservesTheExactBytes() {
        val packet = MeshFixture.packet(7, "Téléphone 📱")
        val roster = LanMeshWire.decode(packet)
        assertEquals(7L, roster.revision)
        assertEquals(MeshFixture.adminPin, roster.adminPin)
        assertEquals("Téléphone 📱", roster.members.getValue(MeshFixture.memberPin).name)
        assertArrayEquals(packet, roster.bytes())
    }

    @Test fun invalidSignatureAndNoncanonicalNameFailClosed() {
        val packet = MeshFixture.packet()
        packet[packet.lastIndex] = (packet.last().toInt() xor 1).toByte()
        assertThrows(IOException::class.java) { LanMeshWire.decode(packet) }

        assertThrows(IOException::class.java) { LanMeshWire.decode(MeshFixture.packet(memberName = "Phone\u200b")) }
    }

    @Test fun staleNetworkMessageDoesNotDowngradeAndMayNotBypassRosterAdmission() {
        val current = LanMeshWire.decode(MeshFixture.packet(4))
        val older = LanMeshWire.decode(MeshFixture.packet(3))
        val conflicting = LanMeshWire.decode(MeshFixture.packet(4, "Other name"))
        val removed = LanMeshWire.decode(MeshFixture.packet(5, includeMember = false))
        assertSame(current, LanMeshWire.effective(current, older, MeshFixture.adminPin, MeshFixture.memberPin))
        for (bad in listOf(conflicting, removed)) {
            assertThrows(IOException::class.java) {
                LanMeshWire.effective(current, bad, MeshFixture.adminPin, MeshFixture.memberPin)
            }
        }
    }

    @Test fun signedThirdMemberRemovalPropagatesWithoutAllowingAnOldPacketToRestoreIt() {
        val (store, file, local, selected) = enrolledStore()
        val third = "42".repeat(32)
        val before = LanMeshWire.decode(MeshFixture.packet(3, extra = mapOf(third to ("Third" to "192.168.1.4"))))
        val after = LanMeshWire.decode(MeshFixture.packet(4))
        store.join(before, before, local, store.prepareJoin(selected, local)) { it() }
        store.exchange(after, local, before.adminPin, { it() }) { assertTrue(it.samePacket(after)) }
        store.exchange(before, local, before.adminPin, { fail("An old roster must not write") }) {
            assertTrue(it.samePacket(after))
            assertFalse(third in it.members)
        }
        assertThrows(IOException::class.java) {
            store.exchange(before, local, third, { fail("A removed member must not write") }) { fail("A removed member must not receive a reply") }
        }
        assertArrayEquals(after.bytes(), file.readBytes())
    }

    @Test fun resetRejectsLateJoinAndRosterPacketsButAllowsANewExplicitJoin() {
        val (store, file, local, selected) = enrolledStore()
        val invitation = LanMeshWire.decode(MeshFixture.packet())
        val delayed = store.prepareJoin(selected, local)
        store.join(invitation, invitation, local, store.prepareJoin(selected, local)) { it() }
        store.clear()
        assertFalse(file.exists())
        assertThrows(IOException::class.java) {
            store.join(invitation, invitation, local, delayed) { fail("A pre-reset join must never publish") }
        }
        assertThrows(IOException::class.java) {
            store.exchange(invitation, local, invitation.adminPin, { fail("Mesh traffic must never rejoin") }) { fail("The cleared network must never reply") }
        }
        assertNull(store.read { local })
        store.join(invitation, invitation, local, store.prepareJoin(selected, local)) { it() }
        assertArrayEquals(invitation.bytes(), file.readBytes())
    }

    @Test fun refusedTcpIsLanUnavailableNotAnAuthenticationFailure() {
        val loopback = InetAddress.getLoopbackAddress()
        val port = ServerSocket(0, 1, loopback).use { it.localPort }
        Socket().use { raw ->
            assertThrows(MeshUnavailable::class.java) {
                meshTcpConnect { raw.connect(java.net.InetSocketAddress(loopback, port), 300) }
            }
        }
    }

    @Test fun oversizedFrameIsRejectedBeforeReadingTheBody() {
        val header = byteArrayOf(0, 0, 32, 1)
        val input = object : ByteArrayInputStream(header) {
            override fun read(b: ByteArray, off: Int, len: Int): Int {
                check(len <= available()) { "Frame body must not be read" }
                return super.read(b, off, len)
            }
        }
        assertThrows(IOException::class.java) { LanMeshWire.read(input) }
    }
}
