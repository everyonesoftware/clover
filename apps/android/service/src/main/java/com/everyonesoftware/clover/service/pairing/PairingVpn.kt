package com.everyonesoftware.clover.service.pairing

import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.RouteInfo
import android.os.Build
import android.system.Os
import androidx.annotation.RequiresApi
import java.io.IOException
import java.net.InetAddress
import java.net.Socket
import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit
import java.util.concurrent.TimeoutException

internal class PairingVpnUnavailable(message: String, cause: IOException? = null) : IOException(message, cause)

internal fun awaitInitialVpnPath(initial: CompletableFuture<Boolean>, timeoutMs: Long): Boolean =
    try { initial.get(timeoutMs, TimeUnit.MILLISECONDS) }
    catch (_: TimeoutException) { throw PairingVpn.unavailable() }

internal fun <Scope : Any, T> withMonitoredVpnPath(selected: Scope, socket: Socket, cancellation: PairingCancellation,
    verification: ConnectionVerification, readScope: () -> Scope?, monitor: (() -> Unit) -> AutoCloseable,
    bind: (Scope, Socket) -> Unit, exchange: (() -> Unit) -> T): T {
    fun checkPath() {
        cancellation.check()
        if (readScope() != selected) throw verification.interrupted()
    }
    checkPath()
    try {
        monitor { cancellation.networkLost(verification.interrupted()) }.use {
            checkPath()
            try { bind(selected, socket) }
            catch (_: IOException) { cancellation.check(); throw verification.interrupted() }
            catch (_: SecurityException) { cancellation.check(); throw verification.interrupted() }
            checkPath()
            return exchange(::checkPath)
        }
    } catch (_: PairingVpnUnavailable) {
        cancellation.check()
        throw verification.interrupted()
    }
}

/** Scope pairing to the caller's active VPN with a tailnet source address and an installed TUN route.
 * Android redacts the owner UID of another app's VPN; this is route validation, not app attestation.
 */
internal class PairingVpn(private val connectivity: ConnectivityManager) {
    fun activeNetwork(): Network? = connectivity.activeNetwork?.takeIf {
        connectivity.getNetworkCapabilities(it)?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true
    }

    fun lanDestinationCaptured(peer: InetAddress): Boolean {
        return lanCaptureSnapshot()(peer)
    }

    fun lanCaptureSnapshot(): (InetAddress) -> Boolean {
        val network = activeNetwork() ?: return { false }
        val link = connectivity.getLinkProperties(network) ?: return { true }
        return { link.tunnels(it) }
    }

    fun requireLink(network: Network): LinkProperties =
        connectivity.getLinkProperties(network)?.takeIf { network == activeNetwork() } ?: throw unavailable()

    fun source(link: LinkProperties, peer: InetAddress): InetAddress? =
        PairingTailnet.sourceFor(peer, link.tailnetSources(), link.tunnels(peer))

    private fun LinkProperties.tailnetSources() = linkAddresses.filter { it.prefixLength == 32 }.map { it.address }

    data class Ingress(val network: Network, val device: String, val index: Int, val local: InetAddress,
        val routes: Set<RouteInfo>)

    data class Binding(val network: Network, val device: String, val index: Int, val local: InetAddress) {
        fun matches(scope: Ingress?) = scope != null && scope.network == network && scope.device == device &&
            scope.index == index && scope.local == local
    }

    @RequiresApi(29)
    fun binding(): Binding? = runCatching {
        val network = activeNetwork() ?: return null
        val link = requireLink(network)
        val device = link.interfaceName ?: return null
        val source = link.tailnetSources().singleOrNull(PairingTailnet::isDeviceAddress) ?: return null
        val index = Os.if_nametoindex(device).takeIf { it > 0 } ?: return null
        if (link.routes.none { it.`interface` == device && !it.hasGateway() && it.destination.prefixLength >= 10 &&
                PairingTailnet.isDeviceAddress(it.destination.address) && it.destination.address != source &&
                (Build.VERSION.SDK_INT < 33 || it.type == RouteInfo.RTN_UNICAST) } &&
            link.routes.none { it.`interface` == device && !it.hasGateway() && it.destination.prefixLength == 10 &&
                it.destination.contains(source) && (Build.VERSION.SDK_INT < 33 || it.type == RouteInfo.RTN_UNICAST) }) return null
        Binding(network, device, index, source).takeIf { activeNetwork() == network }
    }.getOrNull()

    @RequiresApi(29)
    fun localHint(): InetAddress? = runCatching {
        val network = activeNetwork() ?: return null
        val link = requireLink(network)
        val device = link.interfaceName ?: return null
        val source = link.tailnetSources().singleOrNull(PairingTailnet::isDeviceAddress) ?: return null
        source.takeIf { Os.if_nametoindex(device) > 0 && activeNetwork() == network }
    }.getOrNull()

    @RequiresApi(29)
    fun ingress(peer: InetAddress): Ingress? = runCatching {
        val network = activeNetwork() ?: return null
        val link = requireLink(network)
        ingress(network, link, peer)?.takeIf { activeNetwork() == network }
    }.getOrNull()

    @RequiresApi(29)
    private fun ingress(network: Network, link: LinkProperties, peer: InetAddress): Ingress? {
        val device = link.interfaceName ?: return null
        val paths = link.tunnelRoutes(peer) ?: return null
        // A generic VPN default route is not evidence of an installed tailnet route.
        if (paths.any { it.destination.prefixLength < 10 }) return null
        val sources = link.tailnetSources()
        if (!PairingTailnet.isDeviceAddress(peer) || peer in sources) return null
        val local = sources.singleOrNull(PairingTailnet::isDeviceAddress) ?: return null
        val index = Os.if_nametoindex(device)
        return if (index > 0) Ingress(network, device, index, local, paths) else null
    }

    @RequiresApi(29)
    fun monitorIngress(selected: Ingress, peer: InetAddress, lost: () -> Unit): AutoCloseable {
        val initial = CompletableFuture<Boolean>()
        fun pathLost() {
            initial.complete(false)
            lost()
        }
        val callback = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) { if (network != selected.network) pathLost() }
            override fun onLost(network: Network) { if (network == selected.network) pathLost() }
            override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) {
                if (network == selected.network && !capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) pathLost()
            }
            override fun onLinkPropertiesChanged(network: Network, link: LinkProperties) {
                if (network == selected.network && runCatching { ingress(network, link, peer) }.getOrNull() != selected) pathLost()
            }
            override fun onBlockedStatusChanged(network: Network, blocked: Boolean) {
                if (network == selected.network) {
                    if (blocked) pathLost() else initial.complete(true)
                }
            }
        }
        connectivity.registerDefaultNetworkCallback(callback)
        val subscription = AutoCloseable { connectivity.unregisterNetworkCallback(callback) }
        try {
            if (!awaitInitialVpnPath(initial, 1_000) || ingress(peer) != selected) throw unavailable()
            return subscription
        } catch (failure: Exception) {
            runCatching { subscription.close() }
            throw failure
        }
    }

    @RequiresApi(29)
    fun <T> bindExact(selected: Ingress, peer: InetAddress, socket: Socket, cancellation: PairingCancellation,
        verification: ConnectionVerification, exchange: (() -> Unit) -> T): T =
        withMonitoredVpnPath(selected, socket, cancellation, verification, { ingress(peer) },
            { lost -> monitorIngress(selected, peer, lost) }, { scope, raw -> scope.network.bindSocket(raw) }, exchange)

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

    private fun LinkProperties.tunnels(address: InetAddress) = tunnelRoutes(address) != null

    private fun LinkProperties.tunnelRoutes(address: InetAddress): Set<RouteInfo>? {
        val device = interfaceName ?: return null
        val matching = routes.filter { it.destination.contains(address) }
        val longest = matching.maxOfOrNull { it.destination.prefixLength } ?: return null
        return matching.filter { it.destination.prefixLength == longest }.toSet().takeIf { best -> best.all {
            it.`interface` == device && it.gateway?.isAnyLocalAddress != false &&
                (Build.VERSION.SDK_INT < 33 || it.type == RouteInfo.RTN_UNICAST)
        } }
    }

    companion object {
        fun unavailable(cause: IOException? = null) =
            PairingVpnUnavailable("No suitable active Tailscale VPN path to the pairing host.", cause)
    }
}