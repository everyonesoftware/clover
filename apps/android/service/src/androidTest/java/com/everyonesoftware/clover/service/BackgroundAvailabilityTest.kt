package com.everyonesoftware.clover.service

import android.app.NotificationManager
import android.content.Context
import android.content.Intent
import android.view.View
import android.view.ViewGroup
import android.widget.TextView
import androidx.test.core.app.ActivityScenario
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry

import com.everyonesoftware.clover.service.pairing.ui.PairingActivity
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class BackgroundAvailabilityTest {
    @Test fun visibleOptInKeepsCloverAvailableAfterHomeAndNotificationStopRetiresIt() {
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
        ActivityScenario.launch(PairingActivity::class.java).use { scenario ->
            assertTrue(ongoing() == null)
            scenario.onActivity { activity ->
                find(activity.window.decorView) { it.contentDescription == "Settings" }
                    .also { assertNotNull("Clover Settings", it) }!!.performClick()
                find(activity.window.decorView) { it is TextView && it.text == "Keep Clover available" }
                    .also { assertNotNull("Visible availability opt-in", it) }!!.performClick()
            }
            waitFor { ongoing() != null }
            context.startActivity(Intent(Intent.ACTION_MAIN).addCategory(Intent.CATEGORY_HOME).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
            instrumentation.waitForIdleSync()
            val action = ongoing()?.notification?.actions?.singleOrNull { it.title == "Stop" }
            assertNotNull("Stop action", action)
            action!!.actionIntent.send()
            waitFor { ongoing() == null }
        }
    }

    private fun find(view: View, matches: (View) -> Boolean): View? {
        if (matches(view)) return view
        if (view is ViewGroup) for (i in 0 until view.childCount) find(view.getChildAt(i), matches)?.let { return it }
        return null
    }

    private fun waitFor(condition: () -> Boolean) {
        val end = android.os.SystemClock.elapsedRealtime() + 5_000
        while (!condition() && android.os.SystemClock.elapsedRealtime() < end) Thread.sleep(50)
        assertTrue("Notification did not reach expected state", condition())
    }
}
