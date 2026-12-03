package com.everyonesoftware.storage.service

/** Service-only OS descriptor options; this is not a second repository engine. */
internal object DescriptorIo {
 init { System.loadLibrary("storage_descriptor_io") }
 @JvmStatic external fun makeNonblocking(fd: Int): Int
 @JvmStatic external fun bindIngressInterface(fd: Int, interfaceName: String): Int
}
