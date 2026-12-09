package com.everyonesoftware.clover.service.updates

import android.content.Context
import com.everyonesoftware.clover.service.BuildConfig
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.nio.file.Files

internal enum class UpdateCheckStatus { Unknown, Checking, Current, Failed }

internal data class UpdateState(
 val release: AndroidRelease? = null, val busy: Boolean = false, val ready: Boolean = false,
 val received: Long = 0, val total: Long = 0, val message: String = "Check now for a newer Android version.",
 val checkStatus: UpdateCheckStatus = UpdateCheckStatus.Unknown,
 val updateAvailable: Boolean = false, val session: Boolean = false, val confirmation: Boolean = false, val permission: Boolean = false,
 val cleanupPending: Boolean = false, val notes: ChangelogState = ChangelogState()
) {
 fun beginNotes(request: Long): UpdateState = copy(notes = ChangelogState(request = request, loading = true))
 fun completeNotes(offer: AndroidRelease, request: Long, history: ChangeHistory?, unavailable: String?): UpdateState {
  if (release != offer || notes.request != request) return this
  return copy(notes = ChangelogState(request, history = history, unavailable = unavailable))
 }
 fun withOffer(offer: AndroidRelease?): UpdateState = copy(release = offer, notes = if (release == offer) notes else ChangelogState())
}
internal data class ChangelogState(val request: Long = 0, val loading: Boolean = false, val history: ChangeHistory? = null, val unavailable: String? = null)

/** Finalization is separate so the real cancellation boundary can be exercised without Android. */
internal fun finishUpdateOperation(gate: UpdateGate, state: MutableStateFlow<UpdateState>, cancel: () -> Unit) {
 try {
  if (gate.cancelled) {
   cancel()
   state.update { it.copy(session = false, confirmation = false, ready = false, cleanupPending = false, message = "Update cancelled. Installed versions are unchanged unless Android already completed an approved install.") }
  }
 } catch (_: Exception) {
  // cancel() owns the durable journal. Do not clear it or claim sessions were released.
  state.update { it.copy(confirmation = false, ready = false, cleanupPending = true,
   message = "Update cancellation cleanup is pending. Tap Cancel update to retry. Recorded installer ownership is retained; installed versions may already have changed after an approved install.") }
 } finally {
  try { state.update { it.copy(busy = false) } } finally { gate.leave() }
 }
}

/** Process-owned work survives Activity recreation. Private preferences/session IDs survive process death.
 * Interrupted downloads are never resumed as trusted bytes: retry discards partials and revalidates the APK.
 */
internal class UpdateController(context: Context, private val client: ReleaseClient = ReleaseClient()) {
 val installer = AndroidUpdateInstaller(context)
 private val prefs = installer.preferences
 private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
 private val gate = UpdateGate()
 private val mutable = MutableStateFlow(UpdateState())
 val state = mutable.asStateFlow()
 private val notesClient = ReleaseClient()
 private val notesSequence = java.util.concurrent.atomic.AtomicLong()
 fun loadNotes() {
  val snapshot = mutable.value
  val offer = snapshot.release ?: return
  if (snapshot.notes.loading) return
  val request = notesSequence.incrementAndGet()
  mutable.update { if (it.release == offer) it.beginNotes(request) else it }
  scope.launch {
   var sourceResolved = false
   val cancelled = { mutable.value.release != offer || mutable.value.notes.request != request }
   try {
    val installed = installer.installed()
    val base = notesClient.installedSource(installed.code, installed.version, BuildConfig.BUILD_SOURCE_COMMIT, installed.debuggable, cancelled)
    sourceResolved = true
    val history = notesClient.changelog(base, offer.sourceCommit, cancelled)
    mutable.update { it.completeNotes(offer, request, history, null) }
   } catch (_: Exception) {
    val reason = if (sourceResolved) "Couldn’t load what’s new." else "Installed source identity is unavailable."
    mutable.update { it.completeNotes(offer, request, null, reason) }
   }
  }
 }
 private fun operation(showBusy: Boolean = true, cleanupRetry: Boolean = false, action: () -> Unit) {
  if (!gate.enter()) return
  if (mutable.value.cleanupPending && !cleanupRetry) { gate.leave(); return }
  if (showBusy) mutable.update { it.copy(busy = true) }
  scope.launch {
   try { action() }
   catch (_: java.util.concurrent.CancellationException) { mutable.update { it.copy(message = "Update cancelled. You can retry.", ready = false) } }
   catch (e: SigningIdentityMismatch) { mutable.update { it.copy(message = e.message.orEmpty(), ready = false) } }
   catch (_: Exception) { mutable.update { it.copy(checkStatus = if (gate.cancelled) UpdateCheckStatus.Unknown else UpdateCheckStatus.Failed, message = if (gate.cancelled) "Update cancelled. You can retry." else "Update failed. Check your connection, available space and package signing identity, then retry. No app data was cleared.", ready = false) } }
   finally { finishUpdateOperation(gate, mutable, installer::cancel) }
  }
 }
 fun refresh(showBusy: Boolean = true) = operation(showBusy) {
  installer.reconcile()
  val installed = installer.installed()
  val release = prefs.getString("release", null)?.let { ReleaseClient.parse(it) }
  val offered = release != null && release.count > installed.code
  val ready = offered && installer.sessionId == -1 && runCatching { installer.verify(requireNotNull(release)) }.isSuccess
  mutable.update { it.withOffer(release?.takeIf { offered }).copy(ready = ready, updateAvailable = offered,
   permission = installer.canInstall(), session = installer.sessionId != -1, confirmation = installer.confirmationIntent() != null,
   checkStatus = if (release != null && !offered) UpdateCheckStatus.Current else it.checkStatus,
   message = prefs.getString("result", null) ?: if (release != null && !offered) "No newer Android version is available." else it.message) }
 }
 fun check() = operation {
  check(installer.sessionId == -1)
  mutable.update { it.copy(checkStatus = UpdateCheckStatus.Checking, message = "Looking for a newer Android version.", received = 0, total = 0) }
  val release = client.latest(installer.installed().code) { gate.cancelled }
  gate.checkActive()
  if (release != null) check(prefs.edit().putString("release", encode(release)).remove("result").commit())
  else check(prefs.edit().remove("release").remove("result").commit())
  mutable.update { it.withOffer(release).copy(checkStatus = if (release == null) UpdateCheckStatus.Current else UpdateCheckStatus.Unknown, ready = false, updateAvailable = release != null, message = if (release == null) "No newer Android version is available." else "") }
 }
 fun download() = operation {
  check(installer.sessionId == -1)
  val release = requireNotNull(mutable.value.release)
  check(UpdatePolicy.needsUpdate(release.count, installer.installed())) { "This version is already installed" }
  // Only this fixed updater staging directory is cleared.
  check(installer.directory.canonicalFile == installer.directory)
  val directory = Files.createDirectories(installer.directory.toPath())
  // Process death can leave an incomplete writer reservation. Do not follow symlinks.
  Files.walk(directory).use { paths -> paths.sorted(Comparator.reverseOrder()).forEach { if (it != directory) Files.delete(it) } }
  val file = release.apk
  mutable.update { it.copy(ready = false, received = 0, total = file.bytes, message = "Downloading update…") }
  client.download(release, file, File(installer.directory, file.name), { gate.cancelled }) { received, _ ->
   mutable.update { it.copy(received = received) }
  }
  gate.checkActive()
  mutable.update { it.copy(message = "Verifying update…", total = 0) }
  installer.verify(release)
  val offered = UpdatePolicy.needsUpdate(release.count, installer.installed())
  mutable.update { it.copy(ready = offered, updateAvailable = offered, message = "") }
 }
 fun install() = operation {
  check(installer.canInstall() && installer.sessionId == -1 && mutable.value.ready)
  val release = requireNotNull(mutable.value.release)
  // Re-read installed identities and every byte immediately before handing off to OS-owned sessions.
  installer.prepare(release)
  try { gate.checkActive(); installer.commit(); gate.checkActive() } catch (e: Exception) { installer.cancel(); throw e }
  mutable.update { it.copy(session = true, ready = false, message = "Waiting for Android. Continue installation when confirmation is ready.") }
 }
 fun cancel() {
  gate.cancel()
  client.cancel()
  if (!mutable.value.busy) operation(cleanupRetry = true) { gate.cancel() }
 }
 private fun encode(release: AndroidRelease): String = JSONObject().put("schemaVersion", 1).put("platform", "android").put("signing", "release-key")
  .put("count", release.count).put("version", release.version).put("tag", "v${release.version}").put("sourceCommit", release.sourceCommit)
  .put("files", JSONArray(release.files.map { JSONObject().put("name", it.name).put("bytes", it.bytes).put("sha256", it.sha256) })).toString()
 companion object {
  @Volatile private var instance: UpdateController? = null
  fun get(context: Context): UpdateController = instance ?: synchronized(this) { instance ?: UpdateController(context.applicationContext).also { instance = it } }
 }
}
