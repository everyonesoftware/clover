package com.everyonesoftware.storage.service.pairing

import java.nio.ByteBuffer
import java.nio.charset.CharacterCodingException
import java.util.UUID

internal object PeerLanPackets {
    const val SIZE = 119
    private const val NAME = 23
    private const val DIGEST = 87
    private val magic = "STPD".toByteArray(Charsets.US_ASCII)

    fun query(nonce: UUID): ByteArray = packet(nonce, 1)

    fun reply(nonce: UUID, name: String, pin: String): ByteArray = packet(nonce, 2).also { bytes ->
        require(fingerprintPattern.matches(pin))
        val encoded = displayName(name).toByteArray(Charsets.UTF_8)
        bytes[22] = encoded.size.toByte()
        encoded.copyInto(bytes, NAME)
        pin.unhex().copyInto(bytes, DIGEST)
    }

    fun readQuery(packet: ByteArray): UUID? = header(packet, 1)?.takeIf {
        it != emptyNetwork && (22 until SIZE).all { index -> packet[index] == 0.toByte() }
    }

    fun readReply(packet: ByteArray, nonce: UUID): Pair<String, String>? {
        if (nonce == emptyNetwork || header(packet, 2) != nonce) return null
        val length = packet[22].toInt() and 255
        if (length !in 1..64 || (NAME + length until DIGEST).any { packet[it] != 0.toByte() }) return null
        val name = try { Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(packet, NAME, length)).toString() }
        catch (_: CharacterCodingException) { return null }
        if (displayName(name) != name) return null
        val digest = packet.copyOfRange(DIGEST, SIZE)
        return if (digest.any { it != 0.toByte() }) name to digest.hex() else null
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
        return text.toString().ifEmpty { "Storage device" }
    }

    private fun packet(nonce: UUID, kind: Byte): ByteArray = ByteBuffer.allocate(SIZE)
        .put(magic).put(2).put(kind).putLong(nonce.mostSignificantBits).putLong(nonce.leastSignificantBits).array()

    private fun header(packet: ByteArray, kind: Byte): UUID? {
        if (packet.size != SIZE || !magic.indices.all { packet[it] == magic[it] } ||
            packet[4] != 2.toByte() || packet[5] != kind) return null
        val buffer = ByteBuffer.wrap(packet, 6, 16)
        return UUID(buffer.long, buffer.long)
    }
}
