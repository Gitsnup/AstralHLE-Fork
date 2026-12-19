// AstralHLE core: software OpenGL ES 1.1 (fixed-function subset) + HLE bindings.
#include "gles.h"
#include "core.h"

#define STB_IMAGE_WRITE_IMPLEMENTATION
#define STBI_ONLY_PNG
#include "stb_image_write.h"
#include <algorithm>
#include <cmath>
#include <cstring>

namespace astral {

static inline float bits_to_float(uint32_t b) { float f; memcpy(&f, &b, 4); return f; }
// ASTRAL_GLDBG=1 prints the calls that shape a frame, so an empty picture can
// be traced to the call that lost it.
static bool gl_dbg() { static const bool on = getenv("ASTRAL_GLDBG") != nullptr; return on; }
static inline uint32_t float_to_bits(float f) { uint32_t b; memcpy(&b, &f, 4); return b; }

static void mat_identity(float* m) {
  memset(m, 0, 64);
  m[0] = m[5] = m[10] = m[15] = 1.0f;
}
static void mat_mul(float* out, const float* a, const float* b) {
  float rr[16];
  for (int c = 0; c < 4; c++)
    for (int rw = 0; rw < 4; rw++) {
      float s = 0;
      for (int k = 0; k < 4; k++) s += a[k * 4 + rw] * b[c * 4 + k];
      rr[c * 4 + rw] = s;
    }
  memcpy(out, rr, 64);
}

GlCtx* gl_ctx_create() {
  GlCtx* g = new GlCtx;
  mat_identity(g->model);
  mat_identity(g->proj);
  mat_identity(g->texm);
  mat_identity(g->mvp);
  g->fb.assign((size_t)g->fb_w * g->fb_h, 0xFF000000u);
  return g;
}
void gl_ctx_destroy(GlCtx* ctx) { delete ctx; }

void GlCtx::resize_fb(uint32_t w, uint32_t h) {
  if (w && h && (w != fb_w || h != fb_h)) {
    fb_w = w; fb_h = h;
    fb.assign((size_t)w * h, 0xFF000000u);
  }
}
void GlCtx::update_mvp() {
  if (!mvp_dirty) return;
  mat_mul(mvp, proj, model);
  mvp_dirty = false;
}

// Returns the matrix that GL commands currently target. Call it with the
// context reference itself: a lambdas that closed over this loop-local helper
// would dangle once install_gl_hle() returns.
static float* cur_mat(GlCtx& g) {
  return g.matrix_mode == 0x1701 ? g.proj : g.matrix_mode == 0x1702 ? g.texm : g.model;
}

// ---- vertex attribute readers -------------------------------------------------
static size_t type_size(uint32_t t) {
  switch (t) {
    case 0x1406: case 0x140C: return 4;      // FLOAT, FIXED
    case 0x1403: case 0x1402: return 2;      // USHORT, SHORT
    default: return 1;                        // UNSIGNED_BYTE and friends
  }
}
static float read_comp(Core& c, uint32_t type, uint32_t addr) {
  switch (type) {
    case 0x1406: return bits_to_float(c.mem.read32(addr));
    case 0x140C: return (int32_t)c.mem.read32(addr) / 65536.0f;
    case 0x1403: return c.mem.read16(addr);
    case 0x1402: return (int16_t)c.mem.read16(addr);
    default:    return c.mem.read8(addr) / 255.0f;
  }
}

static uint32_t blend_factor(uint32_t f, uint32_t dstc, uint32_t srcc, float sa) {
  switch (f) {
    case 0: return 0;
    case 1: return 0xFFFFFFFF;
    case 0x300: return dstc;
    case 0x301: return 0xFFFFFFFF - dstc;
    case 0x306: return srcc;
    case 0x307: return 0xFFFFFFFF - srcc;
    case 0x302: { uint8_t a = (uint8_t)(sa * 255.0f + 0.5f); return (a << 24) | (a << 16) | (a << 8) | a; }
    case 0x303: { uint8_t a = (uint8_t)((1.0f - sa) * 255.0f + 0.5f); return (a << 24) | (a << 16) | (a << 8) | a; }
    case 0x304: { uint8_t a = dstc >> 24; return (a << 24) | (a << 16) | (a << 8) | a; }
    case 0x305: { uint8_t a = 255 - (dstc >> 24); return (a << 24) | (a << 16) | (a << 8) | a; }
    default: return 0xFFFFFFFF;
  }
}

struct Vtx { float x, y, z, w; float u, v; float r, g, b, a; };

static uint32_t sample_tex(const GlTexture& t, float u, float v, bool linear, bool repeat_s, bool repeat_t) {
  float fx = u * t.w - 0.5f, fy = v * t.h - 0.5f;
  int x0 = (int)floorf(fx), y0 = (int)floorf(fy);
  if (!linear) {
    if (repeat_s) x0 = ((x0 % (int)t.w) + t.w) % t.w;
    else x0 = x0 < 0 ? 0 : x0 >= (int)t.w ? (int)t.w - 1 : x0;
    if (repeat_t) y0 = ((y0 % (int)t.h) + t.h) % t.h;
    else y0 = y0 < 0 ? 0 : y0 >= (int)t.h ? (int)t.h - 1 : y0;
    return t.px[(size_t)y0 * t.w + x0];
  }
  float tx = fx - x0, ty = fy - y0;
  int x1 = x0 + 1, y1 = y0 + 1;
  auto wrap = [repeat_s, repeat_t](int v, int max, bool rep) {
    return rep ? ((v % max) + max) % max : v < 0 ? 0 : v >= max ? max - 1 : v;
  };
  x0 = wrap(x0, t.w, repeat_s); x1 = wrap(x1, t.w, repeat_s);
  y0 = wrap(y0, t.h, repeat_t); y1 = wrap(y1, t.h, repeat_t);
  uint32_t c00 = t.px[(size_t)y0 * t.w + x0], c10 = t.px[(size_t)y0 * t.w + x1];
  uint32_t c01 = t.px[(size_t)y1 * t.w + x0], c11 = t.px[(size_t)y1 * t.w + x1];
  uint32_t out = 0;
  for (int ch = 0; ch < 4; ch++) {
    int shift = (3 - ch) * 8;
    float a = ((c00 >> shift) & 255) * (1 - tx) * (1 - ty) + ((c10 >> shift) & 255) * tx * (1 - ty) +
              ((c01 >> shift) & 255) * (1 - tx) * ty + ((c11 >> shift) & 255) * tx * ty;
    uint32_t val = (uint32_t)(a + 0.5f);
    if (val > 255) val = 255;
    out |= val << shift;
  }
  return out;
}

static void put_pixel(GlCtx& g, int x, int y, uint32_t col) {
  if (x < 0 || y < 0 || x >= (int)g.fb_w || y >= (int)g.fb_h) return;
  if (g.scissor) {
    int sx = g.scissor_box[0], sy = g.fb_h - g.scissor_box[1] - g.scissor_box[3];
    if (x < sx || y < sy || x >= sx + (int)g.scissor_box[2] || y >= sy + (int)g.scissor_box[3]) return;
  }
  uint32_t& dst = g.fb[(size_t)y * g.fb_w + x];
  if (!g.blend) { dst = col; return; }
  float sa = ((col >> 24) & 255) / 255.0f;
  uint32_t f1 = blend_factor(g.blend_src, dst, col, sa);
  uint32_t f2 = blend_factor(g.blend_dst, dst, col, sa);
  uint32_t out = 0;
  for (int ch = 0; ch < 4; ch++) {
    int shift = (3 - ch) * 8;
    uint32_t val = (((col >> shift) & 255) * ((f1 >> shift) & 255) + ((dst >> shift) & 255) * ((f2 >> shift) & 255)) / 255;
    if (val > 255) val = 255;
    out |= val << shift;
  }
  dst = out;
}

static void draw_span(GlCtx& g, float x0, float y0, float x1, float y1, const Vtx& a, const Vtx& b, const GlTexture* tex) {
  // screen-space lerp of the fragment attrs along the segment; good enough for UI quads
  float len = hypotf(x1 - x0, y1 - y0);
  if (len > 4000) return;
  int steps = (int)len + 1;
  for (int i = 0; i <= steps; i++) {
    float t = (float)i / steps;
    float u = a.u + (b.u - a.u) * t, v = a.v + (b.v - a.v) * t;
    float cr = a.r + (b.r - a.r) * t, cg = a.g + (b.g - a.g) * t;
    float cb = a.b + (b.b - a.b) * t, ca = a.a + (b.a - a.a) * t;
    uint32_t col = 0xFF000000u;
    if (tex) {
      uint32_t tc = sample_tex(*tex, u, v, g.tex_mag == 0x2601, g.tex_wrap_s == 0x2901, g.tex_wrap_t == 0x2901);
      if (g.tex_env_mode == 0x2100) {  // GL_REPLACE
        col = tc;
      } else if (g.tex_env_mode == 0x1C01) {  // GL_MODULATE
        uint32_t out = 0;
        for (int ch = 0; ch < 4; ch++) {
          int shift = (3 - ch) * 8;
          uint32_t val = (uint32_t)((((tc >> shift) & 255) * (uint32_t)(cr * 255) / 255) + 0.5f);
          if (val > 255) val = 255;
          out |= val << shift;
        }
        col = out;
      } else col = tc;
      float ta = ((tc >> 24) & 255) / 255.0f;
      cr *= ta; cg *= ta; cb *= ta; ca *= ta;
      col &= 0x00FFFFFF;
    }
    col |= ((uint32_t)(ca * 255 + 0.5f) << 24);
    put_pixel(g, (int)(x0 + (x1 - x0) * t), (int)(y0 + (y1 - y0) * t), col);
  }
}

static void shade(GlCtx& g, Vtx& p, const GlTexture* tex) {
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
  (void)tex;
}

// Exact integer divide by 255 (for values up to 65535).
static inline uint32_t div255(uint32_t v) { v += 1; return (v + (v >> 8)) >> 8; }

// Nearest and linear texture reads in integer math. The triangle filler below
// runs this once per pixel, so it must not allocate, divide or loop.
static inline int wrap_texel(int v, int max, bool rep) {
  if (!rep) return v < 0 ? 0 : v >= max ? max - 1 : v;
  int m = v % max;
  return m < 0 ? m + max : m;
}
// floor() without a library call: on ARMv7 a call to floorf costs more than
// the whole sample it prepares.
static inline int ifloor(float f) {
  if (f < -1.0e9f) f = -1.0e9f;
  else if (f > 1.0e9f) f = 1.0e9f;
  int i = (int)f;
  return f < (float)i ? i - 1 : i;
}
static inline uint32_t sample_fast(const GlTexture& t, float u, float v, bool linear, bool rs, bool rt) {
  const int tw = (int)t.w, th = (int)t.h;
  float fx = u * tw - 0.5f, fy = v * th - 0.5f;
  int x0 = ifloor(fx), y0 = ifloor(fy);
  if (!linear) return t.px[(size_t)wrap_texel(y0, th, rt) * tw + wrap_texel(x0, tw, rs)];
  // 8-bit weights per axis; the 4 texels are mixed without any division.
  int tx = (int)((fx - x0) * 255.0f), ty = (int)((fy - y0) * 255.0f);
  if (tx < 0) tx = 0; else if (tx > 255) tx = 255;
  if (ty < 0) ty = 0; else if (ty > 255) ty = 255;
  int x1 = wrap_texel(x0 + 1, tw, rs), y1 = wrap_texel(y0 + 1, th, rt);
  x0 = wrap_texel(x0, tw, rs); y0 = wrap_texel(y0, th, rt);
  const uint32_t c00 = t.px[(size_t)y0 * tw + x0], c10 = t.px[(size_t)y0 * tw + x1];
  const uint32_t c01 = t.px[(size_t)y1 * tw + x0], c11 = t.px[(size_t)y1 * tw + x1];
  const int w00 = (255 - tx) * (255 - ty), w10 = tx * (255 - ty);
  const int w01 = (255 - tx) * ty, w11 = tx * ty;
  uint32_t out = 0;
  for (int ch = 0; ch < 4; ch++) {
    int shift = (3 - ch) * 8;
    uint32_t val = (uint32_t)((((c00 >> shift) & 255) * w00 + ((c10 >> shift) & 255) * w10 +
                               ((c01 >> shift) & 255) * w01 + ((c11 >> shift) & 255) * w11 + 32512) / 65025);
    if (val > 255) val = 255;
    out |= val << shift;
  }
  return out;
}

static void fill_tri(GlCtx& g, const Vtx& a, const Vtx& b, const Vtx& c, const GlTexture* tex) {
  if (a.w == 0 || b.w == 0 || c.w == 0) return;
  float minx = fminf(a.x, fminf(b.x, c.x)), maxx = fmaxf(a.x, fmaxf(b.x, c.x));
  float miny = fminf(a.y, fminf(b.y, c.y)), maxy = fmaxf(a.y, fmaxf(b.y, c.y));
  if (maxx - minx > 4000 || maxy - miny > 4000) return;
  float denom = (b.y - c.y) * (a.x - c.x) + (c.x - b.x) * (a.y - c.y);
  if (fabsf(denom) < 1e-6f) return;
  int x0 = (int)floorf(minx), x1 = (int)ceilf(maxx), y0 = (int)floorf(miny), y1 = (int)ceilf(maxy);
  // Clip to the picture and the scissor box once, not for every pixel.
  if (x0 < 0) x0 = 0;
  if (y0 < 0) y0 = 0;
  if (x1 > (int)g.fb_w - 1) x1 = (int)g.fb_w - 1;
  if (y1 > (int)g.fb_h - 1) y1 = (int)g.fb_h - 1;
  if (g.scissor) {
    int sx = g.scissor_box[0], sy = (int)g.fb_h - (int)g.scissor_box[1] - (int)g.scissor_box[3];
    if (x0 < sx) x0 = sx;
    if (y0 < sy) y0 = sy;
    if (x1 > sx + (int)g.scissor_box[2] - 1) x1 = sx + (int)g.scissor_box[2] - 1;
    if (y1 > sy + (int)g.scissor_box[3] - 1) y1 = sy + (int)g.scissor_box[3] - 1;
  }
  if (x0 > x1 || y0 > y1) return;
  const float inv = 1.0f / denom;
  // l0 and l1 are affine in x and y: step them along the row instead of
  // dividing for every pixel.
  const float l0x = (b.y - c.y) * inv, l0y = (c.x - b.x) * inv;
  const float l1x = (c.y - a.y) * inv, l1y = (a.x - c.x) * inv;
  // Most sprites use one colour for all three vertices: skip the colour lerp.
  const bool uniform = fabsf(a.r - b.r) + fabsf(a.g - b.g) + fabsf(a.b - b.b) + fabsf(a.a - b.a) < 1e-4f &&
                       fabsf(a.r - c.r) + fabsf(a.g - c.g) + fabsf(a.b - c.b) + fabsf(a.a - c.a) < 1e-4f;
  const float fr = a.r, fg = a.g, fb = a.b, fa = a.a;   // one colour for all three vertices
  const bool linear = g.tex_mag == 0x2601;
  const bool rs = g.tex_wrap_s == 0x2901, rt = g.tex_wrap_t == 0x2901;
  const bool replace = g.tex_env_mode == 0x2100;
  const bool std_blend = g.blend && g.blend_src == 0x302 && g.blend_dst == 0x303;
  // GL_ONE / GL_ONE_MINUS_SRC_ALPHA: the mode a premultiplied texture uses.
  const bool pm_blend = g.blend && g.blend_src == 1 && g.blend_dst == 0x303;
  // The vertex weight sum is kept as the old code wrote it (l2 = 1 - l0 - l1).
  // An affine step of u, v and the colour is faster, but it rounds the last
  // bit of a texel differently, and Cut the Rope Lite then draws a few
  // thousand pixels one level off and flips some texel edges.
  const GlTexture* t = tex;
  for (int y = y0; y <= y1; y++) {
    const float dxc = x0 + 0.5f - c.x, dyc = y + 0.5f - c.y;
    float l0 = l0x * dxc + l0y * dyc;
    float l1 = l1x * dxc + l1y * dyc;

    uint32_t* row = g.fb.data() + (size_t)y * g.fb_w;
    for (int x = x0; x <= x1; x++, l0 += l0x, l1 += l1x) {
      float l2 = 1 - l0 - l1;
      if (l0 < -0.001f || l1 < -0.001f || l2 < -0.001f) continue;
      float u = a.u * l0 + b.u * l1 + c.u * l2, v = a.v * l0 + b.v * l1 + c.v * l2;
      float cr, cg, cb, ca;
      if (uniform) { cr = fr; cg = fg; cb = fb; ca = fa; }
      else {
        cr = a.r * l0 + b.r * l1 + c.r * l2; cg = a.g * l0 + b.g * l1 + c.g * l2;
        cb = a.b * l0 + b.b * l1 + c.b * l2; ca = a.a * l0 + b.a * l1 + c.a * l2;
      }
      // With no texture bound the fragment is the vertex colour. Writing black
      // here turns every untextured quad (a tile backing, a fade) into a box.
      uint32_t col = ((uint32_t)(cr * 255) << 16) | ((uint32_t)(cg * 255) << 8) | (uint32_t)(cb * 255);
      if (t) {
        uint32_t tc = sample_fast(*t, u, v, linear, rs, rt);
        if (replace) {
          col = tc;
        } else {  // GL_MODULATE (default)
          uint32_t mr = (uint32_t)(cr * 255), mg = (uint32_t)(cg * 255), mb = (uint32_t)(cb * 255);
          uint32_t r = div255(((tc >> 16) & 255) * mr), gg = div255(((tc >> 8) & 255) * mg);
          uint32_t bb = div255((tc & 255) * mb);
          col = (r << 16) | (gg << 8) | bb;
        }
        float ta = ((tc >> 24) & 255) / 255.0f;
        cr *= ta; cg *= ta; cb *= ta; ca *= ta;
        col &= 0x00FFFFFF;
      }
      col |= ((uint32_t)(ca * 255 + 0.5f) << 24);
      uint32_t& dst = row[x];
      if (!g.blend) { dst = col; continue; }
      if (std_blend) {   // GL_SRC_ALPHA / GL_ONE_MINUS_SRC_ALPHA
        uint32_t sa = col >> 24;
        if (!sa) continue;
        if (sa == 255) { dst = col; continue; }
        uint32_t iv = 255 - sa;
        uint32_t r = div255(((col >> 16) & 255) * sa + ((dst >> 16) & 255) * iv);
        uint32_t gg = div255(((col >> 8) & 255) * sa + ((dst >> 8) & 255) * iv);
        uint32_t bb = div255((col & 255) * sa + (dst & 255) * iv);
        uint32_t aa = div255(sa * sa + (dst >> 24) * iv);
        dst = (aa << 24) | (r << 16) | (gg << 8) | bb;
        continue;
      }
      if (pm_blend) {    // GL_ONE / GL_ONE_MINUS_SRC_ALPHA: a premultiplied texture
        uint32_t sa = col >> 24;
        if (!sa) continue;
        if (sa == 255) { dst = col; continue; }
        uint32_t iv = 255 - sa;
        uint32_t r = (((col >> 16) & 255) * 255u + ((dst >> 16) & 255) * iv) / 255;
        uint32_t gg = (((col >> 8) & 255) * 255u + ((dst >> 8) & 255) * iv) / 255;
        uint32_t bb = ((col & 255) * 255u + (dst & 255) * iv) / 255;
        uint32_t aa = (sa * 255u + (dst >> 24) * iv) / 255;
        // GL clamps a colour channel at 255. GL_ONE can add past it, and an
        // unclamped value would carry into the next channel of the pixel.
        if (r > 255) r = 255;
        if (gg > 255) gg = 255;
        if (bb > 255) bb = 255;
        dst = (aa << 24) | (r << 16) | (gg << 8) | bb;
        continue;
      }
      put_pixel(g, x, y, col);   // the rarer blend modes keep the general path
    }
  }
}

static void draw_mode(GlCtx& g, int mode, std::vector<Vtx>& vs) {
  g.update_mvp();
  const GlTexture* tex = g.tex2d && g.texs.count(g.cur_tex) ? &g.texs[g.cur_tex] : nullptr;
  if (gl_dbg() && !vs.empty()) {
    static int n = 0;
    if (n < 6) {
      n++;
      fprintf(stderr, "GL vtx raw=(%.3f,%.3f,%.3f,%.3f) uv=(%.3f,%.3f) rgba=(%.2f,%.2f,%.2f,%.2f) mvp0=%.3f mvp5=%.3f mvp15=%.3f tex=%s\n",
              vs[0].x, vs[0].y, vs[0].z, vs[0].w, vs[0].u, vs[0].v, vs[0].r, vs[0].g, vs[0].b, vs[0].a,
              g.mvp[0], g.mvp[5], g.mvp[15], tex ? "yes" : "no");
    }
  }
  for (auto& p : vs) shade(g, p, tex);
  if (gl_dbg() && !vs.empty()) {
    static int n = 0;
    if (n < 6) {
      n++;
      fprintf(stderr, "GL vtx screen=(%.1f,%.1f,%.3f) w=%.3f\n", vs[0].x, vs[0].y, vs[0].z, vs[0].w);
    }
  }
  auto vtx_at = [&](size_t i) -> Vtx& { return vs[i]; };
  if (mode == 4 || mode == 5 || mode == 6) {
    if (mode == 4) {
      for (size_t i = 0; i + 2 < vs.size(); i += 3) fill_tri(g, vtx_at(i), vtx_at(i + 1), vtx_at(i + 2), tex);
    } else if (mode == 5) {
      for (size_t i = 0; i + 2 < vs.size(); i++)
        fill_tri(g, vtx_at(i), vtx_at(i + 1), vtx_at(i + 2), tex);
    } else {
      for (size_t i = 2; i < vs.size(); i++) fill_tri(g, vtx_at(0), vtx_at(i - 1), vtx_at(i), tex);
    }
  } else if (mode == 0) {
    for (auto& p : vs) {
      uint32_t col = ((uint32_t)(p.a * 255) << 24) | ((uint32_t)(p.r * 255) << 16) | ((uint32_t)(p.g * 255) << 8) | (uint32_t)(p.b * 255);
      put_pixel(g, (int)p.x, (int)p.y, col);
    }
  } else {
    for (size_t i = 0; i + 1 < vs.size(); i++)
      draw_span(g, vs[i].x, vs[i].y, vs[i + 1].x, vs[i + 1].y, vs[i], vs[i + 1], tex);
    if (mode == 2 && vs.size() > 2)
      draw_span(g, vs.back().x, vs.back().y, vs[0].x, vs[0].y, vs.back(), vs[0], tex);
  }
}

static bool gather_vertices(GlCtx& g, Core& c, int first, int count, std::vector<Vtx>& vs) {
  if (!g.vertex_en || !g.vsize) return false;
  size_t vstride = g.va_stride ? g.va_stride : (size_t)g.vsize * type_size(g.vtype);
  size_t tstride = g.ta_stride ? g.ta_stride : (size_t)g.tsize * type_size(g.ttype);
  size_t cstride = g.ca_stride ? g.ca_stride : (size_t)g.csize * type_size(g.ctype);
  for (int i = 0; i < count; i++) {
    Vtx p;
    uint32_t vp = g.va_vertex + (size_t)(first + i) * vstride;
    p.x = read_comp(c, g.vtype, vp);
    p.y = read_comp(c, g.vtype, vp + type_size(g.vtype));
    p.z = g.vsize >= 3 ? read_comp(c, g.vtype, vp + 2 * type_size(g.vtype)) : 0.0f;
    p.w = g.vsize >= 4 ? read_comp(c, g.vtype, vp + 3 * type_size(g.vtype)) : 1.0f;
    if (g.texcoord_en && g.tsize) {
      uint32_t tp = g.va_texcoord + (size_t)(first + i) * tstride;
      p.u = read_comp(c, g.ttype, tp);
      p.v = g.tsize >= 2 ? read_comp(c, g.ttype, tp + type_size(g.ttype)) : 0.0f;
    } else { p.u = p.v = 0; }
    if (g.color_en && g.csize) {
      uint32_t cp = g.va_color + (size_t)(first + i) * cstride;
      if (g.ctype == 0x1406) {
        p.r = read_comp(c, 0x1406, cp); p.g = read_comp(c, 0x1406, cp + 4);
        p.b = read_comp(c, 0x1406, cp + 8); p.a = g.csize >= 4 ? read_comp(c, 0x1406, cp + 12) : 1.0f;
      } else {
        p.r = read_comp(c, 0x1401, cp); p.g = read_comp(c, 0x1401, cp + 1);
        p.b = read_comp(c, 0x1401, cp + 2); p.a = g.csize >= 4 ? read_comp(c, 0x1401, cp + 3) : 1.0f;
      }
    } else {
      p.r = g.cur_color[0]; p.g = g.cur_color[1]; p.b = g.cur_color[2]; p.a = g.cur_color[3];
    }
    vs.push_back(p);
  }
  return true;
}

// One texel from guest memory, packed as ARGB (the order the renderer stores).
static uint32_t read_texel(Core& c, uint32_t format, uint32_t type, uint32_t p) {
  if (type == 0x1401) {                              // UNSIGNED_BYTE
    if (format == 0x1908) {                          // RGBA
      return ((uint32_t)c.mem.read8(p + 3) << 24) | ((uint32_t)c.mem.read8(p) << 16) |
             ((uint32_t)c.mem.read8(p + 1) << 8) | c.mem.read8(p + 2);
    }
    if (format == 0x1907) {                          // RGB
      return 0xFF000000u | ((uint32_t)c.mem.read8(p) << 16) | ((uint32_t)c.mem.read8(p + 1) << 8) | c.mem.read8(p + 2);
    }
    if (format == 0x1909) { uint32_t l = c.mem.read8(p); return 0xFF000000u | (l << 16) | (l << 8) | l; }
    if (format == 0x1906) return (uint32_t)c.mem.read8(p) << 24;
    return 0;
  }
  if (type == 0x8363) {                              // 565
    uint32_t v = c.mem.read16(p);
    return 0xFF000000u | (((v >> 11) & 31) * 255 / 31 << 16) | (((v >> 5) & 63) * 255 / 63 << 8) | ((v & 31) * 255 / 31);
  }
  if (type == 0x8033) {                              // 4444
    uint32_t v = c.mem.read16(p);
    return ((v & 15) * 17 << 24) | (((v >> 12) & 15) * 17 << 16) | (((v >> 8) & 15) * 17 << 8) | (((v >> 4) & 15) * 17);
  }
  if (type == 0x8034) {                              // 5551
    uint32_t v = c.mem.read16(p);
    return ((v & 1) ? 0xFF000000u : 0u) | (((v >> 11) & 31) * 255 / 31 << 16) | (((v >> 6) & 31) * 255 / 31 << 8) | (((v >> 1) & 31) * 255 / 31);
  }
  return 0;
}

// Bytes per texel for the formats above; 0 when the format is not supported.
static int texel_bytes(uint32_t format, uint32_t type) {
  if (type == 0x1401) {
    if (format == 0x1908) return 4;
    if (format == 0x1907) return 3;
    if (format == 0x1909 || format == 0x1906) return 1;
    return 0;
  }
  if (type == 0x8363 || type == 0x8033 || type == 0x8034) return 2;
  return 0;
}

static bool upload_texture(Core& c, GlCtx& g, uint32_t target, uint32_t w, uint32_t h, uint32_t format, uint32_t type, uint32_t pixels) {
  if (target != 0x0DE1 || !w || !h) return false;
  GlTexture t;
  t.w = w; t.h = h;
  if (!pixels) {                    // a size only: the pixels come from glTexSubImage2D
    t.px.assign((size_t)w * h, 0u);
    g.texs[g.cur_tex] = std::move(t);
    return true;
  }
  t.px.reserve((size_t)w * h);
  int bpp = 0, comps = 0;
  if (type == 0x1401) {                          // UNSIGNED_BYTE
    if (format == 0x1908) { bpp = 4; comps = 4; }         // RGBA
    else if (format == 0x1907) { bpp = 3; comps = 3; }    // RGB
    else if (format == 0x1909) { bpp = 1; comps = 1; }    // LUMINANCE -> RGBA
    else if (format == 0x1906) { bpp = 1; comps = 0; }    // ALPHA
    else return false;
  } else if (type == 0x8363) { bpp = 2; }                  // 565
  else if (type == 0x8033) { bpp = 2; }                    // 4444
  else if (type == 0x8034) { bpp = 2; }                    // 5551
  else return false;
  for (uint32_t y = 0; y < h; y++) {
    for (uint32_t x = 0; x < w; x++) {
      uint32_t off = (size_t)y * w * bpp + x * bpp;
      uint32_t out = 0xFF000000u;
      if (type == 0x1401 && comps == 4) {
        uint32_t r = c.mem.read8(pixels + off), gg = c.mem.read8(pixels + off + 1);
        uint32_t b = c.mem.read8(pixels + off + 2), a = c.mem.read8(pixels + off + 3);
        out = (a << 24) | (r << 16) | (gg << 8) | b;   // packed as ARGB
      } else if (type == 0x1401 && comps == 3) {
        uint32_t r = c.mem.read8(pixels + off), gg = c.mem.read8(pixels + off + 1), b = c.mem.read8(pixels + off + 2);
        out = 0xFF000000u | (r << 16) | (gg << 8) | b;
      } else if (type == 0x1401 && comps == 1) {
        uint32_t l = c.mem.read8(pixels + off);
        out = 0xFF000000u | (l << 16) | (l << 8) | l;
      } else if (type == 0x1401 && comps == 0) {
        uint32_t a = c.mem.read8(pixels + off);
        out = a << 24;
      } else if (type == 0x8363) {
        uint32_t s = c.mem.read16(pixels + off);
        uint32_t r = ((s >> 11) & 31) * 255 / 31, gg = ((s >> 5) & 63) * 255 / 63, b = (s & 31) * 255 / 31;
        out = 0xFF000000u | (r << 16) | (gg << 8) | b;
      } else if (type == 0x8033) {
        uint32_t s = c.mem.read16(pixels + off);
        uint32_t r = ((s >> 12) & 15) * 255 / 15, gg = ((s >> 8) & 15) * 255 / 15;
        uint32_t b = ((s >> 4) & 15) * 255 / 15, a = (s & 15) * 255 / 15;
        out = (a << 24) | (r << 16) | (gg << 8) | b;
      } else if (type == 0x8034) {
        uint32_t s = c.mem.read16(pixels + off);
        uint32_t r = ((s >> 11) & 31) * 255 / 31, gg = ((s >> 6) & 31) * 255 / 31;
        uint32_t b = ((s >> 1) & 31) * 255 / 31, a = (s & 1) ? 255 : 0;
        out = (a << 24) | (r << 16) | (gg << 8) | b;
      }
      t.px.push_back(out);
    }
  }
  // ASTRAL_TEXDUMP=dir: write the first textures as PNG, to see their layout.
  if (const char* dir = getenv("ASTRAL_TEXDUMP")) {
    if (g.cur_tex <= 40) {
      std::vector<uint8_t> rgba((size_t)w * h * 4);
      for (size_t i = 0; i < t.px.size() && i < (size_t)w * h; i++) {
        uint32_t p = t.px[i];
        rgba[i * 4] = (p >> 16) & 0xff;
        rgba[i * 4 + 1] = (p >> 8) & 0xff;
        rgba[i * 4 + 2] = p & 0xff;
        rgba[i * 4 + 3] = (p >> 24) & 0xff;
      }
      std::string path = std::string(dir) + "/tex" + std::to_string(g.cur_tex) + ".png";
      stbi_write_png(path.c_str(), (int)w, (int)h, 4, rgba.data(), (int)w * 4);
    }
  }
  g.texs[g.cur_tex] = std::move(t);
  return true;
}

static void gl_tex_param(GlCtx& g, uint32_t pname, uint32_t v) {
  switch (pname) {
    case 0x2801: g.tex_min = v; break;   // GL_TEXTURE_MIN_FILTER
    case 0x2800: g.tex_mag = v; break;   // GL_TEXTURE_MAG_FILTER
    case 0x2802: g.tex_wrap_s = v; break;
    case 0x2803: g.tex_wrap_t = v; break;
  }
}


// ---- PVRTC decompression ---------------------------------------------------------
// PowerVR Texture Compression (PVRTC 4bpp and 2bpp). Games ship .pvr files and
// hand the compressed bytes to glCompressedTexImage2D. This is a port of the
// reference decoder in Imagination Technologies' PowerVR SDK
// (PVRCore/texture/PVRTDecompress.cpp, MIT licence). Without it those textures
// never reach the renderer and their sprites draw as flat shapes.
namespace pvrtc {

struct Pixel32 { uint8_t r, g, b, a; };
struct Pixel128S { int32_t r, g, b, a; };
struct Word { uint32_t modulationData, colorData; };
struct WordIndices { int P[2], Q[2], R[2], S[2]; };

static Pixel32 getColorA(uint32_t colorData) {
  Pixel32 c;
  if ((colorData & 0x8000) != 0) {                 // opaque: RGB 554
    c.r = (uint8_t)((colorData & 0x7c00) >> 10);
    c.g = (uint8_t)((colorData & 0x3e0) >> 5);
    c.b = (uint8_t)((colorData & 0x1e) | ((colorData & 0x1e) >> 4));
    c.a = 0xf;
  } else {                                         // transparent: ARGB 3443
    c.r = (uint8_t)(((colorData & 0xf00) >> 7) | ((colorData & 0xf00) >> 11));
    c.g = (uint8_t)(((colorData & 0xf0) >> 3) | ((colorData & 0xf0) >> 7));
    c.b = (uint8_t)(((colorData & 0xe) << 1) | ((colorData & 0xe) >> 2));
    c.a = (uint8_t)((colorData & 0x7000) >> 11);
  }
  return c;
}

static Pixel32 getColorB(uint32_t colorData) {
  Pixel32 c;
  if (colorData & 0x80000000u) {                   // opaque: RGB 555
    c.r = (uint8_t)((colorData & 0x7c000000) >> 26);
    c.g = (uint8_t)((colorData & 0x3e00000) >> 21);
    c.b = (uint8_t)((colorData & 0x1f0000) >> 16);
    c.a = 0xf;
  } else {                                         // transparent: ARGB 3444
    c.r = (uint8_t)(((colorData & 0xf000000) >> 23) | ((colorData & 0xf000000) >> 27));
    c.g = (uint8_t)(((colorData & 0xf00000) >> 19) | ((colorData & 0xf00000) >> 23));
    c.b = (uint8_t)(((colorData & 0xf0000) >> 15) | ((colorData & 0xf0000) >> 19));
    c.a = (uint8_t)((colorData & 0x70000000) >> 27);
  }
  return c;
}

// Bilinear upscale of the 2x2 word colors to the word's pixels.
static void interpolateColors(Pixel32 P, Pixel32 Q, Pixel32 R, Pixel32 S, Pixel128S* pPixel, int bpp) {
  uint32_t wordWidth = bpp == 2 ? 8 : 4, wordHeight = 4;
  Pixel128S hP = {P.r, P.g, P.b, P.a}, hQ = {Q.r, Q.g, Q.b, Q.a};
  Pixel128S hR = {R.r, R.g, R.b, R.a}, hS = {S.r, S.g, S.b, S.a};
  Pixel128S QminusP = {hQ.r - hP.r, hQ.g - hP.g, hQ.b - hP.b, hQ.a - hP.a};
  Pixel128S SminusR = {hS.r - hR.r, hS.g - hR.g, hS.b - hR.b, hS.a - hR.a};
  hP.r *= (int32_t)wordWidth; hP.g *= (int32_t)wordWidth; hP.b *= (int32_t)wordWidth; hP.a *= (int32_t)wordWidth;
  hR.r *= (int32_t)wordWidth; hR.g *= (int32_t)wordWidth; hR.b *= (int32_t)wordWidth; hR.a *= (int32_t)wordWidth;
  if (bpp == 2) {
    for (uint32_t x = 0; x < wordWidth; x++) {
      Pixel128S result = {4 * hP.r, 4 * hP.g, 4 * hP.b, 4 * hP.a};
      Pixel128S dY = {hR.r - hP.r, hR.g - hP.g, hR.b - hP.b, hR.a - hP.a};
      for (uint32_t y = 0; y < wordHeight; y++) {
        pPixel[y * wordWidth + x].r = (result.r >> 7) + (result.r >> 2);
        pPixel[y * wordWidth + x].g = (result.g >> 7) + (result.g >> 2);
        pPixel[y * wordWidth + x].b = (result.b >> 7) + (result.b >> 2);
        pPixel[y * wordWidth + x].a = (result.a >> 5) + (result.a >> 1);
        result.r += dY.r; result.g += dY.g; result.b += dY.b; result.a += dY.a;
      }
      hP.r += QminusP.r; hP.g += QminusP.g; hP.b += QminusP.b; hP.a += QminusP.a;
      hR.r += SminusR.r; hR.g += SminusR.g; hR.b += SminusR.b; hR.a += SminusR.a;
    }
  } else {
    for (uint32_t y = 0; y < wordHeight; y++) {
      Pixel128S result = {4 * hP.r, 4 * hP.g, 4 * hP.b, 4 * hP.a};
      Pixel128S dY = {hR.r - hP.r, hR.g - hP.g, hR.b - hP.b, hR.a - hP.a};
      for (uint32_t x = 0; x < wordWidth; x++) {
        pPixel[y * wordWidth + x].r = (result.r >> 6) + (result.r >> 1);
        pPixel[y * wordWidth + x].g = (result.g >> 6) + (result.g >> 1);
        pPixel[y * wordWidth + x].b = (result.b >> 6) + (result.b >> 1);
        pPixel[y * wordWidth + x].a = (result.a >> 4) + (result.a);
        result.r += dY.r; result.g += dY.g; result.b += dY.b; result.a += dY.a;
      }
      hP.r += QminusP.r; hP.g += QminusP.g; hP.b += QminusP.b; hP.a += QminusP.a;
      hR.r += SminusR.r; hR.g += SminusR.g; hR.b += SminusR.b; hR.a += SminusR.a;
    }
  }
}

static void unpackModulations(const Word& word, int32_t offsetX, int32_t offsetY,
                              int32_t modulationValues[16][8], int32_t modulationModes[16][8], int bpp) {
  uint32_t WordModMode = word.colorData & 0x1;
  uint32_t ModulationBits = word.modulationData;
  if (bpp == 2) {
    if (WordModMode) {
      if (ModulationBits & 0x1) {
        if (ModulationBits & (0x1 << 20)) WordModMode = 3;
        else WordModMode = 2;
        if (ModulationBits & (0x1 << 21)) ModulationBits |= (0x1 << 20);
        else ModulationBits &= ~(0x1 << 20);
      }
      if (ModulationBits & 0x2) ModulationBits |= 0x1;
      else ModulationBits &= ~0x1;
      for (uint8_t y = 0; y < 4; y++) {
        for (uint8_t x = 0; x < 8; x++) {
          modulationModes[x + offsetX][y + offsetY] = (int32_t)WordModMode;
          if (((x ^ y) & 1) == 0) {
            modulationValues[x + offsetX][y + offsetY] = (int32_t)(ModulationBits & 3);
            ModulationBits >>= 2;
          }
        }
      }
    } else {
      for (uint8_t y = 0; y < 4; y++) {
        for (uint8_t x = 0; x < 8; x++) {
          modulationModes[x + offsetX][y + offsetY] = (int32_t)WordModMode;
          if (ModulationBits & 1) modulationValues[x + offsetX][y + offsetY] = 0x3;
          else modulationValues[x + offsetX][y + offsetY] = 0x0;
          ModulationBits >>= 1;
        }
      }
    }
  } else {
    if (WordModMode) {
      for (uint8_t y = 0; y < 4; y++) {
        for (uint8_t x = 0; x < 4; x++) {
          int32_t& v = modulationValues[y + offsetY][x + offsetX];
          v = (int32_t)(ModulationBits & 3);
          if (v == 1) v = 4;
          else if (v == 2) v = 14;     // +10 marks a punch-through alpha pixel
          else if (v == 3) v = 8;
          ModulationBits >>= 2;
        }
      }
    } else {
      for (uint8_t y = 0; y < 4; y++) {
        for (uint8_t x = 0; x < 4; x++) {
          int32_t& v = modulationValues[y + offsetY][x + offsetX];
          v = (int32_t)(ModulationBits & 3);
          v *= 3;
          if (v > 3) v -= 1;
          ModulationBits >>= 2;
        }
      }
    }
  }
}

static int32_t getModulationValues(int32_t modulationValues[16][8], int32_t modulationModes[16][8],
                                   uint32_t xPos, uint32_t yPos, int bpp) {
  if (bpp == 2) {
    static const int32_t RepVals0[4] = {0, 3, 5, 8};
    if (modulationModes[xPos][yPos] == 0) return RepVals0[modulationValues[xPos][yPos]];
    if (((xPos ^ yPos) & 1) == 0) return RepVals0[modulationValues[xPos][yPos]];
    else if (modulationModes[xPos][yPos] == 1)
      return (RepVals0[modulationValues[xPos][yPos - 1]] + RepVals0[modulationValues[xPos][yPos + 1]] +
              RepVals0[modulationValues[xPos - 1][yPos]] + RepVals0[modulationValues[xPos + 1][yPos]] + 2) / 4;
    else if (modulationModes[xPos][yPos] == 2)
      return (RepVals0[modulationValues[xPos - 1][yPos]] + RepVals0[modulationValues[xPos + 1][yPos]] + 1) / 2;
    else
      return (RepVals0[modulationValues[xPos][yPos - 1]] + RepVals0[modulationValues[xPos][yPos + 1]] + 1) / 2;
  }
  if (bpp == 4) return modulationValues[xPos][yPos];
  return 0;
}

static void pvrtcGetDecompressedPixels(const Word& P, const Word& Q, const Word& R, const Word& S,
                                       Pixel32* pColorData, int bpp) {
  int32_t modulationValues[16][8];
  int32_t modulationModes[16][8];
  Pixel128S upscaledColorA[32];
  Pixel128S upscaledColorB[32];
  uint32_t wordWidth = 4, wordHeight = 4;
  if (bpp == 2) wordWidth = 8;
  unpackModulations(P, 0, 0, modulationValues, modulationModes, bpp);
  unpackModulations(Q, (int32_t)wordWidth, 0, modulationValues, modulationModes, bpp);
  unpackModulations(R, 0, (int32_t)wordHeight, modulationValues, modulationModes, bpp);
  unpackModulations(S, (int32_t)wordWidth, (int32_t)wordHeight, modulationValues, modulationModes, bpp);
  interpolateColors(getColorA(P.colorData), getColorA(Q.colorData), getColorA(R.colorData), getColorA(S.colorData), upscaledColorA, bpp);
  interpolateColors(getColorB(P.colorData), getColorB(Q.colorData), getColorB(R.colorData), getColorB(S.colorData), upscaledColorB, bpp);
  for (uint32_t y = 0; y < wordHeight; y++) {
    for (uint32_t x = 0; x < wordWidth; x++) {
      int32_t mod = getModulationValues(modulationValues, modulationModes, x + wordWidth / 2, y + wordHeight / 2, bpp);
      bool punchthroughAlpha = false;
      if (mod > 10) { punchthroughAlpha = true; mod -= 10; }
      Pixel128S result;
      result.r = (upscaledColorA[y * wordWidth + x].r * (8 - mod) + upscaledColorB[y * wordWidth + x].r * mod) / 8;
      result.g = (upscaledColorA[y * wordWidth + x].g * (8 - mod) + upscaledColorB[y * wordWidth + x].g * mod) / 8;
      result.b = (upscaledColorA[y * wordWidth + x].b * (8 - mod) + upscaledColorB[y * wordWidth + x].b * mod) / 8;
      if (punchthroughAlpha) result.a = 0;
      else result.a = (upscaledColorA[y * wordWidth + x].a * (8 - mod) + upscaledColorB[y * wordWidth + x].a * mod) / 8;
      if (bpp == 2) {
        pColorData[y * wordWidth + x].r = (uint8_t)result.r;
        pColorData[y * wordWidth + x].g = (uint8_t)result.g;
        pColorData[y * wordWidth + x].b = (uint8_t)result.b;
        pColorData[y * wordWidth + x].a = (uint8_t)result.a;
      } else {
        pColorData[y + x * wordHeight].r = (uint8_t)result.r;
        pColorData[y + x * wordHeight].g = (uint8_t)result.g;
        pColorData[y + x * wordHeight].b = (uint8_t)result.b;
        pColorData[y + x * wordHeight].a = (uint8_t)result.a;
      }
    }
  }
}

static uint32_t wrapWordIndex(uint32_t numWords, int word) { return (uint32_t)((word + (int)numWords) % (int)numWords); }

static uint32_t TwiddleUV(uint32_t XSize, uint32_t YSize, uint32_t XPos, uint32_t YPos) {
  uint32_t MinDimension = XSize, MaxValue = YPos, Twiddled = 0, SrcBitPos = 1, DstBitPos = 1;
  int ShiftCount = 0;
  if (YSize < XSize) { MinDimension = YSize; MaxValue = XPos; }
  while (SrcBitPos < MinDimension) {
    if (YPos & SrcBitPos) Twiddled |= DstBitPos;
    if (XPos & SrcBitPos) Twiddled |= (DstBitPos << 1);
    SrcBitPos <<= 1;
    DstBitPos <<= 2;
    ShiftCount += 1;
  }
  MaxValue >>= ShiftCount;
  Twiddled |= (MaxValue << (2 * ShiftCount));
  return Twiddled;
}

static void mapDecompressedData(Pixel32* pOutput, uint32_t width, const Pixel32* pWord, const WordIndices& words, int bpp) {
  uint32_t wordWidth = 4, wordHeight = 4;
  if (bpp == 2) wordWidth = 8;
  for (uint32_t y = 0; y < wordHeight / 2; y++) {
    for (uint32_t x = 0; x < wordWidth / 2; x++) {
      pOutput[(((words.P[1] * wordHeight) + y + wordHeight / 2) * width + words.P[0] * wordWidth + x + wordWidth / 2)] = pWord[y * wordWidth + x];
      pOutput[(((words.Q[1] * wordHeight) + y + wordHeight / 2) * width + words.Q[0] * wordWidth + x)] = pWord[y * wordWidth + x + wordWidth / 2];
      pOutput[(((words.R[1] * wordHeight) + y) * width + words.R[0] * wordWidth + x + wordWidth / 2)] = pWord[(y + wordHeight / 2) * wordWidth + x];
      pOutput[(((words.S[1] * wordHeight) + y) * width + words.S[0] * wordWidth + x)] = pWord[(y + wordHeight / 2) * wordWidth + x + wordWidth / 2];
    }
  }
}

static bool isPowerOf2(uint32_t v) { return v && ((v & (v - 1)) == 0); }

// Decode one PVRTC surface. Returns RGBA8888 pixels (0xAARRGGBB) row by row,
// or an empty vector if the size is not valid for PVRTC.
static std::vector<uint32_t> decompress(const uint8_t* src, uint32_t width, uint32_t height, bool two_bit) {
  int bpp = two_bit ? 2 : 4;
  uint32_t wordWidth = two_bit ? 8 : 4, wordHeight = 4;
  if (width < wordWidth || height < wordHeight || !isPowerOf2(width) || !isPowerOf2(height) ||
      (width % wordWidth) || (height % wordHeight))
    return {};
  uint32_t numXWords = width / wordWidth, numYWords = height / wordHeight;
  std::vector<Pixel32> pixels((size_t)width * height);
  std::vector<Pixel32> wordPixels((size_t)wordWidth * wordHeight);
  const uint32_t* words32 = reinterpret_cast<const uint32_t*>(src);
  for (int32_t wy = -1; wy < (int32_t)numYWords - 1; wy++) {
    for (int32_t wx = -1; wx < (int32_t)numXWords - 1; wx++) {
      WordIndices idx;
      idx.P[0] = (int)wrapWordIndex(numXWords, wx);     idx.P[1] = (int)wrapWordIndex(numYWords, wy);
      idx.Q[0] = (int)wrapWordIndex(numXWords, wx + 1); idx.Q[1] = (int)wrapWordIndex(numYWords, wy);
      idx.R[0] = (int)wrapWordIndex(numXWords, wx);     idx.R[1] = (int)wrapWordIndex(numYWords, wy + 1);
      idx.S[0] = (int)wrapWordIndex(numXWords, wx + 1); idx.S[1] = (int)wrapWordIndex(numYWords, wy + 1);
      uint32_t off[4] = {
        TwiddleUV(numXWords, numYWords, idx.P[0], idx.P[1]) * 2,
        TwiddleUV(numXWords, numYWords, idx.Q[0], idx.Q[1]) * 2,
        TwiddleUV(numXWords, numYWords, idx.R[0], idx.R[1]) * 2,
        TwiddleUV(numXWords, numYWords, idx.S[0], idx.S[1]) * 2,
      };
      Word P = {words32[off[0]], words32[off[0] + 1]};
      Word Q = {words32[off[1]], words32[off[1] + 1]};
      Word R = {words32[off[2]], words32[off[2] + 1]};
      Word S = {words32[off[3]], words32[off[3] + 1]};
      pvrtcGetDecompressedPixels(P, Q, R, S, wordPixels.data(), bpp);
      mapDecompressedData(pixels.data(), width, wordPixels.data(), idx, bpp);
    }
  }
  std::vector<uint32_t> out(pixels.size());
  for (size_t i = 0; i < pixels.size(); i++)
    out[i] = ((uint32_t)pixels[i].a << 24) | ((uint32_t)pixels[i].r << 16) | ((uint32_t)pixels[i].g << 8) | pixels[i].b;
  return out;
}

}  // namespace pvrtc

// ---- HLE bindings ---------------------------------------------------------------
void install_gl_hle(Core& c) {
  auto& F = c.fns;
  GlCtx& g = *c.gl_ctx;

  F["_glMatrixMode"] = [&](Core& c) {
    g.matrix_mode = c.arg(0); c.ret(0);
  };
  F["_glLoadIdentity"] = [&](Core& c) {
    mat_identity(cur_mat(g)); g.mvp_dirty = true;
    if (gl_dbg()) fprintf(stderr, "GL loadidentity mode=%x\n", g.matrix_mode);
    c.ret(0);
  };
  F["_glTranslatef"] = [&](Core& c) {
    float* m = cur_mat(g);
    mat_identity(g.mvp);  // reuse as scratch
    g.mvp[12] = bits_to_float(c.arg(0)); g.mvp[13] = bits_to_float(c.arg(1)); g.mvp[14] = bits_to_float(c.arg(2));
    mat_mul(m, m, g.mvp);
    g.mvp_dirty = true; c.ret(0);
  };
  F["_glScalef"] = [&](Core& c) {
    float* m = cur_mat(g);
    mat_identity(g.mvp);
    g.mvp[0] = bits_to_float(c.arg(0)); g.mvp[5] = bits_to_float(c.arg(1)); g.mvp[10] = bits_to_float(c.arg(2));
    mat_mul(m, m, g.mvp);
    g.mvp_dirty = true; c.ret(0);
  };
  F["_glRotatef"] = [&](Core& c) {
    float deg = bits_to_float(c.arg(0)), x = bits_to_float(c.arg(1)), y = bits_to_float(c.arg(2)), z = bits_to_float(c.arg(3));
    float len = sqrtf(x * x + y * y + z * z);
    if (len < 1e-6f) { c.ret(0); return; }
    x /= len; y /= len; z /= len;
    float rad = deg * 3.14159265f / 180.0f, sn = sinf(rad), cs = cosf(rad), ic = 1 - cs;
    float r[16] = {x * x * ic + cs, y * x * ic + z * sn, z * x * ic - y * sn, 0,
                   x * y * ic - z * sn, y * y * ic + cs, z * y * ic + x * sn, 0,
                   x * z * ic + y * sn, y * z * ic - x * sn, z * z * ic + cs, 0,
                   0, 0, 0, 1};
    float* m = cur_mat(g);
    // GL post-multiplies: the rotation acts on the incoming vertices first.
    // Multiplying on the left turns it into a rotation about the world origin,
    // which moves any element that rotates around its own pivot.
    mat_mul(g.mvp, m, r);
    memcpy(m, g.mvp, 64);
    g.mvp_dirty = true; c.ret(0);
  };
  F["_glOrthof"] = [&](Core& c) {
    float l = bits_to_float(c.arg(0)), r = bits_to_float(c.arg(1)), b = bits_to_float(c.arg(2));
    float t = bits_to_float(c.arg(3)), n = bits_to_float(c.arg(4)), f = bits_to_float(c.arg(5));
    float m[16];
    memset(m, 0, 64);
    m[0] = 2 / (r - l); m[5] = 2 / (t - b); m[10] = -2 / (f - n);
    m[12] = -(r + l) / (r - l); m[13] = -(t + b) / (t - b); m[14] = -(f + n) / (f - n); m[15] = 1;
    memcpy(cur_mat(g), m, 64);      // glOrthof sets the matrix, it does not multiply
    g.mvp_dirty = true;
    if (gl_dbg()) fprintf(stderr, "GL ortho l=%.2f r=%.2f b=%.2f t=%.2f n=%.2f f=%.2f -> mode %x m0=%.3f m5=%.3f m15=%.3f\n",
                          l, r, b, t, n, f, g.matrix_mode, cur_mat(g)[0], cur_mat(g)[5], cur_mat(g)[15]);
    c.ret(0);
  };
  F["_glFrustumf"] = [&](Core& c) {
    float l = bits_to_float(c.arg(0)), r = bits_to_float(c.arg(1)), b = bits_to_float(c.arg(2));
    float t = bits_to_float(c.arg(3)), n = bits_to_float(c.arg(4)), f = bits_to_float(c.arg(5));
    float m[16];
    memset(m, 0, 64);
    m[0] = 2 * n / (r - l); m[5] = 2 * n / (t - b); m[8] = (r + l) / (r - l);
    m[9] = (t + b) / (t - b); m[10] = -(f + n) / (f - n); m[11] = -1; m[14] = -2 * f * n / (f - n);
    memcpy(cur_mat(g), m, 64);      // glFrustumf sets the matrix too
    g.mvp_dirty = true;
    if (gl_dbg()) fprintf(stderr, "GL frustum -> mode %x m11=%.3f\n", g.matrix_mode, cur_mat(g)[11]);
    c.ret(0);
  };
  F["_glMultMatrixf"] = [&](Core& c) {
    float m[16];
    for (int i = 0; i < 16; i++) m[i] = bits_to_float(c.mem.read32(c.arg(0) + i * 4));
    float* cm = cur_mat(g);
    mat_mul(g.mvp, cm, m);          // GL post-multiplies: cm = cm * m
    memcpy(cm, g.mvp, 64);
    g.mvp_dirty = true; c.ret(0);
  };
  F["_glLoadMatrixf"] = [&](Core& c) {
    float* cm = cur_mat(g);
    for (int i = 0; i < 16; i++) cm[i] = bits_to_float(c.mem.read32(c.arg(0) + i * 4));
    g.mvp_dirty = true;
    if (gl_dbg()) {
      fprintf(stderr, "GL loadmatrix mode=%x src=%08x last=%s m:", g.matrix_mode, c.arg(0), c.last_imp.c_str());
      for (int i = 0; i < 16; i++) fprintf(stderr, " %.3f", cm[i]);
      fprintf(stderr, "\n");
    }
    c.ret(0);
  };
  F["_glScissor"] = [&](Core& c) {   // fill_tri clips against this box when the test is on
    g.scissor_box[0] = c.arg(0); g.scissor_box[1] = c.arg(1);
    g.scissor_box[2] = c.arg(2); g.scissor_box[3] = c.arg(3);
    if (gl_dbg()) fprintf(stderr, "GL scissor %u,%u %ux%u\n", g.scissor_box[0], g.scissor_box[1], g.scissor_box[2], g.scissor_box[3]);
    c.ret(0);
  };
  F["_glPushMatrix"] = [&](Core& c) {
    std::vector<float>& st = g.matrix_mode == 0x1701 ? g.stack_proj : g.matrix_mode == 0x1702 ? g.stack_tx : g.stack_mv;
    if (st.size() < 16 * 32) st.insert(st.end(), cur_mat(g), cur_mat(g) + 16);
    c.ret(0);
  };
  F["_glPopMatrix"] = [&](Core& c) {
    std::vector<float>& st = g.matrix_mode == 0x1701 ? g.stack_proj : g.matrix_mode == 0x1702 ? g.stack_tx : g.stack_mv;
    if (st.size() >= 64) { memcpy(cur_mat(g), &st[st.size() - 16], 64); st.resize(st.size() - 16); g.mvp_dirty = true; }
    c.ret(0);
  };
  F["_glViewport"] = [&](Core& c) {
    g.viewport[0] = c.arg(0); g.viewport[1] = c.arg(1); g.viewport[2] = c.arg(2); g.viewport[3] = c.arg(3);
    // A view with no size yet must not blank the whole frame: use the screen.
    if (!g.viewport[2] || !g.viewport[3]) { g.viewport[2] = c.ui_fb_w; g.viewport[3] = c.ui_fb_h; }
    g.resize_fb(g.viewport[2], g.viewport[3]);
    if (gl_dbg()) fprintf(stderr, "GL viewport %u %u %u %u -> fb %ux%u\n", g.viewport[0], g.viewport[1], g.viewport[2], g.viewport[3], g.fb_w, g.fb_h);
    c.ret(0);
  };
  F["_glClearColor"] = [&](Core& c) {
    g.clear_color[0] = bits_to_float(c.arg(0)); g.clear_color[1] = bits_to_float(c.arg(1));
    g.clear_color[2] = bits_to_float(c.arg(2)); g.clear_color[3] = bits_to_float(c.arg(3));
    c.ret(0);
  };
  F["_glClear"] = [&](Core& c) {
    if (c.arg(0) & 0x4000) {
      uint32_t col = ((uint32_t)(g.clear_color[3] * 255) << 24) | ((uint32_t)(g.clear_color[2] * 255) << 16) |
                     ((uint32_t)(g.clear_color[1] * 255) << 8) | (uint32_t)(g.clear_color[0] * 255);
      std::fill_n(g.fb.begin(), (size_t)g.fb_w * g.fb_h, col);
      if (gl_dbg()) fprintf(stderr, "GL clear col=%08x fb=%ux%u draws=%llu\n", col, g.fb_w, g.fb_h, (unsigned long long)c.gl_draws);
    }
    c.ret(0);
  };
  F["_glColor4f"] = [&](Core& c) {
    g.cur_color[0] = bits_to_float(c.arg(0)); g.cur_color[1] = bits_to_float(c.arg(1));
    g.cur_color[2] = bits_to_float(c.arg(2)); g.cur_color[3] = bits_to_float(c.arg(3));
    c.ret(0);
  };
  F["_glColor4ub"] = [&](Core& c) {
    uint32_t v = c.arg(0);
    g.cur_color[0] = (v & 255) / 255.0f; g.cur_color[1] = ((v >> 8) & 255) / 255.0f;
    g.cur_color[2] = ((v >> 16) & 255) / 255.0f; g.cur_color[3] = ((v >> 24) & 255) / 255.0f;
    c.ret(0);
  };
  F["_glEnable"] = [&](Core& c) {
    switch (c.arg(0)) {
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
  F["_glDisable"] = [&](Core& c) {
    switch (c.arg(0)) {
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
  F["_glBlendFunc"] = [&](Core& c) { g.blend_src = c.arg(0); g.blend_dst = c.arg(1); c.ret(0); };
  F["_glBindTexture"] = [&](Core& c) {
    if (gl_dbg()) fprintf(stderr, "GL bindtex t=%x id=%u\n", c.arg(0), c.arg(1));
    g.cur_tex = c.arg(1);
    c.ret(0);
  };
  F["_glTexParameteri"] = [&](Core& c) { gl_tex_param(g, c.arg(1), c.arg(2)); c.ret(0); };
  F["_glTexParameterf"] = F["_glTexParameteri"];
  F["_glTexEnvi"] = [&](Core& c) { if (c.arg(1) == 0x1C00) g.tex_env_mode = c.arg(2); c.ret(0); };
  F["_glTexEnvf"] = F["_glTexEnvi"];
  F["_glTexEnvfv"] = [&](Core& c) {
    if (c.arg(1) == 0x1C01) for (int i = 0; i < 4; i++) g.tex_env_color[i] = bits_to_float(c.mem.read32(c.arg(2) + i * 4));
    c.ret(0);
  };
  F["_glPixelStorei"] = [&](Core& c) { c.ret(0); };
  F["_glVertexPointer"] = [&](Core& c) {
    g.vsize = (uint8_t)c.arg(0); g.vtype = c.arg(1); g.va_stride = c.arg(2); g.va_vertex = c.arg(3);
    c.ret(0);
  };
  F["_glTexCoordPointer"] = [&](Core& c) {
    g.tsize = (uint8_t)c.arg(0); g.ttype = c.arg(1); g.ta_stride = c.arg(2); g.va_texcoord = c.arg(3);
    c.ret(0);
  };
  F["_glColorPointer"] = [&](Core& c) {
    g.csize = (uint8_t)c.arg(0); g.ctype = c.arg(1); g.ca_stride = c.arg(2); g.va_color = c.arg(3);
    c.ret(0);
  };
  F["_glNormalPointer"] = [&](Core& c) {
    g.ntype = c.arg(1); g.na_stride = c.arg(2); g.va_normal = c.arg(3);
    c.ret(0);
  };
  F["_glDrawArrays"] = [&](Core& c) {
  c.gl_draws++;
    int mode = (int)c.arg(0), first = (int)c.arg(1), count = (int)c.arg(2);
    if (count > 0 && count < 65536) {
      std::vector<Vtx> vs;
      if (gather_vertices(g, c, first, count, vs)) draw_mode(g, mode, vs);
      if (gl_dbg()) {
        fprintf(stderr, "GL draw mode=%d count=%d verts=%zu tex2d=%d ntex=%zu cur=%u\n", mode, count, vs.size(), (int)g.tex2d, g.texs.size(), g.cur_tex);
        for (size_t i = 0; i < vs.size() && i < 6; i++)
          fprintf(stderr, "   v%zu xy=%.2f,%.2f uv=%.4f,%.4f rgba=%.2f,%.2f,%.2f,%.2f\n", i, vs[i].x, vs[i].y, vs[i].u, vs[i].v, vs[i].r, vs[i].g, vs[i].b, vs[i].a);
      }
      g.draw_calls++;
    }
    c.ret(0);
  };
  F["_glDrawElements"] = [&](Core& c) {
    int mode = (int)c.arg(0), count = (int)c.arg(1);
    uint32_t type = c.arg(2), idxp = c.arg(3);
    if (count > 0 && count < 65536) {
      std::vector<Vtx> raw;
      if (gather_vertices(g, c, 0, count, raw)) {   // indices index into all arrays from 0
        std::vector<Vtx> vs;
        for (int i = 0; i < count; i++) {
          uint32_t idx = type == 0x1403 ? c.mem.read16(idxp + i * 2) : c.mem.read8(idxp + i);
          if (idx < raw.size()) vs.push_back(raw[idx]);
        }
        draw_mode(g, mode, vs);
      }
      g.draw_calls++;
    }
    c.ret(0);
  };
  F["_glTexImage2D"] = [&](Core& c) {
  c.gl_teximgs++;
    // target, level, internal, w, h, border, format, type, pixels
    uint32_t w = c.arg(3), h = c.arg(4), format = c.arg(6), type = c.arg(7), px = c.arg(8);
    bool ok = false;
    if (w && h && w <= 4096 && h <= 4096) ok = upload_texture(c, g, c.arg(0), w, h, format, type, px);
    if (gl_dbg()) {
      fprintf(stderr, "GL teximage args: t=%x lvl=%u ifmt=%x %ux%u b=%u fmt=%x type=%x px=%08x ok=%d id=%u\n",
              c.arg(0), c.arg(1), c.arg(2), w, h, c.arg(5), format, type, px, (int)ok, g.cur_tex);
    }
    c.ret(0);
  };
  // Render targets: log them until the core carries a real one.
  for (const char* n : {"_glBindFramebufferOES", "_glFramebufferTexture2DOES", "_glBindRenderbufferOES",
                        "_glRenderbufferStorageOES", "_glFramebufferRenderbufferOES", "_glDeleteFramebuffersOES"})
    F[n] = [](Core& c) {
      if (gl_dbg()) fprintf(stderr, "GL target call %u %u %u %u\n", c.arg(0), c.arg(1), c.arg(2), c.arg(3));
      c.ret(0);
    };
  F["_glCompressedTexImage2D"] = [&](Core& c) {
    // target, level, format, w, h, border, imageSize, data
    // PVRTC (0x8C00..0x8C03) is decoded here; only level 0 is drawn, so the
    // mip levels that follow it are skipped. Other formats stay empty.
    uint32_t target = c.arg(0), level = c.arg(1), fmt = c.arg(2), w = c.arg(3), h = c.arg(4);
    uint32_t isize = c.arg(6), data = c.arg(7);
    bool two_bit = fmt == 0x8C01 || fmt == 0x8C03;
    bool ok = false;
    if (target == 0x0DE1 && level == 0 && data && w && h && w <= 4096 && h <= 4096 && fmt >= 0x8C00 && fmt <= 0x8C03) {
      uint32_t need = two_bit ? (w * h / 4) : (w * h / 2);
      if (isize >= need) {
        std::vector<uint8_t> src(need);
        for (uint32_t i = 0; i < need; i++) src[i] = c.mem.read8(data + i);
        std::vector<uint32_t> px = pvrtc::decompress(src.data(), w, h, two_bit);
        if (!px.empty()) {
          GlTexture t;
          t.w = w; t.h = h;
          t.px = std::move(px);
          g.texs[g.cur_tex] = std::move(t);
          ok = true;
        }
      }
    }
    if (gl_dbg()) fprintf(stderr, "GL compressed %ux%u lvl=%u fmt=%x size=%u data=%08x ok=%d id=%u\n",
                          w, h, level, fmt, isize, data, (int)ok, g.cur_tex);
    c.ret(0);
  };
  F["_glCopyTexImage2D"] = [&](Core& c) { c.ret(0); };
  F["_glDeleteTextures"] = [&](Core& c) {
    uint32_t n = c.arg(0), p = c.arg(1);
    for (uint32_t i = 0; i < n && i < 64; i++) g.texs.erase(c.mem.read32(p + i * 4));
    c.ret(0);
  };
  F["_glGenTextures"] = [&](Core& c) {
    uint32_t n = c.arg(0), p = c.arg(1);
    for (uint32_t i = 0; i < n && i < 64; i++) { c.mem.write32(p + i * 4, g.next_tex_id); g.next_tex_id++; }
    c.ret(0);
  };
  F["_glIsTexture"] = [&](Core& c) { c.ret(g.texs.count(c.arg(0)) ? 1 : 0); };
  F["_glReadPixels"] = [&](Core& c) {
    int x = (int)c.arg(0), y = (int)c.arg(1), w = (int)c.arg(2), h = (int)c.arg(3);
    uint32_t fmt = c.arg(4), type = c.arg(5), buf = c.arg(6);
    if (fmt == 0x1908 && type == 0x1401 && w > 0 && h > 0) {
      for (int j = 0; j < h; j++) {
        int fy = g.fb_h - 1 - (y + j);
        for (int i = 0; i < w; i++) {
          uint32_t col = (x + i < 0 || x + i >= (int)g.fb_w || fy < 0 || fy >= (int)g.fb_h) ? 0 : g.fb[(size_t)fy * g.fb_w + x + i];
          c.mem.write8(buf + (size_t)(j * w + i) * 4, col & 255);
          c.mem.write8(buf + (size_t)(j * w + i) * 4 + 1, (col >> 8) & 255);
          c.mem.write8(buf + (size_t)(j * w + i) * 4 + 2, (col >> 16) & 255);
          c.mem.write8(buf + (size_t)(j * w + i) * 4 + 3, (col >> 24) & 255);
        }
      }
    }
    c.ret(0);
  };
  F["_glTexSubImage2D"] = [&](Core& c) {
    // target, level, xoffset, yoffset, width, height, format, type, pixels
    uint32_t target = c.arg(0), xo = c.arg(2), yo = c.arg(3), w = c.arg(4), h = c.arg(5);
    uint32_t format = c.arg(6), type = c.arg(7), src = c.arg(8);
    auto it = g.texs.find(g.cur_tex);
    int bpp = texel_bytes(format, type);
    if (gl_dbg()) fprintf(stderr, "GL texsub call t=%x lvl=%u at %u,%u %ux%u fmt=%x type=%x src=%08x cur=%u found=%d\n",
                          target, c.arg(1), xo, yo, w, h, format, type, src, g.cur_tex, (int)(it != g.texs.end()));
    if (target == 0x0DE1 && src && bpp && it != g.texs.end()) {
      GlTexture& t = it->second;
      for (uint32_t y = 0; y < h; y++) {
        uint32_t dy = yo + y;
        if (dy >= t.h) break;
        for (uint32_t x = 0; x < w; x++) {
          uint32_t dx = xo + x;
          if (dx >= t.w) continue;
          t.px[(size_t)dy * t.w + dx] = read_texel(c, format, type, src + ((size_t)y * w + x) * bpp);
        }
      }
      if (gl_dbg()) fprintf(stderr, "GL texsub %ux%u at %u,%u fmt=%x into %ux%u id=%u\n", w, h, xo, yo, format, t.w, t.h, g.cur_tex);
    }
    c.ret(0);
  };
  F["_glGetError"] = [](Core& c) { c.ret(0); };
  F["_glCheckFramebufferStatusOES"] = [](Core& c) { c.ret(0x8CD5); };   // GL_FRAMEBUFFER_COMPLETE_OES
  F["_glGetString"] = [&](Core& c) {
    uint32_t name = c.arg(0);
    const char* s = name == 0x1F02 ? "OpenGL ES-CM 1.1" : name == 0x1F01 ? "AstralHLE" : "1.1";
    c.ret(c.alloc_cstr(s));
  };
  F["_glGetIntegerv"] = [&](Core& c) {
    switch (c.arg(0)) {
      case 0x0DFA: c.mem.write32(c.arg(1), (int32_t)g.viewport[2]); break;   // GL_VIEWPORT w
      case 0x0D55: c.mem.write32(c.arg(1), 1); break;                        // GL_MAX_TEXTURE_UNITS
      case 0x0D33: c.mem.write32(c.arg(1), 2048); break;                     // GL_MAX_TEXTURE_SIZE
      case 0x84E8: c.mem.write32(c.arg(1), 2048); break;                     // GL_MAX_RENDERBUFFER_SIZE_OES
      case 0x84E2: c.mem.write32(c.arg(1), 8); break;                        // GL_MAX_TEXTURE_UNITS
      case 0x0D3A: c.mem.write32(c.arg(1), 2048); c.mem.write32(c.arg(1) + 4, 2048); break;  // GL_MAX_VIEWPORT_DIMS
      case 0x0BA2:                                                            // GL_VIEWPORT
        for (int i = 0; i < 4; i++) c.mem.write32(c.arg(1) + i * 4, (int32_t)g.viewport[i]);
        break;
      default: c.mem.write32(c.arg(1), 0);
    }
    c.ret(0);
  };
  F["_glGetFloatv"] = [&](Core& c) {
    // Return the matrix the caller named, not the one the mode points at: a
    // game reads the projection back, edits it and loads it again, and a zero
    // answer there leaves nothing on screen.
    const float* m = nullptr;
    switch (c.arg(0)) {
      case 0x0BA6: m = g.model; break;   // GL_MODELVIEW_MATRIX
      case 0x0BA7: m = g.proj; break;    // GL_PROJECTION_MATRIX
      case 0x0BA8: m = g.texm; break;    // GL_TEXTURE_MATRIX
      default: break;
    }
    if (m) { for (int i = 0; i < 16; i++) c.mem.write32(c.arg(1) + i * 4, float_to_bits(m[i])); }
    else if (c.arg(0) == 0x0BA2) { for (int i = 0; i < 4; i++) c.mem.write32(c.arg(1) + i * 4, (int32_t)g.viewport[i]); }  // GL_VIEWPORT
    else if (c.arg(0) == 0x0B73) { c.mem.write32(c.arg(1), float_to_bits(1.0f)); }   // GL_LINE_WIDTH
    else if (c.arg(0) == 0x0B22) { c.mem.write32(c.arg(1), 0); c.mem.write32(c.arg(1) + 4, 0); }  // GL_DEPTH_RANGE
    if (gl_dbg()) fprintf(stderr, "GL getfloatv %x\n", c.arg(0));
    c.ret(0);
  };
  F["_glGetBooleanv"] = [&](Core& c) { c.mem.write8(c.arg(1), 0); c.ret(0); };
  F["_glGetTexParameteri"] = [&](Core& c) {
    uint32_t v = 0;
    if (c.arg(1) == 0x2801 || c.arg(1) == 0x2800) v = 0x2601;
    else if (c.arg(1) == 0x2802 || c.arg(1) == 0x2803) v = 0x812F;
    c.mem.write32(c.arg(2), v); c.ret(0);
  };
  F["_glGetTexParameteriv"] = F["_glGetTexParameteri"];
  F["_glGetTexParameterfv"] = [&](Core& c) { F["_glGetTexParameteri"](c); c.ret(0); };
  F["_glGetTexEnviv"] = [&](Core& c) { c.mem.write32(c.arg(2), g.tex_env_mode); c.ret(0); };
  F["_glGetRenderbufferParameterivOES"] = [&](Core& c) {
    // GL_RENDERBUFFER_WIDTH_OES 0x8D42, GL_RENDERBUFFER_HEIGHT_OES 0x8D43.
    uint32_t v = c.arg(1) == 0x8D43 ? g.fb_h : g.fb_w;
    c.mem.write32(c.arg(2), v); c.ret(0);
  };
  F["_glRenderbufferStorageOES"] = [&](Core& c) {
    if (c.arg(2) && c.arg(3)) g.resize_fb(c.arg(2), c.arg(3));
    c.ret(0);
  };
  F["_glGetFramebufferAttachmentParameterivOES"] = [&](Core& c) { c.mem.write32(c.arg(3), 0); c.ret(0); };
  F["_glGetProgramiv"] = [&](Core& c) { c.mem.write32(c.arg(2), 1); c.ret(0); };
  F["_glGetShaderiv"] = [&](Core& c) { c.mem.write32(c.arg(2), 1); c.ret(0); };
  F["_glActiveTexture"] = [&](Core& c) { g.active_texture = c.arg(0); c.ret(0); };
  F["_glClientActiveTexture"] = [&](Core& c) { c.ret(0); };

  // everything else (buffer objects, shaders, fixed-function lighting, hints) is a no-op
  for (const char* n : {"_glAlphaFunc", "_glAttachShader", "_glBindAttribLocation", "_glBindBuffer",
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
                        "_glGenFramebuffersOES", "_glGenRenderbuffersOES"})
    F[n] = [](Core& c) { c.ret(0); };
}


bool gl_dump_png(Core& c, const char* path) {
  if (!c.gl_ctx) return false;
  GlCtx& g = *c.gl_ctx;
  if (g.fb.empty()) return false;
  if (gl_dbg()) {
    std::map<uint32_t, uint32_t> hist;
    for (uint32_t px : g.fb) hist[px]++;
    fprintf(stderr, "GL dump fb=%ux%u colours=%zu top:", g.fb_w, g.fb_h, hist.size());
    int n = 0;
    for (auto& kv : hist) { fprintf(stderr, " %08x:%u", kv.first, kv.second); if (++n >= 4) break; }
    fprintf(stderr, "\n");
  }
  std::vector<uint8_t> tmp(g.fb_w * g.fb_h * 4);
  for (uint32_t y = 0; y < g.fb_h; y++) {
    const uint32_t* row = &g.fb[(g.fb_h - 1 - y) * g.fb_w];   // GL origin is bottom-left
    for (uint32_t x = 0; x < g.fb_w; x++) {
      uint32_t px = row[x];
      uint8_t* d = &tmp[(y * g.fb_w + x) * 4];
      d[0] = (px >> 16) & 255; d[1] = (px >> 8) & 255; d[2] = px & 255; d[3] = (px >> 24) & 255;
    }
  }
  return stbi_write_png(path, (int)g.fb_w, (int)g.fb_h, 4, tmp.data(), (int)g.fb_w * 4) != 0;
}

}  // namespace astral
