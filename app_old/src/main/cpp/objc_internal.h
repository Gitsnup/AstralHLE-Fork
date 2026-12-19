// AstralHLE core: declarations shared by the Objective-C runtime source files.
#pragma once
#include "core.h"
#include <cstdint>
#include <string>
#include <vector>

namespace astral {

// Routes "Class|selector" keys into the message-dispatch table and plain C
// function names into the import table.
struct Fwd {
  Core& c;
  HleFn& operator[](const std::string& k) { return k.find('|') == std::string::npos ? c.fns[k] : c.objc_methods[k]; }
};

std::string hex(uint32_t v);
float f32b(uint32_t b);
uint32_t nsstring(Core& c, const std::string& s);
std::string nsstring_read(Core& c, uint32_t obj);
uint32_t nsdata(Core& c, const std::vector<uint8_t>& bytes);
std::string host_path(Core& c, const std::string& gpath, bool write = false);
bool prepare_sandbox(Core& c);
uint32_t read_file_as_nsdata(Core& c, const std::string& gpath);
uint32_t image_from_file(Core& c, const std::string& gpath);
uint32_t cg_context(Core& c, uint32_t data, uint32_t w, uint32_t h, uint32_t bpr);
uint32_t nsarray(Core& c, const std::vector<uint32_t>& items);
void nsarray_append(Core& c, uint32_t self, uint32_t value);
float fbits(uint32_t b);
uint32_t b32(float f);
void set_rect(Core& c, uint32_t obj, float x, float y, float w, float h);
void get_rect(Core& c, uint32_t obj, float r[4]);
void write_rect(Core& c, uint32_t dest, float x, float y, float w, float h);
bool read_bundle_file(Core& c, const std::string& path, std::vector<uint8_t>& out);

void install_objc_hle_ui(Fwd& F);
void install_objc_hle_data(Fwd& F);
void install_objc_hle_audio(Fwd& F);
void install_objc_hle_runtime(Fwd& F);

}  // namespace astral
