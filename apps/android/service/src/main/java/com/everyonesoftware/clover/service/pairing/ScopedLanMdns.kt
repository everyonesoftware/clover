package com.everyonesoftware.clover.service.pairing

import android.net.Network
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import androidx.annotation.RequiresApi
import java.net.Inet4Address
import java.util.concurrent.Executor

internal const val CLOVER_MDNS_TYPE = "_clover-pair._udp"

internal fun isCloverMdnsType(type: String?): Boolean = type?.lowercase()?.removePrefix(".")
    ?.removeSuffix(".")?.removeSuffix(".local") == CLOVER_MDNS_TYPE

/**
 * Exact-Network browse and resolution. A resolved record never constitutes a peer.
 * Do not register with NsdServiceInfo: the platform discards explicit host addresses without a
 * custom hostname, and there is no public hostname setter. A Network alone is not an address bind.
 */
@RequiresApi(34)
internal class ScopedLanMdns(private val manager: NsdManager, private val network: Network,
    private val live: () -> Boolean, private val state: (MdnsBrowseState) -> Unit) : AutoCloseable {
    private val gate = Any()
    private val direct = Executor { it.run() }
    private var closed = false
    private var browsing = false
    private var cursor = 0
    private val services = linkedMapOf<String, Service>()
    private var hints = emptyMap<Inet4Address, Hint>()

    // A hint survives while any record still resolves to this exact address. If the address
    // disappears and returns, the replacement needs its own nonce-correlated UDP reply.
    class Hint(val address: Inet4Address)

    private fun refreshHints() {
        hints = services.values.mapNotNull { it.address }.associateWith { hints[it] ?: Hint(it) }
    }

    private inner class Service(val name: String) : NsdManager.ServiceInfoCallback {
        var address: Inet4Address? = null
        override fun onServiceInfoCallbackRegistrationFailed(errorCode: Int) = synchronized(gate) {
            if (services[name] === this) {
                services.remove(name)
                refreshHints()
            }
            Unit
        }
        override fun onServiceUpdated(info: NsdServiceInfo) = synchronized(gate) {
            if (!closed && live() && services[name] === this) {
                address = if (info.network == network && info.serviceName == name &&
                    isCloverMdnsType(info.serviceType) && info.port == PeerLanSession.DISCOVERY_PORT)
                    info.hostAddresses.filterIsInstance<Inet4Address>().distinct().singleOrNull() else null
                refreshHints()
            }
        }
        override fun onServiceLost() = synchronized(gate) { address = null; refreshHints() }
        override fun onServiceInfoCallbackUnregistered() = Unit
    }

    private val listener = object : NsdManager.DiscoveryListener {
        override fun onDiscoveryStarted(serviceType: String) = synchronized(gate) {
            if (!closed && browsing) state(MdnsBrowseState.ACTIVE)
        }
        override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) = failed()
        override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) = failed()
        override fun onDiscoveryStopped(serviceType: String) = failed()

        override fun onServiceFound(info: NsdServiceInfo): Unit = synchronized(gate) {
            if (closed || !browsing || !live() || info.network != network || !isCloverMdnsType(info.serviceType)) return
            val name = info.serviceName?.takeIf { it.isNotEmpty() } ?: return
            if (name in services || services.size >= MAX_SERVICES) return
            val callback = Service(name)
            services[name] = callback
            try {
                // Construct the resolve request with the exact Network, never an unscoped fallback.
                manager.registerServiceInfoCallback(NsdServiceInfo().apply {
                    serviceName = name
                    serviceType = CLOVER_MDNS_TYPE
                    network = this@ScopedLanMdns.network
                }, direct, callback)
            } catch (_: RuntimeException) { services.remove(name); refreshHints() }
            catch (_: LinkageError) { services.remove(name); refreshHints() }
            Unit
        }

        override fun onServiceLost(info: NsdServiceInfo) = synchronized(gate) {
            if (info.network == network && isCloverMdnsType(info.serviceType)) {
                services.remove(info.serviceName)?.let { refreshHints(); release(it) }
            }
        }
    }

    init {
        synchronized(gate) {
            browsing = true
            state(MdnsBrowseState.STARTING)
            try { manager.discoverServices(CLOVER_MDNS_TYPE, NsdManager.PROTOCOL_DNS_SD, network, direct, listener) }
            catch (_: RuntimeException) { failed() }
            catch (_: LinkageError) { failed() }
        }
    }

    /** Round-robin over distinct, currently resolved addresses; re-prove liveness periodically. */
    fun nextHint(): Hint? = synchronized(gate) {
        if (closed || !browsing || !live()) return null
        if (hints.isEmpty()) return null
        hints.values.elementAt(Math.floorMod(cursor++, hints.size))
    }

    fun contains(hint: Hint): Boolean = synchronized(gate) {
        !closed && browsing && live() && hints[hint.address] === hint
    }

    private fun failed() = synchronized(gate) {
        if (!closed) {
            browsing = false
            clearServices()
            state(MdnsBrowseState.FAILED)
        }
    }

    private fun release(callback: Service) {
        try { manager.unregisterServiceInfoCallback(callback) }
        catch (_: RuntimeException) { }
        catch (_: LinkageError) { }
    }

    private fun clearServices() {
        val callbacks = services.values.toList()
        services.clear()
        hints = emptyMap()
        callbacks.forEach(::release)
    }

    override fun close() = synchronized(gate) {
        if (closed) return
        closed = true
        if (browsing) {
            try { manager.stopServiceDiscovery(listener) }
            catch (_: RuntimeException) { }
            catch (_: LinkageError) { }
        }
        browsing = false
        clearServices()
        state(MdnsBrowseState.STOPPED)
    }

    private companion object { const val MAX_SERVICES = 8 }
}
