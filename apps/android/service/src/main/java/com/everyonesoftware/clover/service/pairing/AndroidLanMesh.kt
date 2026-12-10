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
import java.net.Socket
import java.util.concurrent.ConcurrentHashMap
import javax.net.ssl.SSLSocket

/** Native transport only. No DNS, connection fallback, or modification of pairwise trust. */
@RequiresApi(29)
internal class AndroidLanMesh(context: Context) : LanMeshBackend {
    private val connectivity = context.getSystemService(ConnectivityManager::class.java)
    private val lan = AutomaticLanPath(connectivity, PairingVpn(connectivity))
    private val blocked = ConcurrentHashMap.newKeySet<Network>()
    private val store = LanMeshStore(File(context.noBackupFilesDir, "clover-lan-mesh-v1"), PeerTrust(context))

    override fun watch(changed: () -> Unit) = observeOverviewNetworks(connectivity, blocked, changed)

    fun identity() = DeviceIdentity.load(createIfMissing = false)
    override fun localPin() = identity().fingerprint.hex()
    override fun read() = store.read { identity().fingerprint }
    override fun leave() = store.clear()

    override fun join(text: String, cancellation: PairingCancellation, recheck: () -> Unit,
        publish: (() -> Unit) -> Unit): MeshJoinPublication {
        val invitation = try { LanMeshWire.invitation(text) } catch (_: IOException) { throw MeshInvalidInvitation() }
        val identity = identity()
        val expected = store.prepareJoin(invitation, identity.fingerprint)
        return settleMeshJoin(identity.fingerprint.hex(), cancellation) { committed ->
            connect(identity, invitation, invitation.adminPin, cancellation, recheck) { confirmed, path ->
                val joined = store.join(invitation, confirmed, identity.fingerprint, expected) { write ->
                    publish { publishMeshJoin(cancellation, path, write) }
                }
                committed(joined)
                path()
                joined
            }
        }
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

internal class MeshInvalidInvitation : IOException()
internal class MeshNotAdmitted : IOException()
internal class MeshAdminPairingMissing : IOException()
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
