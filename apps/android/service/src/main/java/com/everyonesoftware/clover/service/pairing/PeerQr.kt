package com.everyonesoftware.clover.service.pairing

import java.io.DataInputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.security.MessageDigest
import java.security.SecureRandom
import java.time.Instant

internal data class PeerQrEndpoint(val mode: PairingMode, val address: InetAddress, val port: Int) {
    fun encode() = "L@${address.hostAddress}@$port"
}

internal class PeerQr private constructor(val pin: String, private val expiry: Long, private val proofBytes: ByteArray,
    val endpoints: List<PeerQrEndpoint>) : AutoCloseable {
    fun encode() = "$PREFIX$pin:$expiry:${proofBytes.hex()}:${endpoints.joinToString(",") { it.encode() }}"
    fun isCurrent(now: Long) = now < expiry && now >= expiry - 150
    fun send(output: OutputStream) = PairingWire.write(output, 11, proofBytes)
    fun matches(proof: ByteArray) = MessageDigest.isEqual(proofBytes, proof)
    override fun close() { proofBytes.fill(0) }
    override fun toString() = "PeerQr(redacted)"

    companion object {
        const val PREFIX = "clover-peer-qr-v1:"
        // Prefix, two hex fields, 19-digit expiry, separators and eight longest endpoint records.
        const val MAX_LENGTH = 365
        const val OFFER_SECONDS = 120L
        private val random = SecureRandom()
        private val decimal = Regex("[1-9][0-9]{0,18}")

        fun parse(input: String, now: Long): PeerQr {
            if (input.length > MAX_LENGTH || !input.startsWith(PREFIX) || input.any { it !in '!'..'~' }) throw invalid()
            val fields = input.removePrefix(PREFIX).split(':')
            if (fields.size != 4 || !fingerprintPattern.matches(fields[0]) || !decimal.matches(fields[1]) ||
                !fingerprintPattern.matches(fields[2])) throw invalid()
            val expiry = fields[1].toLongOrNull()?.takeIf { now < it && now >= it - 150 } ?: throw invalid()
            val texts = fields[3].split(',')
            if (texts.size !in 1..8 || texts.toSet().size != texts.size) throw invalid()
            val endpoints = texts.mapNotNull { text ->
                val parts = text.split('@')
                if (parts.size != 3) throw invalid()
                val port = parts[2].toIntOrNull()?.takeIf { it in 1..65535 && it.toString() == parts[2] } ?: throw invalid()
                val address = canonicalIpv4Literal(parts[1]) ?: throw invalid()
                when (parts[0]) {
                    "L" -> PeerQrEndpoint(PairingMode.LAN, address, port).also {
                        if (PairingLan.minimumPrefix(address) > 31) throw invalid()
                    }
                    "T" -> null // Retired endpoint tag; never an address to dial.
                    else -> throw invalid()
                }
            }
            if (endpoints.isEmpty()) throw invalid()
            return PeerQr(fields[0], expiry, fields[2].unhex(), endpoints)
        }

        fun publish(pin: String, endpoints: List<PeerQrEndpoint>, now: Long): PeerQr {
            val selected = endpoints.distinct().sortedWith(compareBy({ it.address.hostAddress }, { it.port })).take(8)
            if (selected.isEmpty()) throw invalid()
            return PeerQr(pin, now + OFFER_SECONDS, ByteArray(32).also(random::nextBytes), selected)
        }

        fun invalid() = IOException("Invalid or expired Clover peer QR code.")
    }
}

/** Shared by every listener for a displayed code. Invalid proofs never claim it. */
internal class PeerQrClaim(private val offer: PeerQr, private val beforeDeadline: () -> Boolean,
    private val now: () -> Long = { Instant.now().epochSecond }, private val advertisedScopesLive: () -> Boolean = { true }) {
    enum class State { OPEN, PROVEN, RETIRED }
    private var state = State.OPEN

    @Synchronized fun refresh(): State {
        if (state == State.OPEN && (!advertisedScopesLive() || !offer.isCurrent(now()) || !beforeDeadline())) {
            state = State.RETIRED
        }
        return state
    }

    @Synchronized fun claim(proof: ByteArray): Boolean {
        // A valid proof and polling must agree on whether the whole advertised offer is still open.
        if (!offer.matches(proof) || refresh() != State.OPEN) return false
        state = State.PROVEN
        return true
    }
}

internal fun exchangePeerQrCompatibilityHint(input: InputStream, output: OutputStream) {
    output.write(0x4C)
    output.write(ByteArray(4))
    output.flush()
    val wire = DataInputStream(input)
    if (wire.readUnsignedByte() != 0x4C) throw PeerQr.invalid()
    val payload = ByteArray(4).also(wire::readFully)
    if (payload.any { it != 0.toByte() } && PairingLan.minimumPrefix(InetAddress.getByAddress(payload)) > 31) {
        throw PeerQr.invalid()
    }
    // The authenticated LAN control socket supplies the scope, not the validated hint.
}
