package com.everyonesoftware.clover.service.pairing

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import androidx.annotation.RequiresApi
import com.everyonesoftware.clover.service.R
import com.everyonesoftware.clover.service.pairing.ui.PairingActivity
import com.everyonesoftware.clover.service.pairing.ui.PairingBackend
import java.util.UUID
import java.util.concurrent.CompletableFuture

/** Owns the existing scoped listeners after Clover opens; the visible Devices UI borrows them. */
internal class BackgroundAvailabilityService : Service() {
    interface Observer {
        fun availabilityChanged(service: BackgroundAvailabilityService?)
        fun startFailed(message: Int)
        fun learnedChanged(devices: List<LearnedPairedDevice>)
        fun showRequest(attempt: PairingCancellation, challenge: PairingChallenge, decision: CompletableFuture<Boolean>): Boolean
        fun requestFinished(attempt: PairingCancellation, failure: Exception?)
    }

    private class Request(val attempt: PairingCancellation, val challenge: PairingChallenge,
        val decision: CompletableFuture<Boolean>, val id: String = UUID.randomUUID().toString()) {
        var activation: PendingIntent? = null
        var presented = false
    }

    private val main = Handler(Looper.getMainLooper())
    private lateinit var backend: PairingBackend
    private var foregroundDevices = false
    private var watch: AutoCloseable? = null
    @Volatile var overview: ForegroundOverview? = null
        private set
    var pairedLan: PairedLanSurface? = null
        private set
    var learned: List<LearnedPairedDevice> = emptyList()
        private set
    private var pending: Request? = null
    private var nextAlertAt = 0L
    private val rebind = Runnable { refreshOverview() }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (Build.VERSION.SDK_INT < 29) {
            stopSelf()
            return START_NOT_STICKY
        }
        if (active === this) return START_NOT_STICKY
        if (intent?.action != START) {
            stopSelf()
            return START_NOT_STICKY
        }
        try {
            createNotificationChannels()
            startForeground(ONGOING_ID, ongoingNotification(), ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE)
        } catch (_: RuntimeException) {
            stopSelf()
            observer?.startFailed(R.string.availability_start_failed)
            return START_NOT_STICKY
        }
        backend = PairingActivity.backendFactory(applicationContext)
        active = this
        // Synchronously retire any Activity-owned surfaces before queueing service-owned startup.
        observer?.availabilityChanged(this)
        watch = runCatching { backend.watchOverviewNetworks {
            main.post {
                if (active === this && overview != null) {
                    // Invalidate the old publication gate at the first event. Let the callback burst
                    // settle before opening the new scope, without extending the delay on each event.
                    retireOverview()
                    main.postDelayed(rebind, 160)
                }
            }
        } }.getOrNull()
        refreshOverview()
        val approval = IntroducedApproval({ attempt, challenge ->
            val decision = CompletableFuture<Boolean>()
            main.post { offer(attempt, challenge, decision) }
            attempt.await(decision)
        }, { attempt, error -> main.post { finishRequest(attempt, error) } })
        pairedLan = backend.startPairedLan?.invoke({ overview }, { peers ->
            main.post {
                if (active === this) {
                    learned = peers
                    observer?.learnedChanged(peers)
                }
            }
        }, approval)
        observer?.availabilityChanged(this)
        return START_NOT_STICKY
    }

    private fun offer(attempt: PairingCancellation, challenge: PairingChallenge, decision: CompletableFuture<Boolean>) {
        if (Build.VERSION.SDK_INT < 29 || active !== this || pending != null || runCatching { attempt.check() }.isFailure) {
            decision.complete(false)
            return
        }
        val request = Request(attempt, challenge, decision)
        pending = request
        if (foregroundDevices && observer?.showRequest(attempt, challenge, decision) == true) {
            request.presented = true
            return
        }
        val now = SystemClock.elapsedRealtime()
        if (foregroundDevices || now < nextAlertAt || !pairingAlertsAvailable()) {
            pending = null
            decision.complete(false)
            return
        }
        val open = Intent().setComponent(ComponentName(packageName, "$packageName.pairing.ui.OpenPairingRequest"))
            .setAction(OPEN_REQUEST).setIdentifier(request.id)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
        val activation = PendingIntent.getActivity(this, 0, open, PendingIntent.FLAG_IMMUTABLE)
        request.activation = activation
        try {
            notifications(this).notify(REQUEST_ID, Notification.Builder(this, REQUEST_CHANNEL)
                .setSmallIcon(R.drawable.ic_clover_monochrome)
                .setContentTitle(getString(R.string.availability_request_title))
                .setContentText(getString(R.string.availability_request_text))
                .setVisibility(Notification.VISIBILITY_PRIVATE)
                .setLocalOnly(true)
                .setTimeoutAfter(PairedLanProtocol.APPROVAL_MS)
                .setContentIntent(activation)
                .build())
            nextAlertAt = now + ALERT_INTERVAL_MS
        } catch (_: RuntimeException) {
            clearRequest(request)
            decision.complete(false)
        }
    }

    fun hasRequest(id: String) = pending?.let { it.id == id && !it.presented && runCatching { it.attempt.check() }.isSuccess } == true

    fun openRequest(id: String): Boolean {
        val request = pending?.takeIf { it.id == id && !it.presented } ?: return false
        if (runCatching { request.attempt.check() }.isFailure) return false
        if (observer?.showRequest(request.attempt, request.challenge, request.decision) != true) return false
        request.presented = true
        withdrawAlert(request)
        return true
    }

    private fun withdrawAlert(request: Request) {
        request.activation?.let {
            it.cancel()
            notifications(this).cancel(REQUEST_ID)
        }
        request.activation = null
    }

    private fun clearRequest(request: Request) {
        withdrawAlert(request)
        if (pending === request) pending = null
    }

    fun finishRequest(attempt: PairingCancellation, failure: Exception?) {
        pending?.takeIf { it.attempt === attempt }?.let(::clearRequest)
        // The listener snapshots persisted direct trust at startup. An uncertain wire outcome
        // may still have committed locally; rebind from disk without claiming mutual enrollment.
        if (active === this && (attempt.confirmedEnrollment || failure is PairingUncertain)) refreshOverview()
        observer?.requestFinished(attempt, failure)
    }

    fun setForegroundDevices(visible: Boolean) {
        foregroundDevices = visible
    }

    fun refreshOverview() {
        if (active !== this) return
        main.removeCallbacks(rebind)
        retireOverview()
        val next = ForegroundOverview(maintainRoutes = true)
        overview = next
        ForegroundOverview.servingIo.execute {
            if (next.isOpen) try {
                backend.serveOverview(next)
            } catch (_: Exception) {
                OverviewStartupLog.failed("startup", "aborted")
                next.retire()()
            }
        }
        observer?.availabilityChanged(this)
    }

    private fun retireOverview() {
        val old = overview ?: return
        overview = null
        ForegroundOverview.servingIo.execute(old.retire())
    }

    @RequiresApi(29)
    private fun ongoingNotification(): Notification {
        val open = Intent(this, PairingActivity::class.java)
            .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP)
        return Notification.Builder(this, ONGOING_CHANNEL)
            .setSmallIcon(R.drawable.ic_clover_monochrome)
            .setContentTitle(getString(R.string.availability_active))
            .setContentText(getString(R.string.availability_notification_text))
            .setOngoing(true)
            .setLocalOnly(true)
            .apply { if (Build.VERSION.SDK_INT >= 31) setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE) }
            .setContentIntent(PendingIntent.getActivity(this, 0, open, PendingIntent.FLAG_IMMUTABLE))
            .build()
    }

    private fun createNotificationChannels() {
        notifications(this).createNotificationChannels(listOf(
            NotificationChannel(ONGOING_CHANNEL, getString(R.string.availability_notification_channel), NotificationManager.IMPORTANCE_LOW),
            NotificationChannel(REQUEST_CHANNEL, getString(R.string.availability_requests_channel), NotificationManager.IMPORTANCE_DEFAULT),
        ))
    }

    private fun pairingAlertsAvailable(): Boolean {
        val manager = notifications(this)
        return manager.areNotificationsEnabled() &&
            manager.getNotificationChannel(REQUEST_CHANNEL)?.let { it.importance != NotificationManager.IMPORTANCE_NONE } == true
    }

    private fun retire() {
        if (active !== this) return
        // Retire the publication gates before clearing any UI or notification state.
        pairedLan?.close()
        pairedLan = null
        retireOverview()
        active = null
        main.removeCallbacks(rebind)
        pending?.let {
            it.attempt.cancel()
            clearRequest(it)
        }
        watch?.close()
        watch = null
        observer?.availabilityChanged(null)
    }

    override fun onDestroy() {
        retire()
        stopForeground(STOP_FOREGROUND_REMOVE)
        super.onDestroy()
    }

    companion object {
        const val OPEN_REQUEST = "com.everyonesoftware.clover.service.REVIEW_LOCAL_PAIRING_REQUEST"
        private const val START = "clover.availability.start"
        private const val ONGOING_CHANNEL = "clover-availability"
        private const val REQUEST_CHANNEL = "clover-pairing-requests"
        private const val ONGOING_ID = 48558
        private const val REQUEST_ID = 48559
        private const val ALERT_INTERVAL_MS = 30_000L

        // Service and Activity lifecycle state is only accessed on the main thread.
        var active: BackgroundAvailabilityService? = null
            private set
        var observer: Observer? = null

        private fun notifications(context: Context) = context.getSystemService(NotificationManager::class.java)

        fun startFromVisibleActivity(context: Context) {
            context.startForegroundService(Intent(context, BackgroundAvailabilityService::class.java).setAction(START))
        }
    }
}
