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
    @Test fun explicitJoinRejectsMalformedInvitationWithoutWritingMeshState() {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val file = File(context.noBackupFilesDir, "clover-lan-mesh-v1")
        assertFalse(file.exists())
        ActivityScenario.launch(PairingActivity::class.java).use { scenario ->
            scenario.awaitText("Join network", click = true)
            scenario.onActivity { activity ->
                val invitation = activity.window.decorView.children().filterIsInstance<EditText>().single()
                invitation.setText("not an invitation")
                activity.window.decorView.children().filterIsInstance<Button>().single { it.text == "Join network" }.performClick()
            }
            scenario.awaitText("Invalid network invitation. Ask the administrator to copy it again.")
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
        val (text, notAdmitted, wrongSource) = File(context.filesDir, "mesh-fixture-invitation").readLines()
        val invited = LanMeshWire.invitation(text)
        val local = DeviceIdentity.load(createIfMissing = false).fingerprint
        val trusted = PeerTrust(context)
        val admin = PairingPeer("Admin", invited.adminPin, emptyNetwork)
        val guest = invited.members.getValue(local.hex()).address
        val manager = context.getSystemService(ConnectivityManager::class.java)
        val lan = AutomaticLanPath(manager, PairingVpn(manager))
        val remote = InetAddress.getByAddress(byteArrayOf(10, 0, 2, 2))
        val scope = checkNotNull(lan.select(remote))
        assertEquals(guest, scope.local)
        assertFalse(meshFile.exists())
        assertTrue(trusted.read { local }.isEmpty())
        assertThrows(MeshAdminPairingMissing::class.java) {
            AndroidLanMesh(context).join(text, PairingCancellation(), { }, { it() })
        }
        assertFalse(meshFile.exists())
        val capability = ScopedRouteListener.openMesh(guest, scope.device, { false }, { true }) { _, _ -> error("No input") }
        val canListen = capability != null
        capability?.close()
        try {
            ActivityScenario.launch(PairingActivity::class.java).use { scenario ->
                scenario.awaitText("Join network", click = true)
                val unavailable = "Could not reach the administrator over the local network. Connect both devices to the same Wi-Fi or Ethernet network and keep Devices open on the administrator."
                fun failure(invitation: String, feedback: String) {
                    scenario.submitMeshInvitation(invitation)
                    scenario.awaitText(feedback)
                    assertFalse(meshFile.exists())
                }
                failure(notAdmitted, "This invitation does not include this device. Ask the administrator to add it and send a new invitation.")
                failure(text, "Pair directly with the network administrator in Add Device, then try the invitation again.")
                trusted.save(local, admin, null)
                failure(wrongSource, unavailable)
                failure(text, "Could not authenticate the administrator. Check that this invitation came from the device you paired with and that it supports TLS 1.3.")
                failure(text, "The administrator did not confirm this invitation. Ask them to check your membership and send a new invitation.")
                scenario.submitMeshInvitation(text)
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
                assertEquals(listOf(admin), trusted.read { local })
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
                assertEquals(listOf(admin), trusted.read { local })
                if (canListen) {
                    assertTrue("Confirmed Leave must close the exact scoped port before reporting success",
                        claim()?.let { it.close(); true } ?: false)
                }
                scenario.awaitText("Join network", click = true)
                failure(text, unavailable) // The fixture has now closed its TCP listener.
            }
        } finally {
            meshFile.delete()
            if (admin in trusted.read { local }) trusted.remove({ local }, admin.fingerprint)
            File(context.filesDir, "mesh-fixture-pin").delete()
            File(context.filesDir, "mesh-fixture-invitation").delete()
        }
    }
}

private fun ActivityScenario<PairingActivity>.clickMeshDialogButton(id: Int) = onActivity {
    WindowInspector.getGlobalWindowViews().mapNotNull { root -> root.findViewById<Button>(id) }.single().performClick()
}

private fun ActivityScenario<PairingActivity>.submitMeshInvitation(text: String) = onActivity { activity ->
    activity.window.decorView.children().filterIsInstance<EditText>().single().setText(text)
    val submit = activity.window.decorView.children().filterIsInstance<Button>().single { it.text == "Join network" }
    assertTrue(submit.isEnabled)
    submit.performClick()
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
