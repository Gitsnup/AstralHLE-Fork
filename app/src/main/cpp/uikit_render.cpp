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
  ui_fb.assign((size_t)ui_fb_w * ui_fb_h * 4, 0);
  for (size_t i = 0; i < ui_fb.size(); i += 4) ui_fb[i + 3] = 255;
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
    for (uint32_t y = 0; y < ui_fb_h; y++) {
      uint32_t sy = (uint32_t)((uint64_t)y * gh / ui_fb_h);
      for (uint32_t x = 0; x < ui_fb_w; x++) {
        uint32_t sx = (uint32_t)((uint64_t)x * gw / ui_fb_w);
        uint32_t p = gl_ctx->fb[(size_t)sy * gw + sx];
        uint8_t* d = &ui_fb[((size_t)y * ui_fb_w + x) * 4];
        d[0] = (uint8_t)(p >> 16); d[1] = (uint8_t)(p >> 8); d[2] = (uint8_t)p; d[3] = (uint8_t)(p >> 24);
      }
    }
  }
  if (root) draw_view(*this, root, 0, 0);
}

bool Core::save_ui_png(const std::string& path) {
  render_ui();
  return stbi_write_png(path.c_str(), (int)ui_fb_w, (int)ui_fb_h, 4, ui_fb.data(), (int)ui_fb_w * 4) != 0;
}

}  // namespace astral
