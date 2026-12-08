package com.everyonesoftware.clover.service.pairing

import java.io.IOException

/** Retiring an established binding closes all its discovery and TCP resources together. */
internal class LanBindingResources(private val closeListener: () -> Unit, vararg discovery: AutoCloseable) : AutoCloseable {
    private val gate = Any()
    private val owned = discovery.toMutableSet()
    @Volatile var isOpen = true
        private set

    fun <T : AutoCloseable> own(resource: T): T {
        synchronized(gate) {
            if (isOpen) {
                owned.add(resource)
                return resource
            }
        }
        resource.close()
        throw IOException("The LAN pairing listener is no longer available.")
    }

    fun release(resource: AutoCloseable) {
        if (synchronized(gate) { owned.remove(resource) }) resource.close()
    }

    fun retireListener() {
        val resources = synchronized(gate) {
            if (!isOpen) return
            isOpen = false
            owned.toList().also { owned.clear() }
        }
        // Do not hold the ownership lock while unregistering NSD or closing sockets.
        closeListener()
        resources.forEach { it.close() }
    }

    override fun close() = retireListener()
}