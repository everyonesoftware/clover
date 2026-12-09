package com.everyonesoftware.clover.service.updates

import android.content.Intent
import android.content.pm.PackageInstaller
import android.os.SystemClock
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.TextView
import androidx.test.core.app.ActivityScenario
import androidx.test.platform.app.InstrumentationRegistry
import com.everyonesoftware.clover.service.R
import com.everyonesoftware.clover.service.pairing.ui.PairingActivity
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class UpdateSettingsTest {
 @Test fun lateConsentRejectionClearsPendingConfirmationInResumedSettings() {
  val instrumentation = InstrumentationRegistry.getInstrumentation()
  val context = instrumentation.targetContext
  val installer = AndroidUpdateInstaller(context)
  val prefs = installer.preferences
  val installed = installer.installed()
  assertTrue("Device wrapper must enable install permission for the consent fixture", installer.canInstall())
  try {
   val apk = stageServiceApk(instrumentation.context, installer.directory)
   val files = JSONArray()
    .put(JSONObject().put("name", apk.name).put("bytes", apk.length()).put("sha256", fixtureSha256(apk)))
    .put(JSONObject().put("name", "Clover-android-SHA256SUMS").put("bytes", 1).put("sha256", "a".repeat(64)))
   val release = JSONObject().put("schemaVersion", 1).put("platform", "android").put("signing", "release-key")
    .put("count", 2).put("version", "0.1.2").put("tag", "v0.1.2").put("sourceCommit", "a".repeat(40)).put("files", files)
   assertTrue(prefs.edit().putString("release", release.toString()).commit())

   ActivityScenario.launch(PairingActivity::class.java).use { scenario ->
    scenario.onActivity { activity ->
     val settings = activity.window.decorView.descendants().single {
      it.isClickable && it.contentDescription?.toString() == activity.getString(R.string.pairing_settings)
     }
     assertTrue(settings.performClick())
    }
    await("Verified update was not ready to install") {
     var clicked = false
     scenario.onActivity { activity ->
      clicked = activity.window.decorView.button("Install Clover update")?.takeIf { it.isEnabled }?.performClick() == true
     }
     clicked
    }
    await("Real OS session did not reach pending confirmation") { installer.confirmationIntent() != null }
    val id = installer.sessionId
    assertTrue(id >= 0)
    val sessions = context.packageManager.packageInstaller
    assertTrue(sessions.getSessionInfo(id)?.isSealed == true)
    val token = requireNotNull(prefs.getString("token", null))

    scenario.recreate()
    await("Resumed Settings did not display the pending confirmation") {
     var pending = false
     scenario.onActivity { activity ->
      pending = activity.window.decorView.button("Continue installation")?.isEnabled == true
     }
     pending
    }
    // Deliver only the final rejection at a controlled point after resume has observed
    // real Android consent. Never launch or approve the installer in this race test.
    instrumentation.runOnMainSync {
     UpdateResultReceiver().onReceive(context, Intent()
      .putExtra("ownedSession", id).putExtra("token", token)
      .putExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE_ABORTED))
    }
    assertEquals(PackageInstaller.STATUS_FAILURE_ABORTED, prefs.getInt("status", Int.MIN_VALUE))
    assertNull(sessions.getSessionInfo(id))
    await("Resumed Settings stayed on stale confirmation after the late rejection") {
     var retry = false
     scenario.onActivity { activity ->
      val root = activity.window.decorView
      retry = root.button("Continue installation") == null && root.button("Cancel update") == null &&
       root.button("Install Clover update")?.isEnabled == true && root.descendants().filterIsInstance<TextView>()
        .any { it.text.toString() == "Installation cancelled. You can retry." }
     }
     retry
    }
    assertEquals(installed, installer.installed())
   }
  } finally {
   installer.cancel()
   installer.directory.deleteRecursively()
   prefs.edit().clear().commit()
  }
 }

 private fun await(message: String, condition: () -> Boolean) {
  val deadline = SystemClock.elapsedRealtime() + 15_000
  do {
   if (condition()) return
   SystemClock.sleep(25)
  } while (SystemClock.elapsedRealtime() < deadline)
  fail(message)
 }

 private fun View.button(label: String) = descendants().filterIsInstance<Button>().singleOrNull { it.text.toString() == label }
 private fun View.descendants(): Sequence<View> = sequence {
  yield(this@descendants)
  if (this@descendants is ViewGroup) {
   for (i in 0 until childCount) yieldAll(getChildAt(i).descendants())
  }
 }
}
