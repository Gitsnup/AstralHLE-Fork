// AstralHLE core: helpers shared by the UIKit HLE source files.
#pragma once
#include "core.h"
#include <cstdint>
#include <string>
#include <vector>

namespace astral {
namespace uikit_detail {

float fbits(uint32_t b);
uint32_t b32(float f);
void set_rect(Core& c, uint32_t obj, float x, float y, float w, float h);
void get_rect(Core& c, uint32_t obj, float r[4]);
void write_rect(Core& c, uint32_t dest, float x, float y, float w, float h);
uint32_t nsstring(Core& c, const std::string& s);
uint32_t nsdata(Core& c, const std::vector<uint8_t>& bytes);
uint32_t cg_context(Core& c, uint32_t w, uint32_t h);
void blend(Core& c, int x, int y, uint8_t r, uint8_t g, uint8_t b, uint8_t a);
void fill_rect(Core& c, float x, float y, float w, float h, uint8_t r, uint8_t g, uint8_t b, uint8_t a);
void draw_image(Core& c, uint32_t img, float x, float y, float w, float h);
std::string str_of(Core& c, uint32_t obj);
void draw_text(Core& c, const std::string& s, float x, float y, float w, float h,
               uint8_t r, uint8_t g, uint8_t b, uint8_t a, float font_size, bool center = false);
void color_of(Core& c, uint32_t col, uint8_t& r, uint8_t& g, uint8_t& b, uint8_t& a);
void draw_view(Core& c, uint32_t v, float ox, float oy);

// Rest of the UIKit method table; install_uikit_hle calls it.
void install_uikit_views(Core& core);

}  // namespace uikit_detail
}  // namespace astral
