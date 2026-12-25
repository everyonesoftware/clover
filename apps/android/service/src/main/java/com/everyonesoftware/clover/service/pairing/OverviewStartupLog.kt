package com.everyonesoftware.clover.service.pairing

import android.util.Log

/** Background TCP listener startup only. Pass fixed labels, counts or errno, never socket or exception text. */
internal object OverviewStartupLog {
    private const val TAG = "CloverOverview"

    fun eligible(count: Int) = info("eligible=$count")
    fun skipped(reason: String) = info("skipped reason=$reason")
    fun ready() = info("ready")

    fun failed(stage: String, reason: String, errno: Int? = null) {
        val code = if (errno == null) "" else " errno=$errno"
        Log.w(TAG, "port=${DeviceOverview.PORT} failed stage=$stage reason=$reason$code")
    }

    private fun info(message: String) {
        Log.i(TAG, "port=${DeviceOverview.PORT} $message")
    }
}