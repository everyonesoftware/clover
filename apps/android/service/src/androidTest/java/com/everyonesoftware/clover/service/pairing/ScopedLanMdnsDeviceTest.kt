package com.everyonesoftware.clover.service.pairing

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.os.Build
import android.os.SystemClock
import androidx.annotation.RequiresApi
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.net.Inet4Address
import java.util.UUID
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.Executor
import java.util.concurrent.TimeUnit

@RunWith(AndroidJUnit4::class)
class ScopedLanMdnsDeviceTest {
    @Test fun scopedPlatformBrowseResolvesAndRetiresEphemeralFixture() {
        if (Build.VERSION.SDK_INT < 34) return // The production Add Device UI covers this fallback.
        exerciseScopedBrowse()
    }

    @RequiresApi(34)
    @Suppress("DEPRECATION")
    private fun exerciseScopedBrowse() {
        val context: Context = InstrumentationRegistry.getInstrumentation().targetContext
        val connectivity = context.getSystemService(ConnectivityManager::class.java)
        val network = connectivity.allNetworks.first {
            val caps = connectivity.getNetworkCapabilities(it) ?: return@first false
            caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
                (caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))
        }
        val local = connectivity.getLinkProperties(network)!!.linkAddresses.map { it.address }
            .filterIsInstance<Inet4Address>().single()
        val manager = context.getSystemService(NsdManager::class.java)
        val states = ArrayBlockingQueue<MdnsBrowseState>(8)
        val registration = ArrayBlockingQueue<Boolean>(2)
        // Test fixture only: the OS's normal network-scoped registration can advertise any local
        // address on this Network. Production deliberately does not use it to publish an address.
        val fixture = object : NsdManager.RegistrationListener {
            override fun onRegistrationFailed(info: NsdServiceInfo, errorCode: Int) { registration.add(false) }
            override fun onServiceRegistered(info: NsdServiceInfo) { registration.add(true) }
            override fun onUnregistrationFailed(info: NsdServiceInfo, errorCode: Int) { registration.add(false) }
            override fun onServiceUnregistered(info: NsdServiceInfo) { registration.add(true) }
        }
        var registered = false
        fun registerFixture() {
            manager.registerService(NsdServiceInfo().apply {
                serviceName = "Clover-test-${UUID.randomUUID()}"
                serviceType = CLOVER_MDNS_TYPE
                port = PeerLanSession.DISCOVERY_PORT
                this.network = network
            }, NsdManager.PROTOCOL_DNS_SD, Executor { it.run() }, fixture)
            registered = true
            assertEquals(true, registration.poll(10, TimeUnit.SECONDS))
        }
        ScopedLanMdns(manager, network, { true }, { states.add(it) }).use { browser ->
            assertEquals(MdnsBrowseState.STARTING, states.poll(5, TimeUnit.SECONDS))
            assertEquals(MdnsBrowseState.ACTIVE, states.poll(5, TimeUnit.SECONDS))
            try {
                registerFixture()
                await { browser.nextHint()?.address == local }
                val hint = checkNotNull(browser.nextHint())
                assertEquals(local, hint.address)
                // Seed the already-validated reply at the cache boundary; this registration
                // tests real NSD retirement, not the separate scoped UDP proof.
                val rows = LanCandidates(4)
                val peer = PeerCandidate("Fixture", "fixture-pin", local)
                rows.observe(peer, LanDiscoveryMethod.MDNS, 0) { browser.contains(hint) }
                assertTrue(rows.isSelectable(peer, 1))
                manager.unregisterService(fixture)
                registered = false
                assertEquals(true, registration.poll(10, TimeUnit.SECONDS))
                await { !browser.contains(hint) }
                assertNull(browser.nextHint())
                assertFalse(rows.isSelectable(peer, 2))
                assertTrue(rows.live(2).isEmpty())

                registerFixture()
                await { browser.nextHint()?.address == local }
                val replacement = checkNotNull(browser.nextHint())
                assertNotSame(hint, replacement)
                rows.observe(peer, LanDiscoveryMethod.MDNS, 3) { browser.contains(hint) }
                assertFalse(rows.isSelectable(peer, 3))
            } finally {
                if (registered) runCatching { manager.unregisterService(fixture) }
            }
        }
        assertEquals(MdnsBrowseState.STOPPED, states.poll(5, TimeUnit.SECONDS))
    }

    private fun await(condition: () -> Boolean) {
        val deadline = SystemClock.elapsedRealtime() + 12_000
        while (SystemClock.elapsedRealtime() < deadline) {
            if (condition()) return
            SystemClock.sleep(100)
        }
        assertTrue("The platform NSD fixture did not reach the expected state", condition())
    }
}
