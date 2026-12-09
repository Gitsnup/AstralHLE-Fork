// AstralHLE core: Objective-C runtime layer - class loading, message dispatch and
// high-level emulation of the Foundation / UIKit / OpenGLES / OpenAL / AudioToolbox
// surface that iPhone OS games of this era touch.
#include "core.h"
#include "gles.h"
#include <zlib.h>
#include <cstdio>
#include <algorithm>
#include <cctype>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>

#define STB_IMAGE_IMPLEMENTATION
#define STBI_ONLY_PNG
#define STBI_NO_STDIO
#define STBI_NO_PNG
#include "stb_image.h"

namespace astral {

namespace {

std::string hex(uint32_t v) { char b[16]; snprintf(b, sizeof b, "0x%08x", v); return b; }
float f32b(uint32_t b) { float f; memcpy(&f, &b, 4); return f; }

// ---- NSString objects: isa at +0, payload C string pointer at +4
uint32_t nsstring(Core& c, const std::string& s) {
  uint32_t obj = c.objc_new_object("NSString", 8);
  c.mem.write32(obj + 4, c.alloc_cstr(s));
  return obj;
}
std::string nsstring_read(Core& c, uint32_t obj) {
  if (!obj) return std::string();
  uint32_t p4 = c.mem.read32(obj + 4), p8 = c.mem.read32(obj + 8);
  // HLE-created NSString keeps its char* payload at +4; a compiler CF constant
  // string is {isa, flags(0x7c8), data(+8), length(+12)}.
  uint32_t p = (p4 < 0x1000 && p8 >= 0x1000) ? p8 : p4;
  if (!p) return std::string();
  return c.mem.cstring(p, 8192);
}
uint32_t nsdata(Core& c, const std::vector<uint8_t>& bytes) {
  uint32_t obj = c.objc_new_object("NSData", 12);
  uint32_t buf = c.guest_alloc((uint32_t)std::max<size_t>(bytes.size(), 1));
  if (!bytes.empty()) c.mem.write_bytes(buf, bytes.data(), bytes.size());
  c.mem.write32(obj + 4, (uint32_t)bytes.size());
  c.mem.write32(obj + 8, buf);
  return obj;
}

// Map guest paths to host files when a bundle directory is provided.
std::string host_path(Core& c, const std::string& gpath) {
  std::string appdir = "/" + c.app_name + ".app";
  size_t k = gpath.find(appdir + "/");
  if (k != std::string::npos && !c.bundle_dir.empty())
    return c.bundle_dir + "/" + gpath.substr(k + appdir.size() + 1);
  k = gpath.find("Documents/");
  if (k != std::string::npos && !c.bundle_dir.empty())
    return c.bundle_dir + "/../Documents/" + gpath.substr(k + 10);
  return std::string();
}
// Apple CgBI PNG decoder (Xcode-optimized iOS PNGs: raw-deflate IDATs,
// BGRA premultiplied pixels). Returns true and fills w/h/rgba on success.
static bool cbi_png_decode(const std::vector<uint8_t>& file, uint32_t& w, uint32_t& h, std::vector<uint8_t>& rgba) {
  auto be32 = [&](size_t o) -> uint32_t { return o + 4 <= file.size() ? (file[o] << 24) | (file[o+1] << 16) | (file[o+2] << 8) | file[o+3] : 0; };
  auto type_at = [&](size_t o) -> std::string { if (o + 4 > file.size()) return {}; return std::string((const char*)&file[o], 4); };
  if (file.size() < 12 || memcmp(file.data(), "\x89PNG\r\n\x1a\n", 8)) return false;
  size_t off = 8;
  bool is_cbi = false;
  uint32_t pw = 0, ph = 0;
  std::string idat;
  while (off + 8 <= file.size()) {
    uint32_t len = be32(off);
    std::string typ = type_at(off + 4);
    if (typ == "CgBI") is_cbi = true;
    else if (typ == "IHDR") { pw = be32(off + 8); ph = be32(off + 12); if (file[off + 16] != 8 || file[off + 17] != 6) return false; }  // 8-bit RGBA only
    else if (typ == "IDAT") idat.append((const char*)&file[off + 8], len ? len : 0);
    else if (typ == "IEND") break;
    off += 12 + len;
  }
  if (!is_cbi || !pw || !ph || idat.empty()) { if (getenv("ASTRAL_PNGDBG")) fprintf(stderr, "[png] gate fail cbi=%d pw=%u ph=%u idat=%zu\n", (int)is_cbi, pw, ph, idat.size()); return false; }
  // raw stream = per-row filter byte + 4 bytes/px (CgBI keeps PNG row filtering)
  size_t raw_need = (size_t)pw * ph * 4 + ph;
  std::vector<uint8_t> raw(raw_need);
  z_stream zs = {};
  if (inflateInit2(&zs, -15) != Z_OK) return false;
  zs.next_in = (Bytef*)idat.data();
  zs.avail_in = (uInt)idat.size();
  zs.next_out = raw.data();
  zs.avail_out = (uInt)raw.size();
  inflate(&zs, Z_FINISH);            // CgBI streams lack the adler32 tail: expect Z_BUF_ERROR with all output produced
  inflateEnd(&zs);
  if (zs.total_out != raw.size()) return false;
  // unfilter
  size_t stride = (size_t)pw * 4;
  std::vector<uint8_t> px(stride * ph, 0);
  const uint8_t* src = raw.data();
  size_t in_off = 0;
  for (uint32_t y = 0; y < ph; y++) {
    if (in_off >= raw.size()) return false;
    uint8_t ft = src[in_off++];
    uint8_t* row = &px[y * stride];
    uint8_t* prev = y ? &px[(y - 1) * stride] : nullptr;
    if (in_off + stride > raw.size()) return false;
    memcpy(row, src + in_off, stride); in_off += stride;
    for (uint32_t i = 0; i < stride; i++) {
      uint8_t a = i >= 4 ? row[i - 4] : 0, b = prev ? prev[i] : 0, c = (i >= 4 && prev) ? prev[i - 4] : 0;
      switch (ft) {
        case 1: row[i] += a; break;
        case 2: row[i] += b; break;
        case 3: row[i] += (uint8_t)((a + b) / 2); break;
        case 4: { int p = a + b - c, pa = abs(p - a), pb = abs(p - b), pc = abs(p - c);
                  row[i] += (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c); break; }
      }
    }
  }
  // BGRA premultiplied -> straight RGBA
  rgba.resize(stride * ph);
  for (size_t i = 0; i < stride * ph; i += 4) {
    uint8_t b = px[i], g = px[i + 1], r = px[i + 2], a = px[i + 3];
    if (a && a < 255) { r = (uint16_t)r * 255 / a; g = (uint16_t)g * 255 / a; b = (uint16_t)b * 255 / a; }
    rgba[i] = r; rgba[i + 1] = g; rgba[i + 2] = b; rgba[i + 3] = a;
  }
  w = pw; h = ph;
  return true;
}

bool read_host_file(Core& c, const std::string& path, std::vector<uint8_t>& out) {
  std::ifstream in(path, std::ios::binary);
  if (!in) return false;
  out.assign((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  return true;
}

uint32_t read_file_as_nsdata(Core& c, const std::string& gpath) {
  std::vector<uint8_t> bytes;
  std::string hp = host_path(c, gpath);
  if (hp.empty()) hp = gpath;   // path may already be a host path
  if (!read_host_file(c, hp, bytes)) return 0;
  return nsdata(c, bytes);
}

// UIImage objects: isa+0, width+4, height+8, RGBA data+12
uint32_t image_from_file(Core& c, const std::string& gpath) {
  std::vector<uint8_t> bytes;
  std::string hp = host_path(c, gpath);
  if (getenv("ASTRAL_PNGDBG")) { c.out("[png] hp='"); c.out(hp); c.out("'\n"); }
  if (hp.empty()) hp = gpath;
  if (!read_host_file(c, hp, bytes)) { if (getenv("ASTRAL_PNGDBG")) { c.out("[png] read failed hp='"); c.out(hp); c.out("'\n"); } return 0; }
  if (getenv("ASTRAL_PNGDBG")) c.out("[png] bytes=" + std::to_string(bytes.size()) + "\n");
  uint32_t w = 0, h = 0;
  std::vector<uint8_t> px;
  bool have = cbi_png_decode(bytes, w, h, px);   // Xcode CgBI PNGs come first
  if (!have) {
    int cw = 0, ch = 0, comp = 0;
    unsigned char* p = stbi_load_from_memory(bytes.data(), (int)bytes.size(), &cw, &ch, &comp, 4);
    if (!p) return 0;
    w = (uint32_t)cw; h = (uint32_t)ch;
    px.assign(p, p + (size_t)w * h * 4);
    stbi_image_free(p);
  }
  uint32_t obj = c.objc_new_object("UIImage", 16);
  uint32_t buf = c.guest_alloc(w * h * 4);
  c.mem.write_bytes(buf, px.data(), (size_t)w * h * 4);
  c.mem.write32(obj + 4, w);
  c.mem.write32(obj + 8, (uint32_t)h);
  c.mem.write32(obj + 12, buf);
  return obj;
}

// CGContext objects: isa+0, data+4, width+8, height+12, bytesPerRow+16
uint32_t cg_context(Core& c, uint32_t data, uint32_t w, uint32_t h, uint32_t bpr) {
  uint32_t obj = c.objc_new_object("CGContext", 20);
  if (!data) { data = c.guest_alloc(std::max<uint32_t>(bpr * h, 4)); c.mem.fill(data, 0, bpr * h); }
  c.mem.write32(obj + 4, data);
  c.mem.write32(obj + 8, w);
  c.mem.write32(obj + 12, h);
  c.mem.write32(obj + 16, bpr);
  return obj;
}

// Minimal in-guest array used for NSArray / CFArray: isa+0, count+4, data ptr+8 (capacity 64)
uint32_t nsarray(Core& c, const std::vector<uint32_t>& items) {
  uint32_t obj = c.objc_new_object("NSArray", 12);
  uint32_t cap = std::max<uint32_t>((uint32_t)items.size(), 8);
  uint32_t buf = c.guest_alloc(cap * 4);
  for (size_t i = 0; i < items.size(); i++) c.mem.write32(buf + (uint32_t)(i * 4), items[i]);
  c.mem.write32(obj + 4, (uint32_t)items.size());
  c.mem.write32(obj + 8, buf);
  return obj;
}

// ---- view geometry helpers (HLE-created views keep their frame in the object)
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

}  // namespace

uint32_t Core::load_image(const std::string& name) {
  std::string base = (game_dir.empty() ? bundle_dir : game_dir) + "/" + name;
  uint32_t img = image_from_file(*this, base);
  if (!img) {
    size_t dot = name.rfind('.');
    if (dot == std::string::npos) img = image_from_file(*this, base + ".png");
  }
  return img;
}

// --------------------------------------------------------------------------
// Class loading: walk __objc_classlist / __objc_catlist and record every class
// the game defines, including its instance methods, class methods and superclass.
// Layouts are the iPhoneOS 2.x/3.x "ABI 2" (non-fragile) structures.
// --------------------------------------------------------------------------
void Core::load_objc_classes() {
  auto load_method_list = [&](uint32_t p, ObjcClass& cls) {
    if (!p || p >= 0xFFFF0000u) return;
    uint32_t raw = mem.read32(p), count = mem.read32(p + 4);
    uint32_t entsize = raw & ~3u;          // low 2 bits are method-list flags
    if (!entsize) entsize = 12;
    if (entsize > 64 || !count || count > 4096) return;
    for (uint32_t i = 0; i < count; i++) {
      uint32_t e = p + 8 + i * entsize;
      std::string sel = mem.cstring(mem.read32(e), 200);
      uint32_t imp = mem.read32(e + 8);
      // IMPs of Thumb methods have bit 0 set; keep the bit so dispatch can set
      // the Thumb state and mask it off before jumping.
      if (!sel.empty() && imp && (imp & ~1u) >= 0x1000u) cls.guest_methods[sel] = imp;
    }
  };

  for (auto& sec : info.secs) {
    bool classes = sec.name == "__objc_classlist";
    bool cats = sec.name == "__objc_catlist";
    if (!classes && !cats) continue;
    for (uint32_t i = 0; i < sec.size / 4; i++) {
      uint32_t p = mem.read32(sec.addr + i * 4);
      if (!p) continue;
      if (classes) {
        // class_t: isa(+0) super(+4) cache(+8) vtable(+12) ro(+16)
        uint32_t super = mem.read32(p + 4);
        uint32_t ro = mem.read32(p + 16);
        if (!ro) continue;
        // class_ro_t: flags(+0) instanceStart(+4) instanceSize(+8) layout(+12) name(+16) methods(+20)
        std::string name = mem.cstring(mem.read32(ro + 16), 128);
        if (name.empty()) continue;
        ObjcClass& cls = objc_classes[name];
        cls.name = name;
        cls.addr = p;
        cls.super_addr = super;
        cls.metaclass = mem.read32(p);
        cls.instance_size = mem.read32(ro + 8);
        load_method_list(mem.read32(ro + 20), cls);
        // class_ro_t.ivars: ivar_list_t { entsizeAndFlags, count, ivar_t[] }
        uint32_t ivars = mem.read32(ro + 28);
        if (ivars) {
          uint32_t es = mem.read32(ivars) & ~3u; if (!es) es = 20;
          uint32_t cnt = mem.read32(ivars + 4);
          if (es >= 12 && cnt < 1024) {
            for (uint32_t k = 0; k < cnt; k++) {
              uint32_t e = ivars + 8 + k * es;
              std::string in = mem.cstring(mem.read32(e + 4), 128);
              if (!in.empty()) objc_ivars[name][in] = mem.read32(mem.read32(e));
            }
          }
        }
        objc_class_by_addr[p] = name;
        if (cls.metaclass) {
          // metaclass: same layout; its ro holds the class methods
          uint32_t mro = mem.read32(cls.metaclass + 16);
          if (mro) load_method_list(mem.read32(mro + 20), cls);
          objc_class_by_addr[cls.metaclass] = name;
        }
      } else {
        // category_t: name(+0) cls(+4) instanceMethods(+8) classMethods(+12) protocols(+16)
        uint32_t cls_addr = mem.read32(p + 4);
        std::string target = objc_class_name_at(cls_addr);
        if (target.empty()) {
          auto it = objc_class_by_addr.find(cls_addr);
          if (it != objc_class_by_addr.end()) target = it->second;
        }
        if (target.empty()) continue;
        ObjcClass& cls = objc_classes[target];
        load_method_list(mem.read32(p + 8), cls);
        load_method_list(mem.read32(p + 12), cls);
      }
    }
  }
}

// --------------------------------------------------------------------------
// Message dispatch
// --------------------------------------------------------------------------
uint32_t Core::objc_class_addr(const std::string& cls) {
  auto it = objc_classes.find(cls);
  if (it != objc_classes.end()) return it->second.addr;
  return trap_addr("_OBJC_CLASS_$_" + cls);
}

uint32_t Core::objc_ivar_offset(const std::string& cls, const std::string& name) {
  std::string c = cls;
  for (int hop = 0; hop < 24 && !c.empty(); hop++) {
    auto it = objc_ivars.find(c);
    if (it != objc_ivars.end()) {
      auto jt = it->second.find(name);
      if (jt != it->second.end()) return jt->second;
    }
    auto gc = objc_classes.find(c);
    if (gc != objc_classes.end()) { c = gc->second.super_addr ? objc_class_name_at(gc->second.super_addr) : std::string(); continue; }
    auto hs = objc_hle_super.find(c);
    if (hs != objc_hle_super.end() && !hs->second.empty()) { c = hs->second; continue; }
    break;
  }
  return 0;
}

uint32_t Core::objc_superclass(uint32_t cls_addr) {
  std::string n = objc_class_name_at(cls_addr);
  if (n.empty()) return 0;
  auto it = objc_classes.find(n);
  if (it != objc_classes.end()) return it->second.super_addr;
  auto hs = objc_hle_super.find(n);
  if (hs != objc_hle_super.end() && !hs->second.empty()) return objc_class_addr(hs->second);
  return 0;
}

std::string Core::objc_class_name_at(uint32_t addr) {
  if (addr >= TRAP_BASE && addr < TRAP_END) {
    uint32_t id = (addr - TRAP_BASE) >> 2;
    if (id >= trap_names_.size()) return std::string();
    const std::string& n = trap_names_[id];
    const char* p = "_OBJC_CLASS_$_";
    size_t pl = strlen(p);
    if (n.size() > pl && n.compare(0, pl, p) == 0) return n.substr(pl);
    return std::string();
  }
  auto it = objc_class_by_addr.find(addr);
  if (it != objc_class_by_addr.end()) return it->second;
  return std::string();
}

// View-like HLE objects keep a frame, alpha, flags and a color/image pointer.
static bool view_like(const std::string& cls) {
  return cls == "UIView" || cls == "UIWindow" || cls == "UIImageView" || cls == "UILabel" ||
         cls == "UIControl" || cls == "UIButton" || cls == "UIScrollView" || cls == "UIWebView" ||
         cls == "UIAlertView" || cls == "UIActionSheet" || cls == "UIActivityIndicatorView" ||
         cls == "UIToolbar" || cls == "UINavigationBar" || cls == "UITabBar";
}

uint32_t Core::objc_new_object(const std::string& cls, uint32_t bytes) {
  uint32_t sz = bytes;
  if (view_like(cls) && sz < 40) sz = 40;
  auto it = objc_classes.find(cls);
  if (it != objc_classes.end() && it->second.instance_size > sz) sz = it->second.instance_size;
  uint32_t obj = guest_alloc(sz);
  mem.fill(obj, 0, sz);
  mem.write32(obj, objc_class_addr(cls));
  objc_obj_class[obj] = cls;
  return obj;
}

uint32_t Core::objc_sel_addr(const std::string& sel) {
  auto it = sel_ptrs_.find(sel);
  if (it != sel_ptrs_.end()) return it->second;
  uint32_t a = alloc_cstr(sel);
  sel_ptrs_[sel] = a;
  return a;
}

bool Core::objc_responds_to(const std::string& cls, const std::string& sel) {
  std::string c = cls;
  for (int hop = 0; hop < 24 && !c.empty(); hop++) {
    if (objc_methods.count(c + "|" + sel)) return true;
    auto gc = objc_classes.find(c);
    if (gc != objc_classes.end()) {
      if (gc->second.guest_methods.count(sel)) return true;
      c = gc->second.super_addr ? objc_class_name_at(gc->second.super_addr) : std::string();
      continue;
    }
    auto hs = objc_hle_super.find(c);
    if (hs != objc_hle_super.end() && !hs->second.empty()) { c = hs->second; continue; }
    break;
  }
  return sel == "init" || sel == "self" || sel == "class" || sel == "retain" || sel == "release" ||
         sel == "autorelease" || sel == "dealloc" || sel == "hash" || sel == "isEqual:" ||
         sel == "isKindOfClass:" || sel == "isMemberOfClass:" || sel == "respondsToSelector:" ||
         sel == "conformsToProtocol:" || sel == "description" || sel == "copy" || sel == "mutableCopy";
}

int Core::objc_send(uint32_t self, uint32_t sel_ptr, uint32_t super_start) {
  std::string sel = mem.cstring(sel_ptr, 200);
  if (sel.empty()) { stop_reason = "objc_msgSend with an empty selector"; return 0; }
  if (!self) {
    if (objc_stret_dest) for (int i = 0; i < 4; i++) mem.write32(objc_stret_dest + i * 4, 0);
    cpu.r[0] = 0;
    return 1;
  }
  std::string direct = objc_class_name_at(self);
  bool is_class = !direct.empty();
  std::string cls = is_class ? direct : std::string();
  if (cls.empty()) {
    auto it = objc_obj_class.find(self);
    if (it != objc_obj_class.end()) cls = it->second;
  }
  if (cls.empty()) {
    stop_reason = "objc_msgSend to unknown receiver " + hex(self) + " (selector '" + sel + "')";
    return 0;
  }

  if (objc_trace.size() < 3000) objc_trace.push_back((super_start ? "super:" : "") + cls + "|" + sel);

  std::string c = super_start ? objc_class_name_at(super_start) : cls;
  if (c.empty()) c = cls;
  for (int hop = 0; hop < 24; hop++) {
    if (c.empty()) break;
    auto hm = objc_methods.find(c + "|" + sel);
    if (hm != objc_methods.end()) {
      hle_calls++;
      recent_calls.push_back(c + "|" + sel);
      if (recent_calls.size() > 24) recent_calls.erase(recent_calls.begin());
      cpu.r[0] = self;   // stret calls put the return buffer in r0; handlers use r0 as self
      hm->second(*this);
      return exited ? 0 : 1;
    }
    auto gc = objc_classes.find(c);
    if (gc != objc_classes.end()) {
      auto gm = gc->second.guest_methods.find(sel);
      if (gm != gc->second.guest_methods.end()) {
        hle_calls++;
        recent_calls.push_back(c + "|" + sel + " (guest)");
        if (recent_calls.size() > 24) recent_calls.erase(recent_calls.begin());
        cpu.thumb = gm->second & 1;
        cpu.r[15] = gm->second & ~1u;   // tail-jump: lr still holds the caller's return address
        return 2;
      }
      uint32_t sup = gc->second.super_addr;
      c = sup ? objc_class_name_at(sup) : std::string();
      continue;
    }
    auto hs = objc_hle_super.find(c);
    if (hs != objc_hle_super.end() && !hs->second.empty()) { c = hs->second; continue; }
    break;   // HLE-only class: no superclass left to follow
  }

  // NSObject fallbacks
  if (is_class && (sel == "alloc" || sel == "allocWithZone:" || sel == "new")) {
    cpu.r[0] = objc_new_object(cls);
    return 1;
  }
  if (!is_class) {
    if (sel == "init" || sel == "initWithZone:") { cpu.r[0] = self; return 1; }
    if (sel == "self") { cpu.r[0] = self; return 1; }
    if (sel == "class") { cpu.r[0] = objc_class_addr(cls); return 1; }
    if (sel == "retain" || sel == "autorelease" || sel == "copy" || sel == "mutableCopy") { cpu.r[0] = self; return 1; }
    if (sel == "release" || sel == "dealloc") { cpu.r[0] = 0; return 1; }
    if (sel == "hash" || sel == "retainCount") { cpu.r[0] = self; return 1; }
    if (sel == "isEqual:") { cpu.r[0] = oarg(0) == self; return 1; }
    if (sel == "isKindOfClass:" || sel == "isMemberOfClass:") { cpu.r[0] = 1; return 1; }
    if (sel == "isProxy") { cpu.r[0] = 1; return 1; }
    if (sel == "description") { cpu.r[0] = nsstring(*this, "<" + cls + " " + hex(self) + ">"); return 1; }
    if (sel == "respondsToSelector:") {
      std::string q = mem.cstring(oarg(0), 100);
      cpu.r[0] = objc_responds_to(cls, q);
      return 1;
    }
    if (sel == "conformsToProtocol:") { cpu.r[0] = 1; return 1; }
  }
  if (!objc_missed.empty() && objc_missed.back() == cls + "|" + sel) {}
  else if (std::find(objc_missed.begin(), objc_missed.end(), cls + "|" + sel) == objc_missed.end())
    objc_missed.push_back(cls + "|" + sel);
  stop_pc = cpu.r[14] & ~1u;
  stop_class = cls;
  stop_selector = sel;
  std::string call_sym = symbol_near(stop_pc);
  stop_reason = "unhandled Objective-C message '" + sel + "' to " + cls + " (receiver " + hex(self) + ", from " + hex(stop_pc) +
                (call_sym.empty() ? "" : " in " + call_sym) + ")";
  // Bring-up mode: log the miss and keep going with nil (up to a cap), so one
  // run surfaces the full list of what a game needs instead of stopping at the first.
  if (objc_missed.size() < 64) {
    if (objc_stret_dest) for (int i = 0; i < 4; i++) mem.write32(objc_stret_dest + i * 4, 0);
    cpu.r[0] = 0;
    return 1;
  }
  return 0;
}

static std::string hexs(uint32_t v) { char b[16]; snprintf(b, sizeof b, "0x%08x", v); return b; }

static std::string objc_stop_text(Core& c, Stop s) {
  switch (s) {
    case Stop::Limit: return "instruction limit reached in nested call";
    case Stop::Fault: return "memory " + std::string(c.mem.fault_write ? "write" : "read") + " fault at " + hexs(c.mem.fault_addr) + ", pc=" + hexs(c.cpu.r[15]);
    case Stop::Undefined: return "unsupported instruction " + hexs(c.cpu.last_insn) + " at pc=" + hexs(c.cpu.r[15] - (c.cpu.thumb ? 2 : 4));
    case Stop::Swi: return "SWI #" + std::to_string(c.cpu.swi_num) + " in nested call";
    case Stop::Trap: return "trap stopped in nested call";
    default: return "stopped in nested call";
  }
}

uint32_t Core::objc_call(uint32_t self_or_class, const std::string& sel, std::initializer_list<uint32_t> args) {
  Cpu saved = cpu;
  uint32_t sp0 = cpu.r[13];
  objc_arg_base = 2;
  objc_stret_dest = 0;
  cpu.r[0] = self_or_class;
  cpu.r[1] = objc_sel_addr(sel);
  // r2, r3 take the first two arguments; the rest go on the stack (AAPCS)
  size_t idx = 0;
  int slot = 2;
  size_t stack_args = args.size() > 2 ? args.size() - 2 : 0;
  uint32_t sp = (sp0 - 64 - (uint32_t)(stack_args * 4)) & ~7u;
  for (uint32_t a : args) {
    if (slot < 4) cpu.r[slot] = a;
    else mem.write32(sp + (idx - 2) * 4, a);
    slot++;
    idx++;
  }
  cpu.r[13] = sp;
  cpu.r[14] = RET_SENTINEL;
  cpu.thumb = false;
  cpu.r[15] = 0;

  int r = objc_send(self_or_class, cpu.r[1]);
  uint32_t result = 0;
  uint64_t ic = cpu.icount;
  if (r == 2) {
    Stop s = pump(cpu.icount + 200000000000ull);
    result = cpu.r[0];
    ic = cpu.icount;
    // Propagate an unexpected stop (unhandled message, fault, ...) to the outer
    // dispatch so the report shows the real cause instead of continuing blindly.
    if (s != Stop::Returned && !exited) {
      if (stop_reason.empty()) stop_reason = objc_stop_text(*this, s);
      stop_after_hle = true;
    }
  } else if (r == 1 && !exited) {
    result = cpu.r[0];
    if (stop_after_hle) { /* propagate */ }
  }
  cpu = saved;
  cpu.icount = ic;
  cpu.r[13] = sp0;
  cpu.r[0] = result;
  return result;
}

// --------------------------------------------------------------------------
// HLE registrations
// --------------------------------------------------------------------------
static bool read_bundle_file(Core& c, const std::string& path, std::vector<uint8_t>& out) {
  FILE* f = fopen(host_path(c, path).c_str(), "rb");
  if (!f) return false;
  fseek(f, 0, SEEK_END);
  long n = ftell(f);
  fseek(f, 0, SEEK_SET);
  out.resize((size_t)n);
  if (n > 0 && fread(out.data(), 1, (size_t)n, f) != (size_t)n) { fclose(f); return false; }
  fclose(f);
  return true;
}

static std::string g_watch_buf;   // separate buffer for the state-write watch (never point it at Core::log)

void install_objc_hle(Core& core) {
  install_gl_hle(core);
  install_uikit_hle(core);
  // Routes "Class|selector" keys into the message-dispatch table and plain C
  // function names into the import table.
  struct Fwd {
    Core& c;
    HleFn& operator[](const std::string& k) { return k.find('|') == std::string::npos ? c.fns[k] : c.objc_methods[k]; }
  } F{core};

  // ---- objc runtime entry points
  for (const char* n : {"_objc_msgSend", "_objc_msgSend_stret", "_objc_msgSendSuper", "_objc_msgSendSuper2",
                        "_objc_msgSendSuper_stret", "_objc_msgSend_fpret"})
    F[n] = [](Core& c) { c.ret(0); };   // dispatched in Core::dispatch_trap, this is a fallback

  F["_objc_copyStruct"] = [](Core& c) {
    uint32_t dst = c.arg(0), src = c.arg(1), n = c.arg(2);
    std::vector<uint8_t> t(n ? n : 1);
    c.mem.read_bytes(src, t.data(), t.size());
    c.mem.write_bytes(dst, t.data(), t.size());
    c.ret(dst);
  };
  F["_objc_setProperty"] = [](Core& c) { c.ret(0); };
  F["_objc_retain"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_objc_retainAutoreleasedReturnValue"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_objc_retainAutoreleaseReturnValue"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_objc_autorelease"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_objc_autoreleaseReturnValue"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_objc_release"] = [](Core& c) { c.ret(0); };
  F["_objc_getClass"] = [](Core& c) { c.ret(c.objc_class_addr(c.mem.cstring(c.arg(0), 128))); };
  F["_objc_lookUpClass"] = F["_objc_getClass"];
  F["_objc_msgLookup"] = F["_objc_getClass"];
  F["_object_getClass"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0))); };
  F["_class_getSuperclass"] = [](Core& c) {
    std::string name = c.objc_class_name_at(c.arg(0));
    auto it = name.empty() ? c.objc_classes.end() : c.objc_classes.find(name);
    if (it != c.objc_classes.end() && it->second.super_addr) { c.ret(it->second.super_addr); return; }
    if (!name.empty()) c.ret(c.objc_class_addr("NSObject"));
  };
  F["_class_getName"] = [](Core& c) { c.ret(c.alloc_cstr(c.objc_class_name_at(c.arg(0)))); };

  // ---- NSString
  F["NSString|stringWithUTF8String:"] = [](Core& c) { c.ret(nsstring(c, c.mem.cstring(c.oarg(0), 4096))); };
  F["NSString|stringWithCString:"] = F["NSString|stringWithUTF8String:"];
  F["NSString|stringWithString:"] = [](Core& c) { c.ret(nsstring(c, nsstring_read(c, c.oarg(0)))); };
  F["NSString|stringWithFormat:"] = [](Core& c) {
    std::string f = nsstring_read(c, c.oarg(0));
    std::string s = f.empty() ? f : c.format_c(c.mem.read32(c.oarg(0) + 4), c.objc_arg_base + 1, 0, false);
    c.ret(nsstring(c, s));
  };
  F["NSString|init"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr("")); c.ret(c.cpu.r[0]); };
  F["NSString|initWithString:"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(nsstring_read(c, c.oarg(0)))); c.ret(c.cpu.r[0]); };
  F["NSString|initWithUTF8String:"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(c.mem.cstring(c.oarg(0), 4096))); c.ret(c.cpu.r[0]); };
  F["NSString|initWithCString:"] = F["NSString|initWithUTF8String:"];
  F["NSString|initWithFormat:"] = [](Core& c) {
    uint32_t fmt = c.oarg(0);
    std::string f = c.mem.cstring(c.mem.read32(fmt + 4), 4096);
    c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(c.format_c(c.mem.read32(fmt + 4), c.objc_arg_base + 1, 0, false)));
    c.ret(c.cpu.r[0]);
  };
  F["NSString|initWithBytesNoCopy:length:encoding:freeWhenDone:"] = [](Core& c) {
    uint32_t bytes = c.oarg(0), len = c.oarg(1);
    std::string s = c.mem.cstring(bytes, len ? len : 4096);
    c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(s));
    c.ret(c.cpu.r[0]);
  };
  F["NSString|initWithData:encoding:"] = [](Core& c) {
    uint32_t data = c.oarg(0);
    uint32_t len = c.mem.read32(data + 4), p = c.mem.read32(data + 8);
    c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(c.mem.cstring(p, len ? len : 4096)));
    c.ret(c.cpu.r[0]);
  };
  F["NSString|UTF8String"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["NSString|cString"] = F["NSString|UTF8String"];
  F["NSString|lossyCString"] = F["NSString|UTF8String"];
  F["NSString|length"] = [](Core& c) { c.ret((uint32_t)nsstring_read(c, c.cpu.r[0]).size()); };
  F["NSString|intValue"] = [](Core& c) { c.ret((uint32_t)atoi(nsstring_read(c, c.cpu.r[0]).c_str())); };
  F["NSString|floatValue"] = [](Core& c) { float f = (float)atof(nsstring_read(c, c.cpu.r[0]).c_str()); uint32_t b; memcpy(&b, &f, 4); c.ret(b); };
  F["NSString|doubleValue"] = [](Core& c) {
    double d = atof(nsstring_read(c, c.cpu.r[0]).c_str());
    uint64_t b; memcpy(&b, &d, 8); c.ret64(b);
  };
  F["NSString|isEqualToString:"] = [](Core& c) { c.ret((uint32_t)(nsstring_read(c, c.cpu.r[0]) == nsstring_read(c, c.oarg(0)))); };
  F["NSString|isEqual:"] = [](Core& c) { c.ret((uint32_t)(nsstring_read(c, c.cpu.r[0]) == nsstring_read(c, c.oarg(0)))); };
  F["NSString|hasPrefix:"] = [](Core& c) { std::string s = nsstring_read(c, c.cpu.r[0]), p = nsstring_read(c, c.oarg(0)); c.ret((uint32_t)(s.size() >= p.size() && s.compare(0, p.size(), p) == 0)); };
  F["NSString|hasSuffix:"] = [](Core& c) { std::string s = nsstring_read(c, c.cpu.r[0]), p = nsstring_read(c, c.oarg(0)); c.ret((uint32_t)(s.size() >= p.size() && s.compare(s.size() - p.size(), p.size(), p) == 0)); };
  F["NSString|compare:"] = [](Core& c) { std::string s = nsstring_read(c, c.cpu.r[0]), o = nsstring_read(c, c.oarg(0)); c.ret((uint32_t)(s < o ? -1 : s > o ? 1 : 0)); };
  F["NSString|caseInsensitiveCompare:"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]), o = nsstring_read(c, c.oarg(0));
    auto low = [](std::string t) { for (auto& ch : t) ch = (char)tolower((unsigned char)ch); return t; };
    std::string a = low(s), b = low(o);
    c.ret((uint32_t)(a < b ? -1 : a > b ? 1 : 0));
  };
  F["NSString|substringFromIndex:"] = [](Core& c) { std::string s = nsstring_read(c, c.cpu.r[0]); uint32_t i = c.oarg(0); c.ret(nsstring(c, i < s.size() ? s.substr(i) : "")); };
  F["NSString|substringToIndex:"] = [](Core& c) { std::string s = nsstring_read(c, c.cpu.r[0]); uint32_t i = c.oarg(0); c.ret(nsstring(c, i <= s.size() ? s.substr(0, i) : s)); };
  F["NSString|substringWithRange:"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]);
    uint32_t loc = c.oarg(0), len = c.oarg(1);
    c.ret(nsstring(c, loc <= s.size() ? s.substr(loc, len) : ""));
  };
  F["NSString|stringByAppendingPathComponent:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    std::string a = nsstring_read(c, self), b = nsstring_read(c, c.oarg(0));
    if (!a.empty() && a.back() != '/') a += '/';
    c.ret(nsstring(c, a + b));
  };
  F["NSString|stringByAppendingPathExtension:"] = [](Core& c) {
    std::string a = nsstring_read(c, c.cpu.r[0]), b = nsstring_read(c, c.oarg(0));
    c.ret(nsstring(c, a + "." + b));
  };
  F["NSString|stringByAppendingString:"] = [](Core& c) { c.ret(nsstring(c, nsstring_read(c, c.cpu.r[0]) + nsstring_read(c, c.oarg(0)))); };

  // ---- NSData
  F["NSData|dataWithContentsOfFile:"] = [](Core& c) { c.ret(read_file_as_nsdata(c, nsstring_read(c, c.oarg(0)))); };
  F["NSData|dataWithContentsOfFile:options:error:"] = F["NSData|dataWithContentsOfFile:"];
  F["NSData|dataWithBytes:length:"] = [](Core& c) {
    uint32_t p = c.oarg(0), n = c.oarg(1);
    std::vector<uint8_t> bytes(n);
    if (n) c.mem.read_bytes(p, bytes.data(), n);
    c.ret(nsdata(c, bytes));
  };
  F["NSData|bytes"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 8)); };
  F["NSData|length"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["NSData|data"] = [](Core& c) { c.ret(c.cpu.r[0]); };
  F["NSData|init"] = [](Core& c) { c.ret(c.cpu.r[0]); };

  // ---- NSBundle
  F["NSBundle|mainBundle"] = [](Core& c) {
    uint32_t obj = c.objc_new_object("NSBundle", 8);
    c.mem.write32(obj + 4, c.alloc_cstr("/var/mobile/Applications/AstralHLE/" + c.app_name + ".app"));
    c.ret(obj);
  };
  F["NSBundle|pathForResource:ofType:"] = [](Core& c) {
    std::string name = nsstring_read(c, c.oarg(0)), type = nsstring_read(c, c.oarg(1));
    std::string path = "/var/mobile/Applications/AstralHLE/" + c.app_name + ".app/" + name;
    if (!type.empty()) path += "." + type;
    c.ret(nsstring(c, path));
  };
  F["NSBundle|pathForResource:ofType:inDirectory:"] = F["NSBundle|pathForResource:ofType:"];
  F["NSBundle|infoDictionary"] = [](Core& c) { c.ret(0); };
  F["NSBundle|loadNibNamed:owner:"] = [](Core& c) { c.ret(1); };
  F["NSBundle|bundleIdentifier"] = [](Core& c) { c.ret(nsstring(c, "com.astralhle." + c.app_name)); };

  // ---- UIApplication and the event loop entry point
  F["_UIApplicationMain"] = [](Core& c) {
    uint32_t principal = c.arg(2), delegate = c.arg(3);
    std::string dname = delegate ? nsstring_read(c, delegate) : "";
    if (dname.empty()) {
      // Delegate is normally instantiated from MainWindow.nib; we skip NIB loading and
      // use the app delegate class compiled into the binary (the *AppDelegate convention).
      for (auto& kv : c.objc_classes)
        if (kv.first.size() >= 11 && kv.first.compare(kv.first.size() - 11, 11, "AppDelegate") == 0) { dname = kv.first; break; }
    }
    std::string pname = principal ? nsstring_read(c, principal) : "UIApplication";
    if (!c.ui_app) c.ui_app = c.objc_new_object(pname);
    // NIB loading is not implemented yet: synthesize the main window that
    // MainWindow.nib would have created and hand it to the delegate.
    if (!c.ui_window) {
      c.ui_window = c.objc_new_object("UIWindow");
      set_rect(c, c.ui_window, 0, 0, 320, 480);
      c.mem.write32(c.ui_window + 20, b32(1.0f));
    }
    uint32_t del = 0;
    if (!dname.empty()) {
      uint32_t dcls = c.objc_class_addr(dname);
      del = c.objc_call(dcls, "alloc");
      c.log += "\n[dbg] delegate class '" + dname + "' alloc -> " + std::to_string(del);
      del = c.objc_call(del, "init");
      c.log += "\n[dbg] init -> " + std::to_string(del);
      c.ui_delegate = del;
      if (c.ui_window && c.objc_responds_to(dname, "setWindow:")) c.objc_call(del, "setWindow:", { c.ui_window });
      bool a = c.objc_responds_to(dname, "applicationDidFinishLaunching:");
      bool b = c.objc_responds_to(dname, "application:didFinishLaunchingWithOptions:");
      c.log += "\n[dbg] responds didFinishLaunching(old/new): " + std::to_string(a) + "/" + std::to_string(b);
      if (a) c.objc_call(del, "applicationDidFinishLaunching:", { c.ui_app });
      else if (b) c.objc_call(del, "application:didFinishLaunchingWithOptions:", { c.ui_app, 0 });
    } else c.log += "\n[dbg] delegate name empty!";
    if (c.stop_after_hle) return;   // nested failure already recorded the real stop reason
    if (c.objc_responds_to(dname, "applicationDidBecomeActive:")) {
      c.objc_call(del, "applicationDidBecomeActive:", { c.ui_app });
      if (c.stop_after_hle) return;
      c.log += "\n[dbg] didActive ok";
    } else c.log += "\n[dbg] didActive not implemented in game";
    if (c.state_addr) c.log += "\n[dbg] post-launch state=" + std::to_string(c.mem.read32(c.state_addr)) + " flag=" + std::to_string(c.mem.read32(c.sound_flag_addr));
    if (c.state_addr) c.log += "\n[dbg] post-launch state=" + std::to_string(c.mem.read32(c.state_addr)) + " flag=" + std::to_string(c.mem.read32(c.sound_flag_addr));
    if (c.state_addr) { g_watch_addr = c.state_watch ? c.state_watch : c.state_addr; g_watch_log = &g_watch_buf; g_watch_buf.clear(); }
    c.log += std::string("\n[dbg] watch armed=") + (g_watch_addr ? "yes" : "no");   // arm the watch before the first frame    // ---- run loop: fire scheduled NSTimers (the game loop) frame by frame.
    if (c.ns_timers.empty()) {
      c.stop_after_hle = true;
      c.stop_reason = "Reached the UIApplication event loop (no timers scheduled)";
      return;
    }
    for (uint32_t frame = 0; frame < c.runloop_frames && !c.exited; frame++) {
      std::vector<uint32_t> timers = c.ns_timers;
      std::vector<uint32_t> keep;
      for (uint32_t t : timers) {
        uint32_t target = c.mem.read32(t + 8);
        std::string sel = c.mem.cstring(c.mem.read32(t + 12), 120);
        if (!target || sel.empty()) continue;
        if (frame < 20 || (c.state_watch && (frame % 10) == 0)) {
          char db[200]; snprintf(db, sizeof db, "\n[dbg] frame %u state=%u flag=%u sel='%s'", frame,
                                 c.state_addr ? c.mem.read32(c.state_addr) : 0,
                                 c.sound_flag_addr ? c.mem.read32(c.sound_flag_addr) : 0, sel.c_str());
          c.log += db;
        }
        c.objc_call(target, sel, { t });
        if (g_watch_log && !g_watch_log->empty()) { c.log += *g_watch_log; g_watch_log->clear(); }
        if (c.mem.read32(t + 20)) keep.push_back(t);   // repeats flag; one-shot timers are removed
        if (c.exited) break;
      }
      c.ns_timers = keep;
      if (c.shot_frame >= 0 && (int)c.frames_run == c.shot_frame) {
        if (gl_dump_png(c, c.shot_path.c_str())) c.log += "\n[screenshot] wrote " + c.shot_path + " at frame " + std::to_string(c.frames_run);
        else c.log += "\n[screenshot] FAILED writing " + c.shot_path;
      }      c.frames_run++;
      if (c.audio_queue_started && c.sound_flag_addr && (int)c.frames_run >= (int)c.audio_flag_delay
          && c.mem.read32(c.sound_flag_addr) == 0) {
        c.mem.write32(c.sound_flag_addr, 1);   // sound engine is up: let the game proceed past loading
        c.log += "\n[dbg] sound flag set at frame " + std::to_string(c.frames_run);
      }      // synthetic touches: build NSSet{UITouch} and deliver began/ended to the view
      bool do_touch = (c.touch_frame >= 0 && (int)c.frames_run == c.touch_frame);
      float tpx = c.touch_x, tpy = c.touch_y;
      for (auto& ev : c.touch_events)
        if (ev.frame == c.frames_run) { do_touch = true; tpx = ev.x; tpy = ev.y; }
      if (do_touch && c.last_view_controller) {
        uint32_t vc = c.last_view_controller;
        std::string vcls = c.objc_class_name_at(c.mem.read32(vc));
        if (vcls.empty()) {
          auto it = c.objc_obj_class.find(vc);
          if (it != c.objc_obj_class.end()) vcls = it->second;
        }
        if (!vcls.empty() && c.objc_responds_to(vcls, "touchesBegan:withEvent:")) {
          c.touch_x = tpx; c.touch_y = tpy;
          uint32_t tx = c.objc_new_object("UITouch", 12);
          c.mem.write32(tx + 4, c.float_to_bits(tpx));
          c.mem.write32(tx + 8, c.float_to_bits(tpy));
          uint32_t ts = c.objc_new_object("NSSet", 8);
          c.mem.write32(ts + 4, tx);
          c.touch_ui_obj = tx; c.touch_set_obj = ts;
          uint32_t ev = c.objc_new_object("UIEvent", 8);   // the game reads [event allTouches]
          c.objc_call(vc, "touchesBegan:withEvent:", { ts, ev });
          if (!c.exited && c.objc_responds_to(vcls, "touchesMoved:withEvent:"))
            c.objc_call(vc, "touchesMoved:withEvent:", { ts, ev });

          c.log += "\n[dbg] touch injected at frame " + std::to_string(c.frames_run);
        }
      }
      // sample watched outlets (ball, paddle) every 30 frames
      if ((frame % 30) == 0) {
        for (auto& kv : c.watch_objs) {
          uint32_t o = kv.second;
          float x = f32b(c.mem.read32(o + 4)) + f32b(c.mem.read32(o + 12)) / 2;
          float y = f32b(c.mem.read32(o + 8)) + f32b(c.mem.read32(o + 16)) / 2;
          c.watch_tracks[kv.first].push_back({x, y});
        }
      }
    }
    c.stop_after_hle = true;
    c.stop_reason = "Event loop ran " + std::to_string(c.frames_run) + " frame(s) of scheduled timers";
  };
  F["UIApplication|sharedApplication"] = [](Core& c) {
    if (!c.ui_app) c.ui_app = c.objc_new_object("UIApplication");
    c.ret(c.ui_app);
  };
  F["UIApplication|delegate"] = [](Core& c) { c.ret(c.ui_delegate); };
  F["UIApplication|setDelegate:"] = [](Core& c) { c.ui_delegate = c.oarg(0); c.ret(0); };
  F["UIApplication|setStatusBarHidden:"] = [](Core& c) { c.ret(0); };
  for (const char* n : {"UIApplication|setIdleTimerDisabled:", "UIApplication|setStatusBarStyle:",
                        "UIApplication|setStatusBarOrientation:animated:", "UIApplication|setKeepAliveInBackground:",
                        "UIApplication|cancelBeginBackgroundTask:", "UIApplication|registerForRemoteNotificationTypes:"})
    F[n] = [](Core& c) { c.ret(0); };
  F["UIApplication|setStatusBarHidden:animated:"] = [](Core& c) { c.ret(0); };
  F["UIApplication|setStatusBarStyle:"] = [](Core& c) { c.ret(0); };
  F["UIApplication|setStatusBarOrientation:"] = [](Core& c) { c.ret(0); };
  F["UIApplication|setNetworkActivityIndicatorVisible:"] = [](Core& c) { c.ret(0); };
  F["UIApplication|openURL:"] = [](Core& c) { c.ret(1); };

  // ---- UIWindow / UIView
  F["UIWindow|initWithFrame:"] = [](Core& c) { c.ret(c.cpu.r[0]); };
  F["UIWindow|makeKeyAndVisible"] = [](Core& c) { c.ret(0); };
  F["UIWindow|addSubview:"] = [](Core& c) { c.ret(0); };
  F["UIView|initWithFrame:"] = [](Core& c) { c.ret(c.cpu.r[0]); };
  F["UIView|addSubview:"] = [](Core& c) { c.ret(0); };
  F["UIView|removeFromSuperview"] = [](Core& c) { c.ret(0); };
  F["UIView|setFrame:"] = [](Core& c) { c.ret(0); };
  F["UIView|setAutoresizingMask:"] = [](Core& c) { c.ret(0); };
  F["UIView|setAutoresizesSubviews:"] = [](Core& c) { c.ret(0); };
  F["UIView|setBackgroundColor:"] = [](Core& c) { c.ret(0); };
  F["UIView|setUserInteractionEnabled:"] = [](Core& c) { c.ret(0); };
  F["UIView|setMultipleTouchEnabled:"] = [](Core& c) { c.ret(0); };
  F["UIView|setExclusiveTouch:"] = [](Core& c) { c.ret(0); };
  F["UIView|setHidden:"] = [](Core& c) { c.ret(0); };
  F["UIView|bringSubviewToFront:"] = [](Core& c) { c.ret(0); };
  F["UIView|sizeWithFont:"] = [](Core& c) { if (c.objc_stret_dest) { c.mem.write32(c.objc_stret_dest, 0); c.mem.write32(c.objc_stret_dest + 4, 0); } };
  F["UIView|layer"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    uint32_t lay = c.objc_obj_payload.count(self) ? c.objc_obj_payload[self] : 0;
    if (!lay) { lay = c.objc_new_object("CAEAGLLayer", 16); c.objc_obj_payload[self] = lay; }
    c.ret(lay);
  };
  F["CAEAGLLayer|setDrawableProperties:"] = [](Core& c) { c.ret(0); };
  F["CAEAGLLayer|setOpaque:"] = [](Core& c) { c.ret(0); };

  // ---- EAGLContext (OpenGLES.framework)
  F["EAGLContext|initWithAPI:"] = [](Core& c) { c.ret(c.cpu.r[0]); };
  F["EAGLContext|setCurrentContext:"] = [](Core& c) { c.ret(1); };
  F["EAGLContext|currentContext"] = [](Core& c) { c.ret(c.cpu.r[0]); };
  F["EAGLContext|renderbufferStorage:fromDrawable:"] = [](Core& c) { c.ret(1); };
  F["EAGLContext|presentRenderbuffer:"] = [](Core& c) { c.ret(1); };

  // ---- NSNumber
  F["NSNumber|numberWithBool:"] = [](Core& c) { uint32_t o = c.objc_new_object("NSNumber", 8); c.mem.write32(o + 4, c.oarg(0) ? 1 : 0); c.ret(o); };
  F["NSNumber|numberWithInt:"] = [](Core& c) { uint32_t o = c.objc_new_object("NSNumber", 8); c.mem.write32(o + 4, c.oarg(0)); c.ret(o); };
  F["NSNumber|numberWithUnsignedInt:"] = F["NSNumber|numberWithInt:"];
  F["NSNumber|numberWithFloat:"] = [](Core& c) { uint32_t o = c.objc_new_object("NSNumber", 8); c.mem.write32(o + 4, c.oarg(0)); c.ret(o); };
  F["NSNumber|numberWithDouble:"] = [](Core& c) { uint32_t o = c.objc_new_object("NSNumber", 8); c.mem.write32(o + 4, c.oarg(0)); c.ret(o); };
  F["NSNumber|boolValue"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4) ? 1 : 0); };
  F["NSNumber|intValue"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["NSNumber|unsignedIntValue"] = F["NSNumber|intValue"];
  F["NSNumber|floatValue"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["NSNumber|doubleValue"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };

  // ---- NSDictionary (values kept host-side, keyed by object address)
  F["NSDictionary|dictionaryWithObjectsAndKeys:"] = [](Core& c) {
    uint32_t o = c.objc_new_object("NSDictionary", 8);
    auto& d = c.objc_dicts[o];
    d.clear();
    for (int i = 0; i < 64; i += 2) {
      uint32_t v = c.oarg(i), k = c.oarg(i + 1);
      if (!v && !k) break;
      if (k) d.push_back({ k, v });
      if (!v) break;
    }
    c.ret(o);
  };
  F["NSDictionary|dictionaryWithObject:forKey:"] = [](Core& c) {
    uint32_t o = c.objc_new_object("NSDictionary", 8);
    c.objc_dicts[o].push_back({ c.oarg(1), c.oarg(0) });
    c.ret(o);
  };
  F["NSDictionary|init"] = [](Core& c) { c.objc_dicts[c.cpu.r[0]].clear(); c.ret(c.cpu.r[0]); };
  F["NSDictionary|count"] = [](Core& c) {
    auto it = c.objc_dicts.find(c.cpu.r[0]);
    c.ret(it == c.objc_dicts.end() ? 0 : (uint32_t)it->second.size());
  };
  F["NSDictionary|objectForKey:"] = [](Core& c) {
    auto it = c.objc_dicts.find(c.cpu.r[0]);
    std::string key = nsstring_read(c, c.oarg(0));
    if (it != c.objc_dicts.end())
      for (auto& kv : it->second)
        if (nsstring_read(c, kv.first) == key) { c.ret(kv.second); return; }
    c.ret(0);
  };
  F["NSMutableDictionary|setObject:forKey:"] = [](Core& c) {
    auto& d = c.objc_dicts[c.cpu.r[0]];
    std::string key = nsstring_read(c, c.oarg(1));
    for (auto& kv : d) if (nsstring_read(c, kv.first) == key) { kv.second = c.oarg(0); c.ret(0); return; }
    d.push_back({ c.oarg(1), c.oarg(0) });
    c.ret(0);
  };
  F["NSMutableDictionary|removeObjectForKey:"] = [](Core& c) {
    auto it = c.objc_dicts.find(c.cpu.r[0]);
    if (it != c.objc_dicts.end()) {
      std::string key = nsstring_read(c, c.oarg(0));
      it->second.erase(std::remove_if(it->second.begin(), it->second.end(),
                                      [&](const std::pair<uint32_t, uint32_t>& kv) { return nsstring_read(c, kv.first) == key; }),
                       it->second.end());
    }
    c.ret(0);
  };

  // ---- NSArray
  F["NSArray|count"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["NSArray|objectAtIndex:"] = [](Core& c) { c.ret(c.mem.read32(c.mem.read32(c.cpu.r[0] + 8) + c.oarg(0) * 4)); };
  F["NSArray|lastObject"] = [](Core& c) { uint32_t n = c.mem.read32(c.cpu.r[0] + 4); c.ret(n ? c.mem.read32(c.mem.read32(c.cpu.r[0] + 8) + (n - 1) * 4) : 0); };
  F["NSMutableArray|addObject:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0], n = c.mem.read32(self + 4), buf = c.mem.read32(self + 8);
    if (n < 64) { c.mem.write32(buf + n * 4, c.oarg(0)); c.mem.write32(self + 4, n + 1); }
    c.ret(0);
  };
  F["NSMutableArray|removeAllObjects"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 4, 0); c.ret(0); };

  // ---- NSNotificationCenter / NSFileManager / UIDevice / UIAccelerometer
  F["NSNotificationCenter|defaultCenter"] = [](Core& c) {
    if (!c.ns_notif_center) c.ns_notif_center = c.objc_new_object("NSNotificationCenter", 8);
    c.ret(c.ns_notif_center);
  };
  F["NSNotificationCenter|addObserver:selector:name:object:"] = [](Core& c) { c.ret(0); };
  F["NSNotificationCenter|removeObserver:"] = [](Core& c) { c.ret(0); };
  F["NSNotificationCenter|removeObserver:name:object:"] = [](Core& c) { c.ret(0); };
  F["NSNotificationCenter|postNotification:"] = [](Core& c) { c.ret(0); };
  F["NSNotificationCenter|postNotificationName:object:"] = [](Core& c) { c.ret(0); };
  F["NSFileManager|defaultManager"] = [](Core& c) {
    if (!c.ns_file_mgr) c.ns_file_mgr = c.objc_new_object("NSFileManager", 8);
    c.ret(c.ns_file_mgr);
  };
  F["NSFileManager|fileExistsAtPath:"] = [](Core& c) {
    std::string p = nsstring_read(c, c.oarg(0));
    std::string hp = host_path(c, p);
    std::ifstream in(hp.empty() ? p : hp);
    c.ret((uint32_t)(bool)in.good());
  };
  F["NSFileManager|removeFileAtPath:handler:"] = [](Core& c) { c.ret(1); };
  // ---- touch event plumbing (synthetic touches injected by the run loop)
  uint32_t touch_set = 0, touch_ui = 0;      // NSSet and UITouch objects
  F["NSSet|count"] = [](Core& c) { c.ret(1); };
  F["NSSet|anyObject"] = [](Core& c) { c.ret(c.touch_ui_obj); };
  F["NSSet|allObjects"] = [](Core& c) { c.ret(c.arg(0)); };
  F["NSSet|objectEnumerator"] = [](Core& c) { c.ret(c.touch_set_obj); };
  F["NSSet|member:"] = [](Core& c) { c.ret(c.touch_ui_obj); };
  F["UITouch|locationInView:"] = [](Core& c) {
    if (c.objc_stret_dest) {
      c.mem.write32(c.objc_stret_dest, c.float_to_bits(c.touch_x));
      c.mem.write32(c.objc_stret_dest + 4, c.float_to_bits(c.touch_y));
    } else {
      c.cpu.r[0] = c.float_to_bits(c.touch_x);
      c.cpu.r[1] = c.float_to_bits(c.touch_y);
    }
  };
  F["UITouch|view"] = [](Core& c) { c.ret(c.ui_delegate); };
  F["UITouch|timestamp"] = [](Core& c) { c.ret(0); };
  F["UITouch|phase"] = [](Core& c) { c.ret(1); };
  F["UIView|convertPoint:toView:"] = [](Core& c) {
    c.cpu.r[0] = c.cpu.r[2];
    c.cpu.r[1] = c.cpu.r[3];
  };
  F["UIView|convertPoint:fromView:"] = F["UIView|convertPoint:toView:"];
  F["UIDevice|currentDevice"] = [](Core& c) {
    if (!c.ns_device) c.ns_device = c.objc_new_object("UIDevice", 8);
    c.ret(c.ns_device);
  };
  F["UIDevice|systemVersion"] = [](Core& c) { c.ret(nsstring(c, "2.2.1")); };
  F["UIDevice|model"] = [](Core& c) { c.ret(nsstring(c, "iPhone")); };
  F["UIDevice|name"] = [](Core& c) { c.ret(nsstring(c, "iPhone")); };
  F["UIDevice|orientation"] = [](Core& c) { c.ret(0); };
  for (const char* n : {"UIDevice|beginGeneratingDeviceOrientationNotifications", "UIDevice|endGeneratingDeviceOrientationNotifications",
                        "UIDevice|enableDeviceOrientationNotifications", "UIDevice|setOrientation:"})
    F[n] = [](Core& c) { c.ret(0); };
  F["UIAccelerometer|sharedAccelerometer"] = [](Core& c) {
    if (!c.ns_accelerometer) c.ns_accelerometer = c.objc_new_object("UIAccelerometer", 8);
    c.ret(c.ns_accelerometer);
  };
  F["UIAccelerometer|setUpdateInterval:"] = [](Core& c) { c.ret(0); };
  F["UIAccelerometer|setDelegate:"] = [](Core& c) { c.ret(0); };

  // ---- NSTimer
  F["NSTimer|scheduledTimerWithTimeInterval:target:selector:userInfo:repeats:"] = [](Core& c) {
    // NSTimeInterval is a double: an aligned register pair (r2:r3), so the real
    // arguments start at oarg(2): target, selector, userInfo, repeats.
    uint32_t o = c.objc_new_object("NSTimer", 24);
    c.mem.write32(o + 4, c.oarg(0));
    c.mem.write32(o + 8, c.oarg(2));
    c.mem.write32(o + 12, c.oarg(3));
    c.mem.write32(o + 20, c.oarg(5));
    c.ns_timers.push_back(o);
    c.ret(o);
  };
  F["NSTimer|invalidate"] = [](Core& c) { c.ret(0); };

  // ---- UIImage / UIFont
  F["UIImage|imageNamed:"] = [](Core& c) {
    std::string name = nsstring_read(c, c.oarg(0));
    if (getenv("ASTRAL_TRACE")) c.out("[dbg] imageNamed name='" + name + "' base='" + ((c.game_dir.empty() ? c.bundle_dir : c.game_dir) + "/" + name) + "'\n");
    std::string base = (c.game_dir.empty() ? c.bundle_dir : c.game_dir) + "/" + name;
    uint32_t img = image_from_file(c, base);
    if (!img) {
      size_t dot = name.rfind('.');
      if (dot == std::string::npos) img = image_from_file(c, base + ".png");
    }
    if (!img) c.out("UIImage imageNamed: could not load " + name + "\n");
    c.ret(img);
  };
  F["UIImage|imageWithContentsOfFile:"] = [](Core& c) { c.ret(image_from_file(c, nsstring_read(c, c.oarg(0)))); };
  F["UIImage|imageOrientation"] = [](Core& c) { c.ret(0); };
  F["UIImage|CGImage"] = [](Core& c) { c.ret(c.cpu.r[0]); };
  F["UIImage|size"] = [](Core& c) {
    uint32_t w = c.mem.read32(c.cpu.r[0] + 4), h = c.mem.read32(c.cpu.r[0] + 8);
    if (c.objc_stret_dest) { c.mem.write32(c.objc_stret_dest, w); c.mem.write32(c.objc_stret_dest + 4, h); }
    else { c.cpu.r[0] = w; c.cpu.r[1] = h; }
  };
  F["UIFont|systemFontOfSize:"] = [](Core& c) { c.ret(c.objc_new_object("UIFont", 8)); };
  F["UIFont|boldSystemFontOfSize:"] = [](Core& c) { c.ret(c.objc_new_object("UIFont", 8)); };
  F["UIFont|fontWithName:size:"] = [](Core& c) { c.ret(c.objc_new_object("UIFont", 8)); };

  // ---- Core Foundation
  F["_CFRelease"] = [](Core& c) { c.ret(0); };
  F["_CFRetain"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_CFStringCreateWithCString"] = [](Core& c) { c.ret(nsstring(c, c.mem.cstring(c.arg(1), 4096))); };
  F["_CFStringGetCStringPtr"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0) + 4)); };
  F["_CFStringGetLength"] = [](Core& c) { c.ret((uint32_t)nsstring_read(c, c.arg(0)).size()); };
  F["_CFRunLoopGetCurrent"] = [](Core& c) { c.ret(0x2000); };
  F["_CFRunLoopGetMain"] = F["_CFRunLoopGetCurrent"];
  F["_CFURLCreateFromFileSystemRepresentation"] = [](Core& c) {
    std::string path = c.mem.cstring(c.arg(1), c.arg(2) ? c.arg(2) : 4096);
    uint32_t obj = c.objc_new_object("CFURL", 8);
    c.mem.write32(obj + 4, c.alloc_cstr(path));
    c.ret(obj);
  };
  F["_CFURLGetFileSystemRepresentation"] = [](Core& c) {
    uint32_t url = c.arg(0), resolve = c.arg(1), buf = c.arg(2), max = c.arg(3);
    std::string path = nsstring_read(c, url);
    if (path.size() + 1 <= max) { c.mem.write_bytes(buf, path.c_str(), path.size() + 1); c.ret(1); }
    else c.ret(0);
  };
  F["_CFArrayGetCount"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0) + 4)); };
  F["_CFArrayGetValueAtIndex"] = [](Core& c) { c.ret(c.mem.read32(c.mem.read32(c.arg(0) + 8) + c.arg(1) * 4)); };
  F["_CFArrayAppendValue"] = [](Core& c) {
    uint32_t self = c.arg(0), n = c.mem.read32(self + 4), buf = c.mem.read32(self + 8);
    if (n < 64) { c.mem.write32(buf + n * 4, c.arg(1)); c.mem.write32(self + 4, n + 1); }
    c.ret(0);
  };
  F["_CFArrayCreateMutable"] = [](Core& c) { c.ret(nsarray(c, {})); };

  // ---- CoreGraphics / UIKit drawing
  F["_UIGraphicsPushContext"] = [](Core& c) { c.ret(0); };
  F["_UIGraphicsPopContext"] = [](Core& c) { c.ret(0); };
  F["_CGColorSpaceCreateDeviceRGB"] = [](Core& c) { c.ret(c.objc_new_object("CGColorSpace", 8)); };
  F["_CGColorSpaceRelease"] = [](Core& c) { c.ret(0); };
  F["_CGBitmapContextCreate"] = [](Core& c) {
    uint32_t data = c.arg(0), w = c.arg(1), h = c.arg(2), bpc = c.arg(3), bpr = c.arg(4);
    if (!bpr) bpr = w * 4;
    c.ret(cg_context(c, data, w, h, bpr));
  };
  F["_CGImageGetAlphaInfo"] = [](Core& c) { c.ret(1); };   // kCGImageAlphaPremultipliedLast
  F["_CGImageGetColorSpace"] = [](Core& c) { c.ret(c.objc_new_object("CGColorSpace", 8)); };
  F["_CGImageGetBytesPerRow"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0) + 4) * 4); };
  F["_CGImageGetBitsPerPixel"] = [](Core& c) { c.ret(32); };
  F["_CGImageGetBitsPerComponent"] = [](Core& c) { c.ret(8); };
  F["_CGImageGetBytesPerComponent"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0) + 4) * 4); };
  F["_CGImageIsMask"] = [](Core& c) { c.ret(0); };
  F["_CGImageRelease"] = [](Core& c) { c.ret(0); };
  F["_CGImageRetain"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_CGImageGetWidth"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0) + 4)); };
  F["_CGImageGetHeight"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0) + 8)); };
  F["_CGContextTranslateCTM"] = [](Core& c) { c.ret(0); };
  F["_CGContextScaleCTM"] = [](Core& c) { c.ret(0); };
  F["_CGContextConcatCTM"] = [](Core& c) { c.ret(0); };
  F["_CGAffineTransformIdentity"] = [](Core& c) { uint32_t t = c.objc_new_object("CGAffineTransform", 24); for (int i = 0; i < 6; i++) c.mem.write32(t + i * 4, i == 0 || i == 4 ? 0x3f800000 : 0); c.ret(t); };
  F["_CGAffineTransformIsIdentity"] = [](Core& c) { c.ret(1); };
  F["_CGAffineTransformScale"] = [](Core& c) { uint32_t t = c.objc_new_object("CGAffineTransform", 24); for (int i = 0; i < 6; i++) c.mem.write32(t + i * 4, i == 0 || i == 4 ? c.arg(1) : 0); c.ret(t); };
  F["_CGContextSetGrayFillColor"] = [](Core& c) { c.ret(0); };
  F["_CGColorSpaceCreateDeviceGray"] = [](Core& c) { c.ret(c.objc_new_object("CGColorSpace", 8)); };
  F["_CGBitmapContextCreate"] = [](Core& c) {
    uint32_t w = c.arg(1), h = c.arg(2), bpr = c.arg(5);
    uint32_t o = c.objc_new_object("CGContext", 20);
    uint32_t buf = c.guest_alloc(bpr * h);
    c.mem.write32(o + 4, buf); c.mem.write32(o + 8, w); c.mem.write32(o + 12, h); c.mem.write32(o + 16, bpr);
    c.ret(o);
  };
  F["_CGContextDrawImage"] = [](Core& c) {
    uint32_t ctx = c.arg(0);
    // CGRect dest passed by value: soft-float ABI keeps the words in consecutive slots.
    uint32_t dx = c.arg(2), dy = c.arg(3);
    (void)dx; (void)dy;
    uint32_t img = c.arg(4);
    if (!img) { c.ret(0); return; }
    uint32_t data = c.mem.read32(ctx + 4), bpr = c.mem.read32(ctx + 16);
    if (!data || !bpr) { c.ret(0); return; }
    uint32_t w = c.mem.read32(img + 4), h = c.mem.read32(img + 8), src = c.mem.read32(img + 12);
    if (!w || !h || !src) { c.ret(0); return; }
    for (uint32_t y = 0; y < h; y++)
      for (uint32_t x = 0; x < w && x < bpr / 4; x++)
        c.mem.write32(data + y * bpr + x * 4, c.mem.read32(src + (y * w + x) * 4));
    c.ret(0);
  };
  F["_CGContextSetRGBFillColor"] = [](Core& c) { c.ret(0); };
  F["_CGContextSetRGBStrokeColor"] = [](Core& c) { c.ret(0); };
  F["_CGContextFillRect"] = [](Core& c) { c.ret(0); };
  F["_CGContextClearRect"] = [](Core& c) { c.ret(0); };
  F["_CGContextRelease"] = [](Core& c) { c.ret(0); };
  F["_CGDataProviderCreateWithData"] = [](Core& c) { c.ret(c.objc_new_object("CGDataProvider", 12)); };
  F["_CGImageCreate"] = [](Core& c) {
    uint32_t obj = c.objc_new_object("UIImage", 16);
    c.mem.write32(obj + 4, c.arg(0));
    c.mem.write32(obj + 8, c.arg(1));
    c.mem.write32(obj + 12, c.arg(9));
    c.ret(obj);
  };

  // ---- OpenGLES 1.1: recorded, not rendered (rendering passes through on the device)

  // ---- OpenAL: stubbed success, no audio yet
  F["_alcOpenDevice"] = [](Core& c) { c.ret(1); };
  F["_alcGetProcAddress"] = [](Core& c) {
    // Resolve an extension entry point to the matching HLE trap so that calls
    // through the returned pointer dispatch normally.
    std::string n = c.mem.cstring(c.arg(1), 100);
    std::string under = "_" + n;
    bool found = c.fns.count(under) != 0;
    c.ret(found ? c.trap_addr(under) : 0);
  };
  F["_alGetProcAddress"] = F["_alcGetProcAddress"];
  F["_alcCloseDevice"] = [](Core& c) { c.ret(1); };
  F["_alcCreateContext"] = [](Core& c) { c.ret(1); };
  F["_alcMakeContextCurrent"] = [](Core& c) { c.ret(1); };
  F["_alcDestroyContext"] = [](Core& c) { c.ret(0); };
  F["_alcGetError"] = [](Core& c) { c.ret(0); };
  F["_alGetError"] = [](Core& c) { c.ret(0); };
  F["_alGenBuffers"] = [](Core& c) { uint32_t n = c.arg(0), p = c.arg(1); for (uint32_t i = 0; i < n && i < 64; i++) c.mem.write32(p + i * 4, i + 1); };
  F["_alGenSources"] = F["_alGenBuffers"];
  F["_alDeleteBuffers"] = [](Core& c) { c.ret(0); };
  F["_alDeleteSources"] = [](Core& c) { c.ret(0); };
  F["_alIsBuffer"] = [](Core& c) { c.ret(1); };
  F["_alIsSource"] = [](Core& c) { c.ret(1); };
  F["_alBufferData"] = [](Core& c) { c.ret(0); };
  F["_alBufferi"] = [](Core& c) { c.ret(0); };
  F["_alBufferf"] = [](Core& c) { c.ret(0); };
  F["_alSourcei"] = [](Core& c) { c.ret(0); };
  F["_alSourcef"] = [](Core& c) { c.ret(0); };
  F["_alSourcePlay"] = [](Core& c) { c.ret(0); };
  F["_alSourceStop"] = [](Core& c) { c.ret(0); };
  F["_alSourcePause"] = [](Core& c) { c.ret(0); };
  F["_alSourceQueueBuffers"] = [](Core& c) { c.ret(0); };
  F["_alSourceUnqueueBuffers"] = [](Core& c) { c.ret(0); };
  F["_alGetSourcei"] = [](Core& c) { c.mem.write32(c.arg(2), 0); };
  F["_alGetSourcef"] = [](Core& c) { c.mem.write32(c.arg(2), 0); };
  F["_alListenerf"] = [](Core& c) { c.ret(0); };
  F["_alListenerfv"] = [](Core& c) { c.ret(0); };
  F["_alDistanceModel"] = [](Core& c) { c.ret(0); };
  F["_alDopplerFactor"] = [](Core& c) { c.ret(0); };
  F["_alSpeedOfSound"] = [](Core& c) { c.ret(0); };

  // ---- AudioToolbox: success codes, no audio yet
  // ---- AudioFile: real WAV/PCM decoding from files inside the bundle
  auto wav_parse = [](const std::vector<uint8_t>& d, Core::AudioFileInfo& out) -> bool {
    if (d.size() < 44 || std::memcmp(d.data(), "RIFF", 4) != 0) return false;
    size_t i = 12;
    while (i + 8 <= d.size()) {
      char id[4]; memcpy(id, d.data() + i, 4);
      uint32_t sz = d[i+4] | (d[i+5] << 8) | (d[i+6] << 16) | ((uint32_t)d[i+7] << 24);
      if (!std::memcmp(id, "fmt ", 4) && i + 24 <= d.size()) {
        uint16_t fmt = d[i+8] | (d[i+9] << 8);
        uint16_t ch = d[i+10] | (d[i+11] << 8);
        uint32_t rate = d[i+12] | (d[i+13] << 8) | (d[i+14] << 16) | ((uint32_t)d[i+15] << 24);
        uint16_t bps = d[i+22] | (d[i+23] << 8);
        if (fmt != 1 && fmt != 3) return false;   // PCM or float only
        out.sample_rate = rate; out.channels = ch; out.bits_per_channel = bps;
        out.bytes_per_frame = ch * (bps / 8);
      } else if (!std::memcmp(id, "data", 4)) {
        size_t avail = d.size() - (i + 8);
        size_t take = std::min<size_t>(sz, avail);
        out.pcm.assign(d.begin() + (i + 8), d.begin() + (i + 8) + take);
        if (!out.sample_rate) { out.sample_rate = 44100; out.channels = 1; out.bits_per_channel = 16; out.bytes_per_frame = 2; }
        return true;
      }
      i += 8 + sz + (sz & 1);
    }
    return false;
  };
  F["_AudioFileOpenURL"] = [&wav_parse](Core& c) {
    uint32_t url = c.arg(0);
    std::string path = nsstring_read(c, url);
    if (path.empty()) {   // NSURL object: ivar 0 often holds the path string
      path = nsstring_read(c, c.mem.read32(url + 4));
    }
    if (!path.empty()) {
      uint32_t h = c.guest_alloc(8);
      Core::AudioFileInfo af;
      std::vector<uint8_t> bytes;
      if (read_bundle_file(c, path, bytes) && wav_parse(bytes, af)) {
        c.audio_files[h] = std::move(af);
        c.mem.write32(c.arg(3), h);
        c.ret(0);
        return;
      }
    }
    c.mem.write32(c.arg(3), 0);
    c.ret(-43);   // kAudioFileUnsupportedFileTypeError
  };
  F["_AudioFileClose"] = [](Core& c) { c.audio_files.erase(c.arg(0)); c.ret(0); };
  F["_AudioFileGetPropertyInfo"] = [](Core& c) {
    static const uint32_t kdfmt = 0x64666d74u, kbcnt = 0x62636e74u, kedur = 0x65647572u, kpkis = 0x706b6973u;
    uint32_t prop = c.arg(1), size = 0;
    if (prop == kdfmt) size = 36;
    else if (prop == kbcnt) size = 4;
    else if (prop == kedur) size = 8;
    else if (prop == kpkis) size = 8;
    c.mem.write32(c.arg(2), size);
    if (c.arg(3)) c.mem.write32(c.arg(3), 0);
    c.ret(0);
  };
  F["_AudioFileGetProperty"] = [](Core& c) {
    static const uint32_t kdfmt = 0x64666d74u, kbcnt = 0x62636e74u, kedur = 0x65647572u, kpkis = 0x706b6973u;
    auto it = c.audio_files.find(c.arg(0));
    if (it == c.audio_files.end() || !c.arg(3)) { c.ret(-43); return; }
    const Core::AudioFileInfo& af = it->second;
    uint32_t prop = c.arg(1), size = c.mem.read32(c.arg(2));
    auto wr32 = [&](uint32_t a, uint32_t v) { c.mem.write32(a, v); };
    auto wr64d = [&](uint32_t a, double d) { uint64_t rb; std::memcpy(&rb, &d, 8); wr32(a, (uint32_t)rb); wr32(a + 4, (uint32_t)(rb >> 32)); };
    if (prop == kdfmt && size >= 36) {
      wr64d(c.arg(3), (double)af.sample_rate);
      wr32(c.arg(3) + 8, 0x6c70636du);          // 'lpcm'
      wr32(c.arg(3) + 12, af.bits_per_channel == 32 ? 9u : 12u);   // float: IsFloat|Packed, int: Signed|Packed
      wr32(c.arg(3) + 16, af.bytes_per_frame);  // bytesPerPacket
      wr32(c.arg(3) + 20, 1);                   // framesPerPacket
      wr32(c.arg(3) + 24, af.bytes_per_frame);  // bytesPerFrame
      wr32(c.arg(3) + 28, af.channels);
      wr32(c.arg(3) + 32, af.bits_per_channel);
      c.ret(0);
    } else if (prop == kbcnt && size >= 4) {
      wr32(c.arg(3), (uint32_t)af.pcm.size());
      c.ret(0);
    } else if (prop == kedur && size >= 8) {
      double dur = af.bytes_per_frame ? (double)af.pcm.size() / af.bytes_per_frame / af.sample_rate : 0.0;
      wr64d(c.arg(3), dur);
      c.ret(0);
    } else {
      c.ret(-43);   // kAudioFileUnsupportedPropertyError
    }
  };
  F["_AudioFileReadBytes"] = [](Core& c) { c.mem.write32(c.arg(4), 0); c.ret(0); };
  F["_AudioFileReadPackets"] = [](Core& c) {
    auto it = c.audio_files.find(c.arg(0));
    if (it == c.audio_files.end()) { c.mem.write32(c.arg(2), 0); c.mem.write32(c.arg(6), 0); c.ret(-43); return; }
    uint64_t start = (uint64_t)c.arg(4) | ((uint64_t)c.arg(5) << 32);
    uint32_t want = c.mem.read32(c.arg(6));
    uint32_t frames = it->second.bytes_per_frame ? it->second.pcm.size() / it->second.bytes_per_frame : 0;
    if (start >= frames) { c.mem.write32(c.arg(2), 0); c.mem.write32(c.arg(6), 0); c.ret(0); return; }
    uint32_t n = std::min<uint64_t>(want, frames - start);
    size_t bytes = (size_t)n * it->second.bytes_per_frame;
    c.mem.write_bytes(c.arg(7), it->second.pcm.data() + (size_t)start * it->second.bytes_per_frame, bytes);
    c.mem.write32(c.arg(2), n);   // outNumPackets
    c.mem.write32(c.arg(6), n);   // ioNumPackets
    if (c.arg(3)) c.mem.write32(c.arg(3), 0);   // packet descriptions: none for PCM
    c.ret(0);
  };
  F["_AudioFileSetProperty"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueNewOutput"] = [](Core& c) { c.mem.write32(c.arg(3), c.guest_alloc(8)); c.ret(0); };
  F["_AudioQueueDispose"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueAllocateBuffer"] = [](Core& c) {
    uint32_t size = c.arg(1), out = c.arg(2);
    uint32_t data = c.guest_alloc(size ? size : 1);
    uint32_t buf = c.guest_alloc(24);
    c.mem.write32(buf, 0);                 // userData
    c.mem.write32(buf + 4, size);          // mAudioDataBytesCapacity
    c.mem.write32(buf + 8, data);          // mAudioData
    c.mem.write32(buf + 12, 0);            // mAudioDataByteSize
    c.mem.write32(buf + 16, 0);            // mUserData
    c.mem.write32(out, buf);
    c.ret(0);
  };
  F["_AudioQueueEnqueueBuffer"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueFreeBuffer"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueStart"] = [](Core& c) {
    c.ret(0);
    // the sound engine starts right after the loading states finish; signal it
    // a few frames later so the game's init path takes the normal boot sequence
    if (c.sound_flag_addr) c.audio_queue_started = true;
  };
  F["_AudioQueueStop"] = [](Core& c) { c.ret(0); };
  F["_AudioQueuePause"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueSetProperty"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueGetProperty"] = [](Core& c) { c.mem.write32(c.arg(2), 0); c.ret(0); };
  F["_AudioQueueGetPropertySize"] = [](Core& c) { c.mem.write32(c.arg(2), 4); c.ret(0); };
  F["_AudioQueueSetParameter"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueCreateTimeline"] = [](Core& c) { c.mem.write32(c.arg(2), c.guest_alloc(8)); c.ret(0); };
  F["_AudioQueueAddPropertyListener"] = [](Core& c) { c.ret(0); };
  F["_AudioSessionInitialize"] = [](Core& c) { c.ret(0); };
  F["_AudioSessionSetActive"] = [](Core& c) { c.ret(0); };
  F["_AudioSessionGetProperty"] = [](Core& c) { c.mem.write32(c.arg(2), 0); c.ret(0); };
  F["_AudioSessionGetPropertySize"] = [](Core& c) { c.mem.write32(c.arg(2), 4); c.ret(0); };
  F["_AudioSessionSetProperty"] = [](Core& c) { c.ret(0); };

  // ---- pthread / mach threads: single-threaded for now
  F["_pthread_create"] = [](Core& c) { c.ret(0); };   // thread not started (no scheduler yet)
  F["_pthread_self"] = [](Core& c) { c.ret(0x1000); };
  F["_pthread_mach_thread_np"] = [](Core& c) { c.ret(0x1000); };
  F["_pthread_cancel"] = [](Core& c) { c.ret(0); };
  F["_pthread_join"] = [](Core& c) { c.ret(0); };
  F["_pthread_detach"] = [](Core& c) { c.ret(0); };
  F["_pthread_exit"] = [](Core& c) { c.request_exit(0, "pthread_exit"); };
  F["_thread_info"] = [](Core& c) { c.ret(-1); };
  F["_thread_policy_set"] = [](Core& c) { c.ret(0); };

  // ---- C++ runtime support
  F["__Znwm"] = [](Core& c) { c.ret(c.guest_alloc(c.arg(0) ? c.arg(0) : 1)); };
  F["__Znam"] = F["__Znwm"];
  F["__ZnwmRKSt9nothrow_t"] = F["__Znwm"];
  F["__ZnamRKSt9nothrow_t"] = F["__Znwm"];
  F["__ZdlPv"] = [](Core& c) { c.guest_free(c.arg(0)); };
  F["__ZdaPv"] = F["__ZdlPv"];
  F["__ZdlPvm"] = F["__ZdlPv"];
  F["__ZdaPvm"] = F["__ZdlPv"];
  F["__ZSt17__throw_bad_allocv"] = [](Core& c) { c.request_exit(134, "C++ exception: std::bad_alloc"); };
  F["__ZSt20__throw_length_errorPKc"] = [](Core& c) {
    c.request_exit(134, "C++ exception: length_error (" + c.mem.cstring(c.arg(0), 100) + ")");
  };
  F["__ZSt16__throw_invalid_argumentPKc"] = [](Core& c) {
    c.request_exit(134, "C++ exception: invalid_argument (" + c.mem.cstring(c.arg(0), 100) + ")");
  };
  F["__ZSt19__throw_logic_errorPKc"] = [](Core& c) {
    c.request_exit(134, "C++ exception: logic_error (" + c.mem.cstring(c.arg(0), 100) + ")");
  };
  F["___cxa_allocate_exception"] = [](Core& c) { c.ret(c.guest_alloc(c.arg(0) ? c.arg(0) : 1)); };
  F["___cxa_free_exception"] = [](Core& c) { c.guest_free(c.arg(0)); };
  F["___cxa_throw"] = [](Core& c) {
    uint32_t type = c.arg(1);
    std::string what = "C++ exception thrown";
    if (type) {
      std::string n = c.mem.cstring(c.mem.read32(type + 4), 128);
      if (!n.empty()) what += " (" + n + ")";
    }
    c.request_exit(134, what);
  };
  F["___cxa_begin_catch"] = [](Core& c) { c.ret(c.arg(0)); };
  F["___cxa_end_catch"] = [](Core& c) { c.ret(0); };
  F["___cxa_rethrow"] = [](Core& c) { c.request_exit(134, "C++ exception rethrown"); };
  F["___cxa_call_unexpected"] = [](Core& c) { c.request_exit(134, "unexpected exception handler reached"); };
  F["___gxx_personality_sj0"] = [](Core& c) { c.ret(0); };
  F["_Unwind_SjLj_Register"] = [](Core& c) { c.ret(0); };
  F["_Unwind_SjLj_Unregister"] = [](Core& c) { c.ret(0); };
  F["_Unwind_SjLj_Raise_Exception"] = [](Core& c) { c.request_exit(134, "unhandled SjLj exception"); };
  F["_Unwind_SjLj_Resume"] = [](Core& c) { c.request_exit(134, "unhandled SjLj exception (resume)"); };
  // ARM integer division helpers (__aeabi style, Apple names)
  F["___divsi3"] = [](Core& c) {
    int32_t a = (int32_t)c.arg(0), b = (int32_t)c.arg(1);
    c.ret((uint32_t)(b ? a / b : 0));
  };
  F["___udivsi3"] = [](Core& c) {
    uint32_t a = c.arg(0), b = c.arg(1);
    c.ret(b ? a / b : 0);
  };
  F["___modsi3"] = [](Core& c) {
    int32_t a = (int32_t)c.arg(0), b = (int32_t)c.arg(1);
    c.ret((uint32_t)(b ? a % b : 0));
  };
  F["___umodsi3"] = [](Core& c) {
    uint32_t a = c.arg(0), b = c.arg(1);
    c.ret(b ? a % b : 0);
  };
  F["__Unwind_SjLj_Register"] = F["_Unwind_SjLj_Register"];
  F["__Unwind_SjLj_Unregister"] = F["_Unwind_SjLj_Unregister"];
  F["__Unwind_SjLj_Raise_Exception"] = F["_Unwind_SjLj_Raise_Exception"];
  F["__Unwind_SjLj_Resume"] = F["_Unwind_SjLj_Resume"];

  // ---- NSSearchPathForDirectoriesInDomains + minimal NSArray
  F["_NSSearchPathForDirectoriesInDomains"] = [](Core& c) {
    uint32_t dir = c.arg(0);
    std::string base;
    if (dir == 5) base = "/var/mobile/Applications/AstralHLE/Documents";       // NSDocumentDirectory
    else if (dir == 13) base = "/var/mobile/Applications/AstralHLE/Library/Caches";  // NSCachesDirectory
    else if (dir == 8) base = "/var/mobile/Applications/AstralHLE/Library";    // NSLibraryDirectory
    else base = "/var/mobile/Applications/AstralHLE";
    uint32_t arr = c.objc_new_object("NSArray", 12);
    c.mem.write32(arr + 4, 1);
    c.mem.write32(arr + 8, nsstring(c, base));
    c.ret(arr);
  };
  F["NSArray|count"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["NSArray|objectAtIndex:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0], i = c.oarg(0);
    c.ret(i == 0 ? c.mem.read32(self + 8) : 0);
  };
  F["NSArray|lastObject"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 8)); };
  F["NSArray|firstObject"] = F["NSArray|lastObject"];
  F["NSMutableArray|addObject:"] = [](Core& c) { c.ret(0); };  // grown on demand later

  // ---- stdio on top of the host filesystem
  F["_fopen"] = [](Core& c) {
    std::string gp = c.mem.cstring(c.arg(0), 1024);
    std::string p = host_path(c, gp);
    std::string m = c.mem.cstring(c.arg(1), 16);
    FILE* f = fopen(p.c_str(), m.c_str());
    c.log += "\n[dbg] fopen('" + gp + "' -> host '" + p + "', mode " + m + (f ? ") OK" : ") FAILED");
    if (!f) { c.ret(0); return; }
    uint32_t h = c.objc_new_object("FILE", 8);
    c.objc_obj_payload[h] = (uint32_t)(uintptr_t)f;
    c.ret(h);
  };
  F["_fread"] = [](Core& c) {
    auto it = c.objc_obj_payload.find(c.arg(3));
    FILE* f = it == c.objc_obj_payload.end() ? nullptr : (FILE*)(uintptr_t)it->second;
    if (!f) { c.ret(0); return; }
    uint32_t sz = c.arg(1), n = c.arg(2);
    std::vector<uint8_t> t((size_t)sz * n);
    size_t got = fread(t.data(), sz ? 1 : 1, (size_t)sz * n, f);
    if (got) c.mem.write_bytes(c.arg(0), t.data(), got);
    c.ret((uint32_t)(sz ? got / sz : 0));
  };
  F["_fwrite"] = [](Core& c) {
    auto it = c.objc_obj_payload.find(c.arg(3));
    FILE* f = it == c.objc_obj_payload.end() ? nullptr : (FILE*)(uintptr_t)it->second;
    if (!f) { c.ret(0); return; }
    uint32_t sz = c.arg(1), n = c.arg(2);
    std::vector<uint8_t> t((size_t)sz * n);
    c.mem.read_bytes(c.arg(0), t.data(), t.size());
    c.ret((uint32_t)fwrite(t.data(), sz ? sz : 1, sz ? n : 0, f));
  };
  F["_fclose"] = [](Core& c) {
    auto it = c.objc_obj_payload.find(c.arg(0));
    if (it != c.objc_obj_payload.end() && it->second) { fclose((FILE*)(uintptr_t)it->second); c.objc_obj_payload.erase(it); }
    c.ret(0);
  };
  F["_fseek"] = [](Core& c) {
    auto it = c.objc_obj_payload.find(c.arg(0));
    FILE* f = it == c.objc_obj_payload.end() ? nullptr : (FILE*)(uintptr_t)it->second;
    c.ret(f ? (uint32_t)fseek(f, (long)(int32_t)c.arg(1), (int)c.arg(2)) : (uint32_t)-1);
  };
  F["_ftell"] = [](Core& c) {
    auto it = c.objc_obj_payload.find(c.arg(0));
    FILE* f = it == c.objc_obj_payload.end() ? nullptr : (FILE*)(uintptr_t)it->second;
    c.ret(f ? (uint32_t)ftell(f) : 0xFFFFFFFFu);
  };
  F["_feof"] = [](Core& c) {
    auto it = c.objc_obj_payload.find(c.arg(0));
    FILE* f = it == c.objc_obj_payload.end() ? nullptr : (FILE*)(uintptr_t)it->second;
    c.ret(f ? (uint32_t)feof(f) : 1);
  };
  F["_fflush"] = [](Core& c) { c.ret(0); };
  F["_remove"] = [](Core& c) { std::string p = host_path(c, c.mem.cstring(c.arg(0), 1024)); c.ret((uint32_t)remove(p.c_str())); };

  // ---- NSException / assertions / logging
  F["_NSLog"] = [](Core& c) {
    uint32_t fmt = c.arg(0);
    std::string f = nsstring_read(c, fmt);
    if (!f.empty()) c.out(c.format_c(c.mem.read32(fmt + 4), 2, 0, false) + "\n");
    c.ret(0);
  };
  F["_NSException"] = [](Core& c) {
    std::string name = nsstring_read(c, c.arg(0)), reason = nsstring_read(c, c.arg(1));
    c.request_exit(134, "NSException '" + name + "': " + reason);
  };
  F["_NSInternalInconsistencyException"] = [](Core& c) {
    std::string name = nsstring_read(c, c.arg(0)), reason = nsstring_read(c, c.arg(1));
    c.request_exit(134, "NSInternalInconsistencyException '" + name + "': " + reason);
  };
  F["_NSRangeException"] = F["_NSInternalInconsistencyException"];
  F["_NSInvalidArgumentException"] = F["_NSInternalInconsistencyException"];
  F["_NSAssertionHandler"] = F["_NSInternalInconsistencyException"];
  F["_objc_exception_throw"] = [](Core& c) { c.request_exit(134, "Objective-C exception thrown"); };
}

}  // namespace astral
