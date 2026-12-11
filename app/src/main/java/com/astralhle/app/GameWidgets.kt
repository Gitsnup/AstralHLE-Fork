package com.astralhle.app

import android.app.Activity
import android.content.Context
import android.graphics.*
import android.graphics.drawable.GradientDrawable
import android.content.pm.ActivityInfo
import android.os.Bundle
import android.content.ClipData
import android.content.ClipboardManager
import android.util.Log
import android.widget.Toast
import java.io.File
import android.view.Gravity
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.view.animation.PathInterpolator
import android.widget.FrameLayout
import android.widget.ScrollView
import android.widget.TextView
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min

/** Keeps the game picture in its original 3:2 shape (Minimal) or fills the screen (Full). */
class Letterbox(ctx: Context, private val full: Boolean, private val portrait: Boolean) : ViewGroup(ctx) {
    override fun onMeasure(wms: Int, hms: Int) {
        val w = MeasureSpec.getSize(wms); val h = MeasureSpec.getSize(hms)
        setMeasuredDimension(w, h)
        val c = getChildAt(0) ?: return
        var cw = w; var ch = h
        if (!full) {
            val aspect = if (portrait) 2f / 3f else 1.5f   // width / height of the original iPhone screen
            cw = w; ch = (w / aspect).toInt()
            if (ch > h) { ch = h; cw = (h * aspect).toInt() }
        }
        c.measure(MeasureSpec.makeMeasureSpec(cw, MeasureSpec.EXACTLY), MeasureSpec.makeMeasureSpec(ch, MeasureSpec.EXACTLY))
    }
    override fun onLayout(changed: Boolean, l: Int, t: Int, r: Int, b: Int) {
        val c = getChildAt(0) ?: return
        val x = ((r - l) - c.measuredWidth) / 2; val y = ((b - t) - c.measuredHeight) / 2
        c.layout(x, y, x + c.measuredWidth, y + c.measuredHeight)
    }
}

/** Game screen background: the game's own launch image (or its icon) and a thin moving bar while the core works. */
class SplashView(ctx: Context, private val iconBmp: Bitmap?, private val onFrame: () -> Unit) : View(ctx) {
    var splash: Bitmap? = null
    var finished = false
    private val d = ctx.resources.displayMetrics.density
    private val p = Paint(Paint.ANTI_ALIAS_FLAG or Paint.FILTER_BITMAP_FLAG)
    private val start = System.nanoTime()
    override fun onDraw(c: Canvas) {
        val w = width.toFloat(); val h = height.toFloat()
        p.shader = LinearGradient(0f, 0f, 0f, h, Color.rgb(16, 18, 36), Color.rgb(6, 7, 16), Shader.TileMode.CLAMP)
        c.drawRect(0f, 0f, w, h, p); p.shader = null
        val s = splash
        if (s != null) {
            val k = min(w / s.width, h / s.height); val dw = s.width * k; val dh = s.height * k
            c.drawBitmap(s, null, RectF((w - dw) / 2, (h - dh) / 2, (w + dw) / 2, (h + dh) / 2), p)
        } else if (iconBmp != null) {
            val side = min(w, h) * 0.34f
            val r = RectF(w / 2 - side / 2, h / 2 - side / 2 - 10 * d, w / 2 + side / 2, h / 2 + side / 2 - 10 * d)
            val path = Glass.squircle(r)
            c.save(); c.clipPath(path); c.drawBitmap(iconBmp, null, r, p); c.restore()
            Glass.iconOverlay(c, r, path, d)
        }
        if (!finished) {   // a thin bar so the screen visibly lives while the core works
            val t = (((System.nanoTime() - start) / 1.0e9) % 1.6 / 1.6).toFloat()
            val bw = w * 0.5f; val x = -bw + (w + bw) * t
            p.color = Color.argb(200, 130, 195, 255)
            c.drawRoundRect(RectF(max(0f, x), h - 6 * d, min(w, x + bw), h - 3 * d), 3 * d, 3 * d, p)
        }
        onFrame(); postInvalidateOnAnimation()
    }
}

/** Small round glass button (like AssistiveTouch). Drag it anywhere; tap it to get the Close option. */
class FloatingButton(ctx: Context, private val onTap: () -> Unit, private val onMoved: () -> Unit) : View(ctx) {
    private val d = ctx.resources.displayMetrics.density
    private val p = Paint(Paint.ANTI_ALIAS_FLAG)
    private var downX = 0f; private var downY = 0f; private var startX = 0f; private var startY = 0f; private var dragged = false
    override fun onDraw(c: Canvas) {
        val r = RectF(0f, 0f, width.toFloat(), height.toFloat())
        Glass.panel(c, this, r, width / 2f, 48)
        p.style = Paint.Style.FILL; p.color = Color.argb(120, 255, 255, 255); c.drawCircle(width / 2f, height / 2f, width * 0.26f, p)
        p.style = Paint.Style.STROKE; p.strokeWidth = 1.5f * d; p.color = Color.argb(220, 255, 255, 255); c.drawCircle(width / 2f, height / 2f, width * 0.26f, p)
    }
    override fun onTouchEvent(e: MotionEvent): Boolean {
        val parentView = parent as View
        when (e.actionMasked) {
            MotionEvent.ACTION_DOWN -> { downX = e.rawX; downY = e.rawY; startX = x; startY = y; dragged = false; animate().scaleX(0.92f).scaleY(0.92f).setDuration(90).start() }
            MotionEvent.ACTION_MOVE -> {
                if (!dragged && (abs(e.rawX - downX) > 8 * d || abs(e.rawY - downY) > 8 * d)) dragged = true
                if (dragged) {
                    x = (startX + e.rawX - downX).coerceIn(0f, (parentView.width - width).toFloat())
                    y = (startY + e.rawY - downY).coerceIn(0f, (parentView.height - height).toFloat())
                    onMoved()
                }
            }
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> {
                animate().scaleX(1f).scaleY(1f).setDuration(140).start()
                if (!dragged && e.actionMasked == MotionEvent.ACTION_UP) onTap() else onMoved()
            }
        }
        return true
    }
}

class GlassLabel(ctx: Context, private val text: String, private val onClick: () -> Unit) : View(ctx) {
    private val d = ctx.resources.displayMetrics.density
    private val p = Paint(Paint.ANTI_ALIAS_FLAG).apply { color = Color.WHITE; textAlign = Paint.Align.CENTER; textSize = 15 * ctx.resources.displayMetrics.scaledDensity; typeface = Typeface.create("sans-serif-medium", Typeface.NORMAL) }
    override fun onDraw(c: Canvas) {
        Glass.panel(c, this, RectF(0f, 0f, width.toFloat(), height.toFloat()), height / 2f, 52)
        c.drawText(text, width / 2f, height / 2f + 5 * d, p)
    }
    override fun onTouchEvent(e: MotionEvent): Boolean { if (e.actionMasked == MotionEvent.ACTION_UP) onClick(); return true }
}

/** Shows the core's own picture (the UIKit view tree) and sends touches back to the game. */
class GameView(ctx: Context) : View(ctx) {
    @Volatile private var bmp: Bitmap? = null
    private var gw = 0
    private var gh = 0
    private val paint = Paint(Paint.FILTER_BITMAP_FLAG)
    private val dst = RectF()
    var onDown: ((Float, Float) -> Unit)? = null
    var onMove: ((Float, Float) -> Unit)? = null
    var onUp: ((Float, Float) -> Unit)? = null

    fun setSize(w: Int, h: Int) {
        if (w <= 0 || h <= 0 || (w == gw && h == gh)) return
        gw = w; gh = h
        bmp = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888)
        invalidate()
    }

    fun drawPixels(src: IntArray) {
        val b = bmp ?: return
        if (src.size < gw * gh) return
        synchronized(b) { b.setPixels(src, 0, gw, 0, 0, gw, gh) }
        // The game loop calls this from its own thread, so ask for a repaint the
        // thread-safe way.
        postInvalidateOnAnimation()
    }

    /** A copy of the current game picture, with none of the app's controls in it. */
    fun snapshot(): Bitmap? {
        val b = bmp ?: return null
        synchronized(b) { return b.copy(Bitmap.Config.ARGB_8888, false) }
    }

    private fun fit(): RectF {
        val w = width.toFloat(); val h = height.toFloat()
        if (gw <= 0 || gh <= 0 || w <= 0f || h <= 0f) {
            dst.set(0f, 0f, w, h)
            return dst
        }
        val k = min(w / gw, h / gh)
        val dw = gw * k; val dh = gh * k
        dst.set((w - dw) / 2, (h - dh) / 2, (w + dw) / 2, (h + dh) / 2)
        return dst
    }

    override fun onDraw(c: Canvas) {
        c.drawColor(Color.BLACK)
        val b = bmp ?: return
        val r = fit()
        synchronized(b) { c.drawBitmap(b, null, r, paint) }
    }

    override fun onTouchEvent(e: MotionEvent): Boolean {
        // Send down, move and up as separate events, so the game can drag a tile.
        if (gw <= 0 || gh <= 0) return true
        val r = fit()
        if (r.width() <= 0f || r.height() <= 0f) return true
        val x = (e.x - r.left) / r.width() * gw
        val y = (e.y - r.top) / r.height() * gh
        when (e.actionMasked) {
            MotionEvent.ACTION_DOWN -> if (r.contains(e.x, e.y)) onDown?.invoke(x, y)
            MotionEvent.ACTION_MOVE -> onMove?.invoke(x, y)
            MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> onUp?.invoke(x, y)
        }
        return true
    }
}
