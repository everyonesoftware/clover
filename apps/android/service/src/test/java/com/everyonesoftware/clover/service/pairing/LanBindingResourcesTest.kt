package com.everyonesoftware.clover.service.pairing

import org.junit.Assert.*
import org.junit.Test
import java.io.IOException
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.ServerSocket

class LanBindingResourcesTest {
    @Test fun failedListenerClosesItsDiscoveryAndLeavesOtherBindingsLive() {
        ServerSocket().use { listener ->
            DatagramSocket(null).use { discovery ->
                DatagramSocket(null).use { scanner ->
                    DatagramSocket(null).use { otherDiscovery ->
                        val failed = LanBindingResources(listener::close, discovery, scanner)
                        val other = LanBindingResources({}, otherDiscovery)
                        val probe = failed.own(DatagramSocket(null))
                        var browseOpen = true
                        failed.own(AutoCloseable { browseOpen = false })
                        val rows = LanCandidates(4)
                        val first = PeerCandidate("Peer", "pin", InetAddress.getByName("192.168.1.8"), sourceInterface = "wlan0")
                        val second = first.copy(address = InetAddress.getByName("192.168.2.8"), sourceInterface = "eth0")
                        rows.observe(second, LanDiscoveryMethod.BROADCAST, 0) { other.isOpen }
                        rows.observe(first, LanDiscoveryMethod.BROADCAST, 1) { failed.isOpen }
                        rows.observe(first, LanDiscoveryMethod.MDNS, 1) { failed.isOpen }
                        assertEquals(first.address, rows.live(1).single().address)

                        failed.retireListener()
                        assertTrue(listener.isClosed)
                        assertTrue("failed binding still receives discovery", discovery.isClosed)
                        assertTrue("failed binding still sends discovery", scanner.isClosed)
                        assertTrue("failed binding did not cancel its active probe", probe.isClosed)
                        assertFalse("failed binding still browses mDNS", browseOpen)
                        val lateProbe = DatagramSocket(null)
                        assertThrows(IOException::class.java) { failed.own(lateProbe) }
                        assertTrue(lateProbe.isClosed)
                        assertFalse(otherDiscovery.isClosed)
                        assertFalse(rows.isSelectable(first, 2))
                        assertEquals(second.address, rows.live(2).single().address)
                    }
                }
            }
        }
    }
}