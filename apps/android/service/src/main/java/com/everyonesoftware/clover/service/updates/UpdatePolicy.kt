package com.everyonesoftware.clover.service.updates

internal const val SERVICE_PACKAGE = "com.everyonesoftware.clover.service"
internal data class ApkIdentity(val packageName: String, val code: Long, val version: String?, val signers: List<String>, val debuggable: Boolean)
internal class SigningIdentityMismatch : IllegalStateException("This update uses a different signing key. Download an APK signed with the installed identity; do not uninstall Clover or clear app data.")
internal object UpdatePolicy {
 fun needsUpdate(count: Int, installed: ApkIdentity): Boolean {
  check(installed.packageName == SERVICE_PACKAGE)
  check(installed.signers.isNotEmpty() && installed.signers.all { it.isNotEmpty() })
  check(count in 1..65534 && count >= installed.code) { "A newer version is already installed" }
  return count > installed.code
 }
 fun verify(count: Int, installed: ApkIdentity, archive: ApkIdentity) {
  needsUpdate(count, installed)
  check(archive.packageName == SERVICE_PACKAGE)
  check(archive.code == count.toLong() && archive.version == "0.1.$count")
  check(!archive.debuggable || installed.debuggable)
  check(archive.signers.isNotEmpty() && archive.signers.all { it.isNotEmpty() })
  if (archive.signers.sorted() != installed.signers.sorted()) throw SigningIdentityMismatch()
 }
}

/** isSealed is available on all supported APIs (26+) and becomes true at OS commit, not at prepare.
 * The OS bit resolves death after durable 'committing' but before/after the Binder commit call.
 */
internal object UpdateRecovery {
 fun keep(phase: String?, exists: Boolean, sealed: Boolean, confirmation: Boolean) =
  exists && (sealed || phase == "committed" || confirmation)
}
internal class UpdateGate {
 private val active = java.util.concurrent.atomic.AtomicBoolean(false)
 @Volatile var cancelled = false
  private set
 fun enter(): Boolean {
  if (!active.compareAndSet(false, true)) return false
  cancelled = false
  return true
 }
 fun cancel() { cancelled = true }
 fun checkActive() { if (cancelled) throw java.util.concurrent.CancellationException() }
 fun leave() { active.set(false) }
}
