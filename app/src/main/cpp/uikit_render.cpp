// AstralHLE core: composes the UIKit view tree into ui_fb.
#include "core.h"
#include "gles.h"
#include "stb_image_write.h"
#include "uikit_detail.h"
#include <cstdint>
#include <vector>

namespace astral {
using namespace uikit_detail;

// Composes the whole view tree into ui_fb (RGBA8888, top row first).
void Core::render_ui() {
  const size_t npix = (size_t)ui_fb_w * ui_fb_h;
  if (ui_fb.size() != npix * 4) ui_fb.resize(npix * 4);
  // ui_fb holds bytes in R,G,B,A order (the PNG writer and blend() use them
  // that way), so a GL pixel must be swapped before it goes in.
  uint32_t* dst = (uint32_t*)ui_fb.data();
  uint32_t root = ui_window;
  if (!root || view_subviews[root].empty()) {
    if (last_view_controller) {
      auto it = objc_obj_payload.find(last_view_controller);
      if (it != objc_obj_payload.end()) root = it->second;
    }
  }
  // Games that draw with OpenGL ES keep their picture in the software GL
  // framebuffer (0xAARRGGBB). Blit it first, then draw the UIKit views (labels,
  // buttons) on top.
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
  if (root) draw_view(*this, root, 0, 0);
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
