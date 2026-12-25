package com.everyonesoftware.clover.service

import android.app.NotificationManager
import android.content.Context
import android.content.Intent
import android.view.View
import android.view.ViewGroup
import android.widget.TextView
import androidx.lifecycle.Lifecycle
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry

import com.everyonesoftware.clover.service.pairing.BackgroundAvailabilityService
import com.everyonesoftware.clover.service.pairing.ui.PairingActivity
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class BackgroundAvailabilityTest {
    @Test fun openingCloverStartsBackgroundSharingDespiteOldOptOutAndSettingsHasNoSwitches() {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val context = instrumentation.targetContext
        val notifications = context.getSystemService(NotificationManager::class.java)
        fun ongoing() = notifications.activeNotifications.singleOrNull {
            it.notification.extras.getString("android.title") == "Clover is available"
        }
        if (android.os.Build.VERSION.SDK_INT >= 33) {
            instrumentation.uiAutomation.executeShellCommand("pm grant ${context.packageName} android.permission.POST_NOTIFICATIONS").use {
                android.os.ParcelFileDescriptor.AutoCloseInputStream(it).readBytes()
            }
        }
        val preferences = context.getSharedPreferences("clover-availability", Context.MODE_PRIVATE)
        assertTrue(preferences.edit().putBoolean("backgroundHardware", false).commit())
        val serviceIntent = Intent(context, BackgroundAvailabilityService::class.java)
        try {
            ActivityScenario.launch(PairingActivity::class.java).use { scenario ->
                waitFor("Clover did not start from the visible Activity") { ongoing() != null }
                waitFor("Unpaired background startup did not report why TCP 48556 was skipped") {
                    overviewStartupLog().lineSequence().any { it == "port=48556 skipped reason=no_peers" }
                }
                scenario.onActivity { activity ->
                    find(activity.window.decorView) { it.contentDescription == "Settings" }
                        .also { assertNotNull("Clover Settings", it) }!!.performClick()
                    val root = activity.window.decorView
                    assertNotNull(find(root) { it is TextView && it.text.toString() == "Refresh paired devices" })
                    for (label in listOf("Keep Clover available", "Keep paired devices connected",
                        "Share hardware details in the background", "Stop")) {
                        assertNull(label, find(root) { it is TextView && it.text.toString() == label })
                    }
                }
                context.startActivity(Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_HOME).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                waitFor("Activity did not move to the background") { scenario.state == Lifecycle.State.CREATED }
                val backgroundNotification = ongoing()?.notification
                assertNotNull("Ongoing notification after leaving Clover", backgroundNotification)
                assertTrue(backgroundNotification!!.actions.isNullOrEmpty())
                instrumentation.runOnMainSync {
                    assertNotNull("Hardware must be available with no Devices view and a legacy opt-out",
                        BackgroundAvailabilityService.active?.overview?.hardwareGrant())
                    assertTrue("The service must own LAN maintenance with the Activity stopped",
                        BackgroundAvailabilityService.active?.overview?.maintainRoutes == true)
                }
            }
        } finally {
            context.stopService(serviceIntent)
            preferences.edit().remove("backgroundHardware").commit()
        }
        waitFor("Notification survived service stop") { ongoing() == null }
    }

    private fun overviewStartupLog(): String {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val descriptor = instrumentation.uiAutomation.executeShellCommand(
            "logcat -d --pid=${android.os.Process.myPid()} -v raw -s CloverOverview:I")
        return android.os.ParcelFileDescriptor.AutoCloseInputStream(descriptor).bufferedReader().use { it.readText() }
    }

    private fun find(view: View, matches: (View) -> Boolean): View? {
        if (matches(view)) return view
        if (view is ViewGroup) for (i in 0 until view.childCount) find(view.getChildAt(i), matches)?.let { return it }
        return null
    }

    private fun waitFor(message: String, condition: () -> Boolean) {
        val end = android.os.SystemClock.elapsedRealtime() + 5_000
        while (!condition() && android.os.SystemClock.elapsedRealtime() < end) Thread.sleep(50)
        assertTrue(message, condition())
    }
}
