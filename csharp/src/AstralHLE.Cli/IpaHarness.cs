// Headless bring-up harness for AstralHLE (C# port of core-tests/ipa_harness.cpp).
//
//   astral ipa <game.ipa> [max_instructions] [--dir <extract_dir>] [--frames N]
//        [--session] [--touch frame,x,y] [--drag frame,x0,y0,x1,y1[,steps]]
//        [--screenshot out.png] [--screenshot2 frame,out.png] [--fb WxH] [--ram MB]
//        [--device id] [--sandbox dir] [--watch-ivar name] [--force] [--soundtest]
//        [--audio-out file.wav]
//
// Unpacks Payload/<App>.app from the IPA, loads the real Mach-O into the core,
// runs it, and prints where execution stops.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using AstralHLE;

public static class IpaHarness
{
    private static string plist_string(string text, string key)
    {
        int k = text.IndexOf("<key>" + key + "</key>", StringComparison.Ordinal);
        if (k < 0) return "";
        int s = text.IndexOf("<string>", k, StringComparison.Ordinal);
        if (s < 0) return "";
        s += 8;
        int e = text.IndexOf("</string>", s, StringComparison.Ordinal);
        if (e < 0) return "";
        return text.Substring(s, e - s);
    }

    private static bool is_macho(byte[] b)
    {
        if (b.Length < 28) return false;
        uint magic = (uint)(b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24));
        // 0xbebafeca is the fat header read little endian: the bytes are big endian.
        return magic == 0xfeedface || magic == 0xfeedfacf || magic == 0xcafebabe || magic == 0xbebafeca;
    }

    // Safe relative path: no absolute paths, no "..".
    private static bool safe_rel(string name)
    {
        if (name.Length == 0 || name[0] == '/') return false;
        string[] parts = name.Split('/');
        foreach (string part in parts) if (part == "..") return false;
        return true;
    }

    private static string usage()
    {
        return "usage: astral ipa <game.ipa> [max_instructions] [--dir <extract_dir>] [--frames N] " +
               "[--soundtest] [--audio-out file.wav] " +
               "[--touch frame,x,y] [--drag frame,x0,y0,x1,y1[,steps]] [--screenshot out.png] " +
               "[--screenshot2 frame,out.png] [--fb WxH] " +
               "[--watch-ivar name] [--force] [--soundtest] [--audio-out file.wav]\n";
    }

    private static string fmt(string f, params object[] a)
    {
        return string.Format(CultureInfo.InvariantCulture, f, a);
    }

    private static uint u32(byte[] b, int o)
    {
        return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
    }

    public static int Run(string[] argv, int start)
    {
        string ipa = "", extract_dir = "", shot_path = "", shot2_path = "", sandbox_dir = "";
        bool session = false;
        int shot2_frame = -1;
        ulong max_insns = 50000000UL;
        uint frames = 300;
        uint fb_w = 0, fb_h = 0;
        uint ram_mb = 0;
        string device_id = "";
        var touches = new List<Core.TouchEvent>();
        var watch = new List<string>();
        bool force_run = false;
        bool sound_test = false;
        string audio_out = "";
        for (int i = start; i < argv.Length; i++)
        {
            string a = argv[i];
            if (a == "--dir" && i + 1 < argv.Length) { extract_dir = argv[++i]; continue; }
            if (a == "--sandbox" && i + 1 < argv.Length) { sandbox_dir = argv[++i]; continue; }
            if (a == "--session") { session = true; continue; }
            if (a == "--touch" && i + 1 < argv.Length)
            {
                string v = argv[++i];
                string[] p = v.Split(',');
                uint tf = 0; bool ok = p.Length >= 1 && uint.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out tf);
                float tx = 160, ty = 240;
                if (ok)
                {
                    if (p.Length >= 2) float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out tx);
                    if (p.Length >= 3) float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out ty);
                    // a tap: down, move and up in one frame
                    touches.Add(new Core.TouchEvent { frame = tf, x = tx, y = ty, phase = 0 });
                    touches.Add(new Core.TouchEvent { frame = tf, x = tx, y = ty, phase = 1 });
                    touches.Add(new Core.TouchEvent { frame = tf, x = tx, y = ty, phase = 2 });
                }
                continue;
            }
            if (a == "--drag" && i + 1 < argv.Length)
            {
                string v = argv[++i];
                string[] p = v.Split(',');
                int f = -1; float x0 = 160, y0 = 240, x1 = 160, y1 = 240; int steps = 8;
                if (p.Length >= 5 && int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out f) && f >= 0 &&
                    float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out x0) &&
                    float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out y0) &&
                    float.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out x1) &&
                    float.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out y1))
                {
                    if (p.Length >= 6) int.TryParse(p[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out steps);
                    if (steps < 1) steps = 1;
                    touches.Add(new Core.TouchEvent { frame = (uint)f, x = x0, y = y0, phase = 0 });
                    for (int s = 1; s <= steps; s++)
                    {
                        float t = (float)s / steps;
                        touches.Add(new Core.TouchEvent { frame = (uint)(f + s), x = x0 + (x1 - x0) * t, y = y0 + (y1 - y0) * t, phase = 1 });
                    }
                    touches.Add(new Core.TouchEvent { frame = (uint)(f + steps + 1), x = x1, y = y1, phase = 2 });
                }
                continue;
            }
            if (a == "--fb" && i + 1 < argv.Length)
            {
                string[] p = argv[++i].Split('x');
                int w = 0, h = 0;
                if (p.Length == 2 && int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out w) &&
                    int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out h) && w > 0 && h > 0)
                {
                    fb_w = (uint)w; fb_h = (uint)h;
                }
                continue;
            }
            if (a == "--ram" && i + 1 < argv.Length) { int.TryParse(argv[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rm); ram_mb = rm > 0 ? (uint)rm : 0; continue; }
            if (a == "--device" && i + 1 < argv.Length) { device_id = argv[++i]; continue; }
            if (a == "--frames" && i + 1 < argv.Length) { int.TryParse(argv[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fr); frames = fr > 0 ? (uint)fr : 0; continue; }
            if (a == "--screenshot" && i + 1 < argv.Length) { shot_path = argv[++i]; continue; }
            if (a == "--screenshot2" && i + 1 < argv.Length)
            {
                string v = argv[++i];
                int comma = v.IndexOf(',');
                if (comma >= 0)
                {
                    int.TryParse(v.Substring(0, comma), NumberStyles.Integer, CultureInfo.InvariantCulture, out shot2_frame);
                    shot2_path = v.Substring(comma + 1);
                }
                continue;
            }
            if (a == "--watch-ivar" && i + 1 < argv.Length) { watch.Add(argv[++i]); continue; }
            if (a == "--force") { force_run = true; continue; }
            if (a == "--soundtest") { sound_test = true; continue; }
            if (a == "--audio-out" && i + 1 < argv.Length) { audio_out = argv[++i]; continue; }
            if (a == "-h" || a == "--help") { Console.Error.Write(usage()); return 1; }
            if (ipa.Length == 0) ipa = a;
            else ulong.TryParse(a, NumberStyles.Integer, CultureInfo.InvariantCulture, out max_insns);
        }
        if (ipa.Length == 0)
        {
            Console.Error.Write("usage: astral ipa <game.ipa> [max_instructions] [--dir <extract_dir>] [--frames N] " +
                                "[--touch frame,x,y] [--screenshot out.png] [--watch-ivar name] [--force]\n");
            return 1;
        }

        if (!File.Exists(ipa)) { Console.Error.Write($"cannot open {ipa}\n"); return 1; }
        byte[] zip = File.ReadAllBytes(ipa);

        // Find the app bundle inside Payload/.
        string app_prefix = "";
        using (ZipArchive za = ZipFile.OpenRead(ipa))
        {
            foreach (ZipArchiveEntry ze in za.Entries)
            {
                string name = ze.FullName;
                if (!name.StartsWith("Payload/", StringComparison.Ordinal)) continue;
                int slash = name.IndexOf('/', 8);   // skip "Payload/" itself
                if (slash < 0) continue;
                string dir = name.Substring(0, slash);
                if (dir.Length > 4 && dir.EndsWith(".app", StringComparison.Ordinal)) { app_prefix = dir + "/"; break; }
            }
            if (app_prefix.Length == 0) { Console.Error.Write($"no Payload/*.app bundle in {ipa}\n"); return 1; }

            if (extract_dir.Length == 0)
            {
                string baseName = Path.GetFileNameWithoutExtension(ipa);
                extract_dir = Path.Combine(Path.GetTempPath(), "astralhle-" + baseName);
            }
            string app_bundle = app_prefix;
            if (app_bundle.EndsWith("/", StringComparison.Ordinal)) app_bundle = app_bundle.Substring(0, app_bundle.Length - 1);
            string app_dir = Path.Combine(extract_dir, Path.GetFileName(app_bundle));
            try { Directory.CreateDirectory(app_dir); }
            catch (Exception ex) { Console.Error.Write($"cannot create {app_dir}: {ex.Message}\n"); return 1; }

            long files = 0;
            foreach (ZipArchiveEntry ze in za.Entries)
            {
                string name = ze.FullName;
                if (!name.StartsWith(app_prefix, StringComparison.Ordinal)) continue;
                string rel = name.Substring(app_prefix.Length);
                if (rel.Length == 0 || rel.EndsWith("/", StringComparison.Ordinal)) continue;
                if (!safe_rel(rel)) continue;
                string dest = Path.Combine(app_dir, rel.Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    string parent = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    using (Stream input = ze.Open())
                    using (FileStream outFs = File.Create(dest))
                    {
                        input.CopyTo(outFs);
                    }
                }
                catch (Exception ex) { Console.Error.Write($"cannot write {dest}: {ex.Message}\n"); return 1; }
                files++;
            }

            // Info.plist: read the executable name (XML plists only; binary plists fall
            // back to finding the Mach-O executable in the bundle).
            string exe_name = "", bundle_id = "", main_nib = "";
            string plist_path = Path.Combine(app_dir, "Info.plist");
            if (File.Exists(plist_path))
            {
                string text = File.ReadAllText(plist_path, Encoding.Latin1);
                if (text.StartsWith("<?xml", StringComparison.Ordinal) || text.StartsWith("<plist", StringComparison.Ordinal))
                {
                    exe_name = plist_string(text, "CFBundleExecutable");
                    bundle_id = plist_string(text, "CFBundleIdentifier");
                    main_nib = plist_string(text, "NSMainNibFile");
                }
                // Older games ship a binary Info.plist: read the key with the core's parser.
                if (main_nib.Length == 0) Core.read_plist_string(plist_path, "NSMainNibFile", out main_nib);
            }
            if (exe_name.Length == 0 || !File.Exists(Path.Combine(app_dir, exe_name)))
            {
                exe_name = "";
                foreach (string file in Directory.EnumerateFiles(app_dir))
                {
                    byte[] all = File.ReadAllBytes(file);
                    byte[] head = new byte[Math.Min(64, all.Length)];
                    Array.Copy(all, head, head.Length);
                    if (!is_macho(head)) continue;
                    MachInfo mi = new MachInfo();
                    if (MachInfo.parse_macho(all, mi) && mi.filetype == 2 && mi.cputype == 12) { exe_name = Path.GetFileName(file); break; }
                }
            }
            if (exe_name.Length == 0) { Console.Error.Write($"no 32-bit ARM executable found in {app_dir}\n"); return 1; }

            string exe_path = Path.Combine(app_dir, exe_name);
            Console.WriteLine("AstralHLE headless harness");
            Console.WriteLine($"IPA:        {ipa}");
            Console.WriteLine($"Bundle:     {app_dir} ({files} files)");
            if (bundle_id.Length != 0) Console.WriteLine($"Identifier: {bundle_id}");
            if (main_nib.Length != 0) Console.WriteLine($"Main nib:   {main_nib}");
            Console.WriteLine($"Executable: {exe_path}");
            Console.WriteLine($"Max insns:  {max_insns}\n");

            // ASTRAL_TWICE runs a second session in the same process, as the app does
            // when a game is opened again after the first one ended.
            int rounds = (session && Environment.GetEnvironmentVariable("ASTRAL_TWICE") != null) ? 2 : 1;
            for (int round = 0; round < rounds; round++)
            {
                Core core = new Core();
                core.bundle_dir = app_dir;
                core.game_dir = app_dir;
                core.main_nib = main_nib;
                core.app_name = Path.GetFileNameWithoutExtension(exe_name);   // maps /<name>.app/... guest paths
                core.assert_nonfatal = true;                          // bring-up mode: keep going after misses
                core.force_run = force_run;                           // --force: no stop on unimplemented calls
                if (ram_mb != 0) core.ram_limit_mb = ram_mb;          // --ram: same heap size the app gives
                if (device_id.Length != 0) core.device_model = device_id;   // --device: the model the app reports
                core.touch_events = touches;
                core.watch_ivars = watch;
                core.runloop_frames = frames;
                if (fb_w != 0 && fb_h != 0) { core.ui_fb_w = fb_w; core.ui_fb_h = fb_h; }
                core.shot2_frame = shot2_frame;
                core.shot2_path = shot2_path;
                // The game writes its saves here; the default sits next to the extracted app.
                core.sandbox_dir = sandbox_dir.Length == 0 ? (extract_dir + "/../sandbox/" + core.app_name) : sandbox_dir;
                core.prepare_sandbox();
                if (session)
                {
                    // The app's path: boot, then one frame per call, and show what the app shows.
                    // --soundtest asks the sound calls to name themselves, so a silent game shows why.
                    if ((sound_test || audio_out.Length != 0) && Environment.GetEnvironmentVariable("ASTRAL_AUDDBG") == null)
                        Environment.SetEnvironmentVariable("ASTRAL_AUDDBG", "1");
                    bool ok = core.start_session(exe_path, max_insns);
                    Console.WriteLine("Session start: " + (ok ? "ok" : "failed"));
                    // The app drains the mixer from its own thread every frame. Do the same here,
                    // or the ring fills with the first seconds and the mixer stops.
                    bool capture_audio = sound_test || audio_out.Length != 0;
                    var heard = new List<short>();
                    short[] abuf = new short[4096];
                    for (uint i = 0; i < frames && !core.exited; i++)
                    {
                        core.step_frame();
                        if (capture_audio)
                        {
                            uint n;
                            while ((n = core.audio.read(abuf, (uint)abuf.Length)) > 0)
                                for (uint k = 0; k < n; k++) heard.Add(abuf[k]);
                        }
                    }
                    Console.WriteLine($"Session: {core.frames_run} frame(s), GL draws {core.gl_draws}, UI frames {core.ui_frames}, instructions {core.cpu.icount}");
                    Console.WriteLine("Stop: " + (core.stop_reason.Length == 0 ? "(running)" : core.stop_reason));
                    // A session that stops early shows the same report the app shows.
                    if (core.stop_reason.Length != 0) Console.WriteLine($"\n--- core report ---\n{core.session_report()}\n");
                    if (capture_audio)
                    {
                        uint peak = 0;
                        ulong non_zero = 0;
                        double sumsq = 0;
                        foreach (short v in heard)
                        {
                            int a = v < 0 ? -v : v;
                            if ((uint)a > peak) peak = (uint)a;
                            if (v != 0) non_zero++;
                            sumsq += (double)v * (double)v;
                        }
                        double seconds = (double)(heard.Count / 2) / (double)AudioEngine.kRate;
                        double rms = heard.Count == 0 ? 0.0 : Math.Sqrt(sumsq / (double)heard.Count);
                        Console.WriteLine($"Sound: {core.audio.mixed_frames()} frame(s) mixed, {core.audio.voices_started()} voice(s) started, mixer peak {core.audio.peak()}");
                        if (sound_test)
                            Console.WriteLine(fmt("Sound test: {0}  ({1:F2} s captured, peak {2}, {3} of {4} samples non-zero, rms {5:F0})",
                                peak != 0 ? "PASS, the mixer made sound" : "FAIL, the mixer made silence", seconds, peak, non_zero, heard.Count, rms));
                        string logText = core.log.ToString();
                        int pos = 0;
                        while ((pos = logText.IndexOf("[audio]", pos, StringComparison.Ordinal)) >= 0)
                        {
                            int e = logText.IndexOf('\n', pos);
                            Console.WriteLine("  " + (e < 0 ? logText.Substring(pos) : logText.Substring(pos, e - pos)));
                            if (e < 0) break;
                            pos = e + 1;
                        }
                        if (audio_out.Length != 0)
                        {
                            try
                            {
                                using (FileStream f = File.Create(audio_out))
                                {
                                    uint bytes = (uint)(heard.Count * 2);
                                    byte[] h = new byte[44];
                                    h[0] = (byte)'R'; h[1] = (byte)'I'; h[2] = (byte)'F'; h[3] = (byte)'F';
                                    h[8] = (byte)'W'; h[9] = (byte)'A'; h[10] = (byte)'V'; h[11] = (byte)'E';
                                    h[12] = (byte)'f'; h[13] = (byte)'m'; h[14] = (byte)'t'; h[15] = (byte)' ';
                                    h[16] = 16; h[20] = 1;
                                    h[22] = (byte)AudioEngine.kChannels;
                                    h[24] = (byte)(AudioEngine.kRate & 0xff);
                                    h[25] = (byte)(AudioEngine.kRate >> 8);
                                    h[26] = (byte)(AudioEngine.kRate >> 16);
                                    h[27] = (byte)(AudioEngine.kRate >> 24);
                                    uint byte_rate = AudioEngine.kRate * AudioEngine.kChannels * 2;
                                    h[28] = (byte)byte_rate; h[29] = (byte)(byte_rate >> 8); h[30] = (byte)(byte_rate >> 16); h[31] = (byte)(byte_rate >> 24);
                                    h[32] = (byte)(AudioEngine.kChannels * 2);
                                    h[34] = 16;
                                    h[36] = (byte)'d'; h[37] = (byte)'a'; h[38] = (byte)'t'; h[39] = (byte)'a';
                                    uint riff = 36 + bytes;
                                    for (int k = 0; k < 4; k++) { h[4 + k] = (byte)(riff >> (8 * k)); h[40 + k] = (byte)(bytes >> (8 * k)); }
                                    f.Write(h, 0, 44);
                                    byte[] sb = new byte[heard.Count * 2];
                                    for (int k = 0; k < heard.Count; k++) { sb[k * 2] = (byte)heard[k]; sb[k * 2 + 1] = (byte)(heard[k] >> 8); }
                                    if (bytes != 0) f.Write(sb, 0, (int)bytes);
                                }
                                Console.WriteLine("Sound file: " + audio_out);
                            }
                            catch
                            {
                                Console.WriteLine("Sound file FAILED: " + audio_out);
                            }
                        }
                    }
                    if (shot_path.Length != 0)
                    {
                        try
                        {
                            string parent = Path.GetDirectoryName(shot_path);
                            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        }
                        catch { }
                        if (core.save_ui_png(shot_path)) Console.WriteLine("Screenshot: " + Path.GetFullPath(shot_path));
                        else Console.WriteLine("Screenshot FAILED: " + shot_path);
                    }
                    if (round + 1 < rounds) { Console.WriteLine("\n---- second session in the same process ----"); continue; }
                    return 0;
                }
                string report = core.run_report(exe_path, max_insns);
                Console.Out.Write(report);

                long methods = 0;
                foreach (var kv in core.objc_classes) methods += kv.Value.guest_methods.Count;
                Console.WriteLine("\n=== Where execution stopped ===");
                if (core.force_run && core.stop_reason.Length == 0)
                {
                    Console.WriteLine($"Force run kept the game going. Last missing call at 0x{core.stop_pc:x8}");
                    if (core.stop_import.Length != 0) Console.WriteLine("Last missing C function: " + core.stop_import);
                }
                else if (core.stop_import.Length != 0 || core.stop_selector.Length != 0)
                {
                    Console.WriteLine($"Address: 0x{core.stop_pc:x8}");
                    string sym = core.symbol_near(core.stop_pc);
                    Console.WriteLine("Symbol:  " + (sym.Length == 0 ? "(no symbol)" : sym));
                    if (core.stop_import.Length != 0) Console.WriteLine("Missing C function: " + core.stop_import);
                    if (core.stop_selector.Length != 0) Console.WriteLine($"Objective-C message: [{core.stop_class} {core.stop_selector}]");
                }
                else
                {
                    Console.WriteLine("No missing import or message. " + core.stop_reason);
                }
                Console.WriteLine($"Guest classes: {core.objc_classes.Count}, guest methods: {methods}");
                if (Environment.GetEnvironmentVariable("ASTRAL_CLASSES") != null)
                {
                    foreach (var kv in core.objc_classes)
                    {
                        foreach (var m in kv.Value.guest_methods)
                        {
                            if (m.Key.StartsWith("touches", StringComparison.Ordinal) || m.Key == "layoutSubviews" || m.Key == "setOrientation:")
                                Console.WriteLine($"METHOD {kv.Key}|{m.Key} imp=0x{m.Value:x8}");
                        }
                    }
                }
                if (core.last_view_controller != 0)
                {
                    var sb = new StringBuilder();
                    sb.Append($"Last view controller 0x{core.last_view_controller:x8} ivars:");
                    for (int k = 0; k < 32; k++) sb.Append($" +{k * 4:x2}={core.mem.read32(core.last_view_controller + (uint)(k * 4)):x8}");
                    sb.Append('\n');
                    Console.Out.Write(sb.ToString());
                }
                Console.WriteLine($"Instructions: {core.cpu.icount}, HLE calls: {core.hle_calls}");

                foreach (var kv in core.watch_tracks)
                {
                    var tr = kv.Value;
                    Console.WriteLine($"\n=== {kv.Key} track ({tr.Count} samples) ===");
                    float minx = 1e9f, maxx = -1e9f, miny = 1e9f, maxy = -1e9f;
                    for (int k = 0; k < tr.Count; k++)
                    {
                        Console.WriteLine(fmt("  frame {0,4}: ({1:F1}, {2:F1})", k * 30, tr[k].first, tr[k].second));
                        minx = Math.Min(minx, tr[k].first); maxx = Math.Max(maxx, tr[k].first);
                        miny = Math.Min(miny, tr[k].second); maxy = Math.Max(maxy, tr[k].second);
                    }
                    bool moved = tr.Count > 1 && (maxx - minx > 0.5f || maxy - miny > 0.5f);
                    bool inb = minx >= 0 && maxx <= core.ui_fb_w && miny >= 0 && maxy <= core.ui_fb_h;
                    Console.WriteLine($"  moved: {(moved ? "yes" : "no")}, in bounds: {(inb ? "yes" : "no")}");
                }
                if (shot_path.Length != 0)
                {
                    try
                    {
                        string parent = Path.GetDirectoryName(shot_path);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    }
                    catch { }
                    if (core.save_ui_png(shot_path)) Console.WriteLine("\nScreenshot: " + Path.GetFullPath(shot_path));
                    else Console.WriteLine("\nScreenshot FAILED: " + shot_path);
                }
                return 0;
            }
            return 0;
        }
    }
}
