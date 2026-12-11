package com.everyonesoftware.clover.service.pairing

import java.io.ByteArrayOutputStream
import java.io.IOException
import java.util.UUID
import org.junit.Assert.*
import org.junit.Test

class OverviewRecoveryTest {
    private val lan = SavedConnection(PairingMode.LAN, "192.168.30.1", DeviceOverview.PORT)
    private val moved = lan.copy(host = "192.168.30.12")
    private val tail = SavedConnection(PairingMode.TAILSCALE, "100.101.0.87", DeviceOverview.PORT)
    private val inventory = TrustedConnection.OverviewExchange(OverviewReply.InventoryUnavailable, emptyList(), true)

    @Test fun savedTailSnapshotIsVisibleBeforeReprobingTheOfferedLanAddress() {
        val attempts = mutableListOf<SavedConnection>()
        val reports = mutableListOf<OverviewRecoveryReport>()
        recoverOverview(listOf(tail, lan), PairingCancellation(), discover = {
            assertEquals(tail, reports.last().used)
            assertEquals(OverviewReply.InventoryUnavailable, reports.last().reply)
            emptyList()
        }, probe = { route, candidate, _, _ ->
            attempts += route
            when (route) {
                lan -> throw ConnectionUnavailable()
                tail -> { assertFalse(candidate); inventory.copy(offers = listOf(moved)) }
                moved -> { assertTrue(candidate); inventory }
                else -> error("Unexpected route")
            }
        }, report = reports::add)
        assertEquals(listOf(lan, tail, moved), attempts)
        assertEquals(tail, reports.last().used)
        assertFalse(reports.last().searching)
        assertEquals(mapOf(lan to OverviewRouteHealth.UNAVAILABLE, tail to OverviewRouteHealth.VERIFIED,
            moved to OverviewRouteHealth.VERIFIED), reports.last().evidence.associate { it.route to it.health })
    }

    @Test fun emptyDiscoveryStillFollowsBoundedCyclicLanAndTailOffers() {
        val second = moved.copy(host = "192.168.30.13")
        val third = moved.copy(host = "192.168.30.14")
        val fourth = moved.copy(host = "192.168.30.15")
        val beyondLimit = moved.copy(host = "192.168.30.16")
        val offeredTail = tail.copy(host = "100.101.0.88")
        val attempts = mutableListOf<SavedConnection>()
        val reports = mutableListOf<OverviewRecoveryReport>()
        recoverOverview(listOf(tail), PairingCancellation(), discover = { emptyList() },
            probe = { route, candidate, _, _ ->
                attempts += route
                assertEquals(route != tail, candidate)
                inventory.copy(offers = when (route) {
                    tail -> listOf(moved)
                    moved -> listOf(moved, second, second, third, offeredTail)
                    second -> listOf(moved, offeredTail)
                    third -> listOf(second)
                    offeredTail -> listOf(tail, moved, fourth, beyondLimit)
                    fourth -> listOf(offeredTail, beyondLimit)
                    else -> error("Unexpected candidate: $route")
                })
            }, report = reports::add)
        assertEquals(listOf(tail, moved, second, third, offeredTail, fourth), attempts)
        assertEquals(attempts.toSet(), reports.last().evidence.filter {
            it.health == OverviewRouteHealth.VERIFIED
        }.map { it.route }.toSet())
        assertEquals(tail, reports.last().used)
        assertFalse(reports.last().searching)
    }

    @Test fun authenticatedRejectionNeverFallsBackOrLooksForLan() {
        var last: OverviewRecoveryReport? = null
        recoverOverview(listOf(tail, lan), PairingCancellation(), discover = { error("Unexpected UDP search") },
            probe = { route, _, _, _ -> assertEquals(lan, route); throw ConnectionRejected() }, report = { last = it })
        assertNull(last!!.used)
        assertEquals(OverviewRouteHealth.REJECTED, last!!.evidence.first().health)
        assertEquals(OverviewRouteHealth.NEVER_VERIFIED, last!!.evidence.last().health)
    }

    @Test fun newOfferCannotBecomeVerifiedWithLegacySharingOff() {
        val reports = mutableListOf<OverviewRecoveryReport>()
        recoverOverview(listOf(lan), PairingCancellation(), discover = { error("Unexpected UDP search") },
            probe = { route, candidate, _, _ ->
                if (candidate) {
                    assertEquals(tail, route)
                    TrustedConnection.OverviewExchange(OverviewReply.SharingOff, emptyList(), false)
                } else inventory.copy(offers = listOf(tail))
            }, report = reports::add)
        assertEquals(lan, reports.last().used)
        assertEquals(OverviewRouteHealth.REJECTED, reports.last().evidence.last().health)
    }

    @Test fun independentOffersRetainMultipleVerifiedRoutesAfterRejection() {
        val second = moved.copy(host = "192.168.30.13")
        val third = moved.copy(host = "192.168.30.14")
        val attempts = mutableListOf<SavedConnection>()
        val reports = mutableListOf<OverviewRecoveryReport>()
        recoverOverview(listOf(lan), PairingCancellation(), discover = { error("Unexpected UDP search") },
            probe = { route, candidate, _, _ ->
                attempts += route
                if (!candidate) inventory.copy(offers = listOf(moved, second, second, third, tail))
                else if (route == moved) throw ConnectionRejected()
                else inventory
            }, report = reports::add)
        assertEquals(listOf(lan, moved, second, third, tail), attempts)
        assertEquals(OverviewRouteHealth.REJECTED, reports.last().evidence.first { it.route == moved }.health)
        assertEquals(setOf(lan, second, third, tail), reports.last().evidence.filter {
            it.health == OverviewRouteHealth.VERIFIED
        }.map { it.route }.toSet())
        assertEquals(lan, reports.last().used)
    }

    @Test fun unexpectedProbeErrorDoesNotLeaveARouteSearching() {
        val reports = mutableListOf<OverviewRecoveryReport>()
        assertThrows(IllegalStateException::class.java) {
            recoverOverview(listOf(lan), PairingCancellation(), discover = { error("Unexpected UDP search") },
                probe = { _, _, _, _ -> error("Unexpected backend error") }, report = reports::add)
        }
        assertFalse(reports.last().searching)
        assertEquals(OverviewRouteHealth.NEVER_VERIFIED, reports.last().evidence.single().health)
    }

    @Test fun recoveryDatagramsRequireV4CurrentNonceCapabilityAndKnownPin() {
        val pin = "A1".repeat(32)
        val query = RecoveryPackets.query()
        val packet = checkNotNull(RecoveryPackets.answer(query.encode(), pin))
        assertEquals(48557, RecoveryPackets.PORT)
        assertEquals(pin, RecoveryPackets.hint(packet, query) { it == pin })
        assertNull(RecoveryPackets.answer(PeerLanPackets.Query(query.nonce, PeerLanPackets.Version.LEGACY).encode(), pin))
        assertNull(RecoveryPackets.hint(packet, RecoveryPackets.query()) { true })
        assertNull(RecoveryPackets.hint(packet, query) { false })
        assertNull(RecoveryPackets.hint(packet + 0.toByte(), query) { true })
        assertNull(RecoveryPackets.hint(PeerLanPackets.answer(query, "Enrollment name", pin, true)!!, query) { true })
        assertNull(RecoveryPackets.hint(PeerLanPackets.answer(query, "Clover", pin, false)!!, query) { true })
    }

    @Test fun recoveryScanKeepsLateRepliesForTheActiveCohort() {
        val earlyPeer = "AA".repeat(32)
        val latePeer = "BB".repeat(32)
        val others = List(32) { "%02X".format(it).repeat(32) }
        val enrolled = (others + earlyPeer + latePeer).toSet()
        val query = RecoveryPackets.query()
        val batch = RecoveryHintBatch<Int>(setOf(earlyPeer, latePeer), enrolled::contains)
        val replies = others + List(24) { earlyPeer } + latePeer
        for ((address, pin) in replies.withIndex()) {
            if (batch.isFull) break
            val packet = checkNotNull(RecoveryPackets.answer(query.encode(), pin))
            batch.accept(packet, query) { address }
        }
        assertEquals(listOf(56), batch.hints.filter { it.pin == latePeer }.map { it.endpoint })
        assertTrue(batch.hints.none { it.pin in others })
        assertEquals(listOf(32, 33, 34), batch.hints.filter { it.pin == earlyPeer }.map { it.endpoint })
    }

    @Test fun routeRecordRejectsWrongGenerationLocalPinAndNetwork() {
        val enrollment = PairingEnrollment(PairingPeer("Fixture", "AA".repeat(32), UUID.randomUUID()), "BB".repeat(32), UUID.randomUUID())
        val routes = listOf(moved, lan, tail)
        val bytes = ByteArrayOutputStream().apply { ConnectionRecord.writeRecovery(this, enrollment, routes) }.toByteArray()
        assertEquals(routes, ConnectionRecord.readRecovery(bytes.inputStream(), enrollment))
        for (stale in listOf(enrollment.copy(generation = UUID.randomUUID()), enrollment.copy(localPin = "CC".repeat(32)),
            enrollment.copy(peer = enrollment.peer.copy(networkId = UUID.randomUUID())))) {
            assertThrows(IOException::class.java) { ConnectionRecord.readRecovery(bytes.inputStream(), stale) }
        }
        assertThrows(IOException::class.java) { ConnectionRecord.readRecovery((bytes + 0.toByte()).inputStream(), enrollment) }
    }
}
