package com.everyonesoftware.clover.service.pairing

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
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import org.junit.Assert.*
import org.junit.BeforeClass
import org.junit.Test

class PeerExchangeTest {
    @Test fun compatiblePeersExchangeRoutesOnlyAfterBothSaves() {
        val saved = CountDownLatch(2)
        val completed = CountDownLatch(2)
        val hint = InetAddress.getByName("100.64.1.7")
        val (receiverError, initiatorError) = exchange(
            receiverConfirm = { true }, initiatorConfirm = { true },
            receiverSave = { saved.countDown() }, initiatorSave = { saved.countDown() },
            receiverRoutes = { input, output, phase ->
                assertEquals(0L, saved.count)
                AutomaticRouteSetup.peer(input, output, phase, receiver = true, localHint = null, open = {
                    assertEquals(hint, it)
                    emptyList()
                }, probe = { _, _ -> error("Hint is not a route offer") }, checkControl = {})
                completed.countDown()
            },
            initiatorRoutes = { input, output, phase ->
                assertEquals(0L, saved.count)
                // Independent initiator wire fixture: send the hint first, and require receiver-first Ready.
                output.write("4864400107".unhex())
                output.flush()
                assertArrayEquals("48000000005200".unhex(), input.readNBytes(7))
                output.write("5200".unhex())
                output.flush()
                assertEquals(0x44, input.read())
                output.write(0x44)
                output.flush()
                phase.check()
                completed.countDown()
            })
        assertNull(receiverError?.stackTraceToString(), receiverError)
        assertNull(initiatorError?.stackTraceToString(), initiatorError)
        assertEquals(0L, completed.count)
    }

    @Test fun qrClaimSurvivesWrongPinAndWrongProofButCannotBeReplayedAcrossListeners() {
        fun invitation(pin: String = receiver.fingerprint.hex(), proof: String = "12".repeat(32)): PeerQr {
            val now = java.time.Instant.now().epochSecond
            return PeerQr.parse("clover-peer-qr-v1:$pin:${now + 120}:$proof:L@192.168.1.10@48553", now)
        }
        invitation().use { offered ->
            var claims = 0
            val oneUse = PeerQrClaim(offered, { true })
            val server = PeerQrAuthentication.Receive { oneUse.claim(it).also { accepted -> if (accepted) claims++ } }
            invitation(pin = "F".repeat(64)).use { wrong ->
                val errors = exchange(expected = wrong.pin, receiverQr = server, initiatorQr = PeerQrAuthentication.Scan(wrong))
                assertTrue(errors.first is IOException && errors.second is IOException)
            }
            invitation(proof = "34".repeat(32)).use { wrong ->
                val errors = exchange(receiverQr = server, initiatorQr = PeerQrAuthentication.Scan(wrong))
                assertTrue(errors.first is IOException && errors.second is IOException)
            }
            assertEquals(0, claims)
            val codes = mutableListOf<String>()
            val saves = CountDownLatch(2)
            val done = CountDownLatch(2)
            val errors = exchange(receiverQr = server, initiatorQr = PeerQrAuthentication.Scan(offered),
                receiverConfirm = { synchronized(codes) { codes.add(it.code) }; true },
                initiatorConfirm = { synchronized(codes) { codes.add(it.code) }; true },
                receiverSave = { assertEquals(emptyNetwork, it.networkId); saves.countDown() },
                initiatorSave = { assertEquals(emptyNetwork, it.networkId); saves.countDown() },
                receiverRoutes = { input, output, phase ->
                    val hint = InetAddress.getByName("192.168.1.10")
                    assertEquals(0L, saves.count)
                    assertNull(exchangePeerLanHint(input, output, hint))
                    AutomaticRouteSetup.peer(input, output, phase, true, null, { emptyList() }, { _, _ -> error("No probe") }, {})
                    done.countDown()
                }, initiatorRoutes = { input, output, _ ->
                    output.write("4C00000000".unhex())
                    output.flush()
                    assertArrayEquals("4CC0A8010A".unhex(), input.readNBytes(5))
                    output.write("4800000000".unhex()); output.flush()
                    assertArrayEquals("48000000005200".unhex(), input.readNBytes(7))
                    output.write("5200".unhex()); output.flush()
                    assertEquals(0x44, input.read())
                    output.write(0x44); output.flush()
                    done.countDown()
                })
            assertNull(errors.first?.stackTraceToString(), errors.first)
            assertNull(errors.second?.stackTraceToString(), errors.second)
            assertEquals(0L, done.count)
            assertEquals(2, codes.size)
            assertEquals(codes[0], codes[1])
            val replay = exchange(receiverQr = server, initiatorQr = PeerQrAuthentication.Scan(offered))
            assertTrue(replay.first is IOException && replay.second is IOException)
            assertEquals(1, claims)
        }
    }

    @Test fun qrNeverNegotiatesNearbyEnrollment() {
        val rejected = exchange(receiverQr = PeerQrAuthentication.Receive { error("Unexpected QR proof") })
        assertTrue(rejected.first is IOException && rejected.second is IOException)
    }

    @Test fun onlyOneRouteCallbackFallsBackInTheOriginalTlsHandshake() {
        for (receiverSupportsRoutes in listOf(true, false)) {
            val routes: PeerRouteExchange = { _, _, _ -> throw AssertionError("v1 has no post-save traffic") }
            val (receiverError, initiatorError) = exchange(
                receiverConfirm = { true }, initiatorConfirm = { true }, receiverSave = {}, initiatorSave = {},
                receiverRoutes = routes.takeIf { receiverSupportsRoutes }, initiatorRoutes = routes.takeUnless { receiverSupportsRoutes })
            assertNull(receiverError?.stackTraceToString(), receiverError)
            assertNull(initiatorError?.stackTraceToString(), initiatorError)
        }
    }

    @Test fun failedPostSavePhaseDoesNotTurnConfirmedTrustIntoPairingFailure() {
        val receiverCancel = PairingCancellation()
        val initiatorCancel = PairingCancellation()
        val (receiverError, initiatorError) = exchange(
            receiverConfirm = { true }, initiatorConfirm = { true }, receiverSave = {}, initiatorSave = {},
            receiverCancel = receiverCancel, initiatorCancel = initiatorCancel,
            receiverRoutes = { _, _, _ -> throw IOException("Fixture rejects the route phase") },
            initiatorRoutes = { input, _, _ -> assertEquals(-1, input.read()) })
        assertNull(receiverError?.stackTraceToString(), receiverError)
        assertNull(initiatorError?.stackTraceToString(), initiatorError)
        assertTrue(receiverCancel.confirmedEnrollment && initiatorCancel.confirmedEnrollment)
    }

    @Test fun roleFreeResponderUsesOnlyThePeerCheckAlpnAndReservedFrame() {
        val responder = TrustedConnection.Responder(receiver.keyManager(serveChecks = true), receiver.certificate,
            PairingPeer("Initiator", initiator.fingerprint.hex(), emptyNetwork))
        ServerSocket(0, 1, InetAddress.getLoopbackAddress()).use { listener ->
            listener.soTimeout = 3_000
            val response = FutureTask { listener.accept().use { responder.respond(it, recheck = { answer -> answer() }) } }
            Thread(response).apply { isDaemon = true; start() }
            val client = SSLContext.getInstance("TLS").apply {
                init(arrayOf(initiator.keyManager()), arrayOf(PairingCandidate(receiver.fingerprint)), null)
            }
            (client.socketFactory.createSocket(listener.inetAddress, listener.localPort) as SSLSocket).use { tls ->
                tls.soTimeout = 3_000
                tls.sslParameters = tls.sslParameters.apply { applicationProtocols = arrayOf("storage-peer-connection/1") }
                tls.startHandshake()
                assertEquals("storage-peer-connection/1", tls.applicationProtocol)
                val frame = ByteArray(17).also { it[0] = 1 }
                tls.outputStream.write(frame)
                tls.outputStream.flush()
                assertArrayEquals(frame, tls.inputStream.readNBytes(17))
                assertEquals(-1, tls.inputStream.read())
            }
            response.get(4, SECONDS)
        }
    }

    @Test fun reciprocalReadyAndDoneVerifyRoutesOverSeparatePinnedTlsSockets() {
        val loopback = InetAddress.getLoopbackAddress()
        val receiverRoute = SavedConnection(PairingMode.LAN, "192.168.20.7", 48555)
        val initiatorRoute = SavedConnection(PairingMode.LAN, "192.168.20.8", 48555)
        class CheckEndpoint(override val route: SavedConnection, local: DeviceIdentity, remote: PairingPeer) : AutomaticRouteEndpoint {
            private val listener = ServerSocket(0, 1, loopback).apply { soTimeout = 4_000 }
            private val port = listener.localPort
            private val responder = TrustedConnection.Responder(local.keyManager(serveChecks = true), local.certificate, remote)
            private val response = FutureTask { listener.accept().use { responder.respond(it, recheck = { answer -> answer() }) } }
            init { Thread(response).apply { isDaemon = true; start() } }
            fun verify(identity: DeviceIdentity, pin: PairingPeer, child: PairingCancellation) {
                // Only the fixture bridges the on-wire LAN literal to a loopback test socket.
                Socket(loopback, port).use { socket ->
                    val verification = ConnectionVerification()
                    child.run(socket, 2_500, verification::interrupted) {
                        TrustedConnection.authenticate(socket, identity.keyManager(), identity.certificate, pin, child, verification)
                    }
                }
            }
            fun finished() { response.get(4, SECONDS); assertTrue(listener.isClosed) }
            override fun close() { listener.close() }
        }
        fun peer(id: DeviceIdentity) = PairingPeer("Fixture", id.fingerprint.hex(), emptyNetwork)
        CheckEndpoint(receiverRoute, receiver, peer(initiator)).use { receive ->
            CheckEndpoint(initiatorRoute, initiator, peer(receiver)).use { request ->
                val (receiverError, initiatorError) = exchange(
                    receiverConfirm = { true }, initiatorConfirm = { true }, receiverSave = {}, initiatorSave = {},
                    receiverRoutes = { input, output, phase ->
                        val result = AutomaticRouteSetup.peer(input, output, phase, receiver = true, localHint = null,
                            open = { listOf(receive) }, probe = { route, cancel ->
                                assertEquals(initiatorRoute, route)
                                request.verify(receiver, peer(initiator), cancel)
                            }, checkControl = {})
                        assertEquals(listOf(initiatorRoute), result.verified)
                    }, initiatorRoutes = { input, output, phase ->
                        val result = AutomaticRouteSetup.peer(input, output, phase, receiver = false, localHint = null,
                            open = { listOf(request) }, probe = { route, cancel ->
                                assertEquals(receiverRoute, route)
                                receive.verify(initiator, peer(receiver), cancel)
                            }, checkControl = {})
                        assertEquals(listOf(receiverRoute), result.verified)
                    })
                assertNull(receiverError?.stackTraceToString(), receiverError)
                assertNull(initiatorError?.stackTraceToString(), initiatorError)
                receive.finished()
                request.finished()
            }
        }
    }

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
        receiverRoutes: PeerRouteExchange? = null, initiatorRoutes: PeerRouteExchange? = null,
        receiverQr: PeerQrAuthentication? = null, initiatorQr: PeerQrAuthentication? = null,
    ): Pair<Throwable?, Throwable?> = ServerSocket(0, 1, InetAddress.getLoopbackAddress()).use { listener ->
        listener.soTimeout = 5_000
        Socket(listener.inetAddress, listener.localPort).use { client ->
            listener.accept().use { server ->
                client.soTimeout = 5_000
                server.soTimeout = 5_000
                val receive = FutureTask {
                    runCatching { PeerExchange.run(server, receiver, "Receiver", true, null, receiverCancel,
                        admit, receiverConfirm, receiverSave, receiverRoutes, receiverQr) }.exceptionOrNull()
                }
                Thread(receive, "test-peer-receiver").apply { isDaemon = true; start() }
                val request = runCatching {
                    PeerExchange.run(client, clientIdentity, "Initiator 🚀", false, expected, initiatorCancel,
                        { true }, initiatorConfirm, initiatorSave, initiatorRoutes, initiatorQr)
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
