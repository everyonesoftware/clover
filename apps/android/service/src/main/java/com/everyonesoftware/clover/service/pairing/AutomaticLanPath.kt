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

internal fun <Scope : Any, T> withAutomaticLanPath(socket: Socket, selected: Scope,
    readScope: () -> Scope?, bindNetwork: (Scope, Socket) -> Unit, cancellation: PairingCancellation,
    verification: ConnectionVerification, exchange: (() -> Unit) -> T): T {
    fun verifyPath() {
        cancellation.check()
        if (readScope() != selected) throw verification.interrupted()
    }
    verifyPath()
    try { bindNetwork(selected, socket) }
    catch (_: IOException) { cancellation.check(); throw verification.interrupted() }
    catch (_: SecurityException) { cancellation.check(); throw verification.interrupted() }
    verifyPath()
    return exchange(::verifyPath).also { verifyPath() }
}

/** The same exact on-link proof is required for automatic egress and LAN listener ingress. */
internal class AutomaticLanPath(private val connectivity: ConnectivityManager, private val vpn: LanRouteExclusions) {
    data class Scope(val network: Network, val device: String, val index: Int, val local: InetAddress, val prefix: Int,
        val routes: Set<RouteInfo>) {
        fun binding() = Binding(network, device, index, local, prefix)
    }

    data class Binding(val network: Network, val device: String, val index: Int, val local: InetAddress, val prefix: Int) {
        fun matches(scope: Scope?) = scope != null && scope.network == network && scope.device == device &&
            scope.index == index && scope.local == local && scope.prefix == prefix
    }

    @Suppress("DEPRECATION")
    @RequiresApi(29)
    fun bindings(): List<Binding> = connectivity.allNetworks.flatMap { network ->
        if (connectivity.getNetworkCapabilities(network)?.eligible() != true) return@flatMap emptyList()
        val link = connectivity.getLinkProperties(network) ?: return@flatMap emptyList()
        val device = link.interfaceName ?: return@flatMap emptyList()
        val index = Os.if_nametoindex(device).takeIf { it > 0 } ?: return@flatMap emptyList()
        link.linkAddresses.mapNotNull { address ->
            val local = address.address
            val prefix = address.prefixLength
            if (prefix !in PairingLan.minimumPrefix(local)..31 || link.routes.none {
                    it.`interface` == device && !it.hasGateway() && it.destination.prefixLength == prefix &&
                        it.destination.contains(local) && (Build.VERSION.SDK_INT < 33 || it.type == RouteInfo.RTN_UNICAST)
                }) null else Binding(network, device, index, local, prefix)
        }
    }.groupBy { it.local }.values.mapNotNull { it.singleOrNull() }.sortedBy { it.local.hostAddress }

    @Suppress("DEPRECATION") // API 29: a non-default Wi-Fi/Ethernet network may be selected.
    @RequiresApi(29)
    fun select(remote: InetAddress): Scope? = try {
        if (vpn.lanDestinationCaptured(remote)) null else connectivity.allNetworks.flatMap { network ->
            val caps = connectivity.getNetworkCapabilities(network)
            if (caps?.eligible() != true) emptyList() else {
                connectivity.getLinkProperties(network)?.let { candidates(network, it, remote) }.orEmpty()
            }
        }.singleOrNull()
    } catch (_: Exception) { null }

    /** One Android inventory read for a batch of discovered addresses, not one per row. */
    @Suppress("DEPRECATION")
    @RequiresApi(29)
    fun snapshot(): (InetAddress) -> Scope? {
        val inventory: List<Triple<Network, LinkProperties, Int>>
        val captured: (InetAddress) -> Boolean
        try {
            captured = vpn.lanCaptureSnapshot()
            inventory = connectivity.allNetworks.mapNotNull { network ->
                if (connectivity.getNetworkCapabilities(network)?.eligible() != true) return@mapNotNull null
                val link = connectivity.getLinkProperties(network) ?: return@mapNotNull null
                val index = link.interfaceName?.let(Os::if_nametoindex)?.takeIf { it > 0 } ?: return@mapNotNull null
                Triple(network, link, index)
            }
        } catch (_: Exception) { return { null } }
        return { remote ->
            if (captured(remote)) null else inventory.asSequence().flatMap { (network, link, index) ->
                candidates(network, link, remote, index).asSequence()
            }.singleOrNull()
        }
    }

    @RequiresApi(29)
    fun <T> bind(remote: InetAddress, socket: Socket, cancellation: PairingCancellation,
        verification: ConnectionVerification, expected: Scope? = null,
        exchange: (InetAddress, () -> Unit) -> T): T =
        bindScope(remote, socket, cancellation, verification, expected) { scope, check -> exchange(scope.local, check) }

    @RequiresApi(29)
    fun <T> bindScope(remote: InetAddress, socket: Socket, cancellation: PairingCancellation,
        verification: ConnectionVerification, expected: Scope? = null,
        exchange: (Scope, () -> Unit) -> T): T {
        val selected = select(remote)?.takeIf { expected == null || expected == it } ?: throw verification.interrupted()
        val callbackReady = CompletableFuture<Unit>()
        fun pathLost() = cancellation.networkLost(verification.interrupted())
        val subscription = try { monitor(selected, remote, { callbackReady.complete(Unit) }, ::pathLost) }
        catch (_: RuntimeException) { cancellation.check(); throw verification.interrupted() }
        subscription.use {
            // Wait for initial capabilities, link properties and blocked status before egress.
            // If the selected network cannot be observed, the probe deadline omits the route.
            cancellation.await(callbackReady)
            return withAutomaticLanPath(socket, selected, { select(remote) }, { scope, raw -> scope.network.bindSocket(raw) },
                cancellation, verification) { check -> exchange(selected, check) }
        }
    }

    @RequiresApi(29)
    fun monitorIngress(selected: Scope, remote: InetAddress, lost: () -> Unit): AutoCloseable = monitorPath(selected, remote, lost)

    @RequiresApi(29)
    fun monitorPath(selected: Scope, remote: InetAddress, lost: () -> Unit): AutoCloseable {
        val ready = CompletableFuture<Boolean>()
        val subscription = try {
            monitor(selected, remote, { ready.complete(true) }, { ready.complete(false); lost() })
        } catch (_: RuntimeException) { throw ConnectionRejected() }
        try {
            if (!ready.get(1_000, java.util.concurrent.TimeUnit.MILLISECONDS) || select(remote) != selected) throw ConnectionRejected()
            return subscription
        } catch (failure: Exception) {
            runCatching { subscription.close() }
            throw ConnectionRejected()
        }
    }

    @RequiresApi(29)
    private fun monitor(selected: Scope, remote: InetAddress, ready: () -> Unit, pathLost: () -> Unit): AutoCloseable {
        val callback = object : ConnectivityManager.NetworkCallback() {
            override fun onLost(network: Network) { if (network == selected.network) pathLost() }
            override fun onBlockedStatusChanged(network: Network, blocked: Boolean) {
                if (network == selected.network) {
                    if (blocked) pathLost() else ready()
                }
            }
            override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) {
                if (network == selected.network && !capabilities.eligible()) pathLost()
            }
            override fun onLinkPropertiesChanged(network: Network, link: LinkProperties) {
                if (network == selected.network && (runCatching { candidates(network, link, remote).singleOrNull() }
                        .getOrNull() != selected)) pathLost()
            }
        }
        val request = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET)
            .addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN).build()
        connectivity.registerNetworkCallback(request, callback)
        return AutoCloseable { connectivity.unregisterNetworkCallback(callback) }
    }

    private fun NetworkCapabilities.eligible() = hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN) &&
        !hasTransport(NetworkCapabilities.TRANSPORT_VPN) &&
        (hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET))

    @RequiresApi(29)
    private fun candidates(network: Network, link: LinkProperties, remote: InetAddress,
        index: Int = link.interfaceName?.let(Os::if_nametoindex) ?: 0): List<Scope> {
        val device = link.interfaceName ?: return emptyList()
        if (index <= 0) return emptyList()
        val matching = link.routes.filter { it.destination.contains(remote) }
        val longest = matching.maxOfOrNull { it.destination.prefixLength } ?: return emptyList()
        val best = matching.filter { it.destination.prefixLength == longest }.toSet()
        if (best.any { it.`interface` != device || it.hasGateway() ||
                (Build.VERSION.SDK_INT >= 33 && it.type != RouteInfo.RTN_UNICAST) }) return emptyList()
        return link.linkAddresses.mapNotNull { address ->
            if (longest < address.prefixLength || !PairingLan.contains(address.address, address.prefixLength, remote)) null
            else Scope(network, device, index, address.address, address.prefixLength, best)
        }
    }
}