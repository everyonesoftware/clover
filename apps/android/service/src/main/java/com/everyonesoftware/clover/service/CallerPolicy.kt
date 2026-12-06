package com.everyonesoftware.clover.service
object CallerPolicy {
 fun allowed(packages: Set<String>, sameSigner: Boolean, permission: Boolean, ownUid: Boolean): Boolean = ownUid || (packages == setOf("com.everyonesoftware.clover.browser") && sameSigner && permission)
}
