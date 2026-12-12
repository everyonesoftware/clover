package com.everyonesoftware.clover.service.pairing

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.nio.ByteBuffer
import java.nio.CharBuffer
import java.nio.charset.CharacterCodingException
import java.util.UUID

internal data class DeviceHardware(
    val model: String? = null, val os: String? = null, val architecture: String? = null,
    val processor: String? = null, val logicalProcessors: Int? = null, val storageTotal: Long? = null,
    val storageFree: Long? = null, val ramBytes: Long? = null, val sensors: List<String>? = null,
)

internal sealed interface OverviewReply {
    data object SharingOff : OverviewReply
    data object InventoryUnavailable : OverviewReply
    data class Snapshot(val hardware: DeviceHardware) : OverviewReply
}

internal object DeviceOverview {
    const val ALPN = "clover-device-overview/1"
    const val RECOVERY_ALPN = "clover-device-overview/2"
    const val PORT = 48556
    const val DEADLINE_MS = 3_000L
    private const val MAX_PAYLOAD = 8192
    private const val MAX_STRING = 256
    private const val MAX_SENSORS = 32
    private const val MAX_OFFERS = 8

    const val OVERVIEW = 1
    const val HEALTH = 2
    const val RECEIPT = 3
    const val HEALTH_COMPLETE = 4

    fun request(network: UUID, operation: Int = OVERVIEW): ByteArray = ByteBuffer.allocate(17).put(operation.toByte())
        .putLong(network.mostSignificantBits).putLong(network.leastSignificantBits).array()

    fun receiveRecovery(input: InputStream): Pair<OverviewReply, List<SavedConnection>> = receiveFrame(input, true)

    /** In v2 the TCP port is implicit. Keep the original v1 frame byte-for-byte. */
    fun encodeRecovery(frame: ByteArray, routes: List<SavedConnection>): ByteArray {
        val offers = routes.map { route ->
            val address = recoveryAddress(route) ?: throw ConnectionRejected()
            val mode = 1
            offerKey(mode, address.address) to (byteArrayOf(mode.toByte()) + address.address)
        }.distinctBy { it.first }.sortedBy { it.first }.take(MAX_OFFERS)
        return ByteArrayOutputStream(frame.size + 1 + 5 * offers.size).apply {
            write(frame)
            write(offers.size)
            for ((_, bytes) in offers) write(bytes)
        }.toByteArray()
    }

    fun recoveryAddress(route: SavedConnection): InetAddress? = canonicalIpv4Literal(route.host)?.takeIf {
        route.port == PORT && PairingLan.minimumPrefix(it) <= 31
    }

    private fun offerKey(mode: Int, bytes: ByteArray) =
        (mode.toLong() shl 32) or (ByteBuffer.wrap(bytes).int.toLong() and 0xffffffffL)

    fun encode(specs: DeviceHardware?): ByteArray {
        if (specs == null) return byteArrayOf(2, 0, 0)
        val payload = ByteArrayOutputStream()
        val data = DataOutputStream(payload)
        for (observation in listOf(specs.model, specs.os, specs.architecture, specs.processor)) data.text(observation)
        val cpus = specs.logicalProcessors ?: 0
        if (cpus !in 0..65535) throw ConnectionRejected()
        data.writeShort(cpus)
        val total = specs.storageTotal ?: 0
        val free = specs.storageFree ?: 0
        val ram = specs.ramBytes ?: 0
        if ((specs.storageTotal == null) != (specs.storageFree == null)) throw ConnectionRejected()
        validateStorage(total, free, ram)
        data.writeLong(total)
        data.writeLong(free)
        data.writeLong(ram)
        val sensors = specs.sensors
        if (sensors == null) data.writeByte(255) else {
            if (sensors.size > MAX_SENSORS) throw ConnectionRejected()
            data.writeByte(sensors.size)
            for (name in sensors) data.text(name.takeIf(String::isNotEmpty) ?: throw ConnectionRejected())
        }
        if (payload.size() > MAX_PAYLOAD) throw ConnectionRejected()
        val frame = ByteArrayOutputStream(3 + payload.size())
        DataOutputStream(frame).apply { writeByte(1); writeShort(payload.size()); payload.writeTo(this) }
        return frame.toByteArray()
    }

    fun receive(input: InputStream): OverviewReply = receiveFrame(input, false).first

    private fun receiveFrame(input: InputStream, recovery: Boolean): Pair<OverviewReply, List<SavedConnection>> = try {
        val data = DataInputStream(input)
        val status = data.readUnsignedByte()
        val length = data.readUnsignedShort()
        val reply = when (status) {
            0, 2 -> {
                if (length != 0) throw ConnectionRejected()
                if (status == 0) OverviewReply.SharingOff else OverviewReply.InventoryUnavailable
            }
            1 -> {
                if (length > MAX_PAYLOAD) throw ConnectionRejected()
                val payload = DataInputStream(ByteArrayInputStream(ByteArray(length).also(data::readFully)))
                val model = payload.text()
                val os = payload.text()
                val arch = payload.text()
                val processor = payload.text()
                val cpus = payload.readUnsignedShort().takeIf { it != 0 }
                val total = payload.readLong()
                val free = payload.readLong()
                val ram = payload.readLong()
                validateStorage(total, free, ram)
                val count = payload.readUnsignedByte()
                val sensors = when (count) {
                    255 -> null
                    in 0..MAX_SENSORS -> List(count) { payload.text() ?: throw ConnectionRejected() }
                    else -> throw ConnectionRejected()
                }
                if (payload.read() != -1) throw ConnectionRejected()
                OverviewReply.Snapshot(DeviceHardware(model, os, arch, processor, cpus,
                    total.takeIf { it > 0 }, free.takeIf { total > 0 }, ram.takeIf { it > 0 }, sensors))
            }
            else -> throw ConnectionRejected()
        }
        var previous = 0L
        val offers = if (!recovery) emptyList() else {
            val count = data.readUnsignedByte()
            if (count > MAX_OFFERS) throw ConnectionRejected()
            (0 until count).mapNotNull {
                val mode = data.readUnsignedByte()
                val bytes = ByteArray(4).also(data::readFully)
                val key = offerKey(mode, bytes)
                if (key <= previous || mode !in 1..2) throw ConnectionRejected()
                previous = key
                if (mode == 2) return@mapNotNull null
                SavedConnection(PairingMode.LAN,
                    checkNotNull(InetAddress.getByAddress(bytes).hostAddress), PORT).also {
                    if (recoveryAddress(it) == null) throw ConnectionRejected()
                }
            }
        }
        if (data.read() != -1) throw ConnectionRejected()
        reply to offers
    } catch (_: IOException) {
        throw ConnectionRejected()
    }

    fun respond(input: InputStream, output: OutputStream, network: UUID, collect: () -> DeviceHardware?,
        offers: (() -> List<SavedConnection>)? = null, hardwareGrant: () -> Long? = { 0L },
        receipt: () -> Unit = {}, authorized: (() -> Unit) -> Unit) {
        val operation = input.read()
        if (operation != OVERVIEW && (operation != HEALTH || offers == null)) throw ConnectionRejected()
        val enrollment = request(network, operation)
        for (index in 1 until enrollment.size) if (input.read() != (enrollment[index].toInt() and 255)) throw ConnectionRejected()
        if (operation == HEALTH) {
            authorized { output.write(HEALTH); output.flush() }
            if (input.read() != RECEIPT) throw ConnectionRejected()
            authorized {
                receipt()
                output.write(HEALTH_COMPLETE)
                output.flush()
            }
            return
        }
        var grant: Long? = null
        authorized { grant = hardwareGrant() } // Same enrollment, path and lifetime before and after collection.
        val reading = if (grant != null && hardwareGrant() == grant) collect() else null
        val frame = try { encode(reading) } catch (_: ConnectionRejected) { encode(null) }
        authorized {
            val available = if (grant != null && hardwareGrant() == grant) frame else encode(null)
            output.write(if (offers == null) available else encodeRecovery(available, offers()))
            output.flush()
        }
    }

    /** Discard an optional observation that has no safe wire representation. */
    fun safeText(value: String?): String? = value?.takeIf { it.isNotBlank() }?.let {
        try { textBytes(it); it } catch (_: ConnectionRejected) { null }
    }

    fun sensorNames(observed: List<String>?): List<String>? {
        observed ?: return null
        // Reserve the maximum four strings and the fixed fields; report only names that fit.
        var available = MAX_PAYLOAD - 4 * (MAX_STRING + 2) - 2 - 3 * 8 - 1
        val names = buildList {
            for (value in observed) {
                val safe = safeText(value) ?: continue
                val size = safe.toByteArray(Charsets.UTF_8).size + 2
                if (size > available) continue
                add(safe)
                available -= size
                if (this.size == MAX_SENSORS) break
            }
        }
        return names.takeIf { it.isNotEmpty() || observed.isEmpty() }
    }

    private fun validateStorage(total: Long, free: Long, ram: Long) {
        if (total < 0 || free < 0 || free > total || ram < 0) throw ConnectionRejected()
    }

    private fun DataInputStream.text(): String? {
        val length = readUnsignedShort()
        if (length == 0) return null
        if (length > MAX_STRING) throw ConnectionRejected()
        val bytes = ByteArray(length).also(::readFully)
        return Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(bytes)).toString().also(::validateText)
    }

    private fun DataOutputStream.text(value: String?) {
        val bytes = if (value == null) ByteArray(0) else textBytes(value)
        writeShort(bytes.size)
        write(bytes)
    }

    private fun textBytes(value: String): ByteArray {
        validateText(value)
        if (value.length > MAX_STRING) throw ConnectionRejected()
        val encoded = try { Charsets.UTF_8.newEncoder().encode(CharBuffer.wrap(value)) }
        catch (_: CharacterCodingException) { throw ConnectionRejected() }
        if (encoded.remaining() > MAX_STRING) throw ConnectionRejected()
        return ByteArray(encoded.remaining()).also { encoded.get(it) }
    }

    private fun validateText(value: String) {
        if (value.any { it <= '\u001f' || it in '\u007f'..'\u009f' || it in '\u202a'..'\u202e' ||
                it in '\u2066'..'\u2069' }) throw ConnectionRejected()
    }
}
