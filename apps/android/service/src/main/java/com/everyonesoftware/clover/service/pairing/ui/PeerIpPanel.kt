package com.everyonesoftware.clover.service.pairing.ui

import android.app.AlertDialog
import android.app.Dialog
import android.content.Context
import android.content.res.ColorStateList
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.ColorDrawable
import android.graphics.drawable.GradientDrawable
import android.os.Handler
import android.os.Looper
import android.text.InputType
import android.view.Gravity
import android.view.View
import android.view.Window
import android.view.WindowManager
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import androidx.core.view.ViewCompat
import com.everyonesoftware.clover.service.R
import com.everyonesoftware.clover.service.pairing.ForegroundOverview
import com.everyonesoftware.clover.service.pairing.OverviewRouteEvidence
import com.everyonesoftware.clover.service.pairing.OverviewRouteHealth
import com.everyonesoftware.clover.service.pairing.PairingCancellation
import com.everyonesoftware.clover.service.pairing.PairingEnrollment
import com.everyonesoftware.clover.service.pairing.PairingPeer
import com.everyonesoftware.clover.service.pairing.PeerIpEditError
import com.everyonesoftware.clover.service.pairing.PeerIpProblem
import com.everyonesoftware.clover.service.pairing.PeerIpSnapshot
import com.everyonesoftware.clover.service.pairing.overviewIpAddress
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.CancellationException
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit

internal class PeerIpActions(val read: (PairingPeer) -> PeerIpSnapshot,
    val change: (PairingEnrollment, String?, String?, ForegroundOverview, PairingCancellation) -> PeerIpSnapshot)

/** Each panel owns its draft and captures the exact enrollment that supplied the displayed rows. */
internal class PeerIpPanel(private val context: Context, container: LinearLayout, private val peer: PairingPeer,
    private val actions: PeerIpActions, private val session: () -> ForegroundOverview?, private val active: () -> Boolean,
    private val addAnchor: View) : AutoCloseable {
    private val main = Handler(Looper.getMainLooper())
    private val rows = LinearLayout(context).apply { orientation = LinearLayout.VERTICAL }
    private val notice = label(muted = true).apply { accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE }
    private var snapshot: PeerIpSnapshot? = null
    private var evidence = emptyMap<String, OverviewRouteHealth>()
    private var loading = false
    private var pendingRead = false
    private var readFailed = false
    private var closed = false
    private var dialog: Dialog? = null
    private var request: PairingCancellation? = null
    private var justVerified: String? = null

    init {
        container.addView(label(context.getString(R.string.peer_ip_heading), bold = true).apply {
            ViewCompat.setAccessibilityHeading(this, true)
        })
        container.addView(rows)
        container.addView(label(context.getString(R.string.peer_ip_local_only), muted = true))
        container.addView(notice)
        message(null)
        render()
    }

    fun reload() {
        if (!live()) return
        if (loading || request != null) { pendingRead = true; return }
        loading = true
        pendingRead = false
        submit({ actions.read(peer) }) { result ->
            loading = false
            if (!live()) return@submit
            val prior = snapshot
            if (result.isFailure) readFailed = true
            else {
                readFailed = false
                val fresh = result.getOrThrow()
                if (prior != null && fresh.enrollment != prior.enrollment) dismiss()
                snapshot = fresh
            }
            if (prior != snapshot || prior == null || result.isFailure) render()
            if (pendingRead) reload()
        }
    }

    fun updateEvidence(entries: List<OverviewRouteEvidence>) {
        val updated = entries.associate { it.route.host to it.health }
        val addressesChanged = updated.keys != evidence.keys
        if (updated == evidence) return
        evidence = updated
        if (justVerified?.let { it in updated && updated[it] != OverviewRouteHealth.NEVER_VERIFIED } == true) justVerified = null
        render()
        if (addressesChanged) reload()
    }

    fun add(anchor: View) = edit(null, anchor)

    private fun edit(old: String?, anchor: View) {
        if (!live() || dialog != null || request != null) return
        val enrollment = snapshot?.enrollment ?: run { message(R.string.peer_ip_read_failed); reload(); return }
        if (readFailed) { message(R.string.peer_ip_read_failed); reload(); return }
        val title = context.getString(if (old == null) R.string.peer_ip_add else R.string.peer_ip_edit)
        val sheet = Dialog(context)
        sheet.requestWindowFeature(Window.FEATURE_NO_TITLE)
        sheet.setTitle(title)
        val input = EditText(context).apply {
            id = View.generateViewId()
            setSingleLine()
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            importantForAutofill = View.IMPORTANT_FOR_AUTOFILL_NO
            hint = context.getString(R.string.peer_ip_example)
            setText(old.orEmpty())
        }
        val inline = label(muted = true).apply { accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE }
        val save = Button(context).apply { isAllCaps = false; setText(R.string.peer_ip_save); minHeight = dp(48) }
        val cancel = Button(context).apply {
            isAllCaps = false
            setText(R.string.pairing_cancel)
            minHeight = dp(48)
            setOnClickListener { dismiss() }
        }
        fun feedback(id: Int?) {
            inline.visibility = if (id == null) View.GONE else View.VISIBLE
            inline.text = id?.let(context::getString).orEmpty()
        }
        save.setOnClickListener {
            val host = input.text.toString()
            if (overviewIpAddress(host) == null) { feedback(R.string.peer_ip_invalid); return@setOnClickListener }
            if (host != old && snapshot?.rows?.any { it.host == host } == true) {
                feedback(R.string.peer_ip_duplicate); return@setOnClickListener
            }
            save.isEnabled = false
            input.isEnabled = false
            feedback(R.string.peer_ip_verifying)
            change(enrollment, old, host) { error ->
                if (dialog !== sheet) return@change
                if (error == null) sheet.dismiss()
                else { feedback(error); save.isEnabled = true; input.isEnabled = true }
            }
        }
        feedback(null)
        sheet.setContentView(ScrollView(context).apply {
            addView(LinearLayout(context).apply {
                orientation = LinearLayout.VERTICAL
                background = GradientDrawable().apply {
                    val radius = dp(24).toFloat()
                    cornerRadii = floatArrayOf(radius, radius, radius, radius, 0f, 0f, 0f, 0f)
                    setColor(context.getColor(R.color.service_detail_card))
                }
                setPadding(dp(20), dp(16), dp(20), dp(16))
                ViewCompat.setAccessibilityPaneTitle(this, title)
                addView(label(title, bold = true, size = 22f).apply { ViewCompat.setAccessibilityHeading(this, true) })
                addView(label(context.getString(R.string.peer_ip_sheet_help), muted = true))
                addView(label(context.getString(R.string.peer_ip_field), bold = true).apply { labelFor = input.id })
                addView(input, LinearLayout.LayoutParams(-1, -2))
                addView(inline)
                addView(LinearLayout(context).apply {
                    gravity = Gravity.END
                    addView(cancel)
                    addView(save)
                })
            })
        })
        attach(sheet, anchor)
        sheet.window?.apply {
            setBackgroundDrawable(ColorDrawable(Color.TRANSPARENT))
            setGravity(Gravity.BOTTOM or Gravity.CENTER_HORIZONTAL)
            setLayout(if (context.resources.configuration.screenWidthDp > 560) dp(560) else -1, -2)
            setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE or WindowManager.LayoutParams.SOFT_INPUT_STATE_ALWAYS_HIDDEN)
        }
        input.requestFocus()
    }

    private fun remove(host: String, anchor: View) {
        if (!live() || dialog != null || request != null || readFailed) return
        val enrollment = snapshot?.enrollment ?: return
        val confirm = AlertDialog.Builder(context).setTitle(R.string.peer_ip_remove_title)
            .setMessage(context.getString(R.string.peer_ip_remove_help, host, peer.name))
            .setNegativeButton(R.string.pairing_cancel, null)
            .setPositiveButton(R.string.peer_ip_remove, null).create()
        attach(confirm, anchor)
        confirm.getButton(AlertDialog.BUTTON_NEGATIVE).requestFocus()
        confirm.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener {
            confirm.getButton(AlertDialog.BUTTON_POSITIVE).isEnabled = false
            change(enrollment, host, null) { error ->
                if (dialog === confirm) confirm.dismiss()
                message(error)
            }
        }
    }

    private fun change(enrollment: PairingEnrollment, old: String?, new: String?, done: (Int?) -> Unit) {
        val scope = session()?.takeIf { it.isOpen }
        if (!live() || scope == null || request != null) { done(R.string.peer_ip_changed); return }
        val cancel = PairingCancellation()
        request = cancel
        message(null)
        submit({ actions.change(enrollment, old, new, scope, cancel) }) { result ->
            if (request === cancel) request = null
            if (!live()) return@submit
            val failure = result.exceptionOrNull()
            if (failure == null) {
                snapshot = result.getOrThrow()
                justVerified = new
                if (old != null) evidence = evidence - old
                done(null)
                render()
            } else if (failure !is CancellationException && dialog != null) {
                done(error(failure))
            }
            if (pendingRead) reload()
        }
    }

    private fun attach(surface: Dialog, anchor: View) {
        dialog = surface
        surface.setOnDismissListener {
            if (dialog === surface) {
                dialog = null
                request?.cancel()
            }
            if (live() && !anchor.isInTouchMode) {
                if (anchor.isAttachedToWindow) anchor.requestFocus() else addAnchor.requestFocus()
            }
        }
        surface.show()
    }

    fun dismiss() {
        request?.cancel()
        dialog?.dismiss()
        dialog = null
    }

    override fun close() { closed = true; dismiss() }

    private fun render() {
        val focused = rows.findFocus()?.contentDescription
        rows.removeAllViews()
        val saved = snapshot?.rows.orEmpty()
        if (saved.isEmpty()) {
            rows.addView(label(context.getString(when {
                readFailed -> R.string.peer_ip_read_failed
                snapshot == null -> R.string.peer_ip_loading
                else -> R.string.peer_ip_empty
            }), muted = true))
        }
        for ((host, manual) in saved) {
            val line = LinearLayout(context).apply { gravity = Gravity.CENTER_VERTICAL }
            line.addView(LinearLayout(context).apply {
                orientation = LinearLayout.VERTICAL
                addView(label(host, bold = true).apply { typeface = Typeface.MONOSPACE })
                addView(label(context.getString(if (manual) R.string.peer_ip_manual else R.string.peer_ip_automatic), muted = true))
                val health = if (justVerified == host) OverviewRouteHealth.VERIFIED else evidence[host]
                addView(label(context.getString(when (health) {
                    OverviewRouteHealth.SEARCHING -> R.string.paired_route_searching
                    OverviewRouteHealth.VERIFIED -> R.string.paired_route_verified
                    OverviewRouteHealth.UNAVAILABLE -> R.string.paired_route_unavailable
                    OverviewRouteHealth.REJECTED -> R.string.paired_route_rejected
                    else -> R.string.paired_route_never_verified
                }), muted = health != OverviewRouteHealth.VERIFIED))
            }, LinearLayout.LayoutParams(0, -2, 1f))
            val edit = icon(R.drawable.ic_peer_ip_edit, R.string.peer_ip_edit, context.getString(R.string.peer_ip_edit_named, host)) { edit(host, it) }
            val remove = icon(R.drawable.ic_peer_ip_remove, R.string.peer_ip_remove, context.getString(R.string.peer_ip_remove_named, host)) { remove(host, it) }
            line.addView(edit, LinearLayout.LayoutParams(dp(48), dp(48)))
            line.addView(remove, LinearLayout.LayoutParams(dp(48), dp(48)))
            rows.addView(line, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(6); bottomMargin = dp(6) })
            if (focused != null) listOf(edit, remove).firstOrNull { it.contentDescription == focused }?.requestFocus()
        }
        if (focused != null && rows.findFocus() == null) addAnchor.requestFocus()
    }

    private fun icon(drawable: Int, tip: Int, name: String, click: (View) -> Unit) = Button(context).apply {
        contentDescription = name
        tooltipText = context.getString(tip)
        minWidth = 0
        minHeight = 0
        setPaddingRelative(dp(14), 0, 0, 0)
        setCompoundDrawablesRelative(context.getDrawable(drawable)?.apply { setBounds(0, 0, dp(20), dp(20)) }, null, null, null)
        compoundDrawableTintList = ColorStateList.valueOf(context.getColor(R.color.service_text))
        setOnClickListener(click)
    }

    private fun label(value: String = "", muted: Boolean = false, bold: Boolean = false, size: Float = 14f) = TextView(context).apply {
        text = value
        textSize = size
        setTextColor(context.getColor(if (muted) R.color.service_muted else R.color.service_text))
        if (bold) setTypeface(typeface, Typeface.BOLD)
    }

    private fun message(value: Int?) {
        notice.visibility = if (value == null) View.GONE else View.VISIBLE
        notice.text = value?.let(context::getString).orEmpty()
    }

    private fun error(failure: Throwable) = when ((failure as? PeerIpEditError)?.problem) {
        PeerIpProblem.INVALID -> R.string.peer_ip_invalid
        PeerIpProblem.OFF_LINK -> R.string.peer_ip_off_link
        PeerIpProblem.UNREACHABLE -> R.string.peer_ip_unreachable
        PeerIpProblem.REJECTED -> R.string.peer_ip_rejected
        PeerIpProblem.DUPLICATE -> R.string.peer_ip_duplicate
        PeerIpProblem.CHANGED -> R.string.peer_ip_changed
        PeerIpProblem.LIMIT -> R.string.peer_ip_limit
        null -> R.string.peer_ip_write_failed
    }

    private fun live() = !closed && active()
    private fun dp(value: Int) = (context.resources.displayMetrics.density * value + .5f).toInt()

    private fun <T> submit(work: () -> T, ready: (Result<T>) -> Unit) {
        try { io.execute { val result = runCatching(work); main.post { ready(result) } } }
        catch (failure: RejectedExecutionException) { ready(Result.failure(failure)) }
    }

    private companion object {
        val io = ThreadPoolExecutor(1, 1, 30, TimeUnit.SECONDS, ArrayBlockingQueue(4))
            .apply { allowCoreThreadTimeOut(true) }
    }
}