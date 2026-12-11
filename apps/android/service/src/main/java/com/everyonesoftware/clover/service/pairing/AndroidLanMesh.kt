package com.everyonesoftware.clover.service.pairing

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.ssl.SSLSockets
import androidx.annotation.RequiresApi
import java.io.File
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.Socket
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLSocket

/** Native transport only. No DNS, connection fallback, or modification of pairwise trust. */
@RequiresApi(29)
internal class AndroidLanMesh(context: Context) : LanMeshBackend {
    private val connectivity = context.getSystemService(ConnectivityManager::class.java)
    private val lan = AutomaticLanPath(connectivity, LanRouteExclusions(connectivity))
    private val blocked = ConcurrentHashMap.newKeySet<Network>()
    private val peers = PeerTrust(context)
    private val connections = ConnectionStore(context)
    private val store = LanMeshStore(File(context.noBackupFilesDir, "clover-lan-mesh-v1"), peers)

    override fun watch(changed: () -> Unit) = observeOverviewNetworks(connectivity, blocked, changed)

    fun identity() = DeviceIdentity.load(createIfMissing = false)
    override fun localPin() = identity().fingerprint.hex()
    override fun read() = store.read { identity().fingerprint }
    override fun leave() = store.clear()

    override fun joinChoices(): List<PairingEnrollment> {
        val local = identity().fingerprint
        val scopes = lan.snapshot()
        return peers.enrollments { local }.filter { enrollment ->
            enrollment.generation != null && savedLan(enrollment).any { scopes(it)?.let(::eligibleMeshPath) == true }
        }
    }

    private fun eligibleMeshPath(scope: AutomaticLanPath.Scope): Boolean = scope.network !in blocked &&
        LanMeshWire.usable(scope.local) && runCatching {
            NetworkInterface.getByName(scope.device)?.let {
                it.index == scope.index && it.isUp && !it.isVirtual && !it.isLoopback && !it.isPointToPoint
            } == true
        }.getOrDefault(false)

    private fun savedLan(enrollment: PairingEnrollment): List<InetAddress> {
        fun read(load: () -> List<SavedConnection>) = try { load() } catch (_: IOException) { emptyList() }
        // Keep the verified overview preference, then the explicitly saved route. Mesh has its own fixed port.
        return (read { connections.readRecovery(enrollment) } + read { connections.readPeer(enrollment) }).asSequence()
            .filter { it.mode == PairingMode.LAN }
            .mapNotNull { canonicalIpv4Literal(it.host) }
            .filter { LanMeshWire.usable(it) && PairingLan.minimumPrefix(it) <= 31 }
            .distinct().toList()
    }

    override fun join(selected: PairingEnrollment, cancellation: PairingCancellation, recheck: () -> Unit,
        publish: (() -> Unit) -> Unit): MeshJoinPublication {
        val identity = identity()
        val expected = store.prepareJoin(selected, identity.fingerprint)
        val deadline = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(LanMeshProtocol.DEADLINE_MS)
        val candidates = savedLan(selected)
        for (remote in candidates) {
            cancellation.check()
            recheck()
            val scope = lan.select(remote)?.takeIf(::eligibleMeshPath) ?: continue
            val remaining = TimeUnit.NANOSECONDS.toMillis(deadline - System.nanoTime())
            if (remaining <= 0) break
            var connected = false
            try {
                return cancellation.withChild { attempt ->
                    settleMeshJoin(selected.localPin, attempt) { committed ->
                        val raw = Socket()
                        meshLanAttempt {
                            attempt.run(raw, remaining, ::MeshUnavailable) {
                                lan.bind(remote, raw, attempt, ConnectionVerification(), expected = scope) { source, live ->
                                    fun path() {
                                        recheck()
                                        if (!eligibleMeshPath(scope) || remote !in savedLan(selected)) throw MeshUnavailable()
                                        live()
                                        if (connected && (raw.isClosed || raw.inetAddress != remote || raw.localAddress != source)) {
                                            throw MeshUnavailable()
                                        }
                                    }
                                    store.requireJoin(expected, identity.fingerprint)
                                    meshTcpConnect {
                                        raw.bind(InetSocketAddress(source, 0))
                                        path()
                                        raw.soTimeout = remaining.toInt()
                                        raw.connect(InetSocketAddress(remote, LanMeshWire.PORT), minOf(1_400L, remaining).toInt())
                                    }
                                    connected = true
                                    store.requireJoin(expected, identity.fingerprint)
                                    LanMeshProtocol.join(raw, identity.keyManager(), identity.certificate, selected.peer.fingerprint,
                                        ::configure, ::path) { confirmed ->
                                        val joined = store.join(confirmed, identity.fingerprint, expected, raw.localAddress,
                                            raw.inetAddress, { identity().fingerprint }) { write ->
                                            publish { publishMeshJoin(attempt, ::path, write) }
                                        }
                                        committed(joined)
                                        path()
                                    }
                                }
                            }
                        }
                    }
                }
            } catch (failure: MeshUnavailable) {
                // Once TCP is established, neither protocol/identity rejection nor a stalled TLS/reply may downgrade.
                if (connected) throw failure
                cancellation.check()
            }
        }
        if (candidates.isEmpty() || candidates.none { lan.select(it)?.let(::eligibleMeshPath) == true }) throw MeshRouteNeeded()
        throw MeshUnavailable()
    }

    override fun check(sent: LanMeshRoster, target: String, cancellation: PairingCancellation, recheck: () -> Unit,
        publish: (() -> Unit) -> Unit): LanMeshRoster {
        val identity = identity()
        return connect(identity, sent, target, cancellation, recheck) { incoming, path ->
            store.exchange(incoming, identity.fingerprint, target, { write -> publish { path(); write() } }) {
                path()
                it
            }
        }
    }

    private fun connect(identity: DeviceIdentity, sent: LanMeshRoster, target: String,
        cancellation: PairingCancellation, recheck: () -> Unit, receive: (LanMeshRoster, () -> Unit) -> LanMeshRoster): LanMeshRoster {
        val remote = sent.members[target]?.address ?: throw MeshUnavailable()
        val requestedLocal = sent.members[identity.fingerprint.hex()]?.address ?: throw MeshUnavailable()
        val selected = lan.select(remote)?.takeIf { it.local == requestedLocal && it.network !in blocked } ?: throw MeshUnavailable()
        val verification = ConnectionVerification()
        val raw = Socket()
        return meshLanAttempt {
            cancellation.run(raw, LanMeshProtocol.DEADLINE_MS, ::MeshUnavailable) {
                lan.bind(remote, raw, cancellation, verification, expected = selected) { source, scope ->
                    fun path() {
                        recheck()
                        scope()
                        if (selected.network in blocked) throw MeshUnavailable()
                    }
                    path()
                    meshTcpConnect {
                        raw.bind(InetSocketAddress(source, 0))
                        path()
                        raw.soTimeout = LanMeshProtocol.DEADLINE_MS.toInt()
                        raw.connect(InetSocketAddress(remote, LanMeshWire.PORT), 1_400)
                    }
                    LanMeshProtocol.client(raw, identity.keyManager(), identity.certificate, target, sent, ::configure, ::path) {
                        receive(it, ::path)
                    }
                }
            }
        }
    }

    override fun listen(roster: LanMeshRoster, live: () -> Boolean, publish: (() -> Unit) -> Unit,
        observed: (LanMeshRoster, String) -> Unit): OverviewListener? {
        val identity = identity()
        val localPin = identity.fingerprint.hex()
        val local = roster.members[localPin]?.address ?: return null
        val binding = lan.bindings().singleOrNull { it.local == local && it.network !in blocked } ?: return null
        fun scope(remote: InetAddress): AutomaticLanPath.Scope? =
            if (!LanMeshWire.usable(remote) || binding.network in blocked) null
            else lan.select(remote)?.takeIf(binding::matches)
        fun ready() = live() && binding.network !in blocked && binding in lan.bindings()
        return ScopedRouteListener.openMesh(local, binding.device, { scope(it) != null }, ::ready) { socket, answer ->
            val original = scope(socket.inetAddress) ?: throw MeshUnavailable()
            val cancellation = PairingCancellation()
            try {
                cancellation.run(socket, LanMeshProtocol.DEADLINE_MS, ::MeshUnavailable) {
                    lan.monitorIngress(original, socket.inetAddress) { cancellation.networkLost(MeshUnavailable()) }.use {
                        fun path() {
                            cancellation.check()
                            if (!live() || scope(socket.inetAddress) != original || socket.isClosed) throw MeshUnavailable()
                        }
                        fun member(pin: String): Boolean {
                            path()
                            val current = store.read { identity.fingerprint } ?: return false
                            return current.network == roster.network && current.adminPin == roster.adminPin && pin in current.members
                        }
                        socket.soTimeout = LanMeshProtocol.DEADLINE_MS.toInt()
                        LanMeshProtocol.serve(socket, identity.keyManager(serveChecks = true), identity.certificate,
                            ::member, ::configure, ::path) { remote, incoming, reply ->
                            val current = store.exchange(incoming, identity.fingerprint, remote,
                                { write -> publish { path(); write() } }) { durable ->
                                answer { path(); reply(durable) }
                                durable
                            }
                            path()
                            observed(current, remote)
                        }
                    }
                }
            } catch (failure: Exception) {
                // Malformed or stalled guests do not retire a healthy listener.
                throw IOException("Mesh exchange did not complete.", failure)
            }
        }
    }

    private fun configure(socket: SSLSocket) {
        // Android's Conscrypt enables peer-initiated TLS 1.2 renegotiation and exposes no
        // per-socket opt-out. TLS 1.3 removes renegotiation; never reopen as TLS 1.2.
        if ("TLSv1.3" !in socket.supportedProtocols) throw MeshAuthenticationFailed()
        socket.enabledProtocols = arrayOf("TLSv1.3")
        if (SSLSockets.isSupportedSocket(socket)) SSLSockets.setUseSessionTickets(socket, false)
    }
}

internal data class MeshJoinPublication(val roster: LanMeshRoster, val localPin: String, val pathVerified: Boolean)

internal fun publishMeshJoin(cancellation: PairingCancellation, requirePath: () -> Unit, write: () -> Unit) {
    requirePath()
    cancellation.publish(write)
}

internal fun settleMeshJoin(localPin: String, cancellation: PairingCancellation,
    exchange: ((LanMeshRoster) -> Unit) -> Unit): MeshJoinPublication {
    var durable: LanMeshRoster? = null
    val pathVerified = try {
        exchange { durable = it }
        cancellation.checkPublicationPath()
        true
    } catch (failure: Exception) {
        // Once the rename and readback complete, late transport failures cannot undo membership.
        if (durable == null) throw failure
        false
    }
    return MeshJoinPublication(checkNotNull(durable), localPin, pathVerified)
}

internal class MeshNotAdmitted : IOException()
internal class MeshAdminPairingMissing : IOException()
internal class MeshRouteNeeded : IOException()
internal class MeshUnavailable : IOException()
internal class MeshAuthenticationFailed : IOException()
internal class MeshConfirmationRejected : IOException()

private inline fun <T> meshLanAttempt(connect: () -> T): T = try { connect() }
catch (_: ConnectionUnavailable) { throw MeshUnavailable() }

internal inline fun meshTcpConnect(connect: () -> Unit) {
    try { connect() }
    catch (_: IOException) { throw MeshUnavailable() }
    catch (_: SecurityException) { throw MeshUnavailable() }
}
