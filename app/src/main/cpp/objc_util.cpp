// AstralHLE core: NSString/NSData/UIImage/CGContext helpers shared by the ObjC runtime.
#include "core.h"
#include "objc_internal.h"
#include <zlib.h>
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <dirent.h>
#include <fstream>
#include <sys/stat.h>
#include <unistd.h>
#include <string>
#include <vector>

#define STB_IMAGE_IMPLEMENTATION
// From memory only: this file decodes an image the guest asks for and never
// reads a file itself. Every format stb knows is on: Cut the Rope 1.6 ships its
// menu background as a JPEG, and a PNG-only build gave nil for it, which left
// its loading screen stuck. STBI_NO_PNG must not come back either: it once left
// stbi_load_from_memory unable to decode any PNG at all.
#define STBI_NO_STDIO
#include "stb_image.h"

namespace astral {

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
  // string is {isa, flags(0x7c8), data(+8), length(+12)}. Flag bit 0x8 marks a
  // UTF-16 payload: a game constant can hold text that the 8-bit form cannot.
  if (p4 < 0x1000 && p8 >= 0x1000) {
    uint32_t len = c.mem.read32(obj + 12);
    if ((p4 & 0x18) == 0x10) {
      std::string out;
      for (uint32_t i = 0; i < len; i++) {
        uint32_t u = c.mem.read16(p8 + i * 2);
        if (u >= 0xd800 && u < 0xdc00 && i + 1 < len) {
          uint32_t lo = c.mem.read16(p8 + (i + 1) * 2);
          if (lo >= 0xdc00 && lo < 0xe000) { u = 0x10000 + ((u - 0xd800) << 10) + (lo - 0xdc00); i++; }
        }
        if (u < 0x80) out += (char)u;
        else if (u < 0x800) { out += (char)(0xc0 | (u >> 6)); out += (char)(0x80 | (u & 0x3f)); }
        else if (u < 0x10000) { out += (char)(0xe0 | (u >> 12)); out += (char)(0x80 | ((u >> 6) & 0x3f)); out += (char)(0x80 | (u & 0x3f)); }
        else { out += (char)(0xf0 | (u >> 18)); out += (char)(0x80 | ((u >> 12) & 0x3f)); out += (char)(0x80 | ((u >> 6) & 0x3f)); out += (char)(0x80 | (u & 0x3f)); }
      }
      return out;
    }
    if (len) return c.mem.cstring(p8, len + 1);
  }
  uint32_t p = p4 >= 0x1000 ? p4 : p8;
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

// The guest sees one home folder. Its .app part is read-only and lives in the
// imported game, the rest (Documents, Library, tmp) is the game's sandbox, so
// the files it writes survive from one run to the next.
static const char* kGuestHome = "/var/mobile/Applications/AstralHLE";

std::string host_path(Core& c, const std::string& gpath, bool write) {
  if (gpath.empty()) return std::string();
  std::string p = gpath;
  size_t h = p.find(kGuestHome);
  if (h != std::string::npos) {
    p.erase(0, h + strlen(kGuestHome));
    if (!p.empty() && p[0] == '/') p.erase(0, 1);
  } else if (p[0] == '/') {
    return std::string();              // an absolute path outside the app
  }
  if (p.empty() || p.find("..") != std::string::npos) return std::string();
  auto in_sandbox = [&]() { return c.sandbox_dir.empty() ? std::string() : c.sandbox_dir + "/" + p; };
  std::string appdir = c.app_name + ".app";
  if (p.compare(0, appdir.size() + 1, appdir + "/") == 0) {
    std::string rel = p.substr(appdir.size() + 1);
    return c.bundle_dir.empty() ? std::string() : c.bundle_dir + "/" + rel;
  }
  const char* writable[] = {"Documents", "Library", "tmp"};
  for (const char* d : writable) {
    size_t n = strlen(d);
    if (p.compare(0, n, d) == 0 && (p.size() == n || p[n] == '/')) return in_sandbox();
  }
  // Anything else lives at the top of the app's home folder, which the game
  // may write (highscores.lua, settings.lua). A read asks the bundle first,
  // because that is where the shipped files are.
  if (write || c.bundle_dir.empty()) return in_sandbox();
  std::string in_bundle = c.bundle_dir + "/" + p;
  FILE* f = fopen(in_bundle.c_str(), "rb");
  if (f) { fclose(f); return in_bundle; }
  return in_sandbox();
}

// Removes a folder and everything under it. Only the app's own tmp folder is
// passed here, so a symlink is never followed (lstat).
static void remove_tree(const std::string& path) {
  struct stat root_st;
  if (lstat(path.c_str(), &root_st) != 0) return;
  if (!S_ISDIR(root_st.st_mode)) { unlink(path.c_str()); return; }   // remove a symlink, do not follow it
  DIR* d = opendir(path.c_str());
  if (!d) return;
  while (dirent* e = readdir(d)) {
    std::string name = e->d_name;
    if (name == "." || name == "..") continue;
    std::string child = path + "/" + name;
    struct stat st;
    if (lstat(child.c_str(), &st) == 0 && S_ISDIR(st.st_mode)) remove_tree(child);
    else unlink(child.c_str());
  }
  closedir(d);
  rmdir(path.c_str());
}

// Creates the game's sandbox folders. The caller sets sandbox_dir to a host
// folder it owns, for example Android/data/<package>/files/sandbox/<game>.
// The layout is the one touchHLE gives an app: Documents, Library (Caches and
// Preferences) and tmp under its home, with Documents/userdata for older games,
// and tmp is empty at every start.
bool prepare_sandbox(Core& c) {
  if (c.sandbox_dir.empty()) return false;
  remove_tree(c.sandbox_dir + "/tmp");
  const char* sub[] = {"", "/Documents", "/Documents/userdata", "/Library", "/Library/Caches", "/Library/Preferences", "/tmp"};
  for (const char* d : sub) mkdir((c.sandbox_dir + d).c_str(), 0777);
  if (getenv("ASTRAL_TRACE")) { c.out("[fs] sandbox '"); c.out(c.sandbox_dir); c.out("'\n"); }
  return true;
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
  // BGRA premultiplied -> RGBA premultiplied. iOS keeps the pixels
  // premultiplied (kCGImageAlphaPremultipliedLast), and a game uploads these
  // bytes to GL and blends with glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA), so
  // the alpha must stay in the colour: un-premultiplying makes every soft edge
  // and glow too bright and flat.
  rgba.resize(stride * ph);
  for (size_t i = 0; i < stride * ph; i += 4) {
    rgba[i] = px[i + 2]; rgba[i + 1] = px[i + 1]; rgba[i + 2] = px[i]; rgba[i + 3] = px[i + 3];
  }
  w = pw; h = ph;
  return true;
}

bool read_host_file(Core& c, const std::string& path, std::vector<uint8_t>& out) {
  // A directory is not a file. Reading one throws out of the C++ stream, which
  // ends the process, so check the type first.
  struct stat st;
  if (stat(path.c_str(), &st) != 0 || !S_ISREG(st.st_mode)) return false;
  std::ifstream in(path, std::ios::binary);
  if (!in) return false;
  out.assign((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  return true;
}

uint32_t read_file_as_nsdata(Core& c, const std::string& gpath) {
  std::vector<uint8_t> bytes;
  std::string hp = host_path(c, gpath);
  if (hp.empty()) hp = gpath;   // path may already be a host path
  bool ok = read_host_file(c, hp, bytes);
  if (getenv("ASTRAL_XMLDBG"))
    fprintf(stderr, "XML read path='%s' host='%s' ok=%d size=%zu\n", gpath.c_str(), hp.c_str(), (int)ok, bytes.size());
  if (!ok) return 0;
  return nsdata(c, bytes);
}

// UIImage objects: isa+0, width+4, height+8, RGBA data+12
uint32_t image_from_file(Core& c, const std::string& gpath) {
  std::vector<uint8_t> bytes;
  std::string hp = host_path(c, gpath);
  if (getenv("ASTRAL_XMLDBG")) fprintf(stderr, "XML image gpath='%s' host='%s'\n", gpath.c_str(), hp.c_str());
  if (getenv("ASTRAL_PNGDBG")) { c.out("[png] hp='"); c.out(hp); c.out("'\n"); }
  if (hp.empty()) hp = gpath;
  if (!read_host_file(c, hp, bytes)) { if (getenv("ASTRAL_PNGDBG")) { c.out("[png] read failed hp='"); c.out(hp); c.out("'\n"); fprintf(stderr, "[png] MISSING '%s'\n", hp.c_str()); } return 0; }
  if (getenv("ASTRAL_PNGDBG")) c.out("[png] bytes=" + std::to_string(bytes.size()) + "\n");
  uint32_t w = 0, h = 0;
  std::vector<uint8_t> px;
  bool have = cbi_png_decode(bytes, w, h, px);   // Xcode CgBI PNGs come first
  if (getenv("ASTRAL_PNGDBG")) c.out("[png] cbi=" + std::to_string((int)have) + " " + std::to_string(w) + "x" + std::to_string(h) + "\n");
  if (!have) {
    int cw = 0, ch = 0, comp = 0;
    unsigned char* p = stbi_load_from_memory(bytes.data(), (int)bytes.size(), &cw, &ch, &comp, 4);
    if (getenv("ASTRAL_PNGDBG")) c.out("[png] stb=" + std::to_string((int)(p != nullptr)) + " " + std::to_string(cw) + "x" + std::to_string(ch) + "\n");
    if (!p) { if (getenv("ASTRAL_PNGDBG")) fprintf(stderr, "[png] DECODE FAIL '%s' %zu bytes: %s\n", hp.c_str(), bytes.size(), stbi_failure_reason()); return 0; }
    w = (uint32_t)cw; h = (uint32_t)ch;
    px.assign(p, p + (size_t)w * h * 4);
    stbi_image_free(p);
    // A CGImage gives premultiplied pixels, and -CGImageGetAlphaInfo already
    // says kCGImageAlphaPremultipliedLast. The guest uploads this buffer to GL
    // with GL_ONE / GL_ONE_MINUS_SRC_ALPHA, so multiply the colour by alpha
    // here; straight pixels turn every shadow and glow into a bright flat wash.
    for (size_t i = 0; i + 3 < px.size(); i += 4) {
      uint32_t a = px[i + 3];
      if (a < 255) {
        px[i] = (uint8_t)((px[i] * a + 127) / 255);
        px[i + 1] = (uint8_t)((px[i + 1] * a + 127) / 255);
        px[i + 2] = (uint8_t)((px[i + 2] * a + 127) / 255);
      }
    }
  }
  if (getenv("ASTRAL_PNGDBG")) fprintf(stderr, "[png] f=%u OK '%s' %ux%u\n", c.frames_run, hp.c_str(), w, h);
  uint32_t obj = c.objc_new_object("UIImage", 20);
  uint32_t buf = c.guest_alloc(w * h * 4);
  c.mem.write_bytes(buf, px.data(), (size_t)w * h * 4);
  c.mem.write32(obj + 4, w);
  c.mem.write32(obj + 8, (uint32_t)h);
  // A JPEG has no alpha, and the engine reads the bytes of such an image as
  // BGRA when it builds the texture. -[UIImage CGImage] swaps the channels for
  // these images only; a PNG keeps the RGBA order.
  bool jpeg = bytes.size() > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8;
  c.mem.write32(obj + 16, jpeg ? 0x4A504547u : 0);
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

// In-guest array used for NSArray / CFArray: isa+0, count+4, data ptr+8, capacity+12.
// The capacity is stored so that appends grow the buffer instead of writing
// past it and corrupting the guest heap.
uint32_t nsarray(Core& c, const std::vector<uint32_t>& items) {
  uint32_t obj = c.objc_new_object("NSArray", 16);
  uint32_t cap = std::max<uint32_t>((uint32_t)items.size(), 8);
  uint32_t buf = c.guest_alloc(cap * 4);
  c.mem.fill(buf, 0, cap * 4);
  for (size_t i = 0; i < items.size(); i++) c.mem.write32(buf + (uint32_t)(i * 4), items[i]);
  c.mem.write32(obj + 4, (uint32_t)items.size());
  c.mem.write32(obj + 8, buf);
  c.mem.write32(obj + 12, cap);
  return obj;
}

// Appends one element to an in-guest array and grows the data buffer when it is
// full, the way a real CFMutableArray does.
void nsarray_append(Core& c, uint32_t self, uint32_t value) {
  uint32_t n = c.mem.read32(self + 4), buf = c.mem.read32(self + 8), cap = c.mem.read32(self + 12);
  if (n >= cap) {
    uint32_t ncap = cap < 8 ? 8 : cap * 2;
    uint32_t nbuf = c.guest_alloc(ncap * 4);
    c.mem.fill(nbuf, 0, ncap * 4);
    for (uint32_t i = 0; i < n; i++) c.mem.write32(nbuf + i * 4, c.mem.read32(buf + i * 4));
    c.mem.write32(self + 8, nbuf);
    c.mem.write32(self + 12, ncap);
    buf = nbuf;
  }
  c.mem.write32(buf + n * 4, value);
  c.mem.write32(self + 4, n + 1);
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

bool read_bundle_file(Core& c, const std::string& path, std::vector<uint8_t>& out) {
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
}  // namespace astral
