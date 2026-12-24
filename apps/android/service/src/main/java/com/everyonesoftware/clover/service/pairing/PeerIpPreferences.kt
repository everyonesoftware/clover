package com.everyonesoftware.clover.service.pairing

import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress

internal data class PeerIpRow(val host: String, val manual: Boolean)
internal data class PeerIpSnapshot(val enrollment: PairingEnrollment, val rows: List<PeerIpRow>)
internal enum class PeerIpProblem { INVALID, OFF_LINK, UNREACHABLE, REJECTED, DUPLICATE, CHANGED, LIMIT }
internal class PeerIpEditError(val problem: PeerIpProblem) : IOException()

internal fun overviewIpAddress(host: String) = canonicalIpv4Literal(host)?.takeIf { PairingLan.minimumPrefix(it) <= 31 }
internal fun overviewIpRoute(host: String) = SavedConnection(PairingMode.LAN, host, DeviceOverview.PORT)

internal enum class IpPreference { MANUAL, SUPPRESSED }

internal object IpPreferenceRecord {
    private const val MAGIC = 0x53524901 // SRI v1; binding header followed by unique local IPv4 preferences
    const val LIMIT = 512
    const val MANUAL_LIMIT = 8

    fun write(output: OutputStream, enrollment: PairingEnrollment, entries: Map<String, IpPreference>) {
        val data = DataOutputStream(output)
        data.write(ConnectionRecord.boundHeader(enrollment, MAGIC))
        data.writeShort(entries.size)
        entries.forEach { (host, flag) ->
            data.write(checkNotNull(overviewIpAddress(host)).address)
            data.writeByte(if (flag == IpPreference.MANUAL) 1 else 2)
        }
    }

    fun read(input: InputStream, enrollment: PairingEnrollment): Map<String, IpPreference> {
        fun invalid(): Nothing = throw IOException("Invalid IP address preferences.")
        val data = DataInputStream(input)
        val header = ConnectionRecord.boundHeader(enrollment, MAGIC)
        if (!header.contentEquals(ByteArray(header.size).also(data::readFully))) invalid()
        val count = data.readUnsignedShort()
        if (count > LIMIT) invalid()
        val entries = linkedMapOf<String, IpPreference>()
        repeat(count) {
            val host = InetAddress.getByAddress(ByteArray(4).also(data::readFully)).hostAddress ?: invalid()
            val flag = when (data.readUnsignedByte()) {
                1 -> IpPreference.MANUAL
                2 -> IpPreference.SUPPRESSED
                else -> invalid()
            }
            if (overviewIpAddress(host) == null || entries.put(host, flag) != null) invalid()
        }
        if (data.read() != -1 || entries.values.count { it == IpPreference.MANUAL } > MANUAL_LIMIT) invalid()
        return entries
    }
}