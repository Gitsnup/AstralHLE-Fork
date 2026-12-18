// AstralHLE core: UIKit / CoreGraphics HLE for the iPhone OS 2.x view layer.
//
// The core does not load NIBs yet, so UIApplicationMain synthesizes the window
// and the view controllers build their views through -loadView / -viewDidLoad.
// Views are plain guest objects: frame at +4, alpha at +20, flags at +24 and a
// color/image pointer at +28.
#include "core.h"
#include "gles.h"
#include "stb_image_write.h"
#define STB_TRUETYPE_IMPLEMENTATION
#include "stb_truetype.h"
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <functional>
#include <iterator>
#include <string>
#include <unordered_map>
#include <vector>

namespace astral {

namespace uikit_detail {

float fbits(uint32_t b) { float f; memcpy(&f, &b, 4); return f; }
uint32_t b32(float f) { uint32_t b; memcpy(&b, &f, 4); return b; }

void set_rect(Core& c, uint32_t obj, float x, float y, float w, float h) {
  c.mem.write32(obj + 4, b32(x)); c.mem.write32(obj + 8, b32(y));
  c.mem.write32(obj + 12, b32(w)); c.mem.write32(obj + 16, b32(h));
}
void get_rect(Core& c, uint32_t obj, float r[4]) {
  r[0] = fbits(c.mem.read32(obj + 4)); r[1] = fbits(c.mem.read32(obj + 8));
  r[2] = fbits(c.mem.read32(obj + 12)); r[3] = fbits(c.mem.read32(obj + 16));
}
void write_rect(Core& c, uint32_t dest, float x, float y, float w, float h) {
  if (!dest) return;
  c.mem.write32(dest, b32(x)); c.mem.write32(dest + 4, b32(y));
  c.mem.write32(dest + 8, b32(w)); c.mem.write32(dest + 12, b32(h));
}

uint32_t nsstring(Core& c, const std::string& s) {
  uint32_t o = c.objc_new_object("NSString", 8);
  c.mem.write32(o + 4, c.alloc_cstr(s));
  return o;
}
uint32_t nsdata(Core& c, const std::vector<uint8_t>& bytes) {
  uint32_t o = c.objc_new_object("NSData", 12);
  uint32_t buf = c.guest_alloc((uint32_t)(bytes.empty() ? 1 : bytes.size()));
  if (!bytes.empty()) c.mem.write_bytes(buf, bytes.data(), bytes.size());
  c.mem.write32(o + 4, (uint32_t)bytes.size());
  c.mem.write32(o + 8, buf);
  return o;
}
uint32_t cg_context(Core& c, uint32_t w, uint32_t h) {
  uint32_t o = c.objc_new_object("CGContext", 20);
  uint32_t buf = c.guest_alloc(w * h * 4);
  c.mem.fill(buf, 0, w * h * 4);
  c.mem.write32(o + 4, buf); c.mem.write32(o + 8, w);
  c.mem.write32(o + 12, h); c.mem.write32(o + 16, w * 4);
  return o;
}

// ---- tiny 3x5 font for the score labels (digits and letters)
const uint8_t FONT3X5[36][5] = {
  {7,5,5,5,7}, {2,6,2,2,7}, {6,1,2,4,7}, {6,1,2,1,6}, {5,5,7,1,1},
  {7,4,6,1,6}, {3,4,6,5,2}, {7,1,2,2,2}, {2,5,2,5,2}, {2,5,3,1,6},
  {2,5,7,5,5}, {6,5,6,5,6}, {3,4,4,4,3}, {6,5,5,5,6}, {7,4,6,4,7},
  {7,4,6,4,4}, {3,4,5,5,3}, {5,5,7,5,5}, {7,2,2,2,7}, {1,1,1,5,2},
  {5,5,6,5,5}, {4,4,4,4,7}, {5,7,7,5,5}, {5,7,7,5,5}, {2,5,5,5,2},
  {6,5,6,4,4}, {2,5,5,6,3}, {6,5,6,5,5}, {3,4,2,1,6}, {7,2,2,2,2},
  {5,5,5,5,3}, {5,5,5,5,2}, {5,5,7,7,5}, {5,5,2,5,5}, {5,5,2,2,2},
  {7,1,2,4,7},
};

void blend(Core& c, int x, int y, uint8_t r, uint8_t g, uint8_t b, uint8_t a) {
  if (x < 0 || y < 0 || x >= (int)c.ui_fb_w || y >= (int)c.ui_fb_h || !a) return;
  uint8_t* d = &c.ui_fb[((size_t)y * c.ui_fb_w + x) * 4];
  if (a == 255) { d[0] = r; d[1] = g; d[2] = b; d[3] = 255; return; }
  int ia = 255 - a;
  d[0] = (uint8_t)((r * a + d[0] * ia) / 255);
  d[1] = (uint8_t)((g * a + d[1] * ia) / 255);
  d[2] = (uint8_t)((b * a + d[2] * ia) / 255);
  d[3] = 255;
}
void fill_rect(Core& c, float x, float y, float w, float h, uint8_t r, uint8_t g, uint8_t b, uint8_t a) {
  int x0 = (int)x, y0 = (int)y, x1 = (int)(x + w), y1 = (int)(y + h);
  for (int yy = y0; yy < y1; yy++) for (int xx = x0; xx < x1; xx++) blend(c, xx, yy, r, g, b, a);
}
void draw_image(Core& c, uint32_t img, float x, float y, float w, float h) {
  uint32_t iw = c.mem.read32(img + 4), ih = c.mem.read32(img + 8), data = c.mem.read32(img + 12);
  if (!iw || !ih || !data || w <= 0 || h <= 0) return;
  int x0 = (int)x, y0 = (int)y, x1 = (int)(x + w), y1 = (int)(y + h);
  for (int dy = y0; dy < y1; dy++) for (int dx = x0; dx < x1; dx++) {
    int sx = (int)((dx - x) * iw / w), sy = (int)((dy - y) * ih / h);
    if (sx < 0) sx = 0; if (sx >= (int)iw) sx = (int)iw - 1;
    if (sy < 0) sy = 0; if (sy >= (int)ih) sy = (int)ih - 1;
    uint32_t p = c.mem.read32(data + (uint32_t)(sy * iw + sx) * 4);
    blend(c, dx, dy, p & 255, (p >> 8) & 255, (p >> 16) & 255, (p >> 24) & 255);
  }
}
std::string str_of(Core& c, uint32_t obj) {
  if (!obj) return std::string();
  uint32_t p4 = c.mem.read32(obj + 4), p8 = c.mem.read32(obj + 8);
  uint32_t p = (p4 < 0x1000 && p8 >= 0x1000) ? p8 : p4;
  return p ? c.mem.cstring(p, 4096) : std::string();
}
// ---- a real font for UIKit text
// UIKit text looks like the system font, so the shapes come from a TrueType
// file: the device font when there is one, or the file named by ASTRAL_FONT.
// Without a file the small block font above still draws something.
struct Glyph { int w = 0, h = 0, xoff = 0, yoff = 0, adv = 0; std::vector<uint8_t> px; };
struct FontFace { std::vector<uint8_t> data; stbtt_fontinfo info{}; bool ok = false; };

FontFace g_face;
std::unordered_map<uint32_t, Glyph> g_glyphs;

void load_face() {
  static bool tried = false;
  if (tried) return;
  tried = true;
  std::vector<std::string> paths;
  if (const char* p = getenv("ASTRAL_FONT")) if (*p) paths.push_back(p);
  for (const char* p : {"/system/fonts/Roboto-Regular.ttf", "/system/fonts/RobotoCondensed-Regular.ttf",
                        "/system/fonts/DroidSans.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
                        "/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf"})
    paths.push_back(p);
  for (auto& p : paths) {
    std::ifstream f(p, std::ios::binary);
    if (!f) continue;
    g_face.data.assign(std::istreambuf_iterator<char>(f), std::istreambuf_iterator<char>());
    if (g_face.data.size() < 1000) { g_face.data.clear(); continue; }
    int off = stbtt_GetFontOffsetForIndex(g_face.data.data(), 0);
    if (off < 0 || !stbtt_InitFont(&g_face.info, g_face.data.data(), off)) { g_face.data.clear(); continue; }
    g_face.ok = true;
    if (getenv("ASTRAL_TRACE")) fprintf(stderr, "[font] %s\n", p.c_str());
    return;
  }
}

float face_scale(int px) { return stbtt_ScaleForPixelHeight(&g_face.info, (float)px); }

// Glyph bitmaps are made once per pixel size and kept: a label redraws 60 times
// a second and must not rasterise the same letter again.
const Glyph* glyph_at(int px, unsigned cp) {
  uint32_t key = ((uint32_t)px << 21) ^ cp;
  auto it = g_glyphs.find(key);
  if (it == g_glyphs.end()) {
    Glyph g;
    float sc = face_scale(px);
    int adv = 0, lsb = 0;
    stbtt_GetCodepointHMetrics(&g_face.info, (int)cp, &adv, &lsb);
    unsigned char* bmp = stbtt_GetCodepointBitmap(&g_face.info, 0, sc, (int)cp, &g.w, &g.h, &g.xoff, &g.yoff);
    if (bmp && g.w > 0 && g.h > 0) g.px.assign(bmp, bmp + (size_t)g.w * g.h);
    if (bmp) stbtt_FreeBitmap(bmp, nullptr);
    g.adv = (int)(adv * sc + 0.5f);
    if (g.adv < 1) g.adv = px / 3;
    it = g_glyphs.emplace(key, std::move(g)).first;
  }
  return it->second.w > 0 ? &it->second : nullptr;
}

float text_width(int px, const std::string& s) {
  float wsum = 0;
  for (unsigned char ch : s) {
    const Glyph* g = glyph_at(px, ch);
    if (g) { wsum += (float)g->adv; continue; }
    // An empty glyph is still a step, so words keep their spacing.
    auto it = g_glyphs.find(((uint32_t)px << 21) ^ ch);
    wsum += it != g_glyphs.end() ? (float)it->second.adv : (float)px / 3;
  }
  return wsum;
}

bool draw_face_text(Core& c, const std::string& s, float x, float y, float w, float h,
                    uint8_t r, uint8_t g, uint8_t b, uint8_t a, float font_size, bool center) {
  load_face();
  if (!g_face.ok) return false;
  int px = (int)font_size;
  if (px < 8) px = 8;
  if (px > 96) px = 96;
  float sc = face_scale(px);
  int ascent = 0, descent = 0, gap = 0;
  stbtt_GetFontVMetrics(&g_face.info, &ascent, &descent, &gap);
  float asc = ascent * sc, desc = -descent * sc;
  float base = y + (h + asc - desc) / 2.0f;
  float tx = x + 1;
  if (center) tx = x + (w - text_width(px, s)) / 2.0f;
  for (unsigned char ch : s) {
    const Glyph* gl = glyph_at(px, ch);
    if (gl) {
      for (int row = 0; row < gl->h; row++)
        for (int col = 0; col < gl->w; col++) {
          uint8_t cov = gl->px[(size_t)row * gl->w + col];
          if (!cov) continue;
          blend(c, (int)(tx + gl->xoff + col), (int)(base + gl->yoff + row), r, g, b, (uint8_t)(cov * a / 255));
        }
    }
    auto it = g_glyphs.find(((uint32_t)px << 21) ^ ch);
    tx += it != g_glyphs.end() ? (float)it->second.adv : (float)px / 3;
  }
  return true;
}

void draw_text(Core& c, const std::string& s, float x, float y, float w, float h,
               uint8_t r, uint8_t g, uint8_t b, uint8_t a, float font_size, bool center) {
  if (draw_face_text(c, s, x, y, w, h, r, g, b, a, font_size, center)) return;
  int scale = (int)(font_size / 6.0f); if (scale < 1) scale = 1;
  float tx = x + 1, ty = y + (h - 5 * scale) / 2;
  for (char ch : s) {
    int gi = -1;
    if (ch >= '0' && ch <= '9') gi = ch - '0';
    else if (ch >= 'A' && ch <= 'Z') gi = 10 + ch - 'A';
    else if (ch >= 'a' && ch <= 'z') gi = 10 + ch - 'a';
    if (gi >= 0)
      for (int row = 0; row < 5; row++)
        for (int col = 0; col < 3; col++)
          if (FONT3X5[gi][row] & (4 >> col))
            fill_rect(c, tx + col * scale, ty + row * scale, (float)scale, (float)scale, r, g, b, a);
    tx += 4 * scale;
  }
}
void color_of(Core& c, uint32_t col, uint8_t& r, uint8_t& g, uint8_t& b, uint8_t& a) {
  r = g = b = 0; a = 255;
  if (!col) return;
  auto q = [](float v) { return (uint8_t)std::min(255.0f, std::max(0.0f, v * 255)); };
  r = q(fbits(c.mem.read32(col + 4))); g = q(fbits(c.mem.read32(col + 8)));
  b = q(fbits(c.mem.read32(col + 12))); a = q(fbits(c.mem.read32(col + 16)));
}
void draw_view(Core& c, uint32_t v, float ox, float oy) {
  if (!v || c.mem.read32(v + 24)) return;   // hidden views draw nothing
  if (fbits(c.mem.read32(v + 20)) <= 0.01f) return;   // fully transparent
  float r[4]; get_rect(c, v, r);
  float x = ox + r[0], y = oy + r[1], w = r[2], h = r[3];
  std::string cls = c.objc_class_name_at(c.mem.read32(v));
  if (cls.empty()) {
    auto it = c.objc_obj_class.find(v);
    if (it != c.objc_obj_class.end()) cls = it->second;
  }
  if (cls == "UIImageView") {
    uint32_t img = c.mem.read32(v + 28);
    if (img) draw_image(c, img, x, y, w, h);
  } else if (cls == "UILabel") {
    uint32_t txt = c.mem.read32(v + 28), col = c.mem.read32(v + 32), fnt = c.mem.read32(v + 36);
    uint8_t cr, cg, cb, ca; color_of(c, col, cr, cg, cb, ca);
    float fs = fnt ? fbits(c.mem.read32(fnt + 4)) : 17.0f;
    draw_text(c, str_of(c, txt), x, y, w, h, cr, cg, cb, ca, fs, false);
  } else if (cls == "UIButton") {
    // A rounded rect button: a light face, a gray edge and the title in the
    // middle. The corners are cut by two pixels to give the rounded look.
    uint8_t face = 246, edge = 150;
    fill_rect(c, x + 2, y, w - 4, h, face, face, face, 255);
    fill_rect(c, x, y + 2, w, h - 4, face, face, face, 255);
    fill_rect(c, x + 2, y, w - 4, 1, edge, edge, edge, 255);
    fill_rect(c, x + 2, y + h - 1, w - 4, 1, edge, edge, edge, 255);
    fill_rect(c, x, y + 2, 1, h - 4, edge, edge, edge, 255);
    fill_rect(c, x + w - 1, y + 2, 1, h - 4, edge, edge, edge, 255);
    uint32_t title = c.mem.read32(v + 40);
    if (getenv("ASTRAL_FBDBG")) fprintf(stderr, "btn %08x at %.0f,%.0f %.0fx%.0f title=%08x\n", v, x, y, w, h, title);
    if (title) draw_text(c, str_of(c, title), x, y, w, h, 40, 60, 120, 255, 16.0f, true);
  } else {
    uint32_t col = c.mem.read32(v + 28);
    // Only a real UIColor paints. A program's own view keeps other values in
    // the same place, and a colour test keeps that picture from being covered.
    auto col_cls = [&](uint32_t o) {
      std::string s = c.objc_class_name_at(c.mem.read32(o));
      if (s.empty()) { auto it = c.objc_obj_class.find(o); if (it != c.objc_obj_class.end()) s = it->second; }
      return s;
    };
    // Only the UIKit containers we model paint a background. A program's own
    // view (EAGLView and the like) paints in OpenGL or with its own -drawRect:,
    // which the GL framebuffer already holds.
    static const char* kPaints[] = { "UIView", "UIWindow", "UIControl", "UIButton", "UISwitch",
                                     "UISlider", "UISegmentedControl", "UITableViewCell", "UIProgressView" };
    bool paints = false;
    for (const char* p : kPaints) if (cls == p) { paints = true; break; }
    if (col && paints && col_cls(col) == "UIColor" && !(c.ui_skip_window_bg && v == c.ui_window)) {
      uint8_t cr, cg, cb, ca; color_of(c, col, cr, cg, cb, ca);
      fill_rect(c, x, y, w, h, cr, cg, cb, ca);
    }
  }
  auto it = c.view_subviews.find(v);
  if (it != c.view_subviews.end())
    for (uint32_t sv : it->second) draw_view(c, sv, x, y);
}

}  // namespace uikit_detail

// The deepest visible view at a point, in window coordinates.
// A view holds its frame in its parent's coordinates, so the walk down the tree
// must carry the parent's origin. Without it a tap never reaches a subview that
// sits away from 0,0, such as a button inside a dialog.
static uint32_t hit_at(Core& c, uint32_t v, float x, float y, float ox, float oy) {
  if (!v || c.mem.read32(v + 24) || uikit_detail::fbits(c.mem.read32(v + 20)) <= 0.01f) return 0;
  float r[4];
  uikit_detail::get_rect(c, v, r);
  float vx = ox + r[0], vy = oy + r[1];
  if (x < vx || y < vy || x >= vx + r[2] || y >= vy + r[3]) return 0;
  auto it = c.view_subviews.find(v);
  if (it != c.view_subviews.end())
    for (auto sub = it->second.rbegin(); sub != it->second.rend(); ++sub) {
      uint32_t h = hit_at(c, *sub, x, y, vx, vy);
      if (h) return h;
    }
  return v;
}

uint32_t Core::view_hit_test(uint32_t v, float x, float y) { return hit_at(*this, v, x, y, 0, 0); }

// A tap on a control runs the actions stored by -addTarget:action:forControlEvents:.
void Core::tap_controls(float x, float y) {
  uint32_t hit = ui_window ? view_hit_test(ui_window, x, y) : 0;
  if (getenv("ASTRAL_UITAPDBG")) {
    std::string cls;
    if (hit) {
      cls = objc_class_name_at(mem.read32(hit));
      auto it = objc_obj_class.find(hit);
      if (cls.empty() && it != objc_obj_class.end()) cls = it->second;
    }
    fprintf(stderr, "TAP %.0f,%.0f -> %s %08x (controls %zu)\n", x, y, cls.c_str(), hit, control_targets.size());
    // Every view under the point, top-most first, to see what swallows a tap.
    std::function<void(uint32_t, int)> dump = [&](uint32_t v, int depth) {
      if (!v) return;
      float r[4];
      uikit_detail::get_rect(*this, v, r);
      std::string n = objc_class_name_at(mem.read32(v));
      if (n.empty()) { auto it = objc_obj_class.find(v); if (it != objc_obj_class.end()) n = it->second; }
      unsigned hid = mem.read32(v + 24);
      if (x >= r[0] && y >= r[1] && x < r[0] + r[2] && y < r[1] + r[3])
        fprintf(stderr, "  tap %s %08x %.0f,%.0f %.0fx%.0f hid=%u targets=%zu\n", n.c_str(), v, r[0], r[1], r[2], r[3], hid,
                control_targets.count(v));
      auto it = view_subviews.find(v);
      if (it == view_subviews.end() || depth > 3) return;
      for (uint32_t sv : it->second) dump(sv, depth + 1);
    };
    dump(ui_window, 0);
  }
  for (int hop = 0; hop < 8 && hit; hop++) {
    auto it = control_targets.find(hit);
    if (it != control_targets.end()) {
      for (auto& t : it->second)
        if (t.target) objc_call(t.target, t.sel, { hit });
      return;
    }
    auto sup = view_superview.find(hit);
    hit = sup == view_superview.end() ? 0 : sup->second;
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
void Core::make_window_landscape() {
  if (ui_fb_w <= ui_fb_h) return;             // a portrait session is already right
  const float pw = (float)(ui_fb_w < ui_fb_h ? ui_fb_w : ui_fb_h);   // 320
  const float ph = (float)(ui_fb_w < ui_fb_h ? ui_fb_h : ui_fb_w);   // 480
  std::vector<uint32_t> wins;
  if (ui_window) wins.push_back(ui_window);
  for (auto& kv : objc_obj_class)
    if (kv.second == "UIWindow" && kv.first != ui_window) wins.push_back(kv.first);
  for (uint32_t win : wins) {
    std::function<void(uint32_t)> turn = [&](uint32_t v) {
      float r[4];
      uikit_detail::get_rect(*this, v, r);
      if (r[2] == pw && r[3] == ph) uikit_detail::set_rect(*this, v, r[0], r[1], ph, pw);
      auto it = view_subviews.find(v);
      if (it != view_subviews.end())
        for (uint32_t sv : it->second) turn(sv);
    };
    turn(win);
  }
  // The GL framebuffer is the window's drawable. If the game already made it
  // at the portrait size, give it the landscape size too before anything drew.
  if (gl_ctx && gl_ctx->fb_w == (uint32_t)pw && gl_ctx->fb_h == (uint32_t)ph) gl_ctx->resize_fb((uint32_t)ph, (uint32_t)pw);
}

}  // namespace astral
