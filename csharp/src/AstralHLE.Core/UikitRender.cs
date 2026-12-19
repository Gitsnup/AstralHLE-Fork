// AstralHLE core (C#): composes the UIKit view tree into ui_fb.
// Port of app/src/main/cpp/uikit_render.cpp.
using System;
using System.Collections.Generic;
using System.Text;

namespace AstralHLE;

public partial class Core
{
    private static class UikitRenderLocal
    {
        public static bool env_ready = false;
        public static string glshot = null;
        public static bool glshot_done = false;
        public static bool fbdbg = false;

        public static void init_env()
        {
            if (env_ready) return;
            env_ready = true;
            glshot = Environment.GetEnvironmentVariable("ASTRAL_GLSHOT");
            fbdbg = Environment.GetEnvironmentVariable("ASTRAL_FBDBG") != null;
        }

        // 0xAARRGGBB (GL pixel) -> R,G,B,A bytes in the UI framebuffer.
        // The C++ does: (__builtin_bswap32(p) >> 8) | 0xFF000000u, stored little-endian.
        public static void write_gl_pixel(List<byte> buf, int pix, uint p)
        {
            int o = pix * 4;
            buf[o] = (byte)((p >> 16) & 255);
            buf[o + 1] = (byte)((p >> 8) & 255);
            buf[o + 2] = (byte)(p & 255);
            buf[o + 3] = 255;
        }

        // uint 0xFF000000 stored little-endian: 00 00 00 FF.
        public static void fill_black(List<byte> buf, int npix)
        {
            int o = 0;
            for (int i = 0; i < npix; i++)
            {
                buf[o] = 0; buf[o + 1] = 0; buf[o + 2] = 0; buf[o + 3] = 255;
                o += 4;
            }
        }

        public static void copy_px(List<byte> src, int srcPix, List<byte> dst, int dstPix)
        {
            int s = srcPix * 4, d = dstPix * 4;
            dst[d] = src[s]; dst[d + 1] = src[s + 1]; dst[d + 2] = src[s + 2]; dst[d + 3] = src[s + 3];
        }

        public static uint count_white(uint w, uint h, List<byte> fb)
        {
            uint white = 0;
            long n = (long)w * h;
            for (long i = 0; i < n; i++)
            {
                int p = (int)(i * 4);
                if (fb[p] > 240 && fb[p + 1] > 240 && fb[p + 2] > 240) white++;
            }
            return white;
        }

        // C++ view_subviews[v] inserts an empty list on access.
        public static List<uint> subs_of(Core c, uint v)
        {
            if (!c.view_subviews.TryGetValue(v, out var l)) { l = new List<uint>(); c.view_subviews[v] = l; }
            return l;
        }
    }

    // Old iPhone OS apps (before iOS 8) lay out in the portrait screen and let
    // UIKit turn the window to the interface orientation. Such a game draws its
    // landscape picture into a portrait OpenGL framebuffer while the session
    // composes at the landscape size. Returns 1 to turn the picture 90 degrees
    // counter-clockwise (landscape right, home button on the right), 2 to turn it
    // clockwise (landscape left), 0 for no turn.
    public int present_rotation()
    {
        if (gl_ctx == null || gl_draws == 0 || gl_ctx.fb_w == 0 || gl_ctx.fb_h == 0 || gl_ctx.fb.Count == 0) return 0;
        if (ui_fb_w <= ui_fb_h) return 0;             // the screen itself is portrait
        if (gl_ctx.fb_w >= gl_ctx.fb_h) return 0;     // the game draws the landscape picture directly
        int o = ui_status_bar_orientation != 0 ? ui_status_bar_orientation
              : plist_orientation != 0 ? plist_orientation : 3;
        if (o == 3) return 1;   // UIInterfaceOrientationLandscapeRight
        if (o == 4) return 2;   // UIInterfaceOrientationLandscapeLeft
        return 0;
    }

    // Composes the whole view tree into ui_fb (RGBA8888, top row first).
    public void render_ui()
    {
        UikitRenderLocal.init_env();
        // ASTRAL_GLSHOT=path: write the raw GL framebuffer once, to see what the game drew.
        if (UikitRenderLocal.glshot != null && !UikitRenderLocal.glshot_done && gl_ctx != null)
        {
            UikitRenderLocal.glshot_done = true;
            gl_dump_png(UikitRenderLocal.glshot);
        }
        int npix = (int)(ui_fb_w * ui_fb_h);
        if (ui_fb.Count != npix * 4)
        {
            while (ui_fb.Count < npix * 4) ui_fb.Add(0);
            if (ui_fb.Count > npix * 4) ui_fb.RemoveRange(npix * 4, ui_fb.Count - npix * 4);
        }
        // ui_fb holds bytes in R,G,B,A order (the PNG writer and blend() use them
        // that way), so a GL pixel must be swapped before it goes in.
        uint root = ui_window;
        if (root == 0 || UikitRenderLocal.subs_of(this, root).Count == 0)
        {
            if (last_view_controller != 0)
            {
                if (objc_obj_payload.TryGetValue(last_view_controller, out uint pl)) root = pl;
            }
        }
        uint white_before = 0, white_after = 0;
        // Games that draw with OpenGL ES keep their picture in the software GL
        // framebuffer (0xAARRGGBB). Blit it first, then draw the UIKit views (labels,
        // buttons) on top.
        ui_skip_window_bg = gl_ctx != null && gl_draws > 0;
        int rot = present_rotation();
        if (rot != 0)
        {
            // Turned presentation: compose the frame in the game's portrait space
            // (one GL pixel per point), then turn the whole picture into ui_fb. UIKit
            // views and touches use the same portrait space as on the device.
            uint gw = gl_ctx.fb_w, gh = gl_ctx.fb_h;
            uint sw = ui_fb_w, sh = ui_fb_h;
            List<byte> screen = ui_fb;                 // ui_fb becomes the portrait staging buffer
            int gpx = (int)(gw * gh);
            byte[] zeros = new byte[gpx * 4];
            ui_fb = new List<byte>(zeros);
            UikitRenderLocal.fill_black(ui_fb, gpx);
            ui_fb_w = gw; ui_fb_h = gh;
            for (uint y = 0; y < gh; y++)
            {
                for (uint x = 0; x < gw; x++)
                {
                    int i = (int)((long)y * gw + x);
                    UikitRenderLocal.write_gl_pixel(ui_fb, i, gl_ctx.fb[i]);   // top row first, as put_pixel stores it
                }
            }
            if (UikitRenderLocal.fbdbg) white_before = UikitRenderLocal.count_white(gw, gh, ui_fb);
            if (root != 0) draw_view(root, 0, 0);
            if (UikitRenderLocal.fbdbg) white_after = UikitRenderLocal.count_white(gw, gh, ui_fb);
            // Turn the portrait frame into the screen buffer.
            for (uint yd = 0; yd < sh; yd++)
            {
                for (uint xd = 0; xd < sw; xd++)
                {
                    uint sx, sy;
                    if (rot == 1)
                    {
                        sx = gw - 1 - (uint)((ulong)yd * gw / sh);
                        sy = (uint)((ulong)xd * gh / sw);
                    }
                    else
                    {
                        sx = (uint)((ulong)yd * gw / sh);
                        sy = gh - 1 - (uint)((ulong)xd * gh / sw);
                    }
                    UikitRenderLocal.copy_px(ui_fb, (int)((long)sy * gw + sx), screen, (int)((long)yd * sw + xd));
                }
            }
            ui_fb = screen;
            ui_fb_w = sw; ui_fb_h = sh;
        }
        else
        {
            if (gl_ctx != null && gl_draws > 0 && gl_ctx.fb_w != 0 && gl_ctx.fb_h != 0 && gl_ctx.fb.Count != 0)
            {
                uint gw = gl_ctx.fb_w, gh = gl_ctx.fb_h;
                // The GL and UI sizes rarely change, so keep the source column and row
                // offsets and copy one 32-bit pixel at a time.
                if (ui_blit_x_.Count != ui_fb_w || ui_blit_y_.Count != ui_fb_h ||
                    ui_blit_fb_w_ != gw || ui_blit_fb_h_ != gh || ui_blit_w_ != ui_fb_w || ui_blit_h_ != ui_fb_h)
                {
                    ui_blit_x_.Clear(); ui_blit_y_.Clear();
                    for (uint x = 0; x < ui_fb_w; x++) ui_blit_x_.Add((uint)((ulong)x * gw / ui_fb_w));
                    for (uint y = 0; y < ui_fb_h; y++) ui_blit_y_.Add((uint)((ulong)y * gh / ui_fb_h) * gw);
                    ui_blit_fb_w_ = gw; ui_blit_fb_h_ = gh; ui_blit_w_ = ui_fb_w; ui_blit_h_ = ui_fb_h;
                }
                for (uint y = 0; y < ui_fb_h; y++)
                {
                    uint rowOff = ui_blit_y_[(int)y];
                    for (uint x = 0; x < ui_fb_w; x++)
                    {
                        int srcIdx = (int)((long)rowOff + ui_blit_x_[(int)x]);
                        uint p = gl_ctx.fb[srcIdx];
                        UikitRenderLocal.write_gl_pixel(ui_fb, (int)((long)y * ui_fb_w + x), p);
                    }
                }
            }
            else
            {
                UikitRenderLocal.fill_black(ui_fb, npix);
            }
            if (UikitRenderLocal.fbdbg) white_before = UikitRenderLocal.count_white(ui_fb_w, ui_fb_h, ui_fb);
            if (root != 0) draw_view(root, 0, 0);
            if (UikitRenderLocal.fbdbg) white_after = UikitRenderLocal.count_white(ui_fb_w, ui_fb_h, ui_fb);
        }
        if (UikitRenderLocal.fbdbg)
        {
            string rc = objc_class_name_at(mem.read32(root));
            if (rc.Length == 0 && objc_obj_class.TryGetValue(root, out string rcn)) rc = rcn;
            var subs = new StringBuilder();
            foreach (uint sv in UikitRenderLocal.subs_of(this, root))
            {
                string sc = objc_class_name_at(mem.read32(sv));
                if (sc.Length == 0 && objc_obj_class.TryGetValue(sv, out string scn)) sc = scn;
                float[] r = new float[4];
                for (int i = 0; i < 4; i++) r[i] = fbits(mem.read32(sv + 4 + (uint)(i * 4)));
                subs.Append($" [{sc} {sv:x8} {r[2]:F0}x{r[3]:F0} hid={mem.read32(sv + 24)}]");
            }
            Console.Error.Write($"FB root={root:x8} '{rc}' subs={UikitRenderLocal.subs_of(this, root).Count}{subs} gl_draws={gl_draws} glfb={(gl_ctx != null ? gl_ctx.fb_w : 0)}x{(gl_ctx != null ? gl_ctx.fb_h : 0)} uifb={ui_fb_w}x{ui_fb_h} rot={rot} white_before={white_before} white_after={white_after}\n");
        }
    }

    // UIKit lays out a view before it is drawn. Guest views that define their own
    // -layoutSubviews: (EAGLView) need this, because they build the GL framebuffer
    // and read the drawable size there.
    public void layout_guest_views()
    {
        // Snapshot the map: the guest code can add or remove objects while it runs.
        var objs = new List<KeyValuePair<uint, string>>(objc_obj_class);
        foreach (var kv in objs)
        {
            if (!objc_classes.TryGetValue(kv.Value, out var gc)) continue;
            if (!gc.guest_methods.TryGetValue("layoutSubviews", out uint imp)) continue;
            uint self = kv.Key;
            call_guest(imp, self);
        }
    }

    public bool save_ui_png(string path)
    {
        render_ui();
        byte[] bytes = ui_fb.ToArray();
        return Png.write(path, bytes, (int)ui_fb_w, (int)ui_fb_h);
    }
}
