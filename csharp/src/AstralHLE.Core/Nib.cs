// AstralHLE core (C#): minimal NSKeyedArchiver nib loader for iPhone OS 2.x.
// Port of app/src/main/cpp/nib.cpp.
//
// The nib is a binary plist whose $objects array holds keyed-archived UIKit
// objects. This loader creates the views, sets their frames, images, text and
// colours, adds the subviews, and applies the outlet connections by ivar name.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AstralHLE;

public partial class Core
{
    private sealed class NibPV
    {
        public const int Null = 0, Bool = 1, Int = 2, Real = 3, Str = 4, Data = 5, UID = 6, Array = 7, Dict = 8;
        public int kind = Null;
        public bool b = false;
        public long i = 0;
        public double r = 0;
        public string s = "";
        public byte[] data = new byte[0];
        public uint uid = 0;
        public List<NibPV> arr = new List<NibPV>();
        public List<KeyValuePair<string, NibPV>> dict = new List<KeyValuePair<string, NibPV>>();
        public NibPV get(string k)
        {
            for (int n = 0; n < dict.Count; n++) if (dict[n].Key == k) return dict[n].Value;
            return null;
        }
    }

    private sealed class NibBPlist
    {
        private readonly byte[] f;
        public byte offsz = 0, refsz = 0;
        public ulong nobj = 0, top = 0, offtab = 0;
        public ulong[] offs = new ulong[0];

        public NibBPlist(byte[] bytes) { f = bytes; }

        public ulong rd(ulong o, int n)
        {
            ulong v = 0;
            for (int i = 0; i < n; i++) v = (v << 8) | ((o + (ulong)i < (ulong)f.Length) ? f[o + (ulong)i] : (byte)0);
            return v;
        }
        // o is the offset of the marker byte; the length nibble is in that byte.
        public bool read_len(ulong o, out ulong len, out int hdr)
        {
            len = 0; hdr = 0;
            if (o >= (ulong)f.Length) return false;
            byte m = f[o];
            if ((m & 0xf) == 0xf)
            {          // low nibble 0xF: an int object holds the length
                if (o + 1 >= (ulong)f.Length) return false;
                int n = 1 << (f[o + 1] & 0xf);
                len = rd(o + 2, n);
                hdr = 2 + n;
            }
            else
            {
                len = (ulong)(m & 0xf);
                hdr = 1;
            }
            return true;
        }
        public bool obj(ulong idx, NibPV outv, int depth)
        {
            if (depth > 32 || idx >= nobj || idx >= (ulong)offs.Length) return false;
            ulong o = offs[idx];
            if (o >= (ulong)f.Length) return false;
            byte m = f[o], hi = (byte)(m >> 4), lo = (byte)(m & 0xf);
            switch (hi)
            {
                case 0x0:
                    outv.kind = NibPV.Bool;
                    outv.b = (m == 0x09);
                    return true;
                case 0x1:
                    {
                        int n = 1 << lo;
                        outv.kind = NibPV.Int;
                        outv.i = (long)rd(o + 1, n);
                        return true;
                    }
                case 0x2:
                    {
                        int n = 1 << lo;
                        if (n == 4)
                        {
                            uint b = (uint)rd(o + 1, 4);
                            outv.r = BitConverter.UInt32BitsToSingle(b);
                        }
                        else
                        {
                            ulong b = rd(o + 1, 8);
                            outv.r = BitConverter.UInt64BitsToDouble(b);
                        }
                        outv.kind = NibPV.Real;
                        return true;
                    }
                case 0x3:
                    {
                        ulong b = rd(o + 1, 8);
                        outv.r = BitConverter.UInt64BitsToDouble(b);
                        outv.kind = NibPV.Real;
                        return true;
                    }
                case 0x4:
                    {
                        if (!read_len(o, out ulong len, out int hdr)) return false;
                        outv.kind = NibPV.Data;
                        ulong start = o + (ulong)hdr;
                        if (start + len > (ulong)f.Length) return false;
                        outv.data = new byte[(int)len];
                        Array.Copy(f, (int)start, outv.data, 0, (int)len);
                        return true;
                    }
                case 0x5:
                    {
                        if (!read_len(o, out ulong len, out int hdr)) return false;
                        ulong start = o + (ulong)hdr;
                        if (start + len > (ulong)f.Length) return false;
                        outv.kind = NibPV.Str;
                        outv.s = Encoding.Latin1.GetString(f, (int)start, (int)len);
                        return true;
                    }
                case 0x6:
                    {
                        if (!read_len(o, out ulong len, out int hdr)) return false;
                        ulong start = o + (ulong)hdr;
                        outv.kind = NibPV.Str;
                        var sb = new List<byte>();
                        for (ulong k = 0; k < len; k++)
                        {
                            if (start + k * 2 + 1 >= (ulong)f.Length) break;
                            int ch = (f[start + k * 2] << 8) | f[start + k * 2 + 1];
                            if (ch < 0x80) sb.Add((byte)ch);
                            else if (ch < 0x800)
                            {
                                sb.Add((byte)(0xC0 | (ch >> 6)));
                                sb.Add((byte)(0x80 | (ch & 0x3F)));
                            }
                            else
                            {
                                sb.Add((byte)(0xE0 | (ch >> 12)));
                                sb.Add((byte)(0x80 | ((ch >> 6) & 0x3F)));
                                sb.Add((byte)(0x80 | (ch & 0x3F)));
                            }
                        }
                        outv.s = Encoding.Latin1.GetString(sb.ToArray());
                        return true;
                    }
                case 0x8:
                    outv.kind = NibPV.UID;
                    outv.uid = (uint)rd(o + 1, lo + 1);
                    return true;
                case 0xA:
                    {
                        if (!read_len(o, out ulong count, out int hdr)) return false;
                        outv.kind = NibPV.Array;
                        ulong p = o + (ulong)hdr;
                        for (ulong k = 0; k < count; k++)
                        {
                            ulong r = rd(p, refsz); p += refsz;
                            NibPV e = new NibPV();
                            if (!obj(r, e, depth + 1)) return false;
                            outv.arr.Add(e);
                        }
                        return true;
                    }
                case 0xD:
                    {
                        if (!read_len(o, out ulong count, out int hdr)) return false;
                        outv.kind = NibPV.Dict;
                        ulong p = o + (ulong)hdr;
                        var keys = new List<ulong>();
                        for (ulong k = 0; k < count; k++) { keys.Add(rd(p, refsz)); p += refsz; }
                        for (ulong k = 0; k < count; k++)
                        {
                            ulong vr = rd(p, refsz); p += refsz;
                            NibPV key = new NibPV(), val = new NibPV();
                            if (!obj(keys[(int)k], key, depth + 1)) return false;
                            if (!obj(vr, val, depth + 1)) return false;
                            outv.dict.Add(new KeyValuePair<string, NibPV>(key.s, val));
                        }
                        return true;
                    }
                default:
                    return false;
            }
        }
        public bool parse(NibPV root)
        {
            if (f.Length < 40 || Encoding.Latin1.GetString(f, 0, 8) != "bplist00") return false;
            int t = f.Length - 32;
            offsz = f[t + 6];
            refsz = f[t + 7];
            nobj = rd((ulong)(t + 8), 8);
            top = rd((ulong)(t + 16), 8);
            offtab = rd((ulong)(t + 24), 8);
            if (offsz == 0 || refsz == 0 || nobj == 0 || nobj > 200000) return false;
            if (offtab + nobj * offsz > (ulong)f.Length) return false;
            offs = new ulong[(int)nobj];
            for (ulong i = 0; i < nobj; i++) offs[(int)i] = rd(offtab + i * offsz, offsz);
            return obj(top, root, 0);
        }
    }

    private static class NibLocal
    {
        // sscanf(str, "{{%f, %f}, {%f, %f}}", ...) and sscanf(str, "{%f, %f}", ...):
        // reads the numbers out of a string such as "{{0, 0}, {320, 460}}".
        public static int scan_floats(string s, float[] vals)
        {
            int n = 0, i = 0;
            if (s == null) return 0;
            while (i < s.Length && n < vals.Length)
            {
                char ch = s[i];
                bool start = (ch >= '0' && ch <= '9') || ch == '-' || ch == '+' || ch == '.';
                if (!start) { i++; continue; }
                int j = i + 1;
                while (j < s.Length)
                {
                    char c2 = s[j];
                    if ((c2 >= '0' && c2 <= '9') || c2 == '.' || c2 == 'e' || c2 == 'E' ||
                        ((c2 == '-' || c2 == '+') && (s[j - 1] == 'e' || s[j - 1] == 'E'))) j++;
                    else break;
                }
                string tok = s.Substring(i, j - i);
                if (float.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out float f)) vals[n++] = f;
                i = j;
            }
            return n;
        }

        public static void add_subview(Core c, uint parent, uint child)
        {
            if (parent == 0 || child == 0) return;
            if (!c.view_subviews.TryGetValue(parent, out var v)) { v = new List<uint>(); c.view_subviews[parent] = v; }
            if (!v.Contains(child)) v.Add(child);
            c.view_superview[child] = parent;
        }

        // Reads one string value from an XML or a binary (bplist00) plist file.
        public static bool read_plist_string_impl(string path, string key, out string outVal)
        {
            outVal = "";
            byte[] bytes;
            try
            {
                if (!File.Exists(path)) return false;
                bytes = File.ReadAllBytes(path);
            }
            catch { return false; }
            if (bytes.Length > 8 && Encoding.Latin1.GetString(bytes, 0, 8) == "bplist00")
            {
                NibBPlist bp = new NibBPlist(bytes);
                NibPV root = new NibPV();
                if (!bp.parse(root) || root.kind != NibPV.Dict) return false;
                NibPV v = root.get(key);
                if (v == null || v.kind != NibPV.Str) return false;
                outVal = v.s;
                return true;
            }
            string text = Encoding.Latin1.GetString(bytes);
            int k = text.IndexOf("<key>" + key + "</key>", StringComparison.Ordinal);
            if (k < 0) return false;
            int s = text.IndexOf("<string>", k, StringComparison.Ordinal);
            if (s < 0) return false;
            s += 8;
            int e = text.IndexOf("</string>", s, StringComparison.Ordinal);
            if (e < 0) return false;
            outVal = text.Substring(s, e - s);
            return true;
        }
    }

    public static bool read_plist_string(string path, string key, out string outVal)
    {
        return NibLocal.read_plist_string_impl(path, key, out outVal);
    }

    // A nib sits in the bundle root or in a language folder (English.lproj and the
    // like). Newer builds move every nib into one of those folders.
    public bool nib_path(string name, out string outPath)
    {
        outPath = "";
        string dir = bundle_dir.Length == 0 ? game_dir : bundle_dir;
        if (dir.Length == 0) return false;
        string plain = dir + "/" + name + ".nib";
        if (File.Exists(plain)) { outPath = plain; return true; }
        foreach (string lang in new[] { "English", "en", "Base" })
        {
            string p = dir + "/" + lang + ".lproj/" + name + ".nib";
            if (File.Exists(p)) { outPath = p; return true; }
        }
        try
        {
            if (Directory.Exists(dir))
            {
                string found = "";
                foreach (string n in Directory.GetDirectories(dir))
                {
                    string baseName = Path.GetFileName(n);
                    if (baseName.Length < 6 || !baseName.EndsWith(".lproj", StringComparison.Ordinal)) continue;
                    string p = dir + "/" + baseName + "/" + name + ".nib";
                    if (File.Exists(p)) { found = p; break; }
                }
                if (found.Length != 0) { outPath = found; return true; }
            }
        }
        catch { }
        return false;
    }

    public bool load_nib(string path, uint owner, out uint out_view, string owner_class = "", uint[] out_window = null)
    {
        out_view = 0;
        if (out_window != null) out_window[0] = 0;
        byte[] bytes;
        try
        {
            if (!File.Exists(path)) { log.Append("\n[nib] cannot open " + path); return false; }
            bytes = File.ReadAllBytes(path);
        }
        catch
        {
            log.Append("\n[nib] cannot open " + path);
            return false;
        }
        NibBPlist bp = new NibBPlist(bytes);
        NibPV root = new NibPV();
        if (!bp.parse(root)) { log.Append("\n[nib] bplist parse failed"); return false; }
        if (root.kind != NibPV.Dict) { log.Append("\n[nib] root is not a dict"); return false; }
        NibPV objs = root.get("$objects");
        NibPV top = root.get("$top");
        if (objs == null || objs.kind != NibPV.Array || top == null || top.kind != NibPV.Dict)
        {
            log.Append("\n[nib] missing $objects/$top");
            return false;
        }
        List<NibPV> O = objs.arr;

        string class_name(uint idx)
        {
            if (idx >= (uint)O.Count || O[(int)idx].kind != NibPV.Dict) return "";
            NibPV cl = O[(int)idx].get("$class");
            if (cl == null || cl.kind != NibPV.UID || cl.uid >= (uint)O.Count) return "";
            NibPV cn = O[(int)cl.uid].get("$classname");
            return (cn != null && cn.kind == NibPV.Str) ? cn.s : "";
        }
        string str(NibPV v)
        {
            if (v == null) return "";
            if (v.kind == NibPV.Str) return v.s;
            if (v.kind == NibPV.UID && v.uid < (uint)O.Count && O[(int)v.uid].kind == NibPV.Str) return O[(int)v.uid].s;
            return "";
        }
        double num(NibPV v, double def = 0)
        {
            if (v == null) return def;
            if (v.kind == NibPV.Real) return v.r;
            if (v.kind == NibPV.Int) return (double)v.i;
            return def;
        }
        int uid_of(NibPV v)
        {
            return (v != null && v.kind == NibPV.UID) ? (int)v.uid : -1;
        }
        List<NibPV> array_of(NibPV v)
        {
            if (v == null || v.kind != NibPV.UID || v.uid >= (uint)O.Count) return null;
            NibPV ns = O[(int)v.uid].get("NS.objects");
            return (ns != null && ns.kind == NibPV.Array) ? ns.arr : null;
        }

        uint[] inst = new uint[O.Count];
        uint make(uint idx)
        {
            if (idx >= (uint)O.Count) return 0;
            if (inst[idx] != 0) return inst[idx];
            if (O[(int)idx].kind != NibPV.Dict) return 0;
            string cls = class_name(idx);
            if (cls.Length == 0) return 0;

            if (cls == "UIProxyObject")
            {
                string id = str(O[(int)idx].get("UIProxiedObjectIdentifier"));
                inst[idx] = (id == "IBFilesOwner") ? owner : 0;
                return inst[idx];
            }
            if (cls == "UIClassSwapper")
            {
                cls = str(O[(int)idx].get("UIClassName"));
                if (cls.Length == 0) return 0;
            }
            // A rounded rect button is a plain UIButton: same view, same title, so the
            // button methods and the drawing of a button must apply to it too.
            if (cls == "UIRoundedRectButton") cls = "UIButton";
            if (cls == "UIImageNibPlaceholder")
            {
                uint img = load_image(str(O[(int)idx].get("UIResourceName")));
                inst[idx] = img;
                return img;
            }
            if (cls == "UIFont")
            {
                uint f = objc_new_object("UIFont", 8);
                mem.write32(f + 4, b32((float)num(O[(int)idx].get("UIFontPointSize"), 17)));
                inst[idx] = f;
                return f;
            }
            if (cls == "UIDeviceRGBColor" || cls == "UICGColor" || cls == "UIColor")
            {
                uint col = objc_new_object("UIColor", 20);
                mem.write32(col + 4, b32((float)num(O[(int)idx].get("UIRed"))));
                mem.write32(col + 8, b32((float)num(O[(int)idx].get("UIGreen"))));
                mem.write32(col + 12, b32((float)num(O[(int)idx].get("UIBlue"))));
                mem.write32(col + 16, b32((float)num(O[(int)idx].get("UIAlpha"), 1)));
                inst[idx] = col;
                return col;
            }
            if (cls == "NSArray" || cls == "NSObject" || cls == "UIRuntimeOutletConnection" ||
                cls == "UIRuntimeConnection" || cls == "UIViewTemplate")
                return 0;

            // The main nib holds the delegate itself. Give back the object the caller
            // already made, so the window/view/viewController outlets land on it.
            if (owner != 0 && owner_class.Length != 0 && cls == owner_class) { inst[idx] = owner; return owner; }
            uint obj = objc_new_object(cls);
            inst[idx] = obj;
            // UIKit unarchives a nib object with -initWithCoder:. Programs put their own
            // set-up there (sounds, settings, textures), so run it when the class has one.
            if (owner == 0 || obj != owner)
            {
                if (objc_classes.TryGetValue(cls, out ObjcClass cc) && cc.guest_methods.ContainsKey("initWithCoder:"))
                    objc_call(obj, "initWithCoder:", 0);
            }
            float bx = 0, by = 0, bw = 0, bh = 0, cx = 0, cy = 0;
            NibPV b = O[(int)idx].get("UIBounds");
            if (b != null)
            {
                float[] vals = new float[4];
                if (NibLocal.scan_floats(str(b), vals) >= 4) { bx = vals[0]; by = vals[1]; bw = vals[2]; bh = vals[3]; }
            }
            NibPV ce = O[(int)idx].get("UICenter");
            if (ce != null)
            {
                float[] vals = new float[2];
                if (NibLocal.scan_floats(str(ce), vals) >= 2) { cx = vals[0]; cy = vals[1]; }
            }
            set_rect(obj, cx - bw / 2, cy - bh / 2, bw, bh);
            mem.write32(obj + 20, b32(1.0f));
            NibPV im = O[(int)idx].get("UIImage");
            if (im != null) { uint i = make((uint)uid_of(im)); if (i != 0) mem.write32(obj + 28, i); }
            NibPV tx = O[(int)idx].get("UIText");
            if (tx != null) mem.write32(obj + 28, nsstring(str(tx)));
            NibPV tc = O[(int)idx].get("UITextColor");
            if (tc != null) { uint col = make((uint)uid_of(tc)); if (col != 0) mem.write32(obj + 32, col); }
            NibPV fo = O[(int)idx].get("UIFont");
            if (fo != null) { uint f = make((uint)uid_of(fo)); if (f != 0) mem.write32(obj + 36, f); }
            NibPV bg = O[(int)idx].get("UIBackgroundColor");
            if (bg != null) { uint col = make((uint)uid_of(bg)); if (col != 0) mem.write32(obj + 28, col); }
            NibPV hd = O[(int)idx].get("UIHidden");
            if (hd != null) mem.write32(obj + 24, (hd.kind == NibPV.Bool && hd.b) ? 1u : 0u);
            // A button keeps its title per state in a dictionary. Take the normal
            // state (key 0), which is what the picture shows until the game changes it.
            if (cls == "UIButton")
            {
                NibPV st = O[(int)idx].get("UIButtonStatefulContent");
                if (Environment.GetEnvironmentVariable("ASTRAL_TRACE") != null) Console.Error.Write($"[nib] button obj {idx} state={(st != null ? st.kind : -1)}\n");
                if (st != null && st.kind == NibPV.UID && st.uid < (uint)O.Count)
                {
                    NibPV sd = O[(int)st.uid];
                    // NS.keys and NS.objects can be an inline array or a reference to one.
                    List<NibPV> as_arr(NibPV v)
                    {
                        if (v == null) return null;
                        if (v.kind == NibPV.Array) return v.arr;
                        return array_of(v);
                    }
                    List<NibPV> keys = as_arr(sd.get("NS.keys"));
                    List<NibPV> vals = as_arr(sd.get("NS.objects"));
                    int pick = -1;
                    if (keys != null && vals != null && keys.Count == vals.Count)
                    {
                        for (int k = 0; k < keys.Count; k++)
                        {
                            int ku = uid_of(keys[k]);
                            if (ku >= 0 && ku < O.Count && O[ku].kind == NibPV.Int && O[ku].i == 0) { pick = k; break; }
                        }
                    }
                    if (pick < 0 && vals != null && vals.Count > 0) pick = 0;
                    if (vals != null && pick >= 0 && pick < vals.Count)
                    {
                        int ci = uid_of(vals[pick]);
                        if (ci >= 0 && ci < O.Count)
                        {
                            NibPV content = O[ci];
                            NibPV t = content.get("UITitle");
                            if (t != null)
                            {
                                string title = str(t);
                                if (title.Length != 0)
                                {
                                    mem.write32(obj + 40, nsstring(title));
                                    if (Environment.GetEnvironmentVariable("ASTRAL_TRACE") != null) Console.Error.Write($"[nib] button {obj:x8} title '{title}'\n");
                                }
                            }
                        }
                    }
                }
            }
            List<NibPV> subs = array_of(O[(int)idx].get("UISubviews"));
            if (subs != null)
                foreach (NibPV e in subs) { uint sv = make((uint)uid_of(e)); if (sv != 0) NibLocal.add_subview(this, obj, sv); }
            return obj;
        }

        // Outlet connections: source (File's Owner) -> destination, by ivar name.
        List<NibPV> conns = array_of(top.get("UINibConnectionsKey"));
        if (conns != null)
        {
            foreach (NibPV e in conns)
            {
                if (e.kind != NibPV.UID || e.uid >= (uint)O.Count) continue;
                NibPV conn = O[(int)e.uid];
                // A button action: a tap on the source runs the named method of the target.
                if (class_name(e.uid) == "UIRuntimeEventConnection")
                {
                    uint btn = make((uint)uid_of(conn.get("UISource")));
                    uint tgt = make((uint)uid_of(conn.get("UIDestination")));
                    string sel = str(conn.get("UILabel"));
                    if (Environment.GetEnvironmentVariable("ASTRAL_TRACE") != null) Console.Error.Write($"[nib] action {sel} on {btn:x8} -> {tgt:x8}\n");
                    if (btn != 0 && tgt != 0 && sel.Length != 0)
                    {
                        if (!control_targets.TryGetValue(btn, out var ctl)) { ctl = new List<ControlTarget>(); control_targets[btn] = ctl; }
                        ctl.Add(new ControlTarget { target = tgt, sel = sel });
                    }
                    continue;
                }
                uint src = make((uint)uid_of(conn.get("UISource")));
                uint dst = make((uint)uid_of(conn.get("UIDestination")));
                string label = str(conn.get("UILabel"));
                if (src == 0 || dst == 0 || label.Length == 0) continue;
                if (label == "view") objc_obj_payload[src] = dst;
                string scls = objc_class_name_at(mem.read32(src));
                if (scls.Length == 0)
                {
                    if (objc_obj_class.TryGetValue(src, out string oc)) scls = oc;
                }
                uint off = objc_ivar_offset(scls, label);
                if (Environment.GetEnvironmentVariable("ASTRAL_TRACE") != null) Console.Error.Write($"[nib] outlet {scls}.{label} off={off} dst={dst:x8}\n");
                if (off != 0) mem.write32(src + off, dst);
            }
        }

        // After the outlets are set, UIKit sends -awakeFromNib to every nib object.
        for (int i = 0; i < inst.Length; i++)
        {
            uint o = inst[i];
            if (o == 0) continue;
            string cls = objc_class_name_at(mem.read32(o));
            if (cls.Length == 0) { if (objc_obj_class.TryGetValue(o, out string oc)) cls = oc; }
            if (cls.Length == 0) continue;
            if (objc_classes.TryGetValue(cls, out ObjcClass cc) && cc.guest_methods.ContainsKey("awakeFromNib"))
                objc_call(o, "awakeFromNib");
        }

        uint view = 0;
        List<NibPV> tl = array_of(top.get("UINibTopLevelObjectsKey"));
        if (tl != null)
        {
            foreach (NibPV e in tl)
            {
                uint o = make((uint)uid_of(e));
                if (o == 0) continue;
                string cls = objc_class_name_at(mem.read32(o));
                if (cls.Length == 0)
                {
                    if (objc_obj_class.TryGetValue(o, out string oc)) cls = oc;
                }
                if (view == 0 && (cls == "UIView" || cls == "UIWindow" || cls == "UIImageView" || cls == "UILabel")) view = o;
                if (out_window != null && out_window[0] == 0 && cls == "UIWindow") out_window[0] = o;
            }
        }
        out_view = view;
        if (view == 0) log.Append("\n[nib] no top-level view (objects=" + O.Count + ")");
        return view != 0;
    }
}
