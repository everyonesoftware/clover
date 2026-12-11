package com.everyonesoftware.clover.service.pairing

import android.content.Intent
import android.net.ConnectivityManager
import android.view.View
import android.view.ViewGroup
import android.widget.TextView
import androidx.lifecycle.Lifecycle
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.filters.SdkSuppress
import androidx.test.platform.app.InstrumentationRegistry
import com.everyonesoftware.clover.service.pairing.ui.PairingActivity
import com.everyonesoftware.clover.service.pairing.ui.PairingBackend
import java.io.File
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.security.KeyStore
import java.security.Signature
import java.security.cert.X509Certificate
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.X509KeyManager
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith

/** Kept at the existing exact CI instrumentation target. */
@RunWith(AndroidJUnit4::class)
@SdkSuppress(minSdkVersion = 29)
class LanMeshDeviceTest {
    @Test fun devicesKeepsAddDeviceAndRetiresTheSeparateNetworkWorkflow() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val file = File(context.noBackupFilesDir, "clover-lan-mesh-v1")
        val before = file.takeIf { it.isFile }?.readBytes()
        ActivityScenario.launch(PairingActivity::class.java).use { scenario ->
            scenario.awaitView { it.contentDescription == "Add device" && it.isEnabled }
            scenario.awaitView { it is TextView && it.text == "This Device" }
            scenario.onActivity { activity ->
                assertFalse("The separate LAN network card must not render", activity.window.decorView.descendants()
                    .filterIsInstance<TextView>().any { it.text in listOf("Join network", "Leave network", "LAN network") })
            }
        }
        assertArrayEquals(before, file.takeIf { it.isFile }?.readBytes())
    }
}

@RunWith(AndroidJUnit4::class)
@SdkSuppress(minSdkVersion = 29)
class PairedLanDeviceTest {
    @Test fun learnedRowHasNoPairedActionsAndLateVerificationCannotRenderAfterPause() {
        val closed = AtomicInteger()
        val callbacks = mutableListOf<(List<LearnedPairedDevice>) -> Unit>()
        val fixture = LearnedPairedDevice("a".repeat(64), "Learned device", false)
        val previous = PairingActivity.backendFactory
        PairingActivity.backendFactory = {
            PairingBackend({ emptyList() }, startPairedLan = { _, publish, _ ->
                callbacks += publish
                publish(listOf(fixture))
                object : PairedLanSurface {
                    override fun close() { closed.incrementAndGet() }
                    override fun pair(pin: String, attempt: PairingCancellation) = error("Unexpected Pair")
                }
            })
        }
        try {
            ActivityScenario.launch(PairingActivity::class.java).use { scenario ->
                scenario.awaitView { it is TextView && it.text == "Discovered · LAN not verified" }
                scenario.onActivity { activity ->
                    val label = activity.window.decorView.descendants().filterIsInstance<TextView>().single { it.text == fixture.name }
                    val row = (label.parent as View).parent as ViewGroup
                    assertFalse(row.isClickable)
                    assertFalse(row.descendants().any {
                        it.contentDescription in listOf("Pair with ${fixture.name}", "Options for ${fixture.name}")
                    })
                    callbacks.single()(listOf(fixture.copy(verified = true)))
                }
                scenario.awaitView { it is TextView && it.text == "Direct LAN connection verified" }
                scenario.moveToState(Lifecycle.State.CREATED)
                assertEquals(1, closed.get())
                callbacks.single()(listOf(fixture.copy(verified = true)))
                scenario.moveToState(Lifecycle.State.RESUMED)
                scenario.awaitView { it is TextView && it.text == "Discovered · LAN not verified" }
                scenario.onActivity { activity ->
                    callbacks.first()(listOf(fixture.copy(verified = true)))
                    assertFalse(activity.window.decorView.descendants().filterIsInstance<TextView>().any { it.text == "Direct LAN connection verified" })
                }
                InstrumentationRegistry.getInstrumentation().waitForIdleSync()
                scenario.onActivity { activity ->
                    assertFalse(activity.window.decorView.descendants().filterIsInstance<TextView>().any { it.text == "Direct LAN connection verified" })
                }
            }
        } finally { PairingActivity.backendFactory = previous }
    }

    @Test fun protectedIdentitySignsPersistsAndAuthenticatesBothNativeTlsRoles() {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val identity = DeviceIdentity.load(createIfMissing = true)
        val secret = "fixture-pass".toCharArray()
        val fixture = KeyStore.getInstance("PKCS12").apply {
            instrumentation.context.assets.open("peer-exchange/receiver.p12").use { load(it, secret) }
        }
        val alias = fixture.aliases().nextElement()
        val leaf = fixture.getCertificate(alias) as X509Certificate
        val fixtureKey = fixture.getKey(alias, secret) as java.security.PrivateKey
        val keyManager = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm()).run {
            init(fixture, secret)
            keyManagers.filterIsInstance<X509KeyManager>().single()
        }
        val a = identity.fingerprint.hex()
        val b = sha256(leaf.encoded).hex()
        val directory = java.nio.file.Files.createTempDirectory(instrumentation.targetContext.cacheDir.toPath(), "paired-lan-").toFile()
        val file = File(directory, "statements")
        try {
            val store = PairedLanStore(file)
            val addr = InetAddress.getByAddress(byteArrayOf(10, 0, 2, 16))
            val packet = store.local(identity.certificate, "Protected Android", listOf(addr), setOf(b), sign = identity::signPairedLan)
            assertArrayEquals(packet.bytes(), PairedLanStore(file).read(identity.certificate).getValue(a).bytes())
            val other = PairedLanWire.signed(PairedLanWire.body(leaf, 1, "Fixture", emptyList(), setOf(a))) { bytes ->
                Signature.getInstance("SHA256withRSA/PSS").run { initSign(fixtureKey); update(bytes); sign() }
            }
            fun exchange(androidServes: Boolean) {
                val loop = InetAddress.getLoopbackAddress()
                ServerSocket(0, 1, loop).use { listener ->
                    listener.soTimeout = 4_000
                    val server = CompletableFuture.runAsync {
                        listener.accept().use { raw ->
                            raw.soTimeout = 4_000
                            PairedLanProtocol.server(raw, if (androidServes) identity.keyManager(true) else keyManager,
                                if (androidServes) identity.certificate else leaf, { it == if (androidServes) b else a }, {}, accept = { peer, request, reply ->
                                assertEquals(peer, request.single().pin)
                                reply(listOf(if (androidServes) packet else other))
                            })
                        }
                    }
                    Socket(loop, listener.localPort).use { raw ->
                        raw.soTimeout = 4_000
                        val expected = if (androidServes) a else b
                        PairedLanProtocol.client(raw, if (androidServes) keyManager else identity.keyManager(),
                            if (androidServes) leaf else identity.certificate, expected, { it == expected }, {},
                            { listOf(if (androidServes) other else packet) }, { peer, reply -> assertEquals(peer, reply.single().pin) })
                    }
                    server.get(6, TimeUnit.SECONDS)
                }
            }
            exchange(androidServes = false)
            exchange(androidServes = true)
            fun enroll(androidServes: Boolean) {
                val loop = InetAddress.getLoopbackAddress()
                val expected = if (androidServes) a else b
                val clientPin = if (androidServes) b else a
                val serverCode = CompletableFuture<PairingChallenge>()
                val saved = CompletableFuture<PairingPeer>()
                ServerSocket(0, 1, loop).use { listener ->
                    listener.soTimeout = 4_000
                    val server = CompletableFuture.runAsync {
                        listener.accept().use { raw ->
                            val attempt = PairingCancellation()
                            attempt.run(raw) {
                                PairedLanProtocol.server(raw, if (androidServes) identity.keyManager(true) else keyManager,
                                    if (androidServes) identity.certificate else leaf, { it == clientPin }, {},
                                    accept = { _, _, _ -> error("Introduced pairing sent a bundle") },
                                    attempt = attempt, introduced = { _, exchange -> exchange(IntroducedEnrollment("Receiver",
                                        { it == clientPin }, { serverCode.complete(it); true }, { saved.complete(it) })) })
                            }
                            assertTrue(attempt.confirmedEnrollment)
                        }
                    }
                    Socket(loop, listener.localPort).use { raw ->
                        val attempt = PairingCancellation()
                        attempt.run(raw) {
                            PairedLanProtocol.introduce(raw, if (androidServes) keyManager else identity.keyManager(),
                                if (androidServes) leaf else identity.certificate, expected, attempt, {},
                                IntroducedEnrollment("Initiator", { it == expected }, {
                                    assertEquals(serverCode.get(5, TimeUnit.SECONDS).code, it.code)
                                    assertFalse(saved.isDone)
                                    true
                                }, { assertEquals(expected, it.fingerprint) }))
                        }
                        assertTrue(attempt.confirmedEnrollment)
                    }
                    server.get(6, TimeUnit.SECONDS)
                    assertEquals(clientPin, saved.getNow(null).fingerprint)
                }
            }
            enroll(androidServes = false)
            enroll(androidServes = true)
        } finally { directory.deleteRecursively() }
    }
}

@RunWith(AndroidJUnit4::class)
@SdkSuppress(minSdkVersion = 29)
class PairedLanScopedDeviceTest {
    private val instrumentation get() = InstrumentationRegistry.getInstrumentation()
    private val context get() = instrumentation.targetContext

    private fun requireOwned() = assumeTrue("Requires a disposable owned AVD and host fixture",
        InstrumentationRegistry.getArguments().getString("ownedPairedLanEmulator") == "true")

    @Test fun prepareFixture() {
        requireOwned()
        assertFalse(File(context.noBackupFilesDir, "clover-peer-trust-v1").exists())
        val identity = DeviceIdentity.load(createIfMissing = true)
        File(context.filesDir, "paired-lan-fixture-pin").writeText(identity.fingerprint.hex())
    }

    @Test fun learnsThenVerifiesWithoutTheIntroducerOverTheScopedWifiPath() {
        requireOwned()
        val identity = DeviceIdentity.load(createIfMissing = false)
        val trust = PeerTrust(context)
        val routes = ConnectionStore(context)
        assertTrue(trust.read { identity.fingerprint }.isEmpty())
        val legacy = File(context.noBackupFilesDir, "clover-lan-mesh-v1")
        val graph = File(context.noBackupFilesDir, "clover-paired-lan-v1")
        val marker = File(context.filesDir, "paired-lan-fixture-ready")
        assertFalse(legacy.exists() || graph.exists() || marker.exists())
        val obsolete = byteArrayOf(7, 2, 5)
        legacy.writeBytes(obsolete)
        val fixture = KeyStore.getInstance("PKCS12").apply {
            instrumentation.context.assets.open("peer-exchange/receiver.p12").use { load(it, "fixture-pass".toCharArray()) }
        }
        val pin = sha256(fixture.getCertificate(fixture.aliases().nextElement()).encoded).hex()
        val enrollment = trust.save(identity.fingerprint, PairingPeer("Fixture introducer", pin, emptyNetwork), null)
        val route = SavedConnection(PairingMode.LAN, "10.0.2.2", AutomaticRouteSetup.PORT)
        val cm = context.getSystemService(ConnectivityManager::class.java)
        val path = AutomaticLanPath(cm, LanRouteExclusions(cm))
        val scope = checkNotNull(path.select(InetAddress.getByAddress(byteArrayOf(10, 0, 2, 2))))
        fun claim() = ScopedRouteListener.openPairedLan(scope.local, scope.device, { false }, { true }) { _, _ -> }
        val eligibleListener = claim()?.let { it.close(); it.finished.get(4, TimeUnit.SECONDS); true } ?: false
        try {
            routes.savePeer(enrollment, PairingCancellation(), listOf(route)) { }
            ActivityScenario.launch(PairingActivity::class.java).use { scenario ->
                scenario.awaitView(18) { it is TextView && it.text == "Fixture learned" }
                scenario.awaitView { it is TextView && it.text == "Discovered · LAN not verified" }
                if (eligibleListener) assertNull(claim()?.also { it.close() })
                assertArrayEquals(obsolete, legacy.readBytes())
                assertEquals(listOf(enrollment.peer), trust.read { identity.fingerprint })
                marker.writeText("switch to the learned peer")
                scenario.awaitView(22) { it is TextView && it.text == "Direct LAN connection verified" }
                scenario.moveToState(Lifecycle.State.CREATED)
                if (eligibleListener) {
                    assertNull("The exact scoped listener port stays bound after the Activity pauses",
                        claim()?.also { it.close() })
                }
                stopBackgroundAvailability()
                if (eligibleListener) {
                    val end = System.nanoTime() + TimeUnit.SECONDS.toNanos(5)
                    var released = false
                    while (!released && System.nanoTime() < end) {
                        released = claim()?.let { it.close(); true } ?: false
                        if (!released) Thread.sleep(50)
                    }
                    assertTrue("Stopping background availability released the exact scoped listener port", released)
                }
            }
            assertEquals(listOf(enrollment.peer), trust.read { identity.fingerprint })
            assertEquals(listOf(route), routes.readPeer(enrollment))
            val stored = PairedLanStore(graph).read(identity.certificate)
            assertEquals(3, stored.size)
            assertEquals(setOf(pin), stored.getValue(identity.fingerprint.hex()).neighbors)
        } finally {
            stopBackgroundAvailability()
            routes.retirePeer(enrollment)
            trust.remove({ identity.fingerprint }, pin)
            legacy.delete()
            marker.delete()
        }
    }

    private fun stopBackgroundAvailability() {
        context.stopService(Intent(context, BackgroundAvailabilityService::class.java))
        val end = System.nanoTime() + TimeUnit.SECONDS.toNanos(5)
        do {
            var stopped = false
            instrumentation.runOnMainSync { stopped = BackgroundAvailabilityService.active == null }
            if (stopped) return
            Thread.sleep(50)
        } while (System.nanoTime() < end)
        throw AssertionError("Background availability did not stop")
    }
}

private fun ActivityScenario<PairingActivity>.awaitView(seconds: Long = 8, match: (View) -> Boolean) {
    val deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(seconds)
    do {
        var found = false
        onActivity { found = it.window.decorView.descendants().any(match) }
        if (found) return
        Thread.sleep(25)
    } while (System.nanoTime() < deadline)
    throw AssertionError("Expected Devices label or action did not render")
}

private fun View.descendants(): Sequence<View> = sequence {
    yield(this@descendants)
    if (this@descendants is ViewGroup) for (index in 0 until childCount) yieldAll(getChildAt(index).descendants())
}
