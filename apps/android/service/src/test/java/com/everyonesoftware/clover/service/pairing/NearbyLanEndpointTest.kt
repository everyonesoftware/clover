package com.everyonesoftware.clover.service.pairing

import java.net.InetAddress
import org.junit.Assert.*
import org.junit.Test

class NearbyLanEndpointTest {
    private data class Endpoint(val device: String, val address: InetAddress)

    private val wifi = Endpoint("wifi", InetAddress.getByName("192.168.1.2"))
    private val ethernet = Endpoint("ethernet", InetAddress.getByName("192.168.2.2"))
    // Outside the peer's subnet, so the route selector still returns the original Wi-Fi endpoint.
    private val extra = wifi.copy(address = InetAddress.getByName("192.168.3.2"))
    private val peer = PeerCandidate("Wi-Fi peer", "wifi-pin", InetAddress.getByName("192.168.1.8"), sourceInterface = wifi.device)
    private var inventory = listOf(wifi, ethernet)

    private fun matches(binding: Endpoint) = matchesLanEndpoint(binding,
        uniqueLanEndpoints(inventory, Endpoint::device, Endpoint::address), routeMatches = true)

    @Test fun secondEligibleAddressHidesOnlyTheAmbiguousInterfacesCandidates() {
        val healthy = PeerCandidate("Ethernet peer", "ethernet-pin", InetAddress.getByName("192.168.2.8"),
            sourceInterface = ethernet.device)
        val candidates = LanCandidates(4)
        candidates.observe(peer, LanDiscoveryMethod.BROADCAST, 0)
        candidates.observe(healthy, LanDiscoveryMethod.BROADCAST, 0)
        val cached = candidates.live(1).single { it.sameEndpoint(peer) }
        inventory += extra

        val live = candidates.live(2) { matches(if (it.sourceInterface == wifi.device) wifi else ethernet) }
        assertEquals(listOf(healthy.fingerprint), live.map { it.fingerprint })
        assertFalse(candidates.isSelectable(cached, 3))
    }

    @Test fun secondEligibleAddressRejectsQueuedSelectionBeforeSocketSetup() {
        assertTrue(matches(wifi))
        inventory += extra

        assertFalse(tryNearbyLanSelection(PairingCancellation(), { matches(wifi) }, { true }) { _, _ ->
            fail("socket setup started after the binding became ambiguous")
        })
    }

    @Test fun secondEligibleAddressDuringSocketSetupPreventsTcp() {
        assertFalse(tryNearbyLanSelection(PairingCancellation(), { matches(wifi) }, { true }) { check, start ->
            check()
            inventory += extra
            start()
            fail("TCP started on an ambiguous binding")
        })
    }
}
