package com.everyonesoftware.clover.service.pairing

import java.io.File
import java.io.ByteArrayOutputStream
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit.SECONDS
import kotlin.concurrent.thread
import org.junit.Assert.*
import org.junit.Test

class DeviceOverviewTest {
    @Test fun backgroundHardwareOffSkipsCollectionButStillReturnsRecoveryOffers() {
        val session = ForegroundOverview().apply { allowHardware(false) }
        val route = SavedConnection(PairingMode.LAN, "192.168.1.9", DeviceOverview.PORT)
        val network = UUID(0, 0)
        val output = ByteArrayOutputStream()
        DeviceOverview.respond(DeviceOverview.request(network).inputStream(), output, network,
            collect = { error("Hardware opt-out must skip collection") }, offers = { listOf(route) },
            hardwareGrant = session::hardwareGrant, authorized = session::publish)
        assertEquals(OverviewReply.InventoryUnavailable to listOf(route), DeviceOverview.receiveRecovery(output.toByteArray().inputStream()))
    }

    @Test fun hardwareGrantRetiredDuringCollectionCannotPublishEvenIfReenabled() {
        val session = ForegroundOverview()
        val network = UUID(0, 0)
        val output = ByteArrayOutputStream()
        DeviceOverview.respond(DeviceOverview.request(network).inputStream(), output, network, collect = {
            session.allowHardware(false)
            session.allowHardware(true)
            DeviceHardware(model = "Retired reading")
        }, hardwareGrant = session::hardwareGrant, authorized = session::publish)
        assertEquals(OverviewReply.InventoryUnavailable, DeviceOverview.receive(output.toByteArray().inputStream()))
    }

    @Test fun overviewV2MatchesSharedRecoveryFrames() {
        val source = File(checkNotNull(System.getProperty("clover.routeVectors"))).readText()
        fun field(name: String) = Regex("\"$name\"\\s*:\\s*\"([^\"]+)\"").find(source)!!.groupValues[1]
        assertEquals(field("alpn"), DeviceOverview.RECOVERY_ALPN)
        assertArrayEquals(field("roleFreeRequest").unhex(), DeviceOverview.request(UUID(0, 0)))
        assertArrayEquals(field("legacyRequest").unhex(), DeviceOverview.request(UUID.fromString("00112233-4455-6677-8899-aabbccddeeff")))
        val cases = Regex("\\{\\s*\"case\"\\s*:\\s*\"([^\"]+)\"\\s*,\\s*\"hex\"\\s*:\\s*\"([a-f0-9]+)\"\\s*,\\s*\"valid\"\\s*:\\s*(true|false)\\s*}")
            .findAll(source).toList()
        assertEquals(source.split("\"case\"").size - 1, cases.size)
        assertTrue(cases.isNotEmpty())
        for (case in cases) {
            val (name, hex, valid) = case.destructured
            if (valid.toBoolean()) {
                val (reply, routes) = DeviceOverview.receiveRecovery(hex.unhex().inputStream())
                assertEquals(name, OverviewReply.InventoryUnavailable, reply)
                val lanRecords = hex.drop(8).chunked(10).filter { it.startsWith("01") }
                assertEquals(name, lanRecords.size, routes.size)
                val lanFrame = "020000%02x".format(lanRecords.size) + lanRecords.joinToString("")
                assertArrayEquals(name, lanFrame.unhex(), DeviceOverview.encodeRecovery(DeviceOverview.encode(null), routes.reversed()))
            } else assertThrows(name, ConnectionRejected::class.java) { DeviceOverview.receiveRecovery(hex.unhex().inputStream()) }
        }
    }

    private val fixture = ("01003000015000024f53000361626900034350550008" +
        "000000000000040000000000000001000000000000000800010002c2b5").unhex()
    private val snapshot = OverviewReply.Snapshot(DeviceHardware("P", "OS", "abi", "CPU", 8, 1024, 256, 2048, listOf("µ")))

    @Test fun exactWireBytesAndOptionalValues() {
        assertArrayEquals("0100112233445566778899aabbccddeeff".unhex(), DeviceOverview.request(UUID.fromString("00112233-4455-6677-8899-aabbccddeeff")))
        assertArrayEquals(ByteArray(17).apply { this[0] = 1 }, DeviceOverview.request(UUID(0, 0)))
        assertArrayEquals(fixture, DeviceOverview.encode(snapshot.hardware))
        assertEquals(snapshot, DeviceOverview.receive(fixture.inputStream()))
        assertEquals(OverviewReply.SharingOff, DeviceOverview.receive(byteArrayOf(0, 0, 0).inputStream()))
        assertEquals(OverviewReply.InventoryUnavailable, DeviceOverview.receive(byteArrayOf(2, 0, 0).inputStream()))
        for (hardware in listOf(DeviceHardware(), DeviceHardware(sensors = emptyList()))) {
            assertEquals(OverviewReply.Snapshot(hardware), DeviceOverview.receive(DeviceOverview.encode(hardware).inputStream()))
        }
    }

    @Test fun rejectsMalformedAndTrailingFrames() {
        for (bytes in listOf(fixture.copyOf(fixture.size - 1), fixture + 0.toByte(), "030000".unhex(),
            "002001".unhex(), "02000100".unhex(), fixture.copyOf().also { it[5] = 0x80.toByte() },
            fixture.copyOf().also { it[5] = 0x1f }, fixture.copyOf().also { it[5] = 0x7f },
            fixture.copyOf().also { it[22] = 0x80.toByte() }, fixture.copyOf().also { it[30] = 0x7f })) {
            assertThrows(ConnectionRejected::class.java) { DeviceOverview.receive(bytes.inputStream()) }
        }
    }

    @Test fun writerRejectsInvalidObservations() {
        for (hardware in listOf(DeviceHardware(model = "x".repeat(257)), DeviceHardware(model = "\u202e"),
            DeviceHardware(model = "\u2069"), DeviceHardware(model = "\uD800"), DeviceHardware(sensors = listOf("")),
            DeviceHardware(sensors = List(33) { "x" }), DeviceHardware(storageTotal = 5, storageFree = 6),
            DeviceHardware(ramBytes = -1))) {
            assertThrows(ConnectionRejected::class.java) { DeviceOverview.encode(hardware) }
        }
    }

    @Test fun boundedCollectionRetainsRealNamesWithoutReportingMissingSensors() {
        assertNull(DeviceOverview.sensorNames(null))
        assertNull(DeviceOverview.sensorNames(listOf("\u202e")))
        assertEquals(emptyList<String>(), DeviceOverview.sensorNames(emptyList()))
        val observed = List(40) { "sensor$it" }
        assertEquals(observed.take(32), DeviceOverview.sensorNames(observed))
        val text = "µ".repeat(128)
        val cap = DeviceOverview.sensorNames(List(32) { text })
        val largest = OverviewReply.Snapshot(DeviceHardware(text, text, text, text, sensors = cap))
        assertEquals(largest, DeviceOverview.receive(DeviceOverview.encode(largest.hardware).inputStream()))
    }

    @Test fun onlyCurrentEnrollmentPathAndForegroundCanPublishCollectedHardware() {
        val network = UUID.fromString("00112233-4455-6677-8899-aabbccddeeff")
        val request = "0100112233445566778899aabbccddeeff".unhex()
        val result = ByteArrayOutputStream()
        for (mode in listOf("live", "unavailable", "scope lost", "unpaired", "re-enrolled", "paused")) {
            result.reset()
            val session = ForegroundOverview()
            var collected = false
            val exchange = {
                DeviceOverview.respond(request.inputStream(), result, network, {
                    collected = true
                    if (mode == "paused") session.retire()()
                    snapshot.hardware.takeUnless { mode == "unavailable" }
                }) { answer ->
                    if (collected && mode in listOf("scope lost", "unpaired", "re-enrolled")) throw ConnectionRejected()
                    session.publish(answer)
                }
            }
            when (mode) {
                "live", "unavailable" -> {
                    exchange()
                    assertArrayEquals(if (mode == "live") fixture else byteArrayOf(2, 0, 0), result.toByteArray())
                }
                else -> {
                    assertThrows(ConnectionRejected::class.java) { exchange() }
                    assertEquals(0, result.size())
                }
            }
            assertTrue(collected)
        }
        result.reset()
        assertThrows(ConnectionRejected::class.java) {
            DeviceOverview.respond(request.inputStream(), result, UUID(0, 0), { error("Collected for wrong network") }) { it() }
        }
        assertEquals(0, result.size())
    }

    @Test fun pauseCannotRetireBetweenFinalForegroundCheckAndTheAuthorizedWrite() {
        val session = ForegroundOverview()
        val peer = PairingPeer("Fixture", "AB".repeat(32), UUID(0, 0))
        val checked = CountDownLatch(1)
        val resumeWrite = CountDownLatch(1)
        val retired = CountDownLatch(1)
        val output = object : ByteArrayOutputStream() {
            override fun write(bytes: ByteArray) {
                assertTrue("Retirement passed the final foreground check before the frame write began", session.isOpen)
                super.write(bytes)
            }
        }
        val reply = java.util.concurrent.FutureTask {
            var reads = 0
            DeviceOverview.respond(DeviceOverview.request(peer.networkId).inputStream(), output, peer.networkId,
                { snapshot.hardware }) { answer ->
                session.publish {
                    if (++reads == 2) {
                        checked.countDown()
                        assertTrue(resumeWrite.await(5, SECONDS))
                    }
                    answer()
                }
            }
        }
        thread(isDaemon = true) { reply.run() }
        assertTrue(checked.await(5, SECONDS))
        val pause = thread(isDaemon = true) {
            val release = session.retire()
            retired.countDown()
            release()
        }
        try {
            val deadline = System.nanoTime() + SECONDS.toNanos(2)
            fun contending() = pause.state in listOf(Thread.State.BLOCKED, Thread.State.WAITING)
            while (!contending() && retired.count != 0L && System.nanoTime() < deadline) Thread.yield()
            assertTrue("Pause must contend with publication or retire", contending() || retired.count == 0L)
        } finally { resumeWrite.countDown() }
        reply.get(5, SECONDS)
        assertArrayEquals(fixture, output.toByteArray())
        assertTrue(retired.await(5, SECONDS))
        assertThrows(ConnectionRejected::class.java) { session.publish { fail("Wrote after retirement") } }
    }
}
