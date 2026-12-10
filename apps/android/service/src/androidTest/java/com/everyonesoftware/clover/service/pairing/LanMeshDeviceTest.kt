package com.everyonesoftware.clover.service.pairing

import android.net.ConnectivityManager
import android.view.View
import android.view.ViewGroup
import android.view.inspector.WindowInspector
import android.widget.Button
import android.widget.EditText
import android.widget.TextView
import androidx.lifecycle.Lifecycle
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.filters.SdkSuppress
import androidx.test.platform.app.InstrumentationRegistry
import com.everyonesoftware.clover.service.pairing.ui.PairingActivity
import java.io.File
import java.net.InetAddress
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
@SdkSuppress(minSdkVersion = 29)
class LanMeshDeviceTest {
    @Test fun joinWithoutAQualifiedPairingOffersNoTextEntryOrSubmit() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val file = File(context.noBackupFilesDir, "clover-lan-mesh-v1")
        assertFalse(file.exists())
        ActivityScenario.launch(PairingActivity::class.java).use { scenario ->
            scenario.awaitText("Join network", click = true)
            scenario.onActivity { activity ->
                val views = activity.window.decorView.children()
                assertFalse("Join must not accept pasted text", views.any { it is EditText })
                assertFalse(views.filterIsInstance<Button>().any { it.text == "Join network" && it.isEnabled })
            }
            scenario.awaitText("A verified local network route to a paired device is needed.")
        }
        assertFalse(file.exists())
    }

}

/** Explicitly opt-in: populate and delete only disposable mesh state on a task-owned emulator. */
@RunWith(AndroidJUnit4::class)
@SdkSuppress(minSdkVersion = 29)
class LanMeshInteropDeviceTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val arguments get() = InstrumentationRegistry.getArguments()
    private val meshFile get() = File(context.noBackupFilesDir, "clover-lan-mesh-v1")

    @Test fun confirmedLeaveRecoversUnreadableMeshWithoutRemovingIdentityPairingOrRoutes() {
        assumeTrue("Requires a fresh, explicitly owned emulator.", arguments.getString("ownedMeshEmulator") == "true")
        assertFalse(meshFile.exists())
        val local = DeviceIdentity.load(createIfMissing = true).fingerprint
        val trusted = PeerTrust(context)
        assertTrue(trusted.read { local }.isEmpty())
        val peer = PairingPeer("Fixture peer", "A".repeat(64), emptyNetwork)
        val enrollment = trusted.save(local, peer, null)
        val route = SavedConnection(PairingMode.LAN, "192.168.12.13", AutomaticRouteSetup.PORT)
        val routes = ConnectionStore(context)
        val invalid = byteArrayOf(1, 2, 3)
        try {
            routes.savePeer(enrollment, PairingCancellation(), listOf(route)) { }
            meshFile.writeBytes(invalid)
            ActivityScenario.launch(PairingActivity::class.java).use { scenario ->
                scenario.awaitText("Leave network", click = true)
                scenario.clickMeshDialogButton(android.R.id.button2)
                assertTrue(meshFile.readBytes().contentEquals(invalid))
                val watchStarted = CompletableFuture<Unit>()
                val retireWatch = CompletableFuture<Unit>()
                // Hold a different foreground's startup across activity recreation. Leave must
                // retire it before deleting even though the activity that confirmed has gone away.
                val other = checkNotNull(LanMeshSessions.start({
                    object : LanMeshBackend by AndroidLanMesh(context) {
                        override fun watch(changed: () -> Unit): AutoCloseable {
                            watchStarted.complete(Unit)
                            retireWatch.join()
                            return AutoCloseable {}
                        }
                    }
                }, {}))
                try {
                    watchStarted.get(5, TimeUnit.SECONDS)
                    scenario.awaitText("Leave network", click = true)
                    scenario.clickMeshDialogButton(android.R.id.button1)
                    scenario.recreate()
                    scenario.awaitText(context.getString(com.everyonesoftware.clover.service.R.string.mesh_leaving))
                    scenario.onActivity { activity ->
                        assertFalse(activity.window.decorView.children().filterIsInstance<Button>().any {
                            it.text == "Join network" || it.text == "Leave network"
                        })
                    }
                    assertTrue(meshFile.readBytes().contentEquals(invalid))
                } finally {
                    val leaving = LanMeshSessions.leaving
                    retireWatch.complete(Unit)
                    other.close()
                    leaving?.get(5, TimeUnit.SECONDS)
                }
                scenario.awaitText("Left the LAN network on this device.")
                scenario.awaitText("Join network")
            }
            assertFalse(meshFile.exists())
            assertTrue(DeviceIdentity.load(createIfMissing = false).fingerprint.contentEquals(local))
            assertEquals(enrollment, PeerTrust(context).enrollment(peer) { local })
            assertEquals(listOf(route), ConnectionStore(context).readPeer(enrollment))
        } finally {
            meshFile.delete()
            routes.retirePeer(enrollment)
            trusted.remove({ local }, peer.fingerprint)
        }
    }

    @Test fun prepareOwnedIdentity() {
        assumeTrue("Requires a fresh, explicitly owned emulator.", arguments.getString("ownedMeshEmulator") == "true")
        assertFalse(meshFile.exists())
        assertFalse(File(context.noBackupFilesDir, "clover-peer-trust-v1").exists())
        val identity = DeviceIdentity.load(createIfMissing = true)
        File(context.filesDir, "mesh-fixture-pin").writeText(identity.fingerprint.hex())
    }

    @Test fun confirmAndSyncOverScopedWifi() {
        assumeTrue("Requires a fresh, explicitly owned emulator.", arguments.getString("ownedMeshEmulator") == "true")
        val local = DeviceIdentity.load(createIfMissing = false).fingerprint
        val trusted = PeerTrust(context)
        val admin = PairingPeer("Admin", File(context.filesDir, "mesh-fixture-admin-pin").readText(), emptyNetwork)
        val manager = context.getSystemService(ConnectivityManager::class.java)
        val lan = AutomaticLanPath(manager, PairingVpn(manager))
        val remote = InetAddress.getByAddress(byteArrayOf(10, 0, 2, 2))
        val scope = checkNotNull(lan.select(remote))
        val guest = scope.local
        assertFalse(meshFile.exists())
        assertTrue(trusted.read { local }.isEmpty())
        val routes = ConnectionStore(context)
        val enrollment = trusted.save(local, admin, null)
        val noLan = trusted.save(local, PairingPeer("Tailscale only", "A".repeat(64), emptyNetwork), null)
        val offLink = trusted.save(local, PairingPeer("Off link", "B".repeat(64), emptyNetwork), null)
        val capability = ScopedRouteListener.openMesh(guest, scope.device, { false }, { true }) { _, _ -> error("No input") }
        val canListen = capability != null
        capability?.close()
        try {
            routes.savePeer(enrollment, PairingCancellation(), listOf(SavedConnection(PairingMode.LAN, "10.0.2.2", 48555))) { }
            routes.savePeer(noLan, PairingCancellation(), listOf(SavedConnection(PairingMode.TAILSCALE, "100.80.2.3", 48555))) { }
            routes.savePeer(offLink, PairingCancellation(), listOf(SavedConnection(PairingMode.LAN, "192.168.88.91", 48555))) { }
            ActivityScenario.launch(PairingActivity::class.java).use { scenario ->
                scenario.awaitText("Join network", click = true)
                scenario.onActivity { activity ->
                    val views = activity.window.decorView.children()
                    assertEquals(listOf("Admin"), views.filterIsInstance<android.widget.RadioButton>().map { it.text.toString() }.toList())
                    assertFalse(views.any { it is EditText })
                    assertFalse(views.filterIsInstance<Button>().single { it.text == "Join network" }.isEnabled)
                }
                scenario.awaitText("Admin", click = true)
                assertFalse(meshFile.exists())
                fun failure(feedback: Int) {
                    scenario.awaitText("Join network", click = true)
                    scenario.awaitText(context.getString(feedback))
                    assertFalse(meshFile.exists())
                }
                failure(com.everyonesoftware.clover.service.R.string.mesh_join_authentication)
                failure(com.everyonesoftware.clover.service.R.string.mesh_join_authentication)
                failure(com.everyonesoftware.clover.service.R.string.mesh_not_admitted)
                failure(com.everyonesoftware.clover.service.R.string.mesh_join_confirmation)
                failure(com.everyonesoftware.clover.service.R.string.mesh_join_confirmation)
                scenario.awaitText("Join network", click = true)
                scenario.awaitText("Members · revision 2")
                scenario.awaitText("Members · revision 3")
                scenario.awaitText("Offline member")
                scenario.awaitText("From this device: not verified")
                scenario.awaitText(if (canListen) "This device can receive checks while Devices is open."
                    else "Unable to receive checks on this local network.")
                scenario.onActivity { activity ->
                    activity.window.decorView.children().filterIsInstance<Button>().single {
                        it.contentDescription == "Check connection to Admin"
                    }.performClick()
                }
                scenario.awaitText("From this device: checking…")
                scenario.awaitText("From this device: verified this session")
                scenario.awaitText("Members · revision 4")
                scenario.onActivity { activity ->
                    assertFalse(activity.window.decorView.children().filterIsInstance<TextView>().any { it.text == "Offline member" })
                }
                scenario.awaitText("To this device: no check received")
                assertEquals(4L, LanMeshStore(meshFile, trusted).read { local }!!.revision)
                assertEquals(setOf(admin, noLan.peer, offLink.peer), trusted.read { local }.toSet())
                fun claim() = ScopedRouteListener.openMesh(guest, scope.device, { false }, { true }) { _, _ -> }
                if (canListen) {
                    assertEquals(null, claim()?.also { it.close() })
                    scenario.moveToState(Lifecycle.State.CREATED)
                    var reopened = false
                    repeat(40) {
                        if (!reopened) {
                            reopened = claim()?.let { it.close(); true } ?: false
                            if (!reopened) Thread.sleep(50)
                        }
                    }
                    assertTrue("Leaving foreground must close the exact scoped port", reopened)
                    scenario.moveToState(Lifecycle.State.RESUMED)
                    scenario.awaitText("This device can receive checks while Devices is open.")
                    assertEquals(null, claim()?.also { it.close() })
                }
                scenario.awaitText("Leave network", click = true)
                scenario.clickMeshDialogButton(android.R.id.button1)
                scenario.awaitText("Left the LAN network on this device.")
                assertFalse(meshFile.exists())
                assertEquals(setOf(admin, noLan.peer, offLink.peer), trusted.read { local }.toSet())
                if (canListen) {
                    assertTrue("Confirmed Leave must close the exact scoped port before reporting success",
                        claim()?.let { it.close(); true } ?: false)
                }
                scenario.awaitText("Join network", click = true)
                scenario.awaitText("Admin", click = true)
                failure(com.everyonesoftware.clover.service.R.string.mesh_join_unavailable)
            }
        } finally {
            meshFile.delete()
            for (saved in listOf(enrollment, noLan, offLink)) {
                routes.retirePeer(saved)
                trusted.remove({ local }, saved.peer.fingerprint)
            }
            File(context.filesDir, "mesh-fixture-pin").delete()
            File(context.filesDir, "mesh-fixture-admin-pin").delete()
        }
    }
}

private fun ActivityScenario<PairingActivity>.clickMeshDialogButton(id: Int) = onActivity {
    WindowInspector.getGlobalWindowViews().mapNotNull { root -> root.findViewById<Button>(id) }.single().performClick()
}

private fun ActivityScenario<PairingActivity>.awaitText(text: String, click: Boolean = false) {
    repeat(180) {
        var found = false
        onActivity { activity ->
            val view = activity.window.decorView.children().filterIsInstance<TextView>().firstOrNull {
                it.text == text && (!click || it.isEnabled && it.isClickable)
            }
            if (view != null) {
                found = true
                if (click) view.performClick()
            }
        }
        if (found) return
        Thread.sleep(50)
    }
    throw AssertionError("Missing control or status: $text")
}

private fun View.children(): Sequence<View> = sequence {
    yield(this@children)
    if (this@children is ViewGroup) for (index in 0 until childCount) yieldAll(getChildAt(index).children())
}
