package com.everyonesoftware.clover.service.pairing

import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketException
import java.util.concurrent.CancellationException
import java.util.concurrent.CompletableFuture
import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit.SECONDS
import org.junit.Assert.*
import org.junit.Test

class PeerQrTest {
    private val pin = "AB".repeat(32)
    private val secret = "12".repeat(32)
    private val valid = "clover-peer-qr-v1:$pin:1120:$secret:L@192.168.1.10@48553,T@100.64.1.2@48553"

    @Test fun acceptsRoleFreeInvitationWithBothModes() {
        assertEquals(valid, PeerQr.parse(valid, 1000).use { it.encode() })
    }

    @Test fun rejectsMalformedAndStaleInvitations() {
        listOf(valid.replace(pin, pin.lowercase()), valid.replace("1120", "01120"),
            valid.replace("1120", "1151"), valid.replace("1120", "1000"),
            valid.replace("192.168.1.10", "192.168.01.10"), valid.replace("192.168.1.10", "example.org"),
            valid.replace("192.168.1.10", "8.8.8.8"), valid.replace("T@", "L@"),
            valid.replace("48553", "048553"), valid.replace("48553", "65536"),
            "$valid,L@192.168.1.10@48553", "$valid,", " $valid").forEach { text ->
            assertThrows(IOException::class.java) { PeerQr.parse(text, 1000) }
        }
    }

    @Test fun validProofOnSurvivingListenerRetiresOfferWhenAnotherAdvertisedScopeIsLost() {
        PeerQr.parse(valid, 1000).use { offer ->
            var secondaryLive = true
            val advertisedScopes = offer.endpoints.associateWith { endpoint ->
                { endpoint.mode == PairingMode.LAN || secondaryLive }
            }
            val claim = PeerQrClaim(offer, { true }, now = { 1000 },
                advertisedScopesLive = { advertisedScopes.values.all { it() } })
            val proof = ByteArray(32) { 0x12 }

            assertTrue(advertisedScopes.values.all { it() })
            secondaryLive = false
            assertTrue(advertisedScopes.getValue(offer.endpoints.first())())
            // No polling: the proof decision itself must notice the other scope's loss.
            assertFalse("A surviving listener must not claim a stale advertised offer", claim.claim(proof))
            secondaryLive = true
            assertFalse("A retired offer must not revive when its scope returns", claim.claim(proof))
        }
    }

    @Test fun scopeLossAfterProofLeavesTheProvenExchangeInCharge() {
        PeerQr.parse(valid, 1000).use { offer ->
            var scopesLive = true
            val claim = PeerQrClaim(offer, { true }, now = { 1000 }, advertisedScopesLive = { scopesLive })
            val proof = ByteArray(32) { 0x12 }
            assertTrue(claim.claim(proof))
            scopesLive = false
            assertEquals(PeerQrClaim.State.PROVEN, claim.refresh())
            assertFalse(claim.claim(proof))
        }
    }

    @Test fun scopedFixtureFallsBackOnRealTcpRefusalButNotOnAuthenticationRejection() {
        val loopback = InetAddress.getByName("127.0.0.1")
        val other = InetAddress.getByName("127.0.0.2")
        ServerSocket(0, 1, loopback).use { listener ->
            listener.soTimeout = 3_000
            val accepted = FutureTask { listener.accept().use { it.inetAddress } }
            Thread(accepted).apply { isDaemon = true; start() }
            val endpoints = PeerQr.parse(valid, 1000).use { it.endpoints }
            val attempted = mutableListOf<PairingMode>()
            connectPeerQr(endpoints, { System.nanoTime() / 1_000_000 }) { endpoint, timeout ->
                attempted += endpoint.mode
                if (endpoint.mode == PairingMode.LAN) assertTrue(timeout in 1..1000)
                // Fixture only: map each eligible literal to a different exact socket address.
                val fixtureRemote = if (endpoint.mode == PairingMode.LAN) other else loopback
                Socket().use {
                    it.bind(InetSocketAddress(other, 0))
                    try { it.connect(InetSocketAddress(fixtureRemote, listener.localPort), timeout.toInt()) }
                    catch (_: SocketException) { throw ConnectionUnavailable() }
                }
            }
            assertEquals(other, accepted.get(4, SECONDS))
            assertEquals(listOf(PairingMode.LAN, PairingMode.TAILSCALE), attempted)
            attempted.clear()
            assertThrows(ConnectionRejected::class.java) {
                connectPeerQr(endpoints, { 0L }) { endpoint, _ ->
                    attempted += endpoint.mode
                    throw ConnectionRejected()
                }
            }
            assertEquals(listOf(PairingMode.LAN), attempted)
        }
    }

    @Test fun missingInitialVpnCallbackAllowsTheNextQrEndpoint() {
        val one = PeerQrEndpoint(PairingMode.TAILSCALE, InetAddress.getByName("100.64.1.2"), 48553)
        val two = one.copy(address = InetAddress.getByName("100.64.1.3"))
        val attempted = mutableListOf<PeerQrEndpoint>()
        connectPeerQr(listOf(one, two), { 0L }) { endpoint, _ ->
            attempted += endpoint
            if (endpoint == one) Socket().use { socket ->
                withMonitoredVpnPath(one, socket, PairingCancellation(), ConnectionVerification(), { one },
                    monitor = { awaitInitialVpnPath(CompletableFuture(), 0); error("Unexpected callback") },
                    bind = { _, _ -> error("No confirmed path") }, exchange = { error("No connection") })
            }
        }
        assertEquals(listOf(one, two), attempted)
    }

    @Test fun initialVpnCallbackTimeoutDoesNotMaskCancellationOrOfferExpiry() {
        PeerQr.parse(valid, 1000).use { offer ->
            val tail = offer.endpoints.single { it.mode == PairingMode.TAILSCALE }
            for (cancel in listOf(false, true)) {
                val cancellation = PairingCancellation()
                val expiry = PeerQr.invalid()
                var now = 1000L
                val failure = runCatching {
                    connectPeerQr(listOf(tail, tail.copy(port = tail.port + 1)), { 0L }, checkCurrent = {
                        cancellation.check()
                        if (!offer.isCurrent(now)) throw expiry
                    }) { endpoint, _ ->
                        assertEquals(tail, endpoint)
                        Socket().use { socket ->
                            withMonitoredVpnPath(tail, socket, cancellation, ConnectionVerification(), { tail },
                                monitor = {
                                    if (cancel) cancellation.cancel() else now = 1120
                                    awaitInitialVpnPath(CompletableFuture(), 0)
                                    error("Unexpected callback")
                                }, bind = { _, _ -> error("No confirmed path") }, exchange = { error("No connection") })
                        }
                    }
                }.exceptionOrNull()
                if (cancel) assertTrue(failure is CancellationException) else assertSame(expiry, failure)
            }
        }
    }

    @Test fun roleFreeCheckCannotSubstituteTheLegacyPathForItsSelectedVpn() {
        val selected = "selected VPN interface and route"
        val replacement = "replacement VPN with the same source IP"
        var current = selected
        var monitoring = false
        Socket().use { socket ->
            assertThrows(ConnectionUnavailable::class.java) {
                withTrustedPairingPath(legacy = { fail("Must never try an independently selected legacy path") }, exact = {
                    withMonitoredVpnPath(selected, socket, PairingCancellation(), ConnectionVerification(), { current },
                        monitor = {
                            monitoring = true
                            current = replacement
                            AutoCloseable { monitoring = false }
                        }, bind = { _, _ -> fail("Must recheck the original path before binding") },
                        exchange = { fail("Must not connect on another path") })
                })
            }
        }
        assertFalse(monitoring)
    }

    @Test fun blockingAfterCertificateClosesTheCheckSocketAndRetiresItsSubscription() {
        val selected = "selected VPN interface and route"
        val cancellation = PairingCancellation()
        val verification = ConnectionVerification()
        var blocked: (() -> Unit)? = null
        Socket().use { socket ->
            assertThrows(ConnectionRejected::class.java) {
                cancellation.run(socket) {
                    withMonitoredVpnPath(selected, socket, cancellation, verification, { selected },
                        monitor = { callback -> blocked = callback; AutoCloseable { blocked = null } },
                        bind = { path, raw ->
                            assertEquals(selected, path)
                            assertSame(socket, raw)
                            assertNotNull(blocked)
                        }, exchange = { checkPath ->
                            checkPath()
                            verification.sawCertificate()
                            checkNotNull(blocked).invoke()
                            assertTrue(socket.isClosed)
                            checkPath()
                        })
                }
            }
        }
        assertNull(blocked)
    }
}
