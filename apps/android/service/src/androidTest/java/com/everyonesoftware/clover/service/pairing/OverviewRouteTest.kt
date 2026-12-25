package com.everyonesoftware.clover.service.pairing

import android.content.Context
import android.content.ContextWrapper
import android.net.ConnectivityManager
import android.os.ParcelFileDescriptor
import android.system.Os
import android.system.OsConstants
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import com.everyonesoftware.clover.service.DescriptorIo
import java.io.File
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.security.KeyStore
import java.security.cert.X509Certificate
import java.util.UUID
import java.util.concurrent.CompletableFuture
import java.util.concurrent.FutureTask
import java.util.concurrent.TimeUnit
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.X509KeyManager
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class OverviewRouteTest {
    @Test fun independentlyDiscoveredSavedAlternateRequiresV2AfterPreferredIdentityRejection() = withFixture { context ->
        val (_, scope) = onLinkGateway(context)
        val preferred = SavedConnection(PairingMode.LAN, "192.168.30.2", DeviceOverview.PORT)
        val legacy = preferred.copy(host = "192.168.30.3")
        val alternate = preferred.copy(host = "192.168.30.4")
        val undetected = preferred.copy(host = "192.168.30.5")
        val saved = listOf(preferred, legacy, alternate, undetected)
        val attempts = mutableListOf<SavedConnection>()
        val reports = mutableListOf<OverviewRecoveryReport>()
        recoverOverview(saved, PairingCancellation(), discover = { error("No discovery in rejected saved exchange") },
            probe = { route, _, _, _ -> attempts += route; throw ConnectionRejected() }, report = reports::add)
        assertEquals(listOf(preferred), attempts)
        assertNull(reports.last().used)
        attempts.clear()
        val snapshot = OverviewReply.Snapshot(DeviceHardware(model = "Recovered"))
        recoverOverview(saved, PairingCancellation(), discoveryOnly = true,
            discover = { listOf(legacy, alternate).map { LanRecovery.Candidate(it, scope) } },
            probe = { route, candidate, exact, _ ->
                attempts += route
                assertEquals(scope, exact)
                assertTrue(candidate)
                TrustedConnection.OverviewExchange(snapshot, emptyList(), recovery = route == alternate)
            }, report = reports::add)
        assertEquals(listOf(legacy, alternate), attempts)
        assertEquals(alternate, reports.last().used)
        assertEquals(snapshot, reports.last().reply)
        assertEquals(OverviewRouteHealth.REJECTED, reports.last().evidence.single { it.route == legacy }.health)
        assertEquals(OverviewRouteHealth.NEVER_VERIFIED, reports.last().evidence.single { it.route == undetected }.health)
    }

    @Test fun healthCompletesOnConscryptWithTheProtectedAndroidIdentityInBothRoles() {
        val identity = DeviceIdentity.load(createIfMissing = true)
        val password = "fixture-pass".toCharArray()
        val container = KeyStore.getInstance("PKCS12").apply {
            InstrumentationRegistry.getInstrumentation().context.assets.open("peer-exchange/receiver.p12").use { load(it, password) }
        }
        val fixture = container.getCertificate(container.aliases().nextElement()) as X509Certificate
        val fixtureKey = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm()).run {
            init(container, password)
            keyManagers.single() as X509KeyManager
        }
        val loopback = InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))
        for (androidServes in listOf(true, false)) {
            val serveCert = if (androidServes) identity.certificate else fixture
            val serveKey = if (androidServes) identity.keyManager(serveChecks = true) else fixtureKey
            val clientCert = if (androidServes) fixture else identity.certificate
            val clientKey = if (androidServes) fixtureKey else identity.keyManager()
            val caller = PairingPeer("Fixture caller", sha256(clientCert.encoded).hex(), emptyNetwork)
            val respondent = PairingPeer("Fixture server", sha256(serveCert.encoded).hex(), emptyNetwork)
            val receipt = CompletableFuture<PairingPeer>()
            ServerSocket(0, 1, loopback).use { server ->
                server.soTimeout = 4_000
                val serving = FutureTask {
                    server.accept().use { raw ->
                        TrustedConnection.serveOverview(raw, serveKey, serveCert, PairingCancellation(),
                            peerForPin = { caller.takeIf { peer -> peer.fingerprint == it } },
                            collect = { error("A health exchange must not read inventory") },
                            offers = { error("A health exchange must not read offers") }, receipt = { receipt.complete(it) }) { _, answer -> answer() }
                    }
                }
                Thread(serving).apply { isDaemon = true; start() }
                try {
                    Socket(loopback, server.localPort).use { raw ->
                        raw.soTimeout = 4_000
                        val elapsed = TrustedConnection.health(raw, clientKey, clientCert, respondent,
                            PairingCancellation(), ConnectionVerification()) {}
                        assertTrue("Authenticated health returned a monotonic round trip: $elapsed", elapsed in 0..3_000_000_000L)
                    }
                    assertEquals(caller, receipt.get(4, TimeUnit.SECONDS))
                } finally {
                    serving.get(6, TimeUnit.SECONDS)
                }
            }
        }
        if (InstrumentationRegistry.getArguments().getString("exerciseScopedSavedPing") == "true") {
            scopedSavedPing(identity, fixture)
        }
        if (InstrumentationRegistry.getArguments().getString("exerciseScopedIpEditing") == "true") {
            scopedIpEditing(identity, fixture)
        }
    }

    private fun scopedIpEditing(identity: DeviceIdentity, fixture: X509Certificate) = withFixture { context ->
        val peer = PairingPeer("Manual IP fixture", sha256(fixture.encoded).hex(), emptyNetwork)
        val other = PairingPeer("Other synthetic peer", "AB".repeat(32), emptyNetwork)
        val trust = PeerTrust(context)
        val enrollment = trust.save(identity.fingerprint, peer, null)
        val otherEnrollment = trust.save(identity.fingerprint, other, null)
        val store = ConnectionStore(context)
        val target = "10.0.2.2"
        val old = SavedConnection(PairingMode.LAN, "10.0.2.3", AutomaticRouteSetup.PORT)
        val connectivity = context.getSystemService(ConnectivityManager::class.java)
        assertNotNull(AutomaticLanPath(connectivity, LanRouteExclusions(connectivity)).select(checkNotNull(overviewIpAddress(target))))
        val pin = File(context.cacheDir, "ip-edit-fixture-pin")
        val ready = File(context.cacheDir, "ip-edit-fixture-ready")
        val held = File(context.cacheDir, "ip-edit-fixture-held")
        val scope = ForegroundOverview()
        val pairing = AndroidPairing(context)
        fun await(file: File) {
            val deadline = android.os.SystemClock.elapsedRealtime() + 15_000
            while (!file.exists() && android.os.SystemClock.elapsedRealtime() < deadline) Thread.sleep(50)
            assertTrue("Host fixture did not reach ${file.name}", file.exists())
        }
        try {
            pin.writeText(identity.fingerprint.hex())
            await(ready)
            assertTrue(pairing.peerIps(peer).rows.isEmpty())
            assertEquals(PeerIpProblem.OFF_LINK, assertThrows(PeerIpEditError::class.java) {
                pairing.changePeerIp(enrollment, null, "192.168.212.177", scope, PairingCancellation())
            }.problem)
            val added = pairing.changePeerIp(enrollment, null, target, scope, PairingCancellation())
            assertEquals(listOf(PeerIpRow(target, true)), added.rows)
            assertEquals(added, AndroidPairing(context).peerIps(peer))
            assertEquals(PeerIpProblem.DUPLICATE, assertThrows(PeerIpEditError::class.java) {
                pairing.changePeerIp(enrollment, null, target, scope, PairingCancellation())
            }.problem)
            store.savePeer(otherEnrollment, PairingCancellation(), listOf(old)) {}
            assertEquals(PeerIpProblem.REJECTED, assertThrows(PeerIpEditError::class.java) {
                pairing.changePeerIp(otherEnrollment, old.host, target, scope, PairingCancellation())
            }.problem)
            assertEquals(listOf(PeerIpRow(old.host, false)), pairing.peerIps(other).rows)
            pairing.changePeerIp(enrollment, target, null, scope, PairingCancellation())
            store.savePeer(enrollment, PairingCancellation(), listOf(old)) {}
            assertEquals(added, pairing.changePeerIp(enrollment, old.host, target, scope, PairingCancellation()))
            assertFalse(store.overviewRouteAllowed(enrollment, old.host))
            val cancellation = PairingCancellation()
            val pending = FutureTask { pairing.changePeerIp(enrollment, target, target, scope, cancellation) }
            Thread(pending).apply { isDaemon = true; start() }
            try {
                await(held)
                cancellation.cancel()
                val failed = assertThrows(java.util.concurrent.ExecutionException::class.java) { pending.get(5, TimeUnit.SECONDS) }
                assertTrue(failed.cause is java.util.concurrent.CancellationException)
                assertEquals(added, AndroidPairing(context).peerIps(peer))
            } finally { cancellation.cancel() }
            val removed = pairing.changePeerIp(enrollment, target, null, scope, PairingCancellation())
            assertTrue(removed.rows.isEmpty())
            assertFalse(store.overviewRouteAllowed(enrollment, target))
            assertEquals(added, pairing.changePeerIp(enrollment, null, target, scope, PairingCancellation()))
        } finally { scope.retire()(); pin.delete(); ready.delete(); held.delete() }
    }

    private fun scopedSavedPing(identity: DeviceIdentity, fixture: X509Certificate) = withFixture { context ->
        val peer = PairingPeer("Saved LAN fixture", sha256(fixture.encoded).hex(), emptyNetwork)
        val trust = PeerTrust(context)
        val enrollment = trust.save(identity.fingerprint, peer, null)
        val store = ConnectionStore(context)
        val route = SavedConnection(PairingMode.LAN, "10.0.2.2", AutomaticRouteSetup.PORT)
        val alternate = route.copy(host = "10.0.2.3")
        val connectivity = context.getSystemService(ConnectivityManager::class.java)
        val lan = AutomaticLanPath(connectivity, LanRouteExclusions(connectivity))
        assertNotNull("The emulator needs an exact on-link path to its host fixture", lan.select(checkNotNull(route.target().address)))
        store.savePeer(enrollment, PairingCancellation(), listOf(route)) {}
        val pin = File(context.cacheDir, "ping-fixture-client-pin")
        val ready = File(context.cacheDir, "ping-fixture-ready")
        val scope = ForegroundOverview()
        try {
            pin.writeText(identity.fingerprint.hex())
            val deadline = android.os.SystemClock.elapsedRealtime() + 15_000
            while (!ready.exists() && android.os.SystemClock.elapsedRealtime() < deadline) Thread.sleep(50)
            assertTrue("The authorized host fixture did not start", ready.exists())
            val results = mutableListOf<PingProgress>()
            AndroidPairing(context).ping(peer, scope, PairingCancellation()) { update ->
                results.add(update)
                // Replacing the route after two authenticated readings and one timeout must
                // end the run before there is any attempt on the new saved route.
                if (update.status == PingStatus.RUNNING && update.samples.size == 3) {
                    store.savePeer(enrollment, PairingCancellation(), listOf(alternate)) {}
                }
            }
            val end = results.last()
            assertEquals(PingStatus.ROUTE_RETIRED, end.status)
            assertEquals(3, end.samples.size)
            assertNotNull(end.samples[0])
            assertNull(end.samples[1])
            assertNotNull(end.samples[2])
            assertEquals(33, end.unansweredPercent)
            assertEquals(listOf(alternate), ConnectionStore(context).readPeer(enrollment))
            assertTrue(ConnectionStore(context).readRecovery(enrollment).isEmpty())

            store.savePeer(enrollment, PairingCancellation(), listOf(route)) {}
            results.clear()
            AndroidPairing(context).ping(peer, scope, PairingCancellation()) { update ->
                results.add(update)
                if (update.status == PingStatus.RUNNING && update.samples.size == 1) {
                    trust.remove({ identity.fingerprint }, peer.fingerprint)
                    val replacement = trust.save(identity.fingerprint, peer, null)
                    assertNotEquals(enrollment.generation, replacement.generation)
                    store.savePeer(replacement, PairingCancellation(), listOf(route)) {}
                }
            }
            val received = results.first().samples.single()
            assertNotNull(received)
            assertEquals(PingProgress(listOf(received), PingStatus.ROUTE_RETIRED), results.last())

            results.clear()
            AndroidPairing(context).ping(peer, scope, PairingCancellation(), results::add)
            assertEquals(listOf(PingProgress(emptyList(), PingStatus.INCOMPLETE)), results)
        } finally {
            scope.retire()()
            pin.delete()
            ready.delete()
        }
    }

    @Test fun enrolledPeerNeedsNoReverseRouteButMustBeOnTheExactLiveLan() = withFixture { context ->
        val pin = DeviceIdentity.load(createIfMissing = true).fingerprint
        val peer = PairingPeer("Route-less peer", "AB".repeat(32), emptyNetwork)
        PeerTrust(context).save(pin, peer, null)
        val pairing = AndroidPairing(context)
        assertTrue(pairing.routes(peer).isEmpty())
        val (remote, scope) = onLinkGateway(context)
        val session = ForegroundOverview()
        var checked = false
        var closed = false
        try {
            val updates = mutableListOf<PingProgress>()
            pairing.ping(peer, session, PairingCancellation(), updates::add)
            assertEquals(listOf(PingProgress(emptyList(), PingStatus.NO_ROUTE)), updates)
            pairing.serveOverviews(session, open = { mode, local, device, admits, live, _ ->
                if (mode != PairingMode.LAN || local != scope.local || device != scope.device) null else {
                    assertFalse(local.isAnyLocalAddress)
                    assertTrue(live())
                    assertTrue(admits(remote))
                    assertFalse(admits(local))
                    assertFalse(admits(InetAddress.getByAddress(byteArrayOf(8, 8, 8, 8))))
                    assertFalse(admits(InetAddress.getByAddress(byteArrayOf(100, 64, 0, 1))))
                    val retire = session.retire()
                    assertFalse(live())
                    assertFalse(admits(remote))
                    retire()
                    checked = true
                    OverviewListener(CompletableFuture()) { closed = true }
                }
            }) { error("Admission does not collect hardware") }
            assertTrue("Expected the route-less enrollment to open an exact LAN listener", checked)
            assertTrue(closed)
            assertTrue(pairing.routes(peer).isEmpty())
        } finally {
            session.retire()()
        }
    }

    @Test fun rejectedKernelIngressDoesNotFallBackToUnscopedListening() = withFixture { context ->
        val pin = DeviceIdentity.load(createIfMissing = true).fingerprint
        val peer = PairingPeer("Peer", "AB".repeat(32), emptyNetwork)
        PeerTrust(context).save(pin, peer, null)
        val (_, scope) = onLinkGateway(context)
        val session = ForegroundOverview(maintainRoutes = true)
        var attempted = false
        var expectedErrno = 0
        try {
            AndroidPairing(context).serveOverviews(session, open = { mode, local, device, admits, live, respond ->
                if (mode != PairingMode.LAN || local != scope.local || device != scope.device) null else {
                    attempted = true
                    val useActualDevice = InstrumentationRegistry.getArguments().getString("requireOverviewIngressDenied") == "true"
                    val ingress = if (useActualDevice) device else "clover-missing"
                    val fd = Os.socket(OsConstants.AF_INET, OsConstants.SOCK_STREAM, OsConstants.IPPROTO_TCP)
                    try {
                        ParcelFileDescriptor.dup(fd).use {
                            val errno = DescriptorIo.bindIngressInterface(it.fd, ingress)
                            assertTrue("Expected native interface bind/readback to reject ingress", errno != 0)
                            expectedErrno = errno
                            if (useActualDevice) {
                                InstrumentationRegistry.getInstrumentation().addResults(android.os.Bundle().apply {
                                    putInt("overviewIngressBindErrno", errno)
                                })
                            }
                        }
                    } finally { Os.close(fd) }
                    val listener = ScopedRouteListener.openOverview(mode, local, ingress, admits, live, respond, logStartup = true)
                    listener?.close()
                    assertNull("Kernel ingress rejection must not leave an unscoped listener", listener)
                    listener
                }
            }) { error("A rejected listener cannot collect hardware") }
            assertTrue(attempted)
            assertTrue("A denied listener must not generate an endpoint offer", session.ownedOffers().isEmpty())
            val log = InstrumentationRegistry.getInstrumentation().uiAutomation.executeShellCommand(
                "logcat -d --pid=${android.os.Process.myPid()} -v raw -s CloverOverview:I")
            val lines = ParcelFileDescriptor.AutoCloseInputStream(log).bufferedReader().use { it.readLines() }
            assertTrue("Startup should report the eligible LAN binding count", lines.any { it.matches(Regex("port=48556 eligible=[1-9][0-9]*")) })
            assertTrue("Startup should report the failed SO_BINDTODEVICE set and its numeric errno",
                "port=48556 failed stage=ingress_scope reason=setsockopt errno=$expectedErrno" in lines)
        } finally { session.retire()() }
    }

    @Test fun invalidIngressInputIsReportedOnlyForBackgroundStartup() {
        fun open(logStartup: Boolean) = ScopedRouteListener.openOverview(PairingMode.LAN,
            InetAddress.getByName("127.0.0.1"), "", { true }, { true },
            { _, _ -> error("Invalid ingress cannot serve a request") }, logStartup)
        fun failures(): List<String> {
            val log = InstrumentationRegistry.getInstrumentation().uiAutomation.executeShellCommand(
                "logcat -d --pid=${android.os.Process.myPid()} -v raw -s CloverOverview:I")
            return ParcelFileDescriptor.AutoCloseInputStream(log).bufferedReader().use { reader ->
                reader.readLines().filter { it.startsWith("port=48556 failed stage=ingress_scope ") }
            }
        }
        val before = failures()
        val quiet = open(logStartup = false)
        quiet?.close()
        assertNull(quiet)
        assertEquals(before, failures())
        val background = open(logStartup = true)
        background?.close()
        assertNull(background)
        assertEquals(before + "port=48556 failed stage=ingress_scope reason=invalid_input errno=${OsConstants.EINVAL}", failures())
    }

    @Test fun recoveredRoutesAreDurableDirectionalAndRetiredWritesLeavePriorRoutesIntact() = withFixture { context ->
        val identify = { DeviceIdentity.load(createIfMissing = true).fingerprint }
        val trust = PeerTrust(context)
        val peer = PairingPeer("Fixture A", "AB".repeat(32), emptyNetwork)
        val other = PairingPeer("Fixture B", "AC".repeat(32), emptyNetwork)
        val enrollment = trust.save(identify(), peer, null)
        val otherEnrollment = trust.save(identify(), other, null)
        val store = ConnectionStore(context)
        val first = SavedConnection(PairingMode.LAN, "192.168.40.2", DeviceOverview.PORT)
        val second = first.copy(host = "192.168.40.3")
        val third = first.copy(host = "192.168.40.5")
        fun save(session: ForegroundOverview, route: SavedConnection) = trust.withCurrent(enrollment, identify) {
            store.recover(enrollment, route, PairingCancellation(), session::publish)
        }
        val surface = ForegroundOverview()
        try {
            save(surface, first)
            save(surface, third)
            save(surface, second)
            val reopened = ConnectionStore(context)
            assertEquals(listOf(second, third, first), reopened.readRecovery(enrollment))
            assertTrue(reopened.readRecovery(otherEnrollment).isEmpty())
            // Rechecking a learned fallback must re-read the published routes at the final gate
            // without discarding the staged promotion.
            trust.withCurrent(enrollment, identify) {
                reopened.recover(enrollment, first, PairingCancellation()) { commit ->
                    surface.publish {
                        assertEquals(listOf(second, third, first), reopened.readRecovery(enrollment))
                        commit()
                    }
                }
            }
            assertEquals(listOf(first, second, third), ConnectionStore(context).readRecovery(enrollment))
            surface.retire()()
            assertThrows(ConnectionRejected::class.java) { save(surface, first.copy(host = "192.168.40.4")) }
            assertEquals(listOf(first, second, third), ConnectionStore(context).readRecovery(enrollment))
            val bootstrap = first.copy(port = AutomaticRouteSetup.PORT)
            store.savePeer(enrollment, PairingCancellation(), listOf(bootstrap)) {}
            store.savePeer(otherEnrollment, PairingCancellation(), listOf(bootstrap)) {}
            val pairing = AndroidPairing(context)
            assertEquals(listOf(first.host, second.host, third.host), pairing.peerIps(peer).rows.map { it.host })
            val active = ForegroundOverview()
            val edited = first.copy(host = "192.168.40.100")
            try {
                for (invalid in listOf("192.168.40.010", "example.test", "192.168.40.100:48556", "127.0.0.1", "100.64.0.1")) {
                    assertEquals(PeerIpProblem.INVALID, assertThrows(PeerIpEditError::class.java) {
                        pairing.changePeerIp(enrollment, first.host, invalid, active, PairingCancellation())
                    }.problem)
                }
                assertEquals(PeerIpProblem.DUPLICATE, assertThrows(PeerIpEditError::class.java) {
                    pairing.changePeerIp(enrollment, first.host, second.host, active, PairingCancellation())
                }.problem)
                assertThrows(java.io.IOException::class.java) {
                    store.changeOverviewIp(enrollment, first.host, edited.host, PairingCancellation()) {
                        throw java.io.IOException("Refuse publication after staging")
                    }
                }
                val cancelled = PairingCancellation()
                assertThrows(java.util.concurrent.CancellationException::class.java) {
                    store.changeOverviewIp(enrollment, first.host, edited.host, cancelled) { commit ->
                        cancelled.cancel()
                        commit()
                    }
                }
                assertEquals(listOf(first, second, third), ConnectionStore(context).readOverviewRoutes(enrollment))
                val removed = pairing.changePeerIp(enrollment, first.host, null, active, PairingCancellation())
                assertEquals(listOf(second.host, third.host), removed.rows.map { it.host })
                assertEquals("Aggregate route consumers must not see a suppressed bootstrap address",
                    listOf(second, third), pairing.routes(peer))
                assertEquals(removed, ConnectionStore(context).readOverviewIps(enrollment))
                assertEquals(listOf(bootstrap), store.readPeer(enrollment))
                assertEquals(listOf(first, second, third), store.readRecovery(enrollment))
                assertEquals(listOf(PeerIpRow(first.host, false)), pairing.peerIps(other).rows)
                assertThrows(ConnectionRejected::class.java) { save(active, first) }
                val late = first.copy(host = "192.168.40.4")
                store.savePeer(enrollment, PairingCancellation(), listOf(late.copy(port = AutomaticRouteSetup.PORT))) {}
                // A test-only reentrant gate places removal after recovery staged, before rename.
                assertThrows(ConnectionRejected::class.java) {
                    store.recover(enrollment, late, PairingCancellation()) { commit ->
                        store.changeOverviewIp(enrollment, late.host, null, PairingCancellation()) { it() }
                        commit()
                    }
                }
                assertFalse(store.readRecovery(enrollment).contains(late))
                // Only a verified manual write, represented by the final store call here, clears a tombstone.
                val restored = store.changeOverviewIp(enrollment, null, first.host, PairingCancellation()) { it() }
                assertEquals(PeerIpRow(first.host, true), restored.rows.first())
                assertEquals(restored, ConnectionStore(context).readOverviewIps(enrollment))
            } finally { active.retire()() }
            // Leave the old route bytes on disk intentionally and enrol the same leaf again.
            trust.remove(identify, peer.fingerprint)
            val renewed = trust.save(identify(), peer, null)
            assertNotEquals(enrollment.generation, renewed.generation)
            assertTrue(ConnectionStore(context).readRecovery(renewed).isEmpty())
            assertTrue(ConnectionStore(context).readOverviewIps(renewed).rows.isEmpty())
            val resumed = ForegroundOverview()
            try {
                assertThrows(java.io.IOException::class.java) { save(resumed, first) }
                assertThrows(PeerIpEditError::class.java) {
                    pairing.changePeerIp(enrollment, first.host, null, resumed, PairingCancellation())
                }
                assertTrue(ConnectionStore(context).readRecovery(renewed).isEmpty())
            } finally { resumed.retire()() }
        } finally { surface.retire()() }
    }

    @Test fun backgroundScopeRetriesAnUnavailablePeerWithoutUiOrNetworkEventAndCancelsOnRetirement() = withFixture { context ->
        val pin = DeviceIdentity.load(createIfMissing = true).fingerprint
        val peer = PairingPeer("Enrolled", "AB".repeat(32), emptyNetwork)
        val enrollment = PeerTrust(context).save(pin, peer, null)
        val pairing = AndroidPairing(context)
        val surface = ForegroundOverview(maintainRoutes = true)
        val first = CompletableFuture<PairingEnrollment>()
        val retry = CompletableFuture<PairingCancellation>()
        val stopped = CompletableFuture<Unit>()
        try {
            pairing.serveOverviews(surface, open = { _, _, _, _, _, _ -> null }, recover = { enrolled, cancel ->
                if (first.complete(enrolled)) throw ConnectionUnavailable()
                if (enrolled == enrollment && retry.complete(cancel)) {
                    try { cancel.await(CompletableFuture<Unit>()) }
                    catch (_: java.util.concurrent.CancellationException) { stopped.complete(Unit) }
                }
            }) { error("No inbound request") }
            val seconds = java.util.concurrent.TimeUnit.SECONDS
            assertEquals(enrollment, first.get(3, seconds))
            val next = try { retry.get(6, seconds) } catch (_: java.util.concurrent.TimeoutException) {
                throw AssertionError("The running service scope did not retry after remote unavailability")
            }
            surface.retire()()
            stopped.get(3, seconds)
            assertThrows(java.util.concurrent.CancellationException::class.java) { next.check() }
            val rebound = ForegroundOverview(maintainRoutes = true)
            val entered = CompletableFuture<PairingEnrollment>()
            try {
                pairing.serveOverviews(rebound, open = { _, _, _, _, _, _ -> null },
                    recover = { enrolled, _ -> entered.complete(enrolled) }) { error("No inbound request") }
                assertEquals(enrollment, entered.get(3, seconds))
            } finally { rebound.retire()() }
        } finally { surface.retire()() }
    }

    @Test fun wildcardRecoveryIgnoresADifferentDestinationOnTheSameInterface() {
        val local = InetAddress.getByName("127.0.0.1")
        val other = InetAddress.getByName("127.0.0.2")
        java.net.DatagramSocket(0).use { receiver ->
            receiver.soTimeout = 1000
            ParcelFileDescriptor.fromDatagramSocket(receiver).use { enableRecoveryPacketInfo(it.fd) }
            val loopback = Os.if_nametoindex("lo")
            assertTrue(loopback > 0)
            java.net.DatagramSocket(0, local).use { sender ->
                val query = RecoveryPackets.query().encode()
                fun send(destination: InetAddress) = sender.send(java.net.DatagramPacket(query, query.size, destination, receiver.localPort))
                send(other)
                assertNull(receiveRecoveryDatagram(receiver, ByteArray(query.size + 1), loopback, local))
                send(local)
                assertNull(receiveRecoveryDatagram(receiver, ByteArray(query.size + 1), loopback + 1, local))
                send(local)
                val admitted = requireNotNull(receiveRecoveryDatagram(receiver, ByteArray(query.size + 1), loopback, local))
                assertEquals(local, admitted.address)
                assertEquals(sender.localPort, admitted.port)
                assertArrayEquals(query, admitted.data.copyOf(admitted.length))
            }
        }
    }

    @Test fun disjointRecoveryCohortsShareTheRateLimitButNotTheirCoverage() = withFixture { context ->
        val cm = context.getSystemService(ConnectivityManager::class.java)
        val vpn = LanRouteExclusions(cm)
        val lan = AutomaticLanPath(cm, vpn)
        val (remote, scope) = onLinkGateway(context)
        val binding = lan.bindings().single { it.matches(scope) }
        val background = "AB".repeat(32)
        val paired = "AC".repeat(32)
        val foreground = "AD".repeat(32)
        val session = ForegroundOverview()
        val starts = mutableListOf<Long>()
        val scanner = LanRecovery(session, lan, vpn, "AE".repeat(32), allowedNetwork = { true },
            collectHints = { _, _, batch ->
                starts.add(android.os.SystemClock.elapsedRealtime())
                val query = RecoveryPackets.query()
                // All three reply to each nonce, even when the scan covers only one of them.
                val request = query.encode()
                for (reply in listOf(RecoveryPackets.answer(request, background),
                    RecoveryPackets.pairedAnswer(request, paired), RecoveryPackets.answer(request, foreground))) {
                    batch.accept(requireNotNull(reply), query) { LanRecovery.Endpoint(remote, binding) }
                }
            }) { it in setOf(background, paired, foreground) }
        try {
            fun find(pin: String, pairedHints: Boolean = false, scan: Boolean = true) =
                scanner.find(pin, emptyList(), PairingCancellation(), pairedHints) { scan }.map { it.route.port }
            assertEquals(listOf(DeviceOverview.PORT), find(background))
            assertEquals("A different cohort must get its own scan", listOf(PairedLanProtocol.PORT), find(paired, true))
            assertEquals("A different scan must not overwrite fresh hints", listOf(DeviceOverview.PORT), find(background, scan = false))
            assertEquals("An on-demand peer must not inherit another peer's miss", listOf(DeviceOverview.PORT), find(foreground))
            assertEquals(3, starts.size)
            assertTrue(starts.zipWithNext().all { (first, second) -> second - first >= 1490 })
        } finally {
            session.retire()()
            scanner.close()
        }
    }

    @Test fun latchedNetworkLossAfterStagingDoesNotPublishEvenIfScopeLooksCurrentAgain() = withFixture { context ->
        val pin = DeviceIdentity.load(createIfMissing = true).fingerprint
        val enrollment = PeerTrust(context).save(pin, PairingPeer("Peer", "AB".repeat(32), emptyNetwork), null)
        val old = SavedConnection(PairingMode.LAN, "192.168.40.2", DeviceOverview.PORT)
        val lost = old.copy(host = "192.168.40.3")
        val store = ConnectionStore(context)
        store.recover(enrollment, old, PairingCancellation()) { it() }
        val attempt = PairingCancellation()
        assertThrows(ConnectionRejected::class.java) {
            store.recover(enrollment, lost, attempt) { commit ->
                assertTrue(context.noBackupFilesDir.listFiles().orEmpty().any { it.name.endsWith(".stage") })
                // The ordinary irrevocable write flag must not hide an observed scope loss.
                attempt.networkLost(ConnectionRejected())
                commit()
            }
        }
        assertEquals(listOf(old), ConnectionStore(context).readRecovery(enrollment))
        assertFalse(context.noBackupFilesDir.listFiles().orEmpty().any { it.name.endsWith(".stage") })
    }

    @Test fun savedLanHostnameUsesOnlyScopedOverviewDns() = withFixture { context ->
        val pairing = AndroidPairing(context)
        val route = SavedConnection(PairingMode.LAN, "peer.example.test", 48553)
        val target = requireNotNull(pairing.overviewTarget(route))
        assertEquals(route.host, target.host)
        assertEquals(DeviceOverview.PORT, target.port)
        assertNull(target.address)
        val (remote, scope) = onLinkGateway(context)
        val result = pairing.resolveOverviewLan(target, PairingCancellation()) { network, host ->
            assertEquals(route.host, host)
            val offLink = InetAddress.getByAddress(byteArrayOf(8, 8, 8, 8))
            if (network == scope.network) arrayOf(offLink, remote) else arrayOf(offLink)
        }
        assertEquals(remote to scope, result)
    }

    private fun onLinkGateway(context: Context): Pair<InetAddress, AutomaticLanPath.Scope> {
        val cm = context.getSystemService(ConnectivityManager::class.java)
        val lan = AutomaticLanPath(cm, LanRouteExclusions(cm))
        // The emulator gate provisions Wi-Fi. Use its actual gateway, not a hard-coded subnet or interface.
        return cm.activeNetwork?.let(cm::getLinkProperties)?.routes.orEmpty()
            .mapNotNull { route -> route.gateway?.let { address -> lan.select(address)?.let { address to it } } }
            .first()
    }

    private fun withFixture(test: (Context) -> Unit) {
        val app = InstrumentationRegistry.getInstrumentation().targetContext.applicationContext
        val root = File(app.cacheDir, "overview-route-test-${UUID.randomUUID()}").apply { check(mkdir()) }
        val context = object : ContextWrapper(app) {
            override fun getApplicationContext(): Context = this
            override fun getNoBackupFilesDir(): File = root
        }
        try { test(context) } finally { root.deleteRecursively() }
    }
}
