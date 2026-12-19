// AstralHLE core (C#): software OpenGL ES 1.1 (fixed-function subset) + HLE bindings.
// Port of gles.h and gles.cpp (the PVRTC decoder is in Pvrtc.cs).
using System;
using System.Collections.Generic;
using System.Text;

namespace AstralHLE;

public sealed class GlTexture
{
    public uint w = 0, h = 0;
    public List<uint> px = new List<uint>();   // RGBA8888 (packed 0xAARRGGBB), row 0 = top
}

public sealed class GlCtx
{
    // matrices (column-major, GL order)
    public float[] model = new float[16];
    public float[] proj = new float[16];
    public float[] texm = new float[16];
    public int matrix_mode = 0x1700;                  // GL_MODELVIEW
    public bool mvp_dirty = true;
    public float[] mvp = new float[16];

    // state
    public bool tex2d = false, blend = false, depth_test = false, scissor = false, alpha_test = false;
    public uint cur_tex = 0;
    public Dictionary<uint, GlTexture> texs = new Dictionary<uint, GlTexture>();
    public uint next_tex_id = 1;

    // client arrays
    public uint va_vertex = 0, va_texcoord = 0, va_color = 0, va_normal = 0;
    public uint va_stride = 0, ta_stride = 0, ca_stride = 0, na_stride = 0;
    public byte vsize = 0, tsize = 0, csize = 0, nsize = 0;
    public uint vtype = 0, ttype = 0, ctype = 0, ntype = 0;
    public bool vertex_en = false, texcoord_en = false, color_en = false, normal_en = false;

    // matrix stacks
    public List<float> stack_mv = new List<float>();
    public List<float> stack_proj = new List<float>();
    public List<float> stack_tx = new List<float>();

    public float[] cur_color = { 1, 1, 1, 1 };
    public uint blend_src = 1, blend_dst = 0;     // GL_ONE, GL_ZERO
    public uint tex_min = 0x2601, tex_mag = 0x2601;
    public uint tex_wrap_s = 0x812F, tex_wrap_t = 0x812F;
    public float[] clear_color = { 0, 0, 0, 1 };
    public uint[] viewport = { 0, 0, 320, 480 };
    public uint[] scissor_box = { 0, 0, 320, 480 };
    public float[] tex_env_color = { 0, 0, 0, 0 };
    public uint tex_env_mode = 0x1C01;            // GL_MODULATE
    public uint active_texture = 0;               // GL_TEXTURE0 only used

    // framebuffer (RGBA8888, top row first), sized to the viewport in use
    public uint fb_w = 320, fb_h = 480;
    public List<uint> fb = new List<uint>();

    // frame stats for the report
    public ulong draw_calls = 0;

    // gl_ctx_create(): identity matrices, black opaque framebuffer
    public GlCtx()
    {
        GlLocal.mat_identity(model);
        GlLocal.mat_identity(proj);
        GlLocal.mat_identity(texm);
        GlLocal.mat_identity(mvp);
        int n = (int)(fb_w * fb_h);
        for (int i = 0; i < n; i++) fb.Add(0xFF000000u);
    }

    public void resize_fb(uint w, uint h)
    {
        if (w != 0 && h != 0 && (w != fb_w || h != fb_h))
        {
            fb_w = w; fb_h = h;
            fb.Clear();
            int n = (int)(w * h);
            for (int i = 0; i < n; i++) fb.Add(0xFF000000u);
        }
    }

    public void update_mvp()
    {
        if (!mvp_dirty) return;
        GlLocal.mat_mul(mvp, proj, model);
        mvp_dirty = false;
    }
}

// File-local helpers of gles.cpp. A top-level class with the file prefix, so the
// names cannot collide with helpers of other ported files (see PORTING.md).
internal static class GlLocal
{
    internal sealed class Vtx
    {
        public float x, y, z, w;
        public float u, v;
        public float r, g, b, a;
    }

    private static bool? dbg_cache = null;
    internal static bool gl_dbg()
    {
        if (dbg_cache == null) dbg_cache = Environment.GetEnvironmentVariable("ASTRAL_GLDBG") != null;
        return dbg_cache.Value;
    }
    private static int dbg_n1 = 0, dbg_n2 = 0;

    internal static float bits_to_float(uint b) { return BitConverter.UInt32BitsToSingle(b); }
    internal static uint float_to_bits(float f) { return BitConverter.SingleToUInt32Bits(f); }

    internal static void mat_identity(float[] m)
    {
        Array.Clear(m, 0, 16);
        m[0] = m[5] = m[10] = m[15] = 1.0f;
    }
    internal static void mat_mul(float[] outm, float[] a, float[] b)
    {
        float[] rr = new float[16];
        for (int c = 0; c < 4; c++)
            for (int rw = 0; rw < 4; rw++)
            {
                float s = 0;
                for (int k = 0; k < 4; k++) s += a[k * 4 + rw] * b[c * 4 + k];
                rr[c * 4 + rw] = s;
            }
        Array.Copy(rr, outm, 16);
    }

    internal static float[] cur_mat(GlCtx g)
    {
        return g.matrix_mode == 0x1701 ? g.proj : g.matrix_mode == 0x1702 ? g.texm : g.model;
    }

    // ---- vertex attribute readers -------------------------------------------------
    internal static uint type_size(uint t)
    {
        switch (t)
        {
            case 0x1406: case 0x140C: return 4;      // FLOAT, FIXED
            case 0x1403: case 0x1402: return 2;      // USHORT, SHORT
            default: return 1;                        // UNSIGNED_BYTE and friends
        }
    }
    internal static float read_comp(Core c, uint type, uint addr)
    {
        switch (type)
        {
            case 0x1406: return bits_to_float(c.mem.read32(addr));
            case 0x140C: return (int)c.mem.read32(addr) / 65536.0f;
            case 0x1403: return c.mem.read16(addr);
            case 0x1402: return (short)c.mem.read16(addr);
            default: return c.mem.read8(addr) / 255.0f;
        }
    }

    internal static uint blend_factor(uint f, uint dstc, uint srcc, float sa)
    {
        switch (f)
        {
            case 0: return 0;
            case 1: return 0xFFFFFFFFu;
            case 0x300: return dstc;
            case 0x301: return 0xFFFFFFFFu - dstc;
            case 0x306: return srcc;
            case 0x307: return 0xFFFFFFFFu - srcc;
            case 0x302: { byte a = (byte)(sa * 255.0f + 0.5f); return ((uint)a << 24) | ((uint)a << 16) | ((uint)a << 8) | a; }
            case 0x303: { byte a = (byte)((1.0f - sa) * 255.0f + 0.5f); return ((uint)a << 24) | ((uint)a << 16) | ((uint)a << 8) | a; }
            case 0x304: { byte a = (byte)(dstc >> 24); return ((uint)a << 24) | ((uint)a << 16) | ((uint)a << 8) | a; }
            case 0x305: { byte a = (byte)(255 - (dstc >> 24)); return ((uint)a << 24) | ((uint)a << 16) | ((uint)a << 8) | a; }
            default: return 0xFFFFFFFFu;
        }
    }

    private static int wrap_i(int v, int max, bool rep)
    {
        return rep ? ((v % max) + max) % max : v < 0 ? 0 : v >= max ? max - 1 : v;
    }

    internal static uint sample_tex(GlTexture t, float u, float v, bool linear, bool repeat_s, bool repeat_t)
    {
        float fx = u * t.w - 0.5f, fy = v * t.h - 0.5f;
        int x0 = (int)MathF.Floor(fx), y0 = (int)MathF.Floor(fy);
        if (!linear)
        {
            if (repeat_s) x0 = ((x0 % (int)t.w) + (int)t.w) % (int)t.w;
            else x0 = x0 < 0 ? 0 : x0 >= (int)t.w ? (int)t.w - 1 : x0;
            if (repeat_t) y0 = ((y0 % (int)t.h) + (int)t.h) % (int)t.h;
            else y0 = y0 < 0 ? 0 : y0 >= (int)t.h ? (int)t.h - 1 : y0;
            return t.px[y0 * (int)t.w + x0];
        }
        float tx = fx - x0, ty = fy - y0;
        int x1 = x0 + 1, y1 = y0 + 1;
        x0 = wrap_i(x0, (int)t.w, repeat_s); x1 = wrap_i(x1, (int)t.w, repeat_s);
        y0 = wrap_i(y0, (int)t.h, repeat_t); y1 = wrap_i(y1, (int)t.h, repeat_t);
        uint c00 = t.px[y0 * (int)t.w + x0], c10 = t.px[y0 * (int)t.w + x1];
        uint c01 = t.px[y1 * (int)t.w + x0], c11 = t.px[y1 * (int)t.w + x1];
        uint outv = 0;
        for (int ch = 0; ch < 4; ch++)
        {
            int shift = (3 - ch) * 8;
            float a = ((c00 >> shift) & 255) * (1 - tx) * (1 - ty) + ((c10 >> shift) & 255) * tx * (1 - ty) +
                      ((c01 >> shift) & 255) * (1 - tx) * ty + ((c11 >> shift) & 255) * tx * ty;
            uint val = (uint)(a + 0.5f);
            if (val > 255) val = 255;
            outv |= val << shift;
        }
        return outv;
    }

    internal static void put_pixel(GlCtx g, int x, int y, uint col)
    {
        if (x < 0 || y < 0 || x >= (int)g.fb_w || y >= (int)g.fb_h) return;
        if (g.scissor)
        {
            int sx = (int)g.scissor_box[0], sy = (int)g.fb_h - (int)g.scissor_box[1] - (int)g.scissor_box[3];
            if (x < sx || y < sy || x >= sx + (int)g.scissor_box[2] || y >= sy + (int)g.scissor_box[3]) return;
        }
        int di = y * (int)g.fb_w + x;
        uint dst = g.fb[di];
        if (!g.blend) { g.fb[di] = col; return; }
        float sa = ((col >> 24) & 255) / 255.0f;
        uint f1 = blend_factor(g.blend_src, dst, col, sa);
        uint f2 = blend_factor(g.blend_dst, dst, col, sa);
        uint outv = 0;
        for (int ch = 0; ch < 4; ch++)
        {
            int shift = (3 - ch) * 8;
            uint val = (((col >> shift) & 255) * ((f1 >> shift) & 255) + ((dst >> shift) & 255) * ((f2 >> shift) & 255)) / 255;
            if (val > 255) val = 255;
            outv |= val << shift;
        }
        g.fb[di] = outv;
    }

    internal static void draw_span(GlCtx g, float x0, float y0, float x1, float y1, Vtx a, Vtx b, GlTexture tex)
    {
        // screen-space lerp of the fragment attrs along the segment; good enough for UI quads
        float len = MathF.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
        if (len > 4000) return;
        int steps = (int)len + 1;
        for (int i = 0; i <= steps; i++)
        {
            float t = (float)i / steps;
            float u = a.u + (b.u - a.u) * t, v = a.v + (b.v - a.v) * t;
            float cr = a.r + (b.r - a.r) * t, cg = a.g + (b.g - a.g) * t;
            float cb = a.b + (b.b - a.b) * t, ca = a.a + (b.a - a.a) * t;
            uint col = 0xFF000000u;
            if (tex != null)
            {
                uint tc = sample_tex(tex, u, v, g.tex_mag == 0x2601, g.tex_wrap_s == 0x2901, g.tex_wrap_t == 0x2901);
                if (g.tex_env_mode == 0x2100)  // GL_REPLACE
                {
                    col = tc;
                }
                else if (g.tex_env_mode == 0x1C01)  // GL_MODULATE
                {
                    uint outv = 0;
                    for (int ch = 0; ch < 4; ch++)
                    {
                        int shift = (3 - ch) * 8;
                        uint val = (uint)((((tc >> shift) & 255) * (uint)(cr * 255) / 255) + 0.5f);
                        if (val > 255) val = 255;
                        outv |= val << shift;
                    }
                    col = outv;
                }
                else col = tc;
                float ta = ((tc >> 24) & 255) / 255.0f;
                cr *= ta; cg *= ta; cb *= ta; ca *= ta;
                col &= 0x00FFFFFFu;
            }
            col |= ((uint)(ca * 255 + 0.5f) << 24);
            put_pixel(g, (int)(x0 + (x1 - x0) * t), (int)(y0 + (y1 - y0) * t), col);
        }
    }

    internal static void shade(GlCtx g, Vtx p, GlTexture tex)
    {
        // transform by MVP and map to screen coords in-place
        float x = p.x, y = p.y, z = p.z, w = p.w;
        float cx = g.mvp[0] * x + g.mvp[4] * y + g.mvp[8] * z + g.mvp[12] * w;
        float cy = g.mvp[1] * x + g.mvp[5] * y + g.mvp[9] * z + g.mvp[13] * w;
        float cw = g.mvp[3] * x + g.mvp[7] * y + g.mvp[11] * z + g.mvp[15] * w;
        float cz = g.mvp[2] * x + g.mvp[6] * y + g.mvp[10] * z + g.mvp[14] * w;
        if (cw <= 0.0001f) { p.w = 0; return; }
        float ndc_x = cx / cw, ndc_y = cy / cw;
        p.x = g.viewport[0] + (ndc_x + 1.0f) * 0.5f * g.viewport[2];
        p.y = g.viewport[1] + (ndc_y + 1.0f) * 0.5f * g.viewport[3];
        p.y = g.fb_h - p.y;   // GL origin bottom-left -> buffer top-left
        p.z = cz / cw;
        p.w = 1;
    }

    // Exact integer divide by 255 (for values up to 65535).
    internal static uint div255(uint v) { v += 1; return (v + (v >> 8)) >> 8; }

    // Nearest and linear texture reads in integer math. The triangle filler below
    // runs this once per pixel, so it must not allocate, divide or loop.
    internal static int wrap_texel(int v, int max, bool rep)
    {
        if (!rep) return v < 0 ? 0 : v >= max ? max - 1 : v;
        int m = v % max;
        return m < 0 ? m + max : m;
    }
    // floor() without a library call
    internal static int ifloor(float f)
    {
        if (f < -1.0e9f) f = -1.0e9f;
        else if (f > 1.0e9f) f = 1.0e9f;
        int i = (int)f;
        return f < (float)i ? i - 1 : i;
    }
    internal static uint sample_fast(GlTexture t, float u, float v, bool linear, bool rs, bool rt)
    {
        int tw = (int)t.w, th = (int)t.h;
        float fx = u * tw - 0.5f, fy = v * th - 0.5f;
        int x0 = ifloor(fx), y0 = ifloor(fy);
        if (!linear) return t.px[wrap_texel(y0, th, rt) * tw + wrap_texel(x0, tw, rs)];
        // 8-bit weights per axis; the 4 texels are mixed without any division.
        int tx = (int)((fx - x0) * 255.0f), ty = (int)((fy - y0) * 255.0f);
        if (tx < 0) tx = 0; else if (tx > 255) tx = 255;
        if (ty < 0) ty = 0; else if (ty > 255) ty = 255;
        int x1 = wrap_texel(x0 + 1, tw, rs), y1 = wrap_texel(y0 + 1, th, rt);
        x0 = wrap_texel(x0, tw, rs); y0 = wrap_texel(y0, th, rt);
        uint c00 = t.px[y0 * tw + x0], c10 = t.px[y0 * tw + x1];
        uint c01 = t.px[y1 * tw + x0], c11 = t.px[y1 * tw + x1];
        int w00 = (255 - tx) * (255 - ty), w10 = tx * (255 - ty);
        int w01 = (255 - tx) * ty, w11 = tx * ty;
        uint outv = 0;
        for (int ch = 0; ch < 4; ch++)
        {
            int shift = (3 - ch) * 8;
            uint val = ((((c00 >> shift) & 255) * (uint)w00 + ((c10 >> shift) & 255) * (uint)w10 +
                         ((c01 >> shift) & 255) * (uint)w01 + ((c11 >> shift) & 255) * (uint)w11 + 32512) / 65025);
            if (val > 255) val = 255;
            outv |= val << shift;
        }
        return outv;
    }

    internal static void fill_tri(GlCtx g, Vtx a, Vtx b, Vtx c, GlTexture tex)
    {
        if (a.w == 0 || b.w == 0 || c.w == 0) return;
        float minx = MathF.Min(a.x, MathF.Min(b.x, c.x)), maxx = MathF.Max(a.x, MathF.Max(b.x, c.x));
        float miny = MathF.Min(a.y, MathF.Min(b.y, c.y)), maxy = MathF.Max(a.y, MathF.Max(b.y, c.y));
        if (maxx - minx > 4000 || maxy - miny > 4000) return;
        float denom = (b.y - c.y) * (a.x - c.x) + (c.x - b.x) * (a.y - c.y);
        if (MathF.Abs(denom) < 1e-6f) return;
        int x0 = (int)MathF.Floor(minx), x1 = (int)MathF.Ceiling(maxx), y0 = (int)MathF.Floor(miny), y1 = (int)MathF.Ceiling(maxy);
        // Clip to the picture and the scissor box once, not for every pixel.
        if (x0 < 0) x0 = 0;
        if (y0 < 0) y0 = 0;
        if (x1 > (int)g.fb_w - 1) x1 = (int)g.fb_w - 1;
        if (y1 > (int)g.fb_h - 1) y1 = (int)g.fb_h - 1;
        if (g.scissor)
        {
            int sx = (int)g.scissor_box[0], sy = (int)g.fb_h - (int)g.scissor_box[1] - (int)g.scissor_box[3];
            if (x0 < sx) x0 = sx;
            if (y0 < sy) y0 = sy;
            if (x1 > sx + (int)g.scissor_box[2] - 1) x1 = sx + (int)g.scissor_box[2] - 1;
            if (y1 > sy + (int)g.scissor_box[3] - 1) y1 = sy + (int)g.scissor_box[3] - 1;
        }
        if (x0 > x1 || y0 > y1) return;
        float inv = 1.0f / denom;
        // l0 and l1 are affine in x and y: step them along the row instead of
        // dividing for every pixel.
        float l0x = (b.y - c.y) * inv, l0y = (c.x - b.x) * inv;
        float l1x = (c.y - a.y) * inv, l1y = (a.x - c.x) * inv;
        // Most sprites use one colour for all three vertices: skip the colour lerp.
        bool uniform = MathF.Abs(a.r - b.r) + MathF.Abs(a.g - b.g) + MathF.Abs(a.b - b.b) + MathF.Abs(a.a - b.a) < 1e-4f &&
                       MathF.Abs(a.r - c.r) + MathF.Abs(a.g - c.g) + MathF.Abs(a.b - c.b) + MathF.Abs(a.a - c.a) < 1e-4f;
        float fr = a.r, fg = a.g, fb = a.b, fa = a.a;   // one colour for all three vertices
        bool linear = g.tex_mag == 0x2601;
        bool rs = g.tex_wrap_s == 0x2901, rt = g.tex_wrap_t == 0x2901;
        bool replace = g.tex_env_mode == 0x2100;
        bool std_blend = g.blend && g.blend_src == 0x302 && g.blend_dst == 0x303;
        // GL_ONE / GL_ONE_MINUS_SRC_ALPHA: the mode a premultiplied texture uses.
        bool pm_blend = g.blend && g.blend_src == 1 && g.blend_dst == 0x303;
        GlTexture t = tex;
        for (int y = y0; y <= y1; y++)
        {
            float dxc = x0 + 0.5f - c.x, dyc = y + 0.5f - c.y;
            float l0 = l0x * dxc + l0y * dyc;
            float l1 = l1x * dxc + l1y * dyc;

            int rowbase = y * (int)g.fb_w;
            for (int x = x0; x <= x1; x++, l0 += l0x, l1 += l1x)
            {
                float l2 = 1 - l0 - l1;
                if (l0 < -0.001f || l1 < -0.001f || l2 < -0.001f) continue;
                float u = a.u * l0 + b.u * l1 + c.u * l2, v = a.v * l0 + b.v * l1 + c.v * l2;
                float cr, cg, cb, ca;
                if (uniform) { cr = fr; cg = fg; cb = fb; ca = fa; }
                else
                {
                    cr = a.r * l0 + b.r * l1 + c.r * l2; cg = a.g * l0 + b.g * l1 + c.g * l2;
                    cb = a.b * l0 + b.b * l1 + c.b * l2; ca = a.a * l0 + b.a * l1 + c.a * l2;
                }
                // With no texture bound the fragment is the vertex colour.
                uint col = ((uint)(cr * 255) << 16) | ((uint)(cg * 255) << 8) | (uint)(cb * 255);
                if (t != null)
                {
                    uint tc = sample_fast(t, u, v, linear, rs, rt);
                    if (replace)
                    {
                        col = tc;
                    }
                    else
                    {  // GL_MODULATE (default)
                        uint mr = (uint)(cr * 255), mg = (uint)(cg * 255), mb = (uint)(cb * 255);
                        uint r = div255(((tc >> 16) & 255) * mr), gg = div255(((tc >> 8) & 255) * mg);
                        uint bb = div255((tc & 255) * mb);
                        col = (r << 16) | (gg << 8) | bb;
                    }
                    float ta = ((tc >> 24) & 255) / 255.0f;
                    cr *= ta; cg *= ta; cb *= ta; ca *= ta;
                    col &= 0x00FFFFFFu;
                }
                col |= ((uint)(ca * 255 + 0.5f) << 24);
                int di = rowbase + x;
                uint dst = g.fb[di];
                if (!g.blend) { g.fb[di] = col; continue; }
                if (std_blend)
                {   // GL_SRC_ALPHA / GL_ONE_MINUS_SRC_ALPHA
                    uint sa = col >> 24;
                    if (sa == 0) continue;
                    if (sa == 255) { g.fb[di] = col; continue; }
                    uint iv = 255 - sa;
                    uint r = div255(((col >> 16) & 255) * sa + ((dst >> 16) & 255) * iv);
                    uint gg = div255(((col >> 8) & 255) * sa + ((dst >> 8) & 255) * iv);
                    uint bb = div255((col & 255) * sa + (dst & 255) * iv);
                    uint aa = div255(sa * sa + (dst >> 24) * iv);
                    g.fb[di] = (aa << 24) | (r << 16) | (gg << 8) | bb;
                    continue;
                }
                if (pm_blend)
                {    // GL_ONE / GL_ONE_MINUS_SRC_ALPHA: a premultiplied texture
                    uint sa = col >> 24;
                    if (sa == 0) continue;
                    if (sa == 255) { g.fb[di] = col; continue; }
                    uint iv = 255 - sa;
                    uint r = (((col >> 16) & 255) * 255u + ((dst >> 16) & 255) * iv) / 255;
                    uint gg = (((col >> 8) & 255) * 255u + ((dst >> 8) & 255) * iv) / 255;
                    uint bb = ((col & 255) * 255u + (dst & 255) * iv) / 255;
                    uint aa = (sa * 255u + (dst >> 24) * iv) / 255;
                    // GL clamps a colour channel at 255.
                    if (r > 255) r = 255;
                    if (gg > 255) gg = 255;
                    if (bb > 255) bb = 255;
                    g.fb[di] = (aa << 24) | (r << 16) | (gg << 8) | bb;
                    continue;
                }
                put_pixel(g, x, y, col);   // the rarer blend modes keep the general path
            }
        }
    }

    internal static void draw_mode(GlCtx g, int mode, List<Vtx> vs)
    {
        g.update_mvp();
        GlTexture tex = (g.tex2d && g.texs.ContainsKey(g.cur_tex)) ? g.texs[g.cur_tex] : null;
        if (gl_dbg() && vs.Count > 0)
        {
            if (dbg_n1 < 6)
            {
                dbg_n1++;
                Vtx v0 = vs[0];
                Console.Error.Write($"GL vtx raw=({v0.x:F3},{v0.y:F3},{v0.z:F3},{v0.w:F3}) uv=({v0.u:F3},{v0.v:F3}) rgba=({v0.r:F2},{v0.g:F2},{v0.b:F2},{v0.a:F2}) mvp0={g.mvp[0]:F3} mvp5={g.mvp[5]:F3} mvp15={g.mvp[15]:F3} tex={(tex != null ? "yes" : "no")}\n");
            }
        }
        for (int i = 0; i < vs.Count; i++) shade(g, vs[i], tex);
        if (gl_dbg() && vs.Count > 0)
        {
            if (dbg_n2 < 6)
            {
                dbg_n2++;
                Vtx v0 = vs[0];
                Console.Error.Write($"GL vtx screen=({v0.x:F1},{v0.y:F1},{v0.z:F3}) w={v0.w:F3}\n");
            }
        }
        if (mode == 4 || mode == 5 || mode == 6)
        {
            if (mode == 4)
            {
                for (int i = 0; i + 2 < vs.Count; i += 3) fill_tri(g, vs[i], vs[i + 1], vs[i + 2], tex);
            }
            else if (mode == 5)
            {
                for (int i = 0; i + 2 < vs.Count; i++)
                    fill_tri(g, vs[i], vs[i + 1], vs[i + 2], tex);
            }
            else
            {
                for (int i = 2; i < vs.Count; i++) fill_tri(g, vs[0], vs[i - 1], vs[i], tex);
            }
        }
        else if (mode == 0)
        {
            foreach (Vtx p in vs)
            {
                uint col = ((uint)(p.a * 255) << 24) | ((uint)(p.r * 255) << 16) | ((uint)(p.g * 255) << 8) | (uint)(p.b * 255);
                put_pixel(g, (int)p.x, (int)p.y, col);
            }
        }
        else
        {
            for (int i = 0; i + 1 < vs.Count; i++)
                draw_span(g, vs[i].x, vs[i].y, vs[i + 1].x, vs[i + 1].y, vs[i], vs[i + 1], tex);
            if (mode == 2 && vs.Count > 2)
                draw_span(g, vs[vs.Count - 1].x, vs[vs.Count - 1].y, vs[0].x, vs[0].y, vs[vs.Count - 1], vs[0], tex);
        }
    }

    internal static bool gather_vertices(GlCtx g, Core c, int first, int count, List<Vtx> vs)
    {
        if (!g.vertex_en || g.vsize == 0) return false;
        uint vstride = g.va_stride != 0 ? g.va_stride : (uint)g.vsize * type_size(g.vtype);
        uint tstride = g.ta_stride != 0 ? g.ta_stride : (uint)g.tsize * type_size(g.ttype);
        uint cstride = g.ca_stride != 0 ? g.ca_stride : (uint)g.csize * type_size(g.ctype);
        for (int i = 0; i < count; i++)
        {
            Vtx p = new Vtx();
            uint vp = g.va_vertex + (uint)(first + i) * vstride;
            p.x = read_comp(c, g.vtype, vp);
            p.y = read_comp(c, g.vtype, vp + type_size(g.vtype));
            p.z = g.vsize >= 3 ? read_comp(c, g.vtype, vp + 2 * type_size(g.vtype)) : 0.0f;
            p.w = g.vsize >= 4 ? read_comp(c, g.vtype, vp + 3 * type_size(g.vtype)) : 1.0f;
            if (g.texcoord_en && g.tsize != 0)
            {
                uint tp = g.va_texcoord + (uint)(first + i) * tstride;
                p.u = read_comp(c, g.ttype, tp);
                p.v = g.tsize >= 2 ? read_comp(c, g.ttype, tp + type_size(g.ttype)) : 0.0f;
            }
            else { p.u = p.v = 0; }
            if (g.color_en && g.csize != 0)
            {
                uint cp = g.va_color + (uint)(first + i) * cstride;
                if (g.ctype == 0x1406)
                {
                    p.r = read_comp(c, 0x1406, cp); p.g = read_comp(c, 0x1406, cp + 4);
                    p.b = read_comp(c, 0x1406, cp + 8); p.a = g.csize >= 4 ? read_comp(c, 0x1406, cp + 12) : 1.0f;
                }
                else
                {
                    p.r = read_comp(c, 0x1401, cp); p.g = read_comp(c, 0x1401, cp + 1);
                    p.b = read_comp(c, 0x1401, cp + 2); p.a = g.csize >= 4 ? read_comp(c, 0x1401, cp + 3) : 1.0f;
                }
            }
            else
            {
                p.r = g.cur_color[0]; p.g = g.cur_color[1]; p.b = g.cur_color[2]; p.a = g.cur_color[3];
            }
            vs.Add(p);
        }
        return true;
    }

    // One texel from guest memory, packed as ARGB (the order the renderer stores).
    internal static uint read_texel(Core c, uint format, uint type, uint p)
    {
        if (type == 0x1401)                              // UNSIGNED_BYTE
        {
            if (format == 0x1908)                        // RGBA
            {
                return ((uint)c.mem.read8(p + 3) << 24) | ((uint)c.mem.read8(p) << 16) |
                       ((uint)c.mem.read8(p + 1) << 8) | c.mem.read8(p + 2);
            }
            if (format == 0x1907)                        // RGB
            {
                return 0xFF000000u | ((uint)c.mem.read8(p) << 16) | ((uint)c.mem.read8(p + 1) << 8) | c.mem.read8(p + 2);
            }
            if (format == 0x1909) { uint l = c.mem.read8(p); return 0xFF000000u | (l << 16) | (l << 8) | l; }
            if (format == 0x1906) return (uint)c.mem.read8(p) << 24;
            return 0;
        }
        if (type == 0x8363)                              // 565
        {
            uint v = c.mem.read16(p);
            return 0xFF000000u | ((((v >> 11) & 31) * 255 / 31) << 16) | ((((v >> 5) & 63) * 255 / 63) << 8) | ((v & 31) * 255 / 31);
        }
        if (type == 0x8033)                              // 4444
        {
            uint v = c.mem.read16(p);
            return (((v & 15) * 17) << 24) | ((((v >> 12) & 15) * 17) << 16) | ((((v >> 8) & 15) * 17) << 8) | (((v >> 4) & 15) * 17);
        }
        if (type == 0x8034)                              // 5551
        {
            uint v = c.mem.read16(p);
            return (((v & 1) != 0 ? 0xFF000000u : 0u)) | ((((v >> 11) & 31) * 255 / 31) << 16) | ((((v >> 6) & 31) * 255 / 31) << 8) | (((v >> 1) & 31) * 255 / 31);
        }
        return 0;
    }

    // Bytes per texel for the formats above; 0 when the format is not supported.
    internal static int texel_bytes(uint format, uint type)
    {
        if (type == 0x1401)
        {
            if (format == 0x1908) return 4;
            if (format == 0x1907) return 3;
            if (format == 0x1909 || format == 0x1906) return 1;
            return 0;
        }
        if (type == 0x8363 || type == 0x8033 || type == 0x8034) return 2;
        return 0;
    }

    internal static bool upload_texture(Core c, GlCtx g, uint target, uint w, uint h, uint format, uint type, uint pixels)
    {
        if (target != 0x0DE1 || w == 0 || h == 0) return false;
        GlTexture t = new GlTexture();
        t.w = w; t.h = h;
        if (pixels == 0)
        {                    // a size only: the pixels come from glTexSubImage2D
            int n = (int)(w * h);
            for (int i = 0; i < n; i++) t.px.Add(0u);
            g.texs[g.cur_tex] = t;
            return true;
        }
        int bpp = 0, comps = 0;
        if (type == 0x1401)
        {                          // UNSIGNED_BYTE
            if (format == 0x1908) { bpp = 4; comps = 4; }         // RGBA
            else if (format == 0x1907) { bpp = 3; comps = 3; }    // RGB
            else if (format == 0x1909) { bpp = 1; comps = 1; }    // LUMINANCE -> RGBA
            else if (format == 0x1906) { bpp = 1; comps = 0; }    // ALPHA
            else return false;
        }
        else if (type == 0x8363) { bpp = 2; }                  // 565
        else if (type == 0x8033) { bpp = 2; }                  // 4444
        else if (type == 0x8034) { bpp = 2; }                  // 5551
        else return false;
        for (uint y = 0; y < h; y++)
        {
            for (uint x = 0; x < w; x++)
            {
                uint off = y * w * (uint)bpp + x * (uint)bpp;
                uint outv = 0xFF000000u;
                if (type == 0x1401 && comps == 4)
                {
                    uint r = c.mem.read8(pixels + off), gg = c.mem.read8(pixels + off + 1);
                    uint b = c.mem.read8(pixels + off + 2), a = c.mem.read8(pixels + off + 3);
                    outv = (a << 24) | (r << 16) | (gg << 8) | b;   // packed as ARGB
                }
                else if (type == 0x1401 && comps == 3)
                {
                    uint r = c.mem.read8(pixels + off), gg = c.mem.read8(pixels + off + 1), b = c.mem.read8(pixels + off + 2);
                    outv = 0xFF000000u | (r << 16) | (gg << 8) | b;
                }
                else if (type == 0x1401 && comps == 1)
                {
                    uint l = c.mem.read8(pixels + off);
                    outv = 0xFF000000u | (l << 16) | (l << 8) | l;
                }
                else if (type == 0x1401 && comps == 0)
                {
                    uint a = c.mem.read8(pixels + off);
                    outv = a << 24;
                }
                else if (type == 0x8363)
                {
                    uint s = c.mem.read16(pixels + off);
                    uint r = ((s >> 11) & 31) * 255 / 31, gg = ((s >> 5) & 63) * 255 / 63, b = (s & 31) * 255 / 31;
                    outv = 0xFF000000u | (r << 16) | (gg << 8) | b;
                }
                else if (type == 0x8033)
                {
                    uint s = c.mem.read16(pixels + off);
                    uint r = ((s >> 12) & 15) * 255 / 15, gg = ((s >> 8) & 15) * 255 / 15;
                    uint b = ((s >> 4) & 15) * 255 / 15, a = (s & 15) * 255 / 15;
                    outv = (a << 24) | (r << 16) | (gg << 8) | b;
                }
                else if (type == 0x8034)
                {
                    uint s = c.mem.read16(pixels + off);
                    uint r = ((s >> 11) & 31) * 255 / 31, gg = ((s >> 6) & 31) * 255 / 31;
                    uint b = ((s >> 1) & 31) * 255 / 31, a = (s & 1) != 0 ? 255u : 0u;
                    outv = (a << 24) | (r << 16) | (gg << 8) | b;
                }
                t.px.Add(outv);
            }
        }
        // ASTRAL_TEXDUMP=dir: write the first textures as PNG, to see their layout.
        string dir = Environment.GetEnvironmentVariable("ASTRAL_TEXDUMP");
        if (dir != null)
        {
            if (g.cur_tex <= 40)
            {
                int n = (int)(w * h);
                byte[] rgba = new byte[n * 4];
                for (int i = 0; i < t.px.Count && i < n; i++)
                {
                    uint p = t.px[i];
                    rgba[i * 4] = (byte)((p >> 16) & 0xff);
                    rgba[i * 4 + 1] = (byte)((p >> 8) & 0xff);
                    rgba[i * 4 + 2] = (byte)(p & 0xff);
                    rgba[i * 4 + 3] = (byte)((p >> 24) & 0xff);
                }
                string path = dir + "/tex" + g.cur_tex + ".png";
                Png.write(path, rgba, (int)w, (int)h);
            }
        }
        g.texs[g.cur_tex] = t;
        return true;
    }

    internal static void gl_tex_param(GlCtx g, uint pname, uint v)
    {
        switch (pname)
        {
            case 0x2801: g.tex_min = v; break;   // GL_TEXTURE_MIN_FILTER
            case 0x2800: g.tex_mag = v; break;   // GL_TEXTURE_MAG_FILTER
            case 0x2802: g.tex_wrap_s = v; break;
            case 0x2803: g.tex_wrap_t = v; break;
        }
    }
}

public partial class Core
{
    // ---- HLE bindings ---------------------------------------------------------------
    public void install_gl_hle()
    {
        var F = fns;

        F["_glMatrixMode"] = (Core c) =>
        {
            c.gl_ctx.matrix_mode = (int)c.arg(0); c.ret(0);
        };
        F["_glLoadIdentity"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            GlLocal.mat_identity(GlLocal.cur_mat(g)); g.mvp_dirty = true;
            if (GlLocal.gl_dbg()) Console.Error.Write($"GL loadidentity mode={g.matrix_mode:x}\n");
            c.ret(0);
        };
        F["_glTranslatef"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            float[] m = GlLocal.cur_mat(g);
            GlLocal.mat_identity(g.mvp);  // reuse as scratch
            g.mvp[12] = GlLocal.bits_to_float(c.arg(0)); g.mvp[13] = GlLocal.bits_to_float(c.arg(1)); g.mvp[14] = GlLocal.bits_to_float(c.arg(2));
            GlLocal.mat_mul(m, m, g.mvp);
            g.mvp_dirty = true; c.ret(0);
        };
        F["_glScalef"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            float[] m = GlLocal.cur_mat(g);
            GlLocal.mat_identity(g.mvp);
            g.mvp[0] = GlLocal.bits_to_float(c.arg(0)); g.mvp[5] = GlLocal.bits_to_float(c.arg(1)); g.mvp[10] = GlLocal.bits_to_float(c.arg(2));
            GlLocal.mat_mul(m, m, g.mvp);
            g.mvp_dirty = true; c.ret(0);
        };
        F["_glRotatef"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            float deg = GlLocal.bits_to_float(c.arg(0)), x = GlLocal.bits_to_float(c.arg(1)), y = GlLocal.bits_to_float(c.arg(2)), z = GlLocal.bits_to_float(c.arg(3));
            float len = MathF.Sqrt(x * x + y * y + z * z);
            if (len < 1e-6f) { c.ret(0); return; }
            x /= len; y /= len; z /= len;
            float rad = deg * 3.14159265f / 180.0f, sn = MathF.Sin(rad), cs = MathF.Cos(rad), ic = 1 - cs;
            float[] r = { x * x * ic + cs, y * x * ic + z * sn, z * x * ic - y * sn, 0,
                          x * y * ic - z * sn, y * y * ic + cs, z * y * ic + x * sn, 0,
                          x * z * ic + y * sn, y * z * ic - x * sn, z * z * ic + cs, 0,
                          0, 0, 0, 1 };
            float[] m = GlLocal.cur_mat(g);
            // GL post-multiplies: the rotation acts on the incoming vertices first.
            GlLocal.mat_mul(g.mvp, m, r);
            Array.Copy(g.mvp, m, 16);
            g.mvp_dirty = true; c.ret(0);
        };
        F["_glOrthof"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            float l = GlLocal.bits_to_float(c.arg(0)), r = GlLocal.bits_to_float(c.arg(1)), b = GlLocal.bits_to_float(c.arg(2));
            float t = GlLocal.bits_to_float(c.arg(3)), n = GlLocal.bits_to_float(c.arg(4)), f = GlLocal.bits_to_float(c.arg(5));
            float[] m = new float[16];
            m[0] = 2 / (r - l); m[5] = 2 / (t - b); m[10] = -2 / (f - n);
            m[12] = -(r + l) / (r - l); m[13] = -(t + b) / (t - b); m[14] = -(f + n) / (f - n); m[15] = 1;
            float[] cm = GlLocal.cur_mat(g);
            Array.Copy(m, cm, 16);      // glOrthof sets the matrix, it does not multiply
            g.mvp_dirty = true;
            if (GlLocal.gl_dbg())
                Console.Error.Write($"GL ortho l={l:F2} r={r:F2} b={b:F2} t={t:F2} n={n:F2} f={f:F2} -> mode {g.matrix_mode:x} m0={cm[0]:F3} m5={cm[5]:F3} m15={cm[15]:F3}\n");
            c.ret(0);
        };
        F["_glFrustumf"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            float l = GlLocal.bits_to_float(c.arg(0)), r = GlLocal.bits_to_float(c.arg(1)), b = GlLocal.bits_to_float(c.arg(2));
            float t = GlLocal.bits_to_float(c.arg(3)), n = GlLocal.bits_to_float(c.arg(4)), f = GlLocal.bits_to_float(c.arg(5));
            float[] m = new float[16];
            m[0] = 2 * n / (r - l); m[5] = 2 * n / (t - b); m[8] = (r + l) / (r - l);
            m[9] = (t + b) / (t - b); m[10] = -(f + n) / (f - n); m[11] = -1; m[14] = -2 * f * n / (f - n);
            float[] cm = GlLocal.cur_mat(g);
            Array.Copy(m, cm, 16);      // glFrustumf sets the matrix too
            g.mvp_dirty = true;
            if (GlLocal.gl_dbg()) Console.Error.Write($"GL frustum -> mode {g.matrix_mode:x} m11={cm[11]:F3}\n");
            c.ret(0);
        };
        F["_glMultMatrixf"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            float[] m = new float[16];
            for (int i = 0; i < 16; i++) m[i] = GlLocal.bits_to_float(c.mem.read32(c.arg(0) + (uint)(i * 4)));
            float[] cm = GlLocal.cur_mat(g);
            GlLocal.mat_mul(g.mvp, cm, m);          // GL post-multiplies: cm = cm * m
            Array.Copy(g.mvp, cm, 16);
            g.mvp_dirty = true; c.ret(0);
        };
        F["_glLoadMatrixf"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            float[] cm = GlLocal.cur_mat(g);
            for (int i = 0; i < 16; i++) cm[i] = GlLocal.bits_to_float(c.mem.read32(c.arg(0) + (uint)(i * 4)));
            g.mvp_dirty = true;
            if (GlLocal.gl_dbg())
            {
                var sb = new StringBuilder();
                sb.Append($"GL loadmatrix mode={g.matrix_mode:x} src={c.arg(0):x8} last={c.last_imp} m:");
                for (int i = 0; i < 16; i++) sb.Append($" {cm[i]:F3}");
                sb.Append('\n');
                Console.Error.Write(sb.ToString());
            }
            c.ret(0);
        };
        F["_glScissor"] = (Core c) =>   // fill_tri clips against this box when the test is on
        {
            GlCtx g = c.gl_ctx;
            g.scissor_box[0] = c.arg(0); g.scissor_box[1] = c.arg(1);
            g.scissor_box[2] = c.arg(2); g.scissor_box[3] = c.arg(3);
            if (GlLocal.gl_dbg()) Console.Error.Write($"GL scissor {g.scissor_box[0]},{g.scissor_box[1]} {g.scissor_box[2]}x{g.scissor_box[3]}\n");
            c.ret(0);
        };
        F["_glPushMatrix"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            List<float> st = g.matrix_mode == 0x1701 ? g.stack_proj : g.matrix_mode == 0x1702 ? g.stack_tx : g.stack_mv;
            if (st.Count < 16 * 32)
            {
                float[] cm = GlLocal.cur_mat(g);
                for (int i = 0; i < 16; i++) st.Add(cm[i]);
            }
            c.ret(0);
        };
        F["_glPopMatrix"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            List<float> st = g.matrix_mode == 0x1701 ? g.stack_proj : g.matrix_mode == 0x1702 ? g.stack_tx : g.stack_mv;
            if (st.Count >= 64)
            {
                float[] cm = GlLocal.cur_mat(g);
                int n = st.Count;
                for (int i = 0; i < 16; i++) cm[i] = st[n - 16 + i];
                st.RemoveRange(st.Count - 16, 16);
                g.mvp_dirty = true;
            }
            c.ret(0);
        };
        F["_glViewport"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            g.viewport[0] = c.arg(0); g.viewport[1] = c.arg(1); g.viewport[2] = c.arg(2); g.viewport[3] = c.arg(3);
            // A view with no size yet must not blank the whole frame: use the screen.
            if (g.viewport[2] == 0 || g.viewport[3] == 0) { g.viewport[2] = c.ui_fb_w; g.viewport[3] = c.ui_fb_h; }
            g.resize_fb(g.viewport[2], g.viewport[3]);
            if (GlLocal.gl_dbg()) Console.Error.Write($"GL viewport {g.viewport[0]} {g.viewport[1]} {g.viewport[2]} {g.viewport[3]} -> fb {g.fb_w}x{g.fb_h}\n");
            c.ret(0);
        };
        F["_glClearColor"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            g.clear_color[0] = GlLocal.bits_to_float(c.arg(0)); g.clear_color[1] = GlLocal.bits_to_float(c.arg(1));
            g.clear_color[2] = GlLocal.bits_to_float(c.arg(2)); g.clear_color[3] = GlLocal.bits_to_float(c.arg(3));
            c.ret(0);
        };
        F["_glClear"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            if ((c.arg(0) & 0x4000) != 0)
            {
                uint col = ((uint)(g.clear_color[3] * 255) << 24) | ((uint)(g.clear_color[2] * 255) << 16) |
                           ((uint)(g.clear_color[1] * 255) << 8) | (uint)(g.clear_color[0] * 255);
                int n = (int)(g.fb_w * g.fb_h);
                for (int i = 0; i < n && i < g.fb.Count; i++) g.fb[i] = col;
                if (GlLocal.gl_dbg()) Console.Error.Write($"GL clear col={col:x8} fb={g.fb_w}x{g.fb_h} draws={c.gl_draws}\n");
            }
            c.ret(0);
        };
        F["_glColor4f"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            g.cur_color[0] = GlLocal.bits_to_float(c.arg(0)); g.cur_color[1] = GlLocal.bits_to_float(c.arg(1));
            g.cur_color[2] = GlLocal.bits_to_float(c.arg(2)); g.cur_color[3] = GlLocal.bits_to_float(c.arg(3));
            c.ret(0);
        };
        F["_glColor4ub"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            uint v = c.arg(0);
            g.cur_color[0] = (v & 255) / 255.0f; g.cur_color[1] = ((v >> 8) & 255) / 255.0f;
            g.cur_color[2] = ((v >> 16) & 255) / 255.0f; g.cur_color[3] = ((v >> 24) & 255) / 255.0f;
            c.ret(0);
        };
        F["_glEnable"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            switch (c.arg(0))
            {
                case 0x0DE1: g.tex2d = true; break;
                case 0x0BE2: g.blend = true; break;
                case 0x0BD1: g.depth_test = true; break;
                case 0x0C11: g.scissor = true; break;
                case 0x0BC0: g.alpha_test = true; break;
                case 0x8074: g.vertex_en = true; break;
                case 0x8075: g.normal_en = true; break;
                case 0x8076: g.color_en = true; break;
                case 0x8078: g.texcoord_en = true; break;
            }
            c.ret(0);
        };
        F["_glDisable"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            switch (c.arg(0))
            {
                case 0x0DE1: g.tex2d = false; break;
                case 0x0BE2: g.blend = false; break;
                case 0x0BD1: g.depth_test = false; break;
                case 0x0C11: g.scissor = false; break;
                case 0x0BC0: g.alpha_test = false; break;
                case 0x8074: g.vertex_en = false; break;
                case 0x8075: g.normal_en = false; break;
                case 0x8076: g.color_en = false; break;
                case 0x8078: g.texcoord_en = false; break;
            }
            c.ret(0);
        };
        F["_glEnableClientState"] = F["_glEnable"];
        F["_glDisableClientState"] = F["_glDisable"];
        F["_glBlendFunc"] = (Core c) => { c.gl_ctx.blend_src = c.arg(0); c.gl_ctx.blend_dst = c.arg(1); c.ret(0); };
        F["_glBindTexture"] = (Core c) =>
        {
            if (GlLocal.gl_dbg()) Console.Error.Write($"GL bindtex t={c.arg(0):x} id={c.arg(1)}\n");
            c.gl_ctx.cur_tex = c.arg(1);
            c.ret(0);
        };
        F["_glTexParameteri"] = (Core c) => { GlLocal.gl_tex_param(c.gl_ctx, c.arg(1), c.arg(2)); c.ret(0); };
        F["_glTexParameterf"] = F["_glTexParameteri"];
        F["_glTexEnvi"] = (Core c) => { if (c.arg(1) == 0x1C00) c.gl_ctx.tex_env_mode = c.arg(2); c.ret(0); };
        F["_glTexEnvf"] = F["_glTexEnvi"];
        F["_glTexEnvfv"] = (Core c) =>
        {
            if (c.arg(1) == 0x1C01)
                for (int i = 0; i < 4; i++) c.gl_ctx.tex_env_color[i] = GlLocal.bits_to_float(c.mem.read32(c.arg(2) + (uint)(i * 4)));
            c.ret(0);
        };
        F["_glPixelStorei"] = (Core c) => { c.ret(0); };
        F["_glVertexPointer"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            g.vsize = (byte)c.arg(0); g.vtype = c.arg(1); g.va_stride = c.arg(2); g.va_vertex = c.arg(3);
            c.ret(0);
        };
        F["_glTexCoordPointer"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            g.tsize = (byte)c.arg(0); g.ttype = c.arg(1); g.ta_stride = c.arg(2); g.va_texcoord = c.arg(3);
            c.ret(0);
        };
        F["_glColorPointer"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            g.csize = (byte)c.arg(0); g.ctype = c.arg(1); g.ca_stride = c.arg(2); g.va_color = c.arg(3);
            c.ret(0);
        };
        F["_glNormalPointer"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            g.ntype = c.arg(1); g.na_stride = c.arg(2); g.va_normal = c.arg(3);
            c.ret(0);
        };
        F["_glDrawArrays"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            c.gl_draws++;
            int mode = (int)c.arg(0), first = (int)c.arg(1), count = (int)c.arg(2);
            if (count > 0 && count < 65536)
            {
                List<GlLocal.Vtx> vs = new List<GlLocal.Vtx>();
                if (GlLocal.gather_vertices(g, c, first, count, vs)) GlLocal.draw_mode(g, mode, vs);
                if (GlLocal.gl_dbg())
                {
                    var sb = new StringBuilder();
                    sb.Append($"GL draw mode={mode} count={count} verts={vs.Count} tex2d={(g.tex2d ? 1 : 0)} ntex={g.texs.Count} cur={g.cur_tex}\n");
                    for (int i = 0; i < vs.Count && i < 6; i++)
                        sb.Append($"   v{i} xy={vs[i].x:F2},{vs[i].y:F2} uv={vs[i].u:F4},{vs[i].v:F4} rgba={vs[i].r:F2},{vs[i].g:F2},{vs[i].b:F2},{vs[i].a:F2}\n");
                    Console.Error.Write(sb.ToString());
                }
                g.draw_calls++;
            }
            c.ret(0);
        };
        F["_glDrawElements"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            int mode = (int)c.arg(0), count = (int)c.arg(1);
            uint type = c.arg(2), idxp = c.arg(3);
            if (count > 0 && count < 65536)
            {
                List<GlLocal.Vtx> raw = new List<GlLocal.Vtx>();
                if (GlLocal.gather_vertices(g, c, 0, count, raw))
                {   // indices index into all arrays from 0
                    List<GlLocal.Vtx> vs = new List<GlLocal.Vtx>();
                    for (int i = 0; i < count; i++)
                    {
                        uint idx = type == 0x1403 ? (uint)c.mem.read16(idxp + (uint)(i * 2)) : (uint)c.mem.read8(idxp + (uint)i);
                        if (idx < (uint)raw.Count) vs.Add(raw[(int)idx]);
                    }
                    GlLocal.draw_mode(g, mode, vs);
                }
                g.draw_calls++;
            }
            c.ret(0);
        };
        F["_glTexImage2D"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            c.gl_teximgs++;
            // target, level, internal, w, h, border, format, type, pixels
            uint w = c.arg(3), h = c.arg(4), format = c.arg(6), type = c.arg(7), px = c.arg(8);
            bool ok = false;
            if (w != 0 && h != 0 && w <= 4096 && h <= 4096) ok = GlLocal.upload_texture(c, g, c.arg(0), w, h, format, type, px);
            if (GlLocal.gl_dbg())
            {
                Console.Error.Write($"GL teximage args: t={c.arg(0):x} lvl={c.arg(1)} ifmt={c.arg(2):x} {w}x{h} b={c.arg(5)} fmt={format:x} type={type:x} px={px:x8} ok={(ok ? 1 : 0)} id={g.cur_tex}\n");
            }
            c.ret(0);
        };
        // Render targets: log them until the core carries a real one.
        foreach (string n in new[] { "_glBindFramebufferOES", "_glFramebufferTexture2DOES", "_glBindRenderbufferOES",
                                     "_glRenderbufferStorageOES", "_glFramebufferRenderbufferOES", "_glDeleteFramebuffersOES" })
            F[n] = (Core c) =>
            {
                if (GlLocal.gl_dbg()) Console.Error.Write($"GL target call {c.arg(0)} {c.arg(1)} {c.arg(2)} {c.arg(3)}\n");
                c.ret(0);
            };
        F["_glCompressedTexImage2D"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            // target, level, format, w, h, border, imageSize, data
            // PVRTC (0x8C00..0x8C03) is decoded here; only level 0 is drawn, so the
            // mip levels that follow it are skipped. Other formats stay empty.
            uint target = c.arg(0), level = c.arg(1), fmt = c.arg(2), w = c.arg(3), h = c.arg(4);
            uint isize = c.arg(6), data = c.arg(7);
            bool two_bit = fmt == 0x8C01 || fmt == 0x8C03;
            bool ok = false;
            if (target == 0x0DE1 && level == 0 && data != 0 && w != 0 && h != 0 && w <= 4096 && h <= 4096 && fmt >= 0x8C00 && fmt <= 0x8C03)
            {
                uint need = two_bit ? (w * h / 4) : (w * h / 2);
                if (isize >= need)
                {
                    byte[] src = new byte[need];
                    for (uint i = 0; i < need; i++) src[i] = c.mem.read8(data + i);
                    List<uint> px = Pvrtc.decompress(src, w, h, two_bit);
                    if (px.Count != 0)
                    {
                        GlTexture t = new GlTexture();
                        t.w = w; t.h = h;
                        t.px = px;
                        g.texs[g.cur_tex] = t;
                        ok = true;
                    }
                }
            }
            if (GlLocal.gl_dbg()) Console.Error.Write($"GL compressed {w}x{h} lvl={level} fmt={fmt:x} size={isize} data={data:x8} ok={(ok ? 1 : 0)} id={g.cur_tex}\n");
            c.ret(0);
        };
        F["_glCopyTexImage2D"] = (Core c) => { c.ret(0); };
        F["_glDeleteTextures"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            uint n = c.arg(0), p = c.arg(1);
            for (uint i = 0; i < n && i < 64; i++) g.texs.Remove(c.mem.read32(p + i * 4));
            c.ret(0);
        };
        F["_glGenTextures"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            uint n = c.arg(0), p = c.arg(1);
            for (uint i = 0; i < n && i < 64; i++) { c.mem.write32(p + i * 4, g.next_tex_id); g.next_tex_id++; }
            c.ret(0);
        };
        F["_glIsTexture"] = (Core c) => { c.ret((uint)(c.gl_ctx.texs.ContainsKey(c.arg(0)) ? 1 : 0)); };
        F["_glReadPixels"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            int x = (int)c.arg(0), y = (int)c.arg(1), w = (int)c.arg(2), h = (int)c.arg(3);
            uint fmt = c.arg(4), type = c.arg(5), buf = c.arg(6);
            if (fmt == 0x1908 && type == 0x1401 && w > 0 && h > 0)
            {
                for (int j = 0; j < h; j++)
                {
                    int fy = (int)g.fb_h - 1 - (y + j);
                    for (int i = 0; i < w; i++)
                    {
                        uint col = (x + i < 0 || x + i >= (int)g.fb_w || fy < 0 || fy >= (int)g.fb_h) ? 0u : g.fb[fy * (int)g.fb_w + x + i];
                        c.mem.write8(buf + (uint)((j * w + i) * 4), (byte)(col & 255));
                        c.mem.write8(buf + (uint)((j * w + i) * 4) + 1, (byte)((col >> 8) & 255));
                        c.mem.write8(buf + (uint)((j * w + i) * 4) + 2, (byte)((col >> 16) & 255));
                        c.mem.write8(buf + (uint)((j * w + i) * 4) + 3, (byte)((col >> 24) & 255));
                    }
                }
            }
            c.ret(0);
        };
        F["_glTexSubImage2D"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            // target, level, xoffset, yoffset, width, height, format, type, pixels
            uint target = c.arg(0), xo = c.arg(2), yo = c.arg(3), w = c.arg(4), h = c.arg(5);
            uint format = c.arg(6), type = c.arg(7), src = c.arg(8);
            bool found = g.texs.TryGetValue(g.cur_tex, out GlTexture t);
            int bpp = GlLocal.texel_bytes(format, type);
            if (GlLocal.gl_dbg())
                Console.Error.Write($"GL texsub call t={target:x} lvl={c.arg(1)} at {xo},{yo} {w}x{h} fmt={format:x} type={type:x} src={src:x8} cur={g.cur_tex} found={(found ? 1 : 0)}\n");
            if (target == 0x0DE1 && src != 0 && bpp != 0 && found)
            {
                for (uint y = 0; y < h; y++)
                {
                    uint dy = yo + y;
                    if (dy >= t.h) break;
                    for (uint x = 0; x < w; x++)
                    {
                        uint dx = xo + x;
                        if (dx >= t.w) continue;
                        t.px[(int)(dy * t.w + dx)] = GlLocal.read_texel(c, format, type, src + (y * w + x) * (uint)bpp);
                    }
                }
                if (GlLocal.gl_dbg()) Console.Error.Write($"GL texsub {w}x{h} at {xo},{yo} fmt={format:x} into {t.w}x{t.h} id={g.cur_tex}\n");
            }
            c.ret(0);
        };
        F["_glGetError"] = (Core c) => { c.ret(0); };
        F["_glCheckFramebufferStatusOES"] = (Core c) => { c.ret(0x8CD5); };   // GL_FRAMEBUFFER_COMPLETE_OES
        F["_glGetString"] = (Core c) =>
        {
            uint name = c.arg(0);
            string s = name == 0x1F02 ? "OpenGL ES-CM 1.1" : name == 0x1F01 ? "AstralHLE" : "1.1";
            c.ret(c.alloc_cstr(s));
        };
        F["_glGetIntegerv"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            switch (c.arg(0))
            {
                case 0x0DFA: c.mem.write32(c.arg(1), g.viewport[2]); break;   // GL_VIEWPORT w
                case 0x0D55: c.mem.write32(c.arg(1), 1); break;                        // GL_MAX_TEXTURE_UNITS
                case 0x0D33: c.mem.write32(c.arg(1), 2048); break;                     // GL_MAX_TEXTURE_SIZE
                case 0x84E8: c.mem.write32(c.arg(1), 2048); break;                     // GL_MAX_RENDERBUFFER_SIZE_OES
                case 0x84E2: c.mem.write32(c.arg(1), 8); break;                        // GL_MAX_TEXTURE_UNITS
                case 0x0D3A: c.mem.write32(c.arg(1), 2048); c.mem.write32(c.arg(1) + 4, 2048); break;  // GL_MAX_VIEWPORT_DIMS
                case 0x0BA2:                                                            // GL_VIEWPORT
                    for (int i = 0; i < 4; i++) c.mem.write32(c.arg(1) + (uint)(i * 4), g.viewport[i]);
                    break;
                default: c.mem.write32(c.arg(1), 0); break;
            }
            c.ret(0);
        };
        F["_glGetFloatv"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            // Return the matrix the caller named, not the one the mode points at: a
            // game reads the projection back, edits it and loads it again, and a zero
            // answer there leaves nothing on screen.
            float[] m = null;
            switch (c.arg(0))
            {
                case 0x0BA6: m = g.model; break;   // GL_MODELVIEW_MATRIX
                case 0x0BA7: m = g.proj; break;    // GL_PROJECTION_MATRIX
                case 0x0BA8: m = g.texm; break;    // GL_TEXTURE_MATRIX
                default: break;
            }
            if (m != null) { for (int i = 0; i < 16; i++) c.mem.write32(c.arg(1) + (uint)(i * 4), GlLocal.float_to_bits(m[i])); }
            else if (c.arg(0) == 0x0BA2) { for (int i = 0; i < 4; i++) c.mem.write32(c.arg(1) + (uint)(i * 4), g.viewport[i]); }  // GL_VIEWPORT
            else if (c.arg(0) == 0x0B73) { c.mem.write32(c.arg(1), GlLocal.float_to_bits(1.0f)); }   // GL_LINE_WIDTH
            else if (c.arg(0) == 0x0B22) { c.mem.write32(c.arg(1), 0); c.mem.write32(c.arg(1) + 4, 0); }  // GL_DEPTH_RANGE
            if (GlLocal.gl_dbg()) Console.Error.Write($"GL getfloatv {c.arg(0):x}\n");
            c.ret(0);
        };
        F["_glGetBooleanv"] = (Core c) => { c.mem.write8(c.arg(1), 0); c.ret(0); };
        F["_glGetTexParameteri"] = (Core c) =>
        {
            uint v = 0;
            if (c.arg(1) == 0x2801 || c.arg(1) == 0x2800) v = 0x2601;
            else if (c.arg(1) == 0x2802 || c.arg(1) == 0x2803) v = 0x812F;
            c.mem.write32(c.arg(2), v); c.ret(0);
        };
        F["_glGetTexParameteriv"] = F["_glGetTexParameteri"];
        F["_glGetTexParameterfv"] = (Core c) => { F["_glGetTexParameteri"](c); c.ret(0); };
        F["_glGetTexEnviv"] = (Core c) => { c.mem.write32(c.arg(2), c.gl_ctx.tex_env_mode); c.ret(0); };
        F["_glGetRenderbufferParameterivOES"] = (Core c) =>
        {
            GlCtx g = c.gl_ctx;
            // GL_RENDERBUFFER_WIDTH_OES 0x8D42, GL_RENDERBUFFER_HEIGHT_OES 0x8D43.
            uint v = c.arg(1) == 0x8D43 ? g.fb_h : g.fb_w;
            c.mem.write32(c.arg(2), v); c.ret(0);
        };
        F["_glRenderbufferStorageOES"] = (Core c) =>
        {
            if (c.arg(2) != 0 && c.arg(3) != 0) c.gl_ctx.resize_fb(c.arg(2), c.arg(3));
            c.ret(0);
        };
        F["_glGetFramebufferAttachmentParameterivOES"] = (Core c) => { c.mem.write32(c.arg(3), 0); c.ret(0); };
        F["_glGetProgramiv"] = (Core c) => { c.mem.write32(c.arg(2), 1); c.ret(0); };
        F["_glGetShaderiv"] = (Core c) => { c.mem.write32(c.arg(2), 1); c.ret(0); };
        F["_glActiveTexture"] = (Core c) => { c.gl_ctx.active_texture = c.arg(0); c.ret(0); };
        F["_glClientActiveTexture"] = (Core c) => { c.ret(0); };

        // everything else (buffer objects, shaders, fixed-function lighting, hints) is a no-op
        foreach (string n in new[] { "_glAlphaFunc", "_glAttachShader", "_glBindAttribLocation", "_glBindBuffer",
                                      "_glBindFramebufferOES", "_glBindRenderbufferOES", "_glBufferData", "_glBufferSubData",
                                      "_glClearDepthf", "_glClearStencil", "_glClipPlanef", "_glColorMask", "_glColorPointer",
                                      "_glCompileShader", "_glCreateProgram", "_glCreateShader", "_glCullFace",
                                      "_glDeleteBuffers", "_glDeleteFramebuffersOES", "_glDeleteRenderbuffersOES",
                                      "_glDeleteShader", "_glDepthFunc", "_glDepthMask", "_glDepthRangef", "_glDetachShader",
                                      "_glFramebufferRenderbufferOES", "_glFrontFace", "_glGenerateMipmapOES", "_glGetBufferParameteriv",
                                      "_glGetClipPlanef", "_glGetProgramInfoLog", "_glGetShaderInfoLog", "_glGetShaderPrecisionFormat",
                                      "_glGetShaderSource", "_glHint", "_glLightModelf", "_glLightModelfv", "_glLightf", "_glLightfv",
                                      "_glLineWidth", "_glLinkProgram", "_glMaterialf", "_glMaterialfv", "_glPointParameterf",
                                      "_glPointParameterfv", "_glPointSize", "_glPolygonOffset", "_glReleaseShaderCompiler",
                                      "_glSampleCoverage", "_glShaderBinary", "_glShaderSource",
                                      "_glStencilFunc", "_glStencilMask", "_glStencilOp", "_glUniform1f", "_glUniform1i",
                                      "_glUniform2f", "_glUniform3f", "_glUniform4f", "_glUniformMatrix4fv", "_glUseProgram",
                                      "_glValidateProgram", "_glVertexAttribPointer", "_glFinish", "_glFlush", "_glGenBuffers",
                                      "_glGenFramebuffersOES", "_glGenRenderbuffersOES" })
            F[n] = (Core c) => { c.ret(0); };
    }

    public bool gl_dump_png(string path)
    {
        if (gl_ctx == null) return false;
        GlCtx g = gl_ctx;
        if (g.fb.Count == 0) return false;
        if (GlLocal.gl_dbg())
        {
            SortedDictionary<uint, uint> hist = new SortedDictionary<uint, uint>();
            foreach (uint px in g.fb) { hist.TryGetValue(px, out uint cnt); hist[px] = cnt + 1; }
            var sb = new StringBuilder();
            sb.Append($"GL dump fb={g.fb_w}x{g.fb_h} colours={hist.Count} top:");
            int n = 0;
            foreach (var kv in hist) { sb.Append($" {kv.Key:x8}:{kv.Value}"); if (++n >= 4) break; }
            sb.Append('\n');
            Console.Error.Write(sb.ToString());
        }
        byte[] tmp = new byte[(int)(g.fb_w * g.fb_h * 4)];
        for (uint y = 0; y < g.fb_h; y++)
        {
            int rowbase = (int)(g.fb_h - 1 - y) * (int)g.fb_w;   // GL origin is bottom-left
            for (uint x = 0; x < g.fb_w; x++)
            {
                uint px = g.fb[rowbase + (int)x];
                int d = (int)((y * g.fb_w + x) * 4);
                tmp[d] = (byte)((px >> 16) & 255); tmp[d + 1] = (byte)((px >> 8) & 255);
                tmp[d + 2] = (byte)(px & 255); tmp[d + 3] = (byte)((px >> 24) & 255);
            }
        }
        return Png.write(path, tmp, (int)g.fb_w, (int)g.fb_h);
    }
}
