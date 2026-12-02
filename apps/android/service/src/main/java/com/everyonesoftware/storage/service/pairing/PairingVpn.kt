package com.everyonesoftware.storage.service.pairing

import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.RouteInfo
import android.os.Build
import java.io.IOException
import java.net.InetAddress
import java.net.Socket

internal class PairingVpnUnavailable(message: String, cause: IOException? = null) : IOException(message, cause)

/** Scope pairing to the caller's active VPN with a tailnet source address and an installed TUN route.
 * Android redacts the owner UID of another app's VPN; this is route validation, not app attestation.
 */
internal class PairingVpn(private val connectivity: ConnectivityManager) {
    fun activeNetwork(): Network? = connectivity.activeNetwork?.takeIf {
        connectivity.getNetworkCapabilities(it)?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true
    }

    fun lanDestinationCaptured(peer: InetAddress): Boolean {
        val network = activeNetwork() ?: return false
        return connectivity.getLinkProperties(network)?.tunnels(peer) != false
    }

    fun requireLink(network: Network): LinkProperties =
        connectivity.getLinkProperties(network)?.takeIf { network == activeNetwork() } ?: throw unavailable()

    fun source(link: LinkProperties, peer: InetAddress): InetAddress? =
        PairingTailnet.sourceFor(peer, link.tailnetSources(), link.tunnels(peer))

    private fun LinkProperties.tailnetSources() = linkAddresses.filter { it.prefixLength == 32 }.map { it.address }

    fun <T> bind(network: Network, peer: InetAddress, local: InetAddress, socket: Socket,
        cancellation: PairingCancellation, verification: ConnectionVerification?, connection: (checkRoute: () -> Unit) -> T): T {
        fun pathLost() = cancellation.networkLost(verification?.interrupted())
        fun checkRoute() {
            cancellation.check()
            val link = requireLink(network)
            if (!link.tunnels(peer) || link.linkAddresses.none { it.address == local && it.prefixLength == 32 }) {
                throw unavailable()
            }
        }
        val callback = object : ConnectivityManager.NetworkCallback() {
            override fun onLost(lost: Network) {
                if (lost == network) pathLost()
            }

            override fun onLinkPropertiesChanged(changed: Network, link: LinkProperties) {
                if (changed == network && (!link.tunnels(peer) ||
                        link.linkAddresses.none { it.address == local && it.prefixLength == 32 })) {
                    pathLost()
                }
            }
        }
        val request = NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_VPN)
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN).build()
        connectivity.registerNetworkCallback(request, callback)
        try {
            checkRoute()
            // Explicitly select the VPN itself (not its underlying network). Binding can fail on
            // excluded apps/devices; never retry unbound. netd permits fallthrough for missing VPN
            // routes, which is why this code also checks the tunnel route and binds its source IP.
            try { network.bindSocket(socket) }
            catch (e: IOException) { throw unavailable(e) }
            return connection(::checkRoute)
        } finally {
            connectivity.unregisterNetworkCallback(callback)
        }
    }

    private fun LinkProperties.tunnels(address: InetAddress): Boolean {
        val device = interfaceName ?: return false
        val matching = routes.filter { it.destination.contains(address) }
        val longest = matching.maxOfOrNull { it.destination.prefixLength } ?: return false
        return matching.filter { it.destination.prefixLength == longest }.all {
            it.`interface` == device && it.gateway?.isAnyLocalAddress != false &&
                (Build.VERSION.SDK_INT < 33 || it.type == RouteInfo.RTN_UNICAST)
        }
    }

    companion object {
        fun unavailable(cause: IOException? = null) =
            PairingVpnUnavailable("No suitable active Tailscale VPN path to the pairing host.", cause)
    }
}