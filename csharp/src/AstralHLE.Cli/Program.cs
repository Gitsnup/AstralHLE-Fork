// AstralHLE host test tool (C# port of core-tests/cli_main.cpp, cpu_test.cpp,
// crash_trail_check.cpp and ipa_harness.cpp).
//
//   astral <mach-o> [max instructions] [bundle dir] [device] [ram_mb] [frames] [shot_frame] [shot_png] [touch]
//   astral ipa <game.ipa> [options]       headless IPA harness (see IpaHarness.cs)
//   astral cpu-test                        ARM/Thumb interpreter checks
//   astral crash-trail-check               crash trail file check
using System;
using System.Globalization;
using AstralHLE;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.Write("usage: astral <mach-o> [max_insns] [bundle_dir] [device] [ram_mb] [frames] [shot_frame] [shot_png]\n" +
                                "       astral ipa <game.ipa> [max_instructions] [--dir <extract_dir>] [--session] ...\n" +
                                "       astral cpu-test | crash-trail-check\n");
            return 1;
        }
        if (args[0] == "cpu-test") return CpuTest.Run();
        if (args[0] == "crash-trail-check") return CrashTrailCheck.Run(args);
        if (args[0] == "ipa") return IpaHarness.Run(args, 1);
        if (args[0] == "--session" || args[0] == "--help" || args[0] == "-h") return IpaHarness.Run(args, 0);
        return CliMain(args);
    }

    // Port of cli_main.cpp: astral_cli <mach-o file> [max instructions] [bundle dir] [device] [ram_mb] [frames] [shot_frame] [shot_png]
    private static int CliMain(string[] args)
    {
        var core = new Core();
        if (args.Length > 2) core.bundle_dir = args[2];
        core.assert_nonfatal = true;   // bring-up mode: assertions log and continue
        if (args.Length > 3) core.device_model = args[3];
        if (args.Length > 4) core.ram_limit_mb = (uint)int.Parse(args[4], CultureInfo.InvariantCulture);
        if (args.Length > 5) core.runloop_frames = (uint)int.Parse(args[5], CultureInfo.InvariantCulture);
        if (args.Length > 6) core.shot_frame = int.Parse(args[6], CultureInfo.InvariantCulture);
        if (args.Length > 7) core.shot_path = args[7];
        if (args.Length > 8)
        {
            // touch spec "frame,x,y" e.g. 120,160,240
            string[] p = args[8].Split(',');
            uint tf = 0; float tx = 160, ty = 240;
            if (p.Length >= 1 && uint.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out tf))
            {
                if (p.Length >= 2) float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out tx);
                if (p.Length >= 3) float.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out ty);
                // tap: down, move and up in one frame
                core.touch_events.Add(new Core.TouchEvent { frame = tf, x = tx, y = ty, phase = 0 });
                core.touch_events.Add(new Core.TouchEvent { frame = tf, x = tx, y = ty, phase = 1 });
                core.touch_events.Add(new Core.TouchEvent { frame = tf, x = tx, y = ty, phase = 2 });
            }
        }
        core.state_addr = 0x313a4; core.sound_flag_addr = 0x31388;   // Touch & Go globals
        G.g_watch_addr = core.state_watch;
        G.g_watch_log = core.watch_drain;
        ulong n = args.Length > 1 ? ulong.Parse(args[1], CultureInfo.InvariantCulture) : 50000000UL;
        string r = core.run_report(args[0], n);
        Console.Out.Write(r);
        return 0;
    }
}
