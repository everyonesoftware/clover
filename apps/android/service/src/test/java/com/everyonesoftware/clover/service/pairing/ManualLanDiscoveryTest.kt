package com.everyonesoftware.clover.service.pairing

import org.junit.Assert.*
import org.junit.Test
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean

class ManualLanDiscoveryTest {
    private val local = InetAddress.getByAddress(byteArrayOf(127, 0, 0, 1))
    private val other = InetAddress.getByAddress(byteArrayOf(127, 0, 0, 2))
    private val pin = "A".repeat(64)
    private val known = "B".repeat(64)
    private fun legacyReply(nonce: UUID, name: String, pin: String) = requireNotNull(PeerLanPackets.answer(
        PeerLanPackets.Query(nonce, PeerLanPackets.Version.LEGACY), name, pin, true))

    @Test fun targetIsCanonicalLanIpv4WithAnIndependentUdpPort() {
        assertEquals(48554, ManualLanTarget.parse("192.168.1.2", "").port)
        assertEquals(1, ManualLanTarget.parse("10.0.0.2", "1").port)
        assertEquals(65535, ManualLanTarget.parse("172.16.0.2", "65535").port)
        for (host in listOf("fixture.local", "192.168.01.2", "192.168.256.2", "192.168.1.2:48554",
            "clover://192.168.1.2", "192.168.1", "100.64.1.2", "8.8.8.8", "::1", "224.0.0.1", " 10.0.0.2")) {
            assertThrows(host, IllegalArgumentException::class.java) { ManualLanTarget.parse(host, "") }
        }
        for (port in listOf("0", "65536", "-1", "+1", "1.2", " 42", "٤٢")) {
            assertThrows(port, ManualLanPortError::class.java) { ManualLanTarget.parse("192.168.1.2", port) }
        }
    }

    @Test fun onlyMatchingNonceAndAddressCanProduceCandidateEvenFromEphemeralPort() {
        DatagramSocket(0, local).use { listening ->
            DatagramSocket(0, local).use { client ->
                DatagramSocket(0, other).use { wrongSource ->
                    DatagramSocket(0, local).use { ephemeral ->
                        serve(listening, { query, nonce ->
                            send(wrongSource, query, legacyReply(nonce, "Wrong address", pin))
                            send(ephemeral, query, legacyReply(UUID.randomUUID(), "Wrong nonce", pin))
                            send(ephemeral, query, legacyReply(nonce, "Oversized", pin) + 0.toByte())
                            send(ephemeral, query, legacyReply(nonce, "Known identity", known))
                            send(ephemeral, query, legacyReply(nonce, "Exact peer", pin))
                        }) {
                            val candidate = probeManualLan(client, InetSocketAddress(local, listening.localPort),
                                setOf(known), {}, timeoutMs = 1_500)
                            assertEquals(PeerCandidate("Exact peer", pin, local), candidate)
                        }
                    }
                }
            }
        }
    }

    @Test fun nonmatchingRepliesNeverProduceACandidate() {
        DatagramSocket(0, local).use { listening ->
            DatagramSocket(0, local).use { client ->
                serve(listening, { query, _ ->
                    send(listening, query, legacyReply(UUID.randomUUID(), "Unsolicited", pin))
                }) {
                    assertNull(probeManualLan(client, InetSocketAddress(local, listening.localPort),
                        emptySet(), {}, timeoutMs = 350))
                }
            }
        }
    }

    @Test fun bindingLossBetweenQueryAndReplyRejectsOtherwiseValidReply() {
        val live = AtomicBoolean(true)
        DatagramSocket(0, local).use { listening ->
            DatagramSocket(0, local).use { client ->
                serve(listening, { query, nonce ->
                    live.set(false)
                    send(listening, query, legacyReply(nonce, "Stale binding", pin))
                }) {
                    assertThrows(IOException::class.java) {
                        probeManualLan(client, InetSocketAddress(local, listening.localPort), emptySet(), {
                            if (!live.get()) throw IOException("Binding lost")
                        }, timeoutMs = 1_500)
                    }
                }
            }
        }
    }

    @Test fun directedProbePrefersExplicitV4OverLegacyReplyAndCorrelatesVersion() {
        DatagramSocket(0, local).use { listening ->
            DatagramSocket(0, local).use { client ->
                serve(listening, { legacy, legacyNonce ->
                    send(listening, legacy, legacyReply(legacyNonce, "Legacy", pin))
                    send(listening, legacy, legacyReply(legacyNonce, "Wrong version", pin).also { it[4] = 4 })
                    val modern = DatagramPacket(ByteArray(119), 119)
                    listening.receive(modern)
                    assertEquals(4, modern.data[4].toInt())
                    assertTrue(modern.data.copyOfRange(22, 119).all { it == 0.toByte() })
                    val response = modern.data.copyOf()
                    response[5] = 2
                    response[22] = 6 // v4 false, length 6
                    "Modern".toByteArray().copyInto(response, 23)
                    ByteArray(32) { 0xAA.toByte() }.copyInto(response, 87)
                    send(listening, modern, response)
                }) {
                    val candidate = probeManualLan(client, InetSocketAddress(local, listening.localPort),
                        emptySet(), {}, timeoutMs = 800)
                    assertEquals("Modern", candidate?.name)
                    assertEquals(false, candidate?.acceptsIncomingPairing)
                }
            }
        }
    }

    private fun serve(socket: DatagramSocket, reply: (DatagramPacket, UUID) -> Unit, probe: () -> Unit) {
        val executor = Executors.newSingleThreadExecutor()
        try {
            socket.soTimeout = 2_000
            val served = executor.submit {
                val packet = DatagramPacket(ByteArray(PeerLanPackets.SIZE + 1), PeerLanPackets.SIZE + 1)
                socket.receive(packet)
                reply(packet, requireNotNull(PeerLanPackets.readQuery(packet.data.copyOf(packet.length))).nonce)
            }
            probe()
            served.get(3, TimeUnit.SECONDS)
        } finally { executor.shutdownNow() }
    }

    private fun send(socket: DatagramSocket, query: DatagramPacket, bytes: ByteArray) =
        socket.send(DatagramPacket(bytes, bytes.size, query.address, query.port))
}
