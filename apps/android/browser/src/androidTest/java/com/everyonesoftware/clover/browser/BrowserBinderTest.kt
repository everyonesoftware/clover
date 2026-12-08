package com.everyonesoftware.clover.browser

import android.os.ParcelFileDescriptor
import androidx.compose.ui.test.*
import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.test.junit4.createAndroidComposeRule
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.test.platform.app.InstrumentationRegistry
import com.everyonesoftware.clover.client.CloverConnection
import org.json.JSONObject
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import java.io.File
import java.util.concurrent.TimeUnit

class BrowserBinderTest {
 @get:Rule val compose = createAndroidComposeRule<MainActivity>()
 @Test fun realImportedItemOpensDetailsAndHistory() {
  val context = InstrumentationRegistry.getInstrumentation().targetContext
  val name = "Browser fixture ${System.nanoTime()}.txt"
  val file = File(context.cacheDir, "fixture.txt").apply { writeText("real service bytes") }
  CloverConnection(context).use { connection ->
   val api = connection.connect().get(30, TimeUnit.SECONDS)
   ParcelFileDescriptor.open(file, ParcelFileDescriptor.MODE_READ_ONLY).use {
    val response = JSONObject(api.importFile(name, "text/plain", it)); assertTrue(response.toString(), response.getBoolean("ok"))
   }
  }
  compose.waitUntil(30_000) { !compose.onNodeWithContentDescription("Refresh").fetchSemanticsNode().config.contains(SemanticsProperties.Disabled) }
  compose.onNodeWithContentDescription("Refresh").performClick()
  compose.onNode(hasSetTextAction()).performTextInput(name)
  val itemCard = hasText(name) and hasClickAction() and !hasSetTextAction()
  compose.waitUntil(30_000) { compose.onAllNodes(itemCard).fetchSemanticsNodes().size == 1 }
  fun snapshot(name: String) {
   val bitmap = requireNotNull(InstrumentationRegistry.getInstrumentation().uiAutomation.takeScreenshot())
   File(context.getExternalFilesDir(null), "$name.png").outputStream().use { bitmap.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, it) }
   bitmap.recycle()
  }
  compose.onNode(itemCard).assertIsDisplayed()
  val window = compose.activity.window
  val decor = window.decorView
  val ime = WindowInsetsCompat.Type.ime()
  // System Back can finish the Activity when no software keyboard is showing.
  compose.runOnIdle { WindowCompat.getInsetsController(window, decor).hide(ime) }
  compose.waitUntil(10_000) {
   compose.runOnIdle { ViewCompat.getRootWindowInsets(decor)?.isVisible(ime) == false }
  }
  compose.onNode(itemCard).assertIsDisplayed()
  snapshot("items-grid")
  compose.onNode(itemCard).performClick()
  compose.waitUntil(30_000) { compose.onAllNodesWithText("Attributes").fetchSemanticsNodes().isNotEmpty() }
  compose.onNodeWithText("Attributes").assertIsDisplayed()
  compose.onAllNodesWithText("18 bytes").onFirst().assertExists()
  compose.onNodeWithText("Export current version").assertExists()
  snapshot("item-details")
  compose.onNodeWithTag("details").performScrollToNode(hasText("Version history"))
  compose.onNodeWithText("Version history").assertIsDisplayed()
  file.delete()
 }
 @Test fun deferredFeaturesAreHonest() {
  compose.onNodeWithText("Queries").performClick()
  compose.onNodeWithText("Saved queries are not implemented in this local slice.").assertIsDisplayed()
  compose.onNodeWithText("Settings").performClick()
  compose.waitUntil(10_000) { compose.onAllNodesWithText("Current Version: 0.1.0").fetchSemanticsNodes().isNotEmpty() }
  compose.onNodeWithText("Current Version: 0.1.0").assertIsDisplayed()
  compose.onNodeWithText("Check now").assertIsEnabled()
 }
}
