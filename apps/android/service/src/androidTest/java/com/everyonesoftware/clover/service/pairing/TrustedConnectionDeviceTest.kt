package com.everyonesoftware.clover.service.pairing

import androidx.test.platform.app.InstrumentationRegistry
import java.util.concurrent.CancellationException
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Assume.assumeTrue
import org.junit.Test

/** Opt-in on an already enrolled disposable Service installation. Uses the real scoped sockets and route store. */
class TrustedConnectionDeviceTest {
    @Test fun savedCoordinatorChecks() {
        val args = InstrumentationRegistry.getArguments()
        val phase = args.getString("trustedPhase")
        assumeTrue("Requires a disposable enrolled Service and a configured coordinator listener.", phase != null)
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val pairing = AndroidPairing(context)
        val peer = pairing.list().single()
        assertEquals(args.getString("expectedHost"), peer.name)
        val previous = pairing.routes(peer)
        fun target(key: String, mode: PairingMode) = PairingTarget.manual(requireNotNull(args.getString(key)), "", mode)
        when (phase) {
            "save" -> {
                val lan = target("trustedLan", PairingMode.LAN)
                val cancelled = PairingCancellation().apply { cancel() }
                assertThrows(CancellationException::class.java) { pairing.addConnection(peer, lan, cancelled) }
                assertEquals(previous, pairing.routes(peer))

                val saved = pairing.addConnection(peer, lan, PairingCancellation())
                assertEquals(SavedConnection(PairingMode.LAN, lan.host, lan.port), saved)
                assertEquals(saved, pairing.checkConnection(peer, PairingCancellation()))
                assertEquals(saved, AndroidPairing(context).routes(peer).single { it.mode == PairingMode.LAN })
            }
            "unavailable" -> {
                assertThrows(ConnectionUnavailable::class.java) { pairing.checkConnection(peer, PairingCancellation()) }
                assertEquals(previous, pairing.routes(peer))
            }
            "reject" -> {
                assertThrows(ConnectionRejected::class.java) { pairing.checkConnection(peer, PairingCancellation()) }
                assertEquals(previous, pairing.routes(peer))
            }
            "remove" -> {
                val saved = previous.single { it.mode == PairingMode.LAN }
                pairing.removeConnection(peer, saved)
                assertEquals(previous - saved, AndroidPairing(context).routes(peer))
            }
            else -> error("Unknown trusted connection fixture phase")
        }
        assertEquals(listOf(peer), AndroidPairing(context).list())
    }
}
