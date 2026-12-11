package com.everyonesoftware.clover.service.pairing

import android.app.Notification
import android.app.NotificationManager
import android.content.ContextWrapper
import android.content.Intent
import android.graphics.Rect
import android.os.Build
import android.os.ParcelFileDescriptor
import android.os.SystemClock
import android.view.InputDevice
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.view.accessibility.AccessibilityNodeInfo
import android.widget.TextView
import androidx.lifecycle.Lifecycle
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.filters.SdkSuppress
import androidx.test.platform.app.InstrumentationRegistry
import com.everyonesoftware.clover.service.pairing.ui.PairingActivity
import com.everyonesoftware.clover.service.pairing.ui.PairingBackend
import java.io.File
import java.io.IOException
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.security.KeyStore
import java.security.cert.X509Certificate
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicReference
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.X509KeyManager
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith

/** The service, notifications, Activity and TLS are real; loopback replaces only LAN scope and graph admission. */
@RunWith(AndroidJUnit4::class)
@SdkSuppress(minSdkVersion = 29)
class BackgroundIntroducedPairingTest {
    private val instrumentation = InstrumentationRegistry.getInstrumentation()
    private val context = instrumentation.targetContext
    private val notifications = context.getSystemService(NotificationManager::class.java)
    private val title = "Clover pairing request"
    private fun notice(name: String) = notifications.activeNotifications.singleOrNull {
        it.notification.extras.getString("android.title") == name
    }?.notification

    @Test fun backgroundMutualTlsRequestOpensCodeButRequiresExplicitApprovalOnBothSides() {
        verifyBackgroundRequest()
        verifyLiveActivation(fromQr = false)
        verifyLiveActivation(fromQr = true)
    }

    private fun verifyBackgroundRequest() = withBackground { approve, _ ->
        Exchange(approve).use { exchange ->
            val clientCode = exchange.code.get(8, TimeUnit.SECONDS)
            waitFor("generic notification") { notice(title) != null }
            val alert = checkNotNull(notice(title))
            assertEquals(Notification.VISIBILITY_PRIVATE, alert.visibility)
            assertTrue(alert.flags and Notification.FLAG_LOCAL_ONLY != 0)
            assertEquals("Open Clover to review the request.", alert.extras.getString("android.text"))
            assertFalse(alert.extras.toString().contains("Fixture initiator"))
            assertNull(exchange.serverSaved.get())
            assertNull(exchange.clientSaved.get())

            if (Build.VERSION.SDK_INT >= 33) {
                shell("cmd statusbar expand-notifications")
                tapVisible(title)
            } else {
                // The headless API 29 image does not expose this row to accessibility.
                // Exercise the exact posted activation, not a reconstructed Activity intent.
                alert.contentIntent.send()
            }
            val spaced = clientCode.toList().joinToString(" ")
            waitFor("matching code in the real dialog") { nodes().any { it.contentDescription == "Confirmation code: $spaced" } }
            assertNull(exchange.serverSaved.get())
            assertNull(exchange.clientSaved.get())
            waitFor("reviewed notification withdrawn") { notice(title) == null }
            tapVisible("Codes match")
            assertNull(exchange.serverSaved.get())
            assertNull(exchange.clientSaved.get())
            exchange.clientApproval.complete(true)
            assertNull(exchange.server.get(8, TimeUnit.SECONDS))
            assertNull(exchange.client.get(8, TimeUnit.SECONDS))
            assertEquals(exchange.fixturePin, exchange.serverSaved.get()?.fingerprint)
            assertEquals(exchange.androidPin, exchange.clientSaved.get()?.fingerprint)
        }
    }

    private fun verifyLiveActivation(fromQr: Boolean) {
        val existing = PairingPeer("Fixture saved device", "AB".repeat(32), UUID(0, 1))
        val qrStarted = CompletableFuture<Unit>()
        val qrCancelled = CompletableFuture<Unit>()
        val finishQr = CompletableFuture<Unit>()
        withBackground(background = false, list = { listOf(existing) }, showQr = { _, _, attempt ->
            qrStarted.complete(Unit)
            try { attempt.await(CompletableFuture<Unit>()) } finally {
                qrCancelled.complete(Unit)
                finishQr.get(10, TimeUnit.SECONDS)
            }
        }) { approve, scenario ->
            try {
                scenario.onActivity { it.onBackPressedDispatcher.onBackPressed() }
                if (fromQr) {
                    click(scenario, "Add device")
                    click(scenario, "Show QR code")
                    qrStarted.get(8, TimeUnit.SECONDS)
                } else {
                    click(scenario, existing.name)
                    click(scenario, "Add connection")
                    waitFor("saved route form") { nodes().any { it.text?.toString()?.equals("Save connection", ignoreCase = true) == true } }
                }
                Exchange(approve).use { exchange ->
                    val code = exchange.code.get(8, TimeUnit.SECONDS).toList().joinToString(" ")
                    waitFor("request over active form or QR") { notice(title) != null }
                    val alert = checkNotNull(notice(title))
                    if (Build.VERSION.SDK_INT >= 33) {
                        shell("cmd statusbar expand-notifications")
                        tapVisible(title)
                    } else alert.contentIntent.send()
                    if (fromQr) {
                        qrCancelled.get(8, TimeUnit.SECONDS)
                        assertNotNull("The request remains pending while QR settles", notice(title))
                        assertFalse(nodes().any { it.contentDescription == "Confirmation code: $code" })
                        finishQr.complete(Unit)
                    }
                    waitFor("matching code after leaving the competing page") { nodes().any { it.contentDescription == "Confirmation code: $code" } }
                    tapVisible("Codes don’t match")
                    assertNotNull(exchange.server.get(8, TimeUnit.SECONDS))
                    assertNull(exchange.serverSaved.get())
                }
            } finally { finishQr.complete(Unit) }
        }
    }

    @Test fun backgroundStopWithdrawsPendingRequestAndCannotSaveEitherSide() {
        verifyStop()
        for (enrollment in Enrollment.entries) verifyUncertainSave(enrollment)
    }

    private fun verifyStop() = withBackground { approve, _ ->
        Exchange(approve).use { exchange ->
            exchange.code.get(8, TimeUnit.SECONDS)
            waitFor("pending notification") { notice(title) != null }
            val activation = checkNotNull(notice(title)?.contentIntent)
            stop()
            waitFor("pending notification withdrawn") { notice(title) == null }
            exchange.clientApproval.complete(true)
            assertNotNull(exchange.server.get(8, TimeUnit.SECONDS))
            assertNotNull(exchange.client.get(8, TimeUnit.SECONDS))
            assertNull(exchange.serverSaved.get())
            assertNull(exchange.clientSaved.get())
            assertThrows(android.app.PendingIntent.CanceledException::class.java) { activation.send() }
        }
    }

    private enum class Enrollment { INTRODUCED, NEARBY, QR }

    private fun verifyUncertainSave(enrollment: Enrollment) {
        val directory = File(context.cacheDir, "uncertain-${UUID.randomUUID()}").apply { check(mkdir()) }
        val isolated = object : ContextWrapper(context) { override fun getNoBackupFilesDir() = directory }
        val identity = DeviceIdentity.load(createIfMissing = true)
        val peer = PairingPeer("Fixture saved after approval", "CD".repeat(32), emptyNetwork)
        val served = AtomicReference<List<PairingPeer>>()
        val expected = AtomicReference<PairingPeer>()
        fun read() = PeerTrust(isolated).read { identity.fingerprint }
        fun save(value: PairingPeer) { PeerTrust(isolated).save(identity.fingerprint, value, null) }
        fun loseAcknowledgement(confirm: (PairingChallenge) -> Boolean) {
            check(confirm(PairingChallenge(peer.name, "135792")))
            save(peer)
            throw PairingUncertain(IOException("Fixture lost acknowledgement after save"))
        }
        try {
            withBackground(background = false, list = ::read, serve = { served.set(read()) },
                nearby = { confirm -> if (enrollment == Enrollment.NEARBY) loseAcknowledgement(confirm) },
                showQr = { _, confirm, _ -> loseAcknowledgement(confirm) }) { approve, scenario ->
                waitFor("initial serving snapshot") { served.get() == emptyList<PairingPeer>() }
                when (enrollment) {
                    Enrollment.INTRODUCED -> Exchange(approve, ::save).use { exchange ->
                        val spaced = exchange.code.get(8, TimeUnit.SECONDS).toList().joinToString(" ")
                        waitFor("introduced notification from Settings") { notice(title) != null }
                        checkNotNull(notice(title)).contentIntent.send()
                        waitFor("introduced confirmation") { nodes().any { it.contentDescription == "Confirmation code: $spaced" } }
                        tapVisible("Codes match")
                        exchange.clientApproval.complete(true)
                        assertTrue(exchange.server.get(8, TimeUnit.SECONDS) is PairingUncertain)
                        expected.set(checkNotNull(exchange.serverSaved.get()))
                    }
                    Enrollment.NEARBY, Enrollment.QR -> {
                        scenario.onActivity { it.onBackPressedDispatcher.onBackPressed() }
                        expected.set(peer)
                        click(scenario, "Add device")
                        if (enrollment == Enrollment.QR) click(scenario, "Show QR code")
                        tapVisible("Codes match")
                    }
                }
                val durable = listOf(expected.get())
                waitFor("locally saved device listed with the uncertain outcome") { nodes().let { all ->
                    all.any { it.text?.toString()?.contains("Pairing could not be confirmed") == true } &&
                        all.any { it.text?.toString() == expected.get().name }
                } }
                assertEquals(durable, read())
                waitFor("$enrollment background serving snapshot reloaded from disk") { served.get() == durable }
            }
        } finally { directory.deleteRecursively() }
    }

    private fun withBackground(background: Boolean = true, list: () -> List<PairingPeer> = { emptyList() },
        serve: () -> Unit = {}, nearby: ((PairingChallenge) -> Boolean) -> Unit = {},
        showQr: ((String?) -> Unit, (PairingChallenge) -> Boolean, PairingCancellation) -> Unit = { _, _, _ -> error("Unexpected QR") },
        run: (IntroducedApproval, ActivityScenario<PairingActivity>) -> Unit) {
        shell("input keyevent 82")
        if (Build.VERSION.SDK_INT >= 33) shell("pm grant ${context.packageName} android.permission.POST_NOTIFICATIONS")
        val previous = PairingActivity.backendFactory
        val approval = AtomicReference<IntroducedApproval>()
        val connected = AtomicReference<PairingCancellation?>()
        PairingActivity.backendFactory = { appContext ->
            PairingBackend(list, serveOverview = { serve() }, showPeerQr = showQr,
                addPeers = { _, _, _, confirm, attempt -> nearby(confirm); attempt.await(CompletableFuture<Unit>()) },
                startPairedLan = { _, _, owner ->
                approval.set(IntroducedApproval({ attempt, challenge ->
                    connected.set(attempt)
                    try { owner.confirm(attempt, challenge) } finally { connected.compareAndSet(attempt, null) }
                }, owner.received))
                object : PairedLanSurface {
                    override fun pair(pin: String, attempt: PairingCancellation): Unit = error("No outgoing UI operation")
                    override fun close() { connected.getAndSet(null)?.cancel() }
                }
            }, startBackgroundAvailability = { BackgroundAvailabilityService.startFromVisibleActivity(appContext) })
        }
        try {
            assertNull(notice("Clover is available"))
            ActivityScenario.launch(PairingActivity::class.java).use { scenario ->
                waitFor("foreground service and its listener") { notice("Clover is available") != null && approval.get() != null }
                scenario.onActivity { activity ->
                    find(activity.window.decorView) { it.contentDescription == "Settings" }!!.performClick()
                }
                if (background) {
                    shell("input keyevent KEYCODE_HOME")
                    waitFor("Clover backgrounded") { scenario.state == Lifecycle.State.CREATED }
                }
                run(checkNotNull(approval.get()), scenario)
            }
        } finally {
            stop()
            shell("cmd statusbar collapse")
            PairingActivity.backendFactory = previous
        }
    }

    private fun click(scenario: ActivityScenario<PairingActivity>, label: String) {
        waitFor("enabled $label") {
            var clicked = false
            scenario.onActivity { activity ->
                clicked = find(activity.window.decorView) { it.isEnabled && it.isClickable &&
                    (it.contentDescription?.toString() == label || (it is TextView && it.text.toString() == label)) }
                    ?.performClick() == true
            }
            clicked
        }
    }

    private fun stop() {
        context.stopService(Intent(context, BackgroundAvailabilityService::class.java))
        waitFor("service stopped") { notice("Clover is available") == null }
    }

    private class Exchange(approval: IntroducedApproval, saveBeforeDisconnect: ((PairingPeer) -> Unit)? = null) : AutoCloseable {
        private val instrumentation = InstrumentationRegistry.getInstrumentation()
        private val android = DeviceIdentity.load(createIfMissing = true)
        private val storePassword = "fixture-pass".toCharArray()
        private val store = KeyStore.getInstance("PKCS12").apply {
            // This public test identity uses the PKCS#12 algorithms supported on API 29.
            instrumentation.context.assets.open("peer-exchange/receiver.p12").use { load(it, storePassword) }
        }
        private val leaf = store.getCertificate(store.aliases().nextElement()) as X509Certificate
        private val key = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm()).run {
            init(store, storePassword)
            keyManagers.filterIsInstance<X509KeyManager>().single()
        }
        val androidPin = android.fingerprint.hex()
        val fixturePin = sha256(leaf.encoded).hex()
        val serverSaved = AtomicReference<PairingPeer>()
        val clientSaved = AtomicReference<PairingPeer>()
        val code = CompletableFuture<String>()
        val clientApproval = CompletableFuture<Boolean>()
        private val listener = ServerSocket(0, 1, InetAddress.getLoopbackAddress()).apply { soTimeout = 8_000 }
        private val receive = PairingCancellation()
        private val send = PairingCancellation()
        val server = CompletableFuture.supplyAsync {
            val error = runCatching {
                listener.accept().use { socket ->
                    receive.run(socket) {
                        PairedLanProtocol.server(socket, android.keyManager(true), android.certificate, { it == fixturePin },
                            receive::check, accept = { _, _, _ -> error("Unexpected regular ALPN") }, attempt = receive,
                            introduced = { _, exchange ->
                                exchange(IntroducedEnrollment("Fixture Android", { it == fixturePin },
                                    { challenge -> approval.confirm(receive, challenge) }, { peer ->
                                        serverSaved.set(peer)
                                        if (saveBeforeDisconnect != null) {
                                            saveBeforeDisconnect(peer)
                                            receive.cancel()
                                        }
                                    }))
                            })
                    }
                }
            }.exceptionOrNull()
            receive.cancel()
            approval.received(receive, error as? Exception)
            error
        }
        val client = CompletableFuture.supplyAsync {
            runCatching {
                Socket(InetAddress.getLoopbackAddress(), listener.localPort).use { socket ->
                    send.run(socket) {
                        PairedLanProtocol.introduce(socket, key, leaf, androidPin, send, send::check,
                            IntroducedEnrollment("Fixture initiator", { it == androidPin }, { challenge ->
                                code.complete(challenge.code)
                                send.await(clientApproval)
                            }, clientSaved::set))
                    }
                }
            }.exceptionOrNull()
        }
        override fun close() {
            receive.cancel()
            send.cancel()
            listener.close()
        }
    }

    private fun tapVisible(text: String) {
        var bounds: Rect? = null
        waitFor("visible action $text") {
            val node = nodes().firstOrNull { it.isVisibleToUser && it.text?.toString()?.equals(text, ignoreCase = true) == true }
            bounds = node?.let { Rect().apply { it.getBoundsInScreen(this) } }?.takeUnless { it.isEmpty }
            bounds != null
        }
        val point = checkNotNull(bounds)
        val now = SystemClock.uptimeMillis()
        for (action in listOf(MotionEvent.ACTION_DOWN, MotionEvent.ACTION_UP)) {
            val event = MotionEvent.obtain(now, SystemClock.uptimeMillis(), action, point.exactCenterX(), point.exactCenterY(), 0)
            try {
                event.source = InputDevice.SOURCE_TOUCHSCREEN
                assertTrue(instrumentation.uiAutomation.injectInputEvent(event, true))
            } finally { event.recycle() }
        }
    }

    private fun nodes(): List<AccessibilityNodeInfo> {
        fun descendants(node: AccessibilityNodeInfo): Sequence<AccessibilityNodeInfo> = sequence {
            yield(node)
            for (i in 0 until node.childCount) node.getChild(i)?.let { yieldAll(descendants(it)) }
        }
        return instrumentation.uiAutomation.rootInActiveWindow?.let { descendants(it).toList() }.orEmpty()
    }

    private fun shell(command: String) = instrumentation.uiAutomation.executeShellCommand(command).use {
        ParcelFileDescriptor.AutoCloseInputStream(it).readBytes()
    }

    private fun find(view: View, matches: (View) -> Boolean): View? {
        if (matches(view)) return view
        if (view is ViewGroup) for (i in 0 until view.childCount) find(view.getChildAt(i), matches)?.let { return it }
        return null
    }

    private fun waitFor(label: String, condition: () -> Boolean) {
        val deadline = SystemClock.elapsedRealtime() + 8_000
        while (!condition()) {
            assertTrue("Did not observe $label", SystemClock.elapsedRealtime() < deadline)
            Thread.sleep(50)
        }
    }
}
