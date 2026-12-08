package com.everyonesoftware.clover.service.pairing

import org.junit.Assert.*
import org.junit.Test
import java.net.InetAddress

class LanCandidatesTest {
    private val first = PeerCandidate("First", "pin", InetAddress.getByName("192.168.1.8"))
    private val second = first.copy(address = InetAddress.getByName("192.168.1.9"))

    @Test fun manualCapabilityUpdatesNearbyWithoutCreatingADiscoveryRowOrASelectableProof() {
        val rows = LanCandidates(4)
        rows.observe(first, LanDiscoveryMethod.BROADCAST, 0)
        val cached = rows.live(1).single()
        rows.observeManual(first.copy(acceptsIncomingPairing = false), 100) { true }
        assertEquals(setOf(LanDiscoveryMethod.BROADCAST), rows.live(101).single().methods)
        assertFalse(rows.isSelectable(cached, 101))
        assertTrue(rows.live(3_501).isEmpty())
        assertFalse(rows.isSelectable(cached, 3_501))
        assertEquals(false, rows.explicitCapability(cached, 3_501))
        assertNull(rows.explicitCapability(cached, 3_601))
    }

    @Test fun legacyRefreshRetainsExplicitCapabilityUntilTheLastEndpointProofExpires() {
        val rows = LanCandidates(4)
        rows.observe(first, LanDiscoveryMethod.BROADCAST, 0)
        val cached = rows.live(1).single()
        rows.observe(first.copy(acceptsIncomingPairing = false), LanDiscoveryMethod.MDNS, 2)
        rows.observe(first, LanDiscoveryMethod.BROADCAST, 7_000)
        assertEquals(false, rows.live(8_003).single().acceptsIncomingPairing)
        assertFalse(rows.isSelectable(cached, 8_003))
        assertTrue(rows.live(10_501).isEmpty())
        rows.observe(first, LanDiscoveryMethod.BROADCAST, 10_502)
        assertNull(rows.live(10_503).single().acceptsIncomingPairing)
        assertTrue(rows.isSelectable(cached, 10_503))
    }

    @Test fun explicitFalseBeatsNewerLegacyProofAndBlocksAnAlreadySelectedRow() {
        val rows = LanCandidates(4)
        rows.observe(first, LanDiscoveryMethod.BROADCAST, 0)
        val cached = rows.live(1).single()
        rows.observe(first.copy(acceptsIncomingPairing = false), LanDiscoveryMethod.MDNS, 2)
        rows.observe(first.copy(name = "Legacy"), LanDiscoveryMethod.BROADCAST, 3)
        assertEquals(false, rows.live(4).single().acceptsIncomingPairing)
        assertFalse(rows.isSelectable(cached, 4))

        val otherLink = first.copy(sourceInterface = "ethernet")
        rows.observe(otherLink, LanDiscoveryMethod.BROADCAST, 5)
        assertTrue(rows.isSelectable(otherLink, 6))
        rows.observe(first.copy(acceptsIncomingPairing = true), LanDiscoveryMethod.BROADCAST, 7)
        assertEquals(true, rows.live(8).single().acceptsIncomingPairing)
        assertTrue(rows.isSelectable(cached, 8))
    }

    @Test fun oneIdentityReportsBothLiveProofMethodsForItsSelectedAddress() {
        val rows = LanCandidates(4)
        rows.observe(first, LanDiscoveryMethod.BROADCAST, 0)
        rows.observe(first, LanDiscoveryMethod.MDNS, 1_000)
        assertEquals(setOf(LanDiscoveryMethod.BROADCAST, LanDiscoveryMethod.MDNS), rows.live(1_001).single().methods)
        assertEquals(setOf(LanDiscoveryMethod.MDNS), rows.live(4_000).single().methods)
        assertTrue(rows.live(90_000).isEmpty())
    }

    @Test fun methodsFromDifferentAddressesDoNotClaimProofForSelectedAddress() {
        val rows = LanCandidates(4)
        rows.observe(first, LanDiscoveryMethod.BROADCAST, 0)
        rows.observe(second, LanDiscoveryMethod.MDNS, 1_000)
        val row = rows.live(1_001).single()
        assertEquals(first.address, row.address)
        assertEquals(setOf(LanDiscoveryMethod.BROADCAST), row.methods)
        assertEquals(second.address, rows.live(4_000).single().address)
    }

    @Test fun lostMdnsOnlyRemovesItsOwnProofAndInvalidatesACachedMdnsOnlySelection() {
        val rows = LanCandidates(4)
        val mdnsOnly = second.copy(fingerprint = "second pin")
        var hintLive = true
        rows.observe(first, LanDiscoveryMethod.BROADCAST, 0)
        rows.observe(first, LanDiscoveryMethod.MDNS, 0) { hintLive }
        rows.observe(mdnsOnly, LanDiscoveryMethod.MDNS, 0) { hintLive }
        val cached = rows.live(1)
        assertEquals(2, cached.size)
        val choice = cached.single { it.sameEndpoint(mdnsOnly) }
        assertTrue(rows.isSelectable(choice, 1))

        hintLive = false
        assertFalse(rows.isSelectable(choice, 2))
        assertEquals(first.copy(methods = setOf(LanDiscoveryMethod.BROADCAST)), rows.live(2).single())
    }

    @Test fun lateReplyFromLostHintDoesNotReplaceFreshProof() {
        val rows = LanCandidates(4)
        rows.observe(second, LanDiscoveryMethod.MDNS, 0) { true }
        rows.observe(second.copy(name = "from lost hint"), LanDiscoveryMethod.MDNS, 1) { false }
        assertTrue(rows.isSelectable(second, 2))
        assertEquals(second.name, rows.live(2).single().name)
    }

    @Test fun routeLossRetiresCachedMdnsProofWithoutClosingTheBindingOrLosingAnotherPeer() {
        val rows = LanCandidates(4)
        val stale = first.copy(sourceInterface = "wifi")
        val healthy = second.copy(fingerprint = "healthy", sourceInterface = "ethernet")
        rows.observe(stale, LanDiscoveryMethod.MDNS, 0) { true } // NSD still lists the same hint.
        rows.observe(healthy, LanDiscoveryMethod.MDNS, 0) { true }
        val cached = rows.live(1).single { it.sameEndpoint(stale) }

        assertEquals(listOf(healthy.copy(methods = setOf(LanDiscoveryMethod.MDNS))),
            rows.live(2) { it.sourceInterface == "ethernet" })
        assertFalse(rows.isSelectable(cached, 3)) // Restoring the route alone cannot restore the proof.
        assertTrue(rows.isSelectable(healthy, 3))
        rows.observe(stale, LanDiscoveryMethod.MDNS, 4) { true }
        assertTrue(rows.isSelectable(cached, 5))
    }

    @Test fun lostMdnsAddressLeavesAnotherLiveAddressForTheSameIdentity() {
        val rows = LanCandidates(4)
        var newestLive = true
        rows.observe(first, LanDiscoveryMethod.MDNS, 0)
        rows.observe(second, LanDiscoveryMethod.MDNS, 1) { newestLive }
        assertTrue(rows.live(1).single().sameEndpoint(second))

        newestLive = false
        assertFalse(rows.isSelectable(second, 2))
        assertTrue(rows.live(2).single().sameEndpoint(first))
    }
}
