package com.astralhle.app

import android.app.Activity
import android.content.Context
import android.graphics.*
import android.graphics.drawable.GradientDrawable
import android.content.pm.ActivityInfo
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTrack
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

// The boot has its own instruction limit so a stuck game cannot spin forever.
// A big game needs tens of millions of instructions to finish its launch, and
// this limit only covers the boot: the session keeps running after it.
private const val BOOT_INSNS = 400_000_000L

class GameActivity : Activity() {
    private lateinit var stage: FrameLayout
    private lateinit var surface: SplashView
    private lateinit var gameView: GameView
    private lateinit var reportPanel: ScrollView
    private lateinit var report: TextView
    private val nativeLock = Any()
    // Touches wait here for the game loop. The UI thread must not call into the
    // core itself: the game loop holds nativeLock for a whole frame, so a slow
    // frame would freeze the screen and the tap would arrive too late.
    private val touchLock = Any()
    private val touchQueue = ArrayList<Touch>()
    private class Touch(val phase: Int, val x: Float, val y: Float)
    private var fpsView: TextView? = null
    private var frames = 0
    private var lastTs = System.nanoTime()
    private var button: FloatingButton? = null
    private var menu: GlassLabel? = null
    private var menuShot: GlassLabel? = null
    @Volatile private var closing = false
    private var audioTrack: AudioTrack? = null
    private var audioThread: Thread? = null
    private var fullReport = ""
    private val smooth = PathInterpolator(0.2f, 0f, 0f, 1f)
    private val dens get() = resources.displayMetrics.density

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val id = intent.getStringExtra("id"); val name = intent.getStringExtra("name") ?: "Game"
        val game = Library.find(this, id)
        val portrait = game?.let { Library.orientationOf(this, it) } ?: true   // iOS games are portrait unless the IPA says otherwise
        requestedOrientation = if (portrait) ActivityInfo.SCREEN_ORIENTATION_PORTRAIT else ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
        val baseW = if (portrait) 320 else 480; val baseH = if (portrait) 480 else 320   // original iPhone resolution

        // Plain Canvas view (no SurfaceView): it always sits UNDER the report, FPS counter and floating button.
        val iconBmp = if (game != null && game.hasIcon) BitmapFactory.decodeFile(Library.iconFile(this, game).path) else null
        surface = SplashView(this, iconBmp) { countFrame() }
        gameView = GameView(this)
        gameView.onDown = { x, y -> sendTouch(0, x, y) }
        gameView.onMove = { x, y -> sendTouch(1, x, y) }
        gameView.onUp = { x, y -> sendTouch(2, x, y) }
        val area = FrameLayout(this)
        area.addView(surface, FrameLayout.LayoutParams(-1, -1))
        area.addView(gameView, FrameLayout.LayoutParams(-1, -1))
        val box = Letterbox(this, Prefs.displayFull(this), portrait); box.addView(area)

        stage = FrameLayout(this); stage.setBackgroundColor(Color.BLACK)
        stage.addView(box, FrameLayout.LayoutParams(-1, -1))

        report = TextView(this).apply {
            setTextColor(Color.argb(235, 255, 255, 255)); textSize = 10.5f; typeface = Typeface.MONOSPACE
            setPadding((12 * dens).toInt(), (10 * dens).toInt(), (12 * dens).toInt(), (10 * dens).toInt())
            text = "$name\n\nStarting the AstralHLE core..."
        }
        reportPanel = ScrollView(this).apply {
            background = GradientDrawable().apply { setColor(Color.argb(150, 6, 8, 20)); cornerRadius = 16 * dens }
            addView(report)
        }
        stage.addView(reportPanel, FrameLayout.LayoutParams((340 * dens).toInt(), (230 * dens).toInt(), Gravity.START or Gravity.CENTER_VERTICAL).apply { leftMargin = (18 * dens).toInt() })

        if (Prefs.fps(this)) {
            fpsView = TextView(this).apply {
                setTextColor(Color.rgb(124, 255, 124)); textSize = 13f; text = "FPS: --"; typeface = Typeface.MONOSPACE
                background = GradientDrawable().apply { setColor(Color.argb(150, 0, 0, 0)); cornerRadius = 8 * dens }
                setPadding((10 * dens).toInt(), (5 * dens).toInt(), (10 * dens).toInt(), (5 * dens).toInt())
            }
            val g = when (Prefs.fpsCorner(this)) { 0 -> Gravity.TOP or Gravity.START; 1 -> Gravity.TOP or Gravity.END; 2 -> Gravity.BOTTOM or Gravity.END; else -> Gravity.BOTTOM or Gravity.START }
            stage.addView(fpsView, FrameLayout.LayoutParams(-2, -2, g).apply { setMargins((14 * dens).toInt(), (14 * dens).toInt(), (14 * dens).toInt(), (14 * dens).toInt()) })
        }

        val copy = GlassLabel(this, "Copy report") {
            val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            cm.setPrimaryClip(ClipData.newPlainText("AstralHLE report", if (fullReport.isEmpty()) report.text.toString() else fullReport))
            Toast.makeText(this, "Report copied", Toast.LENGTH_SHORT).show()
        }
        stage.addView(copy, FrameLayout.LayoutParams((150 * dens).toInt(), (44 * dens).toInt(), Gravity.START or Gravity.BOTTOM).apply { leftMargin = (18 * dens).toInt(); bottomMargin = (16 * dens).toInt() })
        val showReport = GlassLabel(this, "Report") { toggleReport() }
        stage.addView(showReport, FrameLayout.LayoutParams((110 * dens).toInt(), (44 * dens).toInt(), Gravity.START or Gravity.BOTTOM).apply { leftMargin = (18 * dens).toInt(); bottomMargin = (68 * dens).toInt() })
        val bs = (52 * dens).toInt()
        val btn = FloatingButton(this, { toggleMenu() }, { positionMenu(); savePosition() })
        button = btn
        stage.addView(btn, FrameLayout.LayoutParams(bs, bs))
        stage.setOnTouchListener { _, e -> if (e.actionMasked == MotionEvent.ACTION_DOWN) hideMenu(); false }
        setContentView(stage)
        stage.post {
            btn.x = Prefs.getInt(this, "fbx1000", 940) / 1000f * (stage.width - bs)
            btn.y = Prefs.getInt(this, "fby1000", 400) / 1000f * (stage.height - bs)
        }
        // open: the game fades and grows in
        stage.alpha = 0f; stage.scaleX = 0.92f; stage.scaleY = 0.92f
        stage.animate().alpha(1f).scaleX(1f).scaleY(1f).setDuration(320).setInterpolator(smooth).start()
        stage.postDelayed({ if (!closing) { stage.alpha = 1f; stage.scaleX = 1f; stage.scaleY = 1f } }, 700)

        Thread {
            // The core writes this file while it runs and removes it on a clean end,
            // so a file here means the last run died without a report. Read it here,
            // off the UI thread, and after the sandbox folder is settled.
            val lastCrash: String? = try {
                val f = if (game != null) File(sandboxOf(this, game), "crash.txt") else null
                if (f != null && f.exists()) f.readText().take(4000) else null
            } catch (e: Exception) { null }
            var text: String
            var exe: File? = null
            try {
                val sp = if (game != null) Library.splashOf(this, game) else null
                if (sp != null) runOnUiThread { surface.splash = sp }
                val exeFile = if (game != null) Library.extractExecutable(this, game) else null
                exe = exeFile
                text = when {
                    !AstralCore.ensureLoaded() -> "The native core could not be loaded: " + AstralCore.error()
                    exeFile == null -> "Could not read the game's executable from the IPA."
                    AstralCore.sessionStart(exeFile.path, Options.deviceIds[Prefs.deviceIndex(this)], BOOT_INSNS, Ram.limitMb(this), Prefs.forceRun(this), Prefs.fpsCap(this), baseW, baseH, sandboxOf(this, game)) -> {
                        startAudio()
                        val w = AstralCore.sessionWidth()
                        val h = AstralCore.sessionHeight()
                        val frameMs = (1000L / Prefs.fpsCap(this)).coerceAtLeast(1L)
                        val px = IntArray(w * h)
                        var shown = false
                        // One frame: run the core, copy the picture, show it. A Bitmap may be
                        // changed and invalidated from this thread, so the loop does not wait
                        // for the UI thread on every frame (that wait caused the stutter).
                        while (!closing) {
                            val t0 = System.nanoTime()
                            val ok = synchronized(nativeLock) {
                                drainTouches()
                                AstralCore.sessionStep() && AstralCore.sessionFrame(px)
                            }
                            if (!ok) break
                            if (!shown) {
                                shown = true
                                runOnUiThread {
                                    gameView.setSize(w, h)
                                    surface.visibility = View.GONE
                                    reportPanel.visibility = View.GONE
                                }
                            }
                            gameView.drawPixels(px)
                            countFrame()
                            // Hold the chosen frame rate; do not add the full wait on top
                            // of a slow frame.
                            val spentMs = (System.nanoTime() - t0) / 1_000_000L
                            if (spentMs < frameMs) Thread.sleep(frameMs - spentMs)
                        }
                        AstralCore.sessionReport()
                    }
                    else -> AstralCore.sessionReport()   // boot failed: keep the reason
                }
            } catch (t: Throwable) {
                text = "ERROR while running the core:\n" + t.toString()
            }
            if (AstralCore.ensureLoaded()) synchronized(nativeLock) { AstralCore.sessionEnd() }
            exe?.delete()
            val glDraws = Regex("GL draws: (\\d+)").find(text)?.groupValues?.get(1)?.toIntOrNull() ?: 0
            val uiFrames = Regex("Frames composed: (\\d+)").find(text)?.groupValues?.get(1)?.toIntOrNull() ?: 0
            val draws = max(glDraws, uiFrames)
            val missing = Regex("not implemented yet \\((\\d+)").find(text)?.groupValues?.get(1)?.toIntOrNull() ?: 0
            val ran = text.contains("Instructions executed:")
            val status = when {
                !ran -> "the core did not run the game"
                draws > 0 && missing > 0 -> "the game draws, and some calls are not implemented yet"
                draws > 0 -> "the game draws frames"
                missing > 0 -> "the game runs, but some calls are not implemented yet"
                else -> "the game runs, but it has not drawn a frame yet"
            }
            val next = when {
                !ran -> "Next step: read the error above and run the game again."
                missing > 0 -> "Next step: add the calls listed above, then run the game again."
                draws > 0 -> "Next step: check the picture against the original game."
                else -> "Next step: tap the picture to start the game."
            }
            val note = "\nResolution: $baseW x $baseH, graphics: OpenGL ES 2.0 (the core draws the picture itself)" +
                "\n$next"
            val crashNote = if (lastCrash.isNullOrBlank()) "" else "\n\nPrevious run stopped without a report:\n$lastCrash"
            val full = "$name\n\nCore report ($status):\n\n$text$note$crashNote"
            try { File(filesDir, "last_report.txt").writeText(full) } catch (e: Exception) { }
            runOnUiThread {
                report.text = full; fullReport = full; surface.finished = true
                reportPanel.visibility = View.VISIBLE; reportPanel.alpha = 1f
            }
        }.start()
    }

    /** Plays the mixed sound of the core: a streaming AudioTrack and one reader thread. */
    private fun startAudio() {
        if (!AstralCore.ensureLoaded()) return
        val rate = AstralCore.sessionAudioRate()
        val ch = AstralCore.sessionAudioChannels()
        if (rate <= 0 || ch <= 0) return
        val channels = if (ch == 2) AudioFormat.CHANNEL_OUT_STEREO else AudioFormat.CHANNEL_OUT_MONO
        val minBuf = AudioTrack.getMinBufferSize(rate, channels, AudioFormat.ENCODING_PCM_16BIT)
        if (minBuf <= 0) return
        val track = try { AudioTrack(AudioManager.STREAM_MUSIC, rate, channels, AudioFormat.ENCODING_PCM_16BIT, minBuf * 2, AudioTrack.MODE_STREAM) } catch (t: Throwable) { null }
        if (track == null || track.state != AudioTrack.STATE_INITIALIZED) { track?.release(); return }
        track.play()
        audioTrack = track
        audioThread = Thread {
            val buf = ShortArray(2048)
            while (!closing) {
                val n = synchronized(nativeLock) {
                    if (AstralCore.ensureLoaded()) AstralCore.sessionAudioRead(buf) else 0
                }
                if (n > 0) track.write(buf, 0, n) else Thread.sleep(8)
            }
            try { track.pause(); track.flush() } catch (e: Exception) { }
            track.release()
        }.also { it.start() }
    }

    private fun stopAudio() {
        closing = true
        audioThread = null
        audioTrack = null
    }

    private fun toggleReport() {
        if (reportPanel.visibility == View.VISIBLE) {
            reportPanel.animate().alpha(0f).setDuration(150).withEndAction { reportPanel.visibility = View.GONE }.start()
        } else {
            synchronized(nativeLock) {
                if (AstralCore.ensureLoaded()) {
                    val r = AstralCore.sessionReport()
                    if (r.contains("Instructions executed:")) { report.text = r; fullReport = r }
                }
            }
            reportPanel.visibility = View.VISIBLE
            reportPanel.bringToFront()
            reportPanel.animate().alpha(1f).setDuration(150).start()
        }
    }

    private fun savePosition() {
        val b = button ?: return
        val w = (stage.width - b.width).coerceAtLeast(1); val h = (stage.height - b.height).coerceAtLeast(1)
        Prefs.setInt(this, "fbx1000", (b.x / w * 1000).toInt()); Prefs.setInt(this, "fby1000", (b.y / h * 1000).toInt())
    }

    private fun toggleMenu() { if (menu != null) hideMenu() else showMenu() }

    private fun showMenu() {
        val b = button ?: return
        val m = GlassLabel(this, "Close app") { closeApp() }
        val s = GlassLabel(this, "Capture") { capture() }
        menu = m; menuShot = s
        val size = FrameLayout.LayoutParams((130 * dens).toInt(), (44 * dens).toInt())
        stage.addView(m, size)
        stage.addView(s, FrameLayout.LayoutParams(size.width, size.height))
        positionMenu()
        for (v in listOf(m, s)) {
            v.alpha = 0f; v.scaleX = 0.8f; v.scaleY = 0.8f
            v.animate().alpha(1f).scaleX(1f).scaleY(1f).setDuration(200).setInterpolator(smooth).start()
        }
        b.bringToFront()
    }

    private fun positionMenu() {
        val b = button ?: return; val m = menu ?: return
        val mw = 130 * dens; val gap = 10 * dens; val h = 44 * dens
        m.x = if (b.x + b.width / 2f > stage.width / 2f) b.x - mw - gap else b.x + b.width + gap
        m.y = (b.y + (b.height - h) / 2f).coerceIn(0f, (stage.height - h).coerceAtLeast(0f))
        val s = menuShot ?: return
        s.x = m.x
        val above = m.y - h - gap
        s.y = if (above >= 0f) above else (m.y + h + gap).coerceAtMost((stage.height - h).coerceAtLeast(0f))
    }

    /** Saves the game picture only, with no buttons or report in it. */
    private fun capture() {
        hideMenu()
        val pic = gameView.snapshot()
        if (pic == null) { Toast.makeText(this, "No picture yet", Toast.LENGTH_SHORT).show(); return }
        Toast.makeText(this, Shots.save(this, pic), Toast.LENGTH_LONG).show()
    }

    private fun hideMenu() {
        val m = menu; val s = menuShot
        menu = null; menuShot = null
        if (m == null && s == null) return
        for (v in listOfNotNull(m, s)) {
            v.animate().alpha(0f).scaleX(0.8f).scaleY(0.8f).setDuration(140).withEndAction { stage.removeView(v) }.start()
        }
    }

    private fun closeApp() {
        if (closing) return
        closing = true; hideMenu()
        stage.animate().alpha(0f).scaleX(0.9f).scaleY(0.9f).setDuration(260).setInterpolator(smooth).withEndAction { finish(); overridePendingTransition(0, 0) }.start()
    }

    @Deprecated("Deprecated in Java")
    override fun onBackPressed() { closeApp() }

    override fun onDestroy() {
        stopAudio()
        if (AstralCore.ensureLoaded()) synchronized(nativeLock) { AstralCore.sessionEnd() }
        super.onDestroy()
    }

    // phase: 0 = finger down, 1 = finger moved, 2 = finger up.
    // Runs on the UI thread: only queue the touch, never wait for a frame.
    private fun sendTouch(phase: Int, x: Float, y: Float) {
        synchronized(touchLock) { touchQueue.add(Touch(phase, x, y)) }
    }

    // Runs on the game loop thread, inside nativeLock, before the next frame.
    private fun drainTouches() {
        val batch: List<Touch>
        synchronized(touchLock) {
            if (touchQueue.isEmpty()) return
            batch = ArrayList(touchQueue)
            touchQueue.clear()
        }
        for (t in batch) AstralCore.sessionTouch(t.x, t.y, t.phase)
    }

    private fun countFrame() {
        frames++
        val now = System.nanoTime()
        if (now - lastTs >= 1_000_000_000L) {
            val fps = frames * 1.0e9 / (now - lastTs); frames = 0; lastTs = now
            val text = "FPS: %.0f".format(fps)
            // The game loop calls this from its own thread; post reaches the UI thread.
            fpsView?.post { fpsView?.text = text }
        }
    }

    @Suppress("DEPRECATION")
    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) window.decorView.systemUiVisibility = View.SYSTEM_UI_FLAG_LAYOUT_STABLE or View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN or View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION or
            View.SYSTEM_UI_FLAG_FULLSCREEN or View.SYSTEM_UI_FLAG_HIDE_NAVIGATION or View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
    }

}
