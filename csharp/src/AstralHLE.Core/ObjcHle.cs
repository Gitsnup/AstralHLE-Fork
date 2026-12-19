// AstralHLE core (C#): HLE registrations for Foundation, UIKit, GLES, OpenAL and AudioToolbox.
// Port of app/src/main/cpp/objc_hle.cpp.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace AstralHLE;

public partial class Core
{
    public void install_objc_hle()
    {
        install_gl_hle();
        install_uikit_hle();
        var F = new Fwd(this);

        // ---- objc runtime entry points
        foreach (string n in new[] { "_objc_msgSend", "_objc_msgSend_stret", "_objc_msgSendSuper", "_objc_msgSendSuper2",
                                     "_objc_msgSendSuper_stret", "_objc_msgSend_fpret" })
            F[n] = (Core c) => { c.ret(0); };   // dispatched in Core::dispatch_trap, this is a fallback

        F["_objc_copyStruct"] = (Core c) =>
        {
            uint dst = c.arg(0), src = c.arg(1), n = c.arg(2);
            byte[] t = new byte[(int)(n != 0 ? n : 1)];
            c.mem.read_bytes(src, t, t.Length);
            c.mem.write_bytes(dst, t, t.Length);
            c.ret(dst);
        };
        // Keep this in step with the handler in uikit_methods.cpp: a property setter
        // that drops its value leaves the getter nil for the rest of the game.
        F["_objc_setProperty"] = (Core c) => { c.mem.write32(c.arg(0) + c.arg(2), c.arg(3)); c.ret(0); };
        F["_objc_retain"] = (Core c) => { c.ret(c.arg(0)); };
        F["_objc_retainAutoreleasedReturnValue"] = (Core c) => { c.ret(c.arg(0)); };
        F["_objc_retainAutoreleaseReturnValue"] = (Core c) => { c.ret(c.arg(0)); };
        F["_objc_autorelease"] = (Core c) => { c.ret(c.arg(0)); };
        F["_objc_autoreleaseReturnValue"] = (Core c) => { c.ret(c.arg(0)); };
        F["_objc_release"] = (Core c) => { c.ret(0); };
        F["_objc_getClass"] = (Core c) => { c.ret(c.objc_class_addr(c.mem.cstring(c.arg(0), 128))); };
        F["_objc_lookUpClass"] = F["_objc_getClass"];
        F["_objc_msgLookup"] = F["_objc_getClass"];
        F["_object_getClass"] = (Core c) => { c.ret(c.mem.read32(c.arg(0))); };
        F["_class_getSuperclass"] = (Core c) =>
        {
            string name = c.objc_class_name_at(c.arg(0));
            ObjcClass oc = null;
            if (name.Length != 0) c.objc_classes.TryGetValue(name, out oc);
            if (oc != null && oc.super_addr != 0) { c.ret(oc.super_addr); return; }
            if (name.Length != 0) c.ret(c.objc_class_addr("NSObject"));
        };
        F["_NSClassFromString"] = (Core c) =>
        {
            uint ns = c.arg(0);
            string name = ns != 0 ? c.mem.cstring(c.mem.read32(ns + 4), 200) : "";
            c.ret(name.Length == 0 ? 0 : c.objc_class_addr(name));
        };
        F["_class_getName"] = (Core c) => { c.ret(c.alloc_cstr(c.objc_class_name_at(c.arg(0)))); };

        // ---- NSString
        F["NSString|stringWithUTF8String:"] = (Core c) => { c.ret(c.nsstring(c.mem.cstring(c.oarg(0), 4096))); };
        F["NSString|stringWithCString:"] = F["NSString|stringWithUTF8String:"];
        F["NSString|stringWithString:"] = (Core c) => { c.ret(c.nsstring(c.nsstring_read(c.oarg(0)))); };
        // An NSRange comes back in r0:r1. NSNotFound is not zero: a caller that
        // tests the location treats zero as "found at the start".
        F["NSString|rangeOfString:"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]), q = c.nsstring_read(c.oarg(0));
            int p = q.Length == 0 ? 0 : s.IndexOf(q, StringComparison.Ordinal);
            uint loc = 0, len = 0;
            if (q.Length == 0) { loc = 0; len = 0; }
            else if (p < 0) { loc = 0x7fffffffu; len = 0; }
            else { loc = (uint)p; len = (uint)q.Length; }
            // The compiler returns NSRange through a hidden buffer, so the two words
            // must go there; a caller that reads r0/r1 only sees stale registers.
            if (c.objc_stret_dest != 0)
            {
                c.mem.write32(c.objc_stret_dest, loc);
                c.mem.write32(c.objc_stret_dest + 4, len);
                c.cpu.r[0] = c.objc_stret_dest;
            }
            else
            {
                c.cpu.r[0] = loc;
                c.cpu.r[1] = len;
            }
        };
        F["NSString|rangeOfString:options:"] = F["NSString|rangeOfString:"];
        F["NSCharacterSet|characterSetWithCharactersInString:"] = (Core c) =>
        {
            c.ret(c.nsstring(c.nsstring_read(c.oarg(0))));
        };
        F["NSString|rangeOfCharacterFromSet:"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]), set = c.nsstring_read(c.oarg(0));
            uint loc = 0x7fffffffu, len = 0;
            for (int i = 0; i < s.Length; i++)
                if (set.IndexOf(s[i]) >= 0) { loc = (uint)i; len = 1; break; }
            if (c.objc_stret_dest != 0)
            {
                c.mem.write32(c.objc_stret_dest, loc);
                c.mem.write32(c.objc_stret_dest + 4, len);
                c.cpu.r[0] = c.objc_stret_dest;
            }
            else { c.cpu.r[0] = loc; c.cpu.r[1] = len; }
        };
        F["NSString|stringWithFormat:"] = (Core c) =>
        {
            string f = c.nsstring_read(c.oarg(0));
            // A compiler constant string keeps its bytes at +8, an HLE one at +4.
            uint fo = c.oarg(0), f4 = fo != 0 ? c.mem.read32(fo + 4) : 0, f8 = fo != 0 ? c.mem.read32(fo + 8) : 0;
            uint fp = (f4 < 0x1000 && f8 >= 0x1000) ? f8 : f4;
            string s = fp != 0 ? c.format_c(fp, c.objc_arg_base + 1, 0, false) : "";
            if (Environment.GetEnvironmentVariable("ASTRAL_SELDBG") != null)
                Console.Error.Write($"stringWithFormat '{f}' -> '{s}' (base={c.objc_arg_base})\n");
            c.ret(c.nsstring(s));
        };
        F["NSString|init"] = (Core c) => { c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr("")); c.ret(c.cpu.r[0]); };
        F["NSString|initWithString:"] = (Core c) => { c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(c.nsstring_read(c.oarg(0)))); c.ret(c.cpu.r[0]); };
        F["NSString|initWithUTF8String:"] = (Core c) => { c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(c.mem.cstring(c.oarg(0), 4096))); c.ret(c.cpu.r[0]); };
        F["NSString|initWithCString:"] = F["NSString|initWithUTF8String:"];
        F["NSString|initWithFormat:"] = (Core c) =>
        {
            uint fmt = c.oarg(0);
            uint f4 = fmt != 0 ? c.mem.read32(fmt + 4) : 0, f8 = fmt != 0 ? c.mem.read32(fmt + 8) : 0;
            uint fp = (f4 < 0x1000 && f8 >= 0x1000) ? f8 : f4;
            c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(fp != 0 ? c.format_c(fp, c.objc_arg_base + 1, 0, false) : ""));
            c.ret(c.cpu.r[0]);
        };
        F["NSString|initWithBytesNoCopy:length:encoding:freeWhenDone:"] = (Core c) =>
        {
            uint bytes = c.oarg(0), len = c.oarg(1);
            string s = c.mem.cstring(bytes, len != 0 ? (int)len : 4096);
            c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(s));
            c.ret(c.cpu.r[0]);
        };
        F["NSString|initWithData:encoding:"] = (Core c) =>
        {
            uint data = c.oarg(0);
            uint len = c.mem.read32(data + 4), p = c.mem.read32(data + 8);
            c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(c.mem.cstring(p, len != 0 ? (int)len : 4096)));
            c.ret(c.cpu.r[0]);
        };
        F["NSString|UTF8String"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };  // A string to bytes: UTF-8 and ASCII give the same bytes for the names and
        // paths the games encode. The result is an NSData with the same layout as
        // nsdata(): length at +4, buffer at +8.
        F["NSString|dataUsingEncoding:"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]);
            if (Environment.GetEnvironmentVariable("ASTRAL_XMLDBG") != null)
                Console.Error.Write($"XML dataUsingEncoding: self=0x{c.cpu.r[0]:x8} w={c.mem.read32(c.cpu.r[0]):x8} {c.mem.read32(c.cpu.r[0] + 4):x8} {c.mem.read32(c.cpu.r[0] + 8):x8} {c.mem.read32(c.cpu.r[0] + 12):x8} str='{s}' caller={c.symbol_near(c.cpu.r[14] & ~1u)}\n");
            c.ret(c.nsdata(Encoding.Latin1.GetBytes(s)));
        };
        F["NSString|dataUsingEncoding:allowLossyConversion:"] = F["NSString|dataUsingEncoding:"];
        // Paths: a game splits one into parts to build a file name, then joins them
        // again. The parts of "/a/b" are ("/", "a", "b").
        F["NSString|pathComponents"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]);
            var v = new List<uint>();
            int i = 0;
            if (s.Length > 0 && s[0] == '/') v.Add(c.nsstring("/"));
            while (i < s.Length)
            {
                while (i < s.Length && s[i] == '/') i++;
                int st = i;
                while (i < s.Length && s[i] != '/') i++;
                if (i > st) v.Add(c.nsstring(s.Substring(st, i - st)));
            }
            c.ret(c.nsarray(v));
        };
        F["NSString|pathWithComponents:"] = (Core c) =>
        {
            uint a = c.oarg(0);
            uint n = a != 0 ? c.mem.read32(a + 4) : 0, d = a != 0 ? c.mem.read32(a + 8) : 0;
            string out_s = "";
            for (uint i = 0; i < n; i++)
            {
                string s = c.nsstring_read(d != 0 ? c.mem.read32(d + i * 4) : 0);
                if (s.Length == 0) continue;
                if (out_s.Length != 0 && out_s[out_s.Length - 1] != '/') out_s += "/";
                out_s += s[0] == '/' ? s.Substring(1) : s;
            }
            if (out_s.Length == 0) out_s = "/";
            c.ret(c.nsstring(out_s));
        };
        F["NSString|cString"] = F["NSString|UTF8String"];
        // The bytes of a string in a named encoding. The games ask for UTF-8 (4)
        // or ASCII (1); the bytes are the same for the names and paths they use.
        F["NSString|cStringUsingEncoding:"] = (Core c) => { c.ret(c.alloc_cstr(c.nsstring_read(c.cpu.r[0]))); };
        // CGAffineTransform is six floats and comes back through a hidden pointer
        // in r0, so the first real argument sits in r1.
        F["_CGAffineTransformMakeRotation"] = (Core c) =>
        {
            uint d = c.arg(0);
            float a = fbits(c.arg(1));
            float sn = MathF.Sin(a), cs = MathF.Cos(a);
            uint[] v = { b32(cs), b32(sn), b32(-sn), b32(cs), 0, 0 };
            for (int i = 0; i < 6; i++) c.mem.write32(d + (uint)i * 4, v[i]);
            c.ret(d);
        };
        F["_CGAffineTransformMakeTranslation"] = (Core c) =>
        {
            uint d = c.arg(0);
            uint[] v = { b32(1), 0, 0, b32(1), c.arg(1), c.arg(2) };
            for (int i = 0; i < 6; i++) c.mem.write32(d + (uint)i * 4, v[i]);
            c.ret(d);
        };
        F["_CGAffineTransformMakeScale"] = (Core c) =>
        {
            uint d = c.arg(0);
            uint[] v = { c.arg(1), 0, 0, c.arg(2), 0, 0 };
            for (int i = 0; i < 6; i++) c.mem.write32(d + (uint)i * 4, v[i]);
            c.ret(d);
        };
        F["_CGAffineTransformConcat"] = (Core c) =>
        {
            uint d = c.arg(0), a = c.arg(1), b = c.arg(2);
            float[] t1 = new float[6], t2 = new float[6];
            for (int i = 0; i < 6; i++) { t1[i] = fbits(c.mem.read32(a + (uint)i * 4)); t2[i] = fbits(c.mem.read32(b + (uint)i * 4)); }
            float[] r = { t1[0] * t2[0] + t1[1] * t2[2], t1[0] * t2[1] + t1[1] * t2[3],
                          t1[2] * t2[0] + t1[3] * t2[2], t1[2] * t2[1] + t1[3] * t2[3],
                          t1[4] * t2[0] + t1[5] * t2[2] + t2[4], t1[4] * t2[1] + t1[5] * t2[3] + t2[5] };
            for (int i = 0; i < 6; i++) c.mem.write32(d + (uint)i * 4, b32(r[i]));
            c.ret(d);
        };
        // Reads the top-level string entries of an XML plist into an NSDictionary.
        // Cut the Rope 1.6 opens its Info.plist this way for CFBundleVersion, which
        // the About screen prints; a missing value read "ver. (null)". Numbers,
        // dates, arrays and nested dictionaries are skipped.
        F["NSDictionary|dictionaryWithContentsOfFile:"] = (Core c) =>
        {
            string gp = c.nsstring_read(c.oarg(0));
            uint obj = c.objc_new_object("NSDictionary", 8);
            string hp = c.host_path(gp);
            if (hp.Length == 0) hp = gp;
            if (Environment.GetEnvironmentVariable("ASTRAL_XMLDBG") != null)
                c.log.Append("\n[plist] dictionaryWithContentsOfFile: '" + gp + "' -> '" + hp + "'");
            if (!File.Exists(hp)) { c.ret(obj); return; }
            string t = Encoding.Latin1.GetString(File.ReadAllBytes(hp));
            int pos = t.IndexOf("<dict>", StringComparison.Ordinal);
            if (pos < 0) { c.ret(obj); return; }   // a binary plist stays empty
            pos += 6;
            int ws(int p) { while (p < t.Length && char.IsWhiteSpace(t[p])) p++; return p; }
            bool at(int p, string lit) { return p >= 0 && p + lit.Length <= t.Length && string.CompareOrdinal(t, p, lit, 0, lit.Length) == 0; }
            while (true)
            {
                pos = ws(pos);
                if (pos >= t.Length || at(pos, "</dict>")) break;
                if (!at(pos, "<key>")) break;
                int ke = t.IndexOf("</key>", pos + 5, StringComparison.Ordinal);
                if (ke < 0) break;
                string key = t.Substring(pos + 5, ke - pos - 5);
                pos = ws(ke + 6);
                if (at(pos, "<string>"))
                {
                    int ve = t.IndexOf("</string>", pos + 8, StringComparison.Ordinal);
                    if (ve < 0) break;
                    ObjcHleLocal.dict_add(c, obj, c.nsstring(key), c.nsstring(t.Substring(pos + 8, ve - pos - 8)));
                    pos = ve + 9;
                    continue;
                }
                if (pos >= t.Length || t[pos] != '<') break;
                int ge = t.IndexOf('>', pos);
                if (ge < 0) break;
                string tag = t.Substring(pos + 1, ge - pos - 1);
                if (tag.Length > 0 && tag[tag.Length - 1] == '/') { pos = ge + 1; continue; }   // <true/>, <array/>
                int name_end = tag.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
                string name = tag.Substring(0, name_end < 0 ? tag.Length : name_end);
                int depth = 1;
                int p = ge + 1;
                while (p < t.Length && depth > 0)
                {
                    int o = t.IndexOf('<', p);
                    if (o < 0) { p = t.Length; break; }
                    if (at(o, "<!--")) { int e = t.IndexOf("-->", o, StringComparison.Ordinal); p = e < 0 ? t.Length : e + 3; continue; }
                    int g = t.IndexOf('>', o);
                    if (g < 0) { p = t.Length; break; }
                    string tg = t.Substring(o + 1, g - o - 1);
                    if (tg == name) depth++;
                    else if (tg == "/" + name) depth--;
                    p = g + 1;
                }
                pos = p;
            }
            if (Environment.GetEnvironmentVariable("ASTRAL_XMLDBG") != null) c.log.Append(" entries=" + ObjcHleLocal.dict_count(c, obj));
            c.ret(obj);
        };
        F["NSString|lossyCString"] = F["NSString|UTF8String"];
        F["NSString|length"] = (Core c) => { c.ret((uint)c.nsstring_read(c.cpu.r[0]).Length); };
        F["NSString|intValue"] = (Core c) => { c.ret((uint)ObjcHleLocal.atoi(c.nsstring_read(c.cpu.r[0]))); };
        F["NSString|floatValue"] = (Core c) => { float f = (float)ObjcHleLocal.atof(c.nsstring_read(c.cpu.r[0])); c.ret(b32(f)); };
        F["NSString|doubleValue"] = (Core c) =>
        {
            double dd = ObjcHleLocal.atof(c.nsstring_read(c.cpu.r[0]));
            c.ret64((ulong)BitConverter.DoubleToUInt64Bits(dd));
        };
        F["NSString|isEqualToString:"] = (Core c) => { c.ret(c.nsstring_read(c.cpu.r[0]) == c.nsstring_read(c.oarg(0)) ? 1u : 0u); };
        F["NSString|isEqual:"] = (Core c) => { c.ret(c.nsstring_read(c.cpu.r[0]) == c.nsstring_read(c.oarg(0)) ? 1u : 0u); };
        F["NSString|hasPrefix:"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]), p = c.nsstring_read(c.oarg(0));
            c.ret(s.Length >= p.Length && string.CompareOrdinal(s, 0, p, 0, p.Length) == 0 ? 1u : 0u);
        };
        F["NSString|hasSuffix:"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]), p = c.nsstring_read(c.oarg(0));
            c.ret(s.Length >= p.Length && string.CompareOrdinal(s, s.Length - p.Length, p, 0, p.Length) == 0 ? 1u : 0u);
        };
        F["NSString|compare:"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]), o = c.nsstring_read(c.oarg(0));
            int cmp = string.CompareOrdinal(s, o);
            c.ret((uint)(cmp < 0 ? -1 : cmp > 0 ? 1 : 0));
        };
        F["NSString|caseInsensitiveCompare:"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]).ToLowerInvariant(), o = c.nsstring_read(c.oarg(0)).ToLowerInvariant();
            int cmp = string.CompareOrdinal(s, o);
            c.ret((uint)(cmp < 0 ? -1 : cmp > 0 ? 1 : 0));
        };
        F["NSString|substringFromIndex:"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]); uint i = c.oarg(0);
            c.ret(c.nsstring(i < (uint)s.Length ? s.Substring((int)i) : ""));
        };
        F["NSString|substringToIndex:"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]); uint i = c.oarg(0);
            c.ret(c.nsstring(i <= (uint)s.Length ? s.Substring(0, (int)i) : s));
        };
        F["NSString|substringWithRange:"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]);
            uint loc = c.oarg(0), len = c.oarg(1);
            if (loc > (uint)s.Length) { c.ret(c.nsstring("")); return; }
            uint n = Math.Min(len, (uint)s.Length - loc);
            c.ret(c.nsstring(s.Substring((int)loc, (int)n)));
        };
        F["NSString|stringByAppendingPathComponent:"] = (Core c) =>
        {
            uint self = c.cpu.r[0];
            string a = c.nsstring_read(self), b = c.nsstring_read(c.oarg(0));
            if (a.Length != 0 && a[a.Length - 1] != '/') a += "/";
            c.ret(c.nsstring(a + b));
        };
        F["NSString|stringByDeletingLastPathComponent"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]);
            int p = s.LastIndexOf('/');
            c.ret(c.nsstring(p < 0 ? "." : p == 0 ? "/" : s.Substring(0, p)));
        };
        F["NSString|lastPathComponent"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]);
            int p = s.LastIndexOf('/');
            c.ret(c.nsstring(p < 0 ? s : s.Substring(p + 1)));
        };
        // A loader splits "level.xml" into a base name and an extension, then asks
        // the bundle for the pair. A nil answer here made it read the bundle folder
        // itself, so the level data never arrived and the loader never finished.
        F["NSString|pathExtension"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]);
            int slash = s.LastIndexOf('/');
            int dot = s.LastIndexOf('.');
            if (dot < 0 || (slash >= 0 && dot < slash)) { c.ret(c.nsstring("")); return; }
            c.ret(c.nsstring(s.Substring(dot + 1)));
        };
        F["NSString|stringByDeletingPathExtension"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]);
            int slash = s.LastIndexOf('/');
            int dot = s.LastIndexOf('.');
            if (dot >= 0 && (slash < 0 || dot > slash)) s = s.Substring(0, dot);
            c.ret(c.nsstring(s));
        };
        F["NSString|getCharacters:"] = (Core c) =>   // UTF-16 text into a caller buffer
        {
            string s = c.nsstring_read(c.cpu.r[0]);
            uint p = c.oarg(0);
            for (int i = 0; i < s.Length; i++)
            {
                ushort u = (ushort)(byte)s[i];
                c.mem.write8(p + (uint)i * 2, (byte)u);
                c.mem.write8(p + (uint)i * 2 + 1, (byte)(u >> 8));
            }
        };
        F["NSString|stringByAppendingPathExtension:"] = (Core c) =>
        {
            string a = c.nsstring_read(c.cpu.r[0]), b = c.nsstring_read(c.oarg(0));
            c.ret(c.nsstring(a + "." + b));
        };
        F["NSString|stringByAppendingString:"] = (Core c) => { c.ret(c.nsstring(c.nsstring_read(c.cpu.r[0]) + c.nsstring_read(c.oarg(0)))); };
        F["NSString|compare:options:"] = (Core c) =>
        {
            string a = c.nsstring_read(c.cpu.r[0]), b = c.nsstring_read(c.oarg(0));
            int cmp = string.CompareOrdinal(a, b);
            c.ret((uint)(cmp < 0 ? -1 : cmp > 0 ? 1 : 0));
        };
        F["NSString|stringByReplacingOccurrencesOfString:withString:"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]), f = c.nsstring_read(c.oarg(0)), t = c.nsstring_read(c.oarg(1));
            if (f.Length == 0) { c.ret(c.cpu.r[0]); return; }
            int p = 0;
            while ((p = s.IndexOf(f, p, StringComparison.Ordinal)) >= 0)
            {
                s = s.Substring(0, p) + t + s.Substring(p + f.Length);
                p += t.Length;
            }
            c.ret(c.nsstring(s));
        };
        F["NSString|componentsSeparatedByString:"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]), sep = c.nsstring_read(c.oarg(0));
            var parts = new List<uint>();
            if (sep.Length == 0) { parts.Add(c.nsstring(s)); }
            else
            {
                int p = 0, q;
                while ((q = s.IndexOf(sep, p, StringComparison.Ordinal)) >= 0)
                {
                    parts.Add(c.nsstring(s.Substring(p, q - p)));
                    p = q + sep.Length;
                }
                parts.Add(c.nsstring(s.Substring(p)));
            }
            c.ret(c.nsarray(parts));
        };
        F["NSString|lengthOfBytesUsingEncoding:"] = (Core c) => { c.ret((uint)c.nsstring_read(c.cpu.r[0]).Length); };
        F["NSString|stringWithCString:encoding:"] = (Core c) => { c.ret(c.nsstring(c.mem.cstring(c.oarg(0), 1 << 20))); };
        F["NSMutableString|stringWithCapacity:"] = (Core c) => { c.ret(c.nsstring("")); };
        // A mutable string keeps its text behind the pointer at +4, so appending can
        // swap in a longer buffer and every holder of the object sees the new text.
        F["NSString|appendString:"] = (Core c) =>
        {
            uint self = c.cpu.r[0];
            if (c.mem.read32(self + 4) < 0x1000) return;   // a constant string is read-only
            c.mem.write32(self + 4, c.alloc_cstr(c.nsstring_read(self) + c.nsstring_read(c.oarg(0))));
        };
        F["NSMutableString|appendString:"] = F["NSString|appendString:"];
        F["NSString|stringByAppendingFormat:"] = (Core c) => { c.ret(c.nsstring(c.nsstring_read(c.cpu.r[0]))); };
        // A number prints as its value; the games here only show counters with it.
        F["NSNumber|stringValue"] = (Core c) =>
        {
            uint o = c.cpu.r[0];
            int v = (int)c.mem.read32(o + 4);
            c.ret(c.nsstring(v.ToString(CultureInfo.InvariantCulture)));
        };
        F["NSArray|arrayByAddingObject:"] = (Core c) =>
        {
            uint a = c.cpu.r[0], n = c.mem.read32(a + 4), d = c.mem.read32(a + 8);
            var v = new List<uint>();
            for (uint i = 0; i < n && d != 0; i++) v.Add(c.mem.read32(d + i * 4));
            v.Add(c.oarg(0));
            c.ret(c.nsarray(v));
        };
        F["NSMutableData|data"] = (Core c) => { c.ret(c.nsdata()); };
        // Fast enumeration: the loop asks for a batch of objects, then for none.
        HleFn fast_enum = (Core c) =>
        {
            uint self = c.cpu.r[0], state = c.oarg(0);
            uint n = c.mem.read32(self + 4), d = c.mem.read32(self + 8);
            uint pos = state != 0 ? c.mem.read32(state) : n;
            if (state == 0 || d == 0 || pos >= n) { c.ret(0); return; }
            c.mem.write32(state, n);              // the next call finds it done
            c.mem.write32(state + 4, d + pos * 4);
            c.mem.write32(state + 8, state + 20); // mutations pointer
            c.mem.write32(state + 20, 1);
            c.ret(n - pos);
        };
        F["NSArray|countByEnumeratingWithState:objects:count:"] = fast_enum;
        F["NSMutableArray|countByEnumeratingWithState:objects:count:"] = fast_enum;
        F["NSSet|countByEnumeratingWithState:objects:count:"] = fast_enum;
        F["NSMutableSet|countByEnumeratingWithState:objects:count:"] = fast_enum;
        F["NSMutableDictionary|countByEnumeratingWithState:objects:count:"] = (Core c) => { c.ret(0); };
        F["NSDictionary|countByEnumeratingWithState:objects:count:"] = (Core c) => { c.ret(0); };
        F["NSLocale|currentLocale"] = (Core c) => { c.ret(c.objc_new_object("NSLocale", 8)); };
        F["NSLocale|localeIdentifier"] = (Core c) => { c.ret(c.nsstring("en_US")); };
        F["NSLocale|preferredLanguages"] = (Core c) => { c.ret(c.nsarray(new uint[] { c.nsstring("en") })); };
        // NSProcessInfo answers the few facts a game reads at boot. The uptime grows
        // with the emulated frames, so a game that waits on it makes progress.
        F["NSProcessInfo|processInfo"] = (Core c) => { c.ret(c.objc_new_object("NSProcessInfo", 8)); };
        F["NSProcessInfo|processName"] = (Core c) => { c.ret(c.nsstring(c.app_name)); };
        F["NSProcessInfo|systemUptime"] = (Core c) => { c.ret(b32((float)c.frames_run / 60.0f)); };
        F["NSProcessInfo|processorCount"] = (Core c) => { c.ret(1); };
        F["NSProcessInfo|operatingSystemVersionString"] = (Core c) => { c.ret(c.nsstring("iPhone OS 3.2")); };
        F["NSString|uppercaseString"] = (Core c) =>
        {
            string s = c.nsstring_read(c.cpu.r[0]).ToUpperInvariant();
            c.ret(c.nsstring(s));
        };
        F["NSTimeZone|localTimeZone"] = (Core c) => { c.ret(c.objc_new_object("NSTimeZone", 8)); };
        F["NSTimeZone|systemTimeZone"] = F["NSTimeZone|localTimeZone"];
        F["NSTimeZone|secondsFromGMT"] = (Core c) => { c.ret(0); };
        F["NSTimeZone|name"] = (Core c) => { c.ret(c.nsstring("GMT")); };
        F["NSFileManager|removeItemAtPath:error:"] = (Core c) =>
        {
            string p = c.host_path(c.nsstring_read(c.oarg(0)));
            c.ret(p.Length == 0 ? 0 : (uint)(ObjcHleLocal.remove(p) == 0 ? 1 : 0));
        };
        F["NSThread|isCancelled"] = (Core c) => { c.ret(0); };

        // ---- NSData
        F["NSData|dataWithContentsOfFile:"] = (Core c) => { c.ret(c.read_file_as_nsdata(c.nsstring_read(c.oarg(0)))); };
        F["NSData|dataWithContentsOfFile:options:error:"] = F["NSData|dataWithContentsOfFile:"];
        F["NSMutableData|dataWithContentsOfFile:"] = F["NSData|dataWithContentsOfFile:"];
        F["NSMutableData|dataWithContentsOfFile:options:error:"] = F["NSData|dataWithContentsOfFile:"];
        F["NSString|stringWithContentsOfFile:encoding:error:"] = (Core c) =>
        {
            string p = c.host_path(c.nsstring_read(c.oarg(0)));
            if (!File.Exists(p)) { c.ret(0); return; }
            string s = Encoding.Latin1.GetString(File.ReadAllBytes(p));
            c.ret(c.nsstring(s));
        };
        F["NSData|dataWithBytes:length:"] = (Core c) =>
        {
            uint p = c.oarg(0), n = c.oarg(1);
            byte[] bytes = new byte[(int)n];
            if (n != 0) c.mem.read_bytes(p, bytes, (int)n);
            c.ret(c.nsdata(bytes));
        };
        F["NSData|bytes"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 8)); };
        F["NSData|length"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
        F["NSData|data"] = (Core c) => { c.ret(c.cpu.r[0]); };
        F["NSData|init"] = (Core c) => { c.ret(c.cpu.r[0]); };

        // ---- NSBundle
        F["NSBundle|mainBundle"] = (Core c) =>
        {
            uint obj = c.objc_new_object("NSBundle", 8);
            c.mem.write32(obj + 4, c.alloc_cstr("/var/mobile/Applications/AstralHLE/" + c.app_name + ".app"));
            c.ret(obj);
        };
        F["NSBundle|bundlePath"] = (Core c) =>
        {
            c.ret(c.nsstring("/var/mobile/Applications/AstralHLE/" + c.app_name + ".app"));
        };
        F["NSBundle|resourcePath"] = F["NSBundle|bundlePath"];
        F["NSBundle|pathForResource:ofType:"] = (Core c) =>
        {
            string name = c.nsstring_read(c.oarg(0)), type = c.nsstring_read(c.oarg(1));
            string path = "/var/mobile/Applications/AstralHLE/" + c.app_name + ".app/" + name;
            if (type.Length != 0) path += "." + type;
            c.ret(c.nsstring(path));
        };
        // The directory is part of the path: a pack lives in its own folder.
        F["NSBundle|pathForResource:ofType:inDirectory:"] = (Core c) =>
        {
            string name = c.nsstring_read(c.oarg(0)), type = c.nsstring_read(c.oarg(1)), dir = c.nsstring_read(c.oarg(2));
            string path = "/var/mobile/Applications/AstralHLE/" + c.app_name + ".app/";
            if (dir.Length != 0) path += dir + "/";
            path += name;
            if (type.Length != 0) path += "." + type;
            if (Environment.GetEnvironmentVariable("ASTRAL_XMLDBG") != null)
                Console.Error.Write($"XML bundle name='{name}' type='{type}' dir='{dir}' -> '{path}'\n");
            c.ret(c.nsstring(path));
        };
        // Info.plist values, read from the bundle the game was imported from. The
        // About screen prints "ver. %@" with CFBundleVersion: without it the text
        // read "ver. (null)".
        F["NSBundle|infoDictionary"] = (Core c) =>
        {
            uint d = c.objc_new_object("NSDictionary", 8);
            foreach (string k in new[] { "CFBundleVersion", "CFBundleShortVersionString", "CFBundleIdentifier",
                                         "CFBundleName", "CFBundleDisplayName", "CFBundleExecutable",
                                         "CFBundleDevelopmentRegion" })
            {
                if (ObjcHleLocal.info_value(c, k, out string v))
                    ObjcHleLocal.dict_add(c, d, c.nsstring(k), c.nsstring(v));
            }
            c.ret(d);
        };
        F["NSBundle|objectForInfoDictionaryKey:"] = (Core c) =>
        {
            string key = c.nsstring_read(c.oarg(0));
            string v = "";
            bool ok = ObjcHleLocal.info_value(c, key, out v);
            if (!ok && key == "CFBundleShortVersionString")
                ObjcHleLocal.info_value(c, "CFBundleVersion", out v);   // older plists have only this one
            c.ret(v.Length == 0 ? 0 : c.nsstring(v));
        };
        // -loadNibNamed:owner: builds the nib next to the executable and connects its outlets.
        F["NSBundle|loadNibNamed:owner:"] = (Core c) =>
        {
            string name = c.nsstring_read(c.oarg(0));
            uint owner = c.oarg(1);
            if (name.Length > 4 && name.Substring(name.Length - 4) == ".nib") name = name.Substring(0, name.Length - 4);
            uint view = 0;
            string path = "";
            if (name.Length != 0) c.nib_path(name, out path);
            if (Environment.GetEnvironmentVariable("ASTRAL_TRACE") != null) Console.Error.Write($"[nib] loadNibNamed '{name}' -> '{path}'\n");
            bool ok = path.Length != 0 && c.load_nib(path, owner, out view);
            c.ret(ok ? 1u : 0u);
        };
        F["NSBundle|loadNibNamed:owner:options:"] = F["NSBundle|loadNibNamed:owner:"];
        F["NSBundle|bundleIdentifier"] = (Core c) => { c.ret(c.nsstring("com.astralhle." + c.app_name)); };

        install_objc_hle_ui(F);
        install_objc_hle_data(F);
        install_objc_hle_audio(F);
        install_objc_hle_runtime(F);
    }

    // File-local helpers of objc_hle.cpp.
    private static class ObjcHleLocal
    {
        public static void dict_add(Core c, uint d, uint k, uint v)
        {
            if (!c.objc_dicts.TryGetValue(d, out var lst)) { lst = new List<PairU>(); c.objc_dicts[d] = lst; }
            lst.Add(new PairU(k, v));
        }
        public static int dict_count(Core c, uint d)
        {
            return c.objc_dicts.TryGetValue(d, out var lst) ? lst.Count : 0;
        }
        // C atoi: optional white space and sign, then digits; 0 when none.
        public static int atoi(string s)
        {
            int i = 0;
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            int sign = 1;
            if (i < s.Length && (s[i] == '+' || s[i] == '-')) { if (s[i] == '-') sign = -1; i++; }
            int r = 0; bool any = false;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9')
            {
                any = true;
                r = unchecked(r * 10 + (s[i] - '0'));
                i++;
            }
            if (!any) return 0;
            return sign < 0 ? unchecked(-r) : r;
        }
        // C atof: the longest leading decimal floating point number; 0 when none.
        public static double atof(string s)
        {
            int i = 0;
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            int st = i;
            if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
            int digits = 0;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; digits++; }
            if (i < s.Length && s[i] == '.') { i++; while (i < s.Length && s[i] >= '0' && s[i] <= '9') { i++; digits++; } }
            if (digits == 0) return 0;
            if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
            {
                int j = i + 1;
                if (j < s.Length && (s[j] == '+' || s[j] == '-')) j++;
                int ed = 0;
                while (j < s.Length && s[j] >= '0' && s[j] <= '9') { j++; ed++; }
                if (ed > 0) i = j;
            }
            if (double.TryParse(s.Substring(st, i - st), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)) return v;
            return 0;
        }
        // C remove(): 0 on success, -1 when the path does not exist or cannot be removed.
        public static int remove(string p)
        {
            try
            {
                if (Directory.Exists(p)) { Directory.Delete(p, false); return 0; }
                if (File.Exists(p)) { File.Delete(p); return 0; }
                return -1;
            }
            catch
            {
                return -1;
            }
        }
        public static bool info_value(Core c, string key, out string val)
        {
            val = "";
            string dir = c.bundle_dir.Length == 0 ? c.game_dir : c.bundle_dir;
            if (key.Length == 0 || dir.Length == 0) return false;
            return Core.read_plist_string(dir + "/Info.plist", key, out val);
        }
    }
}
