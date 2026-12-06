package com.everyonesoftware.clover.service

import android.Manifest
import android.accessibilityservice.AccessibilityServiceInfo
import android.app.Activity
import android.content.Context
import android.content.ContextWrapper
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.drawable.BitmapDrawable
import android.os.SystemClock
import android.view.View
import android.view.ViewGroup
import android.view.WindowManager
import android.view.accessibility.AccessibilityNodeInfo
import android.widget.Button
import android.widget.EditText
import android.widget.ImageView
import android.widget.RadioButton
import android.widget.TextView
import androidx.core.view.WindowCompat
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.everyonesoftware.clover.service.pairing.AndroidPairing
import com.everyonesoftware.clover.service.pairing.AutomaticRouteSetup
import com.everyonesoftware.clover.service.pairing.ConnectionRejected
import com.everyonesoftware.clover.service.pairing.ConnectionStore
import com.everyonesoftware.clover.service.pairing.ConnectionUnavailable
import com.everyonesoftware.clover.service.pairing.DeviceIdentity
import com.everyonesoftware.clover.service.pairing.PairingCancellation
import com.everyonesoftware.clover.service.pairing.PairingChallenge
import com.everyonesoftware.clover.service.pairing.PairingDeclined
import com.everyonesoftware.clover.service.pairing.PairingDevices
import com.everyonesoftware.clover.service.pairing.PairingMode
import com.everyonesoftware.clover.service.pairing.PairingPeer
import com.everyonesoftware.clover.service.pairing.PairingTarget
import com.everyonesoftware.clover.service.pairing.PairingTrust
import com.everyonesoftware.clover.service.pairing.PairingUncertain
import com.everyonesoftware.clover.service.pairing.PeerCandidate
import com.everyonesoftware.clover.service.pairing.SavedConnection
import com.everyonesoftware.clover.service.pairing.emptyNetwork
import com.everyonesoftware.clover.service.pairing.ui.PairingActivity
import com.everyonesoftware.clover.service.pairing.ui.PairingBackend
import com.everyonesoftware.clover.service.pairing.ui.PairingQrDecoder
import com.google.zxing.BarcodeFormat
import com.google.zxing.MultiFormatWriter
import com.google.zxing.BinaryBitmap
import com.google.zxing.DecodeHintType
import com.google.zxing.RGBLuminanceSource
import com.google.zxing.common.HybridBinarizer
import com.google.zxing.qrcode.QRCodeReader
import java.io.IOException
import java.net.InetAddress
import java.nio.ByteBuffer
import java.nio.file.Files
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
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

    @After fun restoreBackend() { PairingActivity.backendFactory = PairingActivity.productionBackend }

    @Test fun devicesUsesTheCloverServicePalette() {
        fixture(PairingBackend({ listOf(peer) }) { _, _, _ -> error("Unexpected enrollment") })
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
                val title = root.views<TextView>().single { it.text.toString() == "Your devices" }
                assertEquals(Color.parseColor("#EAF3F8"), title.currentTextColor)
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
        fixture(PairingBackend({ listOf(peer) }) { _, _, _ -> error("Unexpected enrollment") })
        launch().use { scenario ->
            scenario.awaitText("Fixture PC")
            scenario.onActivity { activity ->
                assertFalse(activity.window.decorView.hasText("Enter address manually"))
                assertFalse(activity.window.decorView.hasText("Scan QR code"))
            }
            scenario.click("Add connection")
            scenario.awaitText("Local network (LAN)")
            scenario.awaitText("Tailscale")
            scenario.awaitText("Save connection")
        }
    }

    @Test fun unreadableNearbyTrustDoesNotHideLegacyConnections() {
        val route = SavedConnection(PairingMode.LAN, "192.168.20.7", 48555)
        fixture(PairingBackend(list = { listOf(peer) }, routes = { assertEquals(peer, it); listOf(route) },
            listDevices = { PairingDevices(listOf(peer), peerStoreUnavailable = true) }) { _, _, _ -> error("Unexpected enrollment") })
        launch().use { scenario ->
            scenario.awaitText("192.168.20.7:48555")
            scenario.awaitText("Couldn’t read nearby pairings. Existing compatibility connections are still available.")
            scenario.onActivity { activity ->
                val buttons = activity.window.decorView.views<Button>()
                assertFalse(buttons.single { it.contentDescription == "Add device" }.isEnabled)
                assertTrue(buttons.single { it.contentDescription == "Add connection" }.isEnabled)
            }
        }
    }

    @Test fun launcherKeepsManualEntryBehindExplicitCompatibility(): Unit = launch().use { scenario ->
        scenario.awaitText("No paired devices")
        scenario.onActivity { activity ->
            val root = activity.window.decorView
            assertTrue(root.hasText("Clover Service"))
            assertFalse(root.hasText("Scan QR code"))
            assertFalse(root.hasText("Enter address manually"))
            val add = root.button("Add")
            val heading = root.views<TextView>().single { it.text.toString() == "Your devices" }
            assertSame(heading.parent, add.parent)
            assertEquals("Add device", add.contentDescription)
            assertNotNull(add.compoundDrawablesRelative[0])
        }
        scenario.openCompatibility()
        scenario.awaitText("Scan QR code")
        scenario.click("Enter address manually")
        scenario.awaitText("Enter the PC’s address")
        scenario.onActivity { activity ->
            val root = activity.window.decorView
            val field = root.views<EditText>().first()
            assertEquals("", field.text.toString())
            for (invalid in listOf("", "https://PC.local", syntheticOffer())) {
                field.setText(invalid)
                root.button("Connect").performClick()
                assertEquals("Enter the Windows PC hostname or IP address.", field.error.toString())
            }
        }
    }

    @Test fun addDeviceDisplaysScannablePeerQrInSecureWindow() {
        val now = java.time.Instant.now().epochSecond
        val payload = "clover-peer-qr-v1:${"AB".repeat(32)}:${now + 120}:${"12".repeat(32)}:L@192.168.1.10@48553,T@100.64.1.2@48553"
        val closed = CountDownLatch(1)
        fixture(PairingBackend(list = { emptyList() }, join = { _, _, _ -> error("No compatibility fallback") },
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
            scenario.awaitText("Your devices")
        }
    }

    @Test fun productionAddDeviceShowsLanStateWithoutSelectingAPeer() {
        val pairing = AndroidPairing(instrumentation.targetContext)
        val before = pairing.listDevices()
        launch().use { scenario ->
            scenario.click("Add device")
            scenario.awaitText("TCP port: 48553")
            val state = AtomicReference<String>()
            waitFor {
                scenario.onActivity { activity ->
                    val root = activity.window.decorView
                    state.set(root.views<TextView>().map { it.text.toString() }.firstOrNull {
                        it.startsWith("LAN addresses: ") || it == "No LAN listener addresses available."
                    })
                    assertFalse(root.hasText("Compatibility pairing"))
                }
                state.get() != null
            }
            android.util.Log.i("CloverNearbyUiTest", "Production Add device LAN listener opened: ${state.get().startsWith("LAN addresses: ")}")
            scenario.click("Cancel")
            scenario.awaitText("Your devices")
        }
        assertEquals(before, pairing.listDevices())
    }

    @Test fun nearbyRequestShowsAuthenticatedCodeAndPreservesLegacyRoutes() {
        val candidate = PeerCandidate("Discovery name", "B".repeat(64), InetAddress.getByName("192.168.20.8"))
        val enrolled = PairingPeer("Authenticated peer", candidate.fingerprint, emptyNetwork)
        val peers = AtomicReference(listOf(peer))
        val decisions = LinkedBlockingQueue<Boolean>()
        val route = SavedConnection(PairingMode.LAN, "192.168.20.7", 48555)
        val enrolledRoute = SavedConnection(PairingMode.LAN, "192.168.20.8", 48555)
        fixture(PairingBackend(list = peers::get, routes = {
            when (it) {
                peer -> listOf(route)
                enrolled -> listOf(enrolledRoute)
                else -> error("Unexpected device: $it")
            }
        },
            addPeers = { update, select, confirm, cancel ->
                assertNull(select())
                update(listOf("192.168.20.9"), listOf(candidate, candidate))
                val deadline = SystemClock.elapsedRealtime() + 10_000
                var selected: PeerCandidate? = null
                while (selected == null && SystemClock.elapsedRealtime() < deadline) {
                    cancel.check()
                    selected = select()
                    if (selected == null) SystemClock.sleep(20)
                }
                assertEquals(candidate, selected)
                assertNull(select())
                check(confirm(PairingChallenge(enrolled.name, challenge.code)).also { decisions.add(it) })
                peers.set(listOf(peer, enrolled))
                cancel.markEnrollmentConfirmed()
            }) { _, _, _ -> error("Nearby pairing must not try legacy enrollment") })
        launch().use { scenario ->
            scenario.awaitText("192.168.20.7:48555")
            scenario.click("Add device")
            scenario.awaitText("LAN addresses: 192.168.20.9")
            scenario.awaitText("TCP port: 48553")
            scenario.click("Discovery name · LAN · 192.168.20.8")
            waitFor { popupNode("0 4 2 7 1 9") != null }
            waitFor { popupNode(instrumentation.targetContext.getString(R.string.pairing_confirm_instructions, enrolled.name)) != null }
            assertNull(decisions.poll())
            clickPopup("Codes match")
            assertEquals(true, decisions.poll(10, TimeUnit.SECONDS))
            scenario.awaitText("Device paired.")
            scenario.awaitText(enrolled.name)
            scenario.click(enrolled.name)
            scenario.awaitText("192.168.20.8:48555")
            scenario.awaitText("192.168.20.7:48555")
            scenario.onActivity { activity ->
                assertEquals(1, activity.window.decorView.views<Button>().count { it.contentDescription == "Add connection" })
            }
        }
    }

    @Test fun incomingApprovalInterruptedAtSaveShowsUnconfirmedWithoutDowngrade() {
        val decisions = LinkedBlockingQueue<Boolean>()
        fixture(PairingBackend(list = { emptyList() }, addPeers = { _, select, confirm, cancellation ->
            assertNull(select())
            check(confirm(challenge).also { decisions.add(it) })
            try {
                cancellation.await(java.util.concurrent.CompletableFuture<Unit>())
            } catch (cancel: java.util.concurrent.CancellationException) {
                throw PairingUncertain(cancel)
            }
        }) { _, _, _ -> error("Nearby pairing must not try legacy enrollment") })
        launch().use { scenario ->
            scenario.click("Add device")
            waitFor { popupNode("0 4 2 7 1 9") != null }
            assertNull(decisions.poll())
            clickPopup("Codes match")
            assertEquals(true, decisions.poll(10, TimeUnit.SECONDS))
            scenario.click("Cancel")
            scenario.awaitText("Pairing could not be confirmed. Check the device lists on both devices before trying again.")
            scenario.onActivity { assertFalse(it.window.decorView.hasText("Compatibility pairing")) }
        }
    }

    @Test fun recreationCancelsNearbyPairingAndIgnoresLateCallbacks() {
        val listening = CountDownLatch(1)
        val cancelled = CountDownLatch(1)
        fixture(PairingBackend(list = { emptyList() }, addPeers = { update, _, confirm, cancellation ->
            listening.countDown()
            try {
                cancellation.await(java.util.concurrent.CompletableFuture<Unit>())
            } catch (cancel: java.util.concurrent.CancellationException) {
                update(listOf("192.168.20.9"), emptyList())
                assertFalse(confirm(challenge))
                cancelled.countDown()
                throw cancel
            }
        }) { _, _, _ -> error("Unexpected enrollment") })
        launch().use { scenario ->
            scenario.click("Add device")
            assertTrue(listening.await(10, TimeUnit.SECONDS))
            scenario.recreate()
            assertTrue(cancelled.await(10, TimeUnit.SECONDS))
            scenario.awaitText("No paired devices")
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertFalse(root.hasText("LAN addresses: 192.168.20.9"))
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
        }) { _, _, _ -> error("Unexpected enrollment") })
        launch().use { scenario ->
            scenario.awaitText("Saved connections")
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertFalse(root.hasText("Open LAN listener"))
                assertTrue(root.hasText("Connection tools"))
            }
            scenario.click("Connection tools")
            scenario.awaitText("Open LAN listener")
            scenario.awaitText("Open Tailscale listener")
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

    @Test fun tailscaleRefreshUiUsesTheSelectedPairedPcAndSeparateControlPort() {
        val saved = AtomicReference<List<SavedConnection>>(emptyList())
        val route = SavedConnection(PairingMode.TAILSCALE, "100.64.10.2", 48555)
        fixture(PairingBackend(list = { listOf(peer) }, routes = { saved.get() },
            reopen = { selected, mode, host, port, cancellation, opened ->
                assertEquals(peer, selected)
                assertEquals(PairingMode.TAILSCALE, mode)
                assertEquals("100.64.10.2", host)
                assertEquals(48553, port)
                opened(SavedConnection(mode, "100.64.10.3", port))
                cancellation.await(java.util.concurrent.CompletableFuture())
            }, refresh = { selected, target, _ ->
                assertEquals(peer, selected)
                assertEquals(PairingMode.TAILSCALE, target.mode)
                assertEquals("100.64.10.2", target.host)
                assertEquals(48553, target.port)
                assertNull(target.offer)
                saved.set(listOf(route))
                AutomaticRouteSetup.Exchange(listOf(route to AutomaticRouteSetup.Status.VERIFIED))
            }) { _, _, _ -> error("Unexpected enrollment") })
        launch().use { scenario ->
            scenario.awaitText("No saved connections.")
            scenario.click("Connection tools")
            scenario.click("Open Tailscale listener")
            if (InstrumentationRegistry.getArguments().getString("captureRefresh") == "true") {
                instrumentation.waitForIdleSync()
                val image = checkNotNull(instrumentation.uiAutomation.takeScreenshot())
                try {
                    val output = instrumentation.targetContext.getExternalFilesDir(null)!!.resolve("tailscale-listener-form.png")
                    output.outputStream().use { check(image.compress(Bitmap.CompressFormat.PNG, 100, it)) }
                } finally { image.recycle() }
            }
            scenario.onActivity { it.window.decorView.views<EditText>().single().setText("100.64.10.2") }
            scenario.click("Listen for route refresh")
            scenario.awaitText("Tailscale listener open at 100.64.10.3:48553 for up to 60 seconds.")
            scenario.click("Cancel")
            scenario.awaitText("No saved connections.")
            scenario.click("Connection tools")
            scenario.click("Refresh routes")
            scenario.click("Tailscale")
            scenario.onActivity { activity ->
                val fields = activity.window.decorView.views<EditText>()
                fields.first().setText("100.64.10.2")
                fields.last().setText("48555")
            }
            scenario.click("Start refresh")
            scenario.onActivity { activity ->
                val port = activity.window.decorView.views<EditText>().last()
                assertEquals("Use the refresh listener port. Port 48555 is for checks only.", port.error.toString())
                port.setText("")
            }
            scenario.click("Start refresh")
            scenario.awaitText("Refresh complete. LAN: not offered. Tailscale: verified and saved.")
            scenario.awaitText("100.64.10.2:48555")
        }
    }

    @Test fun connectionActionsStayOnTheSavedCoordinator() {
        val saved = AtomicReference<List<SavedConnection>>(emptyList())
        val reject = AtomicReference(true)
        fixture(PairingBackend(list = { listOf(peer) }, routes = { saved.get() },
            add = { selected, target, _ ->
                assertEquals(peer, selected)
                assertEquals(PairingMode.TAILSCALE, target.mode)
                assertNull(target.offer)
                SavedConnection(target.mode, target.host, target.port).also { saved.set(listOf(it)) }
            }, remove = { selected, route ->
                assertEquals(peer, selected)
                saved.set(saved.get() - route)
            }, check = { selected, _ ->
                assertEquals(peer, selected)
                if (reject.get()) throw ConnectionRejected()
                saved.get().single()
            }) { _, _, _ -> error("Unexpected enrollment") })
        launch().use { scenario ->
            scenario.awaitText("Fixture PC")
            scenario.click("Add connection")
            scenario.click("Tailscale")
            scenario.onActivity { activity ->
                activity.window.decorView.views<EditText>().first().setText("clover://100.64.10.2:48888")
            }
            scenario.click("Save connection")
            scenario.awaitText("100.64.10.2:48888")
            scenario.recreate()
            scenario.awaitText("100.64.10.2:48888")
            scenario.click("Test")
            scenario.awaitText("Couldn’t verify the paired PC and Clover network. No further routes were tried.")
            reject.set(false)
            scenario.click("Test")
            scenario.awaitText("Verified via Tailscale · 100.64.10.2:48888.")
            scenario.onActivity { assertFalse(it.window.decorView.hasText("Remove Tailscale connection")) }
            scenario.click("Tailscale connection options")
            clickPopup("Remove Tailscale connection")
            clickPopup("Cancel")
            assertEquals("100.64.10.2", saved.get().single().host)
            scenario.click("Tailscale connection options")
            clickPopup("Remove Tailscale connection")
            clickPopup("Remove connection")
            scenario.awaitText("No saved connections.")
            scenario.awaitText("Fixture PC")
            assertTrue(saved.get().isEmpty())
        }
    }

    @Test fun deviceMenuConfirmsRemovalAndReturnsToFirstPairing() {
        val peers = AtomicReference(listOf(peer))
        val saved = SavedConnection(PairingMode.TAILSCALE, "100.64.0.24", 48553)
        fixture(PairingBackend(list = { peers.get() }, routes = { listOf(saved) },
            unpair = { selected -> assertEquals(peer, selected); peers.set(emptyList()) },
            reopen = { _, _, _, _, _, _ -> error("Unexpected listener") }) { _, _, _ -> error("Unexpected enrollment") })
        launch().use { scenario ->
            scenario.awaitText("100.64.0.24:48553")
            instrumentation.waitForIdleSync()
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertTrue(root.hasText("Paired Windows PC"))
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
            scenario.click("Add device")
            scenario.awaitText("Nearby devices")
            scenario.click("Compatibility options")
            scenario.awaitText("This phone can have one compatibility pairing at a time. Remove that pairing before adding another older PC.")
            scenario.click("Cancel")
            scenario.awaitText("100.64.0.24:48553")
            instrumentation.waitForIdleSync()
            scenario.tap("Options for Fixture PC")
            clickPopup("Remove pairing")
            waitFor { popupNode("Remove pairing with Fixture PC?") != null }
            clickPopup("Cancel")
            assertEquals(listOf(peer), peers.get())
            waitFor { popupNode("Remove pairing with Fixture PC?") == null }
        }
        launch().use { scenario ->
            scenario.awaitText("100.64.0.24:48553")
            scenario.tap("Options for Fixture PC")
            clickPopup("Remove pairing")
            waitFor { popupNode("Remove pairing with Fixture PC?") != null }
            clickPopup("Remove pairing")
            scenario.awaitText("No paired devices")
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
    @Test fun scopedListenerRejectsBadDeviceAndClosesAnActiveSocketOnPathLoss() {
        val local = java.net.InetAddress.getByName("127.0.0.1")
        val port = java.net.ServerSocket(0, 1, local).use { it.localPort }
        val loss = java.util.concurrent.atomic.AtomicReference<() -> Unit>()
        val subscribed = java.util.concurrent.atomic.AtomicBoolean()
        val admitted = CountDownLatch(1)
        val stillLive = java.util.concurrent.atomic.AtomicBoolean(true)
        fun open(device: String) = com.everyonesoftware.clover.service.pairing.ScopedRouteListener.open(
            PairingMode.TAILSCALE, local, device, local, port, live = stillLive::get,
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
            }) { _, _, _ -> error("Unexpected enrollment") })
        try {
            launch().use { scenario ->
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

    @Test fun manualPageOffersLanAndTailscaleAndSeparatePort() {
        val requests = LinkedBlockingQueue<PairingTarget>()
        fixture(PairingBackend({ emptyList() }, addPeers = { _, _, _, _ -> throw IOException("No LAN binding") }) {
            target, _, _ -> requests.add(target); throw IOException("Fixture")
        })
        launch().use { scenario ->
            scenario.click("Add device")
            scenario.awaitText(instrumentation.targetContext.getString(R.string.pairing_nearby_failed))
            assertNull(requests.poll())
            scenario.click("Compatibility options")
            scenario.click("Enter address manually")
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertTrue(root.views<RadioButton>().single { it.text.toString() == "Local network (LAN)" }.isChecked)
                val fields = root.views<EditText>()
                assertEquals(listOf("PC hostname or IP address", "TCP port (default 48553)"), fields.map { it.hint.toString() })
                fields[0].setText("100.64.10.2")
                root.button("Connect").performClick()
                assertNotNull(fields[0].error)
                root.button("Tailscale").performClick()
                fields[0].setText("clover://pc.example.ts.net:1234")
                fields[1].setText("1235")
                root.button("Connect").performClick()
                assertNotNull(fields[1].error)
                assertNull(requests.poll())
                fields[1].setText("1234")
                root.button("Connect").performClick()
                assertEquals("Enter the Windows PC’s Tailscale IPv4 address.", fields[0].error.toString())
                assertNull(requests.poll())
                fields[0].setText("clover://100.64.10.2:1234")
                root.button("Connect").performClick()
            }
            val request = requests.poll(10, TimeUnit.SECONDS) ?: error("No typed manual pairing request")
            assertEquals(PairingMode.TAILSCALE, request.mode)
            assertEquals("100.64.10.2", request.host)
            assertEquals(1234, request.port)
            assertNull(request.offer)
            scenario.awaitText(instrumentation.targetContext.getString(R.string.pairing_failed_tailscale))
            assertNull(requests.poll())
        }
    }

    @Test fun productionJoinRejectsTailnetLiteralWithoutLocalVpnBeforeConfirmation() {
        val pairing = AndroidPairing(instrumentation.targetContext)
        val previous = pairing.list()
        val target = PairingTarget.manual("100.64.10.2", "1234", PairingMode.TAILSCALE)
        val failure = runCatching { pairing.join(target, { error("Unexpected confirmation") }, PairingCancellation()) }
            .exceptionOrNull()
        assertTrue(failure is IOException)
        assertEquals("No suitable active Tailscale VPN path to the pairing host.", failure?.message)
        assertEquals(previous, pairing.list())
    }

    @Test fun refreshWithNoVpnOrUnknownCoordinatorPreservesTheRealEnrollmentAndRoutes() {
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
                pairing.refreshRoutes(peer, PairingTarget.manual("100.64.10.2", "", PairingMode.TAILSCALE), PairingCancellation())
            }
            assertThrows(ConnectionUnavailable::class.java) {
                pairing.reopenTrusted(peer, PairingMode.TAILSCALE, "100.64.10.2", 48553, PairingCancellation()) {
                    error("Opened a Tailscale listener without an eligible VPN")
                }
            }
            assertThrows(ConnectionRejected::class.java) {
                pairing.reopenTrusted(peer.copy(networkId = UUID(0, 2)), PairingMode.TAILSCALE, "100.64.10.2", 48553,
                    PairingCancellation()) { error("Opened a listener for an unknown enrollment") }
            }
            assertEquals(enrollment, PairingTrust(context).read { identity })
            assertEquals(listOf(old), AndroidPairing(context).routes(peer))
        } finally {
            directory.deleteRecursively()
        }
    }

    @Test fun explicitApprovalWaitsForWorkerAndReopeningReadsSavedPeer() {
        val requests = LinkedBlockingQueue<String>()
        val decisions = LinkedBlockingQueue<Boolean>()
        val complete = CountDownLatch(1)
        val saved = AtomicReference<List<PairingPeer>>(emptyList())
        fixture(PairingBackend(saved::get) { input, confirm, _ ->
            requests.add(input.host)
            if (!confirm(challenge).also { decisions.add(it) }) throw PairingDeclined()
            check(complete.await(10, TimeUnit.SECONDS))
            saved.set(listOf(peer))
            peer
        })
        try {
            launch().use { scenario ->
                scenario.enterAddress("  pc.local  ")
                assertEquals("pc.local", requests.poll(10, TimeUnit.SECONDS))
                scenario.awaitText("Do these codes match?")
                scenario.onActivity { activity ->
                    val root = activity.window.decorView
                    assertTrue(root.hasText("0 4 2 7 1 9"))
                    assertTrue(root.views<TextView>().any { it.text.contains(peer.name) })
                    assertNull(decisions.poll())
                    root.button("Codes match").performClick()
                    assertFalse(root.hasText("Device paired."))
                }
                assertEquals(true, decisions.poll(10, TimeUnit.SECONDS))
                complete.countDown()
                scenario.awaitText("Device paired.")
                scenario.awaitText("Fixture PC")
                scenario.recreate()
                scenario.awaitText("Fixture PC")
            }
        } finally { complete.countDown() }
    }

    @Test fun mismatchDeclinesWithoutSaving() {
        val decisions = LinkedBlockingQueue<Boolean>()
        fixture(PairingBackend({ emptyList() }) { _, confirm, _ ->
            if (!confirm(challenge).also { decisions.add(it) }) throw PairingDeclined()
            error("Unexpected approval")
        })
        launch().use { scenario ->
            scenario.enterAddress("pc.local")
            scenario.awaitText("Do these codes match?")
            scenario.click("Codes don’t match")
            assertEquals(false, decisions.poll(10, TimeUnit.SECONDS))
            scenario.awaitText("Pairing was declined. No trust was added by this attempt.")
            scenario.awaitText("No paired devices")
        }
    }

    @Test fun recreationCancelsDecisionAndIgnoresOldResult() {
        val decisions = LinkedBlockingQueue<Boolean>()
        fixture(PairingBackend({ emptyList() }) { _, confirm, _ ->
            decisions.add(confirm(challenge))
            throw IOException("Late reply")
        })
        launch().use { scenario ->
            scenario.enterAddress("pc.local")
            scenario.awaitText("Do these codes match?")
            scenario.recreate()
            assertEquals(false, decisions.poll(10, TimeUnit.SECONDS))
            scenario.awaitText("No paired devices")
            scenario.onActivity { activity ->
                val root = activity.window.decorView
                assertFalse(root.hasText("Do these codes match?"))
                assertFalse(root.hasText("Device paired."))
            }
        }
    }

    @Test fun ambiguousSaveShowsUnconfirmedAndRefreshesWithoutRetry() {
        val requests = LinkedBlockingQueue<String>()
        fixture(PairingBackend({ emptyList() }) { input, confirm, _ ->
            requests.add(input.host)
            check(confirm(challenge))
            throw PairingUncertain(IOException("Synthetic acknowledgement loss"))
        })
        launch().use { scenario ->
            scenario.enterAddress("pc.local")
            scenario.awaitText("Do these codes match?")
            scenario.click("Codes match")
            scenario.awaitText("Pairing could not be confirmed. Check the device lists on both devices before trying again.")
            scenario.recreate()
            scenario.awaitText("Pairing could not be confirmed. Check the device lists on both devices before trying again.")
            scenario.click("Refresh paired devices")
            scenario.awaitText("No paired devices")
            assertEquals("pc.local", requests.poll(10, TimeUnit.SECONDS))
            assertNull(requests.poll())
        }
    }

    @Test fun deniedOrUnavailableCameraLeavesManualFallback() {
        fixture(PairingBackend({ emptyList() }) { _, _, _ -> error("Unexpected enrollment") })
        val context = instrumentation.targetContext
        assertEquals("Revoke camera before running this suite", PackageManager.PERMISSION_DENIED,
            context.checkSelfPermission(Manifest.permission.CAMERA))
        launch().use { scenario ->
            scenario.openCompatibility()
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
            scenario.awaitText(if (hasCamera) "Camera access wasn’t granted. You can still enter the PC’s address manually."
                else "The camera is unavailable. You can still enter the PC’s address manually.")
            scenario.click("Enter address manually")
            scenario.awaitText("Enter the PC’s address")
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

    private fun ActivityScenario<Activity>.enterAddress(address: String) {
        openCompatibility()
        click("Enter address manually")
        onActivity { activity ->
            activity.window.decorView.views<EditText>().first().setText(address)
        }
        click("Connect")
    }

    private fun ActivityScenario<Activity>.openCompatibility() {
        click("Add device")
        awaitText("Nearby devices")
        onActivity {
            assertTrue(it.window.decorView.hasText("Scan QR code"))
            assertTrue(it.window.decorView.hasText("Show QR code"))
            assertFalse(it.window.decorView.hasText("Enter address manually"))
        }
        click("Compatibility options")
        awaitText("Compatibility pairing")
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

private inline fun <reified T : View> View.views(): List<T> = descendants().filterIsInstance<T>().toList()
private fun View.descendants(): Sequence<View> = sequence {
    yield(this@descendants)
    if (this@descendants is ViewGroup) for (index in 0 until childCount) yieldAll(getChildAt(index).descendants())
}
private fun View.button(label: String): Button = views<Button>().single { it.text.toString() == label }
private fun View.hasText(label: String) = views<TextView>().any { it.text.toString() == label }
private fun AccessibilityNodeInfo.findNodes(): Sequence<AccessibilityNodeInfo> = sequence {
    yield(this@findNodes)
    for (index in 0 until childCount) getChild(index)?.let { yieldAll(it.findNodes()) }
}
