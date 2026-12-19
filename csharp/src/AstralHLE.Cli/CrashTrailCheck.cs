// Port of core-tests/crash_trail_check.cpp: the crash trail writes the log tail
// to the file on a beat and a clean end removes the file.
using System;
using System.IO;
using System.Text;
using AstralHLE;

public static class CrashTrailCheck
{
    private static string slurp(string p)
    {
        try { return File.Exists(p) ? File.ReadAllText(p, Encoding.Latin1) : ""; }
        catch { return ""; }
    }

    public static int Run(string[] args)
    {
        const string dir = "/tmp/trailtest";
        if (args.Length > 1 && args[1] == "crash")
        {
            CrashTrail.start(dir);
            CrashTrail.beat(60, "[dbg] a long tail\n[dbg] last line before the fault");
            // The C++ test raised SIGSEGV so the fault handler would add the line.
            // The C# port has no signal handler: leave the file for inspection.
            return 0;
        }
        try { Directory.CreateDirectory(dir); } catch { }
        try { File.Delete(dir + "/crash.txt"); } catch { }
        CrashTrail.start(dir);
        CrashTrail.beat(120, "[dbg] clean run line");
        bool exists = slurp(dir + "/crash.txt").Length > 0;
        CrashTrail.clear();
        bool gone = slurp(dir + "/crash.txt").Length == 0;
        Console.WriteLine($"beat wrote file: {(exists ? "yes" : "no")}");
        Console.WriteLine($"clear removed file: {(gone ? "yes" : "no")}");
        return (exists && gone) ? 0 : 1;
    }
}
