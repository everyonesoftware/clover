package com.everyonesoftware.clover.service.pairing.ui

import android.annotation.SuppressLint
import android.content.Context
import android.content.res.ColorStateList
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.RippleDrawable
import android.net.NetworkCapabilities
import android.text.format.Formatter
import android.view.Gravity
import android.view.View
import android.widget.Button
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import androidx.core.view.ViewCompat
import com.everyonesoftware.clover.service.R
import java.text.NumberFormat

/** Native, read-only presentation of a fresh local snapshot. */
@SuppressLint("ViewConstructor") // Built programmatically with the selected layout and Back action.
internal class ThisDeviceView(context: Context, private val columns: Boolean, back: () -> Unit) : LinearLayout(context) {
    private val unknown = context.getString(R.string.this_device_unknown)
    val backButton = action(R.string.pairing_back, R.drawable.ic_add_device_back).apply {
        contentDescription = context.getString(R.string.pairing_back_to_devices)
        setOnClickListener { back() }
    }
    private val platform = LocalDeviceSpecs.manufacturer?.let { context.getString(R.string.this_device_platform, it) }
        ?: context.getString(R.string.this_device_android)
    private val subtitle = label(platform, 14f, muted = true)
    private val details = vertical()

    init {
        orientation = VERTICAL
        setPadding(dp(20), dp(12), dp(20), dp(24))
        addView(backButton, LayoutParams(-2, -2))
        addView(heading(R.string.this_device, 26f), LayoutParams(-1, -2).apply { bottomMargin = dp(12) })
        val hero = LinearLayout(context).apply {
            orientation = HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            decorate()
            addView(ImageView(context).apply {
                setImageResource(if (LocalDeviceSpecs.isPixel10) R.drawable.device_pixel_10 else R.drawable.device_phone)
                importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO
                scaleType = ImageView.ScaleType.FIT_CENTER
            }, LayoutParams(dp(84), dp(92)))
            addView(vertical().apply {
                addView(label(LocalDeviceSpecs.model ?: unknown, 23f, bold = true))
                addView(subtitle)
            }, LayoutParams(0, -2, 1f).apply { marginStart = dp(14) })
        }
        addView(hero, fullWidth())
        details.accessibilityLiveRegion = ACCESSIBILITY_LIVE_REGION_POLITE
        details.addView(label(context.getString(R.string.this_device_loading), 14f, muted = true))
        addView(details, fullWidth())
        ViewCompat.setAccessibilityPaneTitle(this, context.getString(R.string.this_device))
    }

    fun show(specs: LocalDeviceSpecs.Snapshot) {
        subtitle.text = listOfNotNull(specs.name?.takeUnless { it.equals(LocalDeviceSpecs.model, ignoreCase = true) }, platform)
            .joinToString("\n")
        details.removeAllViews()
        val storage = card(R.string.this_device_storage).apply {
            val storage = specs.storage
            if (storage == null) addView(label(unknown, 15f))
            else {
                addView(label(context.getString(R.string.this_device_storage_free, size(storage.available)), 21f, bold = true))
                val used = storage.total - storage.available
                val usage = context.getString(R.string.this_device_storage_usage, size(used), size(storage.total))
                addView(ProgressBar(context, null, android.R.attr.progressBarStyleHorizontal).apply {
                    max = 1000
                    progress = (used.toDouble() / storage.total * max).toInt()
                    progressTintList = ColorStateList.valueOf(context.getColor(R.color.service_accent))
                    progressBackgroundTintList = ColorStateList.valueOf(context.getColor(R.color.service_divider))
                    contentDescription = context.getString(R.string.this_device_storage_meter)
                }, LayoutParams(-1, dp(16)).apply { topMargin = dp(5); bottomMargin = dp(4) })
                addView(label(usage, 14f, muted = true))
            }
        }
        val hardware = card(R.string.this_device_hardware).apply {
            field(R.string.this_device_processor, specs.processor)
            field(R.string.this_device_cpu_cores, NumberFormat.getIntegerInstance().format(specs.logicalProcessors))
            field(R.string.this_device_memory, specs.ramBytes?.let(::size))
        }
        pair(storage, hardware)
        details.addView(network(specs), fullWidth())
        pair(
            disclosure(R.string.this_device_sensors, specs.sensors?.size?.let {
                resources.getQuantityString(R.plurals.this_device_sensor_count, it, it)
            }) {
                if (specs.sensors == null) addView(label(unknown, 14f))
                else specs.sensors.forEach { addView(label(it, 14f).apply { setPadding(0, dp(3), 0, dp(3)) }) }
            },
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

    private fun pair(start: View, end: View) {
        if (columns) details.addView(sideBySide(start, end, stretch = true), fullWidth())
        else { details.addView(start, fullWidth()); details.addView(end, fullWidth()) }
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
    private fun size(bytes: Long) = Formatter.formatFileSize(context, bytes)
    private fun fullWidth() = LayoutParams(-1, -2).apply { topMargin = dp(10) }
    private fun dp(value: Int) = (resources.displayMetrics.density * value + 0.5f).toInt()
}
