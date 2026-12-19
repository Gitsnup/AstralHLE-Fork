// Port of GameActivity.kt: runs one game (core loop, audio, touch queue, report panel).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using Android.Animation;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Views;
using Android.Views.Animations;
using Android.Widget;
using AudioEncoding = Android.Media.Encoding;
using AudioState = Android.Media.AudioTrackState;
using AudioStream = Android.Media.Stream;
using AudioTrack = Android.Media.AudioTrack;
using AudioTrackMode = Android.Media.AudioTrackMode;
using ChannelOut = Android.Media.ChannelOut;
using JFile = Java.IO.File;

namespace AstralHLE.Android;

// The boot has its own instruction limit so a stuck game cannot spin forever.
// A big game needs tens of millions of instructions to finish its launch, and
// this limit only covers the boot: the session keeps running after it.
internal static class GameConst
{
    public const long BOOT_INSNS = 400_000_000L;
}

[Activity(Name = "com.astralhle.app.GameActivity", Exported = false, Theme = "@style/GameTheme",
          ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden |
                                ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize)]
public class GameActivity : Activity
{
    private const long BOOT_INSNS = GameConst.BOOT_INSNS;
    private FrameLayout stage;
    private SplashView surface;
    private GameView gameView;
    private ScrollView reportPanel;
    private TextView report;
    private readonly object nativeLock = new object();
    // Touches wait here for the game loop. The UI thread must not call into the
    // core itself: the game loop holds nativeLock for a whole frame, so a slow
    // frame would freeze the screen and the tap would arrive too late.
    private readonly object touchLock = new object();
    private readonly List<Touch> touchQueue = new List<Touch>();
    private sealed class Touch
    {
        public readonly int phase; public readonly float x, y;
        public Touch(int phase, float x, float y) { this.phase = phase; this.x = x; this.y = y; }
    }
    private TextView fpsView = null;
    private int frames = 0;
    private long lastTs = Java.Lang.JavaSystem.NanoTime();
    private FloatingButton button = null;
    private GlassLabel menu = null;
    private GlassLabel menuShot = null;
    private volatile bool closing = false;
    private AudioTrack audioTrack = null;
    private Thread audioThread = null;
    private string fullReport = "";
    private readonly PathInterpolator smooth = new PathInterpolator(0.2f, 0f, 0f, 1f);
    private float dens => Resources.DisplayMetrics.Density;

    protected override void OnCreate(Bundle savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        string id = Intent.GetStringExtra("id");
        string name = Intent.GetStringExtra("name") ?? "Game";
        var game = Library.Find(this, id);
        bool portrait = game != null ? (Library.OrientationOf(this, game) ?? true) : true;   // iOS games are portrait unless the IPA says otherwise
        RequestedOrientation = portrait ? ScreenOrientation.Portrait : ScreenOrientation.SensorLandscape;
        int baseW = portrait ? 320 : 480; int baseH = portrait ? 480 : 320;   // original iPhone resolution

        // Plain Canvas view (no SurfaceView): it always sits UNDER the report, FPS counter and floating button.
        var iconBmp = (game != null && game.hasIcon) ? BitmapFactory.DecodeFile(Library.IconFile(this, game).Path) : null;
        surface = new SplashView(this, iconBmp, CountFrame);
        gameView = new GameView(this);
        gameView.onDown = (x, y) => SendTouch(0, x, y);
        gameView.onMove = (x, y) => SendTouch(1, x, y);
        gameView.onUp = (x, y) => SendTouch(2, x, y);
        var area = new FrameLayout(this);
        area.AddView(surface, new FrameLayout.LayoutParams(-1, -1));
        area.AddView(gameView, new FrameLayout.LayoutParams(-1, -1));
        var box = new Letterbox(this, Prefs.DisplayFull(this), portrait); box.AddView(area);

        stage = new FrameLayout(this); stage.SetBackgroundColor(Color.Black);
        stage.AddView(box, new FrameLayout.LayoutParams(-1, -1));

        report = new TextView(this);
        report.SetTextColor(Color.Argb(235, 255, 255, 255)); report.TextSize = 10.5f; report.Typeface = Typeface.Monospace;
        report.SetPadding((int)(12 * dens), (int)(10 * dens), (int)(12 * dens), (int)(10 * dens));
        report.Text = name + "\n\nStarting the AstralHLE core...";
        reportPanel = new ScrollView(this);
        var rbg = new GradientDrawable();
        rbg.SetColor(Color.Argb(150, 6, 8, 20)); rbg.SetCornerRadius(16 * dens);
        reportPanel.Background = rbg;
        reportPanel.AddView(report);
        var rlp = new FrameLayout.LayoutParams((int)(340 * dens), (int)(230 * dens), GravityFlags.Start | GravityFlags.CenterVertical);
        rlp.LeftMargin = (int)(18 * dens);
        stage.AddView(reportPanel, rlp);

        if (Prefs.Fps(this))
        {
            fpsView = new TextView(this);
            fpsView.SetTextColor(Color.Rgb(124, 255, 124)); fpsView.TextSize = 13f; fpsView.Text = "FPS: --"; fpsView.Typeface = Typeface.Monospace;
            var fbg = new GradientDrawable();
            fbg.SetColor(Color.Argb(150, 0, 0, 0)); fbg.SetCornerRadius(8 * dens);
            fpsView.Background = fbg;
            fpsView.SetPadding((int)(10 * dens), (int)(5 * dens), (int)(10 * dens), (int)(5 * dens));
            GravityFlags g;
            switch (Prefs.FpsCorner(this))
            {
                case 0: g = GravityFlags.Top | GravityFlags.Start; break;
                case 1: g = GravityFlags.Top | GravityFlags.End; break;
                case 2: g = GravityFlags.Bottom | GravityFlags.End; break;
                default: g = GravityFlags.Bottom | GravityFlags.Start; break;
            }
            var flp = new FrameLayout.LayoutParams(-2, -2, g);
            int fm = (int)(14 * dens); flp.SetMargins(fm, fm, fm, fm);
            stage.AddView(fpsView, flp);
        }

        var copy = new GlassLabel(this, "Copy report", () =>
        {
            var cm = (ClipboardManager)GetSystemService(Context.ClipboardService);
            cm.PrimaryClip = ClipData.NewPlainText("AstralHLE report", fullReport.Length == 0 ? report.Text : fullReport);
            Toast.MakeText(this, "Report copied", ToastLength.Short).Show();
        });
        var clp = new FrameLayout.LayoutParams((int)(150 * dens), (int)(44 * dens), GravityFlags.Start | GravityFlags.Bottom);
        clp.LeftMargin = (int)(18 * dens); clp.BottomMargin = (int)(16 * dens);
        stage.AddView(copy, clp);
        var showReport = new GlassLabel(this, "Report", () => ToggleReport());
        var slp = new FrameLayout.LayoutParams((int)(110 * dens), (int)(44 * dens), GravityFlags.Start | GravityFlags.Bottom);
        slp.LeftMargin = (int)(18 * dens); slp.BottomMargin = (int)(68 * dens);
        stage.AddView(showReport, slp);
        int bs = (int)(52 * dens);
        var btn = new FloatingButton(this, () => ToggleMenu(), () => { PositionMenu(); SavePosition(); });
        button = btn;
        stage.AddView(btn, new FrameLayout.LayoutParams(bs, bs));
        stage.Touch += (s, e) => { if (e.Event.ActionMasked == MotionEventActions.Down) HideMenu(); e.Handled = false; };
        SetContentView(stage);
        stage.Post(new ActionRunnable(() =>
        {
            btn.SetX(Prefs.GetInt(this, "fbx1000", 940) / 1000f * (stage.Width - bs));
            btn.SetY(Prefs.GetInt(this, "fby1000", 400) / 1000f * (stage.Height - bs));
        }));
        // open: the game fades and grows in
        stage.Alpha = 0f; stage.ScaleX = 0.92f; stage.ScaleY = 0.92f;
        stage.Animate().Alpha(1f).ScaleX(1f).ScaleY(1f).SetDuration(320).SetInterpolator(smooth).Start();
        stage.PostDelayed(new ActionRunnable(() => { if (!closing) { stage.Alpha = 1f; stage.ScaleX = 1f; stage.ScaleY = 1f; } }), 700);

        new Thread(() => RunGame(game, name, baseW, baseH)) { IsBackground = true }.Start();
    }

    private void RunGame(Game game, string name, int baseW, int baseH)
    {
        // The core writes crash.txt while it runs and removes it on a clean end,
        // so a file here means the last run died without a report.
        string lastCrash = null;
        try
        {
            var f = game != null ? new JFile(Util.sandboxOf(this, game), "crash.txt") : null;
            if (f != null && f.Exists())
            {
                string t = System.IO.File.ReadAllText(f.Path);
                lastCrash = t.Length > 4000 ? t.Substring(0, 4000) : t;
            }
        }
        catch { lastCrash = null; }
        string text;
        JFile exe = null;
        try
        {
            var sp = game != null ? Library.SplashOf(this, game) : null;
            if (sp != null) RunOnUiThread(() => surface.splash = sp);
            var exeFile = game != null ? Library.ExtractExecutable(this, game) : null;
            exe = exeFile;
            if (!AstralCore.ensureLoaded())
            {
                text = "The native core could not be loaded: " + AstralCore.error();
            }
            else if (exeFile == null)
            {
                text = "Could not read the game's executable from the IPA.";
            }
            else if (AstralCore.sessionStart(exeFile.Path, Options.DeviceIds[Prefs.DeviceIndex(this)], BOOT_INSNS, Ram.LimitMb(this),
                                             Prefs.ForceRun(this), Prefs.FpsCap(this), baseW, baseH, Util.sandboxOf(this, game)))
            {
                StartAudio();
                int w = AstralCore.sessionWidth();
                int h = AstralCore.sessionHeight();
                long frameMs = Math.Max(1L, 1000L / Prefs.FpsCap(this));
                int[] px = new int[w * h];
                bool shown = false;
                // One frame: run the core, copy the picture, show it. A Bitmap may be
                // changed and invalidated from this thread, so the loop does not wait
                // for the UI thread on every frame.
                while (!closing)
                {
                    long t0 = Java.Lang.JavaSystem.NanoTime();
                    bool ok;
                    lock (nativeLock)
                    {
                        DrainTouches();
                        ok = AstralCore.sessionStep() && AstralCore.sessionFrame(px);
                    }
                    if (!ok) break;
                    if (!shown)
                    {
                        shown = true;
                        RunOnUiThread(() =>
                        {
                            gameView.SetSize(w, h);
                            surface.Visibility = ViewStates.Gone;
                            reportPanel.Visibility = ViewStates.Gone;
                        });
                    }
                    gameView.DrawPixels(px);
                    CountFrame();
                    // Hold the chosen frame rate; do not add the full wait on top of a slow frame.
                    long spentMs = (Java.Lang.JavaSystem.NanoTime() - t0) / 1000000L;
                    if (spentMs < frameMs) Thread.Sleep((int)(frameMs - spentMs));
                }
                text = AstralCore.sessionReport();
            }
            else
            {
                text = AstralCore.sessionReport();   // boot failed: keep the reason
            }
        }
        catch (Exception t)
        {
            text = "ERROR while running the core:\n" + t.ToString();
        }
        if (AstralCore.ensureLoaded()) { lock (nativeLock) { AstralCore.sessionEnd(); } }
        try { if (exe != null) exe.Delete(); } catch { }
        int glDraws = RegexInt(text, @"GL draws: (\d+)");
        int uiFrames = RegexInt(text, @"Frames composed: (\d+)");
        int draws = Math.Max(glDraws, uiFrames);
        int missing = RegexInt(text, @"not implemented yet \((\d+)");
        bool ran = text.Contains("Instructions executed:");
        string status =
            !ran ? "the core did not run the game"
            : (draws > 0 && missing > 0) ? "the game draws, and some calls are not implemented yet"
            : draws > 0 ? "the game draws frames"
            : missing > 0 ? "the game runs, but some calls are not implemented yet"
            : "the game runs, but it has not drawn a frame yet";
        string next =
            !ran ? "Next step: read the error above and run the game again."
            : missing > 0 ? "Next step: add the calls listed above, then run the game again."
            : draws > 0 ? "Next step: check the picture against the original game."
            : "Next step: tap the picture to start the game.";
        string note = "\nResolution: " + baseW + " x " + baseH + ", graphics: OpenGL ES 2.0 (the core draws the picture itself)" +
                      "\n" + next;
        string crashNote = string.IsNullOrWhiteSpace(lastCrash) ? "" : "\n\nPrevious run stopped without a report:\n" + lastCrash;
        string full = name + "\n\nCore report (" + status + "):\n\n" + text + note + crashNote;
        try { System.IO.File.WriteAllText(new JFile(FilesDir, "last_report.txt").Path, full); } catch { }
        RunOnUiThread(() =>
        {
            report.Text = full; fullReport = full; surface.finished = true;
            reportPanel.Visibility = ViewStates.Visible; reportPanel.Alpha = 1f;
        });
    }

    private static int RegexInt(string text, string pattern)
    {
        var m = Regex.Match(text, pattern);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int v)) return v;
        return 0;
    }

    /// <summary>Plays the mixed sound of the core: a streaming AudioTrack and one reader thread.</summary>
    private void StartAudio()
    {
        if (!AstralCore.ensureLoaded()) return;
        int rate = AstralCore.sessionAudioRate();
        int ch = AstralCore.sessionAudioChannels();
        if (rate <= 0 || ch <= 0) return;
        ChannelOut channels = ch == 2 ? ChannelOut.Stereo : ChannelOut.Mono;
        int minBuf = AudioTrack.GetMinBufferSize(rate, channels, AudioEncoding.Pcm16bit);
        if (minBuf <= 0) return;
        AudioTrack track = null;
        try { track = new AudioTrack(AudioStream.Music, rate, channels, AudioEncoding.Pcm16bit, minBuf * 2, AudioTrackMode.Stream); }
        catch { track = null; }
        if (track == null || track.State != AudioState.Initialized) { try { track?.Release(); } catch { } return; }
        track.Play();
        audioTrack = track;
        var th = new Thread(() =>
        {
            var buf = new short[2048];
            while (!closing)
            {
                int n;
                lock (nativeLock)
                {
                    n = AstralCore.ensureLoaded() ? AstralCore.sessionAudioRead(buf) : 0;
                }
                if (n > 0) track.Write(buf, 0, n); else Thread.Sleep(8);
            }
            try { track.Pause(); track.Flush(); } catch { }
            track.Release();
        });
        audioThread = th;
        th.Start();
    }

    private void StopAudio()
    {
        closing = true;
        audioThread = null;
        audioTrack = null;
    }

    private void ToggleReport()
    {
        if (reportPanel.Visibility == ViewStates.Visible)
        {
            reportPanel.Animate().Alpha(0f).SetDuration(150)
                .WithEndAction(new ActionRunnable(() => reportPanel.Visibility = ViewStates.Gone)).Start();
        }
        else
        {
            lock (nativeLock)
            {
                if (AstralCore.ensureLoaded())
                {
                    string r = AstralCore.sessionReport();
                    if (r.Contains("Instructions executed:")) { report.Text = r; fullReport = r; }
                }
            }
            reportPanel.Visibility = ViewStates.Visible;
            reportPanel.BringToFront();
            reportPanel.Animate().Alpha(1f).SetDuration(150).Start();
        }
    }

    private void SavePosition()
    {
        var b = button;
        if (b == null) return;
        int w = Math.Max(1, stage.Width - b.Width); int h = Math.Max(1, stage.Height - b.Height);
        Prefs.SetInt(this, "fbx1000", (int)(b.GetX() / w * 1000));
        Prefs.SetInt(this, "fby1000", (int)(b.GetY() / h * 1000));
    }

    private void ToggleMenu() { if (menu != null) HideMenu(); else ShowMenu(); }

    private void ShowMenu()
    {
        var b = button;
        if (b == null) return;
        var m = new GlassLabel(this, "Close app", () => CloseApp());
        var s = new GlassLabel(this, "Capture", () => Capture());
        menu = m; menuShot = s;
        var size = new FrameLayout.LayoutParams((int)(130 * dens), (int)(44 * dens));
        stage.AddView(m, size);
        stage.AddView(s, new FrameLayout.LayoutParams(size.Width, size.Height));
        PositionMenu();
        foreach (var v in new View[] { m, s })
        {
            v.Alpha = 0f; v.ScaleX = 0.8f; v.ScaleY = 0.8f;
            v.Animate().Alpha(1f).ScaleX(1f).ScaleY(1f).SetDuration(200).SetInterpolator(smooth).Start();
        }
        b.BringToFront();
    }

    private void PositionMenu()
    {
        var b = button;
        if (b == null) return;
        var m = menu;
        if (m == null) return;
        float mw = 130 * dens; float gap = 10 * dens; float h = 44 * dens;
        m.SetX((b.GetX() + b.Width / 2f > stage.Width / 2f) ? b.GetX() - mw - gap : b.GetX() + b.Width + gap);
        m.SetY(Clamp(b.GetY() + (b.Height - h) / 2f, 0f, Math.Max(0f, stage.Height - h)));
        var s = menuShot;
        if (s == null) return;
        s.SetX(m.GetX());
        float above = m.GetY() - h - gap;
        s.SetY(above >= 0f ? above : Math.Min(m.GetY() + h + gap, Math.Max(0f, stage.Height - h)));
    }

    private static float Clamp(float v, float lo, float hi) => v < lo ? lo : (v > hi ? hi : v);

    /// <summary>Saves the game picture only, with no buttons or report in it.</summary>
    private void Capture()
    {
        HideMenu();
        var pic = gameView.Snapshot();
        if (pic == null) { Toast.MakeText(this, "No picture yet", ToastLength.Short).Show(); return; }
        Toast.MakeText(this, Shots.save(this, pic), ToastLength.Long).Show();
    }

    private void HideMenu()
    {
        var m = menu; var s = menuShot;
        menu = null; menuShot = null;
        if (m == null && s == null) return;
        if (m != null)
            m.Animate().Alpha(0f).ScaleX(0.8f).ScaleY(0.8f).SetDuration(140)
                .WithEndAction(new ActionRunnable(() => stage.RemoveView(m))).Start();
        if (s != null)
            s.Animate().Alpha(0f).ScaleX(0.8f).ScaleY(0.8f).SetDuration(140)
                .WithEndAction(new ActionRunnable(() => stage.RemoveView(s))).Start();
    }

    private void CloseApp()
    {
        if (closing) return;
        closing = true; HideMenu();
        stage.Animate().Alpha(0f).ScaleX(0.9f).ScaleY(0.9f).SetDuration(260).SetInterpolator(smooth)
            .WithEndAction(new ActionRunnable(() => { Finish(); OverridePendingTransition(0, 0); })).Start();
    }

    public override void OnBackPressed() { CloseApp(); }

    protected override void OnDestroy()
    {
        StopAudio();
        if (AstralCore.ensureLoaded()) { lock (nativeLock) { AstralCore.sessionEnd(); } }
        base.OnDestroy();
    }

    // phase: 0 = finger down, 1 = finger moved, 2 = finger up.
    // Runs on the UI thread: only queue the touch, never wait for a frame.
    private void SendTouch(int phase, float x, float y)
    {
        lock (touchLock) { touchQueue.Add(new Touch(phase, x, y)); }
    }

    // Runs on the game loop thread, inside nativeLock, before the next frame.
    private void DrainTouches()
    {
        List<Touch> batch;
        lock (touchLock)
        {
            if (touchQueue.Count == 0) return;
            batch = new List<Touch>(touchQueue);
            touchQueue.Clear();
        }
        foreach (var t in batch) AstralCore.sessionTouch(t.x, t.y, t.phase);
    }

    private void CountFrame()
    {
        frames++;
        long now = Java.Lang.JavaSystem.NanoTime();
        if (now - lastTs >= 1000000000L)
        {
            double fps = frames * 1.0e9 / (now - lastTs); frames = 0; lastTs = now;
            string text = "FPS: " + fps.ToString("0", CultureInfo.InvariantCulture);
            // The game loop calls this from its own thread; post reaches the UI thread.
            var fv = fpsView;
            fv?.Post(new ActionRunnable(() => { var f2 = fpsView; if (f2 != null) f2.Text = text; }));
        }
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus)
        {
#pragma warning disable CS0618
            Window.DecorView.SystemUiVisibility = (StatusBarVisibility)(
                SystemUiFlags.LayoutStable | SystemUiFlags.LayoutFullscreen | SystemUiFlags.LayoutHideNavigation |
                SystemUiFlags.Fullscreen | SystemUiFlags.HideNavigation | SystemUiFlags.ImmersiveSticky);
#pragma warning restore CS0618
        }
    }
}
