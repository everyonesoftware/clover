package com.everyonesoftware.storage.service.pairing.ui

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.graphics.Typeface
import android.os.Build
import android.os.Bundle
import android.text.InputType
import android.view.View
import android.view.WindowManager
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.RadioButton
import android.widget.RadioGroup
import android.widget.ScrollView
import android.widget.TextView
import androidx.activity.ComponentActivity
import androidx.activity.OnBackPressedCallback
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.camera.view.PreviewView
import androidx.core.content.ContextCompat
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import com.everyonesoftware.storage.service.R
import com.everyonesoftware.storage.service.pairing.AndroidPairing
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
        enableEdgeToEdge()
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
        visibleNotice = notice
        text(getString(R.string.pairing_intro))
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
                paired.text = when {
                    peers == null -> getString(R.string.pairing_list_failed)
                    peers.isEmpty() -> getString(R.string.pairing_no_devices)
                    else -> peers.joinToString("\n") { getString(R.string.pairing_device, it.name) }
                }
                if (peers?.isEmpty() == true) {
                    button(R.string.pairing_scan, ::requestScan).isEnabled = supported
                    button(R.string.pairing_manual) { manual() }.isEnabled = supported
                } else if (supported && coordinator != null) {
                    showConnections(coordinator, routes)
                }
                button(R.string.pairing_refresh) { devices() }
            }
        }
    }

    private fun showConnections(peer: PairingPeer, routes: List<SavedConnection>?) {
        text(getString(R.string.connection_list), size = 20f).apply { ViewCompat.setAccessibilityHeading(this, true) }
        backend.reopen?.let { reopen -> button(R.string.connection_listen) { listenerForm(peer, reopen) } }
        if (routes == null) {
            status(R.string.connection_list_failed)
            showRemovePairing(peer)
            return
        }
        if (routes.isEmpty()) status(R.string.connection_none)
        for (route in routes.sortedBy { it.mode.ordinal }) {
            text(routeLabel(route))
            val label = if (route.mode == PairingMode.LAN) R.string.connection_remove_lan else R.string.connection_remove_tailscale
            button(label) {
                connectionWork(R.string.connection_removing, cancellable = false) {
                    backend.remove(peer, route)
                    getString(R.string.connection_removed)
                }
            }
        }
        button(R.string.connection_add) { manual(peer) }
        if (routes.isNotEmpty()) button(R.string.connection_test) {
            connectionWork(R.string.connection_testing) { cancel ->
                getString(R.string.connection_verified, routeLabel(backend.check(peer, cancel)))
            }
        }
        showRemovePairing(peer)
    }

    private fun showRemovePairing(peer: PairingPeer) {
        backend.unpair?.let { unpair ->
            button(R.string.pairing_remove) {
                android.app.AlertDialog.Builder(this)
                    .setTitle(R.string.pairing_remove)
                    .setMessage(R.string.pairing_remove_description)
                    .setNegativeButton(R.string.pairing_cancel, null)
                    .setPositiveButton(R.string.pairing_remove) { _, _ ->
                        connectionWork(R.string.connection_removing, cancellable = false) {
                            unpair(peer)
                            getString(R.string.pairing_removed)
                        }
                    }.show()
            }
        }
    }

    private fun routeLabel(route: SavedConnection) = getString(R.string.connection_route,
        getString(if (route.mode == PairingMode.LAN) R.string.pairing_lan else R.string.pairing_tailscale),
        route.host, route.port)

    private fun listenerForm(peer: PairingPeer, reopen: (PairingPeer, String, PairingCancellation, (SavedConnection) -> Unit) -> Unit) {
        layout(Page.LISTENER_FORM, R.string.connection_listen)
        text(getString(R.string.pairing_device, peer.name))
        status(R.string.connection_listen_instructions)
        val field = EditText(this).apply {
            setHint(R.string.connection_listen_address)
            isSingleLine = true
            inputType = InputType.TYPE_CLASS_PHONE
            isSaveEnabled = false
        }
        content.addView(field, LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT)
        button(R.string.connection_listen_start) {
            val host = field.text.toString().trim()
            val address = runCatching { PairingTarget.manual(host, "", PairingMode.LAN).address }.getOrNull()
            if (address?.hostAddress != host) {
                field.error = getString(R.string.connection_listen_address)
                return@button
            }
            getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(field.windowToken, 0)
            connectionWorkWithStatus(R.string.connection_listen_opening) { cancel, update ->
                try {
                    reopen(peer, host, cancel) { route -> update(getString(R.string.connection_listen_ready, route.host, route.port)) }
                    getString(R.string.connection_listen_closed)
                } catch (_: ConnectionUnavailable) {
                    cancel.check()
                    getString(R.string.connection_listen_unavailable)
                }
            }
        }
        button(R.string.pairing_cancel) { devices() }
    }

    private fun connectionWork(title: Int, cancellable: Boolean = true, operation: (PairingCancellation) -> String) =
        connectionWorkWithStatus(title, cancellable) { cancel, _ -> operation(cancel) }

    private fun connectionWorkWithStatus(title: Int, cancellable: Boolean = true,
        operation: (PairingCancellation, (String) -> Unit) -> String) {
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

    private fun manual(coordinator: PairingPeer? = null) {
        if (coordinator == null) layout(Page.MANUAL, R.string.pairing_manual_title)
        else {
            layout(Page.CONNECTION_FORM, R.string.connection_add)
            text(getString(R.string.pairing_device, coordinator.name))
        }
        fun instructionsFor(tailscale: Boolean) = when {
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
            if (coordinator == null) connect(target) else connectionWork(R.string.connection_testing) { cancel ->
                getString(R.string.connection_saved, routeLabel(backend.add(coordinator, target, cancel)))
            }
        }
        portField.setOnEditorActionListener { _, id, _ ->
            if (id == EditorInfo.IME_ACTION_GO) { submit(); true } else false
        }
        button(if (coordinator == null) R.string.pairing_connect else R.string.connection_save, ::submit)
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
        text(getString(R.string.pairing_app_name), size = 18f).setTypeface(null, Typeface.BOLD)
        text(getString(title), size = 26f).apply { ViewCompat.setAccessibilityHeading(this, true) }
        ViewCompat.setAccessibilityPaneTitle(content, getString(title))
    }

    private fun text(value: String, size: Float = 16f) = TextView(this).apply {
        text = value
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
                reopen = pairing::reopenTrustedLan, join = pairing::join)
        }
        // Instrumentation in the same process can replace only the worker, not the UI.
        @Volatile internal var backendFactory = productionBackend
    }
}

internal class PairingBackend(
    val list: () -> List<PairingPeer>,
    val routes: (PairingPeer) -> List<SavedConnection> = { emptyList() },
    val add: (PairingPeer, PairingTarget, PairingCancellation) -> SavedConnection = { _, _, _ -> error("No add backend") },
    val remove: (PairingPeer, SavedConnection) -> Unit = { _, _ -> error("No remove backend") },
    val check: (PairingPeer, PairingCancellation) -> SavedConnection = { _, _ -> error("No check backend") },
    val unpair: ((PairingPeer) -> Unit)? = null,
    val joinWithOutcome: ((PairingTarget, (PairingChallenge) -> Boolean, PairingCancellation) -> PairingOutcome)? = null,
    val reopen: ((PairingPeer, String, PairingCancellation, (SavedConnection) -> Unit) -> Unit)? = null,
    val join: (PairingTarget, (PairingChallenge) -> Boolean, PairingCancellation) -> PairingPeer,
)
