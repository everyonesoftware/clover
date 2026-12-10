package com.everyonesoftware.clover.service.pairing

import java.io.IOException
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.security.PrivateKey
import java.security.Signature
import java.security.cert.X509Certificate
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit
import org.junit.Assert.*
import org.junit.Test

class PairedLanProtocolTest {
    private class Peer(val keys: Pair<X509Certificate, PrivateKey>, private val name: String) {
        val leaf = keys.first
        val pin = sha256(leaf.encoded).hex()
        val key = MeshFixture.keyManager(keys)
        var roots = emptySet<String>()
        private val files = PairedLanMemoryFiles()
        fun reopen() = files.reopen()
        var store = reopen()
        fun prepare() = store.local(leaf, name, emptyList(), roots) { body ->
            Signature.getInstance("RSASSA-PSS").run {
                initSign(keys.second)
                setParameter(PairedLanWire.pss)
                update(body)
                sign()
            }
        }
        fun admits(other: String) = other in PairedLanGraph.members(store.read(leaf), pin, roots)
        fun bundle() = store.read(leaf).values.toList()
        fun accept(author: String, bundle: List<PairedLanStatement>) { store.merge(leaf, roots, author, bundle) { it() } }
    }

    @Test fun bothDirectionsWorkAfterTheIntroducerStopsAndStoresReopen() {
        val a = Peer(MeshFixture.admin, "A")
        val b = Peer(MeshFixture.identity("transit"), "B")
        val c = Peer(MeshFixture.member, "C")
        a.roots = setOf(b.pin)
        b.roots = setOf(a.pin, c.pin)
        c.roots = setOf(b.pin)
        listOf(a, b, c).forEach { it.prepare() }
        assertFalse(a.admits(c.pin))
        exchange(a, b)
        exchange(c, b)
        exchange(b, a)
        // Each exchange owns an ephemeral listener. No listener for B exists from this point on.
        a.store = a.reopen()
        c.store = c.reopen()
        assertTrue(a.admits(c.pin))
        assertTrue(c.admits(a.pin))
        exchange(a, c)
        exchange(c, a)
        assertEquals(setOf(b.pin), a.roots)
        assertEquals(setOf(b.pin), c.roots)
        val old = a.bundle()
        a.roots = emptySet()
        a.prepare()
        assertFalse(a.admits(c.pin))
        assertThrows(IOException::class.java) { a.accept(b.pin, old) }
    }

    @Test fun wrongTlsPinDoesNotApplyAnyStatement() {
        val a = Peer(MeshFixture.admin, "A")
        val wrong = Peer(MeshFixture.member, "Wrong listener")
        val expected = Peer(MeshFixture.identity("transit"), "Expected")
        a.roots = setOf(expected.pin)
        wrong.roots = setOf(a.pin)
        a.prepare()
        wrong.prepare()
        val before = a.bundle().single().bytes()
        assertThrows(IOException::class.java) { exchange(a, wrong, expected.pin) }
        assertArrayEquals(before, a.bundle().single().bytes())
    }

    @Test fun rejectedExchangeCannotSwapTheSenderForANewMember() {
        val local = Peer(MeshFixture.admin, "Local")
        val direct = Peer(MeshFixture.member, "Direct")
        val sender = Peer(MeshFixture.identity("transit"), "Sender")
        val introduced = Peer(MeshFixture.identity("introduced"), "Introduced")
        local.roots = setOf(direct.pin)
        direct.roots = setOf(local.pin, sender.pin)
        sender.roots = setOf(local.pin, direct.pin)
        introduced.roots = setOf(direct.pin)
        local.prepare()
        val originalDirect = direct.prepare()
        local.accept(direct.pin, listOf(originalDirect, sender.prepare()))
        assertTrue(local.admits(sender.pin))
        val before = local.bundle().map { it.bytes() }

        direct.roots = setOf(local.pin, introduced.pin)
        val offered = listOf(direct.prepare(), sender.prepare(), introduced.prepare())
        assertThrows(IOException::class.java) { exchange(sender, local, substitute = { offered }) }

        local.store = local.reopen()
        assertTrue(local.admits(sender.pin))
        assertFalse(local.admits(introduced.pin))
        assertEquals(before.size, local.bundle().size)
        before.zip(local.bundle()).forEach { (packet, statement) -> assertArrayEquals(packet, statement.bytes()) }
    }

    @Test fun rejectedExchangeRetainsAPureWithdrawalAndItsReplayFloor() {
        val local = Peer(MeshFixture.admin, "Local")
        val direct = Peer(MeshFixture.member, "Direct")
        val sender = Peer(MeshFixture.identity("transit"), "Sender")
        local.roots = setOf(direct.pin)
        direct.roots = setOf(local.pin, sender.pin)
        sender.roots = setOf(local.pin, direct.pin)
        local.prepare()
        val original = listOf(direct.prepare(), sender.prepare())
        local.accept(direct.pin, original)
        assertTrue(local.admits(sender.pin))

        direct.roots = setOf(local.pin)
        val withdrawal = direct.prepare()
        assertThrows(IOException::class.java) { exchange(sender, local, substitute = { listOf(withdrawal, sender.prepare()) }) }

        local.store = local.reopen()
        assertFalse(local.admits(sender.pin))
        local.accept(direct.pin, original)
        assertFalse(local.admits(sender.pin))
        assertArrayEquals(withdrawal.bytes(), local.bundle().single { it.pin == direct.pin }.bytes())
    }

    @Test fun introducedClientReceivesEnrollmentHelloInsteadOfBundleFrames() {
        val a = Peer(MeshFixture.admin, "A")
        val c = Peer(MeshFixture.member, "C")
        loopback { client, receiver ->
            val inbound = CompletableFuture.supplyAsync {
                runCatching {
                    withIntroducedServer(receiver, c, a.pin)
                }
            }
            LanMeshProtocol.exchange(client, a.key, a.leaf, true, { it == c.pin }, {}, "clover-introduced-pair/1") { tls, _ ->
                assertEquals("C", PairingWire.decodeName(PairingWire.read(tls.inputStream, PairingWire.HOST_HELLO, 2, 129)))
            }
            assertTrue(inbound.get(6, TimeUnit.SECONDS).isFailure) // We deliberately withheld JoinHello.
        }
    }

    @Test fun introducedEnrollmentRequiresBothDecisionsAndFinishesAfterEachBecomesADirectRoot() {
        val a = Peer(MeshFixture.admin, "A")
        val c = Peer(MeshFixture.member, "C")
        val seenA = CompletableFuture<PairingChallenge>()
        val seenC = CompletableFuture<PairingChallenge>()
        val approveA = CompletableFuture<Boolean>()
        val approveC = CompletableFuture<Boolean>()
        val savedA = CompletableFuture<PairingPeer>()
        val savedC = CompletableFuture<PairingPeer>()
        val finishedA = PairingCancellation()
        loopback { client, receiver ->
            val inbound = CompletableFuture.runAsync {
                withIntroducedServer(receiver, c, a.pin, confirm = {
                    seenC.complete(it); approveC.get(5, TimeUnit.SECONDS)
                }, save = { savedC.complete(it) }, authorize = { !savedC.isDone })
            }
            val outbound = CompletableFuture.runAsync {
                finishedA.run(client) {
                    PairedLanProtocol.introduce(client, a.key, a.leaf, c.pin, finishedA, {},
                        IntroducedEnrollment("A", { it == c.pin && !savedA.isDone }, {
                            seenA.complete(it); approveA.get(5, TimeUnit.SECONDS)
                        }, { savedA.complete(it) }), configure = {})
                }
            }
            assertEquals(seenA.get(5, TimeUnit.SECONDS).code, seenC.get(5, TimeUnit.SECONDS).code)
            approveA.complete(true)
            assertFalse(savedA.isDone)
            assertFalse(savedC.isDone)
            approveC.complete(true)
            inbound.get(5, TimeUnit.SECONDS)
            outbound.get(5, TimeUnit.SECONDS)
            assertTrue(finishedA.confirmedEnrollment)
            assertEquals(PairingPeer("C", c.pin, emptyNetwork), savedA.getNow(null))
            assertEquals(PairingPeer("A", a.pin, emptyNetwork), savedC.getNow(null))
        }
    }

    @Test fun bundleMembershipAloneDoesNotAuthorizeIntroducedEnrollment() {
        val a = Peer(MeshFixture.admin, "A")
        val c = Peer(MeshFixture.member, "C")
        loopback { client, receiver ->
            val inbound = CompletableFuture.supplyAsync { runCatching {
                withIntroducedServer(receiver, c, a.pin, authorize = { false })
            } }
            LanMeshProtocol.exchange(client, a.key, a.leaf, true, { it == c.pin }, {}, "clover-introduced-pair/1") { tls, _ ->
                assertEquals(-1, tls.inputStream.read())
            }
            assertTrue(inbound.get(5, TimeUnit.SECONDS).exceptionOrNull() is ConnectionRejected)
        }
    }

    @Test fun pathLostAfterLocalSavePreservesUncertainty() {
        val a = Peer(MeshFixture.admin, "A")
        val c = Peer(MeshFixture.member, "C")
        val localSaved = java.util.concurrent.atomic.AtomicBoolean()
        val remoteSaved = java.util.concurrent.atomic.AtomicBoolean()
        loopback { client, receiver ->
            val inbound = CompletableFuture.supplyAsync { runCatching {
                withIntroducedServer(receiver, c, a.pin, confirm = { true }, save = { remoteSaved.set(true) })
            } }
            val attempt = PairingCancellation()
            assertThrows(PairingUncertain::class.java) {
                attempt.run(client) {
                    PairedLanProtocol.introduce(client, a.key, a.leaf, c.pin, attempt, {
                        if (localSaved.get()) throw ConnectionRejected()
                    }, IntroducedEnrollment("A", { it == c.pin }, { true }, { localSaved.set(true) }), configure = {})
                }
            }
            assertTrue(inbound.get(5, TimeUnit.SECONDS).exceptionOrNull() is PairingUncertain)
            assertTrue(localSaved.get())
            assertTrue(remoteSaved.get())
            assertFalse(attempt.confirmedEnrollment)
        }
    }

    @Test fun firstHopUsesShortestSignedPathThenLexicographicRootPin() {
        val local = Peer(MeshFixture.admin, "Local")
        val roots = listOf(Peer(MeshFixture.member, "B"), Peer(MeshFixture.identity("transit"), "C")).sortedBy { it.pin }
        val (first, second) = roots
        val remote = Peer(MeshFixture.identity("introduced"), "D")
        first.roots = setOf(remote.pin)
        second.roots = setOf(remote.pin)
        remote.roots = setOf(first.pin, second.pin)
        val statements = listOf(second.prepare(), first.prepare(), remote.prepare()).associateBy { it.pin }
        val direct = linkedSetOf(second.pin, first.pin)
        assertEquals(first.pin, PairedLanGraph.firstHops(statements, local.pin, direct)[remote.pin])
        first.roots = setOf(second.pin)
        second.roots = setOf(first.pin, remote.pin)
        assertEquals(second.pin, PairedLanGraph.firstHops(statements + (first.pin to first.prepare()) + (second.pin to second.prepare()),
            local.pin, direct)[remote.pin])
    }

    private fun withIntroducedServer(socket: Socket, peer: Peer, other: String,
        confirm: (PairingChallenge) -> Boolean = { error("Unexpected prompt") },
        save: (PairingPeer) -> Unit = { error("Unexpected save") },
        authorize: () -> Boolean = { true }) {
        val attempt = PairingCancellation()
        attempt.run(socket) {
            PairedLanProtocol.server(socket, peer.key, peer.leaf, { it == other }, {}, { _, _, _ ->
                error("Introduced enrollment reached the signed bundle handler")
            }, configure = {}, attempt = attempt, introduced = { _, run ->
                run(IntroducedEnrollment("C", { it == other && authorize() }, confirm, save))
            })
        }
    }

    private fun loopback(run: (Socket, Socket) -> Unit) {
        val loop = InetAddress.getLoopbackAddress()
        ServerSocket(0, 1, loop).use { server ->
            Socket(loop, server.localPort).use { client ->
                server.accept().use { receiver ->
                    client.soTimeout = 4_000
                    receiver.soTimeout = 4_000
                    run(client, receiver)
                }
            }
        }
    }

    @Test fun retiredAlpnCannotReachThePairedStatementHandler() {
        val a = Peer(MeshFixture.admin, "A")
        val b = Peer(MeshFixture.member, "B")
        a.roots = setOf(b.pin)
        b.roots = setOf(a.pin)
        a.prepare()
        b.prepare()
        assertThrows(IOException::class.java) { exchange(a, b, legacy = true) }
        assertEquals(1, a.bundle().size)
        assertEquals(1, b.bundle().size)
        exchange(a, b)
    }

    @Test fun authenticatedLeafMustAuthorOneOfTheStatements() {
        val a = Peer(MeshFixture.admin, "A")
        val b = Peer(MeshFixture.member, "B")
        a.roots = setOf(b.pin)
        b.roots = setOf(a.pin)
        a.prepare()
        b.prepare()
        assertThrows(IOException::class.java) { exchange(a, b, substitute = b::bundle) }
        assertEquals(1, a.bundle().size)
        assertEquals(1, b.bundle().size)
    }

    private fun exchange(left: Peer, right: Peer, expected: String = right.pin, legacy: Boolean = false,
        substitute: (() -> List<PairedLanStatement>)? = null) {
        val loop = InetAddress.getLoopbackAddress()
        ServerSocket(0, 1, loop).use { server ->
            server.soTimeout = 4_000
            val inbound = CompletableFuture.supplyAsync {
                runCatching {
                    server.accept().use { socket ->
                        socket.soTimeout = 4_000
                        val attempt = PairingCancellation()
                        attempt.run(socket) {
                            PairedLanProtocol.server(socket, right.key, right.leaf, right::admits, {}, { pin, packet, reply ->
                                right.accept(pin, packet)
                                reply(right.bundle())
                            }, configure = {}, attempt = attempt, introduced = { _, _ -> error("Bundle selected enrollment") })
                        }
                    }
                }
            }
            val outbound = runCatching {
                Socket(loop, server.localPort).use { socket ->
                    socket.soTimeout = 4_000
                    if (legacy) LanMeshProtocol.exchange(socket, left.key, left.leaf, true, { it == expected }, {}, LanMeshWire.ALPN) { _, _ ->
                        fail("A retired ALPN negotiated on the paired LAN listener")
                    } else PairedLanProtocol.client(socket, left.key, left.leaf, expected, left::admits, {},
                        substitute ?: left::bundle, left::accept, configure = {})
                }
            }
            val response = inbound.get(6, TimeUnit.SECONDS)
            outbound.getOrThrow()
            response.getOrThrow()
        }
    }
}
