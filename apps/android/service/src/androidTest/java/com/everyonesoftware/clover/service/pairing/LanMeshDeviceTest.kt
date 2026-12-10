package com.everyonesoftware.clover.service.pairing

import android.net.ConnectivityManager
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.EditText
import android.widget.TextView
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.filters.SdkSuppress
import androidx.test.platform.app.InstrumentationRegistry
import androidx.lifecycle.Lifecycle
import com.everyonesoftware.clover.service.pairing.ui.PairingActivity
import java.io.File
import java.net.InetAddress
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
            scenario.awaitText("Invalid network invitation.")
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

    @Test fun prepareOwnedIdentity() {
        assumeTrue("Requires a fresh, explicitly owned emulator.", arguments.getString("ownedMeshEmulator") == "true")
        assertFalse(meshFile.exists())
        assertFalse(File(context.noBackupFilesDir, "clover-peer-trust-v1").exists())
        val identity = DeviceIdentity.load(createIfMissing = true)
        File(context.filesDir, "mesh-fixture-pin").writeText(identity.fingerprint.hex())
    }

    @Test fun confirmAndSyncOverScopedWifi() {
        assumeTrue("Requires a fresh, explicitly owned emulator.", arguments.getString("ownedMeshEmulator") == "true")
        val text = File(context.filesDir, "mesh-fixture-invitation").readText()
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
        assertThrows(MeshNotAdmitted::class.java) {
            AndroidLanMesh(context).join(text, PairingCancellation(), { }, { it() })
        }
        assertFalse(meshFile.exists())
        val capability = ScopedRouteListener.openMesh(guest, scope.device, { false }, { true }) { _, _ -> error("No input") }
        val canListen = capability != null
        capability?.close()
        trusted.save(local, admin, null)
        try {
            ActivityScenario.launch(PairingActivity::class.java).use { scenario ->
                scenario.awaitText("Join network", click = true)
                scenario.onActivity { activity ->
                    activity.window.decorView.children().filterIsInstance<EditText>().single().setText(text)
                    activity.window.decorView.children().filterIsInstance<Button>().single { it.text == "Join network" }.performClick()
                }
                scenario.awaitText("Members · revision 2")
                scenario.awaitText("Members · revision 3")
                scenario.awaitText("Offline member")
                scenario.awaitText(if (canListen) "This device can receive checks while Devices is open."
                    else "Unable to receive checks on this local network.")
                scenario.onActivity { activity ->
                    activity.window.decorView.children().filterIsInstance<Button>().single {
                        it.contentDescription == "Check connection to Admin"
                    }.performClick()
                }
                scenario.awaitText("From this device: checking…")
                scenario.awaitText("From this device: verified this session")
                scenario.awaitText("To this device: no check received")
                scenario.awaitText("From this device: not verified")
                assertEquals(3L, LanMeshStore(meshFile, trusted).read { local }!!.revision)
                assertEquals(listOf(admin), trusted.read { local })
                if (canListen) {
                    fun claim() = ScopedRouteListener.openMesh(guest, scope.device, { false }, { true }) { _, _ -> }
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
                }
            }
        } finally {
            meshFile.delete()
            trusted.remove({ local }, admin.fingerprint)
            File(context.filesDir, "mesh-fixture-pin").delete()
            File(context.filesDir, "mesh-fixture-invitation").delete()
        }
    }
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
