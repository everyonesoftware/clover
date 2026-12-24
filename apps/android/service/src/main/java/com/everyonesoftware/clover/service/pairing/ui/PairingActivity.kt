package com.everyonesoftware.clover.service.pairing.ui

import android.Manifest
import android.app.AlertDialog
import android.content.Context
import android.content.Intent
import android.content.res.ColorStateList
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
import android.graphics.drawable.StateListDrawable
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.InputType
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.WindowManager
import android.view.accessibility.AccessibilityNodeInfo
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.Button
import android.widget.EditText
import android.widget.ImageView
import android.widget.ImageButton
import android.widget.LinearLayout
import android.widget.PopupMenu

import android.widget.ScrollView
import android.widget.TextView
import androidx.activity.ComponentActivity
import androidx.activity.OnBackPressedCallback
import androidx.activity.SystemBarStyle
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.camera.view.PreviewView
import androidx.core.content.ContextCompat
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import com.everyonesoftware.clover.service.R
import com.everyonesoftware.clover.service.updates.ServiceUpdateView
import com.everyonesoftware.clover.service.pairing.AndroidPairing
import com.everyonesoftware.clover.service.pairing.AndroidPairedLan
import com.everyonesoftware.clover.service.pairing.AutomaticRouteSetup
import com.everyonesoftware.clover.service.pairing.ConnectionRejected
import com.everyonesoftware.clover.service.pairing.ConnectionUnavailable
import com.everyonesoftware.clover.service.pairing.ForegroundOverview
import com.everyonesoftware.clover.service.pairing.BackgroundAvailabilityService
import com.everyonesoftware.clover.service.pairing.OverviewReply
import com.everyonesoftware.clover.service.pairing.OverviewRecoveryReport
import com.everyonesoftware.clover.service.pairing.OverviewRouteEvidence
import com.everyonesoftware.clover.service.pairing.PairingCancellation
import com.everyonesoftware.clover.service.pairing.PingProgress
import com.everyonesoftware.clover.service.pairing.PingStatus
import com.everyonesoftware.clover.service.pairing.PairingChallenge
import com.everyonesoftware.clover.service.pairing.PairingDeclined
import com.everyonesoftware.clover.service.pairing.PairingDevices
import com.everyonesoftware.clover.service.pairing.PairingMode
import com.everyonesoftware.clover.service.pairing.PairingPeer
import com.everyonesoftware.clover.service.pairing.PairingPortError
import com.everyonesoftware.clover.service.pairing.PairingTarget
import com.everyonesoftware.clover.service.pairing.PairingUncertain
import com.everyonesoftware.clover.service.pairing.LanDiscoverySnapshot
import com.everyonesoftware.clover.service.pairing.LearnedPairedDevice
import com.everyonesoftware.clover.service.pairing.IntroducedApproval
import com.everyonesoftware.clover.service.pairing.PairedLanSurface
import com.everyonesoftware.clover.service.pairing.ManualLanRequest
import com.everyonesoftware.clover.service.pairing.ManualLanStatus
import com.everyonesoftware.clover.service.pairing.NearbyLanRequest
import com.everyonesoftware.clover.service.pairing.PeerCandidate
import com.everyonesoftware.clover.service.pairing.PeerQr
import com.everyonesoftware.clover.service.pairing.SavedConnection
import com.everyonesoftware.clover.service.pairing.TrustedConnection
import com.everyonesoftware.clover.service.pairing.emptyNetwork
import com.everyonesoftware.clover.service.pairing.overviewIpAddress
import com.google.zxing.BarcodeFormat
import com.google.zxing.qrcode.QRCodeWriter
import java.io.IOException
import java.net.SocketTimeoutException
import java.util.concurrent.CancellationException
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.CompletableFuture
import java.util.concurrent.Executors
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.TimeUnit
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

class PairingActivity : ComponentActivity() {
    private enum class Page { DEVICES, DEVICE_OVERVIEW, SETTINGS, NEARBY, SCAN, CONNECTION_FORM, CONNECTION_WORK, LISTENER_FORM }
    private data class PeerFeedback(val peer: PairingPeer, val message: String)

    private lateinit var backend: PairingBackend
    private lateinit var content: LinearLayout
    private var page = Page.DEVICES
    private var updateView: ServiceUpdateView? = null
    private var generation = 0
    private var scanner: PairingQrScanner? = null
    private var nearbyAttempt: NearbyAttempt? = null
    private var addDeviceView: AddDeviceView? = null
    private var resumed = false
    private var connectionAttempt: PairingCancellation? = null
    private var resumeNotice: Int? = null
    private var refreshIntroducedOnResume = false
    private var visibleNotice: Int? = null
    private lateinit var devicesFrame: LinearLayout
    private lateinit var devicesScroll: ScrollView
    private var overview: ThisDeviceView? = null
    private var closeOverview: (() -> Unit)? = null
    private var pingSheet: PeerPingSheet? = null
    private var peerIps: PeerIpPanel? = null
    private var selectedPeer: PairingPeer? = null
    @Volatile private var foregroundOverview: ForegroundOverview? = null
    private var pairedLan: PairedLanSurface? = null
    private var pairedLanGeneration = 0
    private var introducedAttempt: PairingCancellation? = null
    private var introducedDialog: AlertDialog? = null
    private var introducedApproved = false
    private var backgroundOwner: BackgroundAvailabilityService? = null
    private var requestActivation: String? = null
    private val backgroundObserver = object : BackgroundAvailabilityService.Observer {
        override fun availabilityChanged(service: BackgroundAvailabilityService?) {
            if (backgroundOwner !== service) {
                cancelHardwareRequest()
                stopPairedLan()
                stopServingOverview()
                backgroundOwner = service
            }
            if (resumed && devicesPage(page)) {
                if (service != null && foregroundOverview !== service.overview) cancelHardwareRequest()
                startServingOverview()
                startPairedLan()
                resumeHardware?.invoke()
            }
        }

        override fun startFailed(message: Int) = showAvailabilityNotice(message)

        override fun learnedChanged(devices: List<LearnedPairedDevice>) {
            if (!resumed || !devicesPage(page)) return
            learnedDevices = devices
            renderLearnedDevices()
        }

        override fun showRequest(attempt: PairingCancellation, challenge: PairingChallenge,
            decision: CompletableFuture<Boolean>) = showIntroduced(attempt, challenge, decision)

        override fun requestFinished(attempt: PairingCancellation, failure: Exception?) {
            finishIntroduced(pairedLanGeneration, attempt, failure)
        }
    }
    private var learnedDetail: Pair<String, LinearLayout>? = null
    private var pairedLanRows: LinearLayout? = null
    private var learnedDevices: List<LearnedPairedDevice> = emptyList()
    private var renderedLearned: List<LearnedPairedDevice>? = null
    private var pairedRowPins = emptySet<String>()

    private var networkWatch: AutoCloseable? = null
    private var networkWatchGeneration = 0
    private val overviewMain = Handler(Looper.getMainLooper())
    private val rebindOverview = Runnable {
        if (backgroundOwner == null && resumed && devicesPage(page)) {
            startServingOverview()
            resumeHardware?.invoke()
        }
    }
    private var hardwareRequest: PairingCancellation? = null
    private var hardwareWork: Runnable? = null
    private var resumeHardware: (() -> Unit)? = null
    private var healthScope: ForegroundOverview? = null
    private var healthWatch: AutoCloseable? = null
    private var healthViewGeneration = 0L

    private val requestCamera = registerForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (isFinishing || isDestroyed) return@registerForActivityResult
        if (page == Page.NEARBY && nearbyAttempt == null) {
            if (granted) scan() else devices(R.string.pairing_camera_denied)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.dark(Color.TRANSPARENT),
            navigationBarStyle = SystemBarStyle.dark(getColor(R.color.service_background)),
        )
        backend = backendFactory(applicationContext)
        onBackPressedDispatcher.addCallback(this, object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() {
                when (page) {
                    Page.DEVICES -> closeOverview?.invoke() ?: finish()
                    Page.DEVICE_OVERVIEW -> closeOverview?.invoke()
                    Page.SETTINGS -> devices(visibleNotice)
                    Page.NEARBY -> if (nearbyAttempt == null) devices() else stopNearby()
                    Page.SCAN -> backFromPeerScan()
                    Page.CONNECTION_WORK -> cancelConnection()
                    else -> devices()
                }
            }
        })
        // An intent can carry only the opaque activation handle; it cannot create or approve a request.
        readAvailabilityActivation(intent)
        devices(if (savedInstanceState?.getBoolean(UNCERTAIN) == true) R.string.pairing_uncertain else null,
            showLocal = savedInstanceState?.getBoolean(LOCAL_OPEN) == true)
        if (savedInstanceState?.getBoolean("settingsOpen") == true) settings()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        readAvailabilityActivation(intent)
        openNotificationRequest()
    }

    private fun readAvailabilityActivation(intent: Intent?) {
        if (Build.VERSION.SDK_INT >= 29 && intent?.action == BackgroundAvailabilityService.OPEN_REQUEST) {
            requestActivation = intent.getIdentifier()?.takeIf { it.length == 36 }
        }
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) openNotificationRequest()
    }

    private fun unlocked() = !getSystemService(android.app.KeyguardManager::class.java).isKeyguardLocked

    private fun openNotificationRequest() {
        if (Build.VERSION.SDK_INT < 29 || !resumed || isFinishing || isDestroyed) return
        val id = requestActivation ?: return
        val competingDialogFocused = nearbyAttempt?.dialog?.window?.decorView?.hasWindowFocus() == true
        if ((!hasWindowFocus() && !competingDialogFocused) || !unlocked()) return
        val service = backgroundOwner
        if (service?.hasRequest(id) != true) {
            requestActivation = null
            return
        }
        // Keep the exact activation pending until cancellation settles; that worker may already
        // own a trust or route write. It must not replace the new approval with its result later.
        nearbyAttempt?.let {
            it.nextQr = null
            stopNearby()
            return
        }
        if (page == Page.CONNECTION_WORK) {
            cancelConnection()
            return
        }
        if (introducedAttempt != null) return
        if (!devicesPage(page)) {
            getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(content.windowToken, 0)
            devices(visibleNotice, reopenPeer = null)
        }
        if (service.openRequest(id)) requestActivation = null
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        // Preserve the warning and the local page, never an invitation, code or connection.
        outState.putBoolean(UNCERTAIN,
            nearbyAttempt?.let { it.approved && !it.cancellation.confirmedEnrollment } == true ||
            (introducedApproved && introducedAttempt?.confirmedEnrollment == false) ||
            resumeNotice == R.string.pairing_uncertain || visibleNotice == R.string.pairing_uncertain)
        outState.putBoolean(LOCAL_OPEN, overview != null && selectedPeer == null)
        outState.putBoolean("settingsOpen", page == Page.SETTINGS)
    }

    override fun onResume() {
        super.onResume()
        resumed = true
        if (Build.VERSION.SDK_INT >= 29) {
            BackgroundAvailabilityService.observer = backgroundObserver
            backgroundObserver.availabilityChanged(BackgroundAvailabilityService.active)
            if (!isFinishing && BackgroundAvailabilityService.active == null) {
                try { backend.startBackgroundAvailability?.invoke() }
                catch (_: RuntimeException) { showAvailabilityNotice(R.string.availability_start_failed) }
            }
        }
        updateView?.refresh()
        val notice = resumeNotice
        if (notice != null || refreshIntroducedOnResume) {
            resumeNotice = null
            refreshIntroducedOnResume = false
            devices(notice)
        }
        startServingOverview()
        startPairedLan()
        peerIps?.reload()
        resumeHardware?.invoke()
        openNotificationRequest()
    }

    override fun onPause() {
        resumed = false
        dismissPing()
        peerIps?.dismiss()
        stopPairedLan()
        stopServingOverview()
        cancelHardwareRequest()
        overview?.takeIf { selectedPeer != null }?.showPeer(R.string.paired_overview_unavailable)
        if (nearbyAttempt != null) stopNearby()
        if (page == Page.SCAN) {
            generation++
            stopScanner()
            resumeNotice = R.string.pairing_cancelled
        }

        connectionAttempt?.cancel()
        super.onPause()
    }

    override fun onDestroy() {
        if (Build.VERSION.SDK_INT >= 29 && BackgroundAvailabilityService.observer === backgroundObserver) {
            BackgroundAvailabilityService.observer = null
        }
        stopPairedLan()
        stopServingOverview()
        cancelHardwareRequest()
        addDeviceView?.close()
        stopScanner()
        nearbyAttempt?.let { stopNearby(render = false) }
        connectionAttempt?.cancel()
        generation++
        super.onDestroy()
    }

    private fun devices(notice: Int? = null, restoreLocalFocus: Boolean = false, showLocal: Boolean = false,
        restorePeerFocus: PairingPeer? = null, reopenPeer: PairingPeer? = selectedPeer, feedback: PeerFeedback? = null,
        restoreLearnedFocus: String? = null, reopenPin: String? = null) {
        layout(Page.DEVICES, R.string.pairing_devices)
        selectedPeer = null
        val header = row()
        header.addView(label(getString(R.string.pairing_devices), 27f, bold = true).apply {
            ViewCompat.setAccessibilityHeading(this, true)
        }, LinearLayout.LayoutParams(0, -2, 1f))
        val add = iconAction(header, R.drawable.ic_pairing_plus, getString(R.string.pairing_add_device)) {
            if (introducedAttempt == null) addNearby()
        }.apply {
            isEnabled = false
        }
        val local = compactRow(R.drawable.ic_device_phone, getString(R.string.this_device),
            LocalDeviceSpecs.model ?: getString(R.string.this_device_unknown), action = true).apply {
            minimumHeight = dp(58)
            setPaddingRelative(dp(5), dp(6), dp(10), dp(6))
            addView(glyph(R.drawable.ic_pairing_chevron, badge = false, size = 18).apply { rotation = -90f })
            contentDescription = getString(R.string.this_device)
            isFocusable = true
            background = overviewRowBackground()
        }
        if (restoreLocalFocus) local.requestFocus()
        visibleNotice = notice
        notice?.let { status(it) }
        val fallback = feedback?.let {
            text(getString(R.string.pairing_peer_feedback, it.peer.name, it.message)).apply {
                accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
            }
        }
        var pendingPeer = reopenPeer
        local.setOnClickListener {
            // Choosing This Device overrides the automatic reopen, even if Back precedes readback.
            pendingPeer = null
            showThisDevice(local, notice, feedback?.takeIf { fallback?.parent != null })
        }

        val paired = text(getString(R.string.pairing_loading)).apply {
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
        }
        val supported = Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q
        if (!supported) status(R.string.pairing_requires_android_10)
        val request = ++generation
        io.execute {
            val devices = try { backend.listDevices() } catch (_: Exception) { null }
            val peers = devices?.peers
            val coordinator = peers?.filter { it.networkId != emptyNetwork }?.singleOrNull()
            runOnUiThread {
                if (isFinishing || isDestroyed || page != Page.DEVICES || request != generation) return@runOnUiThread
                content.removeView(paired)
                add.isEnabled = supported && devices?.peerStoreUnavailable == false
                val peerStoreNotice = R.string.pairing_peer_list_failed.takeIf { devices?.peerStoreUnavailable == true }
                peerStoreNotice?.let { status(it) }
                var reopenOverview: (() -> Unit)? = null
                if (peers == null) status(R.string.pairing_list_failed)
                for (peer in peers.orEmpty()) {
                    val canRemove = supported && backend.unpair != null && (peer == coordinator || peer.networkId == emptyNetwork)
                    fun open(row: LinearLayout, detail: String? = null) {
                        showPairedOverview(row, peer, notice, peerStoreNotice, detail,
                            canManageRoutes = supported && peer == coordinator,
                            canReadRoutes = supported && (peer == coordinator || peer.networkId == emptyNetwork),
                            canRemove = canRemove)
                    }
                    val row = deviceRow(peer, {
                        fallback?.let(content::removeView)
                        open(it)
                    }, if (canRemove) ({ anchor ->
                        menu(anchor, R.string.pairing_remove) { confirmRemovePairing(peer) }
                    }) else null)
                    if (peer == restorePeerFocus && !row.isInTouchMode) row.requestFocus()
                    if (peer == pendingPeer || peer.fingerprint == reopenPin) reopenOverview = {
                        val detail = feedback?.takeIf { it.peer == peer }?.message
                        if (detail != null) fallback?.let(content::removeView)
                        open(row, detail)
                    }
                }
                pairedRowPins = peers.orEmpty().mapTo(hashSetOf()) { it.fingerprint }
                if (supported) {
                    pairedLanRows = LinearLayout(this).apply {
                        orientation = LinearLayout.VERTICAL
                        content.addView(this, LinearLayout.LayoutParams(-1, -2))
                    }
                    renderedLearned = null
                    renderLearnedDevices()
                    if (restoreLearnedFocus != null) pairedLanRows?.findViewWithTag<View>(restoreLearnedFocus)?.requestFocus()
                }
                if (overview == null && learnedDetail == null) reopenOverview?.invoke()
            }
        }
        if (showLocal) local.performClick()
    }

    @Suppress("DEPRECATION") // The window display on API 26–29.
    private fun showThisDevice(row: LinearLayout, notice: Int?, listFeedback: PeerFeedback?) {
        if (row.isSelected) return
        val moveFocus = row.hasFocus()
        closeOverview?.invoke()
        selectedPeer = null
        val width = resources.configuration.screenWidthDp
        val view = ThisDeviceView(this, columns = width >= 900) { closeOverview?.invoke() }
        openOverview(row, view, notice, moveFocus) {
            // On phones the original Devices row is detached. Read touch mode from the live overview.
            devices(notice, restoreLocalFocus = !view.isInTouchMode, reopenPeer = null, feedback = listFeedback)
        }
        val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) display?.mode else windowManager.defaultDisplay.mode
        localIo.execute {
            val snapshot = LocalDeviceSpecs.read(applicationContext, mode)
            runOnUiThread {
                if (!isFinishing && !isDestroyed && overview === view) view.show(snapshot)
            }
        }
    }

    private fun showPairedOverview(row: LinearLayout, peer: PairingPeer, notice: Int?, peerStoreNotice: Int?, detail: String?,
        canManageRoutes: Boolean, canReadRoutes: Boolean, canRemove: Boolean) {
        if (row.isSelected) return
        val moveFocus = row.hasFocus()
        closeOverview?.invoke()
        val width = resources.configuration.screenWidthDp
        val wide = width >= 760
        val view = ThisDeviceView(this, columns = width >= 900, peerTitle = peer.name,
            peerArt = peerIcon(peer)) { closeOverview?.invoke() }
        openOverview(row, view, notice, moveFocus) { devices(notice, restorePeerFocus = peer) }
        selectedPeer = peer
        resumeHardware = { requestHardware(peer, view) }
        val ipActions = backend.peerIps.takeIf { canReadRoutes && Build.VERSION.SDK_INT >= 29 }
        fun refreshHealth() {
            if (backend.managedHealth) foregroundOverview?.routeHealth?.retry(peer.fingerprint)
            else requestHardware(peer, view)
        }
        if (ipActions == null && (backend.managedHealth || backend.recoverOverview != null) && Build.VERSION.SDK_INT >= 29) {
            view.addRecoveryCard(::refreshHealth)
        }

        if (!wide && canRemove) {
            val options = LinearLayout(this).apply { gravity = Gravity.END }
            iconAction(options, R.drawable.ic_pairing_more, getString(R.string.pairing_device_options, peer.name)) { anchor ->
                menu(anchor, R.string.pairing_remove) { if (overview === view) confirmRemovePairing(peer) }
            }
            view.addView(options)
        }
        if (!wide || detail != null) {
            val feedback = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
            if (!wide) {
                notice?.let { status(it, container = feedback) }
                peerStoreNotice?.let { status(it, container = feedback) }
            }
            detail?.let { text(it, container = feedback).accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE }
            if (feedback.childCount != 0) view.addView(feedback)
        }
        val ping: ((View) -> Unit)? = if (canReadRoutes && Build.VERSION.SDK_INT >= 29) {
            { anchor -> showPing(peer, view, anchor) }
        } else null
        if (ipActions != null) {
            val network = view.pairedNetwork(ping, add = { anchor -> peerIps?.takeIf { overview === view }?.add(anchor) },
                refresh = { peerIps?.reload(); refreshHealth() })
            val panel = PeerIpPanel(this, network, peer, ipActions, { foregroundOverview },
                { resumed && !isFinishing && !isDestroyed && overview === view }, checkNotNull(view.addIpButton))
            peerIps = panel
            view.ipEvidence = panel::updateEvidence
            panel.reload()
            if (canManageRoutes) showConnectionTools(peer, network, legacyActions = true) { overview === view }
            requestHardware(peer, view)
            return
        }
        requestHardware(peer, view)
        val network = view.pairedNetwork(ping)
        showPeerRoutes(network, peer, if (canReadRoutes) null else emptyList(), loading = canReadRoutes)
        if (!canReadRoutes) return
        io.execute {
            val saved = try { backend.routes(peer) } catch (_: Exception) { null }
            runOnUiThread {
                if (isFinishing || isDestroyed || overview !== view) return@runOnUiThread
                if (canManageRoutes) {
                    network.removeAllViews()
                    showConnections(peer, saved, network) { overview === view }
                } else showPeerRoutes(network, peer, saved)
            }
        }
    }

    private fun showPing(peer: PairingPeer, view: ThisDeviceView, anchor: View) {
        if (!resumed || overview !== view || selectedPeer != peer || pingSheet != null) return
        lateinit var sheet: PeerPingSheet
        sheet = PeerPingSheet(this, peer.name, prepare = {
            val session = foregroundOverview?.takeIf { it.isOpen }
            if (!resumed || overview !== view || selectedPeer != peer || session == null) null
            else ({ cancel, progress -> backend.ping(peer, session, cancel, progress) })
        }, dismissed = {
            if (pingSheet === sheet) {
                pingSheet = null
                if (resumed && overview === view && anchor.isAttachedToWindow && !anchor.isInTouchMode) anchor.requestFocus()
            }
        })
        pingSheet = sheet
        sheet.show()
    }

    private fun dismissPing() {
        val sheet = pingSheet
        pingSheet = null
        sheet?.close()
    }

    private fun openOverview(row: LinearLayout, view: ThisDeviceView, notice: Int?, moveFocus: Boolean, back: () -> Unit) {
        val wide = resources.configuration.screenWidthDp >= 760
        if (!wide) {
            layout(Page.DEVICE_OVERVIEW, R.string.this_device)
            content.setPadding(0, 0, 0, 0)
            visibleNotice = notice
            closeOverview = { selectedPeer = null; back() }
        }
        overview = view
        if (wide) {
            val divider = View(this).apply { setBackgroundColor(getColor(R.color.service_divider)) }
            val pane = ScrollView(this).apply { addView(view) }
            devicesScroll.layoutParams = LinearLayout.LayoutParams(dp(290), -1)
            devicesFrame.addView(divider, LinearLayout.LayoutParams(dp(1), -1))
            devicesFrame.addView(pane, LinearLayout.LayoutParams(0, -1, 1f))
            row.isSelected = true
            closeOverview = {
                dismissPing()
                closePeerIps()
                cancelHardwareRequest()
                resumeHardware = null
                closeOverview = null
                overview = null
                selectedPeer = null
                devicesFrame.removeView(pane)
                devicesFrame.removeView(divider)
                devicesScroll.layoutParams = LinearLayout.LayoutParams(-1, -1)
                row.isSelected = false
                if (!row.isInTouchMode) row.requestFocus()
            }
        } else content.addView(view, LinearLayout.LayoutParams(-1, -2))
        if (moveFocus) view.backButton.requestFocus()
    }

    private fun startPairedLan() {
        if (Build.VERSION.SDK_INT < 29 || !resumed || !devicesPage(page) || pairedLan != null) return
        backgroundOwner?.let { service ->
            pairedLan = service.pairedLan
            learnedDevices = service.learned
            renderLearnedDevices()
            return
        }
        val start = backend.startPairedLan ?: return
        val owner = ++pairedLanGeneration
        val approval = IntroducedApproval({ attempt, challenge ->
            val decision = CompletableFuture<Boolean>()
            overviewMain.post {
                if (!currentPairedLan(owner) || !showIntroduced(attempt, challenge, decision)) {
                    decision.complete(false)
                }
            }
            attempt.await(decision)
        }, { attempt, error -> overviewMain.post { finishIntroduced(owner, attempt, error) } })
        pairedLan = start({ foregroundOverview }, { learned ->
            overviewMain.post {
                if (!currentPairedLan(owner)) return@post
                learnedDevices = learned
                renderLearnedDevices()
            }
        }, approval)
    }

    private fun showIntroduced(attempt: PairingCancellation, challenge: PairingChallenge,
        decision: CompletableFuture<Boolean>): Boolean {
        if (!currentPairedLan(pairedLanGeneration) || !hasWindowFocus() || !unlocked() || introducedDialog != null ||
            (introducedAttempt != null && introducedAttempt !== attempt) || runCatching { attempt.check() }.isFailure) return false
        introducedAttempt = attempt
        introducedDialog = codeDialog(challenge, { matched ->
            if (introducedAttempt === attempt && resumed && unlocked()) {
                introducedApproved = matched
                decision.complete(matched)
            } else attempt.cancel()
        }, { attempt.cancel() })
        return true
    }

    private fun currentPairedLan(owner: Int) = resumed && !isFinishing && !isDestroyed &&
        owner == pairedLanGeneration && devicesPage(page)

    private fun stopPairedLan() {
        pairedLanGeneration++
        introducedAttempt?.cancel()
        introducedDialog?.dismiss()
        introducedDialog = null
        if (backgroundOwner == null) pairedLan?.close()
        pairedLan = null
        learnedDevices = emptyList()
        renderLearnedDevices()
    }

    private fun devicesPage(page: Page) = page == Page.DEVICES || page == Page.DEVICE_OVERVIEW

    private fun renderLearnedDevices() {
        val devices = learnedDevices.filterNot { it.pin in pairedRowPins }
        if (devices == renderedLearned) return
        renderedLearned = devices
        pairedLanRows?.takeIf { page == Page.DEVICES }?.let { panel ->
            val focus = panel.findFocus()?.tag
            panel.removeAllViews()
            for (device in devices) learnedCard(panel, device, detail = false)
            if (focus != null) panel.findViewWithTag<View>(focus)?.requestFocus()
        }
        learnedDetail?.let { (pin, panel) ->
            val focus = panel.findFocus()?.tag
            panel.removeAllViews()
            val device = devices.singleOrNull { it.pin == pin }
            if (device == null) status(R.string.paired_lan_unverified, panel)
            else learnedCard(panel, device, detail = true)
            if (focus != null) panel.findViewWithTag<View>(focus)?.requestFocus()
        }
    }

    private fun learnedCard(panel: LinearLayout, device: LearnedPairedDevice, detail: Boolean) {
        val card = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(5), dp(5), dp(5), dp(8))
            panel.addView(this, LinearLayout.LayoutParams(-1, -2))
        }
        val heading = row(container = card)
        heading.addView(glyph(R.drawable.ic_pairing_lan, badge = true, size = 42))
        heading.addView(label(device.name, if (detail) 23f else 16f, bold = true).apply {
            setPaddingRelative(dp(11), 0, dp(6), 0)
            if (!detail) {
                tag = device.pin
                contentDescription = device.name
                isFocusable = true
                minimumHeight = dp(48)
                gravity = Gravity.CENTER_VERTICAL
                background = overviewRowBackground()
                setOnClickListener { showLearnedDevice(device.pin, hasFocus()) }
            }
        }, LinearLayout.LayoutParams(0, -2, 1f))
        if (device.verified) heading.addView(Button(this).apply {
            setText(R.string.paired_lan_pair)
            isAllCaps = false
            minimumHeight = dp(48)
            tag = "pair-${device.pin}"
            contentDescription = getString(R.string.paired_lan_pair_device, device.name)
            setOnClickListener { pairIntroduced(device.pin) }
        }, LinearLayout.LayoutParams(-2, -2))
        val info = row(container = card).apply { gravity = Gravity.TOP }
        info.addView(label(getString(if (device.verified) R.string.paired_lan_verified else R.string.paired_lan_unverified),
            13f, muted = true), LinearLayout.LayoutParams(0, -2, 1f))
        device.introducer?.let { by ->
            info.addView(label(getString(R.string.paired_lan_introducer, by), 13f, muted = true).apply {
                gravity = Gravity.END
                setPaddingRelative(dp(8), 0, 0, 0)
            }, LinearLayout.LayoutParams(0, -2, 1f))
        }
    }

    private fun showLearnedDevice(pin: String, moveFocus: Boolean) {
        closeOverview?.invoke()
        selectedPeer = null
        val wide = resources.configuration.screenWidthDp >= 760
        if (!wide) layout(Page.DEVICE_OVERVIEW, R.string.pairing_devices)
        val detail = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        val top = row(container = detail)
        val back = iconAction(top, R.drawable.ic_add_device_back, getString(R.string.pairing_back_to_devices)) { closeOverview?.invoke() }
        val body = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; detail.addView(this) }
        learnedDetail = pin to body
        if (wide) {
            val line = View(this).apply { setBackgroundColor(getColor(R.color.service_divider)) }
            val pane = ScrollView(this).apply {
                setPadding(dp(16), dp(12), dp(16), dp(12))
                addView(detail)
            }
            devicesScroll.layoutParams = LinearLayout.LayoutParams(dp(290), -1)
            devicesFrame.addView(line, LinearLayout.LayoutParams(dp(1), -1))
            devicesFrame.addView(pane, LinearLayout.LayoutParams(0, -1, 1f))
            closeOverview = {
                learnedDetail = null
                closeOverview = null
                devicesFrame.removeView(line)
                devicesFrame.removeView(pane)
                devicesScroll.layoutParams = LinearLayout.LayoutParams(-1, -1)
                if (moveFocus) pairedLanRows?.findViewWithTag<View>(pin)?.requestFocus()
            }
        } else {
            content.addView(detail)
            closeOverview = { devices(restoreLearnedFocus = pin.takeIf { !detail.isInTouchMode }) }
        }
        renderedLearned = null
        renderLearnedDevices()
        if (moveFocus) back.requestFocus()
    }

    private fun pairIntroduced(pin: String) {
        val surface = pairedLan ?: return
        if (introducedAttempt != null || learnedDevices.none { it.pin == pin && it.verified }) return
        val attempt = PairingCancellation()
        introducedAttempt = attempt
        val owner = pairedLanGeneration
        val service = backgroundOwner
        introducedIo.execute {
            val failure = try { surface.pair(pin, attempt); null } catch (error: Exception) { error }
            attempt.cancel()
            overviewMain.post {
                if (service == null) finishIntroduced(owner, attempt, failure) else service.finishRequest(attempt, failure)
            }
        }
    }

    private fun finishIntroduced(owner: Int, attempt: PairingCancellation, failure: Exception?) {
        if (introducedAttempt !== attempt) return
        introducedDialog?.dismiss()
        introducedDialog = null
        introducedAttempt = null
        introducedApproved = false
        if (requestActivation != null) overviewMain.post(::openNotificationRequest)
        val saved = attempt.confirmedEnrollment
        val notice = when {
            saved -> null
            failure is PairingUncertain -> R.string.pairing_uncertain
            failure is java.util.concurrent.CancellationException || failure is PairingDeclined -> null
            else -> R.string.paired_lan_pair_failed
        }
        val current = currentPairedLan(owner)
        if (current && notice == R.string.paired_lan_pair_failed) {
            android.widget.Toast.makeText(this, notice, android.widget.Toast.LENGTH_LONG).show()
        } else if (saved || notice == R.string.pairing_uncertain) {
            if (!resumed || !devicesPage(page) || isFinishing || isDestroyed) {
                if (notice != null) {
                    visibleNotice = notice
                    resumeNotice = notice
                } else if (!resumed && devicesPage(page)) {
                    refreshIntroducedOnResume = true
                }
                return
            }
            // Overview serving snapshots direct trust at startup. Give a newly saved peer the
            // ordinary direct-peer behavior without requiring the user to reopen Devices.
            if (backgroundOwner == null) retireOverview()
            devices(notice, reopenPeer = null, reopenPin = learnedDetail?.first.takeIf { current })
        }
    }

    private fun startServingOverview() {
        if (!resumed || Build.VERSION.SDK_INT < 29 || !devicesPage(page)) return
        backgroundOwner?.let {
            it.setForegroundDevices(true)
            foregroundOverview = it.overview
            return
        }
        if (foregroundOverview != null) return
        val serving = ForegroundOverview()
        foregroundOverview = serving
        if (networkWatch == null) {
            val watch = ++networkWatchGeneration
            networkWatch = runCatching { backend.watchOverviewNetworks {
                overviewMain.post {
                    if (watch == networkWatchGeneration && foregroundOverview != null && resumed) {
                        cancelHardwareRequest()
                        retireOverview()
                        overviewMain.postDelayed(rebindOverview, 160)
                    }
                }
            } }.getOrNull()
        }
        servingIo.execute {
            if (!serving.isOpen) return@execute
            try { backend.serveOverview(serving) } catch (_: Exception) {
                // A partial startup failure must not leave a responder running.
                serving.retire()()
            }
        }
    }

    private fun stopServingOverview() {
        networkWatchGeneration++
        overviewMain.removeCallbacks(rebindOverview)
        val service = backgroundOwner
        if (service == null) retireOverview() else {
            if (BackgroundAvailabilityService.observer === backgroundObserver) service.setForegroundDevices(false)
            foregroundOverview = null
        }
        networkWatch?.close()
        networkWatch = null
    }

    private fun retireOverview() {
        val serving = foregroundOverview ?: return
        foregroundOverview = null
        val release = serving.retire()
        servingIo.execute(release)
    }

    private fun cancelHardwareRequest() {
        healthViewGeneration++
        healthScope = null
        healthWatch?.close()
        healthWatch = null
        overview?.stopRouteCountdown()
        hardwareRequest?.cancel()
        hardwareRequest = null
        hardwareWork?.let(overviewIo::remove)
        hardwareWork = null
    }

    private fun requestHardware(peer: PairingPeer, view: ThisDeviceView) {
        if (!resumed || overview !== view || hardwareRequest != null) return
        if (Build.VERSION.SDK_INT < 29) {
            view.showPeer(R.string.paired_overview_unavailable)
            return
        }
        if (backend.managedHealth) {
            val scope = foregroundOverview?.takeIf { it.isOpen } ?: return
            if (scope === healthScope) return
            healthWatch?.close()
            healthScope = scope
            val generation = ++healthViewGeneration
            view.showPeer(R.string.paired_overview_loading)
            var wasLost = false
            var rendered: Pair<OverviewReply, SavedConnection?>? = null
            healthWatch = scope.routeHealth.watch(peer.fingerprint) { update ->
                overviewMain.post {
                    if (!resumed || isFinishing || isDestroyed || view !== overview ||
                        generation != healthViewGeneration || healthScope !== scope || foregroundOverview !== scope || !scope.isOpen) return@post
                    view.showRouteEvidence(update.evidence, update.checking, update.retryAt)
                    val reply = update.reply
                    if (reply != null) {
                        val result = reply to update.used
                        if (rendered != result) {
                            rendered = result
                            when (reply) {
                                is OverviewReply.Snapshot -> view.showPeer(R.string.paired_overview_snapshot, reply.hardware, used = update.used)
                                OverviewReply.SharingOff -> view.showPeer(R.string.paired_overview_disabled)
                                OverviewReply.InventoryUnavailable -> view.showPeer(R.string.paired_overview_inventory_unavailable, used = update.used)
                            }
                        }
                    } else if (update.lost && !wasLost) {
                        rendered = null
                        view.showPeer(R.string.paired_overview_unavailable)
                    }
                    wasLost = update.lost
                }
            }
            return
        }
        view.showPeer(R.string.paired_overview_loading)
        val request = PairingCancellation().also { hardwareRequest = it }
        val retry = { requestHardware(peer, view) }
        fun isCurrent() = resumed && !isFinishing && !isDestroyed && overview === view && hardwareRequest === request
        fun showResult(reply: OverviewReply?, used: SavedConnection?, recovery: Boolean) {
            val action = retry.takeUnless { recovery }
            when (reply) {
                is OverviewReply.Snapshot -> view.showPeer(R.string.paired_overview_snapshot, reply.hardware, used = used)
                OverviewReply.SharingOff -> view.showPeer(R.string.paired_overview_disabled, retry = action)
                OverviewReply.InventoryUnavailable -> view.showPeer(R.string.paired_overview_inventory_unavailable, retry = action, used = used)
                null -> view.showPeer(R.string.paired_overview_unavailable, retry = action)
            }
        }
        val recover = backend.recoverOverview
        val foreground = foregroundOverview
        var rendered: Pair<OverviewReply?, SavedConnection?>? = null
        var evidence = emptyList<OverviewRouteEvidence>()
        fun complete() {
            hardwareRequest = null
            hardwareWork = null
        }
        fun receive(report: OverviewRecoveryReport) {
            if (!isCurrent() || foregroundOverview !== foreground) return
            evidence = report.evidence
            view.showRouteEvidence(evidence, report.searching)
            val result = report.reply to report.used
            if ((report.reply != null || !report.searching) && rendered != result) {
                rendered = result
                showResult(report.reply, report.used, recovery = true)
            }
            if (!report.searching) complete()
        }
        fun failed() {
            if (!isCurrent()) return
            if (rendered == null) showResult(null, null, recovery = recover != null)
            if (recover != null) view.showRouteEvidence(evidence, searching = false)
            complete()
        }
        if (recover != null) view.showRouteEvidence(emptyList(), searching = true)
        val work = Runnable {
            try {
                request.check()
                if (recover != null) {
                    val session = foreground?.takeIf { it.isOpen } ?: throw ConnectionUnavailable()
                    recover(peer, session, request) { result -> runOnUiThread { receive(result) } }
                    runOnUiThread(::failed) // Covers backend termination without a final report.
                } else {
                    val reply = backend.requestOverview(peer, request)
                    runOnUiThread { if (isCurrent()) { showResult(reply, null, recovery = false); complete() } }
                }
            } catch (_: Exception) { runOnUiThread(::failed) }
        }
        hardwareWork = work
        try {
            overviewIo.execute(work)
        } catch (_: RejectedExecutionException) { failed() }
    }

    private fun addNearby() {
        if (page != Page.DEVICES || nearbyAttempt != null || !resumed) return
        layout(Page.NEARBY, R.string.pairing_add_device_title, addDevice = true)
        val session = NearbyAttempt()
        nearbyAttempt = session
        val request = generation
        fun current() = resumed && !isFinishing && !isDestroyed && page == Page.NEARBY &&
            request == generation && nearbyAttempt === session && !session.stopping

        var shown = emptyList<PeerCandidate>()
        val view = AddDeviceView(this, content,
            back = { if (nearbyAttempt == null) devices() else stopNearby() },
            showQr = { switchNearby(scan = false) }, scanQr = { switchNearby(scan = true) },
            findManual = { target ->
                val manual = ManualLanRequest(target) { result ->
                    runOnUiThread { if (current() && !session.interacting) addDeviceView?.manualUpdate(result) }
                }
                if (!current() || session.interacting || !session.manual.compareAndSet(null, manual)) {
                    addDeviceView?.manualUpdate(ManualLanStatus.UNAVAILABLE)
                }
            }) { peer ->
            val selection = NearbyLanRequest(peer) {
                runOnUiThread {
                    if (current() && !session.confirming.get()) {
                        session.interacting = false
                        addDeviceView?.selectionUnavailable(shown)
                    }
                }
            }
            if (current() && !session.interacting && peer in shown && session.selected.compareAndSet(null, selection)) {
                session.interacting = true
                addDeviceView?.lock(R.string.pairing_request_sent)
            }
        }.also { addDeviceView = it }

        io.execute {
            val message = try {
                session.cancellation.check()
                backend.addPeers({ readings, discovered ->
                    val peers = discovered.distinctBy { it.fingerprint }
                    runOnUiThread {
                        if (!current()) return@runOnUiThread
                        shown = peers
                        view.update(readings, peers)
                    }
                }, { session.selected.getAndSet(null) }, { session.manual.getAndSet(null) }, confirm@{ challenge ->
                    // Approval is for exactly one authenticated challenge, never a later request.
                    if (!session.confirming.compareAndSet(false, true)) return@confirm false
                    runOnUiThread {
                        if (!current() || session.decision.isDone) {
                            session.decision.complete(false)
                        } else {
                            session.interacting = true
                            view.lock(R.string.pairing_waiting)
                            confirmNearby(session, challenge)
                        }
                    }
                    session.decision.get(90, TimeUnit.SECONDS)
                }, session.cancellation)
                session.cancellation.check()
                when {
                    session.cancellation.confirmedEnrollment -> R.string.pairing_success
                    session.decision.getNow(false) -> R.string.pairing_uncertain
                    session.decision.isDone -> R.string.pairing_declined
                    else -> R.string.pairing_nearby_failed
                }
            } catch (_: PairingUncertain) {
                R.string.pairing_uncertain
            } catch (_: PairingDeclined) {
                R.string.pairing_declined
            } catch (_: CancellationException) {
                if (session.cancellation.confirmedEnrollment) R.string.pairing_success else R.string.pairing_cancelled
            } catch (_: SocketTimeoutException) {
                if (session.cancellation.confirmedEnrollment) R.string.pairing_success else R.string.pairing_lan_expired
            } catch (_: Exception) {
                if (session.cancellation.confirmedEnrollment) R.string.pairing_success else R.string.pairing_nearby_failed
            }
            runOnUiThread {
                if (nearbyAttempt !== session) return@runOnUiThread
                nearbyAttempt = null
                session.dismissDialog()
                refreshAvailabilityAfterEnrollment(message)
                if (!isFinishing && !isDestroyed && page == Page.NEARBY) {
                    when {
                        !resumed -> resumeNotice = message
                        session.nextQr != null && message in quietNearbyResults -> session.nextQr?.invoke()
                        message in lanEndedResults && !session.interacting && request == generation -> view.finish(
                            if (message == R.string.pairing_nearby_failed) R.string.pairing_lan_start_failed else message)
                        message == R.string.pairing_lan_expired -> devices(R.string.pairing_nearby_failed)
                        else -> devices(message)
                    }
                }
                openNotificationRequest()
            }
        }
    }

    private fun switchNearby(scan: Boolean) {
        fun startQr() {
            if (scan) {
                layout(Page.NEARBY, R.string.pairing_scan)
                requestScan()
            } else runPeerQr(null)
        }
        val session = nearbyAttempt
        if (session == null) startQr()
        else if (!session.interacting && !session.stopping) {
            session.nextQr = ::startQr
            stopNearby()
        }
    }

    private fun backFromPeerScan() {
        devices()
        addNearby()
    }

    private fun runPeerQr(scanned: PeerQr?) {
        if (!resumed || nearbyAttempt != null) { scanned?.close(); return }
        layout(Page.NEARBY, R.string.pairing_add_device)
        val session = NearbyAttempt()
        nearbyAttempt = session
        val request = generation
        fun current() = resumed && !isFinishing && !isDestroyed && generation == request && nearbyAttempt === session && !session.stopping
        window.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
        if (scanned == null) status(R.string.pairing_show_qr_help)
        val progress = status(if (scanned == null) R.string.pairing_opening_qr else R.string.pairing_request_sent)
        val qrView = if (scanned == null) ImageView(this).apply {
            contentDescription = getString(R.string.pairing_show_qr)
            scaleType = ImageView.ScaleType.FIT_CENTER
            visibility = View.GONE
            content.addView(this, LinearLayout.LayoutParams(-1, dp(270)))
        } else null
        button(R.string.pairing_cancel) { stopNearby() }
        val confirm: (PairingChallenge) -> Boolean = confirm@{ challenge ->
            if (!session.confirming.compareAndSet(false, true)) return@confirm false
            runOnUiThread {
                if (!current()) session.decision.complete(false)
                else {
                    qrView?.setImageDrawable(null)
                    qrView?.visibility = View.GONE
                    progress.setText(R.string.pairing_waiting)
                    confirmNearby(session, challenge)
                }
            }
            session.decision.get(90, TimeUnit.SECONDS)
        }
        io.execute {
            val message = try {
                session.cancellation.check()
                if (scanned == null) backend.showPeerQr({ invitation ->
                    val image = invitation?.let(::renderPairingQr)
                    runOnUiThread {
                        if (current() && !session.confirming.get() && qrView != null) {
                            qrView.setImageBitmap(image)
                            qrView.visibility = if (image != null) View.VISIBLE else View.GONE
                            progress.setText(if (image != null) R.string.pairing_show_qr_ready else R.string.pairing_waiting)
                        }
                    }
                }, confirm, session.cancellation) else backend.scanPeerQr(scanned, confirm, session.cancellation)
                R.string.pairing_success
            } catch (_: PairingUncertain) { R.string.pairing_uncertain }
            catch (_: PairingDeclined) { R.string.pairing_declined }
            catch (_: CancellationException) {
                if (session.cancellation.confirmedEnrollment) R.string.pairing_success else R.string.pairing_cancelled
            } catch (_: Exception) {
                if (session.cancellation.confirmedEnrollment) R.string.pairing_success
                else if (scanned == null) R.string.pairing_show_qr_failed else R.string.pairing_peer_scan_failed
            } finally { scanned?.close() }
            runOnUiThread {
                if (nearbyAttempt !== session) return@runOnUiThread
                nearbyAttempt = null
                session.dismissDialog()
                refreshAvailabilityAfterEnrollment(message)
                if (!isFinishing && !isDestroyed && page == Page.NEARBY) {
                    if (!resumed) resumeNotice = message else devices(message)
                }
                openNotificationRequest()
            }
        }
    }

    private fun refreshAvailabilityAfterEnrollment(message: Int) {
        if (Build.VERSION.SDK_INT >= 29 && (message == R.string.pairing_success || message == R.string.pairing_uncertain)) {
            // Reopen the durable enrollment snapshot even when the peer's acknowledgement was lost.
            BackgroundAvailabilityService.active?.refreshOverview()
        }
    }

    private fun confirmNearby(session: NearbyAttempt, challenge: PairingChallenge) {
        session.dialog = codeDialog(challenge, { approved ->
            if (nearbyAttempt === session && !session.stopping && !session.decision.isDone) {
                session.approved = approved
                session.decision.complete(approved)
            }
        }, { if (nearbyAttempt === session) stopNearby() }).also { dialog ->
            dialog.window?.decorView?.viewTreeObserver?.addOnWindowFocusChangeListener { focused ->
                if (focused) openNotificationRequest()
            }
        }
    }

    private fun codeDialog(challenge: PairingChallenge, decide: (Boolean) -> Unit, cancel: () -> Unit): AlertDialog {
        val spacedCode = challenge.code.toList().joinToString(" ")
        val prompt = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(24), dp(12), dp(24), dp(8))
            addView(label(getString(R.string.pairing_confirm_instructions, challenge.peerName), 16f))
            addView(label(spacedCode, 36f).apply {
                typeface = Typeface.MONOSPACE
                textDirection = View.TEXT_DIRECTION_LTR
                contentDescription = getString(R.string.pairing_accessible_code, spacedCode)
            })
        }
        return AlertDialog.Builder(this)
            .setTitle(R.string.pairing_confirm)
            .setView(prompt)
            .setPositiveButton(R.string.pairing_match) { _, _ -> decide(true) }
            .setNegativeButton(R.string.pairing_mismatch) { _, _ -> decide(false) }
            .setOnCancelListener { cancel() }
            .create().apply {
                window?.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
                show()
            }
    }

    private fun stopNearby(render: Boolean = true) {
        val session = nearbyAttempt ?: return
        if (session.stopping) return
        session.stopping = true
        session.selected.set(null)
        session.manual.set(null)
        session.cancellation.cancel()
        session.decision.complete(false)
        session.dismissDialog()
        // Keep this session active until the worker settles; cancellation may race a trust write.
        if (render && page == Page.NEARBY) {
            // Replace the sensitive view before clearing the screenshot flag in layout().
            content.removeAllViews()
            layout(Page.NEARBY, R.string.pairing_finishing)
        }
    }



    private fun settings() {
        val notice = visibleNotice
        layout(Page.SETTINGS, R.string.pairing_settings)
        visibleNotice = notice
        @Suppress("DEPRECATION") // PackageInfoFlags requires API 33.
        val version = packageManager.getPackageInfo(packageName, 0).versionName
        version?.let { text(getString(R.string.pairing_current_version, it)) }
        deviceAction(R.string.pairing_refresh, R.drawable.ic_pairing_refresh) { devices() }
        updateView = ServiceUpdateView(this).also { content.addView(it) }
        button(R.string.pairing_back) { devices(visibleNotice) }
    }

    private fun showAvailabilityNotice(message: Int) {
        if (resumed && !isFinishing && (devicesPage(page) || page == Page.SETTINGS)) status(message)
    }

    private fun showConnections(peer: PairingPeer, routes: List<SavedConnection>?, container: LinearLayout,
        current: () -> Boolean) {
        val header = row(container = container).apply { setPadding(0, dp(4), 0, dp(4)) }
        val heading = label(getString(R.string.connection_list), 14f, bold = true, muted = true).apply {
            ViewCompat.setAccessibilityHeading(this, true)
        }
        header.addView(heading, LinearLayout.LayoutParams(0, -2, 1f).apply { marginEnd = dp(6) })
        if (!routes.isNullOrEmpty()) {
            deviceAction(R.string.connection_test_short, R.drawable.ic_pairing_test, filled = true, header = header) {
                if (!current()) return@deviceAction
                connectionWork(peer, R.string.connection_testing) { cancel ->
                    getString(R.string.connection_verified, routeLabel(backend.check(peer, cancel)))
                }
            }.contentDescription = getString(R.string.connection_test)
        }
        if (routes != null) {
            deviceAction(R.string.connection_add_short, R.drawable.ic_pairing_plus, filled = routes.isEmpty(), header = header) {
                if (current()) manual(peer)
            }.contentDescription = getString(R.string.connection_add)
        }
        if (routes == null) {
            status(R.string.connection_list_failed, container)
        } else {
            if (routes.isEmpty()) status(R.string.connection_none, container).setTextColor(getColor(R.color.service_muted))
            for (route in routes.sortedBy { it.mode.ordinal }) {
                showRemovableRoute(peer, route, container, current)
            }
        }
        showConnectionTools(peer, container, current = current)
    }

    private fun showRemovableRoute(peer: PairingPeer, route: SavedConnection, container: LinearLayout,
        current: () -> Boolean) {
        val mode = getString(routeMode(route))
        val row = compactRow(R.drawable.ic_pairing_route, mode,
            getString(R.string.connection_endpoint, route.host, route.port), endpoint = true, container = container)
        val label = R.string.connection_remove_lan
        iconAction(row, R.drawable.ic_pairing_more, label = getString(R.string.connection_options, mode)) { anchor ->
            menu(anchor, label) { if (current()) confirmRemoveRoute(peer, route, label) }
        }
        divider(container = container)
    }

    private fun showLegacyRouteRows(peer: PairingPeer, container: LinearLayout, current: () -> Boolean): View {
        val rows = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        container.addView(rows)
        val showing = { !isFinishing && !isDestroyed && current() && rows.parent === container }
        io.execute {
            // The IP editor owns editable literals; keep other saved endpoints in the legacy tools.
            val saved = try { backend.routes(peer).filter { overviewIpAddress(it.host) == null } }
            catch (_: Exception) { null }
            runOnUiThread {
                if (!showing()) return@runOnUiThread
                if (saved == null) status(R.string.connection_list_failed, rows)
                else saved.forEach { showRemovableRoute(peer, it, rows, showing) }
            }
        }
        return rows
    }

    private fun showConnectionTools(peer: PairingPeer, container: LinearLayout, legacyActions: Boolean = false,
        current: () -> Boolean) {
        if (legacyActions || backend.reopen != null || backend.refresh != null) {
            divider(top = 8, container = container)
            val tools = deviceAction(R.string.connection_tools, R.drawable.ic_pairing_lan, disclosure = true, container = container) {}
            ViewCompat.setStateDescription(tools, getString(R.string.connection_tools_collapsed))
            val actions = mutableListOf<View>()
            tools.setOnClickListener {
                if (!current()) return@setOnClickListener
                if (actions.isEmpty()) {
                    if (legacyActions) {
                        actions += showLegacyRouteRows(peer, container, current)
                        actions += deviceAction(R.string.connection_add, container = container) { if (current()) manual(peer) }
                        actions += deviceAction(R.string.connection_test, container = container) {
                            if (current()) connectionWork(peer, R.string.connection_testing) { cancel ->
                                getString(R.string.connection_verified, routeLabel(backend.check(peer, cancel)))
                            }
                        }
                    }
                    if (backend.refresh != null) actions += deviceAction(R.string.connection_refresh, container = container) {
                        if (current()) manual(peer, refreshing = true)
                    }
                    if (backend.reopen != null) {
                        actions += deviceAction(R.string.connection_listen, container = container) {
                            if (current()) listenerForm(peer, PairingMode.LAN)
                        }

                    }
                    setDisclosureIcon(tools, expanded = true)
                    ViewCompat.setStateDescription(tools, getString(R.string.connection_tools_expanded))
                } else {
                    actions.forEach(container::removeView)
                    actions.clear()
                    setDisclosureIcon(tools, expanded = false)
                    ViewCompat.setStateDescription(tools, getString(R.string.connection_tools_collapsed))
                }
            }
        }
    }

    private fun menu(anchor: View, label: Int, action: () -> Unit) {
        PopupMenu(this, anchor, Gravity.END).apply {
            menu.add(label).setOnMenuItemClickListener { action(); true }
            show()
        }
    }

    private fun confirmRemoveRoute(peer: PairingPeer, route: SavedConnection, label: Int) {
        android.app.AlertDialog.Builder(this)
            .setTitle(label)
            .setMessage(getString(R.string.connection_remove_description, peer.name))
            .setNegativeButton(R.string.pairing_cancel, null)
            .setPositiveButton(R.string.connection_remove_action) { _, _ ->
                connectionWork(peer, R.string.connection_removing, cancellable = false) {
                    backend.remove(peer, route)
                    null
                }
            }
            .show()
    }

    private fun confirmRemovePairing(peer: PairingPeer) {
        val unpair = backend.unpair ?: return
        android.app.AlertDialog.Builder(this)
            .setTitle(getString(R.string.pairing_remove_named, peer.name))
            .setMessage(if (peer.networkId == emptyNetwork) R.string.pairing_remove_peer_description
                else R.string.pairing_remove_description)
            .setNegativeButton(R.string.pairing_cancel, null)
            .setPositiveButton(R.string.pairing_remove) { _, _ ->
                connectionWork(peer, R.string.connection_removing, cancellable = false, unpairing = true) {
                    unpair(peer)
                    null
                }
            }
            .show()
    }

    private fun routeMode(route: SavedConnection) = when (route.mode) { PairingMode.LAN -> R.string.pairing_lan }

    private fun routeLabel(route: SavedConnection) = getString(R.string.connection_route,
        getString(routeMode(route)), route.host, route.port)

    private fun listenerForm(peer: PairingPeer, mode: PairingMode) {
        val reopen = backend.reopen ?: return
        layout(Page.LISTENER_FORM, R.string.connection_listen)
        text(getString(R.string.pairing_device, peer.name))
        status(R.string.connection_listen_instructions)
        val addressError = R.string.connection_listen_address
        val field = EditText(this).apply {
            setHint(R.string.connection_listen_lan_hint)
            isSingleLine = true
            inputType = InputType.TYPE_CLASS_PHONE
            isSaveEnabled = false
        }
        content.addView(field, LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT)
        fun start(port: Int) {
            val host = field.text.toString().trim()
            val address = runCatching { PairingTarget.manual(host, "", mode).address }.getOrNull()
            if (address?.hostAddress != host) {
                field.error = getString(addressError)
                return
            }
            getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(field.windowToken, 0)
            connectionWorkWithStatus(peer, R.string.connection_listen_opening) { cancel, update ->
                try {
                    val result = reopen(peer, mode, host, port, cancel) { route ->
                        update(getString(R.string.connection_listen_ready, getString(routeMode(route)), route.host, route.port))
                    }
                    result?.let(::refreshSummary) ?: getString(R.string.connection_listen_closed)
                } catch (_: ConnectionUnavailable) {
                    cancel.check()
                    getString(R.string.connection_listen_unavailable)
                }
            }
        }
        button(R.string.connection_listen_refresh) { start(TrustedConnection.REFRESH_PORT) }
        button(R.string.connection_listen_checks) { start(AutomaticRouteSetup.PORT) }
        button(R.string.pairing_cancel) { devices() }
    }

    private fun refreshSummary(result: AutomaticRouteSetup.Exchange): String = getString(R.string.connection_refresh_result,
        refreshStatus(result.status(PairingMode.LAN)))

    private fun refreshStatus(status: AutomaticRouteSetup.Status) = getString(when (status) {
        AutomaticRouteSetup.Status.NOT_OFFERED -> R.string.connection_refresh_not_offered
        AutomaticRouteSetup.Status.UNAVAILABLE -> R.string.connection_refresh_unavailable
        AutomaticRouteSetup.Status.AUTHENTICATION_REJECTED -> R.string.connection_refresh_rejected
        AutomaticRouteSetup.Status.VERIFIED -> R.string.connection_refresh_saved
    })

    private fun connectionWork(peer: PairingPeer, title: Int, cancellable: Boolean = true, unpairing: Boolean = false,
        operation: (PairingCancellation) -> String?) =
        connectionWorkWithStatus(peer, title, cancellable, unpairing) { cancel, _ -> operation(cancel) }

    private fun connectionWorkWithStatus(peer: PairingPeer, title: Int, cancellable: Boolean = true, unpairing: Boolean = false,
        operation: (PairingCancellation, (String) -> Unit) -> String?) {
        if (page != Page.DEVICES && page != Page.DEVICE_OVERVIEW && page != Page.CONNECTION_FORM && page != Page.LISTENER_FORM) return
        val reopenPeer = if (unpairing) selectedPeer else peer
        layout(Page.CONNECTION_WORK, title)
        val request = generation
        val cancellation = PairingCancellation()
        val progress = text("").apply {
            visibility = View.GONE
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
        }
        if (cancellable) {
            connectionAttempt = cancellation
            button(R.string.pairing_cancel, ::cancelConnection)
        }
        io.execute {
            val detail = try {
                cancellation.check()
                operation(cancellation) { message -> runOnUiThread {
                    if (!isDestroyed && request == generation && connectionAttempt === cancellation &&
                        runCatching { cancellation.check() }.isSuccess) {
                        progress.text = message
                        progress.visibility = View.VISIBLE
                    }
                } }
            } catch (_: CancellationException) {
                getString(R.string.connection_cancelled)
            } catch (_: ConnectionRejected) {
                getString(R.string.connection_rejected)
            } catch (_: ConnectionUnavailable) {
                getString(R.string.connection_unavailable)
            } catch (_: Exception) {
                getString(R.string.connection_failed)
            }
            runOnUiThread {
                if (unpairing && detail == null) backgroundOwner?.refreshOverview()
                if (isDestroyed || request != generation || (cancellable && connectionAttempt !== cancellation)) return@runOnUiThread
                connectionAttempt = null
                devices(reopenPeer = reopenPeer, feedback = detail?.let { PeerFeedback(peer, it) })
                openNotificationRequest()
            }
        }
    }

    private fun cancelConnection() {
        // Keep the result callback alive. The save may already own publication or have finished.
        connectionAttempt?.cancel()
    }

    private fun requestScan() {
        if (!packageManager.hasSystemFeature(PackageManager.FEATURE_CAMERA_ANY)) {
            devices(R.string.pairing_camera_unavailable)
        } else if (ContextCompat.checkSelfPermission(this, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
            scan()
        } else {
            requestCamera.launch(Manifest.permission.CAMERA)
        }
    }

    private fun scan() {
        layout(Page.SCAN, R.string.pairing_scan)
        window.addFlags(WindowManager.LayoutParams.FLAG_SECURE)
        text(getString(R.string.pairing_peer_scan_instructions))
        val preview = PreviewView(this)
        content.addView(preview, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, dp(240)))
        val rejected = text("").apply {
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
            visibility = View.GONE
        }
        button(R.string.pairing_cancel, ::backFromPeerScan)
        val request = generation
        fun current() = !isFinishing && !isDestroyed && page == Page.SCAN && request == generation
        val camera = PairingQrScanner(this, preview, onOffer = { input ->
            if (current()) {
                val now = System.currentTimeMillis() / 1000
                val invitation = try { PeerQr.parse(input, now) } catch (_: IOException) { null }
                if (invitation != null) runPeerQr(invitation) else devices(R.string.pairing_peer_scan_failed)
            }
        }, accepts = { it.startsWith(PeerQr.PREFIX) && it.length <= PeerQr.MAX_LENGTH }, onInvalid = {
            if (current()) {
                rejected.setText(R.string.pairing_not_offer)
                rejected.visibility = View.VISIBLE
            }
        }, onFailure = { if (current()) devices(R.string.pairing_camera_unavailable) })
        scanner = camera
        camera.start()
    }

    private fun manual(coordinator: PairingPeer, refreshing: Boolean = false) {
        layout(Page.CONNECTION_FORM, if (refreshing) R.string.connection_refresh else R.string.connection_add)
        text(getString(R.string.pairing_device, coordinator.name))
        text(getString(if (refreshing) R.string.connection_refresh_instructions else R.string.connection_lan_instructions))
        val field = EditText(this).apply {
            setHint(R.string.pairing_address)
            isSingleLine = true
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
            imeOptions = EditorInfo.IME_ACTION_NEXT or EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING
            isSaveEnabled = false
        }
        content.addView(field, LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT)
        val portField = EditText(this).apply {
            id = View.generateViewId()
            setHint(R.string.pairing_port)
            isSingleLine = true
            inputType = InputType.TYPE_CLASS_NUMBER
            imeOptions = EditorInfo.IME_ACTION_GO or EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING
            isSaveEnabled = false
        }
        field.nextFocusForwardId = portField.id
        content.addView(portField, LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT)
        fun submit() {
            field.error = null
            portField.error = null
            val target = try {
                PairingTarget.manual(field.text.toString().trim(), portField.text.toString().trim(), PairingMode.LAN)
            } catch (_: PairingPortError) {
                portField.error = getString(R.string.pairing_port_error)
                return
            } catch (_: IOException) {
                field.error = getString(R.string.pairing_address_error)
                return
            }
            getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(field.windowToken, 0)
            if (refreshing && target.port == AutomaticRouteSetup.PORT) {
                portField.error = getString(R.string.connection_refresh_port)
                return
            }
            if (refreshing) connectionWork(coordinator, R.string.connection_refreshing) { cancel ->
                refreshSummary(checkNotNull(backend.refresh)(coordinator, target, cancel))
            } else connectionWork(coordinator, R.string.connection_testing) { cancel ->
                getString(R.string.connection_saved, routeLabel(backend.add(coordinator, target, cancel)))
            }
        }
        portField.setOnEditorActionListener { _, id, _ ->
            if (id == EditorInfo.IME_ACTION_GO) { submit(); true } else false
        }
        button(if (refreshing) R.string.connection_refresh_start else R.string.connection_save, ::submit)
        button(R.string.pairing_cancel) { devices() }
    }

    private fun stopScanner() {
        scanner?.close()
        scanner = null
    }

    private fun layout(next: Page, title: Int, addDevice: Boolean = false) {
        dismissPing()
        closePeerIps()
        updateView = null
        addDeviceView?.close()
        addDeviceView = null
        stopScanner()
        cancelHardwareRequest()
        resumeHardware = null
        if (!devicesPage(next)) {
            stopPairedLan()
            stopServingOverview()
        }
        pairedLanRows = null
        learnedDetail = null
        renderedLearned = null
        pairedRowPins = emptySet()
        overview = null
        closeOverview = null
        page = next
        startServingOverview()
        startPairedLan()
        visibleNotice = null
        generation++
        content = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(24), dp(20), dp(24), dp(24))
            isFocusableInTouchMode = true
        }
        val scroll = ScrollView(this).apply {
            isFillViewport = true
            addView(content)
        }
        val root = if (next == Page.DEVICES) LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            addView(scroll, LinearLayout.LayoutParams(-1, -1))
            devicesFrame = this
            devicesScroll = scroll
        } else scroll
        ViewCompat.setOnApplyWindowInsetsListener(root) { view, insets ->
            val safe = insets.getInsets(WindowInsetsCompat.Type.systemBars() or
                WindowInsetsCompat.Type.displayCutout() or WindowInsetsCompat.Type.ime())
            view.setPadding(safe.left, safe.top, safe.right, safe.bottom)
            insets
        }
        setContentView(root)
        if (next != Page.SCAN) window.clearFlags(WindowManager.LayoutParams.FLAG_SECURE)
        content.requestFocus()
        if (next == Page.DEVICES) {
            val bar = row()
            val mark = ImageView(this).apply {
                setImageResource(R.drawable.ic_clover)
                importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
            }
            bar.addView(mark, LinearLayout.LayoutParams(dp(28), dp(28)))
            bar.addView(label(getString(R.string.pairing_app_name), 16f, bold = true),
                LinearLayout.LayoutParams(0, -2, 1f).apply { marginStart = dp(9) })
            iconAction(bar, R.drawable.ic_pairing_settings, getString(R.string.pairing_settings)) { settings() }
        } else if (!addDevice && next != Page.DEVICE_OVERVIEW) {
            text(getString(R.string.pairing_app_name), size = 18f).setTypeface(null, Typeface.BOLD)
        }
        if (next != Page.DEVICES && next != Page.DEVICE_OVERVIEW && !addDevice) {
            text(getString(title), size = 27f).apply { ViewCompat.setAccessibilityHeading(this, true) }
        }
        if (next != Page.DEVICE_OVERVIEW) ViewCompat.setAccessibilityPaneTitle(content, getString(title))
    }

    private fun row(action: Boolean = false, container: LinearLayout = content) = (if (action) object : LinearLayout(this) {
        override fun onInitializeAccessibilityNodeInfo(info: AccessibilityNodeInfo) {
            super.onInitializeAccessibilityNodeInfo(info)
            info.className = Button::class.java.name
        }
    } else LinearLayout(this)).apply {
        orientation = LinearLayout.HORIZONTAL
        gravity = Gravity.CENTER_VERTICAL
        container.addView(this, LinearLayout.LayoutParams(-1, -2))
    }

    private fun label(value: String, size: Float, bold: Boolean = false, muted: Boolean = false) = TextView(this).apply {
        text = value
        textSize = size
        setTextColor(getColor(if (muted) R.color.service_muted else R.color.service_text))
        if (bold) setTypeface(null, Typeface.BOLD)
    }

    private fun glyph(res: Int, badge: Boolean, size: Int) = ImageView(this).apply {
        setImageResource(res)
        setColorFilter(getColor(R.color.service_accent))
        importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
        layoutParams = LinearLayout.LayoutParams(dp(size), dp(size))
        if (badge) {
            background = shape(12, getColor(R.color.service_tile))
            val padding = dp(if (size >= 48) 14 else 8)
            setPadding(padding, padding, padding, padding)
        }
    }

    private fun compactRow(icon: Int, title: String, subtitle: String, endpoint: Boolean = false,
        action: Boolean = false, container: LinearLayout = content): LinearLayout {
        val row = row(action, container).apply { setPadding(0, dp(6), 0, dp(6)) }
        row.addView(glyph(icon, badge = true, size = if (endpoint) 34 else 42))
        val labels = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            addView(label(title, if (endpoint) 14f else 16f, bold = true))
            addView(label(subtitle, 13f, muted = true).apply { if (endpoint) typeface = Typeface.MONOSPACE })
        }
        row.addView(labels, LinearLayout.LayoutParams(0, -2, 1f).apply { marginStart = dp(11) })
        return row
    }

    private fun showPeerRoutes(container: LinearLayout, peer: PairingPeer, routes: List<SavedConnection>?, loading: Boolean = false) {
        container.removeAllViews()
        container.addView(label(getString(R.string.pairing_peer_routes, peer.name), 14f, bold = true).apply {
            setPadding(0, dp(10), 0, dp(4))
            ViewCompat.setAccessibilityHeading(this, true)
        })
        val message = when {
            loading -> R.string.pairing_peer_routes_loading
            routes == null -> R.string.connection_list_failed
            routes.isEmpty() -> R.string.connection_none
            else -> null
        }
        if (message != null) container.addView(label(getString(message), 13f, muted = true))
        for (route in routes.orEmpty().sortedBy { it.mode.ordinal }) {
            container.addView(label(getString(routeMode(route)), 14f, bold = true).apply { setPadding(0, dp(6), 0, 0) })
            container.addView(label(getString(R.string.connection_endpoint, route.host, route.port), 13f, muted = true).apply {
                typeface = Typeface.MONOSPACE
            })
        }
    }

    private fun peerIcon(peer: PairingPeer) = if (peer.networkId == emptyNetwork) R.drawable.ic_pairing_lan else R.drawable.ic_pairing_pc

    private fun deviceRow(peer: PairingPeer, select: (LinearLayout) -> Unit, action: ((View) -> Unit)?): LinearLayout {
        val label = if (peer.networkId == emptyNetwork) R.string.pairing_peer_device else R.string.pairing_paired_pc
        val row = compactRow(peerIcon(peer), peer.name, getString(label), action = true).apply {
            contentDescription = peer.name
            isFocusable = true
            background = overviewRowBackground()
            setOnClickListener { select(this) }
        }
        if (action != null) {
            iconAction(row, R.drawable.ic_pairing_more, getString(R.string.pairing_device_options, peer.name), action)
        }
        return row
    }

    private fun overviewRowBackground(): RippleDrawable {
        val selection = StateListDrawable().apply {
            addState(intArrayOf(android.R.attr.state_selected), shape(12, getColor(R.color.service_detail_card)).apply {
                setStroke(dp(1), getColor(R.color.service_action_border))
            })
            addState(intArrayOf(), shape(12))
        }
        return RippleDrawable(ColorStateList.valueOf(0x339ECFB6), selection, shape(12, Color.WHITE))
    }

    private fun divider(top: Int = 0, container: LinearLayout = content) {
        val view = View(this).apply { setBackgroundColor(getColor(R.color.service_divider)) }
        container.addView(view, LinearLayout.LayoutParams(-1, dp(1)).apply { topMargin = dp(top) })
    }

    private fun shape(radius: Int, color: Int = Color.TRANSPARENT) = GradientDrawable().apply {
        cornerRadius = dp(radius).toFloat()
        setColor(color)
    }

    private fun setDisclosureIcon(button: Button, expanded: Boolean) {
        val start = button.compoundDrawablesRelative[0]
        val end = getDrawable(if (expanded) R.drawable.ic_pairing_chevron_up else R.drawable.ic_pairing_chevron)
            ?.apply { setBounds(0, 0, dp(18), dp(18)) }
        button.setCompoundDrawablesRelative(start, null, end, null)
    }

    private fun iconAction(parent: LinearLayout, res: Int, label: String, action: (View) -> Unit): ImageButton {
        val view = ImageButton(this).apply {
            setImageResource(res)
            setColorFilter(getColor(R.color.service_muted))
            contentDescription = label
            tooltipText = label
            val attr = TypedValue()
            theme.resolveAttribute(android.R.attr.selectableItemBackgroundBorderless, attr, true)
            setBackgroundResource(attr.resourceId)
            setOnClickListener(action)
        }
        parent.addView(view, LinearLayout.LayoutParams(dp(48), dp(48)))
        return view
    }

    private fun deviceAction(res: Int, icon: Int = 0, filled: Boolean = false, disclosure: Boolean = false,
        header: LinearLayout? = null, container: LinearLayout = content, action: () -> Unit): Button =
        deviceAction(getString(res), icon, filled, disclosure, header, container, action)

    private fun deviceAction(title: String, icon: Int = 0, filled: Boolean = false, disclosure: Boolean = false,
        header: LinearLayout? = null, container: LinearLayout = content, action: () -> Unit): Button {
        val view = Button(this).apply {
            text = title
            isAllCaps = false
            minHeight = dp(48)
            minimumHeight = dp(48)
            minWidth = if (header != null) dp(48) else 0
            minimumWidth = minWidth
            stateListAnimator = null
            textSize = 14f
            letterSpacing = 0f
            setTypeface(null, Typeface.BOLD)
            setTextColor(getColorStateList(if (filled) R.color.service_button_text else R.color.service_text_action))
            gravity = (if (disclosure) Gravity.START else Gravity.CENTER_HORIZONTAL) or Gravity.CENTER_VERTICAL
            setPaddingRelative(dp(if (disclosure) 0 else 8), dp(6), dp(8), dp(6))
            backgroundTintList = null
            val fill = if (filled) shape(12).apply {
                setColor(getColorStateList(R.color.service_button_background))
                setStroke(dp(1), getColor(R.color.service_action_border))
            } else null
            background = RippleDrawable(ColorStateList.valueOf(0x339ECFB6), fill, shape(12, Color.WHITE))
            if (icon != 0) {
                val start = getDrawable(icon)?.apply { setBounds(0, 0, dp(18), dp(18)) }
                setCompoundDrawablesRelative(start, null, null, null)
                compoundDrawableTintList = getColorStateList(R.color.service_text_action)
                compoundDrawablePadding = dp(7)
                if (disclosure) setDisclosureIcon(this, expanded = false)
            }
            setOnClickListener { action() }
        }
        (header ?: container).addView(view, LinearLayout.LayoutParams(if (header != null) -2 else -1, -2).apply {
            if (header != null && header.childCount > 1) marginStart = dp(4)
        })
        return view
    }

    private fun text(value: String, size: Float = 16f, container: LinearLayout = content) = TextView(this).apply {
        text = value
        setTextColor(getColor(R.color.service_text))
        textSize = size
        setPadding(0, 0, 0, dp(12))
        container.addView(this)
    }

    private fun status(res: Int, container: LinearLayout = content) = text(getString(res), container = container).apply {
        accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
    }

    private fun button(res: Int, action: () -> Unit) = Button(this).apply {
        setText(res)
        isAllCaps = false
        minHeight = dp(48)
        setOnClickListener { action() }
        content.addView(this, LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT)
    }

    private fun closePeerIps() {
        peerIps?.close()
        peerIps = null
    }

    private fun dp(value: Int) = (value * resources.displayMetrics.density + .5f).toInt()

    private class NearbyAttempt {
        val cancellation = PairingCancellation()
        val decision = CompletableFuture<Boolean>()
        val confirming = AtomicBoolean()
        val selected = AtomicReference<NearbyLanRequest?>()
        val manual = AtomicReference<ManualLanRequest?>()
        var dialog: AlertDialog? = null
        var interacting = false
        var approved = false
        var stopping = false
        var nextQr: (() -> Unit)? = null

        fun dismissDialog() {
            dialog?.dismiss()
            dialog = null
        }
    }

    internal companion object {
        private const val UNCERTAIN = "pairingUnconfirmed"
        private const val LOCAL_OPEN = "localDeviceOpen"
        private val io = Executors.newSingleThreadExecutor()
        private val localIo = Executors.newSingleThreadExecutor()
        private val servingIo = ForegroundOverview.servingIo
        private val introducedIo = Executors.newSingleThreadExecutor()
        private val overviewIo = ThreadPoolExecutor(2, 2, 30, TimeUnit.SECONDS, ArrayBlockingQueue(1))
            .apply { allowCoreThreadTimeOut(true) }
        private val lanEndedResults = setOf(R.string.pairing_nearby_failed, R.string.pairing_lan_expired)
        private val quietNearbyResults = lanEndedResults + R.string.pairing_cancelled
        internal val productionBackend: (Context) -> PairingBackend = { context ->
            val pairing = AndroidPairing(context)
            PairingBackend(pairing::list, pairing::routes, pairing::addConnection,
                pairing::removeConnection, pairing::checkConnection, pairing::removePairing,
                reopen = pairing::reopenTrusted, refresh = pairing::refreshRoutes, addPeers = pairing::addPeers,
                listDevices = pairing::listDevices,
                showPeerQr = pairing::showPeerQr, scanPeerQr = pairing::scanPeerQr,
                managedHealth = true, ping = pairing::ping,
                peerIps = PeerIpActions(pairing::peerIps, pairing::changePeerIp),
                watchOverviewNetworks = pairing::watchOverviewNetworks,
                startPairedLan = { overview, changed, approval ->
                    if (Build.VERSION.SDK_INT >= 29) AndroidPairedLan(context.applicationContext, overview, changed, approval) else null
                }, serveOverview = { surface ->
                    pairing.serveOverviews(surface) { runCatching { LocalDeviceSpecs.readShareable(context) }.getOrNull() }
                }, startBackgroundAvailability = { BackgroundAvailabilityService.startFromVisibleActivity(context) })
        }
        // Instrumentation in the same process can replace only the worker, not the UI.
        @Volatile internal var backendFactory = productionBackend
    }
}

private typealias ReopenListener = (PairingPeer, PairingMode, String, Int, PairingCancellation, (SavedConnection) -> Unit) -> AutomaticRouteSetup.Exchange?
private typealias AddPeers = ((LanDiscoverySnapshot, List<PeerCandidate>) -> Unit, () -> NearbyLanRequest?,
    () -> ManualLanRequest?, (PairingChallenge) -> Boolean, PairingCancellation) -> Unit

internal class PairingBackend(
    list: () -> List<PairingPeer>,
    val routes: (PairingPeer) -> List<SavedConnection> = { emptyList() },
    val add: (PairingPeer, PairingTarget, PairingCancellation) -> SavedConnection = { _, _, _ -> error("No add backend") },
    val remove: (PairingPeer, SavedConnection) -> Unit = { _, _ -> error("No remove backend") },
    val check: (PairingPeer, PairingCancellation) -> SavedConnection = { _, _ -> error("No check backend") },
    val unpair: ((PairingPeer) -> Unit)? = null,
    val reopen: ReopenListener? = null,
    val refresh: ((PairingPeer, PairingTarget, PairingCancellation) -> AutomaticRouteSetup.Exchange)? = null,
    val addPeers: AddPeers = { _, _, _, _, cancellation -> cancellation.await(CompletableFuture<Unit>()) },
    val listDevices: () -> PairingDevices = { PairingDevices(list()) },

    val showPeerQr: ((String?) -> Unit, (PairingChallenge) -> Boolean, PairingCancellation) -> Unit = { _, _, _ -> error("No QR backend") },
    val scanPeerQr: (PeerQr, (PairingChallenge) -> Boolean, PairingCancellation) -> Unit = { _, _, _ -> error("No QR backend") },
    val requestOverview: (PairingPeer, PairingCancellation) -> OverviewReply = { _, _ -> throw ConnectionUnavailable() },
    val serveOverview: (ForegroundOverview) -> Unit = {},
    val recoverOverview: ((PairingPeer, ForegroundOverview, PairingCancellation, (OverviewRecoveryReport) -> Unit) -> Unit)? = null,
    val managedHealth: Boolean = false,
    val ping: (PairingPeer, ForegroundOverview, PairingCancellation, (PingProgress) -> Unit) -> Unit =
        { _, _, _, progress -> progress(PingProgress(emptyList(), PingStatus.NO_ROUTE)) },
    val watchOverviewNetworks: (() -> Unit) -> AutoCloseable = { AutoCloseable {} },
    val startPairedLan: ((() -> ForegroundOverview?, (List<LearnedPairedDevice>) -> Unit, IntroducedApproval) -> PairedLanSurface?)? = null,
    val startBackgroundAvailability: (() -> Unit)? = null,
    val peerIps: PeerIpActions? = null,
)

internal fun renderPairingQr(invitation: String): Bitmap {
    val matrix = QRCodeWriter().encode(invitation, BarcodeFormat.QR_CODE, 512, 512)
    val pixels = IntArray(matrix.width * matrix.height) { index ->
        if (matrix[index % matrix.width, index / matrix.width]) Color.BLACK else Color.WHITE
    }
    return Bitmap.createBitmap(pixels, matrix.width, matrix.height, Bitmap.Config.ARGB_8888)
}
