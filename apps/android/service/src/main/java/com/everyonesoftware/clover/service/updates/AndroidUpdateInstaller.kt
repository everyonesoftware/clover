package com.everyonesoftware.clover.service.updates

import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.ApplicationInfo
import android.content.pm.PackageInstaller
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.Settings
import java.io.File
import java.security.MessageDigest
import java.util.UUID

/** Owns only Clover’s update staging and PackageInstaller session. */
internal class AndroidUpdateInstaller(context: Context, private val boundary: (String, Int) -> Unit = { _, _ -> }) {
 private val context = context.applicationContext
 private val pm = this.context.packageManager
 private val sessions get() = pm.packageInstaller
 internal val preferences = this.context.getSharedPreferences("application-updates", Context.MODE_PRIVATE)
 val directory = File(this.context.filesDir.canonicalFile, "application-updates")
 val sessionId get() = preferences.getInt("session", -1)
 fun installed() = identity(null)
 @Suppress("DEPRECATION")
 private fun identity(file: File?): ApkIdentity {
  // Android 9/10's archive parser only collects certificates when GET_SIGNATURES is also
  // requested. Still compare apkContentsSigners (never certificate history) on API 28+.
  val flags = PackageManager.GET_SIGNATURES or if (Build.VERSION.SDK_INT >= 28) PackageManager.GET_SIGNING_CERTIFICATES else 0
  val info = requireNotNull(if (file == null) pm.getPackageInfo(SERVICE_PACKAGE, flags) else pm.getPackageArchiveInfo(file.path, flags))
  val signers = if (Build.VERSION.SDK_INT >= 28) info.signingInfo?.apkContentsSigners else info.signatures
  return ApkIdentity(info.packageName, if (Build.VERSION.SDK_INT >= 28) info.longVersionCode else info.versionCode.toLong(), info.versionName,
   requireNotNull(signers).map { ReleaseClient.hex(it.toByteArray()) }, requireNotNull(info.applicationInfo).flags and ApplicationInfo.FLAG_DEBUGGABLE != 0)
 }
 private fun file(release: AndroidRelease): File {
  val expected = File(directory, release.apk.name)
  check(expected.canonicalFile == expected && directory.canonicalFile == directory)
  return expected
 }
 fun verify(release: AndroidRelease) {
  val entry = release.apk
  val apk = file(release)
  check(apk.isFile && apk.length() == entry.bytes && entry.bytes in 1..512L * 1024 * 1024)
  val digest = MessageDigest.getInstance("SHA-256")
  apk.inputStream().use { input -> val buffer = ByteArray(32 * 1024); while (true) { val n = input.read(buffer); if (n < 0) break; digest.update(buffer, 0, n) } }
  check(ReleaseClient.hex(digest.digest()) == entry.sha256)
  UpdatePolicy.verify(release.count, installed(), identity(apk))
  // PackageManager reports current certificate identity, not a replacement for the OS's final
  // cryptographic APK verification. Hashes bind bytes; Android verifies signatures at commit.
 }
 fun canInstall() = pm.canRequestPackageInstalls()
 fun permissionIntent() = Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:${context.packageName}"))
 fun confirmationIntent(): Intent? = preferences.getString("confirmation", null)?.let { Intent.parseUri(it, Intent.URI_INTENT_SCHEME) }
 fun prepare(release: AndroidRelease): Int {
  check(sessionId == -1) { "An install is already in progress" }
  verify(release)
  check(UpdatePolicy.needsUpdate(release.count, installed())) { "This version is already installed" }
  val token = UUID.randomUUID().toString()
  val marker = "Clover update $token"
  // Persist ownership BEFORE creation. The marker closes createSession -> ID journal's crash gap;
  // only our installer package AND this random attempt marker can discover an unjournaled ID.
  check(preferences.edit().putString("token", token).putString("phase", "preparing")
   .remove("confirmation").remove("result").commit())
  try {
   val entry = release.apk
   val apk = file(release)
   val params = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL).apply {
    setAppLabel(marker)
    setAppPackageName(SERVICE_PACKAGE)
    setSize(entry.bytes)
    if (Build.VERSION.SDK_INT >= 31) setRequireUserAction(PackageInstaller.SessionParams.USER_ACTION_REQUIRED)
   }
   val root = sessions.createSession(params)
   boundary("created", root)
   check(preferences.edit().putInt("session", root).commit())
   boundary("journaled", root)
   sessions.openSession(root).use { session ->
    session.openWrite("base.apk", 0, entry.bytes).use { output ->
     apk.inputStream().use { it.copyTo(output) }
     boundary("writing", root)
     session.fsync(output)
    }
   }
   boundary("written", root)
   check(preferences.edit().putString("phase", "prepared").commit())
   boundary("prepared", root)
   return root
  } catch (e: Exception) { cancel(); throw e }
 }
 fun commit() {
  check(canInstall()) { "Allow installs from Clover in Android Settings first" }
  val id = sessionId; check(id != -1 && sessions.getSessionInfo(id) != null)
  val callback = Intent(context, UpdateResultReceiver::class.java).setAction("${context.packageName}.UPDATE_RESULT")
   .setData(Uri.parse("clover-update:$id/${preferences.getString("token", "")}"))
   .putExtra("ownedSession", id).putExtra("token", preferences.getString("token", ""))
  val flags = PendingIntent.FLAG_UPDATE_CURRENT or if (Build.VERSION.SDK_INT >= 31) PendingIntent.FLAG_MUTABLE else 0
  val result = PendingIntent.getBroadcast(context, id, callback, flags)
  check(preferences.getString("phase", null) == "prepared")
  check(preferences.edit().putString("phase", "committing").commit())
  boundary("committing", id)
  sessions.openSession(id).use { it.commit(result.intentSender) }
  boundary("committed", id)
  // A pending-user-action callback can arrive before commit returns. Do not overwrite its data.
  if (sessionId == id) check(preferences.edit().putString("phase", "committed").commit())
 }
 private fun ownedSessions(): List<PackageInstaller.SessionInfo> {
  val id = sessionId
  val marker = preferences.getString("token", null)?.let { "Clover update $it" }
  return sessions.mySessions.filter {
   it.installerPackageName == context.packageName &&
    (it.sessionId == id || marker != null && it.appLabel?.toString() == marker)
  }
 }
 fun cancel() {
  val owned = ownedSessions()
  owned.forEach { if (sessions.getSessionInfo(it.sessionId) != null) runCatching { sessions.abandonSession(it.sessionId) } }
  // Never lose the journal on cleanup failure: a later explicit retry must still find our sessions.
  val deadline = System.nanoTime() + 3_000_000_000L
  while (ownedSessions().isNotEmpty() && System.nanoTime() < deadline) Thread.sleep(25)
  check(ownedSessions().isEmpty()) { "Android has not released this update's installer sessions. Retry cancellation." }
  check(preferences.edit().remove("session").remove("phase").remove("token").remove("confirmation")
   .putString("result", "Installation cancelled or interrupted. Downloaded files can be retried.").commit())
 }
 fun reconcile() {
  if (sessionId == -1 && preferences.getString("phase", null) == null && preferences.getString("token", null) == null) return
  val info = sessions.getSessionInfo(sessionId)
  val keep = UpdateRecovery.keep(preferences.getString("phase", null), info != null,
   info?.isSealed == true, preferences.contains("confirmation"))
  if (!keep) cancel()
 }
}

/** Explicit, non-exported mutable callback. Never launches or accepts the system consent screen. */
class UpdateResultReceiver : BroadcastReceiver() {
 @Suppress("DEPRECATION")
 override fun onReceive(context: Context, intent: Intent) {
  val installer = AndroidUpdateInstaller(context)
  val prefs = installer.preferences
  val id = installer.sessionId
  if (id == -1 || intent.getIntExtra("ownedSession", -2) != id || intent.getStringExtra("token") != prefs.getString("token", null)) return
  val status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE)
  if (status == PackageInstaller.STATUS_PENDING_USER_ACTION) {
   val confirmation = intent.getParcelableExtra<Intent>(Intent.EXTRA_INTENT) ?: return
   prefs.edit().putString("confirmation", confirmation.toUri(Intent.URI_INTENT_SCHEME)).putString("result", "Android confirmation required. Tap Continue installation.").commit()
  } else {
   val text = when (status) {
    PackageInstaller.STATUS_SUCCESS -> "Android reports installation complete. Check Current Version for the installed build."
    PackageInstaller.STATUS_FAILURE_ABORTED -> "Installation cancelled. You can retry."
    else -> "Android could not install this update (status $status). You can retry."
   }
   // Keep the exact journal on cleanup failure; do not turn an OS failure into a receiver crash.
   val cleaned = runCatching { installer.cancel() }.isSuccess
   prefs.edit().putInt("status", status).remove("confirmation").putString("statusMessage", intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE))
    .putString("result", text + if (cleaned) "" else " Android has not released the recorded installer sessions; cancellation cleanup is still pending.").commit()
  }
 }
}
