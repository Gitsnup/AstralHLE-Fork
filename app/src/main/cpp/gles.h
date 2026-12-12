// AstralHLE core: software OpenGL ES 1.1 renderer (fixed-function subset).
// Renders into an RGBA8888 framebuffer owned by the context, so both the host
// CLI (screenshots) and the Android app (blit to a Surface) share one path.
#pragma once
#include <cstdint>
#include <map>
#include <vector>

namespace astral {

class Core;

struct GlTexture {
  uint32_t w = 0, h = 0;
  std::vector<uint32_t> px;                  // RGBA8888, row 0 = top
};

struct GlCtx {
  // matrices (column-major, GL order)
  float model[16], proj[16], texm[16];
  bool texm_used = false;                    // the game set a texture matrix
  int matrix_mode = 0x1700;                  // GL_MODELVIEW
  bool mvp_dirty = true;
  float mvp[16];

  // state
  bool tex2d = false, blend = false, depth_test = false, scissor = false, alpha_test = false;
  uint32_t cur_tex = 0;
  std::map<uint32_t, GlTexture> texs;
  uint32_t next_tex_id = 1;

  // client arrays
  uint32_t va_vertex = 0, va_texcoord = 0, va_color = 0, va_normal = 0;
  uint32_t va_stride = 0, ta_stride = 0, ca_stride = 0, na_stride = 0;
  uint8_t vsize = 0, tsize = 0, csize = 0, nsize = 0;
  uint32_t vtype = 0, ttype = 0, ctype = 0, ntype = 0;
  bool vertex_en = false, texcoord_en = false, color_en = false, normal_en = false;

  // matrix stacks
  std::vector<float> stack_mv, stack_proj, stack_tx;

  float cur_color[4] = {1, 1, 1, 1};
  uint32_t blend_src = 1, blend_dst = 0;     // GL_ONE, GL_ZERO
  uint32_t tex_min = 0x2601, tex_mag = 0x2601;
  uint32_t tex_wrap_s = 0x812F, tex_wrap_t = 0x812F;
  float clear_color[4] = {0, 0, 0, 1};
  uint32_t viewport[4] = {0, 0, 320, 480};
  uint32_t scissor_box[4] = {0, 0, 320, 480};
  float tex_env_color[4] = {0, 0, 0, 0};
  uint32_t tex_env_mode = 0x1C01;            // GL_MODULATE
  uint32_t active_texture = 0;               // GL_TEXTURE0 only used

  // framebuffer (RGBA8888, top row first), sized to the viewport in use
  uint32_t fb_w = 320, fb_h = 480;
  std::vector<uint32_t> fb;

  // frame stats for the report
  uint64_t draw_calls = 0;

  void resize_fb(uint32_t w, uint32_t h);
  void update_mvp();
};

GlCtx* gl_ctx_create();
void gl_ctx_destroy(GlCtx* ctx);
void install_gl_hle(Core& c);                // registers all _gl* HLE entries


bool gl_dump_png(Core& c, const char* path);

}  // namespace astral
