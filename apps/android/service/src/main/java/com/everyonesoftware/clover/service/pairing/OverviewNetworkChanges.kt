package com.everyonesoftware.clover.service.pairing

import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.RouteInfo
import androidx.annotation.RequiresApi
import java.util.concurrent.atomic.AtomicBoolean

/** Monitor material scope changes only. DNS and Internet-validation churn do not restart overview work. */
@RequiresApi(29)
@Suppress("DEPRECATION") // A non-default physical link may serve the paired peer.
internal fun observeOverviewNetworks(manager: ConnectivityManager, blocked: MutableSet<Network>, changed: () -> Unit): AutoCloseable {
    val open = AtomicBoolean(true)
    data class Scope(val device: String?, val addresses: Set<String>, val routes: Set<RouteInfo>)
    fun LinkProperties.scope() = Scope(interfaceName, linkAddresses.map { it.toString() }.toSet(), routes.toSet())
    fun NetworkCapabilities.kind() = when {
        hasTransport(NetworkCapabilities.TRANSPORT_VPN) -> NetworkCapabilities.TRANSPORT_VPN
        !hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) -> null
        hasTransport(NetworkCapabilities.TRANSPORT_WIFI) -> NetworkCapabilities.TRANSPORT_WIFI
        hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) -> NetworkCapabilities.TRANSPORT_ETHERNET
        else -> null
    }
    val kinds = mutableMapOf<Network, Int>()
    val links = mutableMapOf<Network, Scope>()
    for (network in manager.allNetworks) {
        kinds[network] = manager.getNetworkCapabilities(network)?.kind() ?: continue
        manager.getLinkProperties(network)?.scope()?.let { links[network] = it }
    }
    var defaultVpn = manager.activeNetwork?.takeIf { kinds[it] == NetworkCapabilities.TRANSPORT_VPN }
    fun signal(material: Boolean) { if (material && open.get()) changed() }
    val linksCallback = object : ConnectivityManager.NetworkCallback() {
        override fun onLost(network: Network) {
            if (!open.get()) return
            val known = kinds.remove(network) != null
            links.remove(network)
            blocked.remove(network)
            signal(known)
        }
        override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) {
            if (!open.get()) return
            val kind = capabilities.kind()
            if (kind == null) signal(kinds.remove(network) != null)
            else signal(kinds.put(network, kind) != kind)
        }
        override fun onLinkPropertiesChanged(network: Network, properties: LinkProperties) {
            if (!open.get()) return
            val scope = properties.scope()
            signal(links.put(network, scope) != scope)
        }
        override fun onBlockedStatusChanged(network: Network, isBlocked: Boolean) {
            if (!open.get()) return
            signal(if (isBlocked) blocked.add(network) else blocked.remove(network))
        }
    }
    val defaultCallback = object : ConnectivityManager.NetworkCallback() {
        private fun active() {
            if (!open.get()) return
            val previous = defaultVpn
            defaultVpn = manager.activeNetwork?.takeIf {
                manager.getNetworkCapabilities(it)?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true
            }
            signal(previous != defaultVpn)
        }
        override fun onAvailable(network: Network) = active()
        override fun onLost(network: Network) = active()
        override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) = active()
    }
    val request = NetworkRequest.Builder().removeCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN)
        .addTransportType(NetworkCapabilities.TRANSPORT_WIFI).addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET)
        .addTransportType(NetworkCapabilities.TRANSPORT_VPN).build()
    manager.registerNetworkCallback(request, linksCallback)
    try { manager.registerDefaultNetworkCallback(defaultCallback) }
    catch (e: RuntimeException) { open.set(false); manager.unregisterNetworkCallback(linksCallback); throw e }
    return AutoCloseable {
        if (open.compareAndSet(true, false)) {
            runCatching { manager.unregisterNetworkCallback(linksCallback) }
            runCatching { manager.unregisterNetworkCallback(defaultCallback) }
            blocked.clear()
        }
    }
}
