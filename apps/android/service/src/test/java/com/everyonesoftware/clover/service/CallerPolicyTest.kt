package com.everyonesoftware.clover.service
import org.junit.Assert.*
import org.junit.Test
class CallerPolicyTest {
 @Test fun browserRequiresTrustedSignerAndPermission() {
  assertFalse(CallerPolicy.allowed(setOf("com.everyonesoftware.clover.browser"), false, true, false))
  assertFalse(CallerPolicy.allowed(setOf("com.everyonesoftware.clover.browser"), true, false, false))
  assertFalse(CallerPolicy.allowed(setOf("evil"), true, true, false))
  assertTrue(CallerPolicy.allowed(setOf("com.everyonesoftware.clover.browser"), true, true, false))
  assertTrue(CallerPolicy.allowed(emptySet(), false, false, true))
 }
}
