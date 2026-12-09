package com.everyonesoftware.clover.service.updates

import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.*
import org.junit.After
import org.junit.Test
import java.io.File

/** Disposable debug APKs generated locally; not published releases or production Items. Never approves OS prompts. */
class UpdateInstallerTest {
 private val instrumentation = InstrumentationRegistry.getInstrumentation()
 private val context = instrumentation.targetContext
 private val installer = AndroidUpdateInstaller(context)
 @After fun clean() { installer.cancel(); installer.directory.deleteRecursively(); context.getSharedPreferences("application-updates", Context.MODE_PRIVATE).edit().clear().commit() }
 private fun fixture(): AndroidRelease {
  installer.directory.mkdirs()
  val file = stageServiceApk(instrumentation.context, installer.directory)
  val files = listOf(ReleaseFile(file.name, file.length(), fixtureSha256(file)))
  return AndroidRelease(2, files)
 }
 @Test fun verifiesActualDebugApkAndRejectsTamperedBytes() {
  val release = fixture(); installer.verify(release)
  File(installer.directory, release.apk.name).appendText("tamper")
  assertThrows(Exception::class.java) { installer.verify(release) }
 }
 @Test fun rejectsWrongArchiveVersionEvenWhenItsHashMatches() {
  val release = fixture()
  val staged = File(installer.directory, release.apk.name)
  File(context.applicationInfo.sourceDir).copyTo(staged, overwrite = true)
  val entry = release.apk.copy(bytes = staged.length(), sha256 = fixtureSha256(staged))
  assertThrows(IllegalStateException::class.java) { installer.verify(release.copy(files = listOf(entry))) }
 }
 @Test fun preparesRealServiceSessionThenCancelsWithoutInstalling() {
  val release = fixture()
  val id = installer.prepare(release)
  val info = context.packageManager.packageInstaller.getSessionInfo(id)!!
  assertEquals(SERVICE_PACKAGE, info.appPackageName)
  if (android.os.Build.VERSION.SDK_INT >= 29) assertFalse(info.isMultiPackage)
  val controller = UpdateController(context)
  controller.refresh(false)
  controller.cancel() // Cancellation must not be dropped while a silent refresh owns the gate.
  val deadline = System.nanoTime() + 10_000_000_000L
  while (context.packageManager.packageInstaller.getSessionInfo(id) != null && System.nanoTime() < deadline) Thread.sleep(25)
  assertNull(context.packageManager.packageInstaller.getSessionInfo(id))
  assertEquals(1L, installer.installed().code)
 }
 @Test fun installerResultSurvivesNewInstallerAndRejectsForeignCallback() {
  val release = fixture(); val id = installer.prepare(release)
  val store = context.getSharedPreferences("application-updates", Context.MODE_PRIVATE)
  val callback = Intent().putExtra("ownedSession", id).putExtra("token", store.getString("token", ""))
   .putExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE_ABORTED)
  UpdateResultReceiver().onReceive(context, Intent(callback).putExtra("token", "foreign"))
  assertEquals(id, AndroidUpdateInstaller(context).sessionId)
  val confirmation = Intent("android.content.pm.action.CONFIRM_INSTALL").putExtra(PackageInstaller.EXTRA_SESSION_ID, id)
  UpdateResultReceiver().onReceive(context, Intent(callback).putExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_PENDING_USER_ACTION).putExtra(Intent.EXTRA_INTENT, confirmation))
  assertEquals(id, AndroidUpdateInstaller(context).confirmationIntent()!!.getIntExtra(PackageInstaller.EXTRA_SESSION_ID, -1))
  UpdateResultReceiver().onReceive(context, callback)
  assertEquals(-1, AndroidUpdateInstaller(context).sessionId)
  assertTrue(store.getString("result", "")!!.contains("cancel", true))
 }
}
