package com.everyonesoftware.storage.service.pairing

import java.io.IOException
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.SocketTimeoutException
import java.security.KeyStore
import java.security.PrivateKey
import java.security.cert.X509Certificate
import java.util.concurrent.CancellationException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit.SECONDS
import org.junit.Assert.*
import org.junit.BeforeClass
import org.junit.Test

class PeerExchangeTest {
    @Test fun bothRolesCompareTheSameCodeAndSaveOnlyTheOtherLeaf() {
        val confirmations = CountDownLatch(2)
        val prompts = arrayOfNulls<PairingChallenge>(2)
        var receiverSaved = false
        var initiatorSaved = false
        val (receiverError, initiatorError) = exchange(
            admit = { pin -> assertEquals(initiator.fingerprint.hex(), pin); true },
            receiverConfirm = { prompts[0] = it; confirmations.countDown(); assertTrue(confirmations.await(5, SECONDS)); true },
            initiatorConfirm = { prompts[1] = it; confirmations.countDown(); assertTrue(confirmations.await(5, SECONDS)); true },
            receiverSave = { assertEquals(PairingPeer("Initiator 🚀", initiator.fingerprint.hex(), emptyNetwork), it); receiverSaved = true },
            initiatorSave = { assertEquals(PairingPeer("Receiver", receiver.fingerprint.hex(), emptyNetwork), it); initiatorSaved = true },
        )
        assertNull(receiverError?.stackTraceToString(), receiverError)
        assertNull(initiatorError?.stackTraceToString(), initiatorError)
        assertTrue(receiverSaved && initiatorSaved)
        assertEquals("Initiator 🚀", prompts[0]?.peerName)
        assertEquals("Receiver", prompts[1]?.peerName)
        assertEquals(prompts[0]?.code, prompts[1]?.code)
        assertTrue(prompts[0]!!.code.matches(Regex("[0-9]{6}")))
    }

    @Test fun wrongPinIsRejectedBeforeAdmissionOrEitherPrompt() {
        val (receiverError, initiatorError) = exchange(expected = "F".repeat(64),
            admit = { error("unexpected admission") })
        assertTrue(receiverError?.stackTraceToString(), receiverError is IOException)
        assertTrue(initiatorError?.stackTraceToString(), initiatorError is IOException)
        assertFalse(initiatorError is PairingUncertain)
    }

    @Test fun sameLeafIsRejectedBeforeAdmissionOrEitherPrompt() {
        val (receiverError, initiatorError) = exchange(clientIdentity = receiver,
            admit = { error("unexpected admission") })
        assertTrue(receiverError?.stackTraceToString(), receiverError is IOException)
        assertTrue(initiatorError?.stackTraceToString(), initiatorError is IOException)
    }

    @Test fun deniedAdmissionShowsNoCodeAndSavesNothing() {
        var admitted = false
        val (receiverError, initiatorError) = exchange(admit = {
            assertEquals(initiator.fingerprint.hex(), it); admitted = true; false
        })
        assertTrue(admitted)
        assertTrue(receiverError?.stackTraceToString(), receiverError is IOException)
        assertTrue(initiatorError?.stackTraceToString(), initiatorError is IOException)
    }

    @Test fun receiverDeclineInterruptsThePendingInitiatorPromptWithoutSaving() {
        val prompted = CountDownLatch(1)
        val retired = CountDownLatch(1)
        val (receiverError, initiatorError) = exchange(
            receiverConfirm = { assertTrue(prompted.await(5, SECONDS)); false },
            initiatorConfirm = {
                prompted.countDown()
                try { CountDownLatch(1).await(15, SECONDS); error("prompt not cancelled") }
                finally { retired.countDown() }
            },
        )
        assertTrue(receiverError?.stackTraceToString(), receiverError is PairingDeclined)
        assertTrue(initiatorError?.stackTraceToString(), initiatorError is PairingDeclined)
        assertTrue(retired.await(5, SECONDS))
    }

    @Test fun initiatorDeclineAfterBothPromptsSavesNothing() {
        val prompted = CountDownLatch(2)
        val (receiverError, initiatorError) = exchange(
            receiverConfirm = { prompted.countDown(); assertTrue(prompted.await(5, SECONDS)); true },
            initiatorConfirm = { prompted.countDown(); assertTrue(prompted.await(5, SECONDS)); false },
        )
        assertTrue(receiverError?.stackTraceToString(), receiverError is PairingDeclined)
        assertTrue(initiatorError?.stackTraceToString(), initiatorError is PairingDeclined)
    }

    @Test fun localCancellationBeforeApprovalIsNotUncertain() {
        val cancel = PairingCancellation()
        val (receiverError, initiatorError) = exchange(initiatorCancel = cancel,
            receiverConfirm = { true }, initiatorConfirm = { cancel.cancel(); true })
        assertTrue(receiverError?.stackTraceToString(), receiverError is IOException)
        assertTrue(initiatorError?.stackTraceToString(), initiatorError is CancellationException)
        assertFalse(cancel.confirmedEnrollment)
    }

    @Test fun introductionDeadlineClosesRawSocketEvenWithoutSocketReadTimeout() {
        ServerSocket(0, 1, InetAddress.getLoopbackAddress()).use { listener ->
            Socket(listener.inetAddress, listener.localPort).use { stalled ->
                listener.accept().use { server ->
                    assertEquals(0, server.soTimeout)
                    stalled.soTimeout = 8_000
                    val task = FutureTask {
                        assertThrows(SocketTimeoutException::class.java) {
                            PeerExchange.run(server, receiver, "Receiver", true, null, PairingCancellation(),
                                { error("unexpected admission") }, { error("unexpected prompt") }, { error("unexpected save") })
                        }
                    }
                    Thread(task, "test-peer-deadline").apply { isDaemon = true; start() }
                    assertEquals(-1, stalled.getInputStream().read())
                    task.get(8, SECONDS)
                    assertTrue(server.isClosed)
                }
            }
        }
    }

    @Test fun receiverCancellationAfterItsSaveCannotBecomeOrdinaryCancellation() {
        val cancel = PairingCancellation()
        val (receiverError, initiatorError) = exchange(receiverCancel = cancel,
            receiverConfirm = { true }, initiatorConfirm = { true }, receiverSave = { cancel.cancel() })
        assertTrue(receiverError?.stackTraceToString(), receiverError is PairingUncertain)
        assertTrue(initiatorError?.stackTraceToString(), initiatorError is PairingUncertain)
        assertFalse(cancel.confirmedEnrollment)
    }

    @Test fun receiverCancellationWhileFinalAcknowledgmentIsWithheldIsUncertain() {
        val cancel = PairingCancellation()
        val initiatorCancel = PairingCancellation()
        val savedByReceiver = CountDownLatch(1)
        val (receiverError, initiatorError) = exchange(receiverCancel = cancel, initiatorCancel = initiatorCancel,
            receiverConfirm = { true }, initiatorConfirm = { true }, receiverSave = { savedByReceiver.countDown() },
            initiatorSave = {
                assertEquals(0L, savedByReceiver.count)
                cancel.cancel() // The receiver's ACK has arrived, but the initiator cannot have sent its ACK yet.
                initiatorCancel.cancel()
            })
        assertTrue(receiverError?.stackTraceToString(), receiverError is PairingUncertain)
        assertTrue(initiatorError?.stackTraceToString(), initiatorError is PairingUncertain)
        assertFalse(cancel.confirmedEnrollment)
        assertFalse(initiatorCancel.confirmedEnrollment)
    }

    @Test fun failedInitiatorSaveAfterReceiverAcknowledgmentIsUncertainOnBothEnds() {
        val failure = IOException("fixture trust write failed")
        val (receiverError, initiatorError) = exchange(receiverConfirm = { true }, initiatorConfirm = { true },
            receiverSave = {}, initiatorSave = { throw failure })
        assertTrue(receiverError?.stackTraceToString(), receiverError is PairingUncertain)
        assertTrue(initiatorError?.stackTraceToString(), initiatorError is PairingUncertain)
        assertSame(failure, initiatorError?.cause)
    }

    private fun exchange(
        expected: String? = receiver.fingerprint.hex(), clientIdentity: DeviceIdentity = initiator,
        admit: (String) -> Boolean = { true }, receiverConfirm: (PairingChallenge) -> Boolean = { error("unexpected receiver prompt") },
        initiatorConfirm: (PairingChallenge) -> Boolean = { error("unexpected initiator prompt") },
        receiverSave: (PairingPeer) -> Unit = { error("unexpected receiver save") },
        initiatorSave: (PairingPeer) -> Unit = { error("unexpected initiator save") },
        receiverCancel: PairingCancellation = PairingCancellation(), initiatorCancel: PairingCancellation = PairingCancellation(),
    ): Pair<Throwable?, Throwable?> = ServerSocket(0, 1, InetAddress.getLoopbackAddress()).use { listener ->
        listener.soTimeout = 5_000
        Socket(listener.inetAddress, listener.localPort).use { client ->
            listener.accept().use { server ->
                client.soTimeout = 5_000
                server.soTimeout = 5_000
                val receive = FutureTask {
                    runCatching { PeerExchange.run(server, receiver, "Receiver", true, null, receiverCancel,
                        admit, receiverConfirm, receiverSave) }.exceptionOrNull()
                }
                Thread(receive, "test-peer-receiver").apply { isDaemon = true; start() }
                val request = runCatching {
                    PeerExchange.run(client, clientIdentity, "Initiator 🚀", false, expected, initiatorCancel,
                        { true }, initiatorConfirm, initiatorSave)
                }.exceptionOrNull()
                receive.get(7, SECONDS) to request
            }
        }
    }

    companion object {
        private lateinit var receiver: DeviceIdentity
        private lateinit var initiator: DeviceIdentity
        @JvmStatic @BeforeClass fun createIdentities() {
            receiver = fixture("receiver")
            initiator = fixture("initiator")
        }

        internal fun fixture(alias: String): DeviceIdentity {
            val secret = "fixture-pass".toCharArray()
            val store = KeyStore.getInstance("PKCS12")
            checkNotNull(PeerExchangeTest::class.java.getResourceAsStream("/peer-exchange/$alias.p12"))
                .use { store.load(it, secret) }
            // Only the platform key loader is substituted; production key selection and TLS run unchanged.
            return DeviceIdentity::class.java.getDeclaredConstructor(X509Certificate::class.java, PrivateKey::class.java)
                .apply { isAccessible = true }.newInstance(store.getCertificate(alias), store.getKey(alias, secret))
        }
    }
}
