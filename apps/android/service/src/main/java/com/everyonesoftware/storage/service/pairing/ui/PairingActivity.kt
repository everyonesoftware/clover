package com.everyonesoftware.storage.service.pairing.ui

import android.Manifest
import android.content.Context
import android.content.res.ColorStateList
import android.content.pm.PackageManager
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
import android.os.Build
import android.os.Bundle
import android.text.InputType
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.WindowManager
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.Button
import android.widget.EditText
import android.widget.ImageView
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
import com.everyonesoftware.storage.service.R
import com.everyonesoftware.storage.service.pairing.AndroidPairing
import com.everyonesoftware.storage.service.pairing.AutomaticRouteSetup
import com.everyonesoftware.storage.service.pairing.ConnectionRejected
import com.everyonesoftware.storage.service.pairing.ConnectionUnavailable
import com.everyonesoftware.storage.service.pairing.PairingCancellation
import com.everyonesoftware.storage.service.pairing.PairingChallenge
import com.everyonesoftware.storage.service.pairing.PairingDeclined
import com.everyonesoftware.storage.service.pairing.PairingMode
import com.everyonesoftware.storage.service.pairing.PairingPeer
import com.everyonesoftware.storage.service.pairing.PairingPortError
import com.everyonesoftware.storage.service.pairing.PairingTarget
import com.everyonesoftware.storage.service.pairing.PairingUncertain
import com.everyonesoftware.storage.service.pairing.PairingOutcome
import com.everyonesoftware.storage.service.pairing.SavedConnection
import com.everyonesoftware.storage.service.pairing.TrustedConnection
import java.io.IOException
import java.util.concurrent.CancellationException
import java.util.concurrent.CompletableFuture
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

class PairingActivity : ComponentActivity() {
    private enum class Page { DEVICES, MANUAL, SCAN, JOIN, CONNECTION_FORM, CONNECTION_WORK, LISTENER_FORM }

    private lateinit var backend: PairingBackend
    private lateinit var content: LinearLayout
    private var page = Page.DEVICES
    private var generation = 0
    private var scanner: PairingQrScanner? = null
    private var attempt: Attempt? = null
    private var connectionAttempt: PairingCancellation? = null
    private var resumeNotice: Int? = null
    private var visibleNotice: Int? = null

    private val requestCamera = registerForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (page != Page.DEVICES || isFinishing) return@registerForActivityResult
        if (granted) scan() else devices(R.string.pairing_camera_denied)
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
                    Page.DEVICES -> finish()
                    Page.JOIN -> cancelJoin()
                    Page.CONNECTION_WORK -> cancelConnection()
                    else -> devices()
                }
            }
        })
        // This exported launcher never consumes intent data, extras or restored secrets.
        devices(if (savedInstanceState?.getBoolean(UNCERTAIN) == true) R.string.pairing_uncertain else null)
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        // Preserve only the warning, never the invitation, decision code or connection.
        outState.putBoolean(UNCERTAIN, attempt?.let { it.approved && !it.cancellation.confirmedEnrollment } == true || resumeNotice == R.string.pairing_uncertain ||
            visibleNotice == R.string.pairing_uncertain)
    }

    override fun onResume() {
        super.onResume()
        resumeNotice?.let { notice ->
            resumeNotice = null
            devices(notice)
        }
    }

    override fun onPause() {
        if (page == Page.SCAN) {
            stopScanner()
            resumeNotice = R.string.pairing_cancelled
        }
        attempt?.let {
            resumeNotice = cancelAttempt(it)
        }
        connectionAttempt?.cancel()
        super.onPause()
    }

    override fun onDestroy() {
        stopScanner()
        attempt?.let(::cancelAttempt)
        connectionAttempt?.cancel()
        generation++
        super.onDestroy()
    }

    private fun devices(notice: Int? = null, detail: String? = null) {
        layout(Page.DEVICES, R.string.pairing_devices)
        val header = row()
        header.addView(label(getString(R.string.pairing_devices), 27f, bold = true).apply {
            ViewCompat.setAccessibilityHeading(this, true)
        }, LinearLayout.LayoutParams(0, -2, 1f))
        val add = deviceAction(R.string.connection_add_short, R.drawable.ic_pairing_plus, header = header) {}.apply {
            contentDescription = getString(R.string.pairing_add_device)
            isEnabled = false
        }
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
            val peers = try { backend.list() } catch (_: Exception) { null }
            val coordinator = peers?.singleOrNull()
            val routes = if (supported && coordinator != null) {
                try { backend.routes(coordinator) } catch (_: Exception) { null }
            } else null
            runOnUiThread {
                if (isDestroyed || page != Page.DEVICES || request != generation) return@runOnUiThread
                content.removeView(paired)
                if (supported && peers != null) {
                    add.isEnabled = true
                    add.setOnClickListener {
                        if (peers.isEmpty()) showPairingOptions(add) else showPairingLimit()
                    }
                }
                when {
                    peers == null -> status(R.string.pairing_list_failed)
                    peers.isEmpty() -> firstPairing(supported)
                    else -> {
                        for (peer in peers) {
                            val canRemove = supported && peer == coordinator && backend.unpair != null
                            deviceRow(peer, if (canRemove) ({ anchor ->
                                menu(anchor, R.string.pairing_remove) { confirmRemovePairing(peer) }
                            }) else null)
                        }
                        if (supported && coordinator != null) showConnections(coordinator, routes)
                    }
                }
            }
        }
    }

    private fun showPairingOptions(anchor: View) {
        PopupMenu(this, anchor, Gravity.END).apply {
            menu.add(R.string.pairing_scan).setOnMenuItemClickListener { requestScan(); true }
            menu.add(R.string.pairing_manual).setOnMenuItemClickListener { manual(); true }
            show()
        }
    }

    private fun showPairingLimit() {
        android.app.AlertDialog.Builder(this)
            .setTitle(R.string.pairing_add_device)
            .setMessage(R.string.pairing_single_pc)
            .setPositiveButton(android.R.string.ok, null)
            .show()
    }

    private fun firstPairing(supported: Boolean) {
        val icon = glyph(R.drawable.ic_pairing_pc, badge = true, size = 56)
        content.addView(icon)
        text(getString(R.string.pairing_no_devices), size = 21f).apply {
            setPadding(0, dp(12), 0, dp(5))
            setTypeface(null, Typeface.BOLD)
            ViewCompat.setAccessibilityHeading(this, true)
        }
        text(getString(R.string.pairing_intro)).setTextColor(getColor(R.color.service_muted))
        deviceAction(R.string.pairing_scan, R.drawable.ic_pairing_scan, filled = true, action = ::requestScan)
            .isEnabled = supported
        deviceAction(R.string.pairing_manual) { manual() }.isEnabled = supported
        text(getString(R.string.pairing_no_sync), size = 13f).setTextColor(getColor(R.color.service_muted))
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
            .setMessage(R.string.pairing_remove_description)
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
        text(getString(R.string.pairing_scan_instructions))
        val preview = PreviewView(this)
        content.addView(preview, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, dp(240)))
        val rejected = text("").apply {
            accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
            visibility = View.GONE
        }
        button(R.string.pairing_manual) { manual() }
        button(R.string.pairing_cancel) { devices() }
        val camera = PairingQrScanner(this, preview, onOffer = { input ->
            val target = try { PairingTarget.parseQr(input, System.currentTimeMillis() / 1000) }
            catch (_: IOException) { null }
            if (target != null) connect(target) else devices(R.string.pairing_failed_scan)
        }, onInvalid = {
            rejected.setText(R.string.pairing_not_offer)
            rejected.visibility = View.VISIBLE
        }, onFailure = { devices(R.string.pairing_camera_unavailable) })
        scanner = camera
        camera.start()
    }

    private fun manual(coordinator: PairingPeer? = null, refreshing: Boolean = false) {
        if (coordinator == null) layout(Page.MANUAL, R.string.pairing_manual_title)
        else {
            layout(Page.CONNECTION_FORM, if (refreshing) R.string.connection_refresh else R.string.connection_add)
            text(getString(R.string.pairing_device, coordinator.name))
        }
        fun instructionsFor(tailscale: Boolean) = when {
            refreshing && tailscale -> R.string.connection_refresh_tailscale_instructions
            refreshing -> R.string.connection_refresh_instructions
            coordinator != null && tailscale -> R.string.connection_tailscale_instructions
            coordinator != null -> R.string.connection_lan_instructions
            tailscale -> R.string.pairing_tailscale_instructions
            else -> R.string.pairing_manual_instructions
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
            if (coordinator == null) connect(target) else if (refreshing) connectionWork(R.string.connection_refreshing) { cancel ->
                refreshSummary(checkNotNull(backend.refresh)(coordinator, target, cancel))
            } else connectionWork(R.string.connection_testing) { cancel ->
                getString(R.string.connection_saved, routeLabel(backend.add(coordinator, target, cancel)))
            }
        }
        portField.setOnEditorActionListener { _, id, _ ->
            if (id == EditorInfo.IME_ACTION_GO) { submit(); true } else false
        }
        button(when {
            coordinator == null -> R.string.pairing_connect
            refreshing -> R.string.connection_refresh_start
            else -> R.string.connection_save
        }, ::submit)
        button(R.string.pairing_cancel) { devices() }
    }

    private fun connect(target: PairingTarget) {
        val fromCamera = target.offer != null
        if (attempt != null || (if (fromCamera) page != Page.SCAN else page != Page.MANUAL)) {
            target.offer?.secret?.fill(0)
            return
        }
        val session = Attempt()
        attempt = session
        layout(Page.JOIN, R.string.pairing_connecting)
        button(R.string.pairing_cancel, ::cancelJoin)
        io.execute {
            var detail: String? = null
            val message = try {
                if (!session.decision.isDone) {
                    val confirm: (PairingChallenge) -> Boolean = { challenge ->
                        runOnUiThread {
                            if (attempt === session && !session.decision.isDone) compare(session, challenge)
                        }
                        session.decision.get(90, TimeUnit.SECONDS)
                    }
                    val outcome = backend.joinWithOutcome?.invoke(target, confirm, session.cancellation)
                        ?: PairingOutcome(backend.join(target, confirm, session.cancellation), null)
                    detail = when {
                        outcome.automaticNegotiated && !outcome.automaticCompleted -> getString(R.string.pairing_routes_incomplete)
                        else -> outcome.automaticallySaved?.let { routes ->
                            if (routes.isEmpty()) getString(R.string.pairing_routes_none)
                            else getString(R.string.pairing_routes_saved, routes.joinToString("\n", transform = ::routeLabel))
                        }
                    }
                }
                R.string.pairing_success
            } catch (_: PairingDeclined) {
                R.string.pairing_declined
            } catch (_: PairingUncertain) {
                R.string.pairing_uncertain
            } catch (_: Exception) {
                when {
                    fromCamera -> R.string.pairing_failed_scan
                    target.mode == PairingMode.TAILSCALE -> R.string.pairing_failed_tailscale
                    else -> R.string.pairing_failed_manual
                }
            } finally {
                target.offer?.secret?.fill(0)
            }
            runOnUiThread {
                if (attempt !== session || isDestroyed) return@runOnUiThread
                attempt = null
                devices(message, detail)
            }
        }
    }

    private fun compare(session: Attempt, challenge: PairingChallenge) {
        layout(Page.JOIN, R.string.pairing_confirm)
        text(getString(R.string.pairing_confirm_instructions, challenge.peerName))
        val spacedCode = challenge.code.toList().joinToString(" ")
        text(spacedCode, size = 36f).apply {
            typeface = Typeface.MONOSPACE
            textDirection = View.TEXT_DIRECTION_LTR
            contentDescription = getString(R.string.pairing_accessible_code, spacedCode)
        }
        button(R.string.pairing_match) {
            if (attempt === session && session.decision.complete(true)) {
                session.approved = true
                layout(Page.JOIN, R.string.pairing_waiting)
                button(R.string.pairing_cancel, ::cancelJoin)
            }
        }
        button(R.string.pairing_mismatch) {
            if (attempt === session && session.decision.complete(false)) {
                // Let the wire send its rejection before the socket is closed.
                layout(Page.JOIN, R.string.pairing_waiting)
                button(R.string.pairing_cancel, ::cancelJoin)
            }
        }
        button(R.string.pairing_cancel, ::cancelJoin)
    }

    private fun cancelJoin() {
        attempt?.let {
            if (it.approved) {
                it.cancellation.cancel()
                // The worker knows whether JoinSaved and route publication completed; the button does not.
                layout(Page.JOIN, R.string.pairing_finishing)
            } else devices(cancelAttempt(it))
        }
    }

    private fun cancelAttempt(session: Attempt): Int {
        attempt = null
        session.cancellation.cancel()
        session.decision.complete(false)
        return when {
            session.cancellation.confirmedEnrollment -> R.string.pairing_success
            session.approved -> R.string.pairing_uncertain
            else -> R.string.pairing_cancelled
        }
    }

    private fun stopScanner() {
        scanner?.close()
        scanner = null
    }

    private fun layout(next: Page, title: Int) {
        stopScanner()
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
        ViewCompat.setOnApplyWindowInsetsListener(scroll) { view, insets ->
            val safe = insets.getInsets(WindowInsetsCompat.Type.systemBars() or
                WindowInsetsCompat.Type.displayCutout() or WindowInsetsCompat.Type.ime())
            view.setPadding(safe.left, safe.top, safe.right, safe.bottom)
            insets
        }
        setContentView(scroll)
        if (next != Page.SCAN) window.clearFlags(WindowManager.LayoutParams.FLAG_SECURE)
        content.requestFocus()
        if (next == Page.DEVICES) {
            val bar = row()
            val mark = ImageView(this).apply {
                setImageResource(R.drawable.ic_storage)
                importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
            }
            bar.addView(mark, LinearLayout.LayoutParams(dp(28), dp(28)))
            bar.addView(label(getString(R.string.pairing_app_name), 16f, bold = true),
                LinearLayout.LayoutParams(0, -2, 1f).apply { marginStart = dp(9) })
            iconAction(bar, R.drawable.ic_pairing_refresh, getString(R.string.pairing_refresh)) { devices() }
        } else {
            text(getString(R.string.pairing_app_name), size = 18f).setTypeface(null, Typeface.BOLD)
        }
        if (next != Page.DEVICES) {
            text(getString(title), size = 27f).apply { ViewCompat.setAccessibilityHeading(this, true) }
        }
        ViewCompat.setAccessibilityPaneTitle(content, getString(title))
    }

    private fun row() = LinearLayout(this).apply {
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

    private fun compactRow(icon: Int, title: String, subtitle: String, endpoint: Boolean = false): LinearLayout {
        val row = row().apply { setPadding(0, dp(6), 0, dp(6)) }
        row.addView(glyph(icon, badge = true, size = if (endpoint) 34 else 42))
        val labels = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            addView(label(title, if (endpoint) 14f else 16f, bold = true))
            addView(label(subtitle, 13f, muted = true).apply { if (endpoint) typeface = Typeface.MONOSPACE })
        }
        row.addView(labels, LinearLayout.LayoutParams(0, -2, 1f).apply { marginStart = dp(11) })
        return row
    }

    private fun deviceRow(peer: PairingPeer, action: ((View) -> Unit)?) {
        val row = compactRow(R.drawable.ic_pairing_pc, peer.name, getString(R.string.pairing_paired_pc))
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

    private fun iconAction(parent: LinearLayout, res: Int, label: String, action: (View) -> Unit) {
        val view = android.widget.ImageButton(this).apply {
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
    }

    private fun deviceAction(res: Int, icon: Int = 0, filled: Boolean = false, disclosure: Boolean = false,
        header: LinearLayout? = null, action: () -> Unit): Button {
        val view = Button(this).apply {
            setText(res)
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
        (header ?: content).addView(view, LinearLayout.LayoutParams(if (header != null) -2 else -1, -2).apply {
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

    private class Attempt {
        val cancellation = PairingCancellation()
        val decision = CompletableFuture<Boolean>()
        var approved = false
    }

    internal companion object {
        private const val UNCERTAIN = "pairingUnconfirmed"
        private val io = Executors.newSingleThreadExecutor()
        internal val productionBackend: (Context) -> PairingBackend = { context ->
            val pairing = AndroidPairing(context)
            PairingBackend(pairing::list, pairing::routes, pairing::addConnection,
                pairing::removeConnection, pairing::checkConnection, pairing::removePairing, pairing::joinWithOutcome,
                reopen = pairing::reopenTrusted, refresh = pairing::refreshRoutes, join = pairing::join)
        }
        // Instrumentation in the same process can replace only the worker, not the UI.
        @Volatile internal var backendFactory = productionBackend
    }
}

private typealias ReopenListener = (PairingPeer, PairingMode, String, Int, PairingCancellation, (SavedConnection) -> Unit) -> AutomaticRouteSetup.Exchange?

internal class PairingBackend(
    val list: () -> List<PairingPeer>,
    val routes: (PairingPeer) -> List<SavedConnection> = { emptyList() },
    val add: (PairingPeer, PairingTarget, PairingCancellation) -> SavedConnection = { _, _, _ -> error("No add backend") },
    val remove: (PairingPeer, SavedConnection) -> Unit = { _, _ -> error("No remove backend") },
    val check: (PairingPeer, PairingCancellation) -> SavedConnection = { _, _ -> error("No check backend") },
    val unpair: ((PairingPeer) -> Unit)? = null,
    val joinWithOutcome: ((PairingTarget, (PairingChallenge) -> Boolean, PairingCancellation) -> PairingOutcome)? = null,
    val reopen: ReopenListener? = null,
    val refresh: ((PairingPeer, PairingTarget, PairingCancellation) -> AutomaticRouteSetup.Exchange)? = null,
    val join: (PairingTarget, (PairingChallenge) -> Boolean, PairingCancellation) -> PairingPeer,
)
