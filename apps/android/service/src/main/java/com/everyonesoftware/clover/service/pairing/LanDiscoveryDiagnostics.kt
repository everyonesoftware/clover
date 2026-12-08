package com.everyonesoftware.clover.service.pairing

internal enum class LanStartupStage {
    INTERFACE_LOOKUP,
    TCP_SOCKET, TCP_SCOPE, TCP_OPTIONS, TCP_BIND, TCP_LISTEN,
    UDP_RECEIVER_SOCKET, UDP_RECEIVER_OPTIONS, UDP_RECEIVER_SCOPE, UDP_RECEIVER_BIND,
    SCANNER_SOCKET, SCANNER_OPTIONS, SCANNER_NETWORK_BIND, SCANNER_SCOPE, SCANNER_LOCAL_BIND,
}

internal data class LanStartupFailure(val stage: LanStartupStage, val exceptionClass: String,
    val errno: Int? = null, val filterErrno: Int? = null)

/** Shareable support text. Do not reuse popup text: it includes interface names and IP addresses. */
internal fun LanDiscoverySnapshot?.diagnostics(version: String?, api: Int, activeVpn: Boolean?, ended: Boolean): String =
    buildString {
        appendLine("Clover ${version ?: "unknown"}")
        appendLine("Android API $api")
        appendLine("Active network uses VPN: ${when (activeVpn) { true -> "yes"; false -> "no"; null -> "unknown" }}")
        val readings = this@diagnostics
        if (readings == null) {
            append("Local Network readings: unavailable")
            return@buildString
        }
        appendLine("Local Network search: ${when {
            ended -> "stopped"
            readings.scanning -> "active"
            else -> "inactive"
        }}")
        appendLine("Eligible bindings: ${readings.interfaces.size}")
        appendLine("Listening bindings: ${readings.listening.size}")
        appendLine("UDP broadcast: ${if (readings.broadcasting) "active" else "inactive"}")
        appendLine("Requests sent: ${readings.requestsSent}")
        appendLine("Replies received: ${readings.repliesReceived}")
        appendLine("Requests received: ${readings.requestsReceived}")
        appendLine("Replies sent: ${readings.repliesSent}")
        appendLine("mDNS browse: ${readings.mdns.sorted().joinToString().ifEmpty { "NOT_STARTED" }}")
        appendLine("mDNS probes sent: ${readings.mdnsProbesSent}")
        appendLine("mDNS replies: ${readings.mdnsReplies}")
        append("Issues: ${readings.issues.sorted().joinToString().ifEmpty { "none" }}")
        for (failure in readings.startupFailures.sortedWith(compareBy({ it.stage }, { it.exceptionClass }, { it.errno }, { it.filterErrno }))) {
            append("\n${failure.stage}: ${failure.exceptionClass}")
            if (failure.errno != null) {
                append(" (errno=${failure.errno}")
                failure.filterErrno?.let { append("; filter errno=$it") }
                append(')')
            }
        }
    }