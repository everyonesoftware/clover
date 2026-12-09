package com.everyonesoftware.clover.service.updates

import org.junit.Assert.*
import org.junit.Test

class UpdatePolicyTest {
 private val installed = ApkIdentity(SERVICE_PACKAGE, 1, "0.1.0", listOf("key"), false)
 private val archive = installed.copy(code = 4, version = "0.1.4")

 @Test fun offersOnlyAnUpgradeToTheInstalledService() {
  assertTrue(UpdatePolicy.needsUpdate(4, installed))
  assertFalse(UpdatePolicy.needsUpdate(4, archive))
  assertThrows(IllegalStateException::class.java) { UpdatePolicy.needsUpdate(1, archive) }
  for (bad in listOf(installed.copy(signers = emptyList()), installed.copy(signers = listOf("")), installed.copy(packageName = "fixture.other"))) {
   assertThrows(IllegalStateException::class.java) { UpdatePolicy.needsUpdate(4, bad) }
  }
 }

 @Test fun verifiesExactVersionPackageAndCurrentSigners() {
  UpdatePolicy.verify(4, installed, archive)
  assertThrows(SigningIdentityMismatch::class.java) { UpdatePolicy.verify(4, installed, archive.copy(signers = listOf("different"))) }
  for (bad in listOf(archive.copy(packageName = "fixture.other"), archive.copy(code = 3), archive.copy(version = "0.1.3"), archive.copy(debuggable = true), archive.copy(signers = emptyList()))) {
   assertThrows(IllegalStateException::class.java) { UpdatePolicy.verify(4, installed, bad) }
  }
  UpdatePolicy.verify(4, installed.copy(debuggable = true), archive.copy(debuggable = true))
 }
}
