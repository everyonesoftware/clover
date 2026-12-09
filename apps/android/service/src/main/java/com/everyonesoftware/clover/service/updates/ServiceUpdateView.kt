package com.everyonesoftware.clover.service.updates

import android.app.Activity
import android.content.Intent
import android.view.ViewGroup.LayoutParams.MATCH_PARENT
import android.view.ViewGroup.LayoutParams.WRAP_CONTENT
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import androidx.core.view.ViewCompat
import com.everyonesoftware.clover.service.R
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

/** Native Settings section; installer/download work is owned by the application controller. */
internal class ServiceUpdateView(
 private val activity: Activity,
 private val controller: UpdateController = UpdateController.get(activity)
) : LinearLayout(activity) {
 private var observer: CoroutineScope? = null
 private var confirmationPoll: Job? = null
 private var disclosedOffer: AndroidRelease? = null
 private var showNotes = false
 private var showCommits = false
 private var feedback: String? = null
 init { orientation = VERTICAL }

 override fun onAttachedToWindow() {
  super.onAttachedToWindow()
  observer = CoroutineScope(Dispatchers.Main.immediate)
  observer?.launch { controller.state.collect(::render) }
  refresh()
 }

 override fun onDetachedFromWindow() {
  observer?.cancel()
  observer = null
  confirmationPoll = null
  super.onDetachedFromWindow()
 }

 fun refresh() { controller.refresh(false) }

 private fun render(state: UpdateState) {
  if (state.release != disclosedOffer) {
   disclosedOffer = state.release
   showNotes = false
   showCommits = false
  }
  val focus = (focusedChild as? Button)?.text
  removeAllViews()
  val idle = !state.busy && !state.session && !state.cleanupPending
  val offered = state.release != null && state.updateAvailable
  val heading = when {
   offered -> "Update available"
   state.checkStatus == UpdateCheckStatus.Current -> "Up to date"
   state.checkStatus == UpdateCheckStatus.Checking -> "Checking for updates…"
   state.checkStatus == UpdateCheckStatus.Failed -> "Couldn’t check for updates"
   else -> "Not checked yet"
  }
  text(heading, 20f).also { ViewCompat.setAccessibilityHeading(it, true) }
  if (offered) text("Version ${requireNotNull(state.release).version}")
  state.message.takeIf { it.isNotBlank() }?.let { text(it) }
  feedback?.let { text(it) }
  if (state.total > 0) text("${state.received * 100 / state.total}% downloaded")
  action("Check now", idle, controller::check)
  if (offered && !state.ready && !state.session && !state.cleanupPending) action("Download update", idle, controller::download)
  if (offered && state.ready && idle) {
   if (state.permission) action("Install Clover update", true, controller::install)
   else action("Allow installs from Clover", true) { open(controller.installer.permissionIntent()) }
  }
  if (state.confirmation && !state.cleanupPending) action("Continue installation", !state.busy) {
   controller.installer.confirmationIntent()?.let(::open)
  }
  if (state.busy || state.session || state.cleanupPending) action("Cancel update", true, controller::cancel)
  if (offered) {
   action(if (showNotes) "Hide what’s new" else "What’s new", true) {
    showNotes = !showNotes
    if (showNotes && state.notes.history == null && state.notes.unavailable == null) controller.loadNotes()
    render(controller.state.value)
   }
   if (showNotes) renderNotes(state)
  }
  for (index in 0 until childCount) (getChildAt(index) as? Button)?.takeIf { it.text == focus }?.requestFocus()
  // Android can report the final consent result after Settings has resumed. Keep polling
  // until the session ends, including while Continue installation is visible.
  if (!state.busy && state.session && !state.cleanupPending) {
   if (confirmationPoll?.isActive != true) confirmationPoll = observer?.launch {
    while (true) { delay(500); refresh() }
   }
  } else { confirmationPoll?.cancel(); confirmationPoll = null }
 }

 private fun renderNotes(state: UpdateState) {
  val history = state.notes.history
  when {
   state.notes.loading -> text("Loading what’s new…")
   state.notes.unavailable != null -> {
    text(state.notes.unavailable)
    action("Retry what’s new", true, controller::loadNotes)
   }
   history != null -> {
    if (history.changeCount == 0) text("No Android changes were found in this range.")
    for ((section, changes) in listOf("Improvements" to history.improvements, "Fixes" to history.fixes)) {
     if (changes.isNotEmpty()) {
      ViewCompat.setAccessibilityHeading(text(section, 18f), true)
      changes.forEach { text("• $it") }
     }
    }
    if (history.commits.isNotEmpty()) action(if (showCommits) "Hide commit details" else "Commit details", true) {
     showCommits = !showCommits
     render(controller.state.value)
    }
    if (showCommits) history.commits.forEach { text("${it.sha}\n${it.original}") }
   }
  }
 }

 private fun open(intent: Intent) {
  if (runCatching { activity.startActivity(intent) }.isFailure) {
   feedback = "Android couldn’t open the installer screen. Try again."
   render(controller.state.value)
  } else feedback = null
 }
 private fun text(value: String, size: Float = 16f) = TextView(context).apply {
  text = value
  textSize = size
  setTextColor(context.getColor(R.color.service_text))
  addView(this, LayoutParams(MATCH_PARENT, WRAP_CONTENT))
 }
 private fun action(title: String, enabled: Boolean, run: () -> Unit) = Button(context).apply {
  text = title
  isAllCaps = false
  isEnabled = enabled
  setOnClickListener { run() }
  addView(this, LayoutParams(MATCH_PARENT, WRAP_CONTENT))
 }
}
