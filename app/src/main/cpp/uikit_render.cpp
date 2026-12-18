// AstralHLE core: composes the UIKit view tree into ui_fb.
#include "core.h"
#include "gles.h"
#include "stb_image_write.h"
#include "uikit_detail.h"
#include <cstdint>
#include <vector>

namespace astral {
using namespace uikit_detail;

// Old iPhone OS apps (before iOS 8) lay out in the portrait screen and let
// UIKit turn the window to the interface orientation. Such a game draws its
// landscape picture into a portrait OpenGL framebuffer while the session
// composes at the landscape size. Returns 1 to turn the picture 90 degrees
// counter-clockwise (landscape right, home button on the right), 2 to turn it
// clockwise (landscape left), 0 for no turn.
int Core::present_rotation() const {
  if (!gl_ctx || gl_draws == 0 || !gl_ctx->fb_w || !gl_ctx->fb_h || gl_ctx->fb.empty()) return 0;
  if (ui_fb_w <= ui_fb_h) return 0;             // the screen itself is portrait
  if (gl_ctx->fb_w >= gl_ctx->fb_h) return 0;   // the game draws the landscape picture directly
  int o = ui_status_bar_orientation ? ui_status_bar_orientation
        : plist_orientation ? plist_orientation : 3;
  if (o == 3) return 1;   // UIInterfaceOrientationLandscapeRight
  if (o == 4) return 2;   // UIInterfaceOrientationLandscapeLeft
  return 0;
}

// Composes the whole view tree into ui_fb (RGBA8888, top row first).
void Core::render_ui() {
  // ASTRAL_GLSHOT=path: write the raw GL framebuffer once, to see what the game drew.
  static const char* glshot = getenv("ASTRAL_GLSHOT");
  static bool glshot_done = false;
  if (glshot && !glshot_done && gl_ctx) { glshot_done = true; gl_dump_png(*this, glshot); }
  const size_t npix = (size_t)ui_fb_w * ui_fb_h;
  if (ui_fb.size() != npix * 4) ui_fb.resize(npix * 4);
  // ui_fb holds bytes in R,G,B,A order (the PNG writer and blend() use them
  // that way), so a GL pixel must be swapped before it goes in.
  uint32_t root = ui_window;
  if (!root || view_subviews[root].empty()) {
    if (last_view_controller) {
      auto it = objc_obj_payload.find(last_view_controller);
      if (it != objc_obj_payload.end()) root = it->second;
    }
  }
  auto count_white = [](uint32_t w, uint32_t h, const std::vector<uint8_t>& fb) {
    uint32_t white = 0;
    for (size_t i = 0; i < (size_t)w * h; i++) {
      const uint8_t* p = &fb[i * 4];
      if (p[0] > 240 && p[1] > 240 && p[2] > 240) white++;
    }
    return white;
  };
  static const bool fbdbg = getenv("ASTRAL_FBDBG") != nullptr;
  uint32_t white_before = 0, white_after = 0;
  // Games that draw with OpenGL ES keep their picture in the software GL
  // framebuffer (0xAARRGGBB). Blit it first, then draw the UIKit views (labels,
  // buttons) on top.
  ui_skip_window_bg = gl_ctx && gl_draws > 0;
  const int rot = present_rotation();
  if (rot != 0) {
    // Turned presentation: compose the frame in the game's portrait space
    // (one GL pixel per point), then turn the whole picture into ui_fb. UIKit
    // views and touches use the same portrait space as on the device.
    const uint32_t gw = gl_ctx->fb_w, gh = gl_ctx->fb_h;
    const uint32_t sw = ui_fb_w, sh = ui_fb_h;
    std::vector<uint8_t> screen;
    screen.swap(ui_fb);                       // ui_fb becomes the portrait staging buffer
    ui_fb.assign((size_t)gw * gh * 4, 0);
    uint32_t* sdst = (uint32_t*)ui_fb.data();
    for (size_t i = 0; i < (size_t)gw * gh; i++) sdst[i] = 0xFF000000u;
    ui_fb_w = gw; ui_fb_h = gh;
    const uint32_t* src = gl_ctx->fb.data();   // top row first, as put_pixel stores it
    for (uint32_t y = 0; y < gh; y++) {
      const uint32_t* row = src + (size_t)y * gw;
      uint32_t* out = sdst + (size_t)y * gw;
      for (uint32_t x = 0; x < gw; x++)
        out[x] = (__builtin_bswap32(row[x]) >> 8) | 0xFF000000u;   // 0xAARRGGBB -> R,G,B,A bytes
    }
    if (fbdbg) white_before = count_white(gw, gh, ui_fb);
    if (root) draw_view(*this, root, 0, 0);
    if (fbdbg) white_after = count_white(gw, gh, ui_fb);
    // Turn the portrait frame into the screen buffer.
    const uint32_t* in32 = (const uint32_t*)ui_fb.data();
    uint32_t* out32 = (uint32_t*)screen.data();
    for (uint32_t yd = 0; yd < sh; yd++) {
      for (uint32_t xd = 0; xd < sw; xd++) {
        uint32_t sx, sy;
        if (rot == 1) {
          sx = gw - 1 - (uint32_t)((uint64_t)yd * gw / sh);
          sy = (uint32_t)((uint64_t)xd * gh / sw);
        } else {
          sx = (uint32_t)((uint64_t)yd * gw / sh);
          sy = gh - 1 - (uint32_t)((uint64_t)xd * gh / sw);
        }
        out32[(size_t)yd * sw + xd] = in32[(size_t)sy * gw + sx];
      }
    }
    ui_fb.swap(screen);
    ui_fb_w = sw; ui_fb_h = sh;
  } else {
    uint32_t* dst = (uint32_t*)ui_fb.data();
    if (gl_ctx && gl_draws > 0 && gl_ctx->fb_w && gl_ctx->fb_h && !gl_ctx->fb.empty()) {
      uint32_t gw = gl_ctx->fb_w, gh = gl_ctx->fb_h;
      // The GL and UI sizes rarely change, so keep the source column and row
      // offsets and copy one 32-bit pixel at a time.
      if (ui_blit_x_.size() != ui_fb_w || ui_blit_y_.size() != ui_fb_h ||
          ui_blit_fb_w_ != gw || ui_blit_fb_h_ != gh || ui_blit_w_ != ui_fb_w || ui_blit_h_ != ui_fb_h) {
        ui_blit_x_.resize(ui_fb_w);
        ui_blit_y_.resize(ui_fb_h);
        for (uint32_t x = 0; x < ui_fb_w; x++) ui_blit_x_[x] = (uint32_t)((uint64_t)x * gw / ui_fb_w);
        for (uint32_t y = 0; y < ui_fb_h; y++) ui_blit_y_[y] = (uint32_t)((uint64_t)y * gh / ui_fb_h) * gw;
        ui_blit_fb_w_ = gw; ui_blit_fb_h_ = gh; ui_blit_w_ = ui_fb_w; ui_blit_h_ = ui_fb_h;
      }
      const uint32_t* src = gl_ctx->fb.data();
      for (uint32_t y = 0; y < ui_fb_h; y++) {
        const uint32_t* row = src + ui_blit_y_[y];
        uint32_t* out = dst + (size_t)y * ui_fb_w;
        for (uint32_t x = 0; x < ui_fb_w; x++)
          out[x] = (__builtin_bswap32(row[ui_blit_x_[x]]) >> 8) | 0xFF000000u;   // 0xAARRGGBB -> R,G,B,A bytes
      }
    } else {
      for (size_t i = 0; i < npix; i++) dst[i] = 0xFF000000u;
    }
    if (fbdbg) white_before = count_white(ui_fb_w, ui_fb_h, ui_fb);
    if (root) draw_view(*this, root, 0, 0);
    if (fbdbg) white_after = count_white(ui_fb_w, ui_fb_h, ui_fb);
  }
  if (fbdbg) {
    std::string rc = objc_class_name_at(mem.read32(root));
    if (rc.empty()) { auto it = objc_obj_class.find(root); if (it != objc_obj_class.end()) rc = it->second; }
    std::string subs;
    for (uint32_t sv : view_subviews[root]) {
      std::string sc = objc_class_name_at(mem.read32(sv));
      if (sc.empty()) { auto it = objc_obj_class.find(sv); if (it != objc_obj_class.end()) sc = it->second; }
      float r[4];
      for (int i = 0; i < 4; i++) r[i] = uikit_detail::fbits(mem.read32(sv + 4 + i * 4));
      char b[128];
      snprintf(b, sizeof b, " [%s %08x %.0fx%.0f hid=%u]", sc.c_str(), sv, r[2], r[3], mem.read32(sv + 24));
      subs += b;
    }
    fprintf(stderr, "FB root=%08x '%s' subs=%zu%s gl_draws=%llu glfb=%ux%u uifb=%ux%u rot=%d white_before=%u white_after=%u\n", root,
            rc.c_str(), view_subviews[root].size(), subs.c_str(), (unsigned long long)gl_draws, gl_ctx ? gl_ctx->fb_w : 0,
            gl_ctx ? gl_ctx->fb_h : 0, ui_fb_w, ui_fb_h, rot, white_before, white_after);
  }
}

// UIKit lays out a view before it is drawn. Guest views that define their own
// -layoutSubviews: (EAGLView) need this, because they build the GL framebuffer
// and read the drawable size there.
void Core::layout_guest_views() {
  for (auto& kv : objc_obj_class) {
    auto gc = objc_classes.find(kv.second);
    if (gc == objc_classes.end()) continue;
    auto it = gc->second.guest_methods.find("layoutSubviews");
    if (it == gc->second.guest_methods.end()) continue;
    uint32_t self = kv.first, imp = it->second;
    call_guest(imp, { self });
  }
}

bool Core::save_ui_png(const std::string& path) {
  render_ui();
  return stbi_write_png(path.c_str(), (int)ui_fb_w, (int)ui_fb_h, 4, ui_fb.data(), (int)ui_fb_w * 4) != 0;
}

}  // namespace astral
