package com.everyonesoftware.clover.service.pairing

import java.net.InetAddress

internal class LanCandidates(private val limit: Int) {
    // Broadcast remembers the newest reply per binding. mDNS addresses can each be
    // independently retired and are bounded by the scoped browser's service limit.
    private data class Source(val binding: String?, val method: LanDiscoveryMethod, val hintAddress: InetAddress?)
    private data class Observation(val peer: PeerCandidate, val at: Long, val isLive: () -> Boolean)
    private val rows = linkedMapOf<String, MutableMap<Source, Observation>>()

    @Synchronized fun observe(peer: PeerCandidate, method: LanDiscoveryMethod, now: Long, isLive: () -> Boolean = { true }) {
        expire(now)
        if (isLive() && (peer.fingerprint in rows || rows.size < limit)) {
            val source = Source(peer.sourceInterface, method, peer.address.takeIf { method == LanDiscoveryMethod.MDNS })
            rows.getOrPut(peer.fingerprint) { mutableMapOf() }[source] = Observation(peer, now, isLive)
        }
    }

    @Synchronized fun live(now: Long, pathLive: (PeerCandidate) -> Boolean = { true }): List<PeerCandidate> {
        expire(now, pathLive)
        return rows.values.map { observations ->
            val peer = observations.entries.maxWith(compareBy(
                { it.key.method == LanDiscoveryMethod.BROADCAST }, { it.value.at })).value.peer
            peer.copy(methods = observations.filterValues { it.peer.sameEndpoint(peer) }.keys.map { it.method }.toSet())
        }.sortedWith(compareBy({ it.name }, { it.fingerprint }))
    }

    @Synchronized fun isSelectable(peer: PeerCandidate, now: Long): Boolean {
        expire(now)
        return rows[peer.fingerprint]?.values?.any { it.peer.sameEndpoint(peer) } == true
    }

    private fun expire(now: Long, pathLive: (PeerCandidate) -> Boolean = { true }) {
        rows.values.forEach { observations ->
            observations.entries.removeAll { (source, observation) ->
                val ttl = if (source.method == LanDiscoveryMethod.MDNS) 8_000 else 3_500
                now - observation.at > ttl || !observation.isLive() || !pathLive(observation.peer)
            }
        }
        rows.values.removeAll { it.isEmpty() }
    }
}