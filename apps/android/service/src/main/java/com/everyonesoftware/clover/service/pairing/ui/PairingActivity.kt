package com.everyonesoftware.clover.service.pairing.ui

import android.Manifest
import android.app.AlertDialog
import android.content.Context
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
import android.widget.RadioButton
import android.widget.RadioGroup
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
import com.everyonesoftware.clover.service.pairing.AndroidPairing
import com.everyonesoftware.clover.service.pairing.AutomaticRouteSetup
import com.everyonesoftware.clover.service.pairing.ConnectionRejected
import com.everyonesoftware.clover.service.pairing.ConnectionUnavailable
import com.everyonesoftware.clover.service.pairing.PairingCancellation
import com.everyonesoftware.clover.service.pairing.PairingChallenge
import com.everyonesoftware.clover.service.pairing.PairingDeclined
import com.everyonesoftware.clover.service.pairing.PairingDevices
import com.everyonesoftware.clover.service.pairing.PairingMode
import com.everyonesoftware.clover.service.pairing.PairingPeer
import com.everyonesoftware.clover.service.pairing.PairingPortError
import com.everyonesoftware.clover.service.pairing.PairingTarget
import com.everyonesoftware.clover.service.pairing.PairingUncertain
import com.everyonesoftware.clover.service.pairing.LanDiscoverySnapshot
import com.everyonesoftware.clover.service.pairing.ManualLanRequest
import com.everyonesoftware.clover.service.pairing.ManualLanStatus
import com.everyonesoftware.clover.service.pairing.NearbyLanRequest
import com.everyonesoftware.clover.service.pairing.PeerCandidate
import com.everyonesoftware.clover.service.pairing.PeerQr
import com.everyonesoftware.clover.service.pairing.SavedConnection
import com.everyonesoftware.clover.service.pairing.TrustedConnection
import com.everyonesoftware.clover.service.pairing.emptyNetwork
import com.google.zxing.BarcodeFormat
import com.google.zxing.qrcode.QRCodeWriter
import java.io.IOException
import java.net.SocketTimeoutException
import java.util.concurrent.CancellationException
import java.util.concurrent.CompletableFuture
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

class PairingActivity : ComponentActivity() {
    private enum class Page { DEVICES, THIS_DEVICE, SETTINGS, NEARBY, SCAN, CONNECTION_FORM, CONNECTION_WORK, LISTENER_FORM }

    private lateinit var backend: PairingBackend
    private lateinit var content: LinearLayout
    private var page = Page.DEVICES
    private var generation = 0
    private var scanner: PairingQrScanner? = null
    private var nearbyAttempt: NearbyAttempt? = null
    private var addDeviceView: AddDeviceView? = null
    private var resumed = false
    private var connectionAttempt: PairingCancellation? = null
    private var resumeNotice: Int? = null
    private var visibleNotice: Int? = null
    private lateinit var devicesFrame: LinearLayout
    private lateinit var devicesScroll: ScrollView
    private var localView: ThisDeviceView? = null
    private var closeLocal: (() -> Unit)? = null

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
                    Page.DEVICES -> closeLocal?.invoke() ?: finish()
                    Page.THIS_DEVICE -> closeLocal?.invoke()
                    Page.SETTINGS -> devices(visibleNotice)
                    Page.NEARBY -> if (nearbyAttempt == null) devices() else stopNearby()
                    Page.SCAN -> backFromPeerScan()
                    Page.CONNECTION_WORK -> cancelConnection()
                    else -> devices()
                }
            }
        })
        // This exported launcher never consumes intent data, extras or restored secrets.
        devices(if (savedInstanceState?.getBoolean(UNCERTAIN) == true) R.string.pairing_uncertain else null,
            showLocal = savedInstanceState?.getBoolean(LOCAL_OPEN) == true)
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        // Preserve the warning and the local page, never an invitation, code or connection.
        outState.putBoolean(UNCERTAIN,
            nearbyAttempt?.let { it.approved && !it.cancellation.confirmedEnrollment } == true ||
            resumeNotice == R.string.pairing_uncertain || visibleNotice == R.string.pairing_uncertain)
        outState.putBoolean(LOCAL_OPEN, localView != null)
    }

    override fun onResume() {
        super.onResume()
        resumed = true
        resumeNotice?.let { notice ->
            resumeNotice = null
            devices(notice)
        }
    }

    override fun onPause() {
        resumed = false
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
        addDeviceView?.close()
        stopScanner()
        nearbyAttempt?.let { stopNearby(render = false) }
        connectionAttempt?.cancel()
        generation++
        super.onDestroy()
    }

    private fun devices(notice: Int? = null, detail: String? = null, restoreLocalFocus: Boolean = false,
        showLocal: Boolean = false) {
        layout(Page.DEVICES, R.string.pairing_devices)
        val header = row()
        header.addView(label(getString(R.string.pairing_devices), 27f, bold = true).apply {
            ViewCompat.setAccessibilityHeading(this, true)
        }, LinearLayout.LayoutParams(0, -2, 1f))
        val add = iconAction(header, R.drawable.ic_pairing_plus, getString(R.string.pairing_add_device)) { addNearby() }.apply {
            isEnabled = false
        }
        val local = compactRow(R.drawable.ic_device_phone, getString(R.string.this_device),
            LocalDeviceSpecs.model ?: getString(R.string.this_device_unknown), action = true).apply {
            minimumHeight = dp(58)
            setPaddingRelative(dp(5), dp(6), dp(10), dp(6))
            addView(glyph(R.drawable.ic_pairing_chevron, badge = false, size = 18).apply { rotation = -90f })
            contentDescription = getString(R.string.this_device)
            isFocusable = true
            val selection = StateListDrawable().apply {
                addState(intArrayOf(android.R.attr.state_selected), shape(12, getColor(R.color.service_detail_card)).apply {
                    setStroke(dp(1), getColor(R.color.service_action_border))
                })
                addState(intArrayOf(), shape(12))
            }
            background = RippleDrawable(ColorStateList.valueOf(0x339ECFB6), selection, shape(12, Color.WHITE))
            setOnClickListener { showThisDevice(this, notice, detail) }
        }
        if (restoreLocalFocus) local.requestFocus()
        visibleNotice = notice
        notice?.let { status(it) }
        detail?.let { text(it).accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE }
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
            val routes = if (supported && coordinator != null) {
                try { backend.routes(coordinator) } catch (_: Exception) { null }
            } else null
            runOnUiThread {
                if (isFinishing || isDestroyed || page != Page.DEVICES || request != generation) return@runOnUiThread
                content.removeView(paired)
                add.isEnabled = supported && devices?.peerStoreUnavailable == false
                if (devices?.peerStoreUnavailable == true) status(R.string.pairing_peer_list_failed)
                when {
                    peers == null -> status(R.string.pairing_list_failed)
                    peers.isNotEmpty() -> {
                        val peerRoutes = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
                        var selection = 0
                        for (peer in peers) {
                            val canRemove = supported && backend.unpair != null && (peer == coordinator || peer.networkId == emptyNetwork)
                            val selectPeer: (() -> Unit)? = if (supported && peer.networkId == emptyNetwork) ({
                                closeLocal?.invoke()
                                val selected = ++selection
                                showPeerRoutes(peerRoutes, peer, null, loading = true)
                                io.execute {
                                    val saved = try { backend.routes(peer) } catch (_: Exception) { null }
                                    runOnUiThread {
                                        if (!isFinishing && !isDestroyed && page == Page.DEVICES &&
                                            request == generation && selected == selection) {
                                            showPeerRoutes(peerRoutes, peer, saved)
                                        }
                                    }
                                }
                            }) else null
                            deviceRow(peer, selectPeer, if (canRemove) ({ anchor ->
                                menu(anchor, R.string.pairing_remove) { confirmRemovePairing(peer) }
                            }) else null)
                        }
                        content.addView(peerRoutes, LinearLayout.LayoutParams(-1, -2))
                        if (supported && coordinator != null) showConnections(coordinator, routes)
                    }
                }
            }
        }
        if (showLocal) local.performClick()
    }

    @Suppress("DEPRECATION") // The window display on API 26–29.
    private fun showThisDevice(row: LinearLayout, notice: Int?, detail: String?) {
        if (localView != null) return
        val width = resources.configuration.screenWidthDp
        val wide = width >= 760
        val moveFocus = row.hasFocus()
        if (!wide) {
            layout(Page.THIS_DEVICE, R.string.this_device)
            content.setPadding(0, 0, 0, 0)
            visibleNotice = notice
            closeLocal = { devices(notice, detail, restoreLocalFocus = !content.isInTouchMode) }
        }
        val view = ThisDeviceView(this, columns = wide && width >= 900) { closeLocal?.invoke() }
        localView = view
        if (wide) {
            val divider = View(this).apply { setBackgroundColor(getColor(R.color.service_divider)) }
            val pane = ScrollView(this).apply { addView(view) }
            devicesScroll.layoutParams = LinearLayout.LayoutParams(dp(290), -1)
            devicesFrame.addView(divider, LinearLayout.LayoutParams(dp(1), -1))
            devicesFrame.addView(pane, LinearLayout.LayoutParams(0, -1, 1f))
            row.isSelected = true
            closeLocal = {
                closeLocal = null
                localView = null
                devicesFrame.removeView(pane)
                devicesFrame.removeView(divider)
                devicesScroll.layoutParams = LinearLayout.LayoutParams(-1, -1)
                row.isSelected = false
                if (!row.isInTouchMode) row.requestFocus()
            }
        } else content.addView(view, LinearLayout.LayoutParams(-1, -2))
        if (moveFocus) view.backButton.requestFocus()
        val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) display?.mode else windowManager.defaultDisplay.mode
        localIo.execute {
            val snapshot = LocalDeviceSpecs.read(applicationContext, mode)
            runOnUiThread {
                if (!isFinishing && !isDestroyed && localView === view) view.show(snapshot)
            }
        }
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
                if (isFinishing || isDestroyed || page != Page.NEARBY) return@runOnUiThread
                when {
                    !resumed -> resumeNotice = message
                    session.nextQr != null && message in quietNearbyResults -> session.nextQr?.invoke()
                    message in lanEndedResults && !session.interacting && request == generation -> view.finish(
                        if (message == R.string.pairing_nearby_failed) R.string.pairing_lan_start_failed else message)
                    message == R.string.pairing_lan_expired -> devices(R.string.pairing_nearby_failed)
                    else -> devices(message)
                }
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
                if (!isFinishing && !isDestroyed && page == Page.NEARBY) {
                    if (!resumed) resumeNotice = message else devices(message)
                }
            }
        }
    }

    private fun confirmNearby(session: NearbyAttempt, challenge: PairingChallenge) {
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
        fun decide(approved: Boolean) {
            if (nearbyAttempt !== session || session.stopping || session.decision.isDone) return
            session.approved = approved
            session.decision.complete(approved)
        }
        session.dialog = AlertDialog.Builder(this)
            .setTitle(R.string.pairing_confirm)
            .setView(prompt)
            .setPositiveButton(R.string.pairing_match) { _, _ -> decide(true) }
            .setNegativeButton(R.string.pairing_mismatch) { _, _ -> decide(false) }
            .setOnCancelListener { if (nearbyAttempt === session) stopNearby() }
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
        button(R.string.pairing_back) { devices(visibleNotice) }
    }

    private fun showConnections(peer: PairingPeer, routes: List<SavedConnection>?) {
        divider(top = 10)
        val header = row().apply { setPadding(0, dp(4), 0, dp(4)) }
        val heading = label(getString(R.string.connection_list), 14f, bold = true, muted = true).apply {
            ViewCompat.setAccessibilityHeading(this, true)
        }
        header.addView(heading, LinearLayout.LayoutParams(0, -2, 1f).apply { marginEnd = dp(6) })
        if (!routes.isNullOrEmpty()) {
            deviceAction(R.string.connection_test_short, R.drawable.ic_pairing_test, filled = true, header = header) {
                connectionWork(R.string.connection_testing) { cancel ->
                    getString(R.string.connection_verified, routeLabel(backend.check(peer, cancel)))
                }
            }.contentDescription = getString(R.string.connection_test)
        }
        if (routes != null) {
            deviceAction(R.string.connection_add_short, R.drawable.ic_pairing_plus, filled = routes.isEmpty(), header = header) {
                manual(peer)
            }.contentDescription = getString(R.string.connection_add)
        }
        if (routes == null) {
            status(R.string.connection_list_failed)
        } else {
            if (routes.isEmpty()) status(R.string.connection_none).setTextColor(getColor(R.color.service_muted))
            for (route in routes.sortedBy { it.mode.ordinal }) {
                val row = compactRow(R.drawable.ic_pairing_route, getString(routeMode(route)),
                    getString(R.string.connection_endpoint, route.host, route.port), endpoint = true)
                val label = if (route.mode == PairingMode.LAN) R.string.connection_remove_lan else R.string.connection_remove_tailscale
                iconAction(row, R.drawable.ic_pairing_more, label = getString(R.string.connection_options, getString(routeMode(route)))) { anchor ->
                    menu(anchor, label) { confirmRemoveRoute(peer, route, label) }
                }
                divider()
            }
        }
        if (backend.reopen != null || backend.refresh != null) {
            divider(top = 8)
            val tools = deviceAction(R.string.connection_tools, R.drawable.ic_pairing_lan, disclosure = true) {}
            ViewCompat.setStateDescription(tools, getString(R.string.connection_tools_collapsed))
            val actions = mutableListOf<Button>()
            tools.setOnClickListener {
                if (actions.isEmpty()) {
                    if (backend.refresh != null) actions += deviceAction(R.string.connection_refresh) { manual(peer, refreshing = true) }
                    if (backend.reopen != null) {
                        actions += deviceAction(R.string.connection_listen) { listenerForm(peer, PairingMode.LAN) }
                        actions += deviceAction(R.string.connection_listen_tailscale) { listenerForm(peer, PairingMode.TAILSCALE) }
                    }
                    setDisclosureIcon(tools, expanded = true)
                    ViewCompat.setStateDescription(tools, getString(R.string.connection_tools_expanded))
                } else {
                    actions.forEach(content::removeView)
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
                connectionWork(R.string.connection_removing, cancellable = false) {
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
                connectionWork(R.string.connection_removing, cancellable = false) {
                    unpair(peer)
                    null
                }
            }
            .show()
    }

    private fun routeMode(route: SavedConnection) = if (route.mode == PairingMode.LAN) R.string.pairing_lan else R.string.pairing_tailscale

    private fun routeLabel(route: SavedConnection) = getString(R.string.connection_route,
        getString(routeMode(route)), route.host, route.port)

    private fun listenerForm(peer: PairingPeer, mode: PairingMode) {
        val reopen = backend.reopen ?: return
        val tailscale = mode == PairingMode.TAILSCALE
        layout(Page.LISTENER_FORM, if (tailscale) R.string.connection_listen_tailscale else R.string.connection_listen)
        text(getString(R.string.pairing_device, peer.name))
        status(if (tailscale) R.string.connection_listen_tailscale_instructions else R.string.connection_listen_instructions)
        val addressError = if (tailscale) R.string.connection_listen_tailscale_address else R.string.connection_listen_address
        val field = EditText(this).apply {
            setHint(if (tailscale) R.string.connection_listen_tailscale_hint else R.string.connection_listen_lan_hint)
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
            connectionWorkWithStatus(R.string.connection_listen_opening) { cancel, update ->
                try {
                    val result = reopen(peer, mode, host, port, cancel) { route ->
                        update(getString(R.string.connection_listen_ready, getString(routeMode(route)), route.host, route.port))
                    }
                    result?.let(::refreshSummary) ?: getString(R.string.connection_listen_closed)
                } catch (_: ConnectionUnavailable) {
                    cancel.check()
                    getString(if (tailscale) R.string.connection_listen_tailscale_unavailable else R.string.connection_listen_unavailable)
                }
            }
        }
        button(R.string.connection_listen_refresh) { start(TrustedConnection.REFRESH_PORT) }
        button(R.string.connection_listen_checks) { start(AutomaticRouteSetup.PORT) }
        button(R.string.pairing_cancel) { devices() }
    }

    private fun refreshSummary(result: AutomaticRouteSetup.Exchange): String = getString(R.string.connection_refresh_result,
        refreshStatus(result.status(PairingMode.LAN)), refreshStatus(result.status(PairingMode.TAILSCALE)))

    private fun refreshStatus(status: AutomaticRouteSetup.Status) = getString(when (status) {
        AutomaticRouteSetup.Status.NOT_OFFERED -> R.string.connection_refresh_not_offered
        AutomaticRouteSetup.Status.UNAVAILABLE -> R.string.connection_refresh_unavailable
        AutomaticRouteSetup.Status.AUTHENTICATION_REJECTED -> R.string.connection_refresh_rejected
        AutomaticRouteSetup.Status.VERIFIED -> R.string.connection_refresh_saved
    })

    private fun connectionWork(title: Int, cancellable: Boolean = true, operation: (PairingCancellation) -> String?) =
        connectionWorkWithStatus(title, cancellable) { cancel, _ -> operation(cancel) }

    private fun connectionWorkWithStatus(title: Int, cancellable: Boolean = true,
        operation: (PairingCancellation, (String) -> Unit) -> String?) {
        if (page != Page.DEVICES && page != Page.CONNECTION_FORM && page != Page.LISTENER_FORM) return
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
                if (isDestroyed || request != generation || (cancellable && connectionAttempt !== cancellation)) return@runOnUiThread
                connectionAttempt = null
                devices(detail = detail)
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
        fun instructionsFor(tailscale: Boolean) = when {
            refreshing && tailscale -> R.string.connection_refresh_tailscale_instructions
            refreshing -> R.string.connection_refresh_instructions
            tailscale -> R.string.connection_tailscale_instructions
            else -> R.string.connection_lan_instructions
        }
        val choices = RadioGroup(this)
        fun choice(label: Int) = RadioButton(this).apply {
            id = View.generateViewId()
            setText(label)
            minHeight = dp(48)
            choices.addView(this)
        }
        val lan = choice(R.string.pairing_lan)
        val tailscale = choice(R.string.pairing_tailscale)
        content.addView(choices)
        choices.check(lan.id)
        val instructions = text(getString(instructionsFor(false)))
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
        choices.setOnCheckedChangeListener { _, selected ->
            instructions.setText(instructionsFor(selected == tailscale.id))
            field.error = null
            portField.error = null
        }
        fun submit() {
            val mode = if (choices.checkedRadioButtonId == tailscale.id) PairingMode.TAILSCALE else PairingMode.LAN
            field.error = null
            portField.error = null
            val target = try {
                PairingTarget.manual(field.text.toString().trim(), portField.text.toString().trim(), mode)
            } catch (_: PairingPortError) {
                portField.error = getString(R.string.pairing_port_error)
                return
            } catch (_: IOException) {
                field.error = getString(if (mode == PairingMode.TAILSCALE) R.string.pairing_tailscale_address_error
                    else R.string.pairing_address_error)
                return
            }
            getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(field.windowToken, 0)
            if (refreshing && target.port == AutomaticRouteSetup.PORT) {
                portField.error = getString(R.string.connection_refresh_port)
                return
            }
            if (refreshing) connectionWork(R.string.connection_refreshing) { cancel ->
                refreshSummary(checkNotNull(backend.refresh)(coordinator, target, cancel))
            } else connectionWork(R.string.connection_testing) { cancel ->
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
        addDeviceView?.close()
        addDeviceView = null
        stopScanner()
        localView = null
        closeLocal = null
        page = next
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
        } else if (!addDevice && next != Page.THIS_DEVICE) {
            text(getString(R.string.pairing_app_name), size = 18f).setTypeface(null, Typeface.BOLD)
        }
        if (next != Page.DEVICES && next != Page.THIS_DEVICE && !addDevice) {
            text(getString(title), size = 27f).apply { ViewCompat.setAccessibilityHeading(this, true) }
        }
        if (next != Page.THIS_DEVICE) ViewCompat.setAccessibilityPaneTitle(content, getString(title))
    }

    private fun row(action: Boolean = false) = (if (action) object : LinearLayout(this) {
        override fun onInitializeAccessibilityNodeInfo(info: AccessibilityNodeInfo) {
            super.onInitializeAccessibilityNodeInfo(info)
            info.className = Button::class.java.name
        }
    } else LinearLayout(this)).apply {
        orientation = LinearLayout.HORIZONTAL
        gravity = Gravity.CENTER_VERTICAL
        content.addView(this, LinearLayout.LayoutParams(-1, -2))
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
        action: Boolean = false): LinearLayout {
        val row = row(action).apply { setPadding(0, dp(6), 0, dp(6)) }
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

    private fun deviceRow(peer: PairingPeer, select: (() -> Unit)?, action: ((View) -> Unit)?) {
        val isNearbyPeer = peer.networkId == emptyNetwork
        val label = if (isNearbyPeer) R.string.pairing_peer_device else R.string.pairing_paired_pc
        val row = compactRow(if (isNearbyPeer) R.drawable.ic_pairing_lan else R.drawable.ic_pairing_pc, peer.name, getString(label))
        if (select != null) row.apply {
            contentDescription = peer.name
            isFocusable = true
            background = RippleDrawable(ColorStateList.valueOf(0x339ECFB6), null, shape(12, Color.WHITE))
            setOnClickListener { select() }
        }
        if (action != null) {
            iconAction(row, R.drawable.ic_pairing_more, getString(R.string.pairing_device_options, peer.name), action)
        }
    }

    private fun divider(top: Int = 0) {
        val view = View(this).apply { setBackgroundColor(getColor(R.color.service_divider)) }
        content.addView(view, LinearLayout.LayoutParams(-1, dp(1)).apply { topMargin = dp(top) })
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
        header: LinearLayout? = null, action: () -> Unit): Button =
        deviceAction(getString(res), icon, filled, disclosure, header, action = action)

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

    private fun text(value: String, size: Float = 16f) = TextView(this).apply {
        text = value
        setTextColor(getColor(R.color.service_text))
        textSize = size
        setPadding(0, 0, 0, dp(12))
        content.addView(this)
    }

    private fun status(res: Int) = text(getString(res)).apply {
        accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
    }

    private fun button(res: Int, action: () -> Unit) = Button(this).apply {
        setText(res)
        isAllCaps = false
        minHeight = dp(48)
        setOnClickListener { action() }
        content.addView(this, LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT)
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
        private val lanEndedResults = setOf(R.string.pairing_nearby_failed, R.string.pairing_lan_expired)
        private val quietNearbyResults = lanEndedResults + R.string.pairing_cancelled
        internal val productionBackend: (Context) -> PairingBackend = { context ->
            val pairing = AndroidPairing(context)
            PairingBackend(pairing::list, pairing::routes, pairing::addConnection,
                pairing::removeConnection, pairing::checkConnection, pairing::removePairing,
                reopen = pairing::reopenTrusted, refresh = pairing::refreshRoutes, addPeers = pairing::addPeers,
                listDevices = pairing::listDevices,
                showPeerQr = pairing::showPeerQr, scanPeerQr = pairing::scanPeerQr)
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
)

internal fun renderPairingQr(invitation: String): Bitmap {
    val matrix = QRCodeWriter().encode(invitation, BarcodeFormat.QR_CODE, 512, 512)
    val pixels = IntArray(matrix.width * matrix.height) { index ->
        if (matrix[index % matrix.width, index / matrix.width]) Color.BLACK else Color.WHITE
    }
    return Bitmap.createBitmap(pixels, matrix.width, matrix.height, Bitmap.Config.ARGB_8888)
}
