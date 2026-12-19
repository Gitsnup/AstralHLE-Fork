// Port of Util.kt: preferences, sandbox folder, options, RAM/GPU policy, clock,
// screenshots and battery.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using JFile = Java.IO.File;

namespace AstralHLE.Android;

public enum Backend { AUTO, OPENGL, VULKAN }

/// <summary>Helpers that the Kotlin app declared at the top of Util.kt.</summary>
public static class Util
{
    private static readonly Regex sandboxUnsafe = new Regex("[^A-Za-z0-9._-]");

    /// <summary>
    /// The folder a game keeps its saves in. It sits in Android/data/&lt;package&gt;/files/sandbox,
    /// so the files stay on the phone and one game never sees another game's data.
    /// </summary>
    public static string sandboxOf(Context c, Game g)
    {
        var root = new JFile(c.GetExternalFilesDir(null) ?? c.FilesDir, "sandbox");
        string clean(string s) => sandboxUnsafe.Replace(s, "_");
        string legacy = clean(g?.id ?? "game");
        string named = clean(Library.bundleId(c, g) ?? "");
        // A crafted Info.plist must not name the folder ".." or another path.
        string key = (named.Length == 0 || !named.Any(char.IsLetterOrDigit)) ? legacy : named;
        var dir = new JFile(root, key);
        var old = new JFile(root, legacy);
        // Older builds named the folder after the library id. Move those saves once.
        // An empty folder from a later build does not win over the old saves.
        var oldFiles = old.IsDirectory ? old.ListFiles() : null;
        if (key != legacy && old.IsDirectory && (!dir.Exists() || oldFiles == null || oldFiles.Length == 0))
        {
            if (dir.Exists()) dir.Delete();
            old.RenameTo(dir);
        }
        dir.Mkdirs();
        return dir.Path;
    }
}

/// <summary>Choices shown in the Device model and Language settings.</summary>
public static class Options
{
    public static readonly List<string> deviceNames = new List<string> { "Default", "iPhone", "iPhone 3G", "iPhone 3GS", "iPhone 4" };
    public static readonly List<string> deviceIds = new List<string> { "iPhone2,1", "iPhone1,1", "iPhone1,2", "iPhone2,1", "iPhone3,1" };
    public static readonly List<string> languages = new List<string>
    {
        "Default (English)", "English", "普通话", "हिन्दी", "Español", "Français", "العربية", "বাংলা", "Русский", "Português",
        "اردو", "Bahasa Indonesia", "Deutsch", "日本語", "मराठी", "తెలుగు", "Türkçe", "தமிழ்", "粵語", "Tiếng Việt",
        "한국어", "Italiano", "Basa Jawa", "فارسی", "ગુજરાતી", "Polski", "Українська", "Bahasa Melayu", "ಕನ್ನಡ", "ଓଡ଼ିଆ",
        "Română", "Português brasileiro"
    };

    // PascalCase aliases, for callers that follow the C# naming convention.
    public static List<string> DeviceNames => deviceNames;
    public static List<string> DeviceIds => deviceIds;
    public static List<string> Languages => languages;
}

/// <summary>Saved settings (SharedPreferences "astral").</summary>
public static class Prefs
{
    private static ISharedPreferences sp(Context c) => c.GetSharedPreferences("astral", FileCreationMode.Private);

    public static int getInt(Context c, string k, int d) => sp(c).GetInt(k, d);
    public static void setInt(Context c, string k, int v) => sp(c).Edit().PutInt(k, v).Apply();
    public static bool getBool(Context c, string k, bool d) => sp(c).GetBoolean(k, d);
    public static void setBool(Context c, string k, bool v) => sp(c).Edit().PutBoolean(k, v).Apply();
    public static long getLong(Context c, string k, long d) => sp(c).GetLong(k, d);
    public static void setLong(Context c, string k, long v) => sp(c).Edit().PutLong(k, v).Apply();
    public static string getStr(Context c, string k, string d) => sp(c).GetString(k, d) ?? d;
    public static void setStr(Context c, string k, string v) => sp(c).Edit().PutString(k, v).Apply();

    public static int GetInt(Context c, string k, int d) => getInt(c, k, d);
    public static void SetInt(Context c, string k, int v) => setInt(c, k, v);
    public static bool GetBool(Context c, string k, bool d) => getBool(c, k, d);
    public static void SetBool(Context c, string k, bool v) => setBool(c, k, v);
    public static long GetLong(Context c, string k, long d) => getLong(c, k, d);
    public static void SetLong(Context c, string k, long v) => setLong(c, k, v);
    public static string GetStr(Context c, string k, string d) => getStr(c, k, d);
    public static void SetStr(Context c, string k, string v) => setStr(c, k, v);

    // Quality: 1 = original game resolution, 2..5 = multiplier
    public static int scale(Context c) => getInt(c, "scale", 1);
    public static bool fps(Context c) => getBool(c, "fps", false);
    public static int fpsCorner(Context c) => getInt(c, "fpsCorner", 1);          // 0 TL, 1 TR, 2 BR, 3 BL
    public static bool displayFull(Context c) => getBool(c, "displayFull", false); // false = Minimal (original aspect ratio)
    public static bool forceRun(Context c) => getBool(c, "forceRun", true);        // keep running when a call is not implemented
    public static int fpsCap(Context c) => Math.Clamp(getInt(c, "fpsCap", 60), 15, 240);   // frames per second the core steps
    public static bool lockScreen(Context c) => getBool(c, "lockScreen", true);

    public static Backend backend(Context c)
    {
        try
        {
            string s = getStr(c, "backend", "AUTO");
            return Enum.TryParse<global::AstralHLE.Android.Backend>(s, false, out var b) ? b : global::AstralHLE.Android.Backend.AUTO;
        }
        catch { return global::AstralHLE.Android.Backend.AUTO; }
    }
    public static int deviceIndex(Context c) => getInt(c, "device", 0);
    public static int languageIndex(Context c) => getInt(c, "language", 0);
    public static string gamesJson(Context c) => getStr(c, "games", "[]");
    public static string recentId(Context c) => sp(c).GetString("recent", null);

    public static int Scale(Context c) => scale(c);
    public static bool Fps(Context c) => fps(c);
    public static int FpsCorner(Context c) => fpsCorner(c);
    public static bool DisplayFull(Context c) => displayFull(c);
    public static bool ForceRun(Context c) => forceRun(c);
    public static int FpsCap(Context c) => fpsCap(c);
    public static bool LockScreen(Context c) => lockScreen(c);
    public static Backend Backend(Context c) => backend(c);
    public static int DeviceIndex(Context c) => deviceIndex(c);
    public static int LanguageIndex(Context c) => languageIndex(c);
    public static string GamesJson(Context c) => gamesJson(c);
    public static string RecentId(Context c) => recentId(c);
}

public static class GpuPolicy
{
    public static bool vulkanAvailable(Context c) =>
        Build.VERSION.SdkInt >= BuildVersionCodes.N &&
        c.PackageManager.HasSystemFeature(PackageManager.FeatureVulkanHardwareVersion, 0x401000);

    public static double totalRamGb(Context c)
    {
        var am = (ActivityManager)c.GetSystemService(Context.ActivityService);
        var mi = new ActivityManager.MemoryInfo();
        am.GetMemoryInfo(mi);
        return mi.TotalMem / (1024.0 * 1024.0 * 1024.0);
    }

    public static bool isHighEnd(Context c)
    {
        var am = (ActivityManager)c.GetSystemService(Context.ActivityService);
        return Build.VERSION.SdkInt >= BuildVersionCodes.Q && !am.IsLowRamDevice && totalRamGb(c) >= 5.5;
    }

    /// <summary>What the emulator really uses. Auto picks Vulkan only on capable, high-end, Android 10+ phones.</summary>
    public static Backend resolve(Context c)
    {
        switch (Prefs.backend(c))
        {
            case Backend.OPENGL: return Backend.OPENGL;
            case Backend.VULKAN: return vulkanAvailable(c) ? Backend.VULKAN : Backend.OPENGL;
            default: return (vulkanAvailable(c) && isHighEnd(c)) ? Backend.VULKAN : Backend.OPENGL;
        }
    }

    public static bool VulkanAvailable(Context c) => vulkanAvailable(c);
    public static double TotalRamGb(Context c) => totalRamGb(c);
    public static bool IsHighEnd(Context c) => isHighEnd(c);
    public static Backend Resolve(Context c) => resolve(c);
}

/// <summary>RAM given to the game's heap. Auto is small enough for low-end phones.</summary>
public static class Ram
{
    public static int autoMb(Context c) => Math.Clamp((int)(GpuPolicy.totalRamGb(c) * 1024 / 8), 64, 256);
    public static int limitMb(Context c) =>
        Prefs.getBool(c, "ramAuto", true) ? autoMb(c) : Math.Clamp(Prefs.getInt(c, "ramMb", 256), 1, 2048);
    public static string label(int mb) =>
        mb >= 1024 ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} GB", mb / 1024.0) : mb + " MB";

    public static int AutoMb(Context c) => autoMb(c);
    public static int LimitMb(Context c) => limitMb(c);
    public static string Label(int mb) => label(mb);
}

/// <summary>Time shown inside AstralHLE (can be set by hand, never changes the real phone clock).</summary>
public static class Clock
{
    public static long now(Context c) =>
        Prefs.getBool(c, "timeAuto", true)
            ? Java.Lang.JavaSystem.CurrentTimeMillis()
            : Java.Lang.JavaSystem.CurrentTimeMillis() + Prefs.getLong(c, "timeOffset", 0L);
    public static bool is24(Context c) => Prefs.getBool(c, "time24", global::Android.Text.Format.DateFormat.Is24HourFormat(c));
    public static string timeText(Context c) =>
        new Java.Text.SimpleDateFormat(is24(c) ? "HH:mm" : "h:mm", Java.Util.Locale.Default).Format(new Java.Util.Date(now(c)));
    public static string dateText(Context c) =>
        new Java.Text.SimpleDateFormat("EEEE, d MMMM", Java.Util.Locale.Default).Format(new Java.Util.Date(now(c)));
    public static string fullText(Context c) =>
        new Java.Text.SimpleDateFormat(is24(c) ? "d MMM yyyy, HH:mm" : "d MMM yyyy, h:mm a", Java.Util.Locale.Default).Format(new Java.Util.Date(now(c)));

    public static long Now(Context c) => now(c);
    public static bool Is24(Context c) => is24(c);
    public static string TimeText(Context c) => timeText(c);
    public static string DateText(Context c) => dateText(c);
    public static string FullText(Context c) => fullText(c);
}

/// <summary>Saves a capture of the emulator picture (no app controls in it) as a PNG.</summary>
public static class Shots
{
    public static string save(Context c, global::Android.Graphics.Bitmap bmp)
    {
        string name = "AstralHLE-" + new Java.Text.SimpleDateFormat("yyyyMMdd-HHmmss", Java.Util.Locale.Us).Format(new Java.Util.Date()) + ".png";
        // Android 10 and newer: write into the gallery without any permission.
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
        {
            try
            {
                var info = new ContentValues();
                info.Put("display_name", name);
                info.Put("mime_type", "image/png");
                info.Put("relative_path", global::Android.OS.Environment.DirectoryPictures + "/AstralHLE");
                var uri = c.ContentResolver.Insert(MediaStore.Images.Media.ExternalContentUri, info);
                if (uri != null)
                {
                    using (var os = c.ContentResolver.OpenOutputStream(uri))
                    {
                        if (os != null) bmp.Compress(global::Android.Graphics.Bitmap.CompressFormat.Png, 100, os);
                    }
                    return "Saved to Pictures/AstralHLE";
                }
            }
            catch
            {
                // fall through to the app folder
            }
        }
        // Older Android, or the gallery refused: keep it in the app's own folder.
        try
        {
            var dir = new JFile(c.GetExternalFilesDir(global::Android.OS.Environment.DirectoryPictures) ?? c.FilesDir, "captures");
            if (!dir.Exists()) dir.Mkdirs();
            var f = new JFile(dir, name);
            using (var os = System.IO.File.Create(f.AbsolutePath))
            {
                bmp.Compress(global::Android.Graphics.Bitmap.CompressFormat.Png, 100, os);
            }
            return "Saved to " + f.AbsolutePath;
        }
        catch
        {
            return "Could not save the picture";
        }
    }

    public static string Save(Context c, global::Android.Graphics.Bitmap bmp) => save(c, bmp);
}

public static class BatteryInfo
{
    /// <summary>Returns (percent, charging).</summary>
    public static (int, bool) read(Context c)
    {
        var i = c.RegisterReceiver(null, new IntentFilter(Intent.ActionBatteryChanged));
        if (i == null) return (100, false);
        int level = i.GetIntExtra(BatteryManager.ExtraLevel, -1);
        int scale = i.GetIntExtra(BatteryManager.ExtraScale, 100);
        int st = i.GetIntExtra(BatteryManager.ExtraStatus, -1);
        int pct = (level >= 0 && scale > 0) ? level * 100 / scale : 100;
        return (pct, st == (int)global::Android.OS.BatteryStatus.Charging || st == (int)global::Android.OS.BatteryStatus.Full);
    }

    public static (int, bool) Read(Context c) => read(c);
}
