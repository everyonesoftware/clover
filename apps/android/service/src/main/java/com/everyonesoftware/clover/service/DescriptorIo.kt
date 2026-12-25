package com.everyonesoftware.clover.service

/** Network socket ingress scoping and packet metadata on Android. */
internal object DescriptorIo {
 init { System.loadLibrary("clover_descriptor_io") }

 @JvmStatic external fun bindIngressInterface(fd: Int, interfaceName: String): Int
 // Same checks as bindIngressInterface; high 32 bits are the stage, low 32 bits are the legacy errno.
 @JvmStatic external fun bindIngressInterfaceDiagnostic(fd: Int, interfaceName: String): Long
 @JvmStatic external fun filterUdpIngressInterface(fd: Int, index: Int): Int
 @JvmStatic external fun enableRecoveryPacketInfo(fd: Int): Int
 @JvmStatic external fun receiveRecoveryDatagram(fd: Int, timeout: Int, index: Int, local: Int, broadcast: Int,
     payload: ByteArray, endpoint: ByteArray): Int
}
