package com.everyonesoftware.clover.service.pairing.ui

import android.animation.ValueAnimator
import android.app.AlertDialog
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.res.ColorStateList
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Path
import android.graphics.PathMeasure
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
import android.net.ConnectivityManager
import android.os.Build
import android.system.OsConstants.EACCES
import android.system.OsConstants.EPERM
import android.text.InputType
import android.text.format.DateFormat
import android.view.Gravity
import android.view.View
import android.view.animation.LinearInterpolator
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.Button
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.ImageButton
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.core.view.ViewCompat
import com.everyonesoftware.clover.service.R
import com.everyonesoftware.clover.service.pairing.LanAdapter
import com.everyonesoftware.clover.service.pairing.LanDiscoveryIssue
import com.everyonesoftware.clover.service.pairing.LanDiscoverySnapshot
import com.everyonesoftware.clover.service.pairing.LanStartupStage
import com.everyonesoftware.clover.service.pairing.ManualLanPortError
import com.everyonesoftware.clover.service.pairing.ManualLanStatus
import com.everyonesoftware.clover.service.pairing.ManualLanTarget
import com.everyonesoftware.clover.service.pairing.PeerCandidate
import com.everyonesoftware.clover.service.pairing.LanDiscoveryMethod
import com.everyonesoftware.clover.service.pairing.MdnsBrowseState
import com.everyonesoftware.clover.service.pairing.PeerLanSession
import com.everyonesoftware.clover.service.pairing.activeNetworkUsesVpn
import com.everyonesoftware.clover.service.pairing.diagnostics
import java.util.Date

/** Presentation only. The foreground pairing worker owns discovery, selection and trust. */
internal class AddDeviceView(
    private val context: Context,
    private val content: LinearLayout,
    back: () -> Unit,
    showQr: () -> Unit,
    scanQr: () -> Unit,
    private val findManual: (ManualLanTarget) -> Unit,
    private val request: (PeerCandidate) -> Unit,
) {
    private var snapshot: LanDiscoverySnapshot? = null
    private var shown = emptyList<PeerCandidate>()
    private var locked = false
    private var selectionStale = false
    private var ended = false
    private var searchDialog: AlertDialog? = null
    private var detailDialog: AlertDialog? = null
    private var lastReadings: String? = null
    private val candidates = column()
    private val progress: TextView
    private val searchGlyph = SearchGlyph(context)
    private val qrActions: List<Button>
    private val peerActions = mutableListOf<View>()
    private val manualAddress = EditText(context).apply {
        hint = string(R.string.pairing_manual_ipv4)
        setSingleLine()
        // Show a compact keyboard without filtering pasted text into a different address.
        setRawInputType(InputType.TYPE_CLASS_PHONE)
    }
    private val manualPort = EditText(context).apply {
        hint = string(R.string.pairing_manual_port)
        setSingleLine()
        setRawInputType(InputType.TYPE_CLASS_NUMBER)
        setText(PeerLanSession.DISCOVERY_PORT.toString())
    }
    private val manualProgress = label("", 14f, muted = true).apply {
        visibility = View.GONE
        accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
    }
    private val manualButton = action(R.string.pairing_manual_find) { submitManual() }
    private var manualBusy = false
    private var manualFocus: View? = null

    init {
        content.setBackgroundColor(surface)
        content.setPadding(dp(18), dp(8), dp(18), dp(24))
        content.addView(row().apply {
            addView(ImageView(context).apply {
                setImageResource(R.drawable.ic_clover)
                importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
            }, LinearLayout.LayoutParams(dp(23), dp(23)))
            addView(label(string(R.string.pairing_app_name), 16f, bold = true),
                LinearLayout.LayoutParams(-2, -2).apply { marginStart = dp(8) })
        }, LinearLayout.LayoutParams(-1, dp(40)))
        content.addView(row().apply {
            addView(iconAction(R.drawable.ic_add_device_back, string(R.string.pairing_back_to_devices), back), touchTarget())
            addView(heading(R.string.pairing_add_device_title, 27f), LinearLayout.LayoutParams(0, -2, 1f))
        }, LinearLayout.LayoutParams(-1, -2).apply { bottomMargin = dp(8) })

        val lan = panel()
        progress = panelHeader(lan, R.string.pairing_local_network, R.string.pairing_searching, searchGlyph,
            iconAction(R.drawable.ic_add_device_info, string(R.string.pairing_search_details), ::showSearchInfo))
        progress.accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
        lan.addView(candidates, LinearLayout.LayoutParams(-1, -2))

        val qr = panel()
        panelHeader(qr, R.string.pairing_qr_title, R.string.pairing_qr_description, badge(R.drawable.ic_add_device_qr))
        val actions = row()
        val show = action(R.string.pairing_show_qr, R.drawable.ic_add_device_qr, action = showQr)
        val scan = action(R.string.pairing_scan, R.drawable.ic_pairing_scan, action = scanQr)
        qrActions = listOf(show, scan)
        actions.addView(show, LinearLayout.LayoutParams(0, -2, 1f))
        actions.addView(scan, LinearLayout.LayoutParams(0, -2, 1f).apply { marginStart = dp(8) })
        qr.addView(actions, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(10) })

        val manual = panel()
        panelHeader(manual, R.string.pairing_manual_title, R.string.pairing_manual_description,
            badge(R.drawable.ic_add_device_ethernet))
        manual.addView(column().apply {
            addView(manualAddress, LinearLayout.LayoutParams(-1, -2))
            addView(label(string(R.string.pairing_manual_port), 14f, muted = true).apply {
                manualPort.id = View.generateViewId()
                labelFor = manualPort.id
            })
            addView(manualPort, LinearLayout.LayoutParams(-1, -2))
            addView(manualButton, LinearLayout.LayoutParams(-2, -2))
            addView(manualProgress, LinearLayout.LayoutParams(-1, -2))
        }, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(8) })
        manualPort.imeOptions = EditorInfo.IME_ACTION_GO
        manualPort.setOnEditorActionListener { _, id, _ ->
            if (id != EditorInfo.IME_ACTION_GO) false else { submitManual(); true }
        }
    }

    fun update(readings: LanDiscoverySnapshot, peers: List<PeerCandidate>) {
        snapshot = readings
        updateSearchInfo()
        if (locked || ended) return
        val hasSearchError = LanDiscoveryIssue.SCAN in readings.issues ||
            (!readings.scanning && readings.listening.isEmpty() && !readings.initiatorOnly)
        status(when {
            selectionStale -> R.string.pairing_lan_selection_stale
            peers.any { it.acceptsIncomingPairing != false } -> R.string.pairing_tap_peer
            peers.isNotEmpty() -> R.string.pairing_no_receiving_peers
            readings.quiet -> R.string.pairing_lan_quiet
            readings.scanning -> R.string.pairing_searching
            hasSearchError && readings.requestsSent > 0 -> R.string.pairing_lan_interrupted
            hasSearchError -> R.string.pairing_lan_start_failed
            MdnsBrowseState.STARTING in readings.mdns -> R.string.pairing_lan_starting
            else -> R.string.pairing_lan_no_broadcast
        }, fromThisPhone = readings.initiatorOnly && !selectionStale)
        val ethernet = readings.interfaces.isNotEmpty() && readings.interfaces.all { it.adapter == LanAdapter.ETHERNET }
        searchGlyph.show(if (!readings.scanning && hasSearchError) R.drawable.ic_add_device_warning
            else if (ethernet) R.drawable.ic_add_device_ethernet else R.drawable.ic_add_device_wifi,
            active = (readings.broadcasting && readings.requestsSent != 0) || MdnsBrowseState.ACTIVE in readings.mdns)
        qrActions.first().isActivated = peers.isEmpty() && (readings.quiet || !readings.scanning)
        renderPeers(peers)
    }

    fun lock(message: Int) {
        selectionStale = false
        locked = true
        updateActions()
        manualFocus = null
        manualProgress.visibility = View.GONE
        searchGlyph.stop()
        dismissInfo()
        status(message)
    }

    fun selectionUnavailable(peers: List<PeerCandidate>) {
        locked = false
        selectionStale = true
        updateActions()
        snapshot?.let { update(it, peers) } ?: status(R.string.pairing_lan_selection_stale)
    }

    fun finish(message: Int) {
        ended = true
        if (manualBusy) manualUpdate(ManualLanStatus.UNAVAILABLE)
        snapshot = snapshot?.let { value ->
            value.copy(listening = emptyList(), scanning = false, quiet = false, broadcasting = false, initiatorOnly = false,
                mdns = value.mdns.map {
                    if (it == MdnsBrowseState.ACTIVE || it == MdnsBrowseState.STARTING) MdnsBrowseState.STOPPED else it
                }.toSet())
        }
        renderPeers(emptyList())
        searchGlyph.show(if (message == R.string.pairing_lan_expired) R.drawable.ic_add_device_wifi
            else R.drawable.ic_add_device_warning, active = false)
        qrActions.first().isActivated = true
        status(message)
        updateSearchInfo()
    }

    fun close() {
        searchGlyph.stop()
        dismissInfo()
    }

    private fun submitManual() {
        if (locked || manualBusy) return
        manualAddress.error = null
        manualPort.error = null
        val target = try { ManualLanTarget.parse(manualAddress.text.toString(), manualPort.text.toString()) }
        catch (_: ManualLanPortError) {
            manualPort.requestFocus()
            manualPort.error = string(R.string.pairing_manual_port_error)
            return
        } catch (_: IllegalArgumentException) {
            manualAddress.requestFocus()
            manualAddress.error = string(R.string.pairing_manual_address_error)
            return
        }
        if (ended) { manualUpdate(ManualLanStatus.UNAVAILABLE); return }
        manualFocus = listOf(manualAddress, manualPort, manualButton).firstOrNull { it.isFocused }
        context.getSystemService(InputMethodManager::class.java)?.hideSoftInputFromWindow(content.windowToken, 0)
        manualBusy = true
        updateActions()
        manualMessage(R.string.pairing_manual_searching)
        findManual(target)
    }

    fun manualUpdate(result: ManualLanStatus) {
        if (locked) return
        manualMessage(when (result) {
            ManualLanStatus.UNAVAILABLE -> R.string.pairing_manual_unavailable
            ManualLanStatus.NO_REPLY -> R.string.pairing_manual_no_reply
            ManualLanStatus.PEER_INITIATOR_ONLY -> R.string.pairing_peer_start_there
            ManualLanStatus.CONNECTING -> R.string.pairing_request_sent
            ManualLanStatus.CONNECTION_FAILED -> R.string.pairing_manual_connection_failed
        })
        if (result != ManualLanStatus.CONNECTING) {
            manualBusy = false
            updateActions()
            manualFocus?.requestFocus()
            manualFocus = null
        }
    }

    private fun manualMessage(res: Int) {
        manualProgress.setText(res)
        manualProgress.visibility = View.VISIBLE
    }

    private fun updateActions() {
        val enabled = !locked && !manualBusy
        qrActions.forEach { it.isEnabled = enabled }
        peerActions.forEach { it.isEnabled = enabled }
        manualButton.isEnabled = enabled
        manualAddress.isEnabled = enabled
        manualPort.isEnabled = enabled
    }

    private fun status(res: Int, fromThisPhone: Boolean = false) {
        val value = if (fromThisPhone) "${string(res)}\n${string(R.string.pairing_start_from_phone)}" else string(res)
        if (progress.text != value) progress.text = value
    }

    private fun renderPeers(peers: List<PeerCandidate>) {
        if (shown == peers) return
        shown = peers
        peerActions.clear()
        candidates.removeAllViews()
        for (peer in peers) {
            candidates.addView(row().apply {
                addView(icon(R.drawable.ic_add_device_peer), LinearLayout.LayoutParams(dp(21), dp(21)))
                addView(LinearLayout(context).apply {
                    orientation = LinearLayout.VERTICAL
                    addView(label(peer.name, 14f, bold = true))
                    if (peer.acceptsIncomingPairing == false)
                        addView(label(string(R.string.pairing_peer_initiator_only), 13f))
                }, LinearLayout.LayoutParams(0, -2, 1f).apply { marginStart = dp(8) })
                val details = iconAction(R.drawable.ic_add_device_info, string(R.string.pairing_peer_info, peer.name)) {
                    val methods = peer.methods.sorted().joinToString(", ") {
                        string(when (it) {
                            LanDiscoveryMethod.BROADCAST -> R.string.pairing_method_broadcast
                            LanDiscoveryMethod.MDNS -> R.string.pairing_method_mdns
                        })
                    }
                    detailDialog = AlertDialog.Builder(context).setTitle(peer.name)
                        .setMessage(string(R.string.pairing_peer_details,
                            methods.ifEmpty { string(R.string.pairing_method_unknown) }, peer.address.hostAddress.orEmpty()))
                        .setPositiveButton(android.R.string.ok, null).show()
                }
                peerActions += details
                addView(details, touchTarget())
                if (peer.acceptsIncomingPairing != false) {
                    val pair = action(R.string.pairing_request_pairing) { request(peer) }.apply {
                        isActivated = true
                        contentDescription = string(R.string.pairing_request_named, peer.name)
                    }
                    peerActions += pair
                    addView(pair, LinearLayout.LayoutParams(-2, -2).apply { marginStart = dp(4) })
                }
            }, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(8) })
        }
        updateActions()
    }

    private fun showSearchInfo() {
        val message = searchReadings()
        lastReadings = message
        searchDialog = AlertDialog.Builder(context).setTitle(R.string.pairing_search_details)
            .setMessage(message)
            .setNeutralButton(R.string.pairing_copy_diagnostics) { _, _ -> copyDiagnostics() }
            .setPositiveButton(android.R.string.ok, null).show().apply {
                setOnDismissListener { if (searchDialog === this) searchDialog = null }
            }
    }

    private fun copyDiagnostics() {
        val version = context.packageManager.getPackageInfo(context.packageName, 0).versionName
        val activeVpn = context.getSystemService(ConnectivityManager::class.java).activeNetworkUsesVpn()
        val clipboard = context.getSystemService(ClipboardManager::class.java) ?: return
        val report = snapshot.diagnostics(version, Build.VERSION.SDK_INT, activeVpn, ended)
        clipboard.setPrimaryClip(ClipData.newPlainText(string(R.string.pairing_search_details), report))
        if (Build.VERSION.SDK_INT < 33) Toast.makeText(context, R.string.pairing_diagnostics_copied, Toast.LENGTH_SHORT).show()
    }

    private fun updateSearchInfo() {
        val dialog = searchDialog ?: return
        val reading = searchReadings()
        if (reading != lastReadings) { lastReadings = reading; dialog.setMessage(reading) }
    }

    private fun dismissInfo() {
        searchDialog?.dismiss()
        detailDialog?.dismiss()
        detailDialog = null
    }

    private fun searchReadings(): String {
        val value = snapshot ?: return string(if (ended) R.string.pairing_lan_readings_unavailable else R.string.pairing_lan_starting)
        val interfaces = value.interfaces.map {
            val adapter = string(if (it.adapter == LanAdapter.WIFI) R.string.pairing_adapter_wifi else R.string.pairing_adapter_ethernet)
            string(R.string.pairing_lan_interface, adapter, it.name, it.address)
        }
        val listener = if (value.listening.isEmpty()) string(R.string.pairing_lan_not_listening)
            else string(R.string.pairing_lan_listening, PeerLanSession.PORT, value.listening.joinToString(", ") { it.address })
        val searchState = when {
            ended -> R.string.pairing_lan_stopped
            !value.broadcasting -> R.string.pairing_lan_not_searching
            value.requestsSent == 0 -> R.string.pairing_lan_starting
            else -> R.string.pairing_lan_active
        }
        val mdns = (value.mdns.ifEmpty { setOf(MdnsBrowseState.NOT_STARTED) }).sorted().joinToString(" · ") {
            string(when (it) {
                MdnsBrowseState.UNSUPPORTED -> R.string.pairing_mdns_unsupported
                MdnsBrowseState.NOT_STARTED -> R.string.pairing_lan_not_searching
                MdnsBrowseState.STARTING -> R.string.pairing_lan_starting
                MdnsBrowseState.ACTIVE -> R.string.pairing_lan_active
                MdnsBrowseState.FAILED -> R.string.pairing_mdns_failed
                MdnsBrowseState.STOPPED -> R.string.pairing_lan_stopped
            })
        }
        val last = value.lastRequestAt?.let {
            DateFormat.format(if (DateFormat.is24HourFormat(context)) "HH:mm:ss" else "h:mm:ss a", Date(it)).toString()
        }
            ?: string(R.string.pairing_lan_none_sent)
        val issues = value.issues.sortedBy { it.ordinal }.map {
            string(when (it) {
                LanDiscoveryIssue.PREPARE -> R.string.pairing_lan_prepare_error
                LanDiscoveryIssue.OPEN -> R.string.pairing_lan_open_error
                LanDiscoveryIssue.SCAN -> R.string.pairing_lan_scan_error
                LanDiscoveryIssue.RESPOND -> R.string.pairing_lan_reply_error
                LanDiscoveryIssue.LISTENER -> R.string.pairing_lan_listener_error
            })
        }
        val vpnHint = if (value.noBindingsOpened && value.startupFailures.any {
            it.stage == LanStartupStage.SCANNER_NETWORK_BIND && it.vpnActive == true && (it.errno == EPERM || it.errno == EACCES)
        }) listOf(string(R.string.pairing_lan_vpn_hint)) else emptyList()
        return (vpnHint + interfaces.ifEmpty { listOf(string(R.string.pairing_lan_no_interface)) } + listener +
            string(R.string.pairing_lan_udp, PeerLanSession.DISCOVERY_PORT, string(searchState)) +
            string(R.string.pairing_lan_readings, last, value.requestsSent, value.repliesReceived, value.requestsReceived, value.repliesSent) +
            string(R.string.pairing_lan_mdns, mdns, value.mdnsProbesSent, value.mdnsReplies) + issues)
            .joinToString("\n\n")
    }

    private fun panel() = column().apply {
        background = box(9, panel, line)
        setPadding(dp(13), dp(12), dp(13), dp(12))
        content.addView(this, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(9) })
    }

    private fun panelHeader(container: LinearLayout, title: Int, description: Int, glyph: ImageView,
        info: ImageButton? = null, detail: String = string(description)): TextView {
        val helper = label(detail, 13f, muted = true)
        val header = row().apply {
            addView(glyph, LinearLayout.LayoutParams(dp(36), dp(36)))
            addView(column().apply {
                addView(heading(title, 16f))
                addView(helper, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(3) })
            }, LinearLayout.LayoutParams(0, -2, 1f).apply {
                marginStart = dp(11)
                if (info != null) marginEnd = dp(42)
            })
        }
        if (info == null) container.addView(header) else container.addView(FrameLayout(context).apply {
            minimumHeight = dp(48)
            addView(header, FrameLayout.LayoutParams(-1, -2))
            addView(info, FrameLayout.LayoutParams(dp(48), dp(48), Gravity.TOP or Gravity.END))
        })
        return helper
    }

    private fun heading(res: Int, size: Float) = label(string(res), size, bold = true).apply {
        ViewCompat.setAccessibilityHeading(this, true)
    }

    private fun label(value: String, size: Float, bold: Boolean = false, muted: Boolean = false) = TextView(context).apply {
        text = value
        textSize = size
        setTextColor(if (muted) subdued else ink)
        if (bold) setTypeface(null, Typeface.BOLD)
    }

    private fun icon(res: Int) = ImageView(context).apply {
        setImageResource(res)
        setColorFilter(accent)
        importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
    }

    private fun badge(res: Int) = icon(res).apply {
        background = box(7, tile)
        val pad = dp(8)
        setPadding(pad, pad, pad, pad)
    }

    private fun iconAction(res: Int, label: String, action: () -> Unit) = ImageButton(context).apply {
        contentDescription = label
        tooltipText = label
        setImageResource(res)
        setColorFilter(accent)
        background = RippleDrawable(focusRipple, null, box(7, Color.WHITE))
        setOnClickListener { action() }
    }

    private fun action(res: Int, icon: Int = 0, action: () -> Unit) = Button(context).apply {
        setText(res)
        isAllCaps = false
        setTypeface(null, Typeface.BOLD)
        textSize = 13f
        letterSpacing = 0f
        minWidth = 0
        minimumWidth = 0
        minHeight = dp(48)
        minimumHeight = dp(48)
        setPaddingRelative(dp(8), dp(5), dp(8), dp(5))
        stateListAnimator = null
        backgroundTintList = null
        setTextColor(ColorStateList(states, intArrayOf(subdued, accent, ink)))
        val fill = box(6, panel, line).apply { setColor(ColorStateList(states, intArrayOf(panel, tile, panel))) }
        background = RippleDrawable(focusRipple, fill, null)
        if (icon != 0) {
            val drawable = context.getDrawable(icon)?.apply { setBounds(0, 0, dp(16), dp(16)) }
            setCompoundDrawablesRelative(drawable, null, null, null)
            compoundDrawableTintList = ColorStateList.valueOf(accent)
            compoundDrawablePadding = dp(5)
        }
        setOnClickListener { action() }
    }

    private fun row() = LinearLayout(context).apply { orientation = LinearLayout.HORIZONTAL; gravity = Gravity.CENTER_VERTICAL }
    private fun column() = LinearLayout(context).apply { orientation = LinearLayout.VERTICAL }
    private fun touchTarget() = LinearLayout.LayoutParams(dp(48), dp(48))
    private fun box(radius: Int, color: Int, stroke: Int? = null) = GradientDrawable().apply {
        cornerRadius = dp(radius).toFloat()
        setColor(color)
        stroke?.let { setStroke(dp(1), it) }
    }
    private fun dp(n: Int) = (n * context.resources.displayMetrics.density + .5f).toInt()
    private fun string(res: Int, vararg args: Any) = if (args.isEmpty()) context.getString(res) else context.getString(res, *args)

    private class SearchGlyph(context: Context) : ImageView(context) {
        private val density = resources.displayMetrics.density
        private val highlightPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
            style = Paint.Style.STROKE
            strokeWidth = 2 * density
            strokeCap = Paint.Cap.ROUND
            color = accent
        }
        private val trackPaint = Paint(highlightPaint).apply { strokeWidth = density; alpha = 61 } // 24% opacity
        private val border = Path()
        private val measure = PathMeasure()
        private val segment = Path()
        private var perimeter = 0f
        private var active = false
        private var iconRes = 0
        private var phase = 0f
        private var animator: ValueAnimator? = null

        init {
            val pad = (8 * density + .5f).toInt()
            setPadding(pad, pad, pad, pad)
            background = GradientDrawable().apply { cornerRadius = 7 * density; setColor(tile) }
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
            show(R.drawable.ic_add_device_wifi, active = false)
        }

        fun show(res: Int, active: Boolean) {
            if (iconRes != res) {
                iconRes = res
                setImageResource(res)
                setColorFilter(if (res == R.drawable.ic_add_device_warning) warning else accent)
            }
            this.active = active
            updateAnimation()
            invalidate()
        }

        private fun updateAnimation(visible: Boolean = isShown && windowVisibility == View.VISIBLE) {
            if (!active || !visible || !isAttachedToWindow || !ValueAnimator.areAnimatorsEnabled()) {
                stopAnimation()
            } else if (animator == null) {
                animator = ValueAnimator.ofFloat(0f, 1f).apply {
                    duration = 1_500
                    interpolator = LinearInterpolator()
                    repeatCount = ValueAnimator.INFINITE
                    addUpdateListener { phase = it.animatedFraction; invalidate() }
                    start()
                }
            }
        }

        private fun stopAnimation() {
            animator?.cancel()
            animator = null
            phase = 0f
        }

        fun stop() = show(iconRes, active = false)

        override fun onAttachedToWindow() {
            super.onAttachedToWindow()
            updateAnimation()
        }

        override fun onVisibilityAggregated(isVisible: Boolean) {
            super.onVisibilityAggregated(isVisible)
            updateAnimation(isVisible)
        }

        override fun onDetachedFromWindow() {
            stopAnimation()
            super.onDetachedFromWindow()
        }

        override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
            super.onSizeChanged(w, h, oldw, oldh)
            border.rewind()
            if (w > 2 * density && h > 2 * density) {
                border.addRoundRect(density, density, w - density, h - density, 6 * density, 6 * density, Path.Direction.CW)
            }
            measure.setPath(border, false)
            perimeter = measure.length
        }

        override fun onDraw(canvas: Canvas) {
            super.onDraw(canvas)
            if (!active || perimeter <= 0f) return
            if (animator == null || !ValueAnimator.areAnimatorsEnabled()) {
                canvas.drawPath(border, highlightPaint)
                return
            }
            canvas.drawPath(border, trackPaint)
            val start = phase * perimeter % perimeter
            val end = start + .24f * perimeter
            segment.rewind()
            measure.getSegment(start, minOf(end, perimeter), segment, true)
            // Keep the wrap in the same contour so the seam does not add two extra caps.
            if (end > perimeter) measure.getSegment(0f, end - perimeter, segment, false)
            canvas.drawPath(segment, highlightPaint)
        }
    }

    private companion object {
        val surface = 0xFF1E2A33.toInt()
        val panel = 0xFF25343D.toInt()
        val line = 0xFF3C5058.toInt()
        val subdued = 0xFFBDD0D8.toInt()
        val accent = 0xFFA9E0C9.toInt()
        val tile = 0xFF2A4545.toInt()
        val ink = 0xFFEDF6FB.toInt()
        val warning = 0xFFFFD69F.toInt()
        val states = arrayOf(intArrayOf(-android.R.attr.state_enabled), intArrayOf(android.R.attr.state_activated), intArrayOf())
        val focusRipple = ColorStateList(arrayOf(intArrayOf(android.R.attr.state_focused), intArrayOf()),
            intArrayOf(0x55A9E0C9, 0x33A9E0C9))
    }
}
