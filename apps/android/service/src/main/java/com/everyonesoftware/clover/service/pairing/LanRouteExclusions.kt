package com.everyonesoftware.clover.service.pairing

import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.RouteInfo
import android.os.Build
import java.net.InetAddress

/** Negative guard only: never initiate LAN traffic to a destination captured by the active VPN. */
internal class LanRouteExclusions(private val connectivity: ConnectivityManager) {
    fun lanDestinationCaptured(peer: InetAddress): Boolean = lanCaptureSnapshot()(peer)

    fun lanCaptureSnapshot(): (InetAddress) -> Boolean {
        val network = connectivity.activeNetwork ?: return { false }
        val capabilities = connectivity.getNetworkCapabilities(network) ?: return { true }
        if (!capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) return { false }
        val link = connectivity.getLinkProperties(network) ?: return { true }
        val device = link.interfaceName ?: return { true }
        return { address ->
            val matching = link.routes.filter { it.destination.contains(address) }
            val longest = matching.maxOfOrNull { it.destination.prefixLength }
            longest != null && matching.filter { it.destination.prefixLength == longest }.any {
                it.`interface` == device && it.gateway?.isAnyLocalAddress != false &&
                    (Build.VERSION.SDK_INT < 33 || it.type == RouteInfo.RTN_UNICAST)
            }
        }
    }
}