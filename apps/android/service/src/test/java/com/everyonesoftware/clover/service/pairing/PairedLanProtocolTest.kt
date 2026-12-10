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
                        PairedLanProtocol.server(socket, right.key, right.leaf, right::admits, {}, { pin, packet, reply ->
                            right.accept(pin, packet)
                            reply(right.bundle())
                        }, configure = {})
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
