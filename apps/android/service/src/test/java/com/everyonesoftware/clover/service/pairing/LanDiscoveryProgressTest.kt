package com.everyonesoftware.clover.service.pairing

import org.junit.Assert.*
import org.junit.Test

class LanDiscoveryProgressTest {
    @Test fun silenceThresholdStartsAtAnActualSendAndDoesNotEndDiscovery() {
        val progress = LanDiscoveryProgress()
        progress.opened(LanDiscoveryInterface("wlan0", "192.168.1.2", LanAdapter.WIFI), broadcasts = true)
        assertFalse(progress.snapshot(45_000).quiet)
        progress.requestSent(55_000, 123)
        assertFalse(progress.snapshot(84_999).quiet)
        val quiet = progress.snapshot(85_000)
        assertTrue(quiet.quiet)
        assertTrue(quiet.scanning)
        assertEquals(1, quiet.requestsSent)
        assertEquals(123L, quiet.lastRequestAt)
    }

    @Test fun socketObservationsRemainSeparateAndStoppedWorkersAreNotLive() {
        val progress = LanDiscoveryProgress()
        progress.opened(LanDiscoveryInterface("eth0", "192.168.1.2", LanAdapter.ETHERNET), broadcasts = false)
        assertFalse(progress.snapshot(0).scanning)
        assertEquals(listOf("192.168.1.2"), progress.snapshot(0).listening.map { it.address })
        progress.requestReceived()
        assertEquals(0, progress.snapshot(0).repliesSent)
        progress.replySent()
        progress.replyReceived()
        progress.listenerStopped("eth0")
        val snapshot = progress.snapshot(100_000)
        assertEquals(1, snapshot.requestsReceived)
        assertEquals(1, snapshot.repliesSent)
        assertEquals(1, snapshot.repliesReceived)
        assertTrue(snapshot.listening.isEmpty())
        assertTrue(LanDiscoveryIssue.LISTENER in snapshot.issues)
        assertFalse(snapshot.quiet)
    }

    @Test fun scopedBrowseAndUnicastActivityDoNotCountAsBroadcast() {
        val progress = LanDiscoveryProgress()
        progress.mdnsState("wlan0", MdnsBrowseState.STARTING, 0)
        assertFalse(progress.snapshot(0).scanning)
        progress.mdnsState("wlan0", MdnsBrowseState.ACTIVE, 100)
        progress.mdnsState("eth0", MdnsBrowseState.FAILED, 100)
        progress.mdnsProbeSent()
        progress.mdnsReply()
        val live = progress.snapshot(30_100)
        assertTrue(live.scanning)
        assertTrue(live.quiet)
        assertFalse(live.broadcasting)
        assertEquals(0, live.requestsSent)
        assertEquals(0, live.repliesReceived)
        assertEquals(setOf(MdnsBrowseState.ACTIVE, MdnsBrowseState.FAILED), live.mdns)
        assertEquals(1, live.mdnsProbesSent)
        assertEquals(1, live.mdnsReplies)
        progress.mdnsState("wlan0", MdnsBrowseState.STOPPED, 30_101)
        assertFalse(progress.snapshot(30_101).scanning)
    }

    @Test fun failedListenerNoLongerCountsAsAnActiveScanner() {
        val progress = LanDiscoveryProgress()
        val wifi = LanDiscoveryInterface("wlan0", "192.168.1.2", LanAdapter.WIFI)
        val ethernet = LanDiscoveryInterface("eth0", "192.168.2.2", LanAdapter.ETHERNET)
        progress.opened(wifi, broadcasts = true)
        progress.opened(ethernet, broadcasts = true)
        progress.listenerStopped(wifi.name)
        assertEquals(listOf(ethernet), progress.snapshot(0).listening)
        assertTrue(progress.snapshot(0).broadcasting)
        progress.listenerStopped(ethernet.name)
        assertFalse(progress.snapshot(0).broadcasting)
        assertFalse(progress.snapshot(0).scanning)
    }
}
