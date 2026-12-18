#include "core.h"
#include "gles.h"
#include <cstdio>
#include <cstdlib>
#include <csignal>
#include <fcntl.h>
#include <unistd.h>
#include <fstream>
#include <sstream>
#include <algorithm>

namespace astral {

uint32_t g_watch_addr = 0;
std::string* g_watch_log = nullptr;
uint32_t g_ww_addr = 0;
uint32_t g_ww_val = 0;
const uint32_t* g_ww_pc = nullptr;
bool g_ww_active = false;

// Print the pc of each write that touches the watched address (or that stores
// the watched word), once per pc.
void ww_hit(uint32_t a, uint32_t v, unsigned n) {
  if (g_ww_addr) { if (a > g_ww_addr || g_ww_addr >= a + n) return; }
  else if (!g_ww_val || v != g_ww_val) return;
  static uint32_t seen[48];
  static int k = 0;
  uint32_t pc = g_ww_pc ? *g_ww_pc : 0;
  for (int i = 0; i < k; i++) if (seen[i] == pc) return;
  if (k < 48) seen[k++] = pc;
  fprintf(stderr, "WW write 0x%x = 0x%x (%u bytes) pc=0x%x lr=0x%x\n", a, v, n, pc, g_ww_pc ? g_ww_pc[-1] : 0);
}

Core::Core() {
  cpu.mem = &mem;
  gl_ctx = gl_ctx_create();
  mem.add_auto(0x2FF00000u, 0x30000000u);   // main thread stack
  mem.add_auto(0x40000000u, 0x60000000u);   // heap
  mem.add_auto(0x70000000u, 0xA0000000u);   // mmap area
  mem.map(TRAP_BASE, TRAP_END - TRAP_BASE); // trap pages readable as data (code-as-data reads through imported fn pointers)
  install_hle(*this);
  install_objc_hle(*this);
}

float bits_to_float(uint32_t v) { float f; memcpy(&f, &v, 4); return f; }

// ---- crash trail
namespace {
int g_trail_fd = -1;
std::string g_trail_path;

// Only async-signal-safe calls here: one write of a short fixed message, then
// let the fault kill the process the normal way.
void trail_fault(int sig) {
  char buf[64];
  int n = snprintf(buf, sizeof buf, "\nFAULT: signal %d (fatal)\n", sig);
  if (g_trail_fd >= 0 && n > 0) { ssize_t w = write(g_trail_fd, buf, (size_t)n); (void)w; }
  signal(sig, SIG_DFL);
  raise(sig);
}
}  // namespace

void crash_trail_start(const std::string& dir) {
  crash_trail_clear();
  if (dir.empty()) return;
  std::string path = dir + "/crash.txt";
  int fd = open(path.c_str(), O_WRONLY | O_CREAT | O_TRUNC, 0600);
  if (fd < 0) return;
  g_trail_fd = fd;
  g_trail_path = path;
  for (int sig : {SIGSEGV, SIGBUS, SIGABRT, SIGILL, SIGFPE}) signal(sig, trail_fault);
}

void crash_trail_beat(uint64_t frame, const std::string& tail) {
  if (g_trail_fd < 0) return;
  std::string text = "\n--- frame " + std::to_string(frame) + " ---\n" +
                     (tail.size() > 1500 ? tail.substr(tail.size() - 1500) : tail) + "\n";
  const char* p = text.data();
  size_t left = text.size();
  while (left) {
    ssize_t n = write(g_trail_fd, p, left);
    if (n <= 0) break;
    p += n; left -= (size_t)n;
  }
}

void crash_trail_clear() {
  if (g_trail_fd >= 0) { close(g_trail_fd); g_trail_fd = -1; }
  if (!g_trail_path.empty()) { unlink(g_trail_path.c_str()); g_trail_path.clear(); }
}

uint32_t Core::guest_alloc(uint32_t size) {
  uint32_t sz = (size + 15) & ~15u; if (!sz) sz = 16;
  if ((uint64_t)live_bytes_ + sz > (uint64_t)ram_limit_mb * 1024ull * 1024ull) { ram_limit_hit = true; return 0; }
  live_bytes_ += sz;
  auto it = free_lists_.find(sz);
  if (it != free_lists_.end() && !it->second.empty()) { uint32_t p = it->second.back(); it->second.pop_back(); return p; }
  uint32_t p = heap_ptr_ + 8;
  heap_ptr_ += sz + 16;
  mem.write32(p - 8, sz);
  return p;
}
void Core::guest_free(uint32_t p) {
  // Only a block we handed out goes back on the list. A guest also frees
  // pointers that came from elsewhere, and a wrong size would make the
  // allocator hand out a block that is still in use.
  if (p < 0x40000010u || p >= heap_ptr_) return;
  uint32_t sz = mem.read32(p - 8);
  if (sz < 16 || (sz & 15u)) return;
  if ((uint64_t)p + sz > (uint64_t)heap_ptr_) return;
  if (live_bytes_ >= sz) live_bytes_ -= sz;
  free_lists_[sz].push_back(p);
}
uint32_t Core::alloc_cstr(const std::string& s) {
  uint32_t p = guest_alloc((uint32_t)s.size() + 1);
  mem.write_bytes(p, s.c_str(), s.size() + 1); return p;
}
void Core::out(const std::string& s) {
  // A game can print a huge amount (Touch & Go does). Keep the report small.
  static const size_t kLimit = 2u << 20;
  if (log.size() >= kLimit) return;
  std::string t = s.size() > 4096 ? s.substr(0, 4096) : s;
  log += "  [game] " + t; if (t.empty() || t.back() != '\n') log += "\n";
}

uint32_t Core::trap_addr(const std::string& name) {
  auto it = trap_ids_.find(name);
  if (it != trap_ids_.end()) return TRAP_BASE + it->second * 4;
  uint32_t id = (uint32_t)trap_names_.size();
  trap_names_.push_back(name); trap_ids_[name] = id;
  return TRAP_BASE + id * 4;
}

uint32_t Core::data_symbol(const std::string& name, bool& is_data) {
  is_data = true;
  auto it = data_syms_.find(name);
  if (it != data_syms_.end()) return it->second;
  auto alloc = [&](uint32_t size) { uint32_t a = data_ptr_; data_ptr_ += (size + 15) & ~15u; mem.map(a, size); return a; };
  uint32_t a = 0;
  if (name == "___stack_chk_guard") { a = alloc(4); mem.write32(a, 0xA5C3E1F0u); }
  // A constant string in the binary is {isa, flags, data, length}. Its isa names
  // this class reference, so it must hold the NSString class: then a message to
  // @"..." reaches the NSString handlers, and nsstring_read reads its +8 word.
  else if (name == "___CFConstantStringClassReference") { a = alloc(4); mem.write32(a, objc_class_addr("NSString")); }
  else if (name == "___stderrp" || name == "___stdoutp" || name == "___stdinp") {
    uint32_t file = alloc(88); mem.write32(file + 0x40, name == "___stdinp" ? 0 : (name == "___stdoutp" ? 1 : 2));
    a = alloc(4); mem.write32(a, file);
  }
  else if (name == "__DefaultRuneLocale") {
    a = alloc(3200);
    for (int ch = 0; ch < 256; ch++) {
      uint32_t f = 0;
      bool up = ch >= 'A' && ch <= 'Z', lo = ch >= 'a' && ch <= 'z', dg = ch >= '0' && ch <= '9';
      bool sp = ch == ' ' || (ch >= 9 && ch <= 13), xd = dg || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F');
      bool pr = ch >= 32 && ch < 127, cn = ch < 32 || ch == 127, gr = ch > 32 && ch < 127;
      bool pu = gr && !up && !lo && !dg;
      if (up || lo) f |= 0x100; if (cn) f |= 0x200; if (dg) f |= 0x400; if (gr) f |= 0x800; if (lo) f |= 0x1000;
      if (pu) f |= 0x2000; if (sp) f |= 0x4000; if (up) f |= 0x8000; if (xd) f |= 0x10000; if (ch == ' ' || ch == '\t') f |= 0x20000; if (pr) f |= 0x40000;
      if (dg) f |= (ch - '0'); else if (xd) f |= (10 + ((ch | 0x20) - 'a'));
      mem.write32(a + 52 + ch * 4, f);
      mem.write32(a + 1076 + ch * 4, up ? ch + 32 : ch);
      mem.write32(a + 2100 + ch * 4, lo ? ch - 32 : ch);
    }
  }
  else if (name == "_CGPointZero") { a = alloc(8); mem.write32(a, 0); mem.write32(a + 4, 0); }
  else if (name == "_CGSizeZero") { a = alloc(8); mem.write32(a, 0); mem.write32(a + 4, 0); }
  else if (name == "_CGRectZero" || name == "_UIEdgeInsetsZero" || name == "_NSZeroRect") {
    a = alloc(16);
    for (int i = 0; i < 4; i++) mem.write32(a + i * 4, 0);
  }
  else if (name == "_CGAffineTransformIdentity") {
    // A data import, not a function: the game copies these 24 bytes (a, b, c, d, tx, ty).
    a = alloc(24);
    for (int i = 0; i < 6; i++) mem.write32(a + i * 4, (i == 0 || i == 3) ? 0x3f800000u : 0u);
  }
  else if (name == "_kCFAllocatorDefault") { a = alloc(4); mem.write32(a, 0); }
  else if (name == "_kCFTypeArrayCallBacks") { a = alloc(64); }
  else if (name == "_NSLocalizedDescriptionKey") {
    a = alloc(4);
    uint32_t s = alloc(16), str = alloc_cstr("NSLocalizedDescriptionKey");
    mem.write32(s, objc_class_addr("NSString")); mem.write32(s + 4, 0x7c8);
    mem.write32(s + 8, str); mem.write32(s + 12, 26);
    mem.write32(a, s);
  }
  // A notification name constant is an NSString with the same name as the
  // symbol, without its leading underscore. An app registers it by reference,
  // so a zero slot here leaves the observer registered for every notification.
  else if (name.size() > 13 && name[0] == '_' && name.compare(name.size() - 12, 12, "Notification") == 0 &&
           (name.rfind("_NS", 0) == 0 || name.rfind("_UI", 0) == 0 || name.rfind("_MP", 0) == 0 || name.rfind("_k", 0) == 0)) {
    std::string text = name.substr(1);
    a = alloc(4);
    uint32_t s = alloc(16), str = alloc_cstr(text);
    mem.write32(s, objc_class_addr("NSString")); mem.write32(s + 4, 0x7c8);
    mem.write32(s + 8, str); mem.write32(s + 12, (uint32_t)text.size());
    mem.write32(a, s);
  }
  else if (name.rfind("_kABPerson", 0) == 0) { a = alloc(4); mem.write32(a, 0); }
  else if (name == "__objc_empty_cache" || name == "__objc_empty_vtable") { a = alloc(16); }
  else if (name == "_environ") { uint32_t arr = alloc(8); a = alloc(4); mem.write32(a, arr); }
  else if (name == "___progname") { a = alloc(4); mem.write32(a, alloc_cstr(app_name)); }
  else if (name == "_NXArgc") { a = alloc(4); mem.write32(a, 1); }
  else if (name == "_NXArgv") { a = alloc(4); mem.write32(a, argv_ptr_); }
  else if (name == "_mach_task_self_") { a = alloc(4); mem.write32(a, 0x103); }
  else if (name == "_vm_page_size") { a = alloc(4); mem.write32(a, 4096); }
  else if (name == "_vm_page_mask") { a = alloc(4); mem.write32(a, 4095); }
  else if (name == "_vm_page_shift") { a = alloc(4); mem.write32(a, 12); }
  else if (name.rfind("__ZTVN10__cxxabiv", 0) == 0) {
    // Undefined C++ ABI vtables (class_type_info / si_class_type_info / vmi): the
    // game's RTTI code reads these as data. Lay out a minimal Itanium-style vtable
    // plus the matching typeinfo object and type name string.
    std::string cls = name.substr(4);                      // e.g. N10__cxxabiv117__class_type_infoE
    std::string tname = cls;                               // mangled type name for __ZTS
    uint32_t tstr = alloc_cstr("_ZTS" + tname.substr(0, tname.size() - 1));
    uint32_t ti = alloc(16);
    uint32_t vt = alloc(24);
    bool si = name.find("si_class_type_info") != std::string::npos;
    mem.write32(vt + 0, 0);                                // offset-to-top
    mem.write32(vt + 4, ti);                               // typeinfo pointer
    mem.write32(vt + 8, 0);                                // virtual slots (unused for RTTI compares)
    mem.write32(vt + 12, 0);
    mem.write32(vt + 16, 0);
    mem.write32(ti + 0, vt + 8);                           // typeinfo vptr
    mem.write32(ti + 4, tstr);                             // type name
    mem.write32(ti + 8, si ? vt : 0);                      // si: pointer to base typeinfo
    a = vt;
  }
  else if (name.rfind("__ZTSN10__cxxabiv", 0) == 0) {
    a = alloc_cstr("_ZTS" + name.substr(4, name.size() - 5));
  }
  else is_data = false;
  if (is_data) data_syms_[name] = a;
  return a;
}

uint32_t Core::symbol_addr(const std::string& name) {
  bool is_data; uint32_t a = data_symbol(name, is_data);
  return is_data ? a : trap_addr(name);
}

// iOS runs the C++ static constructors of a binary before main. Programs keep
// them in __mod_init_func; without this, every static object starts unbuilt.
void Core::run_module_init() {
  static const bool off = getenv("ASTRAL_NO_MODINIT") != nullptr;
  if (off) return;
  int ran = 0, bad = 0;
  for (auto& sec : info.secs) {
    if (sec.name != "__mod_init_func" && sec.type() != 9) continue;   // 9 = S_MOD_INIT_FUNC_POINTERS
    for (uint32_t off2 = 0; off2 + 4 <= sec.size; off2 += 4) {
      uint32_t fn = mem.read32(sec.addr + off2);
      if (!fn) continue;
      bool was_exited = exited;
      std::string was_reason = stop_reason;
      exited = false;
      call_guest(fn, {});
      ran++;
      if (exited) {
        bad++;
        log += "Module initializer " + symbol_near(fn) + " stopped the run (" + stop_reason + ")\n";
        exited = was_exited;
        stop_reason = was_reason;
      }
    }
  }
  if (ran) log += "Ran " + std::to_string(ran) + " module initializer(s)" + (bad ? ", " + std::to_string(bad) + " stopped" : "") + "\n";
}

bool Core::load_file(const std::string& path) {
  std::ifstream in(path, std::ios::binary);
  if (!in) { log += "Cannot open " + path + "\n"; return false; }
  std::vector<uint8_t> f((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  if (!parse_macho(f, info)) { log += "Mach-O error: " + info.error + "\n"; return false; }
  if (info.cputype != 12) { log += "Unsupported CPU type\n"; return false; }
  if (info.has_crypt && info.cryptid) { log += "This binary is still encrypted (FairPlay). A decrypted IPA is needed.\n"; return false; }
  size_t base = info.slice_off;
  std::string image;
  for (auto& s : info.segs) {
    if (s.name == "__PAGEZERO" || s.vmsize == 0) continue;
    mem.map(s.vmaddr, s.vmsize);
    bool copied = true;
    if (s.filesize) {
      // Copy what the file holds, even when it is shorter than the header says:
      // the part that is there is better than zeros in the whole segment.
      size_t start = base + s.fileoff;
      if (start < f.size()) {
        size_t have = f.size() - start;
        size_t n = s.filesize < have ? s.filesize : have;
        mem.write_bytes(s.vmaddr, f.data() + start, n);
        copied = n == s.filesize;
      } else copied = false;
    }
    char b[120];
    snprintf(b, sizeof b, " %s %06x@%08x%s", s.name.c_str(), s.filesize, s.vmaddr, copied ? "" : "(short file)");
    image += b;
  }
  // Name every segment and its size: a segment the loader could not copy
  // leaves zeros that a game only shows much later (an exception table, say).
  log += "Image: " + image + " (file " + std::to_string(f.size()) + " bytes, " + std::to_string(info.secs.size()) + " sections)\n";
  mem.map(0xFFFF4000u, 0x1000);   // commpage
  file_bytes_ = f;
  // ASTRAL_NOEHTAB zeroes the exception tables in memory. It reproduces a run
  // whose read-only data did not arrive, as a report from a phone showed.
  if (getenv("ASTRAL_NOEHTAB")) {
    // 1 zeroes the whole section; 2 keeps the first 0x30 bytes, so the call-site
    // tables stay and only the action and type tables are lost, as a phone run
    // showed.
    const bool keep_head = atoi(getenv("ASTRAL_NOEHTAB")) == 2;
    size_t zeroed = 0;
    for (auto& s : info.secs) {
      if (s.name != "__gcc_except_tab" || !s.size) continue;
      uint32_t start = keep_head ? (s.size > 0x30 ? 0x30 : 0) : 0;
      if (start >= s.size) continue;
      mem.fill(s.addr + start, 0, s.size - start);
      zeroed += s.size - start;
    }
    log += "Exception tables zeroed in memory: " + std::to_string(zeroed) + " bytes\n";
  }
  // iOS starts from the nib named in Info.plist (NSMainNibFile). Read it here so the
  // core knows which screen comes first, in the app and in the harness.
  if (main_nib.empty()) {
    std::string dir = bundle_dir.empty() ? game_dir : bundle_dir;
    if (!dir.empty()) {
      std::string plist = dir + "/Info.plist";
      if (read_plist_string(plist, "NSMainNibFile", main_nib)) {
        if (app_name == "game") {
          std::string exe;
          if (read_plist_string(plist, "CFBundleExecutable", exe) && !exe.empty()) app_name = exe;
        }
      }
      // The initial interface orientation: an old landscape app draws in a
      // portrait window and expects UIKit to turn it.
      if (!plist_orientation) {
        std::string o;
        if (read_plist_string(plist, "UIInterfaceOrientation", o)) {
          if (o.find("LandscapeRight") != std::string::npos) plist_orientation = 3;
          else if (o.find("LandscapeLeft") != std::string::npos) plist_orientation = 4;
          else if (o.find("PortraitUpsideDown") != std::string::npos) plist_orientation = 2;
          else if (o.find("Portrait") != std::string::npos) plist_orientation = 1;
        }
      }
    }
  }
  if (!main_nib.empty()) log += "Main nib: " + main_nib + "\n";
  setup_stack();
  bind_all();
  apply_section_relocs();
  load_objc_classes();
  run_objc_load();
  log_objc_summary();
  run_module_init();
  // per-game boot overrides (Touch & Go): force the loading state machine to run
  if (sound_flag_addr && mem.mapped(sound_flag_addr)) mem.write32(sound_flag_addr, 0);
  return true;
}

// Reads bytes of a loaded section from the file image, so a table that guest
// memory has lost can still be read. VA -> section -> file offset.
bool Core::image_read(uint32_t va, uint32_t n, void* out) {
  for (auto& s : info.secs) {
    if (s.type() == 1 || !s.size) continue;      // zero-fill sections have no bytes
    if (va < s.addr || (uint64_t)va + n > (uint64_t)s.addr + s.size) continue;
    size_t off = (size_t)info.slice_off + s.offset + (va - s.addr);
    if (off + n > file_bytes_.size()) { eh_img_miss++; return false; }
    memcpy(out, file_bytes_.data() + off, n);
    eh_img_ok++;
    return true;
  }
  // The segment table answers when the section table does not: every address
  // inside a segment's file size has the same bytes in the file.
  for (auto& s : info.segs) {
    if (s.name == "__PAGEZERO" || !s.filesize) continue;
    if (va < s.vmaddr || (uint64_t)va + n > (uint64_t)s.vmaddr + s.filesize) continue;
    size_t off = (size_t)info.slice_off + s.fileoff + (va - s.vmaddr);
    if (off + n > file_bytes_.size()) continue;
    memcpy(out, file_bytes_.data() + off, n);
    eh_img_ok++;
    return true;
  }
  eh_img_miss++;
  return false;
}

std::string Core::symbol_near(uint32_t addr) {
  addr &= ~1u;
  uint32_t best = 0; const Sym* bs = nullptr;
  for (auto& s : info.syms) {
    if (s.type & 0xe0) continue;                  // stabs and debug entries
    if ((s.type & 0x0e) != 0x0e) continue;        // N_SECT (local or external)
    uint32_t v = s.value & ~1u;
    if (v && v <= addr && v >= best) { best = v; bs = &s; }
  }
  if (!bs || addr - best > 0x4000) return std::string();
  char b[300];
  if (addr == best) snprintf(b, sizeof b, "%s", bs->name.c_str());
  else snprintf(b, sizeof b, "%s+0x%x", bs->name.c_str(), addr - best);
  return b;
}

void Core::setup_stack() {
  uint32_t top = sp_top_ - 0x100;
  std::string path = "/var/mobile/Applications/AstralHLE/" + app_name + ".app/" + app_name;
  uint32_t pstr = top - 0x200; mem.write_bytes(pstr, path.c_str(), path.size() + 1);
  uint32_t sp = (top - 0x400) & ~7u;
  mem.write32(sp, 1);           // argc
  mem.write32(sp + 4, pstr);    // argv[0]
  mem.write32(sp + 8, 0);       // argv terminator
  mem.write32(sp + 12, 0);      // envp terminator
  mem.write32(sp + 16, pstr);   // apple[0]
  mem.write32(sp + 20, 0);
  argv_ptr_ = sp + 4; envp_ptr_ = sp + 12; apple_ptr_ = sp + 16;
  cpu.r[13] = sp;
}

void Core::bind_all() {
  size_t nbound = 0;
  for (auto& s : info.secs) {
    if (s.type() != 6 && s.type() != 7) continue;   // non-lazy / lazy symbol pointers
    uint32_t count = s.size / 4;
    for (uint32_t i = 0; i < count; i++) {
      uint32_t idx = s.reserved1 + i;
      if (idx >= info.indirect.size()) continue;
      uint32_t sym = info.indirect[idx];
      if (sym & 0x80000000u) continue;   // local / absolute
      if (sym >= info.syms.size()) continue;
      mem.write32(s.addr + i * 4, symbol_addr(info.syms[sym].name)); nbound++;
    }
  }
  for (auto& r : info.extrels) {
    if (!r.ext || r.length != 2 || r.symnum >= info.syms.size()) continue;
    uint32_t addr = r.addr;   // classic (pre-dyld_info) relocations hold a VM address
    if (!mem.mapped(addr) && !info.segs.empty()) addr += info.segs[0].vmaddr;
    if (!mem.mapped(addr)) continue;
    mem.write32(addr, symbol_addr(info.syms[r.symnum].name) + mem.read32(addr)); nbound++;
  }
  log += "Bound " + std::to_string(nbound) + " imports (" + std::to_string(trap_names_.size() - 1) + " functions).\n";
}

void Core::log_objc_summary() {
  size_t m = 0;
  for (auto& c : objc_classes) m += c.second.guest_methods.size();
  char b[160];
  snprintf(b, sizeof b, "Objective-C: %zu guest classes, %zu guest methods parsed\n", objc_classes.size(), m);
  log += b;
  if (getenv("ASTRAL_DUMP")) {
    for (auto& c : objc_classes) {
      log += "class " + c.first + ":\n";
      for (auto& g : c.second.guest_methods) {
        char b2[128]; snprintf(b2, sizeof b2, "  %s @ %08x\n", g.first.c_str(), g.second);
        log += b2;
      }
    }
  }
}

}  // namespace astral
