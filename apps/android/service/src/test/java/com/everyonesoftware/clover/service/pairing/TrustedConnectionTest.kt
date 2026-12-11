package com.everyonesoftware.clover.service.pairing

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

    @Test fun rejectsMismatchAndCancellationWithoutTryingAnotherRoute() {
        val cancel = PairingCancellation()
        for (failure in listOf(ConnectionRejected(), IOException("Unclassified TLS error"), CancellationException())) {
            val attempts = mutableListOf<SavedConnection>()
            assertThrows(failure.javaClass) {
                TrustedConnection.check(listOf(lan), cancel) { route, _ -> attempts.add(route); throw failure }
            }
            assertEquals(listOf(lan), attempts)
        }
        val attempts = mutableListOf<SavedConnection>()
        assertThrows(CancellationException::class.java) {
            TrustedConnection.check(listOf(lan), cancel) { route, _ ->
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

    @Test fun retiredStoredRouteIsNotReturnedAlongsideLan() {
        val coordinator = PairingPeer("Fixture", "AB".repeat(32), network)
        val sent = ByteArrayOutputStream()
        ConnectionRecord.write(sent, coordinator, listOf(lan))
        val bytes = sent.toByteArray().also { it[52] = 2 }
        val retired = byteArrayOf(2, 13) + "node.old.test".toByteArray() + byteArrayOf(0x12, 0x34)
        val preserved = mutableListOf<ByteArray>()
        assertEquals(listOf(lan), ConnectionRecord.read((bytes + retired).inputStream(), coordinator) { preserved.add(it) })
        assertArrayEquals(retired, preserved.single())
        val replacement = lan.copy(host = "other-pc.local")
        val updated = ByteArrayOutputStream().apply { ConnectionRecord.write(this, coordinator, listOf(replacement), preserved) }.toByteArray()
        assertEquals(listOf(replacement), ConnectionRecord.read(updated.inputStream(), coordinator))
        assertArrayEquals(retired, updated.takeLast(retired.size).toByteArray())
    }

    @Test fun persistedRoutesAreBoundToFingerprintAndNetworkWithoutChangingTrust() {
        val coordinator = PairingPeer("Fixture", "AB".repeat(32), network)
        val sent = ByteArrayOutputStream()
        ConnectionRecord.write(sent, coordinator, listOf(lan))
        fun readFor(peer: PairingPeer) = ConnectionRecord.read(ByteArrayInputStream(sent.toByteArray()), peer)
        assertEquals(listOf(lan), readFor(coordinator.copy(name = "Renamed")))
        assertEquals(emptyList<SavedConnection>(), readFor(coordinator.copy(networkId = UUID(0, 1))))
        assertEquals(emptyList<SavedConnection>(), readFor(coordinator.copy(fingerprint = "AC".repeat(32))))
        assertThrows(IOException::class.java) {
            ConnectionRecord.read(ByteArrayInputStream(sent.toByteArray() + byteArrayOf(1)), coordinator)
        }
    }
}
