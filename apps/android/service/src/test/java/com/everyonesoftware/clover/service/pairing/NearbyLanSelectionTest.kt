package com.everyonesoftware.clover.service.pairing

import java.io.IOException
import java.util.concurrent.CancellationException
import org.junit.Assert.*
import org.junit.Test

class NearbyLanSelectionTest {
    private val cancellation = PairingCancellation()

    @Test fun retiredBindingOfQueuedSelectionDoesNotStartTcpOrPreventAHealthySelection() {
        val retired = LanBindingResources({})
        val healthy = LanBindingResources({})
        val queued = { tryNearbyLanSelection(cancellation, { retired.isOpen }, { true }) { _, _ -> fail("stale TCP attempt") } }

        retired.retireListener()
        assertFalse(queued())
        assertTrue(healthy.isOpen)
        assertTrue(tryNearbyLanSelection(cancellation, { healthy.isOpen }, { true }) { check, start -> check(); start() })
    }

    @Test fun listenerFailureWhileStartingSelectionStopsBeforeTcp() {
        val binding = LanBindingResources({})
        assertFalse(tryNearbyLanSelection(cancellation, { binding.isOpen }, { true }) { check, start ->
            check()
            binding.retireListener()
            check()
            start()
            fail("stale TCP attempt")
        })
    }

    @Test fun lostDiscoveryProofBeforeConnectRejectsOnlyThatSelection() {
        var proof = true
        assertFalse(tryNearbyLanSelection(cancellation, { true }, { proof }) { check, start ->
            check()
            proof = false
            start()
            fail("TCP started without a live proof")
        })
    }

    @Test fun routeLostDuringFinalProofLookupDoesNotStartTcp() {
        var path = true
        var lookups = 0
        assertFalse(tryNearbyLanSelection(cancellation, { path }, {
            if (++lookups == 2) path = false
            true
        }) { check, start ->
            check()
            start()
            fail("TCP started after route loss during the final discovery proof lookup")
        })
        assertEquals(2, lookups)
    }

    @Test fun cancellationDuringFinalProofLookupDoesNotStartTcp() {
        var lookups = 0
        assertThrows(CancellationException::class.java) {
            tryNearbyLanSelection(cancellation, { true }, {
                if (++lookups == 2) cancellation.cancel()
                true
            }) { check, start ->
                check()
                start()
                fail("TCP started after pairing was cancelled")
            }
        }
        assertEquals(2, lookups)
    }

    @Test fun postConnectTrustFailureIsNotReclassifiedWhenListenerRetires() {
        val binding = LanBindingResources({})
        val trustFailure = IOException("fixture trust store failure")
        assertSame(trustFailure, assertThrows(IOException::class.java) {
            tryNearbyLanSelection(cancellation, { binding.isOpen }, { true }) { check, start ->
                check()
                start()
                binding.retireListener()
                throw trustFailure
            }
        })
    }
}