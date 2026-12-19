// AstralHLE core (C#): UIKit / CoreGraphics HLE for the iPhone OS 2.x view layer.
// Port of app/src/main/cpp/uikit.cpp.
//
// Views are plain guest objects: frame at +4, alpha at +20, flags at +24 and a
// color/image pointer at +28 (see core.h).
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using StbTrueTypeSharp;

namespace AstralHLE;

public partial class Core
{
    private static unsafe class UikitLocal
    {
        // ---- tiny 3x5 font for the score labels (digits and letters)
        public static readonly byte[][] FONT3X5 = new byte[][]
        {
            new byte[] {7,5,5,5,7}, new byte[] {2,6,2,2,7}, new byte[] {6,1,2,4,7}, new byte[] {6,1,2,1,6}, new byte[] {5,5,7,1,1},
            new byte[] {7,4,6,1,6}, new byte[] {3,4,6,5,2}, new byte[] {7,1,2,2,2}, new byte[] {2,5,2,5,2}, new byte[] {2,5,3,1,6},
            new byte[] {2,5,7,5,5}, new byte[] {6,5,6,5,6}, new byte[] {3,4,4,4,3}, new byte[] {6,5,5,5,6}, new byte[] {7,4,6,4,7},
            new byte[] {7,4,6,4,4}, new byte[] {3,4,5,5,3}, new byte[] {5,5,7,5,5}, new byte[] {7,2,2,2,7}, new byte[] {1,1,1,5,2},
            new byte[] {5,5,6,5,5}, new byte[] {4,4,4,4,7}, new byte[] {5,7,7,5,5}, new byte[] {5,7,7,5,5}, new byte[] {2,5,5,5,2},
            new byte[] {6,5,6,4,4}, new byte[] {2,5,5,6,3}, new byte[] {6,5,6,5,5}, new byte[] {3,4,2,1,6}, new byte[] {7,2,2,2,2},
            new byte[] {5,5,5,5,3}, new byte[] {5,5,5,5,2}, new byte[] {5,5,7,7,5}, new byte[] {5,5,2,5,5}, new byte[] {5,5,2,2,2},
            new byte[] {7,1,2,4,7},
        };

        public static readonly string[] kPaints = new string[]
        {
            "UIView", "UIWindow", "UIControl", "UIButton", "UISwitch",
            "UISlider", "UISegmentedControl", "UITableViewCell", "UIProgressView"
        };

        // ---- a real font for UIKit text
        // UIKit text looks like the system font, so the shapes come from a TrueType
        // file: the device font when there is one, or the file named by ASTRAL_FONT.
        // Without a file the small block font above still draws something.
        public sealed class Glyph
        {
            public int w = 0, h = 0, xoff = 0, yoff = 0, adv = 0;
            public byte[] px = Array.Empty<byte>();
        }

        public sealed class FontFace
        {
            public byte[] data = Array.Empty<byte>();
            public IntPtr ptr = IntPtr.Zero;          // unmanaged copy of the font file: stbtt keeps this pointer
            public StbTrueType.stbtt_fontinfo info = new StbTrueType.stbtt_fontinfo();
            public bool ok = false;
        }

        public static FontFace g_face = new FontFace();
        public static Dictionary<uint, Glyph> g_glyphs = new Dictionary<uint, Glyph>();
        public static bool g_tried = false;

        public static void load_face()
        {
            if (g_tried) return;
            g_tried = true;
            var paths = new List<string>();
            string envp = Environment.GetEnvironmentVariable("ASTRAL_FONT");
            if (!string.IsNullOrEmpty(envp)) paths.Add(envp);
            foreach (string p in new string[]
                     {
                         "/system/fonts/Roboto-Regular.ttf", "/system/fonts/RobotoCondensed-Regular.ttf",
                         "/system/fonts/DroidSans.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
                         "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf"
                     })
                paths.Add(p);
            foreach (string p in paths)
            {
                byte[] data;
                try
                {
                    if (!File.Exists(p)) continue;
                    data = File.ReadAllBytes(p);
                }
                catch { continue; }
                if (data.Length < 1000) continue;
                // stbtt_InitFont keeps a pointer into the file bytes, so the copy must
                // not move (a pinned managed array would work only while pinned).
                byte* memp = (byte*)NativeMemory.Alloc((nuint)data.Length);
                Marshal.Copy(data, 0, (IntPtr)memp, data.Length);
                int off = StbTrueType.stbtt_GetFontOffsetForIndex(memp, 0);
                var info = new StbTrueType.stbtt_fontinfo();
                if (off < 0 || StbTrueType.stbtt_InitFont(info, memp, off) == 0)
                {
                    NativeMemory.Free(memp);
                    continue;
                }
                g_face.data = data;
                g_face.ptr = (IntPtr)memp;
                g_face.info = info;
                g_face.ok = true;
                if (Environment.GetEnvironmentVariable("ASTRAL_TRACE") != null) Console.Error.Write($"[font] {p}\n");
                return;
            }
        }

        public static float face_scale(int px)
        {
            return StbTrueType.stbtt_ScaleForPixelHeight(g_face.info, (float)px);
        }

        // Glyph bitmaps are made once per pixel size and kept: a label redraws 60 times
        // a second and must not rasterise the same letter again.
        public static Glyph entry_at(int px, uint cp)
        {
            uint key = ((uint)px << 21) ^ cp;
            if (g_glyphs.TryGetValue(key, out Glyph g)) return g;
            g = new Glyph();
            if (!g_face.ok) { g.adv = px / 3; g_glyphs[key] = g; return g; }
            float sc = face_scale(px);
            int adv = 0, lsb = 0, w = 0, h = 0, xoff = 0, yoff = 0;
            StbTrueType.stbtt_GetCodepointHMetrics(g_face.info, (int)cp, &adv, &lsb);
            byte* bmp = StbTrueType.stbtt_GetCodepointBitmap(g_face.info, 0, sc, (int)cp, &w, &h, &xoff, &yoff);
            g.w = w; g.h = h; g.xoff = xoff; g.yoff = yoff;
            if (bmp != null && g.w > 0 && g.h > 0)
            {
                g.px = new byte[g.w * g.h];
                Marshal.Copy((IntPtr)bmp, g.px, 0, g.w * g.h);
            }
            if (bmp != null) StbTrueType.stbtt_FreeBitmap(bmp, null);
            g.adv = (int)(adv * sc + 0.5f);
            if (g.adv < 1) g.adv = px / 3;
            g_glyphs[key] = g;
            return g;
        }

        public static Glyph glyph_at(int px, uint cp)
        {
            Glyph g = entry_at(px, cp);
            return g.w > 0 ? g : null;
        }

        public static float text_width(int px, string s)
        {
            float wsum = 0;
            foreach (char ch0 in s)
            {
                uint ch = (uint)(ch0 & 0xff);
                Glyph g = glyph_at(px, ch);
                if (g != null) { wsum += (float)g.adv; continue; }
                // An empty glyph is still a step, so words keep their spacing.
                wsum += (float)entry_at(px, ch).adv;
            }
            return wsum;
        }

        public static string class_of(Core c, uint v)
        {
            if (v == 0) return "";
            string cls = c.objc_class_name_at(c.mem.read32(v));
            if (cls.Length == 0 && c.objc_obj_class.TryGetValue(v, out string n)) cls = n;
            return cls;
        }

        // The deepest visible view at a point, in window coordinates.
        // A view holds its frame in its parent's coordinates, so the walk down the tree
        // must carry the parent's origin. Without it a tap never reaches a subview that
        // sits away from 0,0, such as a button inside a dialog.
        public static uint hit_at(Core c, uint v, float x, float y, float ox, float oy)
        {
            if (v == 0 || c.mem.read32(v + 24) != 0 || fbits(c.mem.read32(v + 20)) <= 0.01f) return 0;
            float[] r = new float[4];
            c.get_rect(v, r);
            float vx = ox + r[0], vy = oy + r[1];
            if (x < vx || y < vy || x >= vx + r[2] || y >= vy + r[3]) return 0;
            if (c.view_subviews.TryGetValue(v, out var subs))
                for (int i = subs.Count - 1; i >= 0; i--)
                {
                    uint h = hit_at(c, subs[i], x, y, vx, vy);
                    if (h != 0) return h;
                }
            return v;
        }
    }

    // The 2-arg CGContext maker of uikit.cpp (the 5-arg one is in ObjcUtil.cs).
    public uint cg_context(uint w, uint h)
    {
        uint o = objc_new_object("CGContext", 20);
        uint buf = guest_alloc(w * h * 4);
        mem.fill(buf, 0, (int)(w * h * 4));
        mem.write32(o + 4, buf); mem.write32(o + 8, w);
        mem.write32(o + 12, h); mem.write32(o + 16, w * 4);
        return o;
    }

    public void blend(int x, int y, byte r, byte g, byte b, byte a)
    {
        if (x < 0 || y < 0 || x >= (int)ui_fb_w || y >= (int)ui_fb_h || a == 0) return;
        int d = (int)(((long)y * ui_fb_w + x) * 4);
        if (a == 255) { ui_fb[d] = r; ui_fb[d + 1] = g; ui_fb[d + 2] = b; ui_fb[d + 3] = 255; return; }
        int ia = 255 - a;
        ui_fb[d] = (byte)((r * a + ui_fb[d] * ia) / 255);
        ui_fb[d + 1] = (byte)((g * a + ui_fb[d + 1] * ia) / 255);
        ui_fb[d + 2] = (byte)((b * a + ui_fb[d + 2] * ia) / 255);
        ui_fb[d + 3] = 255;
    }

    public void fill_rect(float x, float y, float w, float h, byte r, byte g, byte b, byte a)
    {
        int x0 = (int)x, y0 = (int)y, x1 = (int)(x + w), y1 = (int)(y + h);
        for (int yy = y0; yy < y1; yy++) for (int xx = x0; xx < x1; xx++) blend(xx, yy, r, g, b, a);
    }

    public void draw_image(uint img, float x, float y, float w, float h)
    {
        uint iw = mem.read32(img + 4), ih = mem.read32(img + 8), data = mem.read32(img + 12);
        if (iw == 0 || ih == 0 || data == 0 || w <= 0 || h <= 0) return;
        int x0 = (int)x, y0 = (int)y, x1 = (int)(x + w), y1 = (int)(y + h);
        for (int dy = y0; dy < y1; dy++)
            for (int dx = x0; dx < x1; dx++)
            {
                int sx = (int)((dx - x) * iw / w), sy = (int)((dy - y) * ih / h);
                if (sx < 0) sx = 0; if (sx >= (int)iw) sx = (int)iw - 1;
                if (sy < 0) sy = 0; if (sy >= (int)ih) sy = (int)ih - 1;
                uint p = mem.read32(data + (uint)(sy * iw + sx) * 4);
                blend(dx, dy, (byte)(p & 255), (byte)((p >> 8) & 255), (byte)((p >> 16) & 255), (byte)((p >> 24) & 255));
            }
    }

    public string str_of(uint obj)
    {
        if (obj == 0) return "";
        uint p4 = mem.read32(obj + 4), p8 = mem.read32(obj + 8);
        uint p = (p4 < 0x1000 && p8 >= 0x1000) ? p8 : p4;
        return p != 0 ? mem.cstring(p, 4096) : "";
    }

    private bool draw_face_text(string s, float x, float y, float w, float h,
                                byte r, byte g, byte b, byte a, float font_size, bool center)
    {
        UikitLocal.load_face();
        if (!UikitLocal.g_face.ok) return false;
        unsafe
        {
            int px = (int)font_size;
            if (px < 8) px = 8;
            if (px > 96) px = 96;
            float sc = UikitLocal.face_scale(px);
            int ascent = 0, descent = 0, gap = 0;
            StbTrueType.stbtt_GetFontVMetrics(UikitLocal.g_face.info, &ascent, &descent, &gap);
            float asc = ascent * sc, desc = -descent * sc;
            float bas = y + (h + asc - desc) / 2.0f;
            float tx = x + 1;
            if (center) tx = x + (w - UikitLocal.text_width(px, s)) / 2.0f;
            foreach (char ch0 in s)
            {
                uint ch = (uint)(ch0 & 0xff);
                UikitLocal.Glyph gl = UikitLocal.glyph_at(px, ch);
                if (gl != null)
                {
                    for (int row = 0; row < gl.h; row++)
                        for (int col = 0; col < gl.w; col++)
                        {
                            byte cov = gl.px[(long)row * gl.w + col];
                            if (cov == 0) continue;
                            blend((int)(tx + gl.xoff + col), (int)(bas + gl.yoff + row), r, g, b, (byte)(cov * a / 255));
                        }
                }
                tx += (float)UikitLocal.entry_at(px, ch).adv;
            }
            return true;
        }
    }

    public void draw_text(string s, float x, float y, float w, float h,
                          byte r, byte g, byte b, byte a, float font_size, bool center = false)
    {
        if (draw_face_text(s, x, y, w, h, r, g, b, a, font_size, center)) return;
        int scale = (int)(font_size / 6.0f); if (scale < 1) scale = 1;
        float tx = x + 1, ty = y + (h - 5 * scale) / 2;
        foreach (char ch0 in s)
        {
            int ch = ch0 & 0xff;
            int gi = -1;
            if (ch >= '0' && ch <= '9') gi = ch - '0';
            else if (ch >= 'A' && ch <= 'Z') gi = 10 + ch - 'A';
            else if (ch >= 'a' && ch <= 'z') gi = 10 + ch - 'a';
            if (gi >= 0)
                for (int row = 0; row < 5; row++)
                    for (int col = 0; col < 3; col++)
                        if ((UikitLocal.FONT3X5[gi][row] & (4 >> col)) != 0)
                            fill_rect(tx + col * scale, ty + row * scale, (float)scale, (float)scale, r, g, b, a);
            tx += 4 * scale;
        }
    }

    public void color_of(uint col, out byte r, out byte g, out byte b, out byte a)
    {
        r = g = b = 0; a = 255;
        if (col == 0) return;
        byte q(float v) { return (byte)Math.Min(255.0f, Math.Max(0.0f, v * 255)); }
        r = q(fbits(mem.read32(col + 4))); g = q(fbits(mem.read32(col + 8)));
        b = q(fbits(mem.read32(col + 12))); a = q(fbits(mem.read32(col + 16)));
    }

    public void draw_view(uint v, float ox, float oy)
    {
        if (v == 0 || mem.read32(v + 24) != 0) return;   // hidden views draw nothing
        if (fbits(mem.read32(v + 20)) <= 0.01f) return;   // fully transparent
        float[] r = new float[4]; get_rect(v, r);
        float x = ox + r[0], y = oy + r[1], w = r[2], h = r[3];
        string cls = UikitLocal.class_of(this, v);
        if (cls == "UIImageView")
        {
            uint img = mem.read32(v + 28);
            if (img != 0) draw_image(img, x, y, w, h);
        }
        else if (cls == "UILabel")
        {
            uint txt = mem.read32(v + 28), col = mem.read32(v + 32), fnt = mem.read32(v + 36);
            color_of(col, out byte cr, out byte cg, out byte cb, out byte ca);
            float fs = fnt != 0 ? fbits(mem.read32(fnt + 4)) : 17.0f;
            draw_text(str_of(txt), x, y, w, h, cr, cg, cb, ca, fs, false);
        }
        else if (cls == "UIButton")
        {
            // A rounded rect button: a light face, a gray edge and the title in the
            // middle. The corners are cut by two pixels to give the rounded look.
            byte face = 246, edge = 150;
            fill_rect(x + 2, y, w - 4, h, face, face, face, 255);
            fill_rect(x, y + 2, w, h - 4, face, face, face, 255);
            fill_rect(x + 2, y, w - 4, 1, edge, edge, edge, 255);
            fill_rect(x + 2, y + h - 1, w - 4, 1, edge, edge, edge, 255);
            fill_rect(x, y + 2, 1, h - 4, edge, edge, edge, 255);
            fill_rect(x + w - 1, y + 2, 1, h - 4, edge, edge, edge, 255);
            uint title = mem.read32(v + 40);
            if (Environment.GetEnvironmentVariable("ASTRAL_FBDBG") != null)
                Console.Error.Write($"btn {v:x8} at {x:F0},{y:F0} {w:F0}x{h:F0} title={title:x8}\n");
            if (title != 0) draw_text(str_of(title), x, y, w, h, 40, 60, 120, 255, 16.0f, true);
        }
        else
        {
            uint col = mem.read32(v + 28);
            // Only a real UIColor paints. A program's own view keeps other values in
            // the same place, and a colour test keeps that picture from being covered.
            // Only the UIKit containers we model paint a background. A program's own
            // view (EAGLView and the like) paints in OpenGL or with its own -drawRect:,
            // which the GL framebuffer already holds.
            bool paints = false;
            foreach (string p in UikitLocal.kPaints) if (cls == p) { paints = true; break; }
            if (col != 0 && paints && UikitLocal.class_of(this, col) == "UIColor" && !(ui_skip_window_bg && v == ui_window))
            {
                color_of(col, out byte cr, out byte cg, out byte cb, out byte ca);
                fill_rect(x, y, w, h, cr, cg, cb, ca);
            }
        }
        if (view_subviews.TryGetValue(v, out var subs))
            foreach (uint sv in subs) draw_view(sv, x, y);
    }

    public uint view_hit_test(uint v, float x, float y) { return UikitLocal.hit_at(this, v, x, y, 0, 0); }

    // A tap on a control runs the actions stored by -addTarget:action:forControlEvents:.
    public void tap_controls(float x, float y)
    {
        uint hit = ui_window != 0 ? view_hit_test(ui_window, x, y) : 0;
        if (Environment.GetEnvironmentVariable("ASTRAL_UITAPDBG") != null)
        {
            string cls = hit != 0 ? UikitLocal.class_of(this, hit) : "";
            Console.Error.Write($"TAP {x:F0},{y:F0} -> {cls} {hit:x8} (controls {control_targets.Count})\n");
            // Every view under the point, top-most first, to see what swallows a tap.
            void dump(uint v, int depth)
            {
                if (v == 0) return;
                float[] r = new float[4];
                get_rect(v, r);
                string n = UikitLocal.class_of(this, v);
                uint hid = mem.read32(v + 24);
                if (x >= r[0] && y >= r[1] && x < r[0] + r[2] && y < r[1] + r[3])
                    Console.Error.Write($"  tap {n} {v:x8} {r[0]:F0},{r[1]:F0} {r[2]:F0}x{r[3]:F0} hid={hid} targets={(control_targets.ContainsKey(v) ? 1 : 0)}\n");
                if (!view_subviews.TryGetValue(v, out var subs) || depth > 3) return;
                foreach (uint sv in subs) dump(sv, depth + 1);
            }
            dump(ui_window, 0);
        }
        for (int hop = 0; hop < 8 && hit != 0; hop++)
        {
            if (control_targets.TryGetValue(hit, out var targets))
            {
                foreach (var t in targets)
                    if (t.target != 0) objc_call(t.target, t.sel, hit);
                return;
            }
            hit = view_superview.TryGetValue(hit, out uint sup) ? sup : 0;
        }
    }

    // A landscape session starts in the portrait layout, as iPhone OS before 8
    // did: the screen bounds are 320x480 and the app builds its window that way.
    // A game that wants the old turned window sets a landscape status bar
    // orientation during its launch (see UIApplication|setStatusBarOrientation:);
    // the core then turns its picture and its taps (present_rotation()).
    // Any other landscape game lays out in the landscape interface: its windows
    // and the views that fill the screen are turned to 480x320 here, before the
    // first frame, so a game that draws a 480x320 scene (from its view bounds)
    // draws straight into a landscape framebuffer.
    public void make_window_landscape()
    {
        if (ui_fb_w <= ui_fb_h) return;             // a portrait session is already right
        float pw = (float)(ui_fb_w < ui_fb_h ? ui_fb_w : ui_fb_h);   // 320
        float ph = (float)(ui_fb_w < ui_fb_h ? ui_fb_h : ui_fb_w);   // 480
        var wins = new List<uint>();
        if (ui_window != 0) wins.Add(ui_window);
        foreach (var kv in objc_obj_class)
            if (kv.Value == "UIWindow" && kv.Key != ui_window) wins.Add(kv.Key);
        foreach (uint win in wins)
        {
            void turn(uint v)
            {
                float[] r = new float[4];
                get_rect(v, r);
                if (r[2] == pw && r[3] == ph) set_rect(v, r[0], r[1], ph, pw);
                if (view_subviews.TryGetValue(v, out var subs))
                    foreach (uint sv in subs) turn(sv);
            }
            turn(win);
        }
        // The GL framebuffer is the window's drawable. If the game already made it
        // at the portrait size, give it the landscape size too before anything drew.
        if (gl_ctx != null && gl_ctx.fb_w == (uint)pw && gl_ctx.fb_h == (uint)ph) gl_ctx.resize_fb((uint)ph, (uint)pw);
    }
}
