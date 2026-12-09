package com.everyonesoftware.clover.service.pairing

import android.content.Context
import android.content.ContextWrapper
import android.net.ConnectivityManager
import android.os.ParcelFileDescriptor
import android.system.Os
import android.system.OsConstants
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.everyonesoftware.clover.service.DescriptorIo
import java.io.File
import java.net.InetAddress
import java.util.UUID
import java.util.concurrent.CompletableFuture
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class OverviewRouteTest {
    @Test fun enrolledPeerNeedsNoReverseRouteButMustBeOnTheExactLiveLan() = withFixture { context ->
        val pin = DeviceIdentity.load(createIfMissing = true).fingerprint
        val peer = PairingPeer("Route-less peer", "AB".repeat(32), emptyNetwork)
        PeerTrust(context).save(pin, peer, null)
        val pairing = AndroidPairing(context)
        assertTrue(pairing.routes(peer).isEmpty())
        val (remote, scope) = onLinkGateway(context)
        val session = ForegroundOverview()
        var checked = false
        var closed = false
        try {
            pairing.serveOverviews(session, open = { mode, local, device, admits, live, _ ->
                if (mode != PairingMode.LAN || local != scope.local || device != scope.device) null else {
                    assertFalse(local.isAnyLocalAddress)
                    assertTrue(live())
                    assertTrue(admits(remote))
                    assertFalse(admits(local))
                    assertFalse(admits(InetAddress.getByAddress(byteArrayOf(8, 8, 8, 8))))
                    assertFalse(admits(InetAddress.getByAddress(byteArrayOf(100, 64, 0, 1))))
                    val retire = session.retire()
                    assertFalse(live())
                    assertFalse(admits(remote))
                    retire()
                    checked = true
                    OverviewListener(CompletableFuture()) { closed = true }
                }
            }) { error("Admission does not collect hardware") }
            assertTrue("Expected the route-less enrollment to open an exact LAN listener", checked)
            assertTrue(closed)
            assertTrue(pairing.routes(peer).isEmpty())
        } finally {
            session.retire()()
        }
    }

    @Test fun rejectedKernelIngressDoesNotOfferSharingOrFallBackToUnscopedListening() = withFixture { context ->
        val pin = DeviceIdentity.load(createIfMissing = true).fingerprint
        val peer = PairingPeer("Peer", "AB".repeat(32), emptyNetwork)
        PeerTrust(context).save(pin, peer, null)
        val (_, scope) = onLinkGateway(context)
        val session = ForegroundOverview()
        var attempted = false
        try {
            AndroidPairing(context).serveOverviews(session, open = { mode, local, device, admits, live, respond ->
                if (mode != PairingMode.LAN || local != scope.local || device != scope.device) null else {
                    attempted = true
                    val useActualDevice = InstrumentationRegistry.getArguments().getString("requireOverviewIngressDenied") == "true"
                    val ingress = if (useActualDevice) device else "clover-missing"
                    val fd = Os.socket(OsConstants.AF_INET, OsConstants.SOCK_STREAM, OsConstants.IPPROTO_TCP)
                    try {
                        ParcelFileDescriptor.dup(fd).use {
                            val errno = DescriptorIo.bindIngressInterface(it.fd, ingress)
                            assertTrue("Expected native interface bind/readback to reject ingress", errno != 0)
                            if (useActualDevice) {
                                InstrumentationRegistry.getInstrumentation().addResults(android.os.Bundle().apply {
                                    putInt("overviewIngressBindErrno", errno)
                                })
                            }
                        }
                    } finally { Os.close(fd) }
                    val listener = ScopedRouteListener.openOverview(mode, local, ingress, admits, live, respond)
                    listener?.close()
                    assertNull("Kernel ingress rejection must not leave an unscoped listener", listener)
                    listener
                }
            }) { error("A rejected listener cannot collect hardware") }
            assertTrue(attempted)
            session.setSharing(peer, true)
            assertEquals(OverviewSharing.UNAVAILABLE, session.sharing(peer))
            assertNull(session.token(peer))
        } finally { session.retire()() }
    }

    @Test fun savedLanHostnameTargetsOverviewPortWithoutEnablingTailnetNames() = withFixture { context ->
        val pairing = AndroidPairing(context)
        val route = SavedConnection(PairingMode.LAN, "peer.example.test", 48553)
        val target = requireNotNull(pairing.overviewTarget(route))
        assertEquals(route.host, target.host)
        assertEquals(DeviceOverview.PORT, target.port)
        assertNull(target.address)
        assertNull(pairing.overviewTarget(route.copy(mode = PairingMode.TAILSCALE)))
        val (remote, scope) = onLinkGateway(context)
        val result = pairing.resolveOverviewLan(target, PairingCancellation()) { network, host ->
            assertEquals(route.host, host)
            val offLink = InetAddress.getByAddress(byteArrayOf(8, 8, 8, 8))
            if (network == scope.network) arrayOf(offLink, remote) else arrayOf(offLink)
        }
        assertEquals(remote to scope, result)
        assertThrows(ConnectionUnavailable::class.java) {
            pairing.resolveOverviewLan(route.copy(mode = PairingMode.TAILSCALE).target(), PairingCancellation()) { _, _ ->
                error("A saved Tailscale hostname must not reach DNS")
            }
        }
    }

    private fun onLinkGateway(context: Context): Pair<InetAddress, AutomaticLanPath.Scope> {
        val cm = context.getSystemService(ConnectivityManager::class.java)
        val lan = AutomaticLanPath(cm, PairingVpn(cm))
        // The emulator gate provisions Wi-Fi. Use its actual gateway, not a hard-coded subnet or interface.
        return cm.activeNetwork?.let(cm::getLinkProperties)?.routes.orEmpty()
            .mapNotNull { route -> route.gateway?.let { address -> lan.select(address)?.let { address to it } } }
            .first()
    }

    private fun withFixture(test: (Context) -> Unit) {
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext
        val root = File(app.cacheDir, "overview-route-test-${UUID.randomUUID()}").apply { check(mkdir()) }
        val context = object : ContextWrapper(app) {
            override fun getApplicationContext(): Context = this
            override fun getNoBackupFilesDir(): File = root
        }
        try { test(context) } finally { root.deleteRecursively() }
    }
}
