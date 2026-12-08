package com.everyonesoftware.clover.service.pairing

import java.nio.ByteBuffer
import java.nio.charset.CharacterCodingException
import java.util.UUID

internal object PeerLanPackets {
    const val SIZE = 119
    private const val NAME = 23
    private const val DIGEST = 87
    private val magic = "STPD".toByteArray(Charsets.US_ASCII)

    enum class Version(val wire: Byte) { LEGACY(2), CAPABILITY(4) }
    data class Query(val nonce: UUID, val version: Version) {
        fun encode(): ByteArray = packet(nonce, version, 1)
    }
    data class Reply(val name: String, val fingerprint: String, val acceptsIncomingPairing: Boolean?)

    fun probes(): Map<Version, Query> = Version.entries.associateWith { Query(UUID.randomUUID(), it) }

    fun answer(query: Query, name: String, pin: String, acceptsIncomingPairing: Boolean): ByteArray? {
        if (query.version == Version.LEGACY && !acceptsIncomingPairing) return null
        val bytes = packet(query.nonce, query.version, 2)
        require(fingerprintPattern.matches(pin))
        val encoded = displayName(name).toByteArray(Charsets.UTF_8)
        val flag = if (query.version == Version.CAPABILITY && acceptsIncomingPairing) 0x80 else 0
        bytes[22] = (encoded.size or flag).toByte()
        encoded.copyInto(bytes, NAME)
        pin.unhex().copyInto(bytes, DIGEST)
        return bytes
    }

    fun readQuery(packet: ByteArray): Query? = header(packet, 1)?.takeIf {
        (22 until SIZE).all { index -> packet[index] == 0.toByte() }
    }

    fun readReply(packet: ByteArray, probes: Map<Version, Query>): Reply? {
        val header = header(packet, 2) ?: return null
        if (header != probes[header.version]) return null
        val capability = header.version == Version.CAPABILITY
        val length = packet[22].toInt() and (if (capability) 0x7f else 0xff)
        if (length !in 1..64 || (NAME + length until DIGEST).any { packet[it] != 0.toByte() }) return null
        val name = try { Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(packet, NAME, length)).toString() }
        catch (_: CharacterCodingException) { return null }
        if (displayName(name) != name) return null
        val digest = packet.copyOfRange(DIGEST, SIZE)
        return if (digest.any { it != 0.toByte() }) Reply(name, digest.hex(),
            if (capability) packet[22].toInt() and 0x80 != 0 else null) else null
    }

    fun displayName(name: String): String {
        val text = StringBuilder()
        var count = 0
        var space = false
        val runes = name.codePoints().iterator()
        while (runes.hasNext()) {
            val rune = runes.nextInt()
            if (Character.isWhitespace(rune) || Character.isSpaceChar(rune) ||
                Character.getType(rune) in listOf(Character.CONTROL.toInt(), Character.FORMAT.toInt(), Character.SURROGATE.toInt())) {
                space = count != 0
                continue
            }
            val size = when { rune <= 0x7f -> 1; rune <= 0x7ff -> 2; rune <= 0xffff -> 3; else -> 4 }
            if (count + size + (if (space) 1 else 0) > 64) break
            if (space) { text.append(' '); count++ }
            text.appendCodePoint(rune)
            count += size
            space = false
        }
        return text.toString().ifEmpty { "Clover device" }
    }

    private fun packet(nonce: UUID, version: Version, kind: Byte): ByteArray = ByteBuffer.allocate(SIZE)
        .put(magic).put(version.wire).put(kind).putLong(nonce.mostSignificantBits).putLong(nonce.leastSignificantBits).array()

    private fun header(packet: ByteArray, kind: Byte): Query? {
        if (packet.size != SIZE || !magic.indices.all { packet[it] == magic[it] } || packet[5] != kind) return null
        val version = Version.entries.firstOrNull { it.wire == packet[4] } ?: return null
        val buffer = ByteBuffer.wrap(packet, 6, 16)
        val nonce = UUID(buffer.long, buffer.long)
        return if (nonce == emptyNetwork) null else Query(nonce, version)
    }
}
