// Port of Library.kt: stores imported IPA files and the info shown on the home screen.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using Android.Content;
using Android.Graphics;
using Org.Json;
using JFile = Java.IO.File;
using Uri = Android.Net.Uri;

namespace AstralHLE.Android;

/// <summary>One imported game (Kotlin data class Game).</summary>
public sealed class Game
{
    public string id;
    public string name;
    public bool hasIcon;
    public string bundleId;

    public Game(string id, string name, bool hasIcon, string bundleId = "")
    {
        this.id = id;
        this.name = name;
        this.hasIcon = hasIcon;
        this.bundleId = bundleId;
    }

    public Game copy(string id = null, string name = null, bool? hasIcon = null, string bundleId = null) =>
        new Game(id ?? this.id, name ?? this.name, hasIcon ?? this.hasIcon, bundleId ?? this.bundleId);

    public Game Copy(string id = null, string name = null, bool? hasIcon = null, string bundleId = null) =>
        copy(id, name, hasIcon, bundleId);
}

/// <summary>Stores imported IPA files and the info shown on the home screen.</summary>
public static class Library
{
    private static readonly Regex infoRegex = new Regex("^Payload/[^/]+\\.app/Info\\.plist$");
    private static readonly Regex iconName = new Regex("^(app)?icon([-_.@0-9].*)?\\.png$", RegexOptions.IgnoreCase);
    private const int ICON_REV = 2;

    private static JFile dir(Context c)
    {
        var d = new JFile(c.FilesDir, "games");
        d.Mkdirs();
        return d;
    }

    public static JFile ipaFile(Context c, Game g) => new JFile(dir(c), g.id + ".ipa");
    public static JFile iconFile(Context c, Game g) => new JFile(dir(c), g.id + ".png");

    public static List<Game> list(Context c)
    {
        var arr = new JSONArray(Prefs.gamesJson(c));
        var r = new List<Game>();
        for (int i = 0; i < arr.Length(); i++)
        {
            var o = arr.GetJSONObject(i);
            r.Add(new Game(o.GetString("id"), o.GetString("name"), o.OptBoolean("icon", false), o.OptString("bundle", "")));
        }
        return r;
    }

    private static void save(Context c, List<Game> l)
    {
        var arr = new JSONArray();
        foreach (var g in l)
        {
            var o = new JSONObject();
            o.Put("id", g.id).Put("name", g.name).Put("icon", g.hasIcon).Put("bundle", g.bundleId);
            arr.Put(o);
        }
        Prefs.setStr(c, "games", arr.ToString());
    }

    public static void remove(Context c, Game g)
    {
        ipaFile(c, g).Delete(); iconFile(c, g).Delete();
        if (Prefs.recentId(c) == g.id) Prefs.setStr(c, "recent", null);
        save(c, list(c).Where(x => x.id != g.id).ToList());
    }

    // ---- zip helpers (System.IO.Compression in place of java.util.zip.ZipFile)
    private static byte[] ReadEntry(ZipArchiveEntry e)
    {
        using (var s = e.Open())
        using (var ms = new MemoryStream())
        {
            s.CopyTo(ms);
            return ms.ToArray();
        }
    }

    private static void DeleteTree(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    /// <summary>
    /// Unpacks the game's whole .app folder to the cache, so the core can read the executable,
    /// the nib files, images and every other resource. Returns the executable inside that folder.
    /// </summary>
    public static JFile extractExecutable(Context c, Game g)
    {
        try
        {
            using (var zip = ZipFile.OpenRead(ipaFile(c, g).Path))
            {
                var entries = zip.Entries;
                var plistEntry = entries.FirstOrDefault(e => infoRegex.IsMatch(e.FullName));
                if (plistEntry == null) return null;
                string appPrefix = plistEntry.FullName.Substring(0, plistEntry.FullName.Length - "Info.plist".Length);   // ends with '/'
                var info = Plist.Parse(ReadEntry(plistEntry));
                string exeName = info.TryGetValue("CFBundleExecutable", out var exeObj) ? exeObj as string : null;
                if (exeName == null) return null;
                string trimmed = appPrefix.TrimEnd('/');
                string bundleName = trimmed.Substring(trimmed.LastIndexOf('/') + 1);
                if (!bundleName.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) return null;
                // Drop the folder of an earlier run, so the cache holds one unpacked game at most.
                var old = c.CacheDir.ListFiles();
                if (old != null)
                    foreach (var f in old)
                        if (f.Name.StartsWith("app_")) DeleteTree(f.Path);
                var outDir = new JFile(new JFile(c.CacheDir, "app_" + g.id), bundleName);
                outDir.Mkdirs();
                foreach (var e in entries)
                {
                    if (!e.FullName.StartsWith(appPrefix) || e.FullName.EndsWith("/")) continue;
                    string rel = e.FullName.Substring(appPrefix.Length);
                    if (rel.Length == 0 || rel.Contains("..")) continue;
                    var f = new JFile(outDir, rel);
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(f.Path));
                    using (var i = e.Open())
                    using (var o = File.Create(f.Path))
                        i.CopyTo(o);
                }
                var exe = new JFile(outDir, exeName);
                if (!exe.IsFile) return null;
                return exe;
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>true = the game asks for portrait, false = landscape, null = the IPA does not say.</summary>
    public static bool? orientationOf(Context c, Game g)
    {
        try
        {
            using (var zip = ZipFile.OpenRead(ipaFile(c, g).Path))
            {
                var e = zip.Entries.FirstOrDefault(x => infoRegex.IsMatch(x.FullName));
                if (e == null) return null;
                var info = Plist.Parse(ReadEntry(e));
                string single = info.TryGetValue("UIInterfaceOrientation", out var so) ? so as string : null;
                var list = info.TryGetValue("UISupportedInterfaceOrientations", out var lo) ? lo as List<object> : null;
                string s = single ?? (list != null && list.Count > 0 ? list[0] as string : null);
                if (s == null) return null;
                if (s.Contains("Landscape")) return false;
                if (s.Contains("Portrait")) return true;
                return null;
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The game's own launch image (Default.png), if it has a real one.</summary>
    public static Bitmap splashOf(Context c, Game g)
    {
        try
        {
            using (var zip = ZipFile.OpenRead(ipaFile(c, g).Path))
            {
                var entries = zip.Entries;
                var plist = entries.FirstOrDefault(x => infoRegex.IsMatch(x.FullName));
                if (plist == null) return null;
                string appDir = plist.FullName.Substring(0, plist.FullName.Length - "Info.plist".Length);
                ZipArchiveEntry best = null;
                foreach (var e in entries)
                {
                    if (!e.FullName.StartsWith(appDir)) continue;
                    string n = e.FullName.Substring(appDir.Length);
                    if (n.Contains('/')) continue;
                    if (!n.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!(n.StartsWith("Default", StringComparison.OrdinalIgnoreCase) || n.StartsWith("LaunchImage", StringComparison.OrdinalIgnoreCase))) continue;
                    if (best == null || e.Length > best.Length) best = e;
                }
                if (best == null) return null;
                var bmp = IconDecoder.Decode(ReadEntry(best));
                if (bmp == null) return null;
                if (bmp.Width < 100 || bmp.Height < 100) return null;
                // ignore nearly black images (some games ship an empty Default.png)
                var tiny = Bitmap.CreateScaledBitmap(bmp, 8, 8, true);
                long sum = 0;
                for (int y = 0; y < 8; y++)
                    for (int x = 0; x < 8; x++)
                    {
                        int p = tiny.GetPixel(x, y);
                        sum += ((p >> 16) & 255) + ((p >> 8) & 255) + (p & 255);
                    }
                return sum / (64 * 3) < 14 ? null : bmp;
            }
        }
        catch
        {
            return null;
        }
    }

    public static Game find(Context c, string id) => id == null ? null : list(c).FirstOrDefault(x => x.id == id);

    private static readonly Dictionary<string, string> bundleIdCache = new Dictionary<string, string>();

    /// <summary>
    /// The app's own identifier (CFBundleIdentifier). The save folder is named after
    /// it, as in touchHLE, so the same app finds its saves again when its IPA is added again.
    /// </summary>
    public static string bundleId(Context c, Game g)
    {
        if (!string.IsNullOrWhiteSpace(g.bundleId)) return g.bundleId;
        lock (bundleIdCache)
        {
            if (bundleIdCache.TryGetValue(g.id, out var cached)) return cached;
            string id = "";
            try
            {
                using (var zip = ZipFile.OpenRead(ipaFile(c, g).Path))
                {
                    var e = zip.Entries.FirstOrDefault(x => infoRegex.IsMatch(x.FullName));
                    if (e != null)
                    {
                        var info = Plist.Parse(ReadEntry(e));
                        id = info.TryGetValue("CFBundleIdentifier", out var bo) ? (bo as string) ?? "" : "";
                    }
                }
            }
            catch
            {
                id = "";
            }
            string clean = id.Trim();
            if (clean.Length > 0)
            {
                bundleIdCache[g.id] = clean;
                save(c, list(c).Select(x => x.id == g.id ? x.copy(bundleId: clean) : x).ToList());
            }
            return clean;
        }
    }

    /// <summary>Names of the icon files that Info.plist lists, from old and new iOS keys.</summary>
    private static List<string> plistIconNames(Dictionary<string, object> info)
    {
        var outp = new List<string>();
        void add(string name)
        {
            string s = (name ?? "").Trim();
            if (s.Length == 0) return;
            string png = s.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? s : s + ".png";
            if (!outp.Contains(png)) outp.Add(png);
            if (!png.Contains('@'))
            {
                string png2 = png.Substring(0, png.Length - 4) + "@2x.png";
                if (!outp.Contains(png2)) outp.Add(png2);
            }
        }
        var icons = info.TryGetValue("CFBundleIcons", out var io) ? io as Dictionary<string, object> : null;
        var primary = icons != null && icons.TryGetValue("CFBundlePrimaryIcon", out var po) ? po as Dictionary<string, object> : null;
        if (primary != null && primary.TryGetValue("CFBundleIconFiles", out var fl) && fl is List<object> files)
            foreach (var f in files) add(f as string);
        if (primary != null && primary.TryGetValue("CFBundleIconName", out var nm)) add(nm as string);
        if (info.TryGetValue("CFBundleIconFiles", out var f2) && f2 is List<object> files2)
            foreach (var f in files2) add(f as string);
        if (info.TryGetValue("CFBundleIconFile", out var f3)) add(f3 as string);
        return outp;
    }

    /// <summary>
    /// The game's own icon. Files named in Info.plist win. Old games have no icon
    /// keys, so pick the largest top-level PNG whose name starts with "Icon".
    /// </summary>
    private static ZipArchiveEntry pickIcon(List<ZipArchiveEntry> entries, string appDir, Dictionary<string, object> info)
    {
        var top = entries.Where(e => !e.FullName.EndsWith("/") && e.FullName.StartsWith(appDir) && !e.FullName.Substring(appDir.Length).Contains('/')).ToList();
        var byName = new Dictionary<string, ZipArchiveEntry>();
        foreach (var e in top) byName[e.FullName.Substring(appDir.Length)] = e;
        ZipArchiveEntry best = null;
        foreach (var n in plistIconNames(info))
            if (byName.TryGetValue(n, out var e) && (best == null || e.Length > best.Length)) best = e;
        if (best != null) return best;
        foreach (var e in top)
        {
            string n = e.FullName.Substring(appDir.Length);
            if (iconName.IsMatch(n) && (best == null || e.Length > best.Length)) best = e;
        }
        return best;
    }

    /// <summary>Writes the home-screen copy of an icon: a 256 x 256 PNG.</summary>
    private static bool saveIcon(Context c, string id, Bitmap bmp)
    {
        if (bmp == null) return false;
        var scaled = Bitmap.CreateScaledBitmap(bmp, 256, 256, true);
        var file = iconFile(c, new Game(id, "", true));
        using (var os = System.IO.File.Create(file.Path))
        {
            scaled.Compress(Bitmap.CompressFormat.Png, 100, os);
        }
        return true;
    }

    /// <summary>
    /// Older builds saved the largest PNG with "icon" in its name. Read the saved icons once
    /// more with the new rule. Returns true when a game may have a new picture.
    /// </summary>
    public static bool repairIcons(Context c)
    {
        if (Prefs.getInt(c, "iconRev", 1) >= ICON_REV) return false;
        var games = list(c);
        bool changed = false;
        var fixedList = new List<Game>();
        foreach (var g in games)
        {
            var ipa = ipaFile(c, g);
            if (!ipa.IsFile) { fixedList.Add(g); continue; }
            Bitmap bmp = null;
            try
            {
                using (var zip = ZipFile.OpenRead(ipa.Path))
                {
                    var entries = zip.Entries.ToList();
                    var plist = entries.FirstOrDefault(x => infoRegex.IsMatch(x.FullName));
                    if (plist != null)
                    {
                        string appDir = plist.FullName.Substring(0, plist.FullName.Length - "Info.plist".Length);
                        var info = Plist.Parse(ReadEntry(plist));
                        var e = pickIcon(entries, appDir, info);
                        if (e != null) bmp = IconDecoder.Decode(ReadEntry(e));
                    }
                }
            }
            catch { bmp = null; }
            if (saveIcon(c, g.id, bmp)) changed = true; else iconFile(c, g).Delete();
            var g2 = g.copy(hasIcon: bmp != null);
            if (g2.hasIcon != g.hasIcon) changed = true;
            fixedList.Add(g2);
        }
        bool diff = fixedList.Count != games.Count;
        for (int i = 0; !diff && i < games.Count; i++) if (!ReferenceEquals(fixedList[i], games[i])) diff = true;
        if (diff) save(c, fixedList);
        Prefs.setInt(c, "iconRev", ICON_REV);
        return changed;
    }

    /// <summary>Copies the IPA into app storage and reads its name and icon. Run off the UI thread.</summary>
    public static Game import(Context c, Uri uri, string fallbackName)
    {
        string id = Java.Util.UUID.RandomUUID().ToString();
        var ipa = new JFile(dir(c), id + ".ipa");
        var input = c.ContentResolver.OpenInputStream(uri);
        if (input == null) throw new InvalidOperationException("Cannot open file");
        using (input)
        using (var o = File.Create(ipa.Path))
        {
            input.CopyTo(o);
        }
        try
        {
            using (var zip = ZipFile.OpenRead(ipa.Path))
            {
                var entries = zip.Entries.ToList();
                var plistEntry = entries.FirstOrDefault(x => infoRegex.IsMatch(x.FullName));
                if (plistEntry == null) throw new InvalidOperationException("This is not a valid IPA file");
                string appDir = plistEntry.FullName.Substring(0, plistEntry.FullName.Length - "Info.plist".Length);
                var info = Plist.Parse(ReadEntry(plistEntry));
                object nv = info.TryGetValue("CFBundleDisplayName", out var dn) ? dn
                    : (info.TryGetValue("CFBundleName", out var bn) ? bn : null);
                string name = nv as string;
                if (string.IsNullOrWhiteSpace(name)) name = fallbackName;

                var iconEntry = pickIcon(entries, appDir, info);
                var bmp = iconEntry != null ? IconDecoder.Decode(ReadEntry(iconEntry)) : null;
                bool hasIcon = saveIcon(c, id, bmp);
                string bundleId = info.TryGetValue("CFBundleIdentifier", out var bi) ? ((bi as string) ?? "").Trim() : "";
                var game = new Game(id, name, hasIcon, bundleId);
                var l = list(c);
                l.Add(game);
                save(c, l);
                return game;
            }
        }
        catch
        {
            ipa.Delete();
            throw;
        }
    }

    // ---- PascalCase / camelCase aliases so callers can use either style
    public static List<Game> List(Context c) => list(c);
    public static Game Find(Context c, string id) => find(c, id);
    public static void Remove(Context c, Game g) => remove(c, g);
    public static JFile IpaFile(Context c, Game g) => ipaFile(c, g);
    public static JFile IconFile(Context c, Game g) => iconFile(c, g);
    public static JFile ExtractExecutable(Context c, Game g) => extractExecutable(c, g);
    public static bool? OrientationOf(Context c, Game g) => orientationOf(c, g);
    public static Bitmap SplashOf(Context c, Game g) => splashOf(c, g);
    public static string BundleId(Context c, Game g) => bundleId(c, g);
    public static bool RepairIcons(Context c) => repairIcons(c);
    public static Game Import(Context c, Uri uri, string fallbackName) => import(c, uri, fallbackName);
}
