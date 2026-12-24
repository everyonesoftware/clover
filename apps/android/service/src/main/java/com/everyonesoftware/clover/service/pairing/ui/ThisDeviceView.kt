package com.everyonesoftware.clover.service.pairing.ui

import android.annotation.SuppressLint
import android.content.Context
import android.content.res.ColorStateList
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
import android.net.NetworkCapabilities
import android.os.SystemClock
import android.view.Gravity
import android.view.View
import android.widget.Button
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import androidx.core.view.ViewCompat
import com.everyonesoftware.clover.service.R
import com.everyonesoftware.clover.service.pairing.DeviceHardware
import com.everyonesoftware.clover.service.pairing.OverviewRouteEvidence
import com.everyonesoftware.clover.service.pairing.OverviewRouteHealth
import com.everyonesoftware.clover.service.pairing.PairingMode
import com.everyonesoftware.clover.service.pairing.SavedConnection
import java.text.NumberFormat

/** Shared local and remote hardware cards. Network and private system fields stay separate. */
@SuppressLint("ViewConstructor") // Built programmatically with the selected layout and Back action.
internal class ThisDeviceView(context: Context, private val columns: Boolean, private val peerTitle: String? = null,
    peerArt: Int = R.drawable.ic_pairing_lan, back: () -> Unit) : LinearLayout(context) {
    private val unknown = context.getString(R.string.this_device_unknown)
    val backButton = action(R.string.pairing_back, R.drawable.ic_add_device_back).apply {
        contentDescription = context.getString(R.string.pairing_back_to_devices)
        setOnClickListener { back() }
    }
    private val platform = LocalDeviceSpecs.manufacturer?.let { context.getString(R.string.this_device_platform, it) }
        ?: context.getString(R.string.this_device_android)
    private val subtitle = label(if (peerTitle == null) platform else "", 14f, muted = true).apply {
        if (peerTitle != null) accessibilityLiveRegion = ACCESSIBILITY_LIVE_REGION_POLITE
    }
    private val modelLabel = label(LocalDeviceSpecs.model.takeIf { peerTitle == null } ?: unknown, 23f, bold = true)
    private val details = vertical()
    private val peerHardware = vertical()
    private val routeUsed = label("", 14f, muted = true).apply { visibility = GONE }
    private val routeStatus = label("", 13f, muted = true)
    private val routeEvidence = vertical()
    private var routeRetry: Button? = null
    private var retryAt: Long? = null
    private var renderedRoutes: Pair<List<OverviewRouteEvidence>, Boolean>? = null
    private var countdownLabels = emptyList<TextView>()
    private val countDown = Runnable { updateRouteCountdown() }

    init {
        orientation = VERTICAL
        setPadding(dp(20), dp(12), dp(20), dp(24))
        addView(backButton, LayoutParams(-2, -2))
        val title = peerTitle ?: context.getString(R.string.this_device)
        addView(label(title, 26f, bold = true).apply { ViewCompat.setAccessibilityHeading(this, true) },
            LayoutParams(-1, -2).apply { bottomMargin = dp(12) })
        val hero = LinearLayout(context).apply {
            orientation = HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            decorate()
            addView(ImageView(context).apply {
                if (peerTitle == null) setImageResource(if (LocalDeviceSpecs.isPixel10) R.drawable.device_pixel_10 else R.drawable.device_phone)
                else {
                    setImageResource(peerArt)
                    setColorFilter(context.getColor(R.color.service_accent))
                    setPadding(dp(19), 0, dp(19), 0)
                }
                importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
                scaleType = ImageView.ScaleType.FIT_CENTER
            }, LayoutParams(dp(84), dp(92)))
            addView(vertical().apply {
                modelLabel.visibility = if (peerTitle == null) VISIBLE else GONE
                addView(modelLabel)
                addView(subtitle)
                addView(routeUsed)
            }, LayoutParams(0, -2, 1f).apply { marginStart = dp(14) })
        }
        addView(hero, fullWidth())
        if (peerTitle == null) {
            details.accessibilityLiveRegion = ACCESSIBILITY_LIVE_REGION_POLITE
            details.addView(label(context.getString(R.string.this_device_loading), 14f, muted = true))
        } else {
            // Updating a countdown in the sibling Routes card must not announce every tick.
            peerHardware.accessibilityLiveRegion = ACCESSIBILITY_LIVE_REGION_POLITE
            details.addView(peerHardware)
        }
        addView(details, fullWidth())
        ViewCompat.setAccessibilityPaneTitle(this, title)
    }

    var ipEvidence: ((List<OverviewRouteEvidence>) -> Unit)? = null
    var addIpButton: View? = null
        private set

    fun pairedNetwork(ping: ((View) -> Unit)? = null, add: ((View) -> Unit)? = null, refresh: (() -> Unit)? = null): LinearLayout {
        val peer = checkNotNull(peerTitle)
        val card = vertical().apply {
            decorate()
            addView(LinearLayout(context).apply {
                gravity = Gravity.CENTER_VERTICAL
                addView(heading(R.string.this_device_network, 16f), LayoutParams(0, -2, 1f))
                if (add != null) {
                    addIpButton = squareAction(R.string.peer_ip_add, R.drawable.ic_pairing_plus,
                        context.getString(R.string.peer_ip_add), add).also { addView(it, LayoutParams(dp(48), dp(48))) }
                }
                if (ping != null) {
                    addView(squareAction(R.string.ping_title, R.drawable.ic_pairing_pulse,
                        context.getString(R.string.ping_title, peer), ping), LayoutParams(dp(48), dp(48)))
                }
                if (refresh != null) {
                    routeRetry = squareAction(R.string.peer_ip_refresh, R.drawable.ic_pairing_refresh,
                        context.getString(R.string.paired_route_retry)) { refresh() }
                        .also { addView(it, LayoutParams(dp(48), dp(48))) }
                }
            }, LayoutParams(-1, -2))
        }
        details.addView(card, fullWidth())
        return vertical().also { card.addView(it, fullWidth()) }
    }

    fun addRecoveryCard(retry: () -> Unit) {
        check(peerTitle != null)
        details.addView(vertical().apply {
            decorate()
            addView(LinearLayout(context).apply {
                gravity = Gravity.CENTER_VERTICAL
                addView(heading(R.string.paired_route_health, 16f), LayoutParams(0, -2, 1f))
                routeRetry = squareAction(R.string.paired_route_retry, R.drawable.ic_pairing_refresh,
                    context.getString(R.string.paired_route_retry)) { retry() }
                    .also { addView(it, LayoutParams(dp(48), dp(48))) }
            }, LayoutParams(-1, -2))
            addView(routeStatus)
            addView(routeEvidence)
        }, fullWidth())
    }

    private fun mode(route: SavedConnection) = context.getString(
        R.string.pairing_lan)

    fun showRouteEvidence(evidence: List<OverviewRouteEvidence>, searching: Boolean, retryAt: Long? = null) {
        routeRetry?.isEnabled = !searching
        ipEvidence?.let { render -> render(evidence); return }
        val changedTime = this.retryAt != retryAt
        this.retryAt = retryAt
        val rows = evidence to searching
        if (rows == renderedRoutes) {
            if (changedTime) updateRouteCountdown()
            return
        }
        renderedRoutes = rows
        val countdowns = mutableListOf<TextView>()
        routeStatus.visibility = if (evidence.isEmpty()) VISIBLE else GONE
        routeStatus.setText(if (searching) R.string.paired_route_searching else R.string.paired_route_empty)
        routeEvidence.removeAllViews()
        if (evidence.isEmpty()) countdowns.add(label("", 13f, muted = true).also(routeEvidence::addView))
        for ((route, lastHealth) in evidence.sortedBy { it.route.mode.ordinal }) {
            val health = if (!searching && lastHealth == OverviewRouteHealth.SEARCHING)
                OverviewRouteHealth.NEVER_VERIFIED else lastHealth
            routeEvidence.addView(label(mode(route), 14f, bold = true).apply { setPadding(0, dp(8), 0, 0) })
            routeEvidence.addView(label(route.host, 13f, muted = true).apply { typeface = Typeface.MONOSPACE })
            routeEvidence.addView(label(context.getString(when (health) {
                OverviewRouteHealth.NEVER_VERIFIED -> R.string.paired_route_never_verified
                OverviewRouteHealth.SEARCHING -> R.string.paired_route_searching
                OverviewRouteHealth.VERIFIED -> R.string.paired_route_verified
                OverviewRouteHealth.UNAVAILABLE -> R.string.paired_route_unavailable
                OverviewRouteHealth.REJECTED -> R.string.paired_route_rejected
            }), 13f, muted = health != OverviewRouteHealth.VERIFIED))
            if (health == OverviewRouteHealth.UNAVAILABLE || health == OverviewRouteHealth.REJECTED) {
                countdowns.add(label("", 13f, muted = true).also(routeEvidence::addView))
            }
        }
        countdownLabels = countdowns
        updateRouteCountdown()
    }

    private fun updateRouteCountdown() {
        removeCallbacks(countDown)
        val remaining = (retryAt ?: 0L) - SystemClock.elapsedRealtime()
        val seconds = ((remaining + 999) / 1000).toInt()
        for (label in countdownLabels) {
            label.visibility = if (remaining > 0) VISIBLE else GONE
            if (remaining > 0) label.text = resources.getQuantityString(R.plurals.paired_route_retry_in, seconds, seconds)
        }
        if (remaining > 0 && countdownLabels.isNotEmpty()) {
            postDelayed(countDown, (remaining - (seconds - 1) * 1000L).coerceAtLeast(16L))
        }
    }

    fun stopRouteCountdown() {
        retryAt = null
        updateRouteCountdown()
    }

    override fun onDetachedFromWindow() {
        stopRouteCountdown()
        super.onDetachedFromWindow()
    }

    fun showPeer(status: Int, specs: DeviceHardware? = null, retry: (() -> Unit)? = null, used: SavedConnection? = null) {
        check(peerTitle != null)
        subtitle.setText(status)
        routeUsed.visibility = if (used == null) GONE else VISIBLE
        if (used != null) routeUsed.text = context.getString(R.string.paired_route_used, mode(used), used.host)
        modelLabel.visibility = if (specs == null) GONE else VISIBLE
        modelLabel.text = specs?.model ?: unknown
        peerHardware.removeAllViews()
        retry?.let { peerHardware.addView(action(R.string.paired_overview_retry).apply { setOnClickListener { retry() } }) }
        specs?.let {
            hardwareCards(peerHardware, it.storageTotal, it.storageFree, it.processor, it.logicalProcessors, it.ramBytes)
            pair(sensorCard(it.sensors), disclosure(R.string.this_device_more) {
                field(R.string.this_device_os, it.os)
                field(R.string.this_device_abi, it.architecture)
            }, peerHardware)
        }
    }

    private fun hardwareCards(container: LinearLayout, total: Long?, available: Long?, processor: String?,
        processors: Int?, ramBytes: Long?) {
        val storage = card(R.string.this_device_storage).apply {
            if (total == null || available == null) addView(label(unknown, 15f))
            else {
                addView(label(context.getString(R.string.this_device_storage_free, size(available)), 21f, bold = true))
                val used = total - available
                val usage = context.getString(R.string.this_device_storage_usage, size(used), size(total))
                addView(ProgressBar(context, null, android.R.attr.progressBarStyleHorizontal).apply {
                    max = 1000
                    progress = (used.toDouble() / total * max).toInt()
                    progressTintList = ColorStateList.valueOf(context.getColor(R.color.service_accent))
                    progressBackgroundTintList = ColorStateList.valueOf(context.getColor(R.color.service_divider))
                    contentDescription = context.getString(R.string.this_device_storage_meter)
                }, LayoutParams(-1, dp(16)).apply { topMargin = dp(5); bottomMargin = dp(4) })
                addView(label(usage, 14f, muted = true))
            }
        }
        val hardware = card(R.string.this_device_hardware).apply {
            field(R.string.this_device_processor, processor)
            field(R.string.this_device_cpu_cores, processors?.let { NumberFormat.getIntegerInstance().format(it) })
            field(R.string.this_device_memory, ramBytes?.let(::size))
        }
        pair(storage, hardware, container)
    }

    private fun sensorCard(sensors: List<String>?) = disclosure(R.string.this_device_sensors, sensors?.size?.let {
        resources.getQuantityString(R.plurals.this_device_sensor_count, it, it)
    }) {
        if (sensors == null) addView(label(unknown, 14f))
        else sensors.forEach { addView(label(it, 14f).apply { setPadding(0, dp(3), 0, dp(3)) }) }
    }

    fun show(specs: LocalDeviceSpecs.Snapshot) {
        check(peerTitle == null)
        subtitle.text = listOfNotNull(specs.name?.takeUnless { it.equals(LocalDeviceSpecs.model, ignoreCase = true) }, platform)
            .joinToString("\n")
        details.removeAllViews()
        hardwareCards(details, specs.storage?.total, specs.storage?.available, specs.processor, specs.logicalProcessors, specs.ramBytes)
        details.addView(network(specs), fullWidth())
        pair(
            sensorCard(specs.sensors),
            disclosure(R.string.this_device_more) {
                field(R.string.this_device_os, android.os.Build.VERSION.RELEASE)
                field(R.string.this_device_abi, android.os.Build.SUPPORTED_ABIS.joinToString().ifBlank { null })
                field(R.string.this_device_resolution, specs.display?.let {
                    context.getString(R.string.this_device_pixels, it.physicalWidth, it.physicalHeight)
                })
                field(R.string.this_device_refresh, specs.display?.let {
                    context.getString(R.string.this_device_hz, NumberFormat.getNumberInstance().apply {
                        maximumFractionDigits = 2
                    }.format(it.refreshRate))
                })
                field(R.string.this_device_battery, specs.batteryPercent?.let { NumberFormat.getPercentInstance().format(it / 100.0) })
                field(R.string.this_device_bluetooth, support(specs.bluetooth))
                field(R.string.this_device_nfc, support(specs.nfc))
                field(R.string.this_device_usb_host, support(specs.usbHost))
            },
        )
    }

    private fun network(specs: LocalDeviceSpecs.Snapshot) = card(R.string.this_device_network).apply {
        val links = specs.links
        val wifiLinks = links?.forTransport(NetworkCapabilities.TRANSPORT_WIFI)
        val addresses = vertical().apply {
            field(R.string.this_device_wifi_connection, connected(wifiLinks))
            val transports = listOf(NetworkCapabilities.TRANSPORT_WIFI to R.string.this_device_wifi,
                NetworkCapabilities.TRANSPORT_ETHERNET to R.string.this_device_ethernet,
                NetworkCapabilities.TRANSPORT_CELLULAR to R.string.this_device_cellular,
                NetworkCapabilities.TRANSPORT_VPN to R.string.this_device_vpn)
            for ((transport, name) in transports) {
                val matching = links?.forTransport(transport)
                if (transport == NetworkCapabilities.TRANSPORT_VPN) field(name, connected(matching))
                if (!matching.isNullOrEmpty() || transport == NetworkCapabilities.TRANSPORT_WIFI) {
                    val transportName = context.getString(name)
                    field(context.getString(R.string.this_device_ipv4, transportName), ipAddresses(matching) { it.ipv4 }, mono = true)
                    field(context.getString(R.string.this_device_ipv6, transportName), ipAddresses(matching) { it.ipv6 }, mono = true)
                }
            }
        }
        val capabilities = vertical().apply {
            val wifi = specs.wifi
            field(R.string.this_device_wifi_capability, if (wifi.standards.isEmpty()) support(wifi.supported)
                else context.getString(R.string.this_device_wifi_protocols, wifi.standards.joinToString(" · ")))
            field(R.string.this_device_wifi_bands, wifi.bands.joinToString(" / ").ifBlank { null })
            field(R.string.this_device_connected_band, if (wifiLinks?.isEmpty() == true) connected(wifiLinks)
                else wifiLinks?.mapNotNull { it.wifiBand }?.distinct()?.joinToString(" / ")?.ifBlank { null })
        }
        if (columns) addView(sideBySide(addresses, capabilities))
        else { addView(addresses); addView(capabilities) }
    }

    private fun ipAddresses(links: List<LocalDeviceSpecs.Link>?, addresses: (LocalDeviceSpecs.Link) -> List<String>?): String? =
        if (links?.isEmpty() == true) connected(links) else links?.flatMap { addresses(it).orEmpty() }
            ?.distinct()?.joinToString("\n")?.ifBlank { null }

    private fun connected(links: List<LocalDeviceSpecs.Link>?): String? = links?.let {
        context.getString(if (it.isEmpty()) R.string.this_device_not_connected else R.string.this_device_connected)
    }

    private fun support(supported: Boolean) = context.getString(
        if (supported) R.string.this_device_wifi_supported else R.string.this_device_wifi_unsupported)

    private fun pair(start: View, end: View, container: LinearLayout = details) {
        if (columns) container.addView(sideBySide(start, end, stretch = true), fullWidth())
        else { container.addView(start, fullWidth()); container.addView(end, fullWidth()) }
    }

    private fun sideBySide(start: View, end: View, stretch: Boolean = false) = LinearLayout(context).apply {
        orientation = HORIZONTAL
        val height = if (stretch) -1 else -2
        addView(start, LayoutParams(0, height, 1f).apply { marginEnd = dp(12) })
        addView(end, LayoutParams(0, height, 1f))
    }

    private fun disclosure(title: Int, summary: String? = null, read: LinearLayout.() -> Unit) = vertical().apply {
        decorate()
        val body = vertical().apply { visibility = GONE; read() }
        val toggle = action(title).apply {
            if (summary != null) text = context.getString(R.string.this_device_disclosure_summary, text, summary)
            fun update(expanded: Boolean) {
                val icon = context.getDrawable(if (expanded) R.drawable.ic_pairing_chevron_up else R.drawable.ic_pairing_chevron)
                icon?.setBounds(0, 0, dp(18), dp(18))
                setCompoundDrawablesRelative(null, null, icon, null)
                ViewCompat.setStateDescription(this, context.getString(
                    if (expanded) R.string.connection_tools_expanded else R.string.connection_tools_collapsed))
            }
            update(false)
            setOnClickListener {
                val expanded = body.visibility != VISIBLE
                body.visibility = if (expanded) VISIBLE else GONE
                update(expanded)
            }
        }
        addView(toggle, LayoutParams(-1, -2))
        addView(body)
    }

    private fun squareAction(title: Int, icon: Int, name: String, run: (View) -> Unit) = action(title, icon).apply {
        text = ""
        contentDescription = name
        tooltipText = name
        minWidth = 0
        minimumWidth = 0
        compoundDrawablePadding = 0
        val glyph = compoundDrawablesRelative[0].intrinsicWidth
        val inset = ((dp(48) - glyph) / 2).coerceAtLeast(0)
        setPaddingRelative(inset, 0, inset, 0)
        setOnClickListener(run)
    }

    private fun action(title: Int, icon: Int = 0) = Button(context).apply {
        setText(title)
        isAllCaps = false
        minHeight = dp(48)
        gravity = Gravity.START or Gravity.CENTER_VERTICAL
        setPaddingRelative(dp(5), dp(3), dp(5), dp(3))
        letterSpacing = 0f
        setTextColor(context.getColorStateList(R.color.service_text_action))
        backgroundTintList = null
        background = RippleDrawable(ColorStateList.valueOf(0x339ECFB6), null,
            GradientDrawable().apply { cornerRadius = dp(8).toFloat(); setColor(Color.WHITE) })
        stateListAnimator = null
        if (icon != 0) setCompoundDrawablesRelativeWithIntrinsicBounds(icon, 0, 0, 0)
        compoundDrawableTintList = context.getColorStateList(R.color.service_text_action)
        compoundDrawablePadding = dp(7)
    }

    private fun card(title: Int) = vertical().apply { decorate(); addView(heading(title, 16f)) }
    private fun vertical() = LinearLayout(context).apply { orientation = VERTICAL }
    private fun LinearLayout.decorate() {
        background = GradientDrawable().apply {
            cornerRadius = dp(12).toFloat()
            setColor(context.getColor(R.color.service_detail_card))
            setStroke(dp(1), context.getColor(R.color.service_divider))
        }
        setPadding(dp(14), dp(12), dp(14), dp(12))
    }

    private fun LinearLayout.field(name: Int, value: String?) = field(context.getString(name), value)
    private fun LinearLayout.field(name: String, value: String?, mono: Boolean = false) {
        addView(label(name, 13f, muted = true).apply { setPadding(0, dp(8), 0, dp(2)) })
        addView(label(value ?: unknown, 15f).apply {
            if (mono && value != null) {
                typeface = Typeface.MONOSPACE
                textDirection = TEXT_DIRECTION_LTR
            }
        })
    }

    private fun heading(title: Int, size: Float) = label(context.getString(title), size, bold = true).apply {
        ViewCompat.setAccessibilityHeading(this, true)
    }
    private fun label(value: String, size: Float, bold: Boolean = false, muted: Boolean = false) = TextView(context).apply {
        text = value
        textSize = size
        setTextColor(context.getColor(if (muted) R.color.service_muted else R.color.service_text))
        if (bold) setTypeface(null, Typeface.BOLD)
    }
    private fun size(bytes: Long): String {
        val gib = bytes >= 1_073_741_824L
        val units = if (gib) bytes / 1_073_741_824.0 else bytes / 1_048_576.0
        val value = NumberFormat.getNumberInstance().apply { maximumFractionDigits = 1 }.format(units)
        return context.getString(if (gib) R.string.this_device_gib else R.string.this_device_mib, value)
    }
    private fun fullWidth() = LayoutParams(-1, -2).apply { topMargin = dp(10) }
    private fun dp(value: Int) = (resources.displayMetrics.density * value + 0.5f).toInt()
}
