package com.everyonesoftware.clover.service

/** Service-only OS descriptor options; this is not a second repository engine. */
internal object DescriptorIo {
 init { System.loadLibrary("clover_descriptor_io") }
 @JvmStatic external fun makeNonblocking(fd: Int): Int
 @JvmStatic external fun bindIngressInterface(fd: Int, interfaceName: String): Int
 @JvmStatic external fun filterUdpIngressInterface(fd: Int, index: Int): Int
 @JvmStatic external fun enableRecoveryPacketInfo(fd: Int): Int
 @JvmStatic external fun receiveRecoveryDatagram(fd: Int, timeout: Int, index: Int, local: Int, broadcast: Int,
     payload: ByteArray, endpoint: ByteArray): Int
}
