package com.everyonesoftware.clover.service.pairing.ui

import android.annotation.SuppressLint
import android.app.Dialog
import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.DashPathEffect
import android.graphics.Paint
import android.graphics.Typeface
import android.graphics.drawable.ColorDrawable
import android.graphics.drawable.GradientDrawable
import android.os.Handler
import android.os.Looper
import android.util.TypedValue
import android.view.Gravity
import android.view.View
import android.view.Window
import android.widget.Button
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import androidx.core.view.ViewCompat
import com.everyonesoftware.clover.service.R
import com.everyonesoftware.clover.service.pairing.PING_COUNT
import com.everyonesoftware.clover.service.pairing.PairingCancellation
import com.everyonesoftware.clover.service.pairing.PingProgress
import com.everyonesoftware.clover.service.pairing.PingStatus
import java.text.NumberFormat
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import kotlin.math.ceil
import kotlin.math.log10
import kotlin.math.pow

internal typealias PingAction = (PairingCancellation, (PingProgress) -> Unit) -> Unit

/** Native, modal bottom sheet. All view state and run ownership live on the main thread. */
internal class PeerPingSheet(private val context: Context, peer: String, private val prepare: () -> PingAction?,
    private val dismissed: () -> Unit) : AutoCloseable {
    private val dialog = Dialog(context)
    private val main = Handler(Looper.getMainLooper())
    private var request: PairingCancellation? = null
    private var worker: Runnable? = null
    private var progress = PingProgress(emptyList(), PingStatus.READY)
    private val title = context.getString(R.string.ping_title, peer)
    private val latest = label(size = 28f, bold = true)
    private val chart = PingChart(context)
    private val best = label(size = 16f, bold = true)
    private val average = label(size = 16f, bold = true)
    private val unanswered = label(size = 16f, bold = true)
    private val status = label(size = 14f, muted = true)
    private val toggle = Button(context).apply {
        isAllCaps = false
        minimumHeight = context.dp(48f)
        setOnClickListener { if (request == null) start() else stop() }
    }

    init {
        dialog.requestWindowFeature(Window.FEATURE_NO_TITLE)
        dialog.setTitle(title)
        val panel = vertical().apply {
            background = GradientDrawable().apply {
                val radius = context.dp(24f).toFloat()
                cornerRadii = floatArrayOf(radius, radius, radius, radius, 0f, 0f, 0f, 0f)
                setColor(context.getColor(R.color.service_detail_card))
            }
            setPadding(context.dp(20f), context.dp(12f), context.dp(20f), context.dp(16f))
            ViewCompat.setAccessibilityPaneTitle(this, title)
            addView(row().apply {
                addView(vertical().apply {
                    addView(label(title, 23f, bold = true).apply { ViewCompat.setAccessibilityHeading(this, true) })
                    addView(label(context.getString(R.string.ping_direct_lan), 14f, muted = true))
                }, LinearLayout.LayoutParams(0, -2, 1f))
                addView(Button(context).apply {
                    text = "×"
                    textSize = 24f
                    contentDescription = context.getString(R.string.ping_close)
                    tooltipText = contentDescription
                    setPadding(0, 0, 0, 0)
                    setOnClickListener { close() }
                }, LinearLayout.LayoutParams(context.dp(48f), context.dp(48f)))
            })
            addView(row().apply {
                addView(label(context.getString(R.string.ping_latest), 14f, muted = true), LinearLayout.LayoutParams(0, -2, 1f))
                addView(latest)
            }, fullWidth(8f))
            addView(chart, fullWidth(8f).apply { height = context.dp(150f) })
            addView(row().apply {
                gravity = Gravity.TOP
                addView(metric(R.string.ping_best, best), metricWidth())
                addView(metric(R.string.ping_average, average), metricWidth(6f))
                addView(metric(R.string.ping_unanswered, unanswered), metricWidth(6f))
            }, fullWidth(10f))
            addView(status, fullWidth(12f))
            addView(toggle, fullWidth(6f))
        }
        dialog.setContentView(ScrollView(context).apply { addView(panel) })
        dialog.setCanceledOnTouchOutside(true)
        dialog.setOnCancelListener { cancelWork() }
        dialog.setOnDismissListener { cancelWork(); dismissed() }
        render(progress)
    }

    fun show() {
        dialog.show()
        dialog.window?.apply {
            setBackgroundDrawable(ColorDrawable(Color.TRANSPARENT))
            setGravity(Gravity.BOTTOM or Gravity.CENTER_HORIZONTAL)
            val width = if (context.resources.configuration.screenWidthDp > 560) context.dp(560f) else -1
            setLayout(width, -2)
        }
        if (!toggle.isInTouchMode) toggle.requestFocus()
    }

    override fun close() {
        cancelWork()
        dialog.dismiss()
    }

    private fun start() {
        val run = prepare()
        if (run == null) {
            render(PingProgress(emptyList(), PingStatus.ROUTE_RETIRED))
            return
        }
        val token = PairingCancellation()
        request = token
        render(PingProgress(emptyList(), PingStatus.RUNNING))
        fun post(result: PingProgress) {
            main.post {
                if (request !== token || !dialog.isShowing) return@post
                if (result.status != PingStatus.RUNNING) {
                    request = null
                    worker = null
                }
                render(result)
            }
        }
        val task = Runnable {
            try {
                token.check()
                run(token, ::post)
            } catch (_: Exception) {
                // Retire an unexpected failure without publishing a timeout or a reading.
                main.post {
                    if (request === token && dialog.isShowing) {
                        request = null
                        worker = null
                        render(progress.copy(status = PingStatus.UNAVAILABLE))
                    }
                }
            }
        }
        worker = task
        try { io.execute(task) } catch (_: RejectedExecutionException) {
            cancelWork()
            render(PingProgress(emptyList(), PingStatus.BUSY))
        }
    }

    private fun stop() {
        cancelWork()
        render(progress.copy(status = PingStatus.STOPPED))
    }

    private fun cancelWork() {
        request?.cancel()
        request = null
        worker?.let(io::remove)
        worker = null
    }

    private fun render(result: PingProgress) {
        progress = result
        val empty = context.getString(R.string.ping_empty)
        val noReply = result.samples.isNotEmpty() && result.samples.last() == null
        latest.text = if (noReply) context.getString(R.string.ping_no_reply) else
            result.samples.lastOrNull()?.let { context.pingMs(it.toDouble() / 1_000_000.0) } ?: empty
        latest.setTextColor(context.getColor(if (noReply) R.color.ping_no_reply_color else R.color.service_accent))
        best.text = result.bestNanos?.let { context.pingMs(it.toDouble() / 1_000_000.0) } ?: empty
        average.text = result.averageNanos?.let { context.pingMs(it / 1_000_000.0) } ?: empty
        unanswered.text = result.unansweredPercent?.let { NumberFormat.getPercentInstance().format(it / 100.0) } ?: empty
        chart.show(result.samples)
        toggle.setText(if (result.status == PingStatus.RUNNING) R.string.ping_stop else R.string.ping_start)
        status.text = when (result.status) {
            PingStatus.READY -> context.getString(R.string.ping_ready, PING_COUNT)
            PingStatus.RUNNING -> context.getString(R.string.ping_running, result.samples.size, PING_COUNT)
            PingStatus.COMPLETE -> context.getString(R.string.ping_complete, result.samples.size)
            PingStatus.INCOMPLETE -> context.getString(R.string.ping_incomplete)
            PingStatus.STOPPED -> context.getString(R.string.ping_stopped)
            PingStatus.NO_ROUTE -> context.getString(R.string.ping_no_route)
            PingStatus.ROUTE_RETIRED -> context.getString(R.string.ping_retired)
            PingStatus.UNAVAILABLE -> context.getString(R.string.ping_unavailable)
            PingStatus.REJECTED -> context.getString(R.string.ping_rejected)
            PingStatus.BUSY -> context.getString(R.string.ping_busy)
        }
    }

    private fun vertical() = LinearLayout(context).apply { orientation = LinearLayout.VERTICAL }
    private fun row() = LinearLayout(context).apply { gravity = Gravity.CENTER_VERTICAL }
    private fun fullWidth(top: Float = 0f) = LinearLayout.LayoutParams(-1, -2).apply { topMargin = context.dp(top) }
    private fun metricWidth(start: Float = 0f) = LinearLayout.LayoutParams(0, -2, 1f).apply { marginStart = context.dp(start) }
    private fun label(value: String = "", size: Float, muted: Boolean = false, bold: Boolean = false) = TextView(context).apply {
        text = value
        textSize = size
        setTextColor(context.getColor(if (muted) R.color.service_muted else R.color.service_text))
        if (bold) setTypeface(typeface, Typeface.BOLD)
    }
    private fun metric(name: Int, value: TextView) = vertical().apply {
        background = roundedBackground(context, R.color.service_tile, 8f)
        setPadding(context.dp(8f), context.dp(6f), context.dp(8f), context.dp(6f))
        addView(label(context.getString(name), 12f, muted = true))
        addView(value)
    }

    private companion object {
        // A retired socket can still be unwinding; allow one successor, never a growing backlog.
        val io = ThreadPoolExecutor(1, 1, 20, TimeUnit.SECONDS, ArrayBlockingQueue(1)) { task ->
            Thread(task, "clover-peer-ping").apply { isDaemon = true }
        }.apply { allowCoreThreadTimeOut(true) }
    }
}

/** Missing replies are marks below the plot, and break the line rather than reading as zero. */
@SuppressLint("ViewConstructor")
private class PingChart(context: Context) : View(context) {
    private val ink = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        textSize = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_SP, 11f, resources.displayMetrics)
    }
    private val accent = context.getColor(R.color.service_accent)
    private val muted = context.getColor(R.color.service_muted)
    private val grid = context.getColor(R.color.service_divider)
    private val missing = context.getColor(R.color.ping_no_reply_color)
    private val dash = DashPathEffect(floatArrayOf(context.dp(3f).toFloat(), context.dp(4f).toFloat()), 0f)
    private val firstLabel = context.getString(R.string.ping_axis_label, 1)
    private val lastLabel = context.getString(R.string.ping_axis_label, PING_COUNT)
    private var values = emptyList<Double?>()
    private var labels = emptyList<String>()
    private var ceiling = 10.0


    init {
        importantForAccessibility = IMPORTANT_FOR_ACCESSIBILITY_YES
        isFocusable = true
        background = roundedBackground(context, R.color.service_background, 10f)
    }

    fun show(samples: List<Long?>) {
        values = samples.map { it?.toDouble()?.div(1_000_000.0) }
        val maximum = maxOf(values.filterNotNull().maxOrNull() ?: 8.0, 0.25) * 1.2
        val step = 10.0.pow(ceil(log10(maximum)) - 1)
        ceiling = ceil(maximum / step) * step
        labels = (0..2).map { context.pingMs(ceiling * it / 2) }

        contentDescription = if (values.isEmpty()) context.getString(R.string.ping_chart_empty) else
            context.getString(R.string.ping_chart_summary, values.joinToString { point ->
                point?.let(context::pingMs) ?: context.getString(R.string.ping_no_reply)
            })
        invalidate()
    }

    override fun onDraw(canvas: Canvas) {
        val padding = context.dp(10f).toFloat()
        ink.strokeWidth = 1f
        val left = padding + (labels.maxOfOrNull(ink::measureText) ?: 0f) + padding
        val right = width - padding
        if (left >= right) return
        val top = padding + ink.textSize / 2
        val bottom = height - padding - ink.textSize * 2
        if (bottom <= top) return
        labels.forEachIndexed { index, label ->
            val y = bottom - (bottom - top) * index / 2
            ink.color = muted
            canvas.drawText(label, padding, y + ink.textSize / 3, ink)
            ink.color = grid
            ink.pathEffect = dash
            canvas.drawLine(left, y, right, y, ink)
            ink.pathEffect = null
        }
        ink.strokeWidth = context.dp(2f).toFloat()
        val first = left + context.dp(5f)
        val span = right - context.dp(5f) - first
        var previousX = 0f
        var previousY = Float.NaN
        values.forEachIndexed { index, value ->
            val x = first + span * index / (PING_COUNT - 1)
            if (value == null) {
                val y = bottom + context.dp(5f)
                val size = context.dp(2.5f)
                ink.color = missing
                canvas.drawLine(x - size, y - size, x + size, y + size, ink)
                canvas.drawLine(x + size, y - size, x - size, y + size, ink)
                previousY = Float.NaN
            } else {
                val y = bottom - ((bottom - top) * value / ceiling).toFloat()
                ink.color = accent
                if (!previousY.isNaN()) canvas.drawLine(previousX, previousY, x, y, ink)
                canvas.drawCircle(x, y, context.dp(3f).toFloat(), ink)
                previousX = x
                previousY = y
            }
        }
        ink.color = muted
        val axis = height - padding
        canvas.drawText(firstLabel, left, axis, ink)
        canvas.drawText(lastLabel, right - ink.measureText(lastLabel), axis, ink)
    }
}

private fun Context.dp(value: Float) = (value * resources.displayMetrics.density + .5f).toInt()
private fun Context.pingMs(ms: Double): String = getString(R.string.ping_ms,
    NumberFormat.getNumberInstance().apply { minimumFractionDigits = 1; maximumFractionDigits = 1 }.format(ms))
private fun roundedBackground(context: Context, color: Int, corners: Float) = GradientDrawable().apply {
    setColor(context.getColor(color))
    cornerRadius = context.dp(corners).toFloat()
}
