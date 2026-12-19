// AstralHLE core (C#): NSString/NSData/UIImage/CGContext helpers shared by the ObjC runtime.
// Port of app/src/main/cpp/objc_util.cpp.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace AstralHLE;

public partial class Core
{
    // File-local helpers of objc_util.cpp.
    private static class ObjcUtilLocal
    {
        // The guest sees one home folder. Its .app part is read-only and lives in the
        // imported game, the rest (Documents, Library, tmp) is the game's sandbox, so
        // the files it writes survive from one run to the next.
        public const string kGuestHome = "/var/mobile/Applications/AstralHLE";

        // Removes a folder and everything under it. Only the app's own tmp folder is
        // passed here, so a symlink is never followed (lstat).
        public static void remove_tree(string path)
        {
            FileAttributes attrs;
            try { attrs = File.GetAttributes(path); } catch { return; }
            bool isLink = (attrs & FileAttributes.ReparsePoint) != 0;
            bool isDir = (attrs & FileAttributes.Directory) != 0;
            if (isLink || !isDir)
            {
                // remove a symlink, do not follow it
                try { File.Delete(path); } catch { }
                return;
            }
            try
            {
                foreach (string child in Directory.GetFileSystemEntries(path))
                {
                    FileAttributes ca;
                    try { ca = File.GetAttributes(child); } catch { continue; }
                    bool cLink = (ca & FileAttributes.ReparsePoint) != 0;
                    bool cDir = (ca & FileAttributes.Directory) != 0;
                    if (cDir && !cLink) remove_tree(child);
                    else { try { File.Delete(child); } catch { } }
                }
                Directory.Delete(path, false);
            }
            catch { }
        }

        // Apple CgBI PNG decoder (Xcode-optimized iOS PNGs: raw-deflate IDATs,
        // BGRA premultiplied pixels). Returns true and fills w/h/rgba on success.
        public static bool cbi_png_decode(byte[] file, out uint w, out uint h, out byte[] rgba)
        {
            w = 0; h = 0; rgba = null;
            Func<int, uint> be32 = (int o) =>
                o + 4 <= file.Length
                    ? (uint)((file[o] << 24) | (file[o + 1] << 16) | (file[o + 2] << 8) | file[o + 3])
                    : 0u;
            Func<int, string> type_at = (int o) =>
                o + 4 > file.Length ? "" : Encoding.Latin1.GetString(file, o, 4);
            if (file.Length < 12 || file[0] != 0x89 || file[1] != 'P' || file[2] != 'N' || file[3] != 'G' ||
                file[4] != '\r' || file[5] != '\n' || file[6] != 0x1a || file[7] != '\n')
                return false;
            int off = 8;
            bool is_cbi = false;
            uint pw = 0, ph = 0;
            var idat = new MemoryStream();
            while (off + 8 <= file.Length)
            {
                uint len = be32(off);
                string typ = type_at(off + 4);
                if (typ == "CgBI") is_cbi = true;
                else if (typ == "IHDR")
                {
                    pw = be32(off + 8);
                    ph = be32(off + 12);
                    if (off + 17 >= file.Length) return false;
                    if (file[off + 16] != 8 || file[off + 17] != 6) return false;  // 8-bit RGBA only
                }
                else if (typ == "IDAT")
                {
                    int avail = (int)Math.Min((long)len, (long)(file.Length - (off + 8)));
                    if (avail > 0) idat.Write(file, off + 8, avail);
                }
                else if (typ == "IEND") break;
                off += 12 + (int)len;
            }
            byte[] idatBytes = idat.ToArray();
            if (!is_cbi || pw == 0 || ph == 0 || idatBytes.Length == 0)
            {
                if (Environment.GetEnvironmentVariable("ASTRAL_PNGDBG") != null)
                    Console.Error.Write($"[png] gate fail cbi={(is_cbi ? 1 : 0)} pw={pw} ph={ph} idat={idatBytes.Length}\n");
                return false;
            }
            // raw stream = per-row filter byte + 4 bytes/px (CgBI keeps PNG row filtering)
            long raw_need = (long)pw * ph * 4 + ph;
            if (raw_need <= 0 || raw_need > int.MaxValue) return false;
            byte[] raw = new byte[(int)raw_need];
            int produced = 0;
            try
            {
                using (var ms = new MemoryStream(idatBytes))
                using (var ds = new DeflateStream(ms, CompressionMode.Decompress))
                {
                    int n;
                    while (produced < raw.Length && (n = ds.Read(raw, produced, raw.Length - produced)) > 0) produced += n;
                }
            }
            catch { }
            // CgBI streams lack the adler32 tail: expect the input to end with all output produced
            if (produced != raw.Length) return false;
            // unfilter
            int stride = (int)pw * 4;
            byte[] px = new byte[stride * (int)ph];
            int in_off = 0;
            for (int y = 0; y < (int)ph; y++)
            {
                if (in_off >= raw.Length) return false;
                byte ft = raw[in_off++];
                int rowOff = y * stride;
                int prevOff = (y - 1) * stride;
                if (in_off + stride > raw.Length) return false;
                Array.Copy(raw, in_off, px, rowOff, stride);
                in_off += stride;
                bool hasPrev = y > 0;
                for (int i = 0; i < stride; i++)
                {
                    byte a = i >= 4 ? px[rowOff + i - 4] : (byte)0;
                    byte b = hasPrev ? px[prevOff + i] : (byte)0;
                    byte c = (i >= 4 && hasPrev) ? px[prevOff + i - 4] : (byte)0;
                    switch (ft)
                    {
                        case 1: px[rowOff + i] = (byte)(px[rowOff + i] + a); break;
                        case 2: px[rowOff + i] = (byte)(px[rowOff + i] + b); break;
                        case 3: px[rowOff + i] = (byte)(px[rowOff + i] + (byte)((a + b) / 2)); break;
                        case 4:
                            {
                                int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                                px[rowOff + i] = (byte)(px[rowOff + i] + ((pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c)));
                                break;
                            }
                    }
                }
            }
            // BGRA premultiplied -> RGBA premultiplied. iOS keeps the pixels
            // premultiplied (kCGImageAlphaPremultipliedLast), and a game uploads these
            // bytes to GL and blends with glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA), so
            // the alpha must stay in the colour: un-premultiplying makes every soft edge
            // and glow too bright and flat.
            rgba = new byte[stride * (int)ph];
            for (int i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = px[i + 2]; rgba[i + 1] = px[i + 1]; rgba[i + 2] = px[i]; rgba[i + 3] = px[i + 3];
            }
            w = pw; h = ph;
            return true;
        }
    }

    public static string hex(uint v) { return $"0x{v:x8}"; }
    public static float f32b(uint b) { return BitConverter.UInt32BitsToSingle(b); }
    public static float fbits(uint b) { return BitConverter.UInt32BitsToSingle(b); }
    public static uint b32(float f) { return BitConverter.SingleToUInt32Bits(f); }

    // ---- NSString objects: isa at +0, payload C string pointer at +4
    public uint nsstring(string s)
    {
        uint obj = objc_new_object("NSString", 8);
        mem.write32(obj + 4, alloc_cstr(s));
        return obj;
    }
    public string nsstring_read(uint obj)
    {
        if (obj == 0) return "";
        uint p4 = mem.read32(obj + 4), p8 = mem.read32(obj + 8);
        // HLE-created NSString keeps its char* payload at +4; a compiler CF constant
        // string is {isa, flags(0x7c8), data(+8), length(+12)}. Flag bit 0x8 marks a
        // UTF-16 payload: a game constant can hold text that the 8-bit form cannot.
        if (p4 < 0x1000 && p8 >= 0x1000)
        {
            uint len = mem.read32(obj + 12);
            if ((p4 & 0x18) == 0x10)
            {
                // The C++ builds a byte string with the UTF-8 encoding of the UTF-16
                // code units; strings are byte strings (Latin1) in this port, so the
                // UTF-8 bytes become the characters of the string, exactly as in C++.
                var sb = new StringBuilder();
                for (uint i = 0; i < len; i++)
                {
                    uint u = mem.read16(p8 + i * 2);
                    if (u >= 0xd800 && u < 0xdc00 && i + 1 < len)
                    {
                        uint lo = mem.read16(p8 + (i + 1) * 2);
                        if (lo >= 0xdc00 && lo < 0xe000) { u = 0x10000 + ((u - 0xd800) << 10) + (lo - 0xdc00); i++; }
                    }
                    if (u < 0x80) sb.Append((char)u);
                    else if (u < 0x800) { sb.Append((char)(0xc0 | (u >> 6))); sb.Append((char)(0x80 | (u & 0x3f))); }
                    else if (u < 0x10000) { sb.Append((char)(0xe0 | (u >> 12))); sb.Append((char)(0x80 | ((u >> 6) & 0x3f))); sb.Append((char)(0x80 | (u & 0x3f))); }
                    else { sb.Append((char)(0xf0 | (u >> 18))); sb.Append((char)(0x80 | ((u >> 12) & 0x3f))); sb.Append((char)(0x80 | ((u >> 6) & 0x3f))); sb.Append((char)(0x80 | (u & 0x3f))); }
                }
                return sb.ToString();
            }
            if (len != 0) return mem.cstring(p8, (int)len + 1);
        }
        uint p = p4 >= 0x1000 ? p4 : p8;
        if (p == 0) return "";
        return mem.cstring(p, 8192);
    }
    public uint nsdata(byte[] bytes = null)
    {
        if (bytes == null) bytes = Array.Empty<byte>();
        uint obj = objc_new_object("NSData", 12);
        uint buf = guest_alloc((uint)Math.Max(bytes.Length, 1));
        if (bytes.Length > 0) mem.write_bytes(buf, bytes, bytes.Length);
        mem.write32(obj + 4, (uint)bytes.Length);
        mem.write32(obj + 8, buf);
        return obj;
    }

    public string host_path(string gpath, bool write = false)
    {
        if (string.IsNullOrEmpty(gpath)) return "";
        string p = gpath;
        int h = p.IndexOf(ObjcUtilLocal.kGuestHome, StringComparison.Ordinal);
        if (h >= 0)
        {
            p = p.Substring(h + ObjcUtilLocal.kGuestHome.Length);
            if (p.Length > 0 && p[0] == '/') p = p.Substring(1);
        }
        else if (p[0] == '/')
        {
            return "";              // an absolute path outside the app
        }
        if (p.Length == 0 || p.IndexOf("..", StringComparison.Ordinal) >= 0) return "";
        Func<string> in_sandbox = () => sandbox_dir.Length == 0 ? "" : sandbox_dir + "/" + p;
        string appdir = app_name + ".app";
        if (p.StartsWith(appdir + "/", StringComparison.Ordinal))
        {
            string rel = p.Substring(appdir.Length + 1);
            return bundle_dir.Length == 0 ? "" : bundle_dir + "/" + rel;
        }
        string[] writable = { "Documents", "Library", "tmp" };
        foreach (string d in writable)
        {
            int n = d.Length;
            if (p.StartsWith(d, StringComparison.Ordinal) && (p.Length == n || p[n] == '/')) return in_sandbox();
        }
        // Anything else lives at the top of the app's home folder, which the game
        // may write (highscores.lua, settings.lua). A read asks the bundle first,
        // because that is where the shipped files are.
        if (write || bundle_dir.Length == 0) return in_sandbox();
        string in_bundle = bundle_dir + "/" + p;
        if (File.Exists(in_bundle)) return in_bundle;
        return in_sandbox();
    }

    // Creates the game's sandbox folders. The caller sets sandbox_dir to a host
    // folder it owns, for example Android/data/<package>/files/sandbox/<game>.
    // The layout is the one touchHLE gives an app: Documents, Library (Caches and
    // Preferences) and tmp under its home, with Documents/userdata for older games,
    // and tmp is empty at every start.
    public bool prepare_sandbox()
    {
        if (sandbox_dir.Length == 0) return false;
        ObjcUtilLocal.remove_tree(sandbox_dir + "/tmp");
        string[] sub = { "", "/Documents", "/Documents/userdata", "/Library", "/Library/Caches", "/Library/Preferences", "/tmp" };
        foreach (string d in sub)
        {
            try { Directory.CreateDirectory(sandbox_dir + d); } catch { }
        }
        if (Environment.GetEnvironmentVariable("ASTRAL_TRACE") != null) { @out("[fs] sandbox '"); @out(sandbox_dir); @out("'\n"); }
        return true;
    }

    public bool read_host_file(string path, out byte[] outBytes)
    {
        outBytes = null;
        // A directory is not a file. Reading one throws, so check the type first.
        try
        {
            if (!File.Exists(path)) return false;
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.Directory) != 0) return false;
            outBytes = File.ReadAllBytes(path);
            return true;
        }
        catch { return false; }
    }

    public uint read_file_as_nsdata(string gpath)
    {
        string hp = host_path(gpath);
        if (hp.Length == 0) hp = gpath;   // path may already be a host path
        bool ok = read_host_file(hp, out byte[] bytes);
        if (Environment.GetEnvironmentVariable("ASTRAL_XMLDBG") != null)
            Console.Error.Write($"XML read path='{gpath}' host='{hp}' ok={(ok ? 1 : 0)} size={(ok ? bytes.Length : 0)}\n");
        if (!ok) return 0;
        return nsdata(bytes);
    }

    // UIImage objects: isa+0, width+4, height+8, RGBA data+12
    public uint image_from_file(string gpath)
    {
        string hp = host_path(gpath);
        bool xmldbg = Environment.GetEnvironmentVariable("ASTRAL_XMLDBG") != null;
        bool pngdbg = Environment.GetEnvironmentVariable("ASTRAL_PNGDBG") != null;
        if (xmldbg) Console.Error.Write($"XML image gpath='{gpath}' host='{hp}'\n");
        if (pngdbg) { @out("[png] hp='"); @out(hp); @out("'\n"); }
        if (hp.Length == 0) hp = gpath;
        if (!read_host_file(hp, out byte[] bytes))
        {
            if (pngdbg)
            {
                @out("[png] read failed hp='"); @out(hp); @out("'\n");
                Console.Error.Write($"[png] MISSING '{hp}'\n");
            }
            return 0;
        }
        if (pngdbg) @out("[png] bytes=" + bytes.Length + "\n");
        uint w = 0, h = 0;
        byte[] px = null;
        bool have = ObjcUtilLocal.cbi_png_decode(bytes, out w, out h, out px);   // Xcode CgBI PNGs come first
        if (pngdbg) @out($"[png] cbi={(have ? 1 : 0)} {w}x{h}\n");
        if (!have)
        {
            px = Png.load(bytes, out int cw, out int ch);
            if (pngdbg) @out($"[png] stb={(px != null ? 1 : 0)} {cw}x{ch}\n");
            if (px == null)
            {
                if (pngdbg) Console.Error.Write($"[png] DECODE FAIL '{hp}' {bytes.Length} bytes: stb_image failed\n");
                return 0;
            }
            w = (uint)cw; h = (uint)ch;
            // A CGImage gives premultiplied pixels, and -CGImageGetAlphaInfo already
            // says kCGImageAlphaPremultipliedLast. The guest uploads this buffer to GL
            // with GL_ONE / GL_ONE_MINUS_SRC_ALPHA, so multiply the colour by alpha
            // here; straight pixels turn every shadow and glow into a bright flat wash.
            for (int i = 0; i + 3 < px.Length; i += 4)
            {
                uint a = px[i + 3];
                if (a < 255)
                {
                    px[i] = (byte)((px[i] * a + 127) / 255);
                    px[i + 1] = (byte)((px[i + 1] * a + 127) / 255);
                    px[i + 2] = (byte)((px[i + 2] * a + 127) / 255);
                }
            }
        }
        if (pngdbg) Console.Error.Write($"[png] f={frames_run} OK '{hp}' {w}x{h}\n");
        uint obj = objc_new_object("UIImage", 16);
        uint buf = guest_alloc(w * h * 4);
        mem.write_bytes(buf, px, (int)(w * h * 4));
        mem.write32(obj + 4, w);
        mem.write32(obj + 8, h);
        mem.write32(obj + 12, buf);
        return obj;
    }

    // CGContext objects: isa+0, data+4, width+8, height+12, bytesPerRow+16
    public uint cg_context(uint data, uint w, uint h, uint bpr)
    {
        uint obj = objc_new_object("CGContext", 20);
        if (data == 0) { data = guest_alloc(Math.Max(bpr * h, 4u)); mem.fill(data, 0, (int)(bpr * h)); }
        mem.write32(obj + 4, data);
        mem.write32(obj + 8, w);
        mem.write32(obj + 12, h);
        mem.write32(obj + 16, bpr);
        return obj;
    }

    // In-guest array used for NSArray / CFArray: isa+0, count+4, data ptr+8, capacity+12.
    // The capacity is stored so that appends grow the buffer instead of writing
    // past it and corrupting the guest heap.
    public uint nsarray(List<uint> items)
    {
        uint obj = objc_new_object("NSArray", 16);
        uint cap = Math.Max((uint)items.Count, 8u);
        uint buf = guest_alloc(cap * 4);
        mem.fill(buf, 0, (int)(cap * 4));
        for (int i = 0; i < items.Count; i++) mem.write32(buf + (uint)(i * 4), items[i]);
        mem.write32(obj + 4, (uint)items.Count);
        mem.write32(obj + 8, buf);
        mem.write32(obj + 12, cap);
        return obj;
    }
    public uint nsarray(uint[] items)
    {
        if (items == null) return nsarray(new List<uint>());
        return nsarray(new List<uint>(items));
    }

    // Appends one element to an in-guest array and grows the data buffer when it is
    // full, the way a real CFMutableArray does.
    public void nsarray_append(uint self, uint value)
    {
        uint n = mem.read32(self + 4), buf = mem.read32(self + 8), cap = mem.read32(self + 12);
        if (n >= cap)
        {
            uint ncap = cap < 8 ? 8u : cap * 2;
            uint nbuf = guest_alloc(ncap * 4);
            mem.fill(nbuf, 0, (int)(ncap * 4));
            for (uint i = 0; i < n; i++) mem.write32(nbuf + i * 4, mem.read32(buf + i * 4));
            mem.write32(self + 8, nbuf);
            mem.write32(self + 12, ncap);
            buf = nbuf;
        }
        mem.write32(buf + n * 4, value);
        mem.write32(self + 4, n + 1);
    }

    // ---- view geometry helpers (HLE-created views keep their frame in the object)
    public void set_rect(uint obj, float x, float y, float w, float h)
    {
        mem.write32(obj + 4, b32(x)); mem.write32(obj + 8, b32(y));
        mem.write32(obj + 12, b32(w)); mem.write32(obj + 16, b32(h));
    }
    public void get_rect(uint obj, float[] r)
    {
        r[0] = fbits(mem.read32(obj + 4)); r[1] = fbits(mem.read32(obj + 8));
        r[2] = fbits(mem.read32(obj + 12)); r[3] = fbits(mem.read32(obj + 16));
    }
    public void write_rect(uint dest, float x, float y, float w, float h)
    {
        if (dest == 0) return;
        mem.write32(dest, b32(x)); mem.write32(dest + 4, b32(y));
        mem.write32(dest + 8, b32(w)); mem.write32(dest + 12, b32(h));
    }

    public bool read_bundle_file(string path, out byte[] outBytes)
    {
        string hp = host_path(path);
        try
        {
            if (hp.Length == 0 || !File.Exists(hp)) { outBytes = null; return false; }
            outBytes = File.ReadAllBytes(hp);
            return true;
        }
        catch { outBytes = null; return false; }
    }
}
