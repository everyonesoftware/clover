package com.everyonesoftware.storage.service.pairing

import java.util.UUID
import org.junit.Assert.*
import org.junit.Test

class PeerLanPacketsTest {
    private val nonce = UUID.fromString("00112233-4455-6677-8899-aabbccddeeff")
    private val pin = "AB".repeat(32)

    @Test fun wireMatchesWindowsLayoutAndRejectsMalformedOrStaleReplies() {
        val query = PeerLanPackets.query(nonce)
        val reply = PeerLanPackets.reply(nonce, "Studio PC", pin)
        assertEquals(119, query.size)
        assertEquals(query.size, reply.size)
        assertEquals("53545044020100112233445566778899AABBCCDDEEFF", query.copyOf(22).hex())
        assertEquals(nonce, PeerLanPackets.readQuery(query))
        assertEquals("Studio PC" to pin, PeerLanPackets.readReply(reply, nonce))
        assertNull(PeerLanPackets.readQuery(query.copyOf().also { it[22] = 1 }))
        assertNull(PeerLanPackets.readReply(reply, UUID.randomUUID()))
        assertNull(PeerLanPackets.readReply(reply.copyOf().also { it[4] = 1 }, nonce))
        assertNull(PeerLanPackets.readReply(reply.copyOf().also { it[86] = 1 }, nonce))
        assertNull(PeerLanPackets.readReply(reply.copyOf().also { it[23] = 0x80.toByte() }, nonce))
        assertNull(PeerLanPackets.readReply(reply.copyOfRange(0, 118), nonce))
    }
}
