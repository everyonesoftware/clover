package com.everyonesoftware.clover.service.pairing

import java.net.InetAddress

internal class LanCandidates(private val limit: Int) {
    private data class Endpoint(val binding: String?, val address: InetAddress)
    // Broadcast keeps one proof per binding. mDNS hints retire independently by address.
    // A null method is a directed Manual proof, never a Nearby display source.
    private data class Source(val binding: String?, val method: LanDiscoveryMethod?, val hintAddress: InetAddress?)
    private data class Observation(val peer: PeerCandidate, val at: Long, val isLive: () -> Boolean)
    private data class Capability(val value: Boolean, val at: Long)
    private class Row {
        val proofs = mutableMapOf<Source, Observation>()
        val capabilities = mutableMapOf<Endpoint, Capability>()

        fun retireUnprovedCapabilities() {
            capabilities.keys.retainAll(proofs.values.map { it.peer.endpoint() }.toSet())
        }
    }
    private val rows = linkedMapOf<String, Row>()

    @Synchronized fun observe(peer: PeerCandidate, method: LanDiscoveryMethod, now: Long, isLive: () -> Boolean = { true }) =
        record(peer, method, now, isLive)

    @Synchronized fun observeManual(peer: PeerCandidate, now: Long, isLive: () -> Boolean) =
        record(peer, null, now, isLive)

    private fun record(peer: PeerCandidate, method: LanDiscoveryMethod?, now: Long, isLive: () -> Boolean) {
        expire(now)
        if (!isLive()) return
        // Manual gets its own bounded space; it cannot displace Nearby rows.
        fun hasKind(row: Row) = row.proofs.keys.any { (it.method == null) == (method == null) }
        if (rows[peer.fingerprint]?.let(::hasKind) != true && rows.values.count(::hasKind) >= limit) return
        val row = rows.getOrPut(peer.fingerprint, ::Row)
        val source = Source(peer.sourceInterface, method, peer.address.takeUnless { method == LanDiscoveryMethod.BROADCAST })
        val previousProof = row.proofs[source]
        if (previousProof == null || now >= previousProof.at) row.proofs[source] = Observation(peer, now, isLive)
        peer.acceptsIncomingPairing?.let { explicit ->
            val endpoint = peer.endpoint()
            val previous = row.capabilities[endpoint]
            if (previous == null || now > previous.at || (now == previous.at && !explicit))
                row.capabilities[endpoint] = Capability(explicit, now)
        }
        row.retireUnprovedCapabilities()
    }

    @Synchronized fun live(now: Long, pathLive: (PeerCandidate) -> Boolean = { true }): List<PeerCandidate> {
        expire(now, pathLive)
        return rows.values.mapNotNull { row ->
            val nearby = row.proofs.filterKeys { it.method != null }
            val peer = nearby.entries.maxWithOrNull(compareBy(
                { it.key.method == LanDiscoveryMethod.BROADCAST }, { it.value.at }))?.value?.peer ?: return@mapNotNull null
            val methods = nearby.filterValues { it.peer.sameEndpoint(peer) }.keys.mapNotNull { it.method }.toSet()
            peer.copy(methods = methods, acceptsIncomingPairing = row.capabilities[peer.endpoint()]?.value)
        }.sortedWith(compareBy({ it.name }, { it.fingerprint }))
    }

    @Synchronized fun isSelectable(peer: PeerCandidate, now: Long): Boolean {
        expire(now)
        val row = rows[peer.fingerprint] ?: return false
        return peer.acceptsIncomingPairing != false && row.capabilities[peer.endpoint()]?.value != false &&
            row.proofs.any { (source, proof) -> source.method != null && proof.peer.sameEndpoint(peer) }
    }

    @Synchronized fun explicitCapability(peer: PeerCandidate, now: Long): Boolean? {
        expire(now)
        return rows[peer.fingerprint]?.capabilities?.get(peer.endpoint())?.value
    }

    private fun expire(now: Long, pathLive: (PeerCandidate) -> Boolean = { true }) {
        rows.values.forEach { row ->
            row.proofs.entries.removeAll { (source, observation) ->
                val ttl = if (source.method == LanDiscoveryMethod.MDNS) 8_000 else 3_500
                now - observation.at > ttl || !observation.isLive() || !pathLive(observation.peer)
            }
            // A legacy refresh can keep a proof alive, but cannot erase its explicit reading.
            row.retireUnprovedCapabilities()
        }
        rows.values.removeAll { it.proofs.isEmpty() }
    }

    private companion object {
        fun PeerCandidate.endpoint() = Endpoint(sourceInterface, address)
    }
}