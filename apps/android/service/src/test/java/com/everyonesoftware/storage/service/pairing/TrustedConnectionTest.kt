package com.everyonesoftware.storage.service.pairing

import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.io.InputStream
import java.net.SocketTimeoutException
import java.util.UUID
import java.util.concurrent.CancellationException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class TrustedConnectionTest {
    private val network = UUID.fromString("00112233-4455-6677-8899-aabbccddeeff")
    private val echo = "0100112233445566778899aabbccddeeff".unhex()
    private val lan = SavedConnection(PairingMode.LAN, "pc.local", 48553)
    private val vpn = SavedConnection(PairingMode.TAILSCALE, "100.64.10.2", 48888)

    @Test fun exchangesOnlyTheVersionAndNetworkInNetworkByteOrder() {
        val sent = ByteArrayOutputStream()
        TrustedConnection.exchange(ByteArrayInputStream(echo), sent, network)
        assertArrayEquals(echo, sent.toByteArray())
    }

    @Test fun rejectsWrongVersionWrongNetworkAndTruncatedReplies() {
        for (reply in listOf(echo.copyOf().also { it[0] = 2 }, echo.copyOf().also { it[16] = 0 },
            echo.copyOf(16), echo + byteArrayOf(1))) {
            assertThrows(ConnectionRejected::class.java) {
                TrustedConnection.exchange(ByteArrayInputStream(reply), ByteArrayOutputStream(), network)
            }
        }
    }

    @Test fun incompleteAuthenticatedReplyIsARejectionEvenOnTimeout() {
        val stalledReply = object : InputStream() {
            override fun read(): Int = throw SocketTimeoutException()
        }
        assertThrows(ConnectionRejected::class.java) {
            TrustedConnection.exchange(stalledReply, ByteArrayOutputStream(), network)
        }
    }

    @Test fun savedLanWinsEvenWhenTailscaleWasSavedFirst() {
        val attempts = mutableListOf<SavedConnection>()
        assertEquals(lan, TrustedConnection.check(listOf(vpn, lan), PairingCancellation()) { route, _ -> attempts.add(route) })
        assertEquals(listOf(lan), attempts)
    }

    @Test fun triesTailscaleAfterLanIsUnreachable() {
        val attempts = mutableListOf<SavedConnection>()
        assertEquals(vpn, TrustedConnection.check(listOf(vpn, lan), PairingCancellation()) { route, _ ->
            attempts.add(route)
            if (route == lan) throw ConnectionUnavailable()
        })
        assertEquals(listOf(lan, vpn), attempts)
    }

    @Test fun rejectsMismatchAndCancellationWithoutTryingAnotherRoute() {
        val cancel = PairingCancellation()
        for (failure in listOf(ConnectionRejected(), IOException("Unclassified TLS error"), CancellationException())) {
            val attempts = mutableListOf<SavedConnection>()
            assertThrows(failure.javaClass) {
                TrustedConnection.check(listOf(vpn, lan), cancel) { route, _ -> attempts.add(route); throw failure }
            }
            assertEquals(listOf(lan), attempts)
        }
        val attempts = mutableListOf<SavedConnection>()
        assertThrows(CancellationException::class.java) {
            TrustedConnection.check(listOf(vpn, lan), cancel) { route, _ ->
                attempts.add(route)
                cancel.cancel()
                throw ConnectionUnavailable()
            }
        }
        assertEquals(listOf(lan), attempts)
    }

    @Test fun cancellationBeforePublicationDoesNotWrite() {
        val cancellation = PairingCancellation()
        cancellation.cancel()
        assertThrows(CancellationException::class.java) {
            cancellation.publish { error("Must not publish a cancelled route") }
        }
    }

    @Test fun cancellationAfterPublicationStartsDoesNotMaskSuccess() {
        val cancellation = PairingCancellation()
        val publishing = CountDownLatch(1)
        val release = CountDownLatch(1)
        PairingWork("publish-route") {
            cancellation.publish {
                publishing.countDown()
                check(release.await(5, TimeUnit.SECONDS))
            }
            cancellation.check()
            "saved"
        }.use { worker ->
            try {
                check(publishing.await(5, TimeUnit.SECONDS))
                cancellation.cancel()
            } finally {
                release.countDown()
            }
            assertEquals("saved", worker.result.get(5, TimeUnit.SECONDS))
        }
    }

    @Test fun olderTailscaleHostnameRecordsRemainReadableForReplacementOrRemoval() {
        val coordinator = PairingPeer("Fixture", "AB".repeat(32), network)
        val legacy = vpn.copy(host = "node.example.ts.net")
        val sent = ByteArrayOutputStream()
        ConnectionRecord.write(sent, coordinator, listOf(lan, legacy))
        val routes = ConnectionRecord.read(ByteArrayInputStream(sent.toByteArray()), coordinator)
        assertEquals(listOf(lan, legacy), routes)
        assertEquals(null, routes.last().target().address)
    }

    @Test fun persistedRoutesAreBoundToFingerprintAndNetworkWithoutChangingTrust() {
        val coordinator = PairingPeer("Fixture", "AB".repeat(32), network)
        val sent = ByteArrayOutputStream()
        ConnectionRecord.write(sent, coordinator, listOf(lan, vpn))
        fun readFor(peer: PairingPeer) = ConnectionRecord.read(ByteArrayInputStream(sent.toByteArray()), peer)
        assertEquals(listOf(lan, vpn), readFor(coordinator.copy(name = "Renamed")))
        assertEquals(emptyList<SavedConnection>(), readFor(coordinator.copy(networkId = UUID(0, 1))))
        assertEquals(emptyList<SavedConnection>(), readFor(coordinator.copy(fingerprint = "AC".repeat(32))))
        assertThrows(IOException::class.java) {
            ConnectionRecord.read(ByteArrayInputStream(sent.toByteArray() + byteArrayOf(1)), coordinator)
        }
    }
}
