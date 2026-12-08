package com.everyonesoftware.clover.service.pairing

import java.util.UUID
import com.everyonesoftware.clover.service.pairing.PeerLanPackets.Version.*
import org.junit.Assert.*
import org.junit.Test

class PeerLanPacketsTest {
    private val nonce = UUID.fromString("00112233-4455-6677-8899-aabbccddeeff")
    private val pin = "AB".repeat(32)

    @Test fun wireMatchesWindowsLayoutAndRejectsMalformedOrStaleReplies() {
        val legacy = PeerLanPackets.Query(nonce, LEGACY)
        val probes = mapOf(LEGACY to legacy)
        val query = legacy.encode()
        val reply = requireNotNull(PeerLanPackets.answer(legacy, "Studio PC", pin, true))
        assertEquals(119, query.size)
        assertEquals(query.size, reply.size)
        assertEquals("53545044020100112233445566778899AABBCCDDEEFF", query.copyOf(22).hex())
        assertEquals(legacy, PeerLanPackets.readQuery(query))
        assertEquals(PeerLanPackets.Reply("Studio PC", pin, null), PeerLanPackets.readReply(reply, probes))
        assertNull(PeerLanPackets.readQuery(query.copyOf().also { it[22] = 1 }))
        assertNull(PeerLanPackets.readReply(reply, mapOf(LEGACY to legacy.copy(nonce = UUID.randomUUID()))))
        assertNull(PeerLanPackets.readReply(reply.copyOf().also { it[4] = 1 }, probes))
        assertNull(PeerLanPackets.readReply(reply.copyOf().also { it[22] = 0x89.toByte() }, probes))
        assertNull(PeerLanPackets.readReply(reply.copyOf().also { it[86] = 1 }, probes))
        assertNull(PeerLanPackets.readReply(reply.copyOf().also { it[23] = 0x80.toByte() }, probes))
        assertNull(PeerLanPackets.readReply(reply.copyOfRange(0, 118), probes))
    }

    @Test fun initiatorOnlyAnswersV4ButNeverV2() {
        val modern = PeerLanPackets.Query(nonce, CAPABILITY)
        val legacy = modern.copy(version = LEGACY)
        val query = modern.encode()
        assertEquals("53545044040100112233445566778899AABBCCDDEEFF", query.copyOf(22).hex())
        assertEquals(modern, PeerLanPackets.readQuery(query))
        assertNull(PeerLanPackets.readQuery(query.copyOf().also { it[22] = 0x80.toByte() }))
        assertNull(PeerLanPackets.readQuery(query.copyOf().also { it[4] = 3 }))
        assertNull(PeerLanPackets.answer(legacy, "Studio PC", pin, false))
        for (accepts in listOf(false, true)) {
            val reply = requireNotNull(PeerLanPackets.answer(modern, "X".repeat(64), pin, accepts))
            assertEquals(if (accepts) 0xc0 else 0x40, reply[22].toInt() and 255)
            assertEquals(PeerLanPackets.Reply("X".repeat(64), pin, accepts),
                PeerLanPackets.readReply(reply, mapOf(CAPABILITY to modern)))
            assertNull(PeerLanPackets.readReply(reply.copyOf().also { it[22] = 0x80.toByte() }, mapOf(CAPABILITY to modern)))
        }
    }
}
