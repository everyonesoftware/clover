package com.everyonesoftware.clover.service.pairing

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketException

import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit.SECONDS
import org.junit.Assert.*
import org.junit.Test

class PeerQrTest {
    private val pin = "AB".repeat(32)
    private val secret = "12".repeat(32)
    private val valid = "clover-peer-qr-v1:$pin:1120:$secret:L@192.168.1.10@48553,L@192.168.1.11@48553"

    @Test fun qrCompatibilityHintRejectsIneligibleNonzeroAddresses() {
        for (payload in listOf("08080808", "7F000001", "64401002", "00000001")) {
            assertThrows(IOException::class.java) {
                exchangePeerQrCompatibilityHint(ByteArrayInputStream("4C$payload".unhex()), ByteArrayOutputStream())
            }
        }
    }

    @Test fun qrCompatibilityHintConsumesEligibleOrZeroPayloadWithoutReturningAnAddress() {
        for (payload in listOf("C0A8010A", "00000000")) {
            val input = ByteArrayInputStream("4C${payload}48".unhex())
            val output = ByteArrayOutputStream()
            exchangePeerQrCompatibilityHint(input, output)
            assertArrayEquals("4C00000000".unhex(), output.toByteArray())
            assertEquals(0x48, input.read())
        }
    }

    @Test fun mixedInvitationKeepsOnlyLanEndpoints() {
        val retired = "T@100.64.1.2@48553"
        assertEquals(valid, PeerQr.parse("$valid,$retired", 1000).use { it.encode() })
    }

    @Test fun reservedOnlyInvitationDoesNotCreateAnEndpoint() {
        assertThrows(IOException::class.java) {
            PeerQr.parse("${valid.substringBeforeLast(':')}:T@192.168.1.10@48553", 1000)
        }
    }

    @Test fun rejectsMalformedAndStaleInvitations() {
        listOf(valid.replace(pin, pin.lowercase()), valid.replace("1120", "01120"),
            valid.replace("1120", "1151"), valid.replace("1120", "1000"),
            valid.replace("192.168.1.10", "192.168.01.10"), valid.replace("192.168.1.10", "example.org"),
            valid.replace("192.168.1.10", "8.8.8.8"), valid.replace("L@", "X@"),
            valid.replace("48553", "048553"), valid.replace("48553", "65536"),
            "$valid,L@192.168.1.10@48553", "$valid,", " $valid").forEach { text ->
            assertThrows(IOException::class.java) { PeerQr.parse(text, 1000) }
        }
    }

    @Test fun validProofOnSurvivingListenerRetiresOfferWhenAnotherAdvertisedScopeIsLost() {
        PeerQr.parse(valid, 1000).use { offer ->
            var secondaryLive = true
            val advertisedScopes = offer.endpoints.associateWith { endpoint ->
                { endpoint == offer.endpoints.first() || secondaryLive }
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
            val attempted = mutableListOf<PeerQrEndpoint>()
            connectPeerQr(endpoints, { System.nanoTime() / 1_000_000 }) { endpoint, timeout ->
                attempted += endpoint
                assertTrue(timeout in 1..5000)
                // Fixture only: map each eligible literal to a different exact socket address.
                val fixtureRemote = if (endpoint == endpoints.first()) other else loopback
                Socket().use {
                    it.bind(InetSocketAddress(other, 0))
                    try { it.connect(InetSocketAddress(fixtureRemote, listener.localPort), timeout.toInt()) }
                    catch (_: SocketException) { throw ConnectionUnavailable() }
                }
            }
            assertEquals(other, accepted.get(4, SECONDS))
            assertEquals(endpoints, attempted)
            attempted.clear()
            assertThrows(ConnectionRejected::class.java) {
                connectPeerQr(endpoints, { 0L }) { endpoint, _ ->
                    attempted += endpoint
                    throw ConnectionRejected()
                }
            }
            assertEquals(listOf(endpoints.first()), attempted)
        }
    }

}
