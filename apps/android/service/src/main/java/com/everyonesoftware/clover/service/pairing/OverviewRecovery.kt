package com.everyonesoftware.clover.service.pairing

internal enum class OverviewRouteHealth { NEVER_VERIFIED, SEARCHING, VERIFIED, UNAVAILABLE, REJECTED }
internal data class OverviewRouteEvidence(val route: SavedConnection, val health: OverviewRouteHealth)
internal data class OverviewRecoveryReport(val reply: OverviewReply?, val used: SavedConnection?,
    val evidence: List<OverviewRouteEvidence>, val searching: Boolean)

/** The UI can render a usable saved fallback before discovery or independent verification finishes. */
internal fun recoverOverview(saved: List<SavedConnection>, cancel: PairingCancellation, discoveryOnly: Boolean = false,
    discover: () -> List<LanRecovery.Candidate>,
    probe: (SavedConnection, Boolean, AutomaticLanPath.Scope?, PairingCancellation) -> TrustedConnection.OverviewExchange,
    allowCandidate: (SavedConnection) -> Boolean = { true },
    report: (OverviewRecoveryReport) -> Unit) {
    val evidence = linkedMapOf<SavedConnection, OverviewRouteHealth>()
    val ordered = saved.distinct().sortedBy { it.mode.ordinal }
    for (route in ordered) evidence[route] = OverviewRouteHealth.NEVER_VERIFIED
    var reply: OverviewReply? = null
    var used: SavedConnection? = null
    fun update(searching: Boolean) {
        cancel.check()
        report(OverviewRecoveryReport(reply, used, evidence.map { (route, health) -> OverviewRouteEvidence(route, health) }, searching))
    }
    fun attempt(route: SavedConnection, candidate: Boolean, exact: AutomaticLanPath.Scope? = null,
        independent: Boolean = candidate): TrustedConnection.OverviewExchange? {
        if (evidence[route] !in listOf(null, OverviewRouteHealth.NEVER_VERIFIED)) return null
        evidence[route] = OverviewRouteHealth.SEARCHING
        update(true)
        return try {
            cancel.withChild { probe(route, candidate, exact, it) }.also { exchange ->
                cancel.check()
                evidence[route] = if (candidate && (!exchange.recovery || exchange.reply == OverviewReply.SharingOff)) {
                    throw ConnectionRejected()
                } else OverviewRouteHealth.VERIFIED
            }
        } catch (_: ConnectionUnavailable) {
            evidence[route] = OverviewRouteHealth.UNAVAILABLE
            null
        } catch (error: ConnectionRejected) {
            evidence[route] = OverviewRouteHealth.REJECTED
            if (!independent) throw error
            null
        }
    }
    try {
        var primary: TrustedConnection.OverviewExchange? = null
        // A discovery round is independent of the failed saved exchange. It probes only
        // scoped hints/offers; already-saved addresses must pass the same v2 checks as new ones.
        for (route in ordered.takeUnless { discoveryOnly }.orEmpty()) {
            val exchange = attempt(route, false) ?: continue
            used = route
            reply = exchange.reply
            primary = exchange
            update(true)
            break
        }
        if (primary?.reply == OverviewReply.SharingOff) return
        val pending = PairingMode.entries.associateWith { ArrayDeque<Pair<SavedConnection, AutomaticLanPath.Scope?>>() }
        val queued = mutableSetOf<SavedConnection>()
        fun enqueue(route: SavedConnection, scope: AutomaticLanPath.Scope? = null) {
            if (DeviceOverview.recoveryAddress(route) != null && allowCandidate(route) &&
                evidence[route] in listOf(null, OverviewRouteHealth.NEVER_VERIFIED) &&
                queued.count { it.mode == route.mode } < ConnectionRecord.RECOVERY_LIMIT_PER_MODE && queued.add(route)) {
                pending.getValue(route.mode).addLast(route to scope)
            }
        }
        fun follow(exchange: TrustedConnection.OverviewExchange?) {
            if (exchange != null && exchange.recovery && exchange.reply != OverviewReply.SharingOff) {
                exchange.offers.forEach { enqueue(it) }
            }
        }
        // Keep the scoped discovery hint when it matches an advertised address. The saved snapshot
        // is already rendered, and each additional address still needs its own authenticated probe.
        if (used?.mode != PairingMode.LAN) discover().forEach { enqueue(it.route, it.path) }
        follow(primary)
        while (true) {
            val (route, scope) = pending.getValue(PairingMode.LAN).removeFirstOrNull()
                ?: break
            val exchange = attempt(route, discoveryOnly || scope != null || route !in ordered, scope, independent = true)
                ?: continue
            if (used == null) {
                used = route
                reply = exchange.reply
            }
            follow(exchange)
            update(true)
        }
    } catch (_: ConnectionRejected) {
        // Rejection in the saved-route chain, not an independent candidate, stops fallback.
    } finally {
        evidence.replaceAll { _, health ->
            if (health == OverviewRouteHealth.SEARCHING) OverviewRouteHealth.NEVER_VERIFIED else health
        }
        update(false)
    }
}
