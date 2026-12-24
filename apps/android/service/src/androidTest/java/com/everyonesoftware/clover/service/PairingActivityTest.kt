package com.everyonesoftware.clover.service

import android.Manifest
import android.accessibilityservice.AccessibilityServiceInfo
import android.animation.ValueAnimator
import android.app.Activity
import android.content.ClipboardManager
import android.content.Context
import android.content.ContextWrapper
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Path
import android.graphics.PathMeasure
import android.graphics.drawable.BitmapDrawable
import android.net.NetworkCapabilities
import android.os.SystemClock
import android.os.ParcelFileDescriptor
import android.os.Build
import android.os.StatFs

import android.system.Os
import android.system.OsConstants.*
import android.system.StructPollfd
import android.view.KeyEvent
import android.view.View
import android.view.ViewGroup
import android.view.WindowManager
import android.view.accessibility.AccessibilityNodeInfo
import android.widget.Button
import android.widget.EditText
import android.widget.ImageButton
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.Switch
import androidx.lifecycle.Lifecycle

import android.widget.TextView
import androidx.core.view.WindowCompat
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.everyonesoftware.clover.service.pairing.AndroidPairing
import com.everyonesoftware.clover.service.pairing.BackgroundAvailabilityService
import com.everyonesoftware.clover.service.pairing.LanAdapter
import com.everyonesoftware.clover.service.pairing.LanDiscoveryInterface
import com.everyonesoftware.clover.service.pairing.LanDiscoveryIssue
import com.everyonesoftware.clover.service.pairing.LanDiscoverySnapshot
import com.everyonesoftware.clover.service.pairing.LanStartupFailure
import com.everyonesoftware.clover.service.pairing.LanStartupStage
import com.everyonesoftware.clover.service.pairing.MdnsBrowseState
import com.everyonesoftware.clover.service.pairing.ManualLanRequest
import com.everyonesoftware.clover.service.pairing.ManualLanStatus
import com.everyonesoftware.clover.service.pairing.ManualLanTarget
import com.everyonesoftware.clover.service.pairing.NearbyLanRequest
import com.everyonesoftware.clover.service.pairing.AutomaticRouteSetup
import com.everyonesoftware.clover.service.pairing.ConnectionRejected
import com.everyonesoftware.clover.service.pairing.ConnectionStore
import com.everyonesoftware.clover.service.pairing.ConnectionUnavailable
import com.everyonesoftware.clover.service.pairing.DeviceIdentity
import com.everyonesoftware.clover.service.pairing.DeviceHardware
import com.everyonesoftware.clover.service.pairing.ForegroundOverview
import com.everyonesoftware.clover.service.pairing.OverviewListener
import com.everyonesoftware.clover.service.pairing.OverviewReply
import com.everyonesoftware.clover.service.pairing.OverviewRecoveryReport
import com.everyonesoftware.clover.service.pairing.RouteHealthResult
import com.everyonesoftware.clover.service.pairing.OverviewRouteEvidence
import com.everyonesoftware.clover.service.pairing.OverviewRouteHealth
import com.everyonesoftware.clover.service.pairing.PairingCancellation
import com.everyonesoftware.clover.service.pairing.PairingChallenge
import com.everyonesoftware.clover.service.pairing.PairingDeclined
import com.everyonesoftware.clover.service.pairing.PairingDevices
import com.everyonesoftware.clover.service.pairing.PairingEnrollment
import com.everyonesoftware.clover.service.pairing.PairingMode
import com.everyonesoftware.clover.service.pairing.PairingPeer
import com.everyonesoftware.clover.service.pairing.PairingTarget
import com.everyonesoftware.clover.service.pairing.PairingTrust
import com.everyonesoftware.clover.service.pairing.PairingUncertain
import com.everyonesoftware.clover.service.pairing.PingProgress
import com.everyonesoftware.clover.service.pairing.PingStatus
import com.everyonesoftware.clover.service.pairing.PeerCandidate
import com.everyonesoftware.clover.service.pairing.PeerIpEditError
import com.everyonesoftware.clover.service.pairing.PeerIpProblem
import com.everyonesoftware.clover.service.pairing.PeerIpRow
import com.everyonesoftware.clover.service.pairing.PeerIpSnapshot
import com.everyonesoftware.clover.service.pairing.PeerLanSession
import com.everyonesoftware.clover.service.pairing.LanDiscoveryMethod
import com.everyonesoftware.clover.service.pairing.SavedConnection
import com.everyonesoftware.clover.service.pairing.emptyNetwork
import com.everyonesoftware.clover.service.pairing.ui.AddDeviceView
import com.everyonesoftware.clover.service.pairing.ui.LocalDeviceSpecs
import com.everyonesoftware.clover.service.pairing.ui.PairingActivity
import com.everyonesoftware.clover.service.pairing.ui.PairingBackend
import com.everyonesoftware.clover.service.pairing.ui.PeerIpActions
import com.everyonesoftware.clover.service.pairing.ui.PairingQrDecoder
import com.everyonesoftware.clover.service.pairing.ui.ThisDeviceView
import com.google.zxing.BarcodeFormat
import com.google.zxing.MultiFormatWriter
import com.google.zxing.BinaryBitmap
import com.google.zxing.DecodeHintType
import com.google.zxing.RGBLuminanceSource
import com.google.zxing.common.HybridBinarizer
import com.google.zxing.qrcode.QRCodeReader
import java.io.IOException
import java.net.InetAddress
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.nio.ByteBuffer
import java.nio.file.Files
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CountDownLatch
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNotSame
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class PairingActivityTest {
    private val instrumentation = InstrumentationRegistry.getInstrumentation()
    private val peer = PairingPeer("Fixture PC", "A".repeat(64), UUID(0, 1))
    private val challenge = PairingChallenge(peer.name, "042719")

    @After fun restoreBackend() {
        try {
            // A production Activity now leaves its service running after the scenario closes.
            // Retire that owner before a different scenario installs a disposable backend.
            val context = instrumentation.targetContext
            context.stopService(Intent(context, BackgroundAvailabilityService::class.java))
            waitFor {
                var stopped = false
                instrumentation.runOnMainSync { stopped = BackgroundAvailabilityService.active == null }
                stopped
            }
        } finally {
            PairingActivity.backendFactory = PairingActivity.productionBackend
        }
    }

    @Test fun thisDeviceOpensLocalSpecsAndReturnsKeyboardFocusToTheDeviceList() {
        fixture(PairingBackend({ listOf(peer) }))
        launch().use { scenario ->
            scenario.awaitText(peer.name)
            instrumentation.sendKeyDownUpSync(KeyEvent.KEYCODE_TAB)
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                val row = root.descendants().singleOrNull { it.isClickable && it.contentDescription == "This Device" }
                assertNotNull("Devices should offer This Device before paired peers", row)
                assertTrue(root.descendants().toList().indexOf(row) <
                    root.descendants().toList().indexOf(root.views<TextView>().single { it.text == peer.name }))
                assertTrue(row!!.requestFocus())
            }
            instrumentation.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER)
            scenario.awaitText("Internal storage")
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                val memory = android.app.ActivityManager.MemoryInfo().also {
                    activity.getSystemService(android.app.ActivityManager::class.java).getMemoryInfo(it)
                }
                val total = StatFs(activity.filesDir.absolutePath).totalBytes
                assertTrue(root.hasText(Build.MODEL))
                assertTrue(root.hasText("Processor & memory"))
                assertTrue(root.hasText(binarySize(memory.totalMem)))
                assertTrue(root.views<TextView>().any { it.text.contains(binarySize(total)) })
                assertTrue(root.hasText("Wi-Fi capability"))
                assertTrue(root.hasText("Wi-Fi connection"))
                assertFalse(root.hasText("Sample device readings"))
                assertEquals("Back to devices", root.findFocus().contentDescription)
                assertFalse(root.views<TextView>().single { it.text == "Display resolution" }.isShown)
            }
            scenario.click("More system specs")
            scenario.onActivity { assertTrue(it.window.decorView.views<TextView>().single { view ->
                view.text == "Display resolution"
            }.isShown) }
            instrumentation.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER)
            scenario.awaitText(peer.name)
            scenario.onActivity { activity ->
                assertEquals("This Device", activity.window.decorView.findFocus().contentDescription)
            }
            scenario.tap("This Device")
            scenario.awaitText("Internal storage")
            instrumentation.sendKeyDownUpSync(KeyEvent.KEYCODE_BACK)
            scenario.awaitText(peer.name)
            scenario.onActivity { assertFalse(it.window.decorView.hasText("Internal storage")) }
        }
    }

    @Test fun verifiedIntroducedDeviceOffersPairInTheRealDevicesList() {
        val introduced = com.everyonesoftware.clover.service.pairing.LearnedPairedDevice("C".repeat(64), "Introduced fixture", true, "TOWER")
        val completed = java.util.concurrent.atomic.AtomicBoolean()
        val ordinary = PairingPeer(introduced.name, introduced.pin, UUID(0, 0))
        val overviews = LinkedBlockingQueue<ForegroundOverview>()
        fixture(PairingBackend({ if (completed.get()) listOf(peer, ordinary) else listOf(peer) },
            serveOverview = { overviews.add(it) },
            startPairedLan = { _, changed, approval ->
                changed(listOf(introduced))
                object : com.everyonesoftware.clover.service.pairing.PairedLanSurface {
                    override fun close() = Unit
                    override fun pair(pin: String, attempt: PairingCancellation) {
                        assertEquals(introduced.pin, pin)
                        if (approval.confirm(attempt, PairingChallenge(introduced.name, challenge.code))) {
                            completed.set(true)
                            attempt.markEnrollmentConfirmed()
                        }
                    }
                }
            }))
        launch().use { scenario ->
            scenario.awaitText(introduced.name)
            val before = checkNotNull(overviews.poll(10, TimeUnit.SECONDS))
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertTrue(root.hasText("Pair"))
                assertTrue(root.hasText("Direct LAN connection verified"))
                assertTrue(root.hasText("Introduced by TOWER"))
                assertFalse(root.hasText("Not directly paired"))
            }
            waitFor {
                var focused = false
                scenario.onActivity { activity -> focused = activity.hasWindowFocus() }
                focused
            }
            instrumentation.sendKeyDownUpSync(KeyEvent.KEYCODE_TAB)
            scenario.onActivity { activity ->
                val row = activity.window.decorView.descendants().single { it.contentDescription == introduced.name }
                assertTrue(row.requestFocus())
            }
            instrumentation.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER)
            scenario.onActivity { activity ->
                assertEquals("Back to devices", activity.window.decorView.findFocus().contentDescription)
            }
            instrumentation.sendKeyDownUpSync(KeyEvent.KEYCODE_BACK)
            scenario.awaitText(introduced.name)
            scenario.onActivity { activity ->
                assertEquals(introduced.name, activity.window.decorView.findFocus().contentDescription)
            }
            scenario.tap(introduced.name)
            scenario.onActivity { activity ->
                val pair = activity.window.decorView.views<Button>().last { it.text == "Pair" }
                assertTrue(pair.isEnabled && pair.performClick())
            }
            waitFor { popupTextContains("0 4 2 7 1 9") }
            assertFalse(completed.get())
            clickPopup("Codes match")
            scenario.awaitText("Couldn’t retrieve hardware details.")
            assertTrue(completed.get())
            val after = checkNotNull(overviews.poll(10, TimeUnit.SECONDS))
            assertFalse(before.isOpen)
            assertTrue(after.isOpen)
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertFalse(root.hasText("Pair"))
                assertFalse(root.hasText("Introduced by TOWER"))
                assertFalse("Direct pairing should replace the introduced UI without a routine notice",
                    root.hasText(activity.getString(R.string.pairing_success)))
            }
        }
    }

    @Test fun pairedDeviceOpensItsOwnOverviewAndRoutes() {
        val other = PairingPeer("Other device", "B".repeat(64), UUID(0, 0))
        val route = SavedConnection(PairingMode.LAN, "192.168.20.7", 48555)
        val endpoint = "192.168.20.7:48555"
        val result = "Verified via Local network (LAN) · $endpoint."
        fixture(PairingBackend(list = { listOf(peer, other) }, routes = { selected ->
            listOf(if (selected == peer) route else SavedConnection(PairingMode.LAN, "192.168.20.8", 48555))
        }, check = { selected, _ ->
            assertEquals(peer, selected)
            route
        }))
        launch().use { scenario ->
            scenario.awaitText(peer.name)
            scenario.tap(peer.name)
            scenario.awaitText("Couldn’t retrieve hardware details.")
            scenario.awaitText(endpoint)
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertFalse(root.hasText("Internal storage"))
                assertFalse(root.hasText("192.168.20.8:48555"))
            }
            scenario.click("Test")
            scenario.awaitText(result)
            var wide = false
            var resultInOverview = false
            scenario.onActivity { activity ->
                wide = activity.resources.configuration.screenWidthDp >= 760
                resultInOverview = activity.window.decorView.views<ThisDeviceView>().single().hasText(result)
            }
            if (!wide) scenario.tap("Back to devices")
            scenario.awaitText(other.name)
            scenario.tap(other.name)
            scenario.awaitText("192.168.20.8:48555")
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertFalse("The previous peer’s check result survived the switch", root.hasText(result))
                assertFalse("The previous peer’s endpoint survived the switch",
                    root.views<TextView>().any { endpoint in it.text.toString() })
            }
            assertTrue("The check result belongs in the selected peer’s overview", resultInOverview)
            scenario.tap("Back to devices")
            scenario.awaitText(peer.name)
            scenario.tap(peer.name)
            scenario.awaitText(endpoint)
            scenario.onActivity { assertFalse(it.window.decorView.hasText(result)) }
        }
    }

    @Test fun pairedOverviewHasNoSharingControlEvenWhenResponderStartupFails() {
        val attempted = CountDownLatch(1)
        fixture(PairingBackend(list = { listOf(peer) }, serveOverview = {
            attempted.countDown()
            throw IOException("Fixture responder failed to open")
        }))
        launch().use { scenario ->
            assertTrue(attempted.await(10, TimeUnit.SECONDS))
            scenario.awaitText(peer.name)
            scenario.tap(peer.name)
            scenario.awaitText("Couldn’t retrieve hardware details.")
            scenario.onActivity { activity ->
                val root = activity.window.decorView.views<ThisDeviceView>().single()
                assertFalse(root.hasText("Share with this device"))
                assertTrue("No hardware sharing control should be shown", root.views<Switch>().isEmpty())
            }
        }
    }

    @Test fun peerHardwareIsFreshAndServingFollowsForegroundInsteadOfSelection() {
        val other = PairingPeer("Other device", "B".repeat(64), emptyNetwork)
        val entered = LinkedBlockingQueue<PairingCancellation>()
        val serves = LinkedBlockingQueue<Pair<ForegroundOverview, OverviewListener>>()
        val late = CountDownLatch(1)
        val replies = LinkedBlockingQueue<OverviewReply>().apply {
            add(OverviewReply.SharingOff)
            add(OverviewReply.Snapshot(DeviceHardware(model = "Fixture model", processor = "Fixture CPU",
                logicalProcessors = 5, storageTotal = 4_000_000, storageFree = 2_000_000, ramBytes = 8_000_000,
                sensors = listOf("Fixture sensor"))))
        }
        fixture(PairingBackend(list = { listOf(peer, other) },
            routes = { listOf(SavedConnection(PairingMode.LAN, "192.168.20.7", 48555)) },
            serveOverview = { session ->
                val closed = java.util.concurrent.CompletableFuture<Unit>()
                val listener = OverviewListener(closed) { closed.complete(Unit) }
                session.own(listener)
                serves.add(session to listener)
            }, requestOverview = { selected, cancel ->
                if (selected == other) throw ConnectionUnavailable()
                entered.add(cancel)
                replies.poll() ?: run {
                    check(late.await(15, TimeUnit.SECONDS))
                    OverviewReply.Snapshot(DeviceHardware(model = "Retired model"))
                }
            }))
        launch().use { scenario ->
            try {
                val (session, listener) = checkNotNull(serves.poll(10, TimeUnit.SECONDS))
                scenario.onActivity { activity ->
                    assertTrue(activity.window.decorView.views<ThisDeviceView>().isEmpty())
                }
                assertTrue(session.isOpen)
                assertFalse(listener.finished.isDone)
                scenario.awaitText(peer.name)
                scenario.tap(peer.name)
                scenario.awaitText("Hardware sharing is off on this device.")
                assertNotNull(entered.poll(10, TimeUnit.SECONDS))
                scenario.click("Retry hardware details")
                scenario.awaitText("Hardware details read just now")
                scenario.awaitText("Fixture CPU")
                scenario.awaitText("Internal storage")
                scenario.awaitText(binarySize(8_000_000))
                scenario.click("Sensors\n1 reported sensor")
                scenario.awaitText("Fixture sensor")
                assertNotNull(entered.poll(10, TimeUnit.SECONDS))
                scenario.tap("Back to devices")
                scenario.awaitText(peer.name)
                scenario.tap(peer.name)
                scenario.awaitText("Getting current hardware details…")
                val request = checkNotNull(entered.poll(10, TimeUnit.SECONDS))
                scenario.tap("Back to devices")
                waitFor {
                    var closed = false
                    scenario.onActivity { closed = it.window.decorView.views<ThisDeviceView>().isEmpty() }
                    closed
                }
                assertThrows(java.util.concurrent.CancellationException::class.java) { request.check() }
                scenario.awaitText(other.name)
                scenario.tap(other.name)
                scenario.awaitText("Couldn’t retrieve hardware details.")
                scenario.awaitText("192.168.20.7:48555")
                late.countDown()
                scenario.onActivity { activity ->
                    val root = activity.window.decorView
                    assertFalse(root.hasText("Retired model"))
                    assertFalse(root.hasText("Fixture CPU"))
                    assertTrue(root.views<Switch>().isEmpty())
                }
                assertTrue(session.isOpen)
                assertFalse(listener.finished.isDone)
                assertTrue("Switching peers must not restart serving", serves.isEmpty())
                scenario.moveToState(Lifecycle.State.CREATED)
                assertFalse(session.isOpen)
                listener.finished.get(10, TimeUnit.SECONDS)
                scenario.moveToState(Lifecycle.State.RESUMED)
                val (reopened, reopenedListener) = checkNotNull(serves.poll(10, TimeUnit.SECONDS))
                assertNotSame(session, reopened)
                assertTrue(reopened.isOpen)
                // AndroidX returns from its temporary activity before the window transition settles.
                // Exercise the actual Back control without the shell coordinate race after resume.
                // The earlier Back presses in this test still exercise touch input.
                scenario.click("Back to devices")
                scenario.awaitText(peer.name)
                scenario.onActivity { assertTrue(it.window.decorView.views<ThisDeviceView>().isEmpty()) }
                scenario.click("Settings")
                scenario.awaitText("Settings")
                assertFalse(reopened.isOpen)
                reopenedListener.finished.get(10, TimeUnit.SECONDS)
            } finally {
                late.countDown()
            }
        }
    }

    @Test fun routesKeepTheSnapshotTransportAndNetworkChangesCoalesce() {
        val scopeChanged = java.util.concurrent.atomic.AtomicReference<() -> Unit>()
        val scopes = LinkedBlockingQueue<ForegroundOverview>()
        val requests = LinkedBlockingQueue<ForegroundOverview>()
        val firstChecking = CountDownLatch(1)
        val finish = CountDownLatch(1)
        val lan = SavedConnection(PairingMode.LAN, "192.168.30.7", 48556)
        val alternate = lan.copy(host = "192.168.30.9")
        val second = lan.copy(host = "192.168.30.8")
        val snapshot = OverviewReply.Snapshot(DeviceHardware(model = "Recovery fixture"))
        fixture(PairingBackend(list = { listOf(peer) }, watchOverviewNetworks = { listener ->
            scopeChanged.set(listener)
            AutoCloseable { scopeChanged.set(null) }
        }, serveOverview = { scopes.add(it) }, recoverOverview = { _, session, cancel, report ->
            requests.add(session)
            if (firstChecking.count == 0L) {
                report(OverviewRecoveryReport(snapshot, second, listOf(OverviewRouteEvidence(second, OverviewRouteHealth.VERIFIED)), false))
            } else {
                val evidence = listOf(OverviewRouteEvidence(lan, OverviewRouteHealth.UNAVAILABLE),
                    OverviewRouteEvidence(alternate, OverviewRouteHealth.VERIFIED), OverviewRouteEvidence(second, OverviewRouteHealth.SEARCHING))
                report(OverviewRecoveryReport(snapshot, alternate, evidence, true))
                firstChecking.countDown()
                check(finish.await(15, TimeUnit.SECONDS))
                cancel.check()
                report(OverviewRecoveryReport(snapshot, alternate, evidence.dropLast(1) +
                    OverviewRouteEvidence(second, OverviewRouteHealth.VERIFIED), false))
            }
        }))
        launch().use { scenario ->
            val first = checkNotNull(scopes.poll(10, TimeUnit.SECONDS))
            scenario.awaitText(peer.name)
            scenario.tap(peer.name)
            assertSame(first, requests.poll(10, TimeUnit.SECONDS))
            assertTrue(firstChecking.await(10, TimeUnit.SECONDS))
            try {
                scenario.awaitText("Route used: Local network (LAN) · ${alternate.host}")
                scenario.awaitText("Connection lost.")
                scenario.awaitText("Checking connection…")
                scenario.onActivity { activity ->
                    val root = activity.window.decorView
                    assertFalse(root.hasText("These routes are from this device to ${peer.name}."))
                    assertFalse(root.hasText("Saved routes don’t indicate whether this device is online."))
                    val retry = root.views<Button>().single { it.contentDescription == "Retry routes" }
                    val edge = (48 * retry.resources.displayMetrics.density + .5f).toInt()
                    assertEquals(edge, retry.width)
                    assertEquals(edge, retry.height)
                    assertEquals("Retry routes", retry.tooltipText)
                    assertTrue(retry.text.isEmpty())
                    val loss = root.views<TextView>().single { it.text == "Connection lost." }
                    assertTrue(generateSequence(loss as View) { it.parent as? View }
                        .all { it.accessibilityLiveRegion == View.ACCESSIBILITY_LIVE_REGION_NONE })
                }
                finish.countDown()
                waitFor {
                    var ready = false
                    scenario.onActivity { ready = it.window.decorView.views<Button>().any { b -> b.contentDescription == "Retry routes" && b.isEnabled } }
                    ready
                }
                scenario.awaitText("Route used: Local network (LAN) · ${alternate.host}")
                repeat(4) { scopeChanged.get().invoke() }
                val rebound = checkNotNull(scopes.poll(10, TimeUnit.SECONDS))
                assertFalse(first.isOpen)
                assertSame(rebound, requests.poll(10, TimeUnit.SECONDS))
                scenario.awaitText("Route used: Local network (LAN) · ${second.host}")
                scenario.click("Retry routes")
                assertSame(rebound, requests.poll(10, TimeUnit.SECONDS))
                assertTrue(scopes.isEmpty())
                scenario.tap("Back to devices")
                scenario.click("Settings")
                assertFalse(rebound.isOpen)
                assertNull(scopeChanged.get())
            } finally { finish.countDown() }
        }
    }

    @Test fun pingOpensFromNetworkWithoutReplacingRouteRetry() {
        val started = java.util.concurrent.atomic.AtomicInteger()
        val retired = LinkedBlockingQueue<Int>()
        val enrollment = PairingEnrollment(peer, "BC".repeat(32), UUID(0, 7))
        val ips = AtomicReference(emptyList<PeerIpRow>())
        val actions = PeerIpActions({ selected -> assertEquals(peer, selected); PeerIpSnapshot(enrollment, ips.get()) },
            { selected, old, new, scope, cancel ->
                assertEquals(enrollment, selected)
                assertTrue(scope.isOpen)
                cancel.check()
                if (new == "192.168.1.43") throw PeerIpEditError(PeerIpProblem.REJECTED)
                ips.updateAndGet { list -> list.filterNot { it.host == old } + listOfNotNull(new?.let { PeerIpRow(it, true) }) }
                PeerIpSnapshot(enrollment, ips.get())
            })
        fixture(PairingBackend(list = { listOf(peer) }, managedHealth = true, peerIps = actions, ping = { selected, _, cancel, report ->
            assertEquals(peer, selected)
            val run = started.incrementAndGet()
            if (run == 1) report(PingProgress(emptyList(), PingStatus.NO_ROUTE)) else {
                if (run == 2) report(PingProgress(listOf(4_000_000L, 5_000_000L, null, 6_000_000L, 7_000_000L, null), PingStatus.RUNNING))
                try { cancel.await(CompletableFuture<Unit>()) } catch (_: java.util.concurrent.CancellationException) {
                    // A worker returning after retirement must not update a stopped/replacement sheet.
                    report(PingProgress(listOf(999_000_000L), PingStatus.COMPLETE))
                    retired.add(run)
                }
            }
        }))
        val automation = instrumentation.uiAutomation
        fun capture(name: String) {
            if (InstrumentationRegistry.getArguments().getString("capturePeerPing") != "true") return
            instrumentation.waitForIdleSync()
            SystemClock.sleep(250) // Give the compositor time to present the already-verified state.
            val screenshot = checkNotNull(automation.takeScreenshot())
            java.io.File(instrumentation.targetContext.cacheDir, name).outputStream().use {
                check(screenshot.compress(Bitmap.CompressFormat.PNG, 100, it))
            }
            screenshot.recycle()
        }
        launch().use { scenario ->
            scenario.awaitText(peer.name)
            scenario.tap(peer.name)
            scenario.awaitText("Network")
            capture("clover-ping-cards.png")
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                val retry = root.views<Button>().single { it.contentDescription == "Retry routes" }
                val pulse = root.views<Button>().singleOrNull { it.contentDescription == "Ping ${peer.name}" }
                val add = root.views<Button>().singleOrNull { it.contentDescription == "Add IP address" }
                assertNotNull("An offline paired peer must have Add IP address", add)
                val toolbar = checkNotNull(add).parent as LinearLayout
                assertTrue(toolbar.indexOfChild(add) < toolbar.indexOfChild(pulse))
                assertTrue(toolbar.indexOfChild(pulse) < toolbar.indexOfChild(retry))
                assertNotNull("A paired device needs a Ping shortcut in Network", pulse)
                checkNotNull(pulse)
                val edge = (48 * pulse.resources.displayMetrics.density + .5f).toInt()
                assertEquals(edge, pulse.width)
                assertEquals(edge, pulse.height)
                assertEquals(pulse.contentDescription, pulse.tooltipText)
                assertTrue((pulse.parent as View).hasText("Network"))
                assertTrue((retry.parent as View).hasText("Network"))
                pulse.performClick()
            }
            waitFor { popupNode("Start") != null && popupTextContains("Ping ${peer.name}") && popupTextContains("Direct LAN") }
            assertFalse(popupTextContains("VPN"))
            assertEquals(0, started.get())
            clickPopup("Start")
            waitFor { popupTextContains("No verified saved LAN route") && popupNode("Start") != null }
            clickPopup("Start")
            waitFor { popupTextContains("No reply") && popupTextContains("33%") && popupNode("Stop") != null }
            assertTrue(checkNotNull(automation.rootInActiveWindow).findNodes().any {
                it.contentDescription?.toString()?.startsWith("Round-trip chart, first to latest:") == true &&
                    it.contentDescription?.contains("No reply") == true && it.contentDescription?.contains("4") == true
            })
            capture("clover-ping-sheet.png")
            clickPopup("Stop")
            assertEquals(2, retired.poll(5, TimeUnit.SECONDS))
            waitFor { popupNode("Stopped") != null && popupNode("Start") != null }
            assertFalse(popupTextContains("999"))
            clickPopup("Start")
            waitFor { started.get() == 3 && popupNode("Stop") != null }
            waitFor {
                automation.rootInActiveWindow?.findNodes()
                    ?.firstOrNull { it.contentDescription == "Close ping" }
                    ?.performAction(AccessibilityNodeInfo.ACTION_CLICK) == true
            }
            assertEquals(3, retired.poll(5, TimeUnit.SECONDS))
            waitFor { !popupTextContains("Latest round trip") }
            scenario.click("Ping ${peer.name}")
            clickPopup("Start")
            waitFor { started.get() == 4 }
            scenario.moveToState(Lifecycle.State.CREATED)
            assertEquals(4, retired.poll(5, TimeUnit.SECONDS))
            scenario.moveToState(Lifecycle.State.RESUMED)
            waitFor { !popupTextContains("Latest round trip") }
            scenario.awaitText("No saved IP addresses")
            scenario.click("Add IP address")
            fun input(value: String) = waitFor {
                automation.rootInActiveWindow?.findNodes()?.firstOrNull { it.isEditable }?.performAction(
                    AccessibilityNodeInfo.ACTION_SET_TEXT, android.os.Bundle().apply {
                        putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, value)
                    }) == true
            }
            input("192.168.1.42:48556")
            clickPopup("Verify and save")
            waitFor { popupTextContains("without a hostname or port") }
            capture("clover-ip-editor-inline-error.png")
            assertTrue(ips.get().isEmpty())
            input("192.168.1.42")
            clickPopup("Verify and save")
            scenario.awaitText("192.168.1.42")
            scenario.awaitText("Manual")
            scenario.click("Edit 192.168.1.42")
            input("192.168.1.43")
            clickPopup("Verify and save")
            waitFor { popupTextContains("belongs to the paired device") }
            assertEquals(listOf(PeerIpRow("192.168.1.42", true)), ips.get())
            input("192.168.1.44")
            clickPopup("Verify and save")
            scenario.awaitText("192.168.1.44")
            scenario.click("Remove 192.168.1.44")
            waitFor { popupTextContains("stays paired") }
            clickPopup("Cancel")
            assertEquals(listOf(PeerIpRow("192.168.1.44", true)), ips.get())
            scenario.click("Remove 192.168.1.44")
            clickPopup("Remove")
            scenario.awaitText("No saved IP addresses")
            assertTrue(ips.get().isEmpty())
        }
    }

    @Test fun managedOverviewShowsSnapshotBeforeProbesFinishAndRejectsRetiredSelection() {
        val partial = CountDownLatch(1)
        val releaseFirst = CountDownLatch(1)
        val reopened = CountDownLatch(1)
        val releaseReopened = CountDownLatch(1)
        val reads = java.util.concurrent.atomic.AtomicInteger()
        val route = SavedConnection(PairingMode.LAN, "192.168.30.7", 48556)
        val other = route.copy(host = "192.168.30.8")
        fun snapshot(path: SavedConnection, model: String, searching: Boolean = false) = RouteHealthResult(path, null,
            listOf(OverviewRouteEvidence(path, OverviewRouteHealth.VERIFIED)) +
                if (searching) listOf(OverviewRouteEvidence(other, OverviewRouteHealth.SEARCHING)) else emptyList(),
            OverviewReply.Snapshot(DeviceHardware(model = model)), searching)
        fixture(PairingBackend(list = { listOf(peer) }, managedHealth = true, serveOverview = { scope ->
            scope.routeHealth.start(peer.fingerprint) { attempt, _, publish ->
                if (!attempt.overview) {
                    publish(RouteHealthResult(route, null, listOf(OverviewRouteEvidence(route, OverviewRouteHealth.VERIFIED))))
                } else if (reads.incrementAndGet() == 1) {
                    publish(snapshot(route, "Early hardware", searching = true))
                    partial.countDown()
                    check(releaseFirst.await(15, TimeUnit.SECONDS))
                    publish(snapshot(route, "Retired hardware", searching = true))
                    publish(snapshot(route, "Retired hardware"))
                } else {
                    reopened.countDown()
                    check(releaseReopened.await(15, TimeUnit.SECONDS))
                    publish(snapshot(other, "Current hardware"))
                }
            }
            scope.routeHealth.ready()
        }))
        launch().use { scenario ->
            try {
                scenario.awaitText(peer.name)
                scenario.tap(peer.name)
                assertTrue(partial.await(10, TimeUnit.SECONDS))
                scenario.awaitText("Early hardware")
                scenario.awaitText("Route used: Local network (LAN) · ${route.host}")
                scenario.awaitText("Checking connection…")
                scenario.tap("Back to devices")
                scenario.tap(peer.name)
                assertEquals(1L, reopened.count)
                releaseFirst.countDown()
                assertTrue(reopened.await(10, TimeUnit.SECONDS))
                scenario.onActivity { activity ->
                    assertFalse(activity.window.decorView.hasText("Retired hardware"))
                    assertFalse(activity.window.decorView.hasText("Early hardware"))
                }
                releaseReopened.countDown()
                scenario.awaitText("Current hardware")
                scenario.awaitText("Route used: Local network (LAN) · ${other.host}")
            } finally {
                releaseFirst.countDown()
                releaseReopened.countDown()
            }
        }
    }

    private fun binarySize(bytes: Long): String {
        val gib = bytes >= (1L shl 30)
        val scale = if (gib) 1L shl 30 else 1L shl 20
        val number = java.text.NumberFormat.getNumberInstance().apply { maximumFractionDigits = 1 }.format(bytes.toDouble() / scale)
        return "$number ${if (gib) "GiB" else "MiB"}"
    }

    @Test fun routeResultStaysOnDevicesWhenOriginOverviewCannotReopen() {
        val other = PairingPeer("Other device", "B".repeat(64), UUID(0, 0))
        val route = SavedConnection(PairingMode.LAN, "192.168.20.7", 48555)
        val result = "Verified via Local network (LAN) · 192.168.20.7:48555."
        val fallback = "${peer.name}: $result"
        // Exercise a failed read, a successful read without the peer, and a local tap before readback.
        for (readback in listOf("failed", "missing", "local")) {
            val checked = CountDownLatch(1)
            val release = CountDownLatch(1)
            fixture(PairingBackend(list = {
                if (checked.count != 0L) listOf(peer, other) else when (readback) {
                    "failed" -> throw IOException("Fixture list failure")
                    "missing" -> listOf(other)
                    else -> {
                        check(release.await(15, TimeUnit.SECONDS))
                        listOf(peer, other)
                    }
                }
            }, routes = { selected -> if (selected == peer) listOf(route) else emptyList() }, check = { selected, _ ->
                assertEquals(peer, selected)
                checked.countDown()
                route
            }))
            launch().use { scenario ->
                try {
                    scenario.awaitText(peer.name)
                    scenario.tap(peer.name)
                    scenario.awaitText("192.168.20.7:48555")
                    scenario.click("Test")
                    when (readback) {
                        "failed" -> scenario.awaitText(instrumentation.targetContext.getString(R.string.pairing_list_failed))
                        "missing" -> scenario.awaitText(other.name)
                        else -> {
                            scenario.awaitText("Checking paired devices…")
                            scenario.awaitText(fallback)
                            scenario.tap("This Device")
                            scenario.awaitText("Internal storage")
                            scenario.onActivity { activity ->
                                val local = activity.window.decorView.views<ThisDeviceView>().single()
                                assertFalse(local.hasText(fallback))
                                assertFalse(local.hasText(result))
                            }
                            instrumentation.sendKeyDownUpSync(KeyEvent.KEYCODE_BACK)
                            scenario.awaitText("Checking paired devices…")
                            scenario.awaitText(fallback)
                            release.countDown()
                            scenario.awaitText(peer.name)
                        }
                    }
                    scenario.onActivity { activity ->
                        val root = activity.window.decorView
                        assertTrue("Missing peer-labeled result after $readback readback", root.hasText(fallback))
                        assertFalse("Unexpected overview after $readback readback", root.views<ThisDeviceView>().any())
                    }
                    if (readback != "failed") {
                        scenario.tap(other.name)
                        scenario.awaitText("Couldn’t retrieve hardware details.")
                        scenario.onActivity { activity ->
                            val root = activity.window.decorView
                            assertFalse(root.hasText(fallback))
                            assertFalse(root.hasText(result))
                        }
                    }
                } finally {
                    release.countDown()
                }
            }
        }
    }

    @Test fun thisDeviceDistinguishesUnavailableNetworkReadingsFromDisconnection() {
        val context = instrumentation.targetContext
        val baseline = LocalDeviceSpecs.read(context, null)
        val wifi = LocalDeviceSpecs.LinkCapabilities(NetworkCapabilities.TRANSPORT_WIFI, "5 GHz")
        val other = LocalDeviceSpecs.LinkCapabilities(null, null)
        val knownAddress = InetAddress.getByName("192.0.2.5")

        instrumentation.runOnMainSync {
            val view = ThisDeviceView(context, columns = false) {}
            fun show(vararg readings: Pair<LocalDeviceSpecs.LinkCapabilities?, List<InetAddress>?>) {
                val links = LocalDeviceSpecs.readLinks(readings.asList(), { it.first }, { it.second })
                view.show(baseline.copy(links = links))
            }
            fun field(name: String, expected: String) {
                val text = view.views<TextView>().map { it.text.toString() }.toList()
                val index = text.indexOf(name)
                assertTrue("Missing field: $name", index >= 0)
                assertEquals(name, expected, text.getOrNull(index + 1))
            }

            show(null to null)
            for (name in listOf("Wi-Fi connection", "Wi-Fi IPv4", "Wi-Fi IPv6", "Connected band", "VPN")) {
                field(name, "Unavailable")
            }

            show(null to null, wifi to null, wifi to listOf(knownAddress))
            field("Wi-Fi connection", "Connected")
            field("Wi-Fi IPv4", "192.0.2.5")
            field("Connected band", "5 GHz")
            field("VPN", "Unavailable")

            show(other to null)
            field("Wi-Fi connection", "Not connected")
            field("VPN", "Not connected")

            show()
            field("Wi-Fi connection", "Not connected")
            view.show(baseline.copy(links = null))
            field("Wi-Fi connection", "Unavailable")
        }
    }

    @Test fun localNetworkSearchDrawsOneMovingBorderSegmentOrASteadyOutline() {
        fun shell(command: String) = ParcelFileDescriptor.AutoCloseInputStream(
            instrumentation.uiAutomation.executeShellCommand(command)
        ).bufferedReader().use { it.readText().trim() }

        val setting = "global animator_duration_scale"
        val originalScale = shell("settings get $setting")
        fun setAnimations(enabled: Boolean) {
            shell("settings put $setting ${if (enabled) 1 else 0}")
            waitFor { ValueAnimator.areAnimatorsEnabled() == enabled }
        }

        fixture(PairingBackend({ emptyList() }))
        try {
            launch().use { scenario ->
                setAnimations(true)
                lateinit var screen: AddDeviceView
                lateinit var glyph: ImageView
                scenario.onActivity { activity ->
                    val content = LinearLayout(activity).apply { orientation = LinearLayout.VERTICAL }
                    screen = AddDeviceView(activity, content, {}, {}, {}, {}, {})
                    activity.setContentView(content)
                    val title = content.views<TextView>().single { it.text == activity.getString(R.string.pairing_local_network) }
                    glyph = ((title.parent.parent) as ViewGroup).getChildAt(0) as ImageView
                }
                waitFor {
                    var laidOut = false
                    scenario.onActivity { laidOut = glyph.width > 0 }
                    laidOut
                }
                fun capture(): Bitmap {
                    lateinit var frame: Bitmap
                    scenario.onActivity {
                        frame = Bitmap.createBitmap(glyph.width, glyph.height, Bitmap.Config.ARGB_8888)
                        glyph.draw(Canvas(frame))
                    }
                    return frame
                }
                val idle = capture()
                val density = instrumentation.targetContext.resources.displayMetrics.density
                val contour = PathMeasure(Path().apply {
                    addRoundRect(density, density, idle.width - density, idle.height - density,
                        6 * density, 6 * density, Path.Direction.CW)
                }, false)
                val accent = 0xFFA9E0C9.toInt()
                val position = FloatArray(2)
                fun strengths(frame: Bitmap) = List(100) { index ->
                    contour.getPosTan(index * contour.length / 100, position, null)
                    val x = position[0].toInt()
                    val y = position[1].toInt()
                    val base = Color.green(idle.getPixel(x, y))
                    // Read the native border pixels against the idle tile, allowing for antialiasing.
                    (Color.green(frame.getPixel(x, y)) - base).toFloat() / (Color.green(accent) - base)
                }
                fun centerMatchesIdle(frame: Bitmap) {
                    for (y in frame.height / 4 until 3 * frame.height / 4) {
                        for (x in frame.width / 4 until 3 * frame.width / 4) {
                            assertEquals("The search glyph must not move or change color", idle.getPixel(x, y), frame.getPixel(x, y))
                        }
                    }
                }

                val searching = LanDiscoverySnapshot(scanning = true, requestsSent = 1)
                scenario.onActivity { screen.update(searching, emptyList()) }
                val moving = capture()
                val samples = strengths(moving)
                val bright = samples.map { it >= .72f }
                assertTrue("Expected a solid bright segment near 24% of the rounded border: ${bright.count { it }} samples",
                    bright.count { it } in 20..29)
                assertEquals("Expected one connected bright segment", 1,
                    bright.indices.count { bright[it] && !bright[(it + bright.lastIndex) % bright.size] })
                assertTrue("Expected a dim accent track around the rest of the border",
                    samples.count { it >= .08f && it <= .27f } >= 65)
                centerMatchesIdle(moving)
                waitFor {
                    val frame = capture()
                    centerMatchesIdle(frame)
                    strengths(frame).map { it >= .72f } != bright
                }

                setAnimations(false)
                scenario.onActivity { screen.update(searching, emptyList()) }
                val steady = capture()
                assertTrue("Reduced motion should draw a full bright outline", strengths(steady).all { it >= .72f })
                centerMatchesIdle(steady)
                assertTrue("The reduced-motion outline should not move", capture().sameAs(steady))
                scenario.onActivity { screen.lock(R.string.pairing_request_sent) }
                assertTrue("Leaving active search should remove the entire outline", capture().sameAs(idle))
            }
        } finally {
            if (originalScale == "null") shell("settings delete $setting")
            else shell("settings put $setting $originalScale")
        }
    }

    @Test fun devicesUsesTheCloverServicePalette() {
        fixture(PairingBackend({ listOf(peer) }))
        launch().use { scenario ->
            scenario.awaitText("Fixture PC")
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                val pixel = Bitmap.createBitmap(1, 1, Bitmap.Config.ARGB_8888)
                try {
                    root.background.draw(Canvas(pixel))
                    assertEquals(Color.parseColor("#202C35"), pixel.getPixel(0, 0))
                } finally {
                    pixel.recycle()
                }
                val title = root.views<TextView>().single { it.text.toString() == "Devices" }
                assertEquals(Color.parseColor("#EAF3F8"), title.currentTextColor)
            }
            scenario.click(peer.name)
            scenario.awaitText("Saved connections")
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                val add = root.views<Button>().single { it.contentDescription == "Add connection" }
                assertFalse(root.hasText("Test"))
                assertSame(root.views<TextView>().single { it.text.toString() == "Saved connections" }.parent, add.parent)
                assertEquals(Color.parseColor("#E0F7EE"), add.currentTextColor)
                val fill = Bitmap.createBitmap(1, 1, Bitmap.Config.ARGB_8888)
                try {
                    val canvas = Canvas(fill)
                    canvas.translate(-add.width / 2f, -add.height / 2f)
                    add.background.draw(canvas)
                    assertEquals(Color.parseColor("#2A4645"), fill.getPixel(0, 0))
                } finally {
                    fill.recycle()
                }
                val systemBars = WindowCompat.getInsetsController(activity.window, root)
                assertFalse(systemBars.isAppearanceLightStatusBars)
                assertFalse(systemBars.isAppearanceLightNavigationBars)
            }
        }
    }

    @Test fun pairedDeviceOffersAddingAConnectionWithoutPairingAgain() {
        fixture(PairingBackend({ listOf(peer) }))
        launch().use { scenario ->
            scenario.awaitText("Fixture PC")
            scenario.onActivity { activity ->
                assertFalse(activity.window.decorView.hasText("Enter address manually"))
                assertFalse(activity.window.decorView.hasText("Scan QR code"))
            }
            scenario.click(peer.name)
            scenario.click("Add connection")
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertEquals(2, root.views<EditText>().size)
                assertTrue(root.views<android.widget.RadioButton>().isEmpty())
            }
            scenario.awaitText("Save connection")
        }
    }

    @Test fun unreadableNearbyTrustDoesNotHideLegacyConnections() {
        val route = SavedConnection(PairingMode.LAN, "192.168.20.7", 48555)
        fixture(PairingBackend(list = { listOf(peer) }, routes = { assertEquals(peer, it); listOf(route) },
            listDevices = { PairingDevices(listOf(peer), peerStoreUnavailable = true) }))
        launch().use { scenario ->
            scenario.awaitText("Couldn’t read nearby pairings. Previously saved connections are still available.")
            scenario.onActivity { activity ->
                assertFalse(activity.window.decorView.views<ImageButton>().single { it.contentDescription == "Add device" }.isEnabled)
            }
            scenario.click(peer.name)
            scenario.awaitText("192.168.20.7:48555")
            scenario.onActivity { activity ->
                val buttons = activity.window.decorView.views<Button>()
                assertTrue(buttons.single { it.contentDescription == "Add connection" }.isEnabled)
            }
        }
    }

    @Test fun launcherOffersOnlyNearbyAndPeerQrPairing(): Unit = launch().use { scenario ->
        scenario.awaitUnpairedDevices()
        scenario.click("Settings")
        scenario.awaitText("Settings")
        val context = instrumentation.targetContext
        @Suppress("DEPRECATION")
        val version = context.packageManager.getPackageInfo(context.packageName, 0).versionName
        scenario.awaitText("Current version: $version")
        scenario.click("Back")
        scenario.awaitUnpairedDevices()
        scenario.onActivity { activity ->
            val root = activity.window.decorView
            assertTrue(root.hasText("Clover"))
            val brand = root.views<TextView>().single { it.text.toString() == "Clover" }
            val mark = (brand.parent as ViewGroup).views<ImageView>().single { !it.isClickable }
            assertEquals(View.IMPORTANT_FOR_ACCESSIBILITY_NO, mark.importantForAccessibility)
            val icon = Bitmap.createBitmap(mark.width, mark.height, Bitmap.Config.ARGB_8888)
            try {
                mark.draw(Canvas(icon))
                val pixels = IntArray(icon.width * icon.height)
                icon.getPixels(pixels, 0, icon.width, 0, 0, icon.width, icon.height)
                assertTrue("Clover mint glyph is visible", Color.parseColor("#B3E4B5") in pixels)
                assertTrue("Clover charcoal tile is visible", Color.parseColor("#222623") in pixels)
            } finally {
                icon.recycle()
            }
            assertFalse(root.hasText("Clover Service"))
            assertFalse(root.views<TextView>().any { it.text.startsWith("Open Add device") })
            assertFalse(root.hasText("Pairing doesn’t sync or transfer files."))
            assertFalse(root.descendants().any { it.contentDescription == "Refresh paired devices" })
            assertFalse(root.hasText("Scan QR code"))
            assertFalse(root.hasText("Enter address manually"))
            val add = root.views<ImageButton>().single { it.contentDescription == "Add device" }
            val heading = root.views<TextView>().single { it.text.toString() == "Devices" }
            assertSame(heading.parent, add.parent)
            assertNotNull(add.drawable)
            val target = (48 * activity.resources.displayMetrics.density + .5f).toInt()
            assertTrue(add.width >= target && add.height >= target)
            assertEquals((add.parent as View).width, add.right)
        }
        scenario.click("Add device")
        scenario.onActivity { activity ->
            val root = activity.window.decorView
            val labels = root.views<TextView>().map { it.text.toString() }
            assertEquals(listOf("Local Network", "QR Code", "Manual"),
                labels.filter { it in setOf("Local Network", "QR Code", "Manual", "Nearby devices") })
            root.assertAddDeviceActions()
        }
        scenario.click("Back to devices")
        scenario.awaitText("Devices")
    }

    @Test fun manualDiscoveryRejectsNamesAndPreservesUnavailableTarget() = launch().use { scenario ->
        scenario.click("Add device")
        scenario.awaitText("Manual")
        scenario.onActivity { activity ->
            val root = activity.window.decorView
            val fields = root.views<EditText>()
            assertEquals("Manual discovery needs an IPv4 field and a UDP port field", 2, fields.size)
            assertEquals("48554", fields[1].text.toString())
            fields[0].setText("fixture.local")
        }
        scenario.click("Find device")
        scenario.onActivity { activity ->
            val fields = activity.window.decorView.views<EditText>()
            assertNotNull(fields[0].error)
            fields[0].setText("192.168.77.22")
            fields[1].setText("48888")
        }
        scenario.onActivity { activity -> assertTrue(activity.window.decorView.button("Find device").requestFocusFromTouch()) }
        scenario.click("Find device")
        scenario.awaitText("That address isn’t reachable through Local Network discovery.")
        scenario.onActivity { activity ->
            val root = activity.window.decorView
            assertEquals(listOf("192.168.77.22", "48888"), root.views<EditText>().map { it.text.toString() })
            assertTrue(root.button("Find device").isEnabled)
            assertTrue(root.button("Show QR code").isEnabled)
            assertTrue(root.button("Find device").isFocused)
        }
        scenario.click("Back to devices")
        scenario.awaitText("Devices")
    }

    @Test fun addDeviceDisplaysScannablePeerQrInSecureWindow() {
        val now = java.time.Instant.now().epochSecond
        val payload = "clover-peer-qr-v1:${"AB".repeat(32)}:${now + 120}:${"12".repeat(32)}:L@192.168.1.10@48553,L@192.168.1.11@48553"
        val closed = CountDownLatch(1)
        fixture(PairingBackend(list = { emptyList() },
            showPeerQr = { display, _, cancellation ->
                try { display(payload); cancellation.await(java.util.concurrent.CompletableFuture<Unit>()) }
                finally { closed.countDown() }
            }))
        launch().use { scenario ->
            scenario.click("Add device")
            scenario.awaitText("Scan QR code")
            scenario.click("Show QR code")
            scenario.awaitText("This code is valid for up to two minutes.")
            scenario.onActivity { activity ->
                assertTrue(activity.window.attributes.flags and WindowManager.LayoutParams.FLAG_SECURE != 0)
                val bitmap = (activity.window.decorView.views<ImageView>().single {
                    it.contentDescription == "Show QR code"
                }.drawable as BitmapDrawable).bitmap
                val pixels = IntArray(bitmap.width * bitmap.height)
                bitmap.getPixels(pixels, 0, bitmap.width, 0, 0, bitmap.width, bitmap.height)
                val decoded = QRCodeReader().decode(BinaryBitmap(HybridBinarizer(RGBLuminanceSource(bitmap.width, bitmap.height, pixels))),
                    mapOf(DecodeHintType.PURE_BARCODE to true))
                assertTrue("Rendered peer offer differs from fixture", payload == decoded.text)
            }
            scenario.click("Cancel")
            assertTrue(closed.await(3, TimeUnit.SECONDS))
            scenario.awaitText("Devices")
        }
    }

    @Test fun productionAddDeviceShowsLanStateWithoutSelectingAPeer() {
        val pairing = AndroidPairing(instrumentation.targetContext)
        val before = pairing.listDevices()
        launch().use { scenario ->
            scenario.click("Add device")
            scenario.awaitText("Local Network")
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                root.assertAddDeviceActions()
                val labels = root.views<TextView>().map { it.text.toString() }
                assertFalse(labels.any { it.startsWith("LAN IPv4:") })
                assertFalse("The introductory block is redundant", labels.any { it.startsWith("Open Add device") })

            }
            scenario.click("Local Network search details")
            waitFor { popupTextContains("UDP broadcast: UDP 48554") }
            assertTrue(popupTextContains("mDNS browse:"))
            assertTrue(popupTextContains("mDNS advertisement: Not supported"))
            clickPopup("OK")
            scenario.click("Back to devices")
            scenario.awaitText("Devices")
        }
        assertEquals(before, pairing.listDevices())
    }

    @Test fun nearbyRequestShowsAuthenticatedCodeAndPreservesLegacyRoutes() {
        val candidate = PeerCandidate("Discovery name", "B".repeat(64), InetAddress.getByName("192.168.20.8"),
            setOf(LanDiscoveryMethod.BROADCAST, LanDiscoveryMethod.MDNS))
        val enrolled = PairingPeer("Authenticated peer", candidate.fingerprint, emptyNetwork)
        val peers = AtomicReference(listOf(peer))
        val decisions = LinkedBlockingQueue<Boolean>()
        val route = SavedConnection(PairingMode.LAN, "192.168.20.7", 48555)
        val enrolledRoute = SavedConnection(PairingMode.LAN, "192.168.20.8", 48555)
        val binding = LanDiscoveryInterface("wlan0", "192.168.20.9", LanAdapter.WIFI)
        fixture(PairingBackend(list = peers::get, routes = {
            when (it) {
                peer -> listOf(route)
                enrolled -> listOf(enrolledRoute)
                else -> error("Unexpected device: $it")
            }
        },
            addPeers = { update, select, _, confirm, cancel ->
                assertNull(select())
                update(LanDiscoverySnapshot(listOf(binding), listOf(binding), scanning = true,
                    requestsSent = 3, repliesReceived = 1), listOf(candidate, candidate))
                val deadline = SystemClock.elapsedRealtime() + 10_000
                var selected: PeerCandidate? = null
                while (selected == null && SystemClock.elapsedRealtime() < deadline) {
                    cancel.check()
                    selected = select()?.peer
                    if (selected == null) SystemClock.sleep(20)
                }
                assertEquals(candidate, selected)
                assertNull(select())
                check(confirm(PairingChallenge(enrolled.name, challenge.code)).also { decisions.add(it) })
                peers.set(listOf(peer, enrolled))
                cancel.markEnrollmentConfirmed()
            }))
        launch().use { scenario ->
            scenario.click(peer.name)
            scenario.awaitText("192.168.20.7:48555")
            scenario.click("Back to devices")
            scenario.click("Add device")
            scenario.awaitText("Discovery name")
            scenario.onActivity { assertEquals(1, it.window.decorView.views<Button>().count { b -> b.text == "Request pairing" }) }
            scenario.click("Local Network search details")
            waitFor { popupTextContains("TCP 48553 · Listening on 192.168.20.9") && popupTextContains("Requests sent: 3") }
            assertTrue(popupTextContains("Replies received: 1"))
            clickPopup("OK")
            scenario.click("More info about Discovery name")
            waitFor { popupTextContains("Device IP: 192.168.20.8") }
            assertTrue(popupTextContains("Discovered via: UDP broadcast, mDNS"))
            assertTrue(popupTextContains("Direct UDP reply"))
            assertTrue(popupTextContains("Not paired"))
            clickPopup("OK")
            scenario.click("Request pairing with Discovery name")
            waitFor { popupNode("0 4 2 7 1 9") != null }
            waitFor { popupNode(instrumentation.targetContext.getString(R.string.pairing_confirm_instructions, enrolled.name)) != null }
            assertNull(decisions.poll())
            clickPopup("Codes match")
            assertEquals(true, decisions.poll(10, TimeUnit.SECONDS))
            scenario.awaitText("Device paired.")
            scenario.awaitText(enrolled.name)
            scenario.click(enrolled.name)
            scenario.awaitText("192.168.20.8:48555")
            scenario.onActivity { assertFalse(it.window.decorView.hasText("192.168.20.7:48555")) }
            scenario.click("Back to devices")
            scenario.click(peer.name)
            scenario.awaitText("192.168.20.7:48555")
            scenario.onActivity { activity ->
                assertEquals(1, activity.window.decorView.views<Button>().count { it.contentDescription == "Add connection" })
            }
        }
    }

    @Test fun initiatorOnlyGuidanceKeepsThePeerVisibleWithoutAPairingAction() {
        val outgoing = PeerCandidate("Available PC", "A".repeat(64), InetAddress.getByName("192.168.20.8"),
            acceptsIncomingPairing = true)
        val initiatorOnly = outgoing.copy(name = "Initiator-only phone", fingerprint = "B".repeat(64),
            acceptsIncomingPairing = false)
        fixture(PairingBackend(list = { emptyList() }, addPeers = { update, select, _, _, cancel ->
            update(LanDiscoverySnapshot(scanning = true, requestsSent = 2, initiatorOnly = true),
                listOf(outgoing, initiatorOnly))
            while (true) { cancel.check(); assertNull(select()); SystemClock.sleep(25) }
        }))
        launch().use { scenario ->
            scenario.click("Add device")
            scenario.awaitText("Initiator-only phone")
            scenario.awaitText("Can only start pairing")
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertTrue(root.views<TextView>().any { "Start pairing from this phone." in it.text })
                assertEquals(listOf("Request pairing with Available PC"), root.views<Button>()
                    .filter { it.text == "Request pairing" }.map { it.contentDescription.toString() })
            }
            scenario.click("More info about Initiator-only phone")
            waitFor { popupTextContains("192.168.20.8") }
            clickPopup("OK")
        }
    }

    @Test fun staleNearbySelectionLetsTheUserSelectAnotherPeerWithoutReopeningAddDevice() {
        val stale = PeerCandidate("Retired peer", "A".repeat(64), InetAddress.getByName("192.168.20.8"))
        val healthy = PeerCandidate("Healthy peer", "B".repeat(64), InetAddress.getByName("192.168.20.9"))
        val selected = LinkedBlockingQueue<PeerCandidate>()
        fixture(PairingBackend(list = { emptyList() }, addPeers = { update, select, _, _, cancellation ->
            fun nextSelection(): NearbyLanRequest {
                while (true) {
                    cancellation.check()
                    select()?.let { return it }
                    SystemClock.sleep(20)
                }
            }
            val readings = LanDiscoverySnapshot(scanning = true)
            update(readings, listOf(stale, healthy))
            val first = nextSelection()
            selected.add(first.peer)
            update(readings, listOf(healthy))
            first.rejected()
            selected.add(nextSelection().peer)
            cancellation.await(java.util.concurrent.CompletableFuture<Unit>())
        }))
        launch().use { scenario ->
            scenario.click("Add device")
            scenario.awaitText(stale.name)
            scenario.click("Request pairing with ${stale.name}")
            assertEquals(stale, selected.poll(10, TimeUnit.SECONDS))
            scenario.awaitText("That device is no longer nearby. Choose another device or try again.")
            scenario.click("Request pairing with ${healthy.name}")
            assertEquals(healthy, selected.poll(10, TimeUnit.SECONDS))
            scenario.click("Back to devices")
        }
    }

    @Test fun incomingApprovalInterruptedAtSaveShowsUnconfirmedWithoutDowngrade() {
        val decisions = LinkedBlockingQueue<Boolean>()
        fixture(PairingBackend(list = { emptyList() }, addPeers = { _, select, _, confirm, cancellation ->
            assertNull(select())
            check(confirm(challenge).also { decisions.add(it) })
            try {
                cancellation.await(java.util.concurrent.CompletableFuture<Unit>())
            } catch (cancel: java.util.concurrent.CancellationException) {
                throw PairingUncertain(cancel)
            }
        }))
        launch().use { scenario ->
            scenario.click("Add device")
            waitFor { popupNode("0 4 2 7 1 9") != null }
            assertNull(decisions.poll())
            clickPopup("Codes match")
            assertEquals(true, decisions.poll(10, TimeUnit.SECONDS))
            scenario.click("Back to devices")
            scenario.awaitText("Pairing could not be confirmed. Check the device lists on both devices before trying again.")
            scenario.onActivity { assertTrue(it.window.decorView.hasText("Devices")) }
        }
    }

    @Test fun recreationCancelsNearbyPairingAndIgnoresLateCallbacks() {
        val listening = CountDownLatch(1)
        val cancelled = CountDownLatch(1)
        fixture(PairingBackend(list = { emptyList() }, addPeers = { update, _, _, confirm, cancellation ->
            listening.countDown()
            try {
                cancellation.await(java.util.concurrent.CompletableFuture<Unit>())
            } catch (cancel: java.util.concurrent.CancellationException) {
                update(LanDiscoverySnapshot(), emptyList())
                assertFalse(confirm(challenge))
                cancelled.countDown()
                throw cancel
            }
        }))
        launch().use { scenario ->
            scenario.click("Add device")
            assertTrue(listening.await(10, TimeUnit.SECONDS))
            scenario.recreate()
            assertTrue(cancelled.await(10, TimeUnit.SECONDS))
            scenario.awaitUnpairedDevices()
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertFalse(root.hasText("Nearby LAN TCP port: 48553"))
                assertFalse(root.hasText("Device paired."))
            }
            assertNull(popupNode("Do these codes match?"))
        }
    }

    @Test fun reopensTrustedLanForOnlyThePairedCoordinatorAndCancels() {
        val ready = SavedConnection(PairingMode.LAN, "192.168.20.9", 48555)
        fixture(PairingBackend(list = { listOf(peer) }, reopen = { selected, mode, host, port, cancellation, opened ->
            assertEquals(peer, selected)
            assertEquals(PairingMode.LAN, mode)
            assertEquals("192.168.20.8", host)
            assertEquals(48555, port)
            opened(ready)
            cancellation.await(java.util.concurrent.CompletableFuture())
        }))
        launch().use { scenario ->
            scenario.click(peer.name)
            scenario.awaitText("Connection tools")
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertFalse(root.hasText("Open LAN listener"))
                assertTrue(root.hasText("Connection tools"))
            }
            scenario.click("Connection tools")
            scenario.awaitText("Open LAN listener")
            scenario.onActivity { activity ->
                assertEquals(listOf("Open LAN listener"), activity.window.decorView.views<Button>()
                    .map { it.text.toString() }.filter { it.startsWith("Open") && it.endsWith("listener") })
            }
            scenario.click("Connection tools")
            scenario.onActivity { assertFalse(it.window.decorView.hasText("Open LAN listener")) }
            scenario.click("Connection tools")
            scenario.click("Open LAN listener")
            scenario.onActivity { activity ->
                activity.window.decorView.views<EditText>().single().setText("192.168.20.8")
            }
            scenario.click("Listen for checks only")
            scenario.awaitText("Local network (LAN) listener open at 192.168.20.9:48555 for up to 60 seconds.")
            scenario.click("Cancel")
            scenario.awaitText("Fixture PC")
            scenario.awaitText("No saved connections.")
        }
    }

    @Test fun lanRefreshUiUsesTheSelectedPairedPcAndSeparateControlPort() {
        val saved = AtomicReference<List<SavedConnection>>(emptyList())
        val route = SavedConnection(PairingMode.LAN, "192.168.20.8", 48555)
        fixture(PairingBackend(list = { listOf(peer) }, routes = { saved.get() },
            reopen = { selected, mode, host, port, cancellation, opened ->
                assertEquals(peer, selected)
                assertEquals(PairingMode.LAN, mode)
                assertEquals("192.168.20.8", host)
                assertEquals(48553, port)
                opened(SavedConnection(mode, "192.168.20.9", port))
                cancellation.await(java.util.concurrent.CompletableFuture())
            }, refresh = { selected, target, _ ->
                assertEquals(peer, selected)
                assertEquals(PairingMode.LAN, target.mode)
                assertEquals("192.168.20.8", target.host)
                assertEquals(48553, target.port)
                assertNull(target.offer)
                saved.set(listOf(route))
                AutomaticRouteSetup.Exchange(listOf(route to AutomaticRouteSetup.Status.VERIFIED))
            }))
        launch().use { scenario ->
            scenario.click(peer.name)
            scenario.awaitText("No saved connections.")
            scenario.click("Connection tools")
            scenario.click("Open LAN listener")
            if (InstrumentationRegistry.getArguments().getString("captureRefresh") == "true") {
                instrumentation.waitForIdleSync()
                val image = checkNotNull(instrumentation.uiAutomation.takeScreenshot())
                try {
                    val output = instrumentation.targetContext.getExternalFilesDir(null)!!.resolve("lan-refresh-form.png")
                    output.outputStream().use { check(image.compress(Bitmap.CompressFormat.PNG, 100, it)) }
                } finally { image.recycle() }
            }
            scenario.onActivity { it.window.decorView.views<EditText>().single().setText("192.168.20.8") }
            scenario.click("Listen for route refresh")
            scenario.awaitText("Local network (LAN) listener open at 192.168.20.9:48553 for up to 60 seconds.")
            scenario.click("Cancel")
            scenario.awaitText("No saved connections.")
            scenario.click("Connection tools")
            scenario.click("Refresh routes")
            scenario.onActivity { activity ->
                val fields = activity.window.decorView.views<EditText>()
                fields.first().setText("192.168.20.8")
                fields.last().setText("48555")
            }
            scenario.click("Start refresh")
            scenario.onActivity { activity ->
                val port = activity.window.decorView.views<EditText>().last()
                assertEquals("Use the refresh listener port. Port 48555 is for checks only.", port.error.toString())
                port.setText("")
            }
            scenario.click("Start refresh")
            scenario.awaitText("Refresh complete. LAN: verified and saved.")
            scenario.awaitText("192.168.20.8:48555")
        }
    }

    @Test fun connectionActionsStayOnTheSavedCoordinator() {
        legacyHostnameWithIpEditor()
        val saved = AtomicReference<List<SavedConnection>>(emptyList())
        val reject = AtomicReference(true)
        fixture(PairingBackend(list = { listOf(peer) }, routes = { saved.get() },
            add = { selected, target, _ ->
                assertEquals(peer, selected)
                assertEquals(PairingMode.LAN, target.mode)
                assertNull(target.offer)
                SavedConnection(target.mode, target.host, target.port).also { saved.set(listOf(it)) }
            }, remove = { selected, route ->
                assertEquals(peer, selected)
                saved.set(saved.get() - route)
            }, check = { selected, _ ->
                assertEquals(peer, selected)
                if (reject.get()) throw ConnectionRejected()
                saved.get().single()
            }))
        launch().use { scenario ->
            scenario.click(peer.name)
            scenario.click("Add connection")
            scenario.onActivity { activity ->
                activity.window.decorView.views<EditText>().first().setText("clover://192.168.20.8:48888")
            }
            scenario.click("Save connection")
            scenario.awaitText("192.168.20.8:48888")
            scenario.recreate()
            scenario.click(peer.name)
            scenario.awaitText("192.168.20.8:48888")
            scenario.click("Test")
            scenario.awaitText("Couldn’t verify the paired PC and Clover network. No further routes were tried.")
            reject.set(false)
            scenario.click("Test")
            scenario.awaitText("Verified via Local network (LAN) · 192.168.20.8:48888.")
            scenario.onActivity { assertFalse(it.window.decorView.hasText("Remove LAN connection")) }
            scenario.openLanRouteOptions()
            clickPopup("Remove LAN connection")
            clickPopup("Cancel")
            assertEquals("192.168.20.8", saved.get().single().host)
            scenario.openLanRouteOptions()
            clickPopup("Remove LAN connection")
            clickPopup("Remove connection")
            scenario.awaitText("No saved connections.")
            scenario.awaitText("Fixture PC")
            assertTrue(saved.get().isEmpty())
        }
    }

    private fun ActivityScenario<Activity>.openLanRouteOptions() {
        val options = "Local network (LAN) connection options"
        onActivity { activity ->
            val anchor = activity.window.decorView.descendants().single { it.contentDescription == options }
            anchor.requestRectangleOnScreen(android.graphics.Rect(0, 0, anchor.width, anchor.height), true)
        }
        tap(options)
    }

    private fun legacyHostnameWithIpEditor() {
        val hostname = SavedConnection(PairingMode.LAN, "fixture-pc.local", 48888)
        val literal = SavedConnection(PairingMode.LAN, "192.168.20.8", 48555)
        val saved = AtomicReference(listOf(hostname, literal))
        val enrollment = PairingEnrollment(peer, "BC".repeat(32), UUID(0, 7))
        val ipActions = PeerIpActions({ selected ->
            assertEquals(peer, selected)
            PeerIpSnapshot(enrollment, listOf(PeerIpRow(literal.host, false)))
        }, { _, _, _, _, _ -> error("A legacy hostname must not reach the IP editor backend") })
        val removed = LinkedBlockingQueue<SavedConnection>()
        fixture(PairingBackend(list = { listOf(peer) }, routes = { saved.get() }, peerIps = ipActions,
            remove = { selected, route ->
                assertEquals(peer, selected)
                saved.updateAndGet { it - route }
                removed.add(route)
            }))
        val endpoint = "${hostname.host}:${hostname.port}"
        launch().use { scenario ->
            scenario.click(peer.name)
            scenario.awaitText(literal.host)
            scenario.onActivity { assertFalse(it.window.decorView.hasText(endpoint)) }
            scenario.click("Connection tools")
            try {
                scenario.awaitText(endpoint)
            } catch (failure: AssertionError) {
                throw AssertionError("Connection tools must show the saved legacy endpoint $endpoint", failure)
            }
            scenario.onActivity { assertFalse(it.window.decorView.hasText("${literal.host}:${literal.port}")) }
            scenario.openLanRouteOptions()
            clickPopup("Remove LAN connection")
            clickPopup("Cancel")
            assertNull(removed.poll())
            assertEquals(listOf(hostname, literal), saved.get())
            scenario.openLanRouteOptions()
            clickPopup("Remove LAN connection")
            clickPopup("Remove connection")
            assertEquals(hostname, removed.poll(10, TimeUnit.SECONDS))
            scenario.awaitText(peer.name)
            scenario.awaitText(literal.host)
            scenario.click("Connection tools")
            scenario.onActivity { assertFalse(it.window.decorView.hasText(endpoint)) }
            assertEquals(listOf(literal), saved.get())
        }
    }

    @Test fun deviceMenuConfirmsRemovalAndReturnsToFirstPairing() {
        val peers = AtomicReference(listOf(peer))
        val saved = SavedConnection(PairingMode.LAN, "192.168.20.24", 48553)
        fixture(PairingBackend(list = { peers.get() }, routes = { listOf(saved) },
            unpair = { selected -> assertEquals(peer, selected); peers.set(emptyList()) },
            reopen = { _, _, _, _, _, _ -> error("Unexpected listener") }))
        launch().use { scenario ->
            scenario.awaitText("Paired Windows PC")
            scenario.click(peer.name)
            scenario.awaitText("192.168.20.24:48553")
            instrumentation.waitForIdleSync()
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertFalse(root.hasText("Test connections"))
                assertFalse(root.hasText("Add connection"))
                val heading = root.views<TextView>().single { it.text.toString() == "Saved connections" }
                val test = root.button("Test")
                val add = root.views<Button>().single { it.contentDescription == "Add connection" }
                assertEquals("Add", add.text)
                assertSame(heading.parent, test.parent)
                assertSame(heading.parent, add.parent)
                assertEquals("Test connections", test.contentDescription)
                assertEquals("Add connection", add.contentDescription)
                val target = 48 * activity.resources.displayMetrics.density
                for (action in listOf(test, add)) {
                    assertNotNull(action.compoundDrawablesRelative[0])
                    assertTrue(action.isEnabled)
                    assertTrue(action.width >= target - 0.5f && action.height >= target - 0.5f)
                    assertEquals(1, action.lineCount)
                    assertTrue(kotlin.math.abs((heading.top + heading.bottom) - (action.top + action.bottom)) <= 2)
                }
                assertFalse(root.hasText("Remove pairing"))
                assertFalse(root.hasText("Open LAN listener"))
            }
            if (InstrumentationRegistry.getArguments().getString("captureCompactList") == "true") {
                val image = instrumentation.uiAutomation.takeScreenshot()
                try {
                    val directory = requireNotNull(instrumentation.targetContext.getExternalFilesDir(null))
                    directory.resolve("compact-list-fixture.png").outputStream().use {
                        assertTrue(image.compress(Bitmap.CompressFormat.PNG, 100, it))
                    }
                } finally {
                    image.recycle()
                }
            }
            scenario.tap("Options for Fixture PC")
            clickPopup("Remove pairing")
            waitFor { popupNode("Remove pairing with Fixture PC?") != null }
            clickPopup("Cancel")
            assertEquals(listOf(peer), peers.get())
            waitFor { popupNode("Remove pairing with Fixture PC?") == null }
        }
        launch().use { scenario ->
            scenario.click("Add device")
            scenario.awaitText("Local Network")
            scenario.onActivity { it.window.decorView.assertAddDeviceActions() }
            scenario.click("Back to devices")
            scenario.tap("Options for Fixture PC")
            clickPopup("Remove pairing")
            waitFor { popupNode("Remove pairing with Fixture PC?") != null }
            clickPopup("Remove pairing")
            scenario.awaitUnpairedDevices()
            assertTrue(peers.get().isEmpty())
        }
    }

    @Test fun cancelBeforeRoutePublicationKeepsOldRoute() = cancelRouteSave(publicationStarted = false)

    @Test fun cancelAfterRoutePublicationStartsReportsSavedRoute() = cancelRouteSave(publicationStarted = true)

    @Test fun routesFromARetiredGenerationDoNotReappearForTheSamePeer() {
        val directory = Files.createTempDirectory(instrumentation.targetContext.cacheDir.toPath(), "route-generation-").toFile()
        val context = object : ContextWrapper(instrumentation.targetContext) {
            override fun getNoBackupFilesDir() = directory
        }
        try {
            val old = com.everyonesoftware.clover.service.pairing.PairingEnrollment(peer, "C".repeat(64), UUID.randomUUID())
            val replacement = old.copy(generation = UUID.randomUUID())
            val route = SavedConnection(PairingMode.LAN, "192.168.12.13", 48555)
            ConnectionStore(context).update(old) { listOf(route) }
            val reopened = ConnectionStore(context)
            assertEquals(listOf(route), reopened.read(old))
            // Simulate leftover physical bytes: same local key, peer and network, but a new enrollment.
            assertTrue(reopened.read(replacement).isEmpty())
            assertTrue(reopened.read(old.copy(localPin = "D".repeat(64))).isEmpty())
            reopened.update(replacement) { listOf(route.copy(host = "192.168.12.14")) }
            reopened.retire(old)
            assertEquals(listOf(route.copy(host = "192.168.12.14")), ConnectionStore(context).read(replacement))
        } finally {
            directory.deleteRecursively()
        }
    }

    @androidx.test.filters.SdkSuppress(minSdkVersion = 29)
    @Test fun nativeAcceptedCheckSocketRejectsWrongEndpointsAndClosesOwnedDescriptor() {
        val local = java.net.InetAddress.getByName("127.0.0.1")
        val wrong = java.net.InetAddress.getByName("127.0.0.2")
        val listener = android.system.Os.socket(android.system.OsConstants.AF_INET,
            android.system.OsConstants.SOCK_STREAM, android.system.OsConstants.IPPROTO_TCP)
        try {
            android.system.Os.bind(listener, local, 0)
            android.system.Os.listen(listener, 2)
            val endpoint = android.system.Os.getsockname(listener) as java.net.InetSocketAddress
            for ((destination, source) in listOf(wrong to local, local to wrong, local to local)) {
                java.net.Socket(endpoint.address, endpoint.port).use { client ->
                    client.soTimeout = 2_000
                    val fd = android.system.Os.accept(listener, java.net.InetSocketAddress(0))
                    val adopted = com.everyonesoftware.clover.service.pairing.adoptLanCheckSocket(fd, destination, endpoint.port, source)
                    if (source == wrong || destination == wrong) assertNull(adopted)
                    else {
                        checkNotNull(adopted).use { socket ->
                            socket.soTimeout = 2_000
                            client.getOutputStream().write(0x44)
                            assertEquals(0x44, socket.getInputStream().read())
                            socket.getOutputStream().write(0x52)
                            assertEquals(0x52, client.getInputStream().read())
                        }
                    }
                    assertEquals(-1, client.getInputStream().read())
                    assertFalse(fd.valid())
                }
            }
        } finally {
            android.system.Os.close(listener)
        }
    }

    @androidx.test.filters.SdkSuppress(minSdkVersion = 29)
    @Test fun lockedUdpIngressFilterRejectsWrongInterfaceAndRefusesTcp() {
        val local = InetAddress.getByName("127.0.0.1")
        val loopback = Os.if_nametoindex("lo")
        assertTrue(loopback > 0)
        val tcp = Os.socket(AF_INET, SOCK_STREAM, IPPROTO_TCP)
        try {
            ParcelFileDescriptor.dup(tcp).use {
                assertEquals(EPROTOTYPE, DescriptorIo.filterUdpIngressInterface(it.fd, loopback))
            }
        } finally { Os.close(tcp) }
        for (matches in listOf(true, false)) {
            val listener = Os.socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
            try {
                ParcelFileDescriptor.dup(listener).use {
                    assertEquals(0, DescriptorIo.filterUdpIngressInterface(it.fd, if (matches) loopback else Int.MAX_VALUE))
                    assertEquals(EPERM, DescriptorIo.filterUdpIngressInterface(it.fd, loopback))
                }
                Os.bind(listener, local, 0)
                val port = (Os.getsockname(listener) as java.net.InetSocketAddress).port
                val target = java.net.InetSocketAddress(local, port)
                val readable = StructPollfd().apply { fd = listener; events = POLLIN.toShort() }
                DatagramSocket().use {
                    it.send(DatagramPacket(byteArrayOf(1), 1, target))
                    assertEquals(if (matches) 1 else 0, Os.poll(arrayOf(readable), 300))
                }
            } finally { Os.close(listener) }
        }
    }

    @androidx.test.filters.SdkSuppress(minSdkVersion = 29)
    @Test fun scopedListenerRejectsBadDeviceAndClosesAnActiveSocketOnPathLoss() {
        val local = java.net.InetAddress.getByName("127.0.0.1")
        val port = java.net.ServerSocket(0, 1, local).use { it.localPort }
        val loss = java.util.concurrent.atomic.AtomicReference<() -> Unit>()
        val subscribed = java.util.concurrent.atomic.AtomicBoolean()
        val admitted = CountDownLatch(1)
        val stillLive = java.util.concurrent.atomic.AtomicBoolean(true)
        fun open(device: String) = com.everyonesoftware.clover.service.pairing.ScopedRouteListener.open(
            PairingMode.LAN, local, device, local, port, live = stillLive::get,
            monitor = { onLoss ->
                loss.set(onLoss)
                subscribed.set(true)
                AutoCloseable { subscribed.set(false) }
            }) { socket, _ ->
            admitted.countDown()
            socket.getInputStream().read()
        }
        assertNull(open("clover-none"))
        assertFalse(subscribed.get())
        assertThrows(java.io.IOException::class.java) {
            java.net.Socket().use { it.connect(java.net.InetSocketAddress(local, port), 2_000) }
        }

        val probe = android.system.Os.socket(android.system.OsConstants.AF_INET,
            android.system.OsConstants.SOCK_STREAM, android.system.OsConstants.IPPROTO_TCP)
        val loopbackAllowed = try {
            android.os.ParcelFileDescriptor.dup(probe).use { DescriptorIo.bindIngressInterface(it.fd, "lo") == 0 }
        } finally { android.system.Os.close(probe) }
        val scoped = open("lo")
        if (!loopbackAllowed) {
            // The sandbox can reject SO_BINDTODEVICE. Never fall back to an unscoped listener.
            android.util.Log.i("CloverScopedListenerTest", "Kernel denied loopback interface binding; no listener opened.")
            assertNull(scoped)
            assertFalse(subscribed.get())
            return
        }
        android.util.Log.i("CloverScopedListenerTest", "Kernel allowed loopback interface binding; exercising path-loss teardown.")
        checkNotNull(scoped).use {
            assertEquals(port, it.readyRoute()?.port)
            java.net.Socket(local, port).use { client ->
                client.soTimeout = 2_000
                assertTrue(admitted.await(2, TimeUnit.SECONDS))
                stillLive.set(false)
                loss.get().invoke()
                assertEquals(-1, client.getInputStream().read())
                it.finished.get(2, TimeUnit.SECONDS)
                assertNull(it.readyRoute())
                assertFalse(subscribed.get())
            }
            assertThrows(java.io.IOException::class.java) {
                java.net.Socket().use { socket -> socket.connect(java.net.InetSocketAddress(local, port), 2_000) }
            }
        }
    }

    private fun cancelRouteSave(publicationStarted: Boolean) {
        val directory = Files.createTempDirectory(instrumentation.targetContext.cacheDir.toPath(), "routes-").toFile()
        val context = object : ContextWrapper(instrumentation.targetContext) {
            override fun getNoBackupFilesDir() = directory
        }
        val store = ConnectionStore(context)
        val original = SavedConnection(PairingMode.LAN, "old-pc.local", 48553)
        val replacement = SavedConnection(PairingMode.LAN, "new-pc.local", 48553)
        val atBoundary = CountDownLatch(1)
        val release = CountDownLatch(1)
        fun pauseAtBoundary() {
            atBoundary.countDown()
            check(release.await(10, TimeUnit.SECONDS))
        }
        store.update(peer) { listOf(original) }
        val savingStore = ConnectionStore(context) { file, stream ->
            if (publicationStarted) pauseAtBoundary()
            file.finishWrite(stream)
        }
        fixture(PairingBackend(list = { listOf(peer) }, routes = store::read,
            add = { selected, _, cancel ->
                savingStore.update(selected, cancel) {
                    if (!publicationStarted) pauseAtBoundary()
                    listOf(replacement)
                }
                replacement
            }))
        try {
            launch().use { scenario ->
                scenario.click(peer.name)
                scenario.awaitText("old-pc.local:48553")
                scenario.click("Add connection")
                scenario.onActivity { it.window.decorView.views<EditText>().first().setText(replacement.host) }
                scenario.click("Save connection")
                try {
                    assertTrue(atBoundary.await(10, TimeUnit.SECONDS))
                    scenario.click("Cancel")
                } finally {
                    release.countDown()
                }
                assertEquals(listOf(if (publicationStarted) replacement else original), ConnectionStore(context).read(peer))
                val result = if (publicationStarted) instrumentation.targetContext.getString(R.string.connection_saved,
                    "Local network (LAN) · new-pc.local:48553") else instrumentation.targetContext.getString(R.string.connection_cancelled)
                scenario.awaitText(result)
            }
        } finally {
            directory.deleteRecursively()
        }
    }

    @Test fun localAddressesRemainVisibleWhenNearbyListenerCannotOpen() {
        val context = instrumentation.targetContext
        // The ordinary UI suite is network-independent. The opt-in emulator run
        // occupies the real UDP destination without changing any production scope.
        val native = InstrumentationRegistry.getArguments().getString("exerciseNativeDiagnosticFailure") == "true"
        val address = if (native) PeerLanSession.eligibleInterfaces(context).single()
            else LanDiscoveryInterface("wlan0", "192.168.20.9", LanAdapter.WIFI)
        val attempts = java.util.concurrent.atomic.AtomicInteger()
        fixture(PairingBackend({ emptyList() },
            addPeers = { update, select, manual, confirm, cancellation ->
                if (attempts.getAndIncrement() != 0) {
                    update(LanDiscoverySnapshot(scanning = true, requestsSent = 42), emptyList())
                    cancellation.await(java.util.concurrent.CompletableFuture<Unit>())
                } else if (native) {
                    DatagramSocket(PeerLanSession.DISCOVERY_PORT).use {
                        AndroidPairing(context).addPeers(update, select, manual, confirm, cancellation)
                    }
                } else {
                    update(LanDiscoverySnapshot(interfaces = listOf(address), issues = setOf(LanDiscoveryIssue.OPEN)), emptyList())
                    throw IOException("No LAN binding")
                }
            }))
        launch().use { scenario ->
            scenario.click("Add device")
            scenario.awaitText(instrumentation.targetContext.getString(R.string.pairing_lan_start_failed))
            scenario.onActivity { it.window.decorView.assertAddDeviceActions() }
            scenario.click("Local Network search details")
            waitFor { popupTextContains("Wi-Fi (${address.name}) · ${address.address}") }
            assertTrue(popupTextContains("Pairing listener: Not open"))
            assertTrue(popupTextContains("Requests sent: 0"))
            assertFalse(popupTextContains("TCP 48553"))
            fun copyReport(): String {
                assertNotNull("Search details does not offer Copy diagnostics", popupNode("Copy diagnostics"))
                clickPopup("Copy diagnostics")
                lateinit var text: String
                scenario.onActivity { activity ->
                    val clipboard = activity.getSystemService(ClipboardManager::class.java)
                    text = requireNotNull(clipboard.primaryClip).getItemAt(0).text.toString()
                }
                return text
            }
            val report = copyReport()
            assertTrue(report.contains("Clover ${context.packageManager.getPackageInfo(context.packageName, 0).versionName}"))
            assertTrue(report.contains("Android API ${android.os.Build.VERSION.SDK_INT}"))
            assertTrue(report.contains("Eligible bindings: 1"))
            assertTrue(report.contains("Listening bindings: 0"))
            assertTrue(report.contains("Requests sent: 0"))
            assertTrue(report.contains("OPEN"))
            if (native) {
                assertTrue(report, report.contains("UDP_RECEIVER_BIND: BindException") ||
                    report.contains("UDP_RECEIVER_SCOPE: IngressScopeFailure (errno="))
                if (android.os.Build.VERSION.SDK_INT == 29) assertTrue(report, report.contains("TCP_SCOPE: IngressScopeFailure (errno="))
            }
            for (privateValue in listOf(address.name, address.address, "No LAN binding")) assertFalse(report.contains(privateValue))

            scenario.click("Back to devices")
            scenario.click("Add device")
            scenario.click("Local Network search details")
            waitFor { popupTextContains("Requests sent: 42") }
            val fresh = copyReport()
            assertTrue(fresh.contains("Requests sent: 42"))
            assertFalse(fresh.contains("OPEN"))
            assertFalse(fresh.contains("TCP_SCOPE"))
            assertFalse(fresh.contains("UDP_RECEIVER"))
        }
    }

    @Test fun localNetworkDetailsExplainVpnOnlyForDeniedLanBind() {
        val bindDenied = LanStartupFailure(LanStartupStage.SCANNER_NETWORK_BIND, "SocketException", EPERM, vpnActive = true)
        val failure = LanDiscoverySnapshot(
            interfaces = listOf(LanDiscoveryInterface("wlan0", "192.168.20.9", LanAdapter.WIFI)),
            issues = setOf(LanDiscoveryIssue.OPEN), startupFailures = setOf(bindDenied), noBindingsOpened = true)
        val partialStartup = failure.copy(noBindingsOpened = false,
            interfaces = failure.interfaces + LanDiscoveryInterface("eth0", "192.168.21.9", LanAdapter.ETHERNET),
            mdns = setOf(MdnsBrowseState.STARTING))
        fixture(PairingBackend({ emptyList() }))
        launch().use { scenario ->
            lateinit var screen: AddDeviceView
            scenario.onActivity { activity ->
                val content = LinearLayout(activity).apply { orientation = LinearLayout.VERTICAL }
                screen = AddDeviceView(activity, content, {}, {}, {}, {}, {})
                activity.setContentView(content)
                screen.update(failure, emptyList())
            }
            scenario.click("Local Network search details")
            waitFor { popupTextContains("Couldn’t open scoped LAN sockets") }
            assertTrue("The denied LAN bind should explain why the VPN might block discovery",
                popupTextContains("may be blocking Local Network discovery"))
            assertTrue(popupTextContains("QR pairing also needs a reachable local network address"))
            for (reading in listOf(
                failure.copy(startupFailures = setOf(bindDenied.copy(vpnActive = false))),
                failure.copy(startupFailures = setOf(bindDenied.copy(vpnActive = null))),
                failure.copy(startupFailures = setOf(bindDenied.copy(stage = LanStartupStage.SCANNER_SCOPE))),
                failure.copy(startupFailures = setOf(bindDenied.copy(errno = EADDRINUSE))),
                partialStartup,
                partialStartup.copy(scanning = true, broadcasting = true, requestsSent = 1),
            )) {
                scenario.onActivity { screen.update(reading, emptyList()) }
                assertFalse(popupTextContains("may be blocking Local Network discovery"))
            }
            scenario.onActivity { screen.update(failure, emptyList()) }
            clickPopup("Copy diagnostics")
            scenario.onActivity { activity ->
                val clipboard = activity.getSystemService(ClipboardManager::class.java)
                val report = requireNotNull(clipboard.primaryClip).getItemAt(0).text.toString()
                assertTrue(report.contains("VPN active at failure: yes"))
                assertFalse(report.contains("192.168.20.9"))
            }
        }
    }

    @Test fun quietScanKeepsQrFocusAndBackCancelsWorker() {
        val quiet = CountDownLatch(1)
        val closed = CountDownLatch(1)
        fixture(PairingBackend(list = { emptyList() }, addPeers = { update, _, _, _, cancellation ->
            try {
                val searching = LanDiscoverySnapshot(scanning = true, requestsSent = 1)
                update(searching, emptyList())
                check(quiet.await(15, TimeUnit.SECONDS))
                update(searching.copy(quiet = true, requestsSent = 24), emptyList())
                cancellation.await(java.util.concurrent.CompletableFuture<Unit>())
            } finally { closed.countDown() }
        }))
        launch().use { scenario ->
            scenario.click("Add device")
            scenario.awaitText("Looking for new devices… Please wait.")
            val focus = AtomicReference<Button>()
            scenario.onActivity {
                focus.set(it.window.decorView.button("Show QR code").apply { assertTrue(requestFocusFromTouch()) })
            }
            quiet.countDown()
            scenario.awaitText("No devices found yet. Still searching…")
            scenario.onActivity {
                assertSame(focus.get(), it.window.decorView.findFocus())
                assertTrue(it.window.decorView.button("Scan QR code").isEnabled)
            }
            scenario.click("Back to devices")
            assertTrue(closed.await(3, TimeUnit.SECONDS))
            scenario.awaitText("Devices")
        }
    }

    @Test fun productionEndpointRejectsSharedIpv4BeforePairing() {
        val pairing = AndroidPairing(instrumentation.targetContext)
        val previous = pairing.list()
        assertThrows(IOException::class.java) { PairingTarget.manual("100.64.10.2", "1234", PairingMode.LAN) }
        assertEquals(previous, pairing.list())
    }

    @Test fun refreshWithOffLinkOrUnknownCoordinatorPreservesTheRealEnrollmentAndRoutes() {
        val directory = Files.createTempDirectory(instrumentation.targetContext.cacheDir.toPath(), "refresh-").toFile()
        val context = object : ContextWrapper(instrumentation.targetContext) {
            override fun getApplicationContext(): Context = this
            override fun getNoBackupFilesDir() = directory
        }
        try {
            val trust = PairingTrust(context)
            val identity = DeviceIdentity.load(createIfMissing = true)
            val enrollment = trust.save(identity, peer)
            val old = SavedConnection(PairingMode.LAN, "old-pc.local", 48555)
            ConnectionStore(context).update(enrollment) { listOf(old) }
            val pairing = AndroidPairing(context)
            assertThrows(ConnectionUnavailable::class.java) {
                pairing.refreshRoutes(peer, PairingTarget.manual("172.31.255.253", "", PairingMode.LAN), PairingCancellation())
            }
            assertThrows(ConnectionUnavailable::class.java) {
                pairing.reopenTrusted(peer, PairingMode.LAN, "172.31.255.253", 48553, PairingCancellation()) {
                    error("Opened a listener for an off-link peer")
                }
            }
            assertThrows(ConnectionRejected::class.java) {
                pairing.reopenTrusted(peer.copy(networkId = UUID(0, 2)), PairingMode.LAN, "172.31.255.253", 48553,
                    PairingCancellation()) { error("Opened a listener for an unknown enrollment") }
            }
            assertEquals(enrollment, PairingTrust(context).read { identity })
            assertEquals(listOf(old), AndroidPairing(context).routes(peer))
        } finally {
            directory.deleteRecursively()
        }
    }

    @Test fun mismatchDeclinesWithoutSaving() {
        val decisions = LinkedBlockingQueue<Boolean>()
        fixture(PairingBackend({ emptyList() }, addPeers = { _, _, _, confirm, _ ->
            if (!confirm(challenge).also { decisions.add(it) }) throw PairingDeclined()
            error("Unexpected approval")
        }))
        launch().use { scenario ->
            scenario.click("Add device")
            waitFor { popupNode("Do these codes match?") != null }
            clickPopup("Codes don’t match")
            assertEquals(false, decisions.poll(10, TimeUnit.SECONDS))
            scenario.awaitText("Pairing was declined. No trust was added by this attempt.")
            scenario.awaitUnpairedDevices()
        }
    }

    @Test fun ambiguousSaveShowsUnconfirmedAndRefreshesWithoutRetry() {
        val requests = LinkedBlockingQueue<Unit>()
        fixture(PairingBackend({ emptyList() }, addPeers = { _, _, _, confirm, _ ->
            requests.add(Unit)
            check(confirm(challenge))
            throw PairingUncertain(IOException("Synthetic acknowledgement loss"))
        }))
        launch().use { scenario ->
            scenario.click("Add device")
            waitFor { popupNode("Do these codes match?") != null }
            clickPopup("Codes match")
            scenario.awaitText("Pairing could not be confirmed. Check the device lists on both devices before trying again.")
            scenario.recreate()
            scenario.awaitText("Pairing could not be confirmed. Check the device lists on both devices before trying again.")
            scenario.click("Settings")
            scenario.click("Refresh paired devices")
            scenario.awaitUnpairedDevices()
            assertEquals(Unit, requests.poll(10, TimeUnit.SECONDS))
            assertNull(requests.poll())
        }
    }

    @Test fun deniedOrUnavailableCameraOffersShowingQrInstead() {
        fixture(PairingBackend({ emptyList() }))
        val context = instrumentation.targetContext
        assertEquals("Revoke camera before running this suite", PackageManager.PERMISSION_DENIED,
            context.checkSelfPermission(Manifest.permission.CAMERA))
        launch().use { scenario ->
            scenario.click("Add device")
            scenario.click("Scan QR code")
            val hasCamera = context.packageManager.hasSystemFeature(PackageManager.FEATURE_CAMERA_ANY)
            if (hasCamera) {
                val automation = instrumentation.uiAutomation
                automation.serviceInfo = automation.serviceInfo.apply {
                    flags = flags or AccessibilityServiceInfo.FLAG_REPORT_VIEW_IDS
                }
                waitFor {
                    val root = automation.rootInActiveWindow ?: return@waitFor false
                    root.findNodes().firstOrNull { it.viewIdResourceName?.endsWith(":id/permission_deny_button") == true }
                        ?.performAction(AccessibilityNodeInfo.ACTION_CLICK) == true
                }
            }
            scenario.awaitText(if (hasCamera) "Camera access wasn’t granted. You can show a QR code on this device instead."
                else "The camera is unavailable. You can show a QR code on this device instead.")
            scenario.click("Add device")
            scenario.awaitText("Show QR code")
        }
    }

    @Test fun realQrDecoderReadsFixtureWithCameraRowPadding() {
        val payload = syntheticOffer()
        val size = 320
        val rowStride = size + 13
        val pixels = ByteBuffer.allocate(rowStride * size)
        val qr = MultiFormatWriter().encode(payload, BarcodeFormat.QR_CODE, size, size)
        for (y in 0 until size) for (x in 0 until size) {
            pixels.put(y * rowStride + x, if (qr[x, y]) 0 else -1)
        }
        assertEquals(payload, PairingQrDecoder().decode(pixels, size, size, rowStride, 1))
        pixels.limit(64)
        assertNull(PairingQrDecoder().decode(pixels, size, size, rowStride, 1))
    }

    private fun fixture(backend: PairingBackend) { PairingActivity.backendFactory = { backend } }

    private fun launch(): ActivityScenario<Activity> {
        val context = instrumentation.targetContext
        val intent = context.packageManager.getLaunchIntentForPackage(context.packageName)
        assertNotNull("Clover Service must have a launcher activity", intent)
        assertEquals(Intent.ACTION_MAIN, intent!!.action)
        return ActivityScenario.launch(intent.apply { putExtra("invitation", "must-not-be-used.example") })
    }


    private fun ActivityScenario<Activity>.click(label: String) = waitFor {
        var clicked = false
        onActivity { activity ->
            val button = activity.window.decorView.descendants().singleOrNull {
                it.isClickable && ((it is Button && it.text.toString() == label) || it.contentDescription?.toString() == label)
            }
            if (button?.isEnabled == true) {
                clicked = true
                button.performClick()
            }
        }
        clicked
    }

    private fun ActivityScenario<Activity>.tap(label: String) {
        val position = IntArray(2)
        waitFor {
            var ready = false
            onActivity { activity ->
                val target = activity.window.decorView.descendants().singleOrNull { it.contentDescription?.toString() == label }
                if (target?.hasWindowFocus() == true && target.isShown && target.width > 0) {
                    target.getLocationOnScreen(position)
                    position[0] += target.width / 2
                    position[1] += target.height / 2
                    ready = true
                }
            }
            ready
        }
        android.os.ParcelFileDescriptor.AutoCloseInputStream(
            instrumentation.uiAutomation.executeShellCommand("input tap ${position[0]} ${position[1]}"),
        ).use { it.readBytes() }
    }

    private fun popupNode(label: String) = instrumentation.uiAutomation.rootInActiveWindow?.findNodes()
        ?.firstOrNull { it.text?.toString()?.equals(label, ignoreCase = true) == true }

    private fun popupTextContains(text: String) = instrumentation.uiAutomation.rootInActiveWindow?.findNodes()
        ?.any { it.text?.contains(text) == true } == true

    private fun clickPopup(label: String) = waitFor {
        val node = popupNode(label) ?: return@waitFor false
        generateSequence(node) { it.parent }.firstOrNull { it.isClickable }
            ?.performAction(AccessibilityNodeInfo.ACTION_CLICK) == true
    }

    private fun ActivityScenario<Activity>.awaitText(text: String) = waitFor {
        var found = false
        onActivity { found = it.window.decorView.hasText(text) }
        found
    }

    private fun ActivityScenario<Activity>.awaitUnpairedDevices() = waitFor {
        var ready = false
        onActivity { activity ->
            val root = activity.window.decorView
            ready = root.hasText("This Device") && !root.hasText("No paired devices") && !root.hasText(peer.name) &&
                root.views<ImageButton>().any { it.contentDescription == "Add device" && it.isEnabled }
        }
        ready
    }

    private fun waitFor(condition: () -> Boolean) {
        val end = SystemClock.elapsedRealtime() + 15_000
        while (SystemClock.elapsedRealtime() < end) {
            if (condition()) return
            SystemClock.sleep(100)
        }
        throw AssertionError("Timed out waiting for pairing UI state")
    }

    private fun syntheticOffer() = "storage-pair-v1:192.168.1.2:${"A".repeat(64)}:${"1".repeat(32)}:2000000000:${"B".repeat(64)}"
}

// Run by validate-lan-capability.mjs, not the network-independent UI suite.
@androidx.test.filters.SdkSuppress(minSdkVersion = 29)
class LanCapabilityDeviceTest {
    @Test fun productionLanDiscoveryOpensAndSendsOnEligibleWifi() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val session = com.everyonesoftware.clover.service.pairing.PeerLanSession
        val args = InstrumentationRegistry.getArguments()
        val expectedListener = requireNotNull(args.getString("expectDiscoveryListener")).toBooleanStrict()
        val fixturePort = requireNotNull(args.getString("discoveryFixturePort")).toInt()
        assertTrue("The socket fixture needs eligible emulator Wi-Fi",
            session.eligibleInterfaces(context).any { it.adapter == LanAdapter.WIFI })
        val feedback = mutableListOf<ManualLanStatus>()
        val requests = LinkedBlockingQueue<ManualLanRequest>()
        val cancellation = PairingCancellation()
        fun request(port: Int, result: (ManualLanStatus) -> Unit) =
            ManualLanRequest(ManualLanTarget.parse("10.0.2.2", port.toString()), result)
        requests.add(request(fixturePort) { denied ->
            feedback += denied
            if (denied != ManualLanStatus.PEER_INITIATOR_ONLY) cancellation.cancel()
            else requests.add(request(fixturePort + 1) { legacy ->
                feedback += legacy
                if (legacy != ManualLanStatus.PEER_INITIATOR_ONLY) cancellation.cancel()
                else requests.add(request(fixturePort + 2) { allowed ->
                    feedback += allowed
                    if (allowed != ManualLanStatus.CONNECTING) cancellation.cancel()
                })
            })
        })
        val deadline = SystemClock.elapsedRealtime() + 10_000
        var latest = LanDiscoverySnapshot()
        try {
            session.run(context, DeviceIdentity.load(createIfMissing = true), emptySet(), { snapshot, _ ->
                latest = snapshot
                if (SystemClock.elapsedRealtime() >= deadline) cancellation.cancel()
            }, select = { null }, manual = requests::poll, confirm = { error("Unexpected pairing") },
                save = { error("Unexpected save") }, cancellation = cancellation, routes = { _, _ -> error("Unexpected route setup") })
        } catch (_: java.util.concurrent.CancellationException) {
        } finally {
            cancellation.cancel()
        }
        assertEquals("Unexpected scoped listener state: $latest", expectedListener,
            latest.listening.any { it.adapter == LanAdapter.WIFI })
        assertEquals(!expectedListener, latest.initiatorOnly)
        assertTrue("Discovery did not send both LAN probes: $latest", latest.requestsSent >= 2)
        assertEquals(listOf(ManualLanStatus.PEER_INITIATOR_ONLY, ManualLanStatus.PEER_INITIATOR_ONLY,
            ManualLanStatus.CONNECTING, ManualLanStatus.CONNECTION_FAILED), feedback)
    }
}

private inline fun <reified T : View> View.views(): List<T> = descendants().filterIsInstance<T>().toList()
private fun View.descendants(): Sequence<View> = sequence {
    yield(this@descendants)
    if (this@descendants is ViewGroup) for (index in 0 until childCount) yieldAll(getChildAt(index).descendants())
}
private fun View.button(label: String): Button = views<Button>().single { it.text.toString() == label }
private fun View.hasText(label: String) = views<TextView>().any { it.text.toString() == label }
private fun View.assertAddDeviceActions() {
    assertEquals(listOf("Show QR code", "Scan QR code", "Find device"), views<Button>().filter { it.isShown }.map { it.text.toString() })
    assertEquals(listOf("Back to devices", "Local Network search details"),
        views<ImageButton>().filter { it.isShown }.map { it.contentDescription.toString() })
}
private fun AccessibilityNodeInfo.findNodes(): Sequence<AccessibilityNodeInfo> = sequence {
    yield(this@findNodes)
    for (index in 0 until childCount) getChild(index)?.let { yieldAll(it.findNodes()) }
}
