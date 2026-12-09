package com.everyonesoftware.clover.service.pairing

import java.util.UUID
import java.io.ByteArrayOutputStream
import java.util.concurrent.CompletableFuture
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit.SECONDS
import kotlin.concurrent.thread
import org.junit.Assert.*
import org.junit.Test

class DeviceOverviewTest {
    private val fixture = ("01003000015000024f53000361626900034350550008" +
        "000000000000040000000000000001000000000000000800010002c2b5").unhex()
    private val snapshot = OverviewReply.Snapshot(DeviceHardware("P", "OS", "abi", "CPU", 8, 1024, 256, 2048, listOf("µ")))

    @Test fun exactWireBytesAndOptionalValues() {
        assertArrayEquals("0100112233445566778899aabbccddeeff".unhex(), DeviceOverview.request(UUID.fromString("00112233-4455-6677-8899-aabbccddeeff")))
        assertArrayEquals(ByteArray(17).apply { this[0] = 1 }, DeviceOverview.request(UUID(0, 0)))
        assertArrayEquals(fixture, DeviceOverview.encode(snapshot))
        assertEquals(snapshot, DeviceOverview.receive(fixture.inputStream()))
        for (reply in listOf(OverviewReply.SharingOff, OverviewReply.InventoryUnavailable,
            OverviewReply.Snapshot(DeviceHardware()), OverviewReply.Snapshot(DeviceHardware(sensors = emptyList())))) {
            assertEquals(reply, DeviceOverview.receive(DeviceOverview.encode(reply).inputStream()))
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
            assertThrows(ConnectionRejected::class.java) { DeviceOverview.encode(OverviewReply.Snapshot(hardware)) }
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
        assertEquals(largest, DeviceOverview.receive(DeviceOverview.encode(largest).inputStream()))
    }

    @Test fun onlyCurrentConsentAndPathCanPublishCollectedHardware() {
        val network = UUID.fromString("00112233-4455-6677-8899-aabbccddeeff")
        val request = "0100112233445566778899aabbccddeeff".unhex()
        val result = ByteArrayOutputStream()
        for (mode in listOf("off", "live", "disable", "regrant", "scope lost", "unpaired")) {
            result.reset()
            var token: Any? = if (mode == "off") null else Any()
            var collected = false
            val exchange = {
                DeviceOverview.respond(request.inputStream(), result, network, { token }, {
                    collected = true
                    if (mode == "disable") token = null
                    if (mode == "regrant") token = Any()
                    snapshot.hardware
                }) { answer ->
                    if ((mode == "scope lost" || mode == "unpaired") && collected) throw ConnectionRejected()
                    answer()
                }
            }
            if (mode == "scope lost" || mode == "unpaired" || mode == "regrant") {
                assertThrows(ConnectionRejected::class.java) { exchange() }
                assertEquals(0, result.size())
            } else {
                exchange()
                assertArrayEquals(if (mode == "live") fixture else byteArrayOf(0, 0, 0), result.toByteArray())
            }
            assertEquals(mode != "off", collected)
        }
        result.reset()
        assertThrows(ConnectionRejected::class.java) {
            DeviceOverview.respond(request.inputStream(), result, UUID(0, 0), { Any() }, { error("Collected for wrong network") }) { it() }
        }
        assertEquals(0, result.size())
    }

    @Test fun pauseAndFinalGrantReadCannotRetireBeforeTheAuthorizedWrite() {
        val session = ForegroundOverview()
        val peer = PairingPeer("Fixture", "AB".repeat(32), UUID(0, 0))
        session.own(OverviewListener(CompletableFuture()) {}, setOf(peer))
        session.setSharing(peer, true)
        val grantRead = CountDownLatch(1)
        val resumeWrite = CountDownLatch(1)
        val retired = CountDownLatch(1)
        val output = object : ByteArrayOutputStream() {
            override fun write(bytes: ByteArray) {
                assertTrue("Retirement passed the final grant read before the frame write began", session.isOpen)
                super.write(bytes)
            }
        }
        val reply = java.util.concurrent.FutureTask {
            var reads = 0
            DeviceOverview.respond(DeviceOverview.request(peer.networkId).inputStream(), output, peer.networkId, {
                val token = session.token(peer)
                if (++reads == 2) {
                    grantRead.countDown()
                    assertTrue(resumeWrite.await(5, SECONDS))
                }
                token
            }, { snapshot.hardware }, session::publish)
        }
        thread(isDaemon = true) { reply.run() }
        assertTrue(grantRead.await(5, SECONDS))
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
