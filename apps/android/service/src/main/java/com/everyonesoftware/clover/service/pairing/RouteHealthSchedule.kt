package com.everyonesoftware.clover.service.pairing

internal object RouteHealthSchedule {
    fun delay(failures: Int, visible: Boolean, jitter: Int): Long = when (failures) {
        0 -> if (visible) 5_000L else 60_000L + jitter * 10
        1 -> 250L
        2 -> 1_000L + jitter
        3 -> 2_000L + jitter * 2
        4 -> 5_000L + jitter * 5
        else -> if (visible || failures < 8) 10_000L + jitter * 10
            else if (failures < 10) 30_000L + jitter * 30
            else 60_000L + jitter * 60
    }

    const val OUTBOUND_CEILING = 115_000L
    fun defer(now: Long, lastOutbound: Long, lastReceipt: Long, outbound: Any?, incoming: Any?, visible: Boolean, failures: Int) =
        !visible && failures == 0 && outbound != null && outbound == incoming &&
            now - lastReceipt in 0..60_000L && now - lastOutbound in 0 until OUTBOUND_CEILING
}
