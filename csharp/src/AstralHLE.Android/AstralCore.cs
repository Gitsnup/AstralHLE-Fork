// Port of AstralCore.kt + jni_bridge.cpp. The core is a C# library now, so there
// is no JNI bridge: this class owns one Core for the running game.
using System;
using System.Text;
using AstralHLE;

namespace AstralHLE.Android;

/// <summary>Bridge to the emulation core (C#). One live session at a time.</summary>
public static class AstralCore
{
    private static Core core = null;
    private static bool loaded = false;
    private static string loadError = null;

    public static bool ensureLoaded()
    {
        loaded = true;
        return true;
    }

    public static string error() => loadError ?? "unknown error";

    private static void setup_core(Core c, string exe, string dev, string sandbox,
                                   int ramLimitMb, bool forceRun, int fps = 0)
    {
        c.device_model = dev ?? "";
        // Everything the game writes (saves, settings, screenshots) goes here.
        c.sandbox_dir = sandbox ?? "";
        // The frame rate the app steps. One frame is one 1/fps step of emulated time.
        c.frame_hz = fps > 0 ? (uint)fps : 60;
        int slash = exe.LastIndexOf('/');
        if (slash > 0)
        {
            c.bundle_dir = exe.Substring(0, slash);
            string name = c.bundle_dir.Substring(c.bundle_dir.LastIndexOf('/') + 1);
            if (name.Length > 4 && name.Substring(name.Length - 4) == ".app")
                name = name.Substring(0, name.Length - 4);
            if (name.Length > 0) c.app_name = name;
        }
        if (ramLimitMb > 0) c.ram_limit_mb = (uint)ramLimitMb;
        c.force_run = forceRun;
        // The app runs like the headless harness: a guest assertion must be logged and
        // left behind, not end the session. With force run off it still stops after a
        // few repeats, so a stuck game cannot spin.
        c.assert_nonfatal = c.force_run;
        c.prepare_sandbox();
    }

    // The report can contain bytes copied from the game's memory. Keep it plain ASCII.
    private static string sanitize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            if (ch >= 0x80 || (ch < 0x20 && ch != '\n' && ch != '\t')) sb.Append('?');
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    public static string run(string execPath, string deviceModel, long maxInsns, int ramLimitMb,
                             bool forceRun, string sandbox)
    {
        string report;
        try
        {
            using (var c = new Core())
            {
                string exe = execPath ?? "";
                setup_core(c, exe, deviceModel, sandbox, ramLimitMb, forceRun);
                report = c.run_report(exe, (ulong)maxInsns);
            }
        }
        catch (Exception e)
        {
            report = "The native core stopped with an error: " + e.Message;
        }
        return sanitize(report);
    }

    // ---- live session: boot once, then step one frame per call and copy the picture out.
    public static bool sessionStart(string execPath, string deviceModel, long maxInsns,
                                    int ramLimitMb, bool forceRun, int fps, int fbW, int fbH,
                                    string sandbox)
    {
        bool ok = false;
        try
        {
            if (core != null) { core.Dispose(); core = null; }
            string exe = execPath ?? "";
            core = new Core();
            setup_core(core, exe, deviceModel, sandbox, ramLimitMb, forceRun, fps);
            // The screen size the game asks for, from the IPA's orientation: the core
            // composes the picture at that size, so a landscape game is not squeezed
            // into a portrait frame.
            if (fbW > 0 && fbH > 0) { core.ui_fb_w = (uint)fbW; core.ui_fb_h = (uint)fbH; }
            CrashTrail.start(core.sandbox_dir);
            ok = core.start_session(exe, (ulong)maxInsns);
        }
        catch
        {
            ok = false;
        }
        return ok;
    }

    public static bool sessionStep()
    {
        if (core == null) return false;
        try
        {
            bool ok = core.step_frame();
            if (ok && core.frames_run % 10 == 0)
                CrashTrail.beat(core.frames_run, core.log.ToString());
            return ok;
        }
        catch
        {
            return false;
        }
    }

    public static int sessionWidth() => core != null ? (int)core.ui_fb_w : 0;
    public static int sessionHeight() => core != null ? (int)core.ui_fb_h : 0;

    // Copies the composed frame into the caller's int array as 0xAARRGGBB.
    public static bool sessionFrame(int[] outPixels)
    {
        if (core == null || outPixels == null) return false;
        uint w = core.ui_fb_w, h = core.ui_fb_h;
        var fb = core.ui_fb;
        long need = (long)w * h;
        if (fb.Count < need * 4 || outPixels.Length < need) return false;
        int n = (int)need;
        for (int i = 0; i < n; i++)
        {
            int o = i * 4;
            outPixels[i] = unchecked((int)(0xFF000000u | ((uint)fb[o] << 16) | ((uint)fb[o + 1] << 8) | fb[o + 2]));
        }
        return true;
    }

    // phase: 0 = finger down, 1 = finger moved, 2 = finger up. A press stays down
    // across frames, so the game sees a drag and not a series of taps.
    public static void sessionTouch(float x, float y, int phase)
    {
        if (core == null) return;
        if (phase == 0) core.post_touch_down(x, y);
        else if (phase == 1) core.post_touch_move(x, y);
        else core.post_touch_up(x, y);
        // A crash can happen in the frame that takes the tap, so mark the trail now.
        CrashTrail.beat(core.frames_run, core.log.ToString() + "\n[trail] touch " +
                        (int)x + "," + (int)y + " phase " + phase);
    }

    // ---- sound: the app drains the mixed stream into an AudioTrack.
    public static int sessionAudioRate() => core != null ? (int)AudioEngine.kRate : 0;
    public static int sessionAudioChannels() => core != null ? (int)AudioEngine.kChannels : 0;

    // Copies up to outSamples.Length interleaved 16-bit samples; returns how many were written.
    public static int sessionAudioRead(short[] outSamples)
    {
        if (core == null || outSamples == null || outSamples.Length <= 0) return 0;
        try
        {
            return (int)core.audio.read(outSamples, (uint)outSamples.Length);
        }
        catch
        {
            return 0;
        }
    }

    public static string sessionReport()
    {
        string report = core != null ? core.session_report() : "The core is not running.";
        return sanitize(report);
    }

    public static void sessionEnd()
    {
        CrashTrail.clear();
        if (core != null) { core.Dispose(); core = null; }
    }
}
