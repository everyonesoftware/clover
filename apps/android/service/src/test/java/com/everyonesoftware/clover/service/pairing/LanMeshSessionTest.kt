package com.everyonesoftware.clover.service.pairing

import java.util.concurrent.CompletableFuture
import java.util.concurrent.TimeUnit.SECONDS
import java.util.concurrent.TimeoutException
import org.junit.Assert.*
import org.junit.Test

class LanMeshSessionTest {
    @Test fun replacementForegroundCannotOpenTheOldRosterWhileLeaveIsDeleting() {
        val deleting = CompletableFuture<Unit>()
        val allowDelete = CompletableFuture<Unit>()
        val backend = Backend { deleting.complete(Unit); allowDelete.join() }
        val old = start(backend)
        val leave = LanMeshSessions.leave(old)
        try {
            deleting.await()
            lanMeshStartMustBeBlocked(backend)
        } finally {
            allowDelete.complete(Unit)
            leave.await()
        }
        val read = CompletableFuture<MeshView>()
        val ready = CompletableFuture<LanMeshSession>()
        val replacement = start(backend) { read.complete(ready.join().view) }
        ready.complete(replacement)
        replacement.use {
            assertTrue(leave.await())
            assertNull(read.await().revision)
        }
    }

    @Test fun leaveAwaitsAnOwnedListenerEvenWhenAnotherThreadWonClose() = awaitClosingListener(late = false)

    @Test fun leaveAwaitsALateListenerEvenWhenAnotherThreadWonClose() = awaitClosingListener(late = true)

    private fun awaitClosingListener(late: Boolean) {
        val starting = CompletableFuture<Unit>()
        val allowStart = CompletableFuture<Unit>()
        val adopted = CompletableFuture<Unit>()
        val viewSource = CompletableFuture<LanMeshSession>()
        val closeCalled = CompletableFuture<Unit>()
        val finished = CompletableFuture<Unit>()
        val backend = Backend().apply {
            open = {
                starting.complete(Unit)
                if (late) allowStart.join()
                // The native serve thread owns teardown; close() on the losing thread returns immediately.
                OverviewListener(finished) { closeCalled.complete(Unit) }
            }
        }
        val session = start(backend) { if (viewSource.join().view.listening) adopted.complete(Unit) }
        viewSource.complete(session)
        val leave = try {
            starting.await()
            if (!late) adopted.await()
            LanMeshSessions.leave(session)
        } finally {
            allowStart.complete(Unit)
        }
        try {
            closeCalled.await()
            assertThrows(TimeoutException::class.java) { leave.get(300, java.util.concurrent.TimeUnit.MILLISECONDS) }
            assertNotNull(backend.roster)
        } finally {
            finished.complete(Unit)
            leave.await()
        }
        assertTrue(leave.await())
        assertNull(backend.roster)
    }

    private fun lanMeshStartMustBeBlocked(backend: Backend) {
        val unexpected = LanMeshSessions.start({ backend }, {})
        unexpected?.close()
        assertNull("A new foreground must not start while the old roster is being cleared", unexpected)
    }

    private fun start(backend: Backend, changed: () -> Unit = {}) = checkNotNull(LanMeshSessions.start({ backend }, changed))
    private fun <T> CompletableFuture<T>.await(): T = get(10, SECONDS)

    private class Backend(private val beforeDelete: () -> Unit = {}) : LanMeshBackend {
        @Volatile var roster: LanMeshRoster? = LanMeshWire.decode(MeshFixture.packet())
        var open: () -> OverviewListener? = { null }
        override fun watch(changed: () -> Unit) = AutoCloseable {}
        override fun localPin() = MeshFixture.memberPin
        override fun read() = roster
        override fun leave() { beforeDelete(); roster = null }
        override fun joinChoices(): List<PairingEnrollment> = emptyList()
        override fun join(selected: PairingEnrollment, cancellation: PairingCancellation, recheck: () -> Unit,
            publish: (() -> Unit) -> Unit): MeshJoinPublication = error("Unexpected join")
        override fun check(sent: LanMeshRoster, target: String, cancellation: PairingCancellation, recheck: () -> Unit,
            publish: (() -> Unit) -> Unit): LanMeshRoster = error("Unexpected check")
        override fun listen(roster: LanMeshRoster, live: () -> Boolean, publish: (() -> Unit) -> Unit,
            observed: (LanMeshRoster, String) -> Unit) = open()
    }
}