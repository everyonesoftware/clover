package com.everyonesoftware.clover.service.pairing

internal enum class LanAdapter { WIFI, ETHERNET }
internal enum class LanDiscoveryIssue { PREPARE, OPEN, SCAN, RESPOND, LISTENER }
internal enum class MdnsBrowseState { UNSUPPORTED, NOT_STARTED, STARTING, ACTIVE, FAILED, STOPPED }
internal data class LanDiscoveryInterface(val name: String, val address: String, val adapter: LanAdapter)

internal data class LanDiscoverySnapshot(
    val interfaces: List<LanDiscoveryInterface> = emptyList(),
    val listening: List<LanDiscoveryInterface> = emptyList(),
    val scanning: Boolean = false,
    val quiet: Boolean = false,
    val requestsSent: Int = 0,
    val repliesReceived: Int = 0,
    val requestsReceived: Int = 0,
    val repliesSent: Int = 0,
    val lastRequestAt: Long? = null,
    val issues: Set<LanDiscoveryIssue> = emptySet(),
    val mdns: Set<MdnsBrowseState> = emptySet(),
    val mdnsProbesSent: Int = 0,
    val mdnsReplies: Int = 0,
    val broadcasting: Boolean = scanning,
    val initiatorOnly: Boolean = false,
    val startupFailures: Set<LanStartupFailure> = emptySet(),
    val noBindingsOpened: Boolean = false,
)

/** Records only completed socket operations and validated incoming datagrams. */
internal class LanDiscoveryProgress {
    private val listening = linkedMapOf<String, LanDiscoveryInterface>()
    private val discovery = mutableSetOf<String>()
    private val scanners = mutableSetOf<String>()
    private val issues = mutableSetOf<LanDiscoveryIssue>()
    private val startupFailures = mutableSetOf<LanStartupFailure>()
    private var requestsSent = 0
    private var repliesReceived = 0
    private var requestsReceived = 0
    private var repliesSent = 0
    private var firstRequest: Long? = null
    private var lastRequestAt: Long? = null
    private val mdns = mutableMapOf<String, MdnsBrowseState>()
    private var mdnsProbesSent = 0
    private var mdnsReplies = 0

    @Synchronized fun mdnsState(name: String, state: MdnsBrowseState, elapsed: Long) {
        mdns[name] = state
        if (state == MdnsBrowseState.ACTIVE && firstRequest == null) firstRequest = elapsed
    }
    @Synchronized fun mdnsProbeSent() { mdnsProbesSent++ }
    @Synchronized fun mdnsReply() { mdnsReplies++ }

    @Synchronized fun opened(binding: LanDiscoveryInterface, broadcasts: Boolean, acceptsIncomingPairing: Boolean = true) {
        discovery.add(binding.name)
        if (acceptsIncomingPairing) listening[binding.name] = binding
        if (broadcasts) scanners.add(binding.name)
    }

    @Synchronized fun requestSent(elapsed: Long, wallTime: Long) {
        if (firstRequest == null) firstRequest = elapsed
        lastRequestAt = wallTime
        requestsSent++
    }

    @Synchronized fun requestReceived() { requestsReceived++ }
    @Synchronized fun replyReceived() { repliesReceived++ }
    @Synchronized fun replySent() { repliesSent++ }
    @Synchronized fun issue(issue: LanDiscoveryIssue) { issues.add(issue) }
    @Synchronized fun startupFailed(failure: LanStartupFailure) { startupFailures.add(failure) }
    @Synchronized fun scannerStopped(name: String) { scanners.remove(name); issues.add(LanDiscoveryIssue.SCAN) }
    @Synchronized fun listenerStopped(name: String) {
        discovery.remove(name)
        listening.remove(name)
        scanners.remove(name)
        issues.add(LanDiscoveryIssue.LISTENER)
    }

    @Synchronized fun snapshot(now: Long, interfaces: List<LanDiscoveryInterface> = emptyList()): LanDiscoverySnapshot {
        val scanning = scanners.isNotEmpty() || MdnsBrowseState.ACTIVE in mdns.values
        return LanDiscoverySnapshot(interfaces, listening.values.toList(), scanning,
            scanning && firstRequest?.let { now - it >= 30_000 } == true,
            requestsSent, repliesReceived, requestsReceived, repliesSent, lastRequestAt, issues.toSet(),
            mdns.values.toSet(), mdnsProbesSent, mdnsReplies, scanners.isNotEmpty(),
            initiatorOnly = discovery.isNotEmpty() && listening.isEmpty(), startupFailures = startupFailures.toSet())
    }
}
