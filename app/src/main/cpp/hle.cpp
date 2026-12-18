// AstralHLE core: high-level emulation of libSystem (C library, pthread, mach, dyld).
#include "core.h"
#include "objc_internal.h"
#include <zlib.h>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <cstdlib>
#include <map>
#include <set>

namespace astral {

namespace {

struct ArgSrc {
  Core& c; int slot; uint32_t va; bool isva;
  uint32_t next32() {
    if (isva) { uint32_t v = c.mem.read32(va); va += 4; return v; }
    uint32_t v = slot < 4 ? c.cpu.r[slot] : c.mem.read32(c.cpu.r[13] + 4 * (slot - 4)); slot++; return v;
  }
  uint64_t next64() {
    if (isva) { va = (va + 7) & ~7u; uint64_t lo = c.mem.read32(va), hi = c.mem.read32(va + 4); va += 8; return lo | (hi << 32); }
    if (slot & 1) slot++;
    uint64_t lo = next32(); uint64_t hi = next32(); return lo | (hi << 32);
  }
};

double bits_to_double(uint32_t lo, uint32_t hi) { uint64_t b = ((uint64_t)hi << 32) | lo; double d; memcpy(&d, &b, 8); return d; }
void ret_double(Core& c, double d) { uint64_t b; memcpy(&b, &d, 8); c.ret64(b); }
float bits_to_float(uint32_t v) { float f; memcpy(&f, &v, 4); return f; }
void ret_float(Core& c, float f) { uint32_t b; memcpy(&b, &f, 4); c.ret(b); }

uint64_t now_ns() { return (uint64_t)std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch()).count(); }

}  // namespace

std::string Core::format_c(uint32_t fmt, int first_slot, uint32_t va_ptr, bool use_va) {
  ArgSrc a{*this, first_slot, va_ptr, use_va};
  std::string f = mem.cstring(fmt, 4096), out;
  for (size_t i = 0; i < f.size(); i++) {
    if (f[i] != '%') { out.push_back(f[i]); continue; }
    i++; if (i >= f.size()) break;
    if (f[i] == '%') { out.push_back('%'); continue; }
    std::string flags; int width = -1, prec = -1;
    while (i < f.size() && strchr("-+ #0", f[i])) flags.push_back(f[i++]);
    if (i < f.size() && f[i] == '*') { width = (int)a.next32(); i++; if (width < 0) { flags += "-"; width = -width; } }
    else { if (i < f.size() && isdigit((unsigned char)f[i])) { width = 0; while (i < f.size() && isdigit((unsigned char)f[i])) width = width * 10 + (f[i++] - '0'); } }
    if (i < f.size() && f[i] == '.') {
      i++; prec = 0;
      if (i < f.size() && f[i] == '*') { prec = (int)a.next32(); i++; }
      else while (i < f.size() && isdigit((unsigned char)f[i])) prec = prec * 10 + (f[i++] - '0');
    }
    int lng = 0;
    while (i < f.size() && strchr("hlzjtLq", f[i])) { if (f[i] == 'l' || f[i] == 'q' || f[i] == 'j') lng++; i++; }
    if (i >= f.size()) break;
    char conv = f[i];
    std::string spec = "%" + flags;
    if (width >= 0) spec += std::to_string(width);
    if (prec >= 0) spec += "." + std::to_string(prec);
    char buf[512];
    switch (conv) {
      case 'd': case 'i': {
        long long v = lng >= 2 ? (long long)a.next64() : (long long)(int32_t)a.next32();
        snprintf(buf, sizeof buf, (spec + "lld").c_str(), v); out += buf; break; }
      case 'u': case 'x': case 'X': case 'o': {
        unsigned long long v = lng >= 2 ? a.next64() : (unsigned long long)a.next32();
        snprintf(buf, sizeof buf, (spec + "ll" + conv).c_str(), v); out += buf; break; }
      case 'c': { snprintf(buf, sizeof buf, (spec + "c").c_str(), (int)a.next32()); out += buf; break; }
      case 'p': { snprintf(buf, sizeof buf, "0x%x", a.next32()); out += buf; break; }
      case 's': { uint32_t p = a.next32(); std::string s = p ? mem.cstring(p, 8192) : "(null)"; snprintf(buf, sizeof buf, (spec + "s").c_str(), s.c_str()); out += buf; break; }
      case '@': {   // an object argument in -stringWithFormat:
        uint32_t o = a.next32();
        if (o) out += nsstring_read(*this, o);
        else out += "(null)";
        break; }
      case 'f': case 'F': case 'e': case 'E': case 'g': case 'G': case 'a': case 'A': {
        double d = bits_to_double((uint32_t)0, 0); uint64_t b = a.next64(); memcpy(&d, &b, 8);
        snprintf(buf, sizeof buf, (spec + conv).c_str(), d); out += buf; break; }
      case 'n': a.next32(); break;
      default: out.push_back('%'); out.push_back(conv);
    }
  }
  return out;
}

void install_hle(Core& core) {
  auto& F = core.fns;
  auto rd = [](Core& c, uint32_t a) { return c.mem.read8(a); };

  // ---------------------------------------------------------------- startup / mach / dyld
  for (const char* n : {"_mach_init_routine", "__cthread_init_routine", "___keymgr_dwarf2_register_sections", "__dyld_register_func_for_add_image",
                        "__dyld_register_func_for_remove_image", "_pthread_mutexattr_init", "_pthread_mutexattr_settype", "_pthread_mutexattr_destroy",
                        "_pthread_attr_init", "_pthread_attr_destroy", "_pthread_attr_setdetachstate", "_pthread_attr_setstacksize", "_signal", "_sigaction", "_setlocale_dummy"})
    F[n] = [](Core& c) { c.ret(0); };
  F["_atexit"] = [](Core& c) { c.ret(0); };
  F["___cxa_atexit"] = [](Core& c) { c.ret(0); };
  F["___cxa_finalize"] = [](Core& c) { c.ret(0); };
  // Every clock runs on emulated time. A game that waits two seconds of clock
  // waiting then waits two seconds of frames, however fast the host runs.
  F["_mach_absolute_time"] = [](Core& c) { c.ret64((uint64_t)(c.emu_time * 1e9)); };
  F["_mach_timebase_info"] = [](Core& c) { uint32_t p = c.arg(0); c.mem.write32(p, 1); c.mem.write32(p + 4, 1); c.ret(0); };
  F["_mach_task_self"] = [](Core& c) { c.ret(0x103); };
  // This device has no network interfaces, so the list of addresses is empty.
  F["_getifaddrs"] = [](Core& c) { if (c.arg(0)) c.mem.write32(c.arg(0), 0); c.ret(0xFFFFFFFFu); };
  F["_freeifaddrs"] = [](Core& c) { c.ret(0); };
  F["__dyld_image_count"] = [](Core& c) { c.ret(1); };
  F["__dyld_get_image_vmaddr_slide"] = [](Core& c) { c.ret(0); };
  F["__dyld_get_image_header"] = [](Core& c) { uint32_t a = 0; for (auto& s : c.info.segs) if (s.name == "__TEXT") a = s.vmaddr; c.ret(a); };
  F["__NSGetArgc"] = [](Core& c) { uint32_t p = c.guest_alloc(4); c.mem.write32(p, 1); c.ret(p); };
  F["__NSGetArgv"] = [](Core& c) { uint32_t p = c.guest_alloc(4); c.mem.write32(p, c.argv_ptr_); c.ret(p); };
  F["__NSGetExecutablePath"] = [](Core& c) {
    std::string path = "/var/mobile/Applications/AstralHLE/" + c.app_name + ".app/" + c.app_name;
    uint32_t buf = c.arg(0), szp = c.arg(1);
    if (c.mem.read32(szp) < path.size() + 1) { c.mem.write32(szp, (uint32_t)path.size() + 1); c.ret(0xFFFFFFFFu); return; }
    c.mem.write_bytes(buf, path.c_str(), path.size() + 1); c.ret(0); };

  // ---------------------------------------------------------------- memory
  F["_malloc"] = [](Core& c) { c.ret(c.guest_alloc(c.arg(0))); };
  F["_valloc"] = F["_malloc"];
  F["_calloc"] = [](Core& c) { uint32_t n = c.arg(0) * c.arg(1); uint32_t p = c.guest_alloc(n); c.mem.fill(p, 0, n); c.ret(p); };
  F["_free"] = [](Core& c) { c.guest_free(c.arg(0)); };
  F["_realloc"] = [](Core& c) {
    uint32_t old = c.arg(0), n = c.arg(1);
    if (!old) { c.ret(c.guest_alloc(n)); return; }
    uint32_t osz = c.guest_size(old);
    if (n <= osz) { c.ret(old); return; }
    uint32_t p = c.guest_alloc(n); std::vector<uint8_t> t(osz); c.mem.read_bytes(old, t.data(), osz); c.mem.write_bytes(p, t.data(), osz);
    c.guest_free(old); c.ret(p); };
  F["_memcpy"] = [](Core& c) {
    uint32_t d = c.arg(0), s = c.arg(1), n = c.arg(2); std::vector<uint8_t> t(n); c.mem.read_bytes(s, t.data(), n); c.mem.write_bytes(d, t.data(), n); c.ret(d); };
  F["_memmove"] = F["_memcpy"]; F["___memcpy_chk"] = F["_memcpy"]; F["___memmove_chk"] = F["_memcpy"];
  F["_memset"] = [](Core& c) { c.mem.fill(c.arg(0), (uint8_t)c.arg(1), c.arg(2)); c.ret(c.arg(0)); };
  F["___memset_chk"] = F["_memset"];
  F["_bzero"] = [](Core& c) { c.mem.fill(c.arg(0), 0, c.arg(1)); };
  F["_memcmp"] = [](Core& c) {
    uint32_t a = c.arg(0), b = c.arg(1), n = c.arg(2); int r = 0;
    for (uint32_t i = 0; i < n && !r; i++) r = (int)c.mem.read8(a + i) - (int)c.mem.read8(b + i);
    c.ret((uint32_t)r); };
  F["_memchr"] = [](Core& c) {
    uint32_t p = c.arg(0), n = c.arg(2); uint8_t v = (uint8_t)c.arg(1);
    for (uint32_t i = 0; i < n; i++) if (c.mem.read8(p + i) == v) { c.ret(p + i); return; }
    c.ret(0); };

  // ---------------------------------------------------------------- strings
  F["_strlen"] = [](Core& c) { uint32_t p = c.arg(0), n = 0; while (c.mem.read8(p + n) && !c.mem.fault) n++; c.ret(n); };
  F["_strcmp"] = [](Core& c) {
    uint32_t a = c.arg(0), b = c.arg(1); int r = 0;
    for (uint32_t i = 0;; i++) { uint8_t x = c.mem.read8(a + i), y = c.mem.read8(b + i); if (x != y) { r = (int)x - (int)y; break; } if (!x) break; }
    c.ret((uint32_t)r); };
  F["_strncmp"] = [](Core& c) {
    uint32_t a = c.arg(0), b = c.arg(1), n = c.arg(2); int r = 0;
    for (uint32_t i = 0; i < n; i++) { uint8_t x = c.mem.read8(a + i), y = c.mem.read8(b + i); if (x != y) { r = (int)x - (int)y; break; } if (!x) break; }
    c.ret((uint32_t)r); };
  F["_strcasecmp"] = [](Core& c) {
    uint32_t a = c.arg(0), b = c.arg(1); int r = 0;
    for (uint32_t i = 0;; i++) { int x = tolower(c.mem.read8(a + i)), y = tolower(c.mem.read8(b + i)); if (x != y) { r = x - y; break; } if (!x) break; }
    c.ret((uint32_t)r); };
  F["_strncasecmp"] = [](Core& c) {
    uint32_t a = c.arg(0), b = c.arg(1), n = c.arg(2); int r = 0;
    for (uint32_t i = 0; i < n; i++) { int x = tolower(c.mem.read8(a + i)), y = tolower(c.mem.read8(b + i)); if (x != y) { r = x - y; break; } if (!x) break; }
    c.ret((uint32_t)r); };
  F["_strcpy"] = [](Core& c) { uint32_t d = c.arg(0), s = c.arg(1); uint32_t i = 0; for (;; i++) { uint8_t v = c.mem.read8(s + i); c.mem.write8(d + i, v); if (!v) break; } c.ret(d); };
  F["___strcpy_chk"] = F["_strcpy"];
  F["_strncpy"] = [](Core& c) {
    uint32_t d = c.arg(0), s = c.arg(1), n = c.arg(2); bool end = false;
    for (uint32_t i = 0; i < n; i++) { uint8_t v = end ? 0 : c.mem.read8(s + i); if (!v) end = true; c.mem.write8(d + i, v); }
    c.ret(d); };
  F["___strncpy_chk"] = F["_strncpy"];
  F["_strcat"] = [](Core& c) {
    uint32_t d = c.arg(0), s = c.arg(1), n = 0; while (c.mem.read8(d + n)) n++;
    for (uint32_t i = 0;; i++) { uint8_t v = c.mem.read8(s + i); c.mem.write8(d + n + i, v); if (!v) break; }
    c.ret(d); };
  F["___strcat_chk"] = F["_strcat"];
  F["_strncat"] = [](Core& c) {
    uint32_t d = c.arg(0), s = c.arg(1), m = c.arg(2), n = 0; while (c.mem.read8(d + n)) n++;
    uint32_t i = 0; for (; i < m; i++) { uint8_t v = c.mem.read8(s + i); if (!v) break; c.mem.write8(d + n + i, v); }
    c.mem.write8(d + n + i, 0); c.ret(d); };
  F["_strchr"] = [](Core& c) {
    uint32_t p = c.arg(0); uint8_t ch = (uint8_t)c.arg(1);
    for (uint32_t i = 0;; i++) { uint8_t v = c.mem.read8(p + i); if (v == ch) { c.ret(p + i); return; } if (!v) break; }
    c.ret(0); };
  F["_strrchr"] = [](Core& c) {
    uint32_t p = c.arg(0); uint8_t ch = (uint8_t)c.arg(1); uint32_t last = 0;
    for (uint32_t i = 0;; i++) { uint8_t v = c.mem.read8(p + i); if (v == ch) last = p + i; if (!v) break; }
    c.ret(last); };
  F["_strftime"] = [](Core& c) {
    std::string fmt = c.mem.cstring(c.arg(1), 256);
    std::string out(fmt.size() * 4 + 64, '\0');
    // The guest writes its own struct tm; read the fields it is known to set.
    int32_t f[9];
    for (int i = 0; i < 9; i++) f[i] = (int32_t)c.mem.read32(c.arg(2) + i * 4);
    struct tm t;
    memset(&t, 0, sizeof t);
    t.tm_sec = f[0]; t.tm_min = f[1]; t.tm_hour = f[2]; t.tm_mday = f[3];
    t.tm_mon = f[4]; t.tm_year = f[5]; t.tm_wday = f[6]; t.tm_yday = f[7]; t.tm_isdst = f[8];
    size_t n = strftime(&out[0], out.size(), fmt.c_str(), &t);
    if (n) c.mem.write_bytes(c.arg(0), (const uint8_t*)out.c_str(), n + 1);
    c.ret((uint32_t)n); };
  F["_strpbrk"] = [](Core& c) {
    std::string s = c.mem.cstring(c.arg(0), 1 << 20), acc = c.mem.cstring(c.arg(1), 4096);
    size_t pos = s.find_first_of(acc);
    c.ret(pos == std::string::npos ? 0 : c.arg(0) + (uint32_t)pos); };
  F["_strstr"] = [](Core& c) {
    std::string h = c.mem.cstring(c.arg(0), 1 << 20), n = c.mem.cstring(c.arg(1), 4096); size_t pos = h.find(n);
    c.ret(pos == std::string::npos ? 0 : c.arg(0) + (uint32_t)pos); };
  F["_strdup"] = [](Core& c) { c.ret(c.alloc_cstr(c.mem.cstring(c.arg(0), 1 << 20))); };
  F["_atoi"] = [](Core& c) { c.ret((uint32_t)atoi(c.mem.cstring(c.arg(0), 64).c_str())); };
  F["_atol"] = F["_atoi"];
  F["_strtol"] = [](Core& c) {
    std::string s = c.mem.cstring(c.arg(0), 128); char* end = nullptr; long v = strtol(s.c_str(), &end, (int)c.arg(2));
    if (c.arg(1)) c.mem.write32(c.arg(1), c.arg(0) + (uint32_t)(end - s.c_str())); c.ret((uint32_t)v); };
  F["_strtoul"] = F["_strtol"];
  F["_strtod"] = [](Core& c) {
    std::string s = c.mem.cstring(c.arg(0), 256); char* end = nullptr; double v = strtod(s.c_str(), &end);
    if (c.arg(1)) c.mem.write32(c.arg(1), c.arg(0) + (uint32_t)(end - s.c_str()));
    uint64_t b; std::memcpy(&b, &v, 8); c.ret64(b); };
  F["_atof"] = [](Core& c) {
    double v = atof(c.mem.cstring(c.arg(0), 256).c_str());
    uint64_t b; std::memcpy(&b, &v, 8); c.ret64(b); };
  F["_toupper"] = [](Core& c) { c.ret((uint32_t)toupper((int)c.arg(0))); };
  F["_tolower"] = [](Core& c) { c.ret((uint32_t)tolower((int)c.arg(0))); };
  F["__tolower"] = F["_tolower"];
  F["___tolower"] = F["_tolower"];
  F["__toupper"] = F["_toupper"];
  F["___toupper"] = F["_toupper"];
  F["___maskrune"] = [](Core& c) {   // used by isalpha() etc.: look the character class up in our rune table
    uint32_t ch = c.arg(0) & 0xFF, mask = c.arg(1); uint32_t table = 0;
    bool is_data; table = c.data_symbol("__DefaultRuneLocale", is_data);
    c.ret(c.mem.read32(table + 52 + ch * 4) & mask); };

  // ---------------------------------------------------------------- stdio (output only for now)
  F["_printf"] = [](Core& c) { c.out(c.format_c(c.arg(0), 1, 0, false)); c.ret(0); };
  F["_puts"] = [](Core& c) { c.out(c.mem.cstring(c.arg(0))); c.ret(0); };
  F["_putchar"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_fprintf"] = [](Core& c) { c.out(c.format_c(c.arg(1), 2, 0, false)); c.ret(0); };
  F["_vprintf"] = [](Core& c) { c.out(c.format_c(c.arg(0), 0, c.arg(1), true)); c.ret(0); };
  F["_vfprintf"] = [](Core& c) { c.out(c.format_c(c.arg(1), 0, c.arg(2), true)); c.ret(0); };
  F["_fputs"] = [](Core& c) { c.out(c.mem.cstring(c.arg(0))); c.ret(0); };
  F["_fflush"] = [](Core& c) { c.ret(0); };
  F["_sprintf"] = [](Core& c) { std::string s = c.format_c(c.arg(1), 2, 0, false); c.mem.write_bytes(c.arg(0), s.c_str(), s.size() + 1); c.ret((uint32_t)s.size()); };
  F["___sprintf_chk"] = [](Core& c) { std::string s = c.format_c(c.arg(3), 4, 0, false); c.mem.write_bytes(c.arg(0), s.c_str(), s.size() + 1); c.ret((uint32_t)s.size()); };
  F["_snprintf"] = [](Core& c) {
    std::string s = c.format_c(c.arg(2), 3, 0, false); uint32_t n = c.arg(1);
    if (n) { std::string t = s.substr(0, n - 1); c.mem.write_bytes(c.arg(0), t.c_str(), t.size() + 1); }
    c.ret((uint32_t)s.size()); };
  F["___snprintf_chk"] = [](Core& c) {
    std::string s = c.format_c(c.arg(4), 5, 0, false); uint32_t n = c.arg(1);
    if (n) { std::string t = s.substr(0, n - 1); c.mem.write_bytes(c.arg(0), t.c_str(), t.size() + 1); }
    c.ret((uint32_t)s.size()); };
  F["_sscanf"] = [](Core& c) {
    std::string s = c.mem.cstring(c.arg(0), 8192);
    std::string f = c.mem.cstring(c.arg(1), 512);
    size_t si = 0, fi = 0;
    int slot = 2, got = 0;
    auto space = [](char ch) { return ch == ' ' || ch == '\t' || ch == '\n' || ch == '\r'; };
    auto skip_ws = [&] { while (si < s.size() && space(s[si])) si++; };
    while (fi < f.size()) {
      if (space(f[fi])) { skip_ws(); fi++; continue; }
      if (f[fi] != '%') {
        if (si < s.size() && s[si] == f[fi]) { si++; fi++; continue; }
        break;
      }
      fi++;
      if (fi < f.size() && f[fi] == '%') { fi++; if (si < s.size() && s[si] == '%') si++; continue; }
      while (fi < f.size() && (f[fi] == '*' || (f[fi] >= '0' && f[fi] <= '9') || f[fi] == 'l' || f[fi] == 'h')) {
        if (f[fi] == '*') { c.ret(0); return; }
        fi++;
      }
      if (fi >= f.size()) break;
      char conv = f[fi++];
      if (conv != 'c') skip_ws();
      size_t start = si;
      if (conv == 's' || conv == 'c') {
        while (si < s.size() && !space(s[si])) si++;
      } else if (conv == 'd' || conv == 'i' || conv == 'u' || conv == 'x' || conv == 'X' || conv == 'f' || conv == 'g' || conv == 'e') {
        while (si < s.size() && (isdigit((unsigned char)s[si]) || s[si] == '-' || s[si] == '+' || s[si] == '.' ||
                                  s[si] == 'x' || s[si] == 'X' || (tolower((unsigned char)s[si]) >= 'a' && tolower((unsigned char)s[si]) <= 'f'))) si++;
      } else {
        break;
      }
      std::string tok = s.substr(start, si - start);
      if (tok.empty()) break;
      uint32_t dest = c.arg(slot++);
      if (!dest) break;
      if (conv == 's' || conv == 'c') {
        uint32_t n = (uint32_t)tok.size();
        if (n > 4000) n = 4000;
        c.mem.write_bytes(dest, tok.data(), n);
        if (conv == 's') c.mem.write8(dest + n, 0);
      } else if (conv == 'd' || conv == 'i') {
        c.mem.write32(dest, (uint32_t)(int32_t)strtol(tok.c_str(), nullptr, 0));
      } else if (conv == 'u' || conv == 'x' || conv == 'X') {
        c.mem.write32(dest, (uint32_t)strtoul(tok.c_str(), nullptr, conv == 'u' ? 10 : 16));
      } else {
        float v = (float)atof(tok.c_str());
        uint32_t b;
        memcpy(&b, &v, 4);
        c.mem.write32(dest, b);
      }
      got++;
    }
    c.ret((uint32_t)got);
  };
  F["_vsnprintf"] = [](Core& c) {
    std::string s = c.format_c(c.arg(2), 0, c.arg(3), true); uint32_t n = c.arg(1);
    if (n) { std::string t = s.substr(0, n - 1); c.mem.write_bytes(c.arg(0), t.c_str(), t.size() + 1); }
    c.ret((uint32_t)s.size()); };
  F["_vsprintf"] = [](Core& c) { std::string s = c.format_c(c.arg(1), 0, c.arg(2), true); c.mem.write_bytes(c.arg(0), s.c_str(), s.size() + 1); c.ret((uint32_t)s.size()); };

  // ---------------------------------------------------------------- process / stdlib
  F["_abort"] = [](Core& c) { c.request_exit(134, "abort() was called"); };
  F["_exit"] = [](Core& c) { c.request_exit((int)c.arg(0), "exit() was called"); };
  F["__exit"] = F["_exit"];
  F["___stack_chk_fail"] = [](Core& c) { c.request_exit(134, "stack protector check failed"); };
  F["___assert_rtn"] = [](Core& c) {
    std::string m = c.mem.cstring(c.arg(1), 200) + ": " + c.mem.cstring(c.arg(3), 200);
    c.out("assert: " + m + "\n");
    // A failing assert in a game loop repeats forever. Stop after a few repeats so the
    // report shows the real message instead of spinning.
    if (m == c.last_assert) c.assert_repeats++;
    else { c.last_assert = m; c.assert_repeats = 0; }
    if (c.assert_repeats > 8 && !c.force_run) { c.request_exit(134, "assertion repeats: " + m); return; }
    if (c.assert_nonfatal || m.find("IsValid") != std::string::npos) c.ret(0);
    else c.request_exit(134, "assertion failed: " + m);
  };
  F["b2_assert_nonfatal"] = [](Core& c) { c.ret(0); };
  F["___assert_rtn_LOG"] = [](Core& c) { std::string m = c.mem.cstring(c.arg(1), 120) + " | file " + c.mem.cstring(c.arg(0), 120) + " line " + std::to_string(c.arg(2)); c.out("[game] assert: " + m + "\n"); c.request_exit(134, "assertion failed: " + m); };
  F["___cxa_pure_virtual"] = [](Core& c) { c.request_exit(134, "pure virtual function called"); };
  F["___cxa_guard_acquire"] = [](Core& c) { c.ret(c.mem.read8(c.arg(0)) == 0 ? 1 : 0); };
  F["___cxa_guard_release"] = [](Core& c) { c.mem.write8(c.arg(0), 1); };
  F["___cxa_guard_abort"] = [](Core& c) { (void)c; };
  // libstdc++ std::map / std::set: the guest keeps its own red-black tree in RAM,
  // so this runs the real algorithm on guest nodes (color 0, parent 4, left 8, right 12).
  F["__ZSt29_Rb_tree_insert_and_rebalancebPSt18_Rb_tree_node_baseS0_RS_"] = [](Core& c) {
    auto& m = c.mem;
    const uint32_t insert_left = c.arg(0), x0 = c.arg(1), p = c.arg(2), hdr = c.arg(3);
    auto rd = [&](uint32_t a) { return m.read32(a); };
    auto wr = [&](uint32_t a, uint32_t v) { m.write32(a, v); };
    wr(x0 + 4, p); wr(x0 + 8, 0); wr(x0 + 12, 0);
    if (insert_left) {
      wr(p + 8, x0);
      if (p == hdr) { wr(hdr, x0); wr(hdr + 12, x0); }
      else if (p == rd(hdr + 8)) wr(hdr + 8, x0);
    } else {
      wr(p + 12, x0);
      if (p == rd(hdr + 12)) wr(hdr + 12, x0);
    }
    auto rotate_left = [&](uint32_t x) {
      uint32_t y = rd(x + 12), yl = rd(y + 8), xp = rd(x + 4);
      wr(x + 12, yl); if (yl) wr(yl + 4, x);
      wr(y + 4, xp);
      if (x == rd(hdr)) wr(hdr, y);
      else if (x == rd(xp + 8)) wr(xp + 8, y);
      else wr(xp + 12, y);
      wr(y + 8, x); wr(x + 4, y);
    };
    auto rotate_right = [&](uint32_t x) {
      uint32_t y = rd(x + 8), yr = rd(y + 12), xp = rd(x + 4);
      wr(x + 8, yr); if (yr) wr(yr + 4, x);
      wr(y + 4, xp);
      if (x == rd(hdr)) wr(hdr, y);
      else if (x == rd(xp + 12)) wr(xp + 12, y);
      else wr(xp + 8, y);
      wr(y + 12, x); wr(x + 4, y);
    };
    uint32_t x = x0;
    while (x != rd(hdr) && rd(rd(x + 4)) == 0) {
      const uint32_t xp = rd(x + 4), xpp = rd(xp + 4);
      if (xp == rd(xpp + 8)) {
        const uint32_t y = rd(xpp + 12);
        if (y && rd(y) == 0) { wr(xp, 1); wr(y, 1); wr(xpp, 0); x = xpp; }
        else {
          if (x == rd(xp + 12)) { x = xp; rotate_left(x); }
          wr(rd(x + 4), 1); wr(xpp, 0); rotate_right(xpp);
        }
      } else {
        const uint32_t y = rd(xpp + 8);
        if (y && rd(y) == 0) { wr(xp, 1); wr(y, 1); wr(xpp, 0); x = xpp; }
        else {
          if (x == rd(xp + 8)) { x = xp; rotate_right(x); }
          wr(rd(x + 4), 1); wr(xpp, 0); rotate_left(xpp);
        }
      }
    }
    wr(rd(hdr), 1);
    c.ret(0);
  };
  // std::map iterator steps: the next/previous node in key order (header marks the end).
  F["__ZSt18_Rb_tree_incrementPSt18_Rb_tree_node_base"] = [](Core& c) {
    auto& m = c.mem;
    uint32_t x = c.arg(0);
    if (m.read32(x + 12)) {
      x = m.read32(x + 12);
      while (m.read32(x + 8)) x = m.read32(x + 8);
    } else {
      uint32_t y = m.read32(x + 4);
      while (x == m.read32(y + 12)) { x = y; y = m.read32(y + 4); }
      if (m.read32(x + 12) != y) x = y;
    }
    c.ret(x);
  };
  F["__ZSt18_Rb_tree_decrementPSt18_Rb_tree_node_base"] = [](Core& c) {
    auto& m = c.mem;
    uint32_t x = c.arg(0);
    if (m.read32(x + 8)) {
      uint32_t y = m.read32(x + 8);
      while (m.read32(y + 12)) y = m.read32(y + 12);
      x = y;
    } else {
      uint32_t y = m.read32(x + 4);
      while (x == m.read32(y + 8)) { x = y; y = m.read32(y + 4); }
      x = y;
    }
    c.ret(x);
  };
  F["_getenv"] = [](Core& c) { c.ret(0); };
  F["_setenv"] = [](Core& c) { c.ret(0); };
  F["_abs"] = [](Core& c) { int v = (int)c.arg(0); c.ret((uint32_t)(v < 0 ? -v : v)); };
  // setjmp and longjmp back the Lua error handler and the audio callbacks.
  // The buffer is ours to define: it holds the resume address, the stack
  // pointer and the callee saved registers, in that order.
  F["_setjmp"] = [](Core& c) {
    uint32_t b = c.arg(0);
    c.mem.write32(b + 0, c.cpu.r[14]);
    c.mem.write32(b + 4, c.cpu.r[13]);
    for (int i = 0; i < 8; i++) c.mem.write32(b + 8 + i * 4, c.cpu.r[4 + i]);
    c.ret(0);
  };
  F["__setjmp"] = F["_setjmp"];
  F["_sigsetjmp"] = F["_setjmp"];
  F["_longjmp"] = [](Core& c) {
    uint32_t b = c.arg(0), v = c.arg(1) ? c.arg(1) : 1, pc = c.mem.read32(b + 0);
    c.cpu.r[13] = c.mem.read32(b + 4);
    for (int i = 0; i < 8; i++) c.cpu.r[4 + i] = c.mem.read32(b + 8 + i * 4);
    c.cpu.r[0] = v;
    c.cpu.r[14] = pc;
  };
  F["__longjmp"] = F["_longjmp"];
  F["_siglongjmp"] = F["_longjmp"];
  F["_pthread_join"] = [](Core& c) { c.ret(0); };
  F["_pthread_detach"] = [](Core& c) { c.ret(0); };
  F["_pthread_self"] = [](Core& c) { c.ret(0x1000); };
  // A thread that waits or yields gives the rest of the frame back to us, so
  // its loop advances one step per frame instead of spinning at host speed.
  // A wait does not end the thread's slice: the slice itself is the bound, and
  // ending it on every wait starves a thread that polls. sched_yield does end
  // it: the caller says it has no work to do now.
  auto yield_fn = [](Core& c) { c.ret(0); };
  F["_sched_yield"] = [](Core& c) {
    c.ret(0);
    if (c.thread_running) {
      // Return from the trap first: the next slice resumes at the instruction
      // after the call, not at the trap again.
      c.cpu.return_from_trap();
      c.thread_yield = true;
      c.stop_after_hle = true;
      // It gave the frame back: do not run it a second time in this frame.
      if (c.thread_index < c.threads.size()) c.threads[c.thread_index].yielded_frame = c.frames_run;
    }
  };
  F["_usleep"] = yield_fn;
  F["_sleep"] = yield_fn;
  F["_nanosleep"] = yield_fn;
  F["_glFinish"] = yield_fn;
  F["_NSSetUncaughtExceptionHandler"] = [](Core& c) { c.ret(0); };
  F["_NSGetUncaughtExceptionHandler"] = [](Core& c) { c.ret(0); };
  F["___error"] = [](Core& c) { if (!c.ui_error_cell) c.ui_error_cell = c.guest_alloc(4); c.ret(c.ui_error_cell); };
  F["_strerror"] = [](Core& c) { if (!c.strerror_text) c.strerror_text = c.alloc_cstr("error"); c.ret(c.strerror_text); };
  F["_sysconf"] = [](Core& c) { uint32_t n = c.arg(0); c.ret(n == 29 ? 4096 : (n == 57 || n == 58) ? 1 : 0xFFFFFFFFu); };
  F["_sysctlbyname"] = [](Core& c) {
    std::string name = c.mem.cstring(c.arg(0)); uint32_t oldp = c.arg(1), lenp = c.arg(2);
    std::string val;
    if (name == "hw.machine") val = c.device_model; else if (name == "hw.model") val = "N82AP"; else if (name == "kern.osversion") val = "7E18";
    else if (name == "hw.ncpu" || name == "hw.activecpu") { if (oldp) c.mem.write32(oldp, 1); if (lenp) c.mem.write32(lenp, 4); c.ret(0); return; }
    else if (name == "hw.physmem" || name == "hw.memsize") { if (oldp) c.mem.write32(oldp, 128u << 20); if (lenp) c.mem.write32(lenp, 4); c.ret(0); return; }
    else { c.ret(0xFFFFFFFFu); return; }
    if (oldp) c.mem.write_bytes(oldp, val.c_str(), val.size() + 1);
    if (lenp) c.mem.write32(lenp, (uint32_t)val.size() + 1);
    c.ret(0); };
  // The random state belongs to the Core: a second run starts from 1 again.
  F["_srand"] = [](Core& c) { c.rand_state = c.arg(0); }; F["_srandom"] = F["_srand"];
  F["_rand"] = [](Core& c) { c.rand_state = c.rand_state * 1103515245u + 12345u; c.ret((c.rand_state >> 8) & 0x7FFFFFFF); }; F["_random"] = F["_rand"];
  // arc4random uses the same seeded state, so a run repeats. Games make level
  // decoration (stars, particles) from it right after a level starts.
  F["_arc4random"] = [](Core& c) {
    c.rand_state = c.rand_state * 1103515245u + 12345u;
    c.ret(((c.rand_state >> 8) & 0xFFFFFF) | ((c.rand_state & 0xFF) << 24));
  };
  F["_arc4random_uniform"] = [](Core& c) {
    uint32_t n = c.arg(0);
    if (!n) { c.ret(0); return; }
    c.rand_state = c.rand_state * 1103515245u + 12345u;
    c.ret(((c.rand_state >> 8) & 0x7FFFFFFF) % n);
  };

  // ---------------------------------------------------------------- OpenAL
  // There is no sound device behind this: the audio engine mixes the streams
  // itself. These calls only hand out ids so the game's sound thread can run.
  // The id counter and the buffer bookkeeping are per Core (Core::al_id_next,
  // Core::al_queued, Core::al_playing).
  F["_alcOpenDevice"] = [](Core& c) { c.ret(0xA1); };
  F["_alcCreateContext"] = [](Core& c) { c.ret(0xA2); };
  F["_alcMakeContextCurrent"] = [](Core& c) { c.ret(1); };
  F["_alcProcessContext"] = [](Core& c) { c.ret(0); };
  F["_alcSuspendContext"] = [](Core& c) { c.ret(0); };
  F["_alcDestroyContext"] = [](Core& c) { c.ret(1); };
  F["_alcCloseDevice"] = [](Core& c) { c.ret(1); };
  F["_alGenSources"] = [](Core& c) {
    uint32_t n = c.arg(0), p = c.arg(1);
    for (uint32_t i = 0; i < n && p; i++) c.mem.write32(p + i * 4, c.al_id_next++);
    c.ret(0);
  };
  F["_alGenBuffers"] = F["_alGenSources"];
  for (const char* n : { "_alDeleteSources", "_alDeleteBuffers", "_alSourcei", "_alSourcef", "_alSource3f",
                         "_alSourcePause", "_alBufferData",
                         "_alListenerf", "_alListener3f", "_alListenerfv", "_alDistanceModel", "_alDopplerFactor" })
    F[n] = [](Core& c) { c.ret(0); };
  // A game that streams its music checks how many buffers were played, unqueues
  // them, fills them again and requeues them. Report every queued buffer as
  // played, or that thread waits for ever and the music never starts.
  F["_alSourceQueueBuffers"] = [](Core& c) { c.al_queued[c.arg(0)] += c.arg(1); c.ret(0); };
  F["_alSourceUnqueueBuffers"] = [](Core& c) {
    uint32_t src = c.arg(0), n = c.arg(1), p = c.arg(2), have = c.al_queued[src];
    if (n > have) n = have;
    for (uint32_t i = 0; i < n; i++) if (p) c.mem.write32(p + i * 4, 0x2000u + i);
    c.al_queued[src] = have - n;
    c.ret(0);
  };
  F["_alSourcePlay"] = [](Core& c) { c.al_playing.insert(c.arg(0)); c.ret(0); };
  F["_alSourceStop"] = [](Core& c) { c.al_playing.erase(c.arg(0)); c.ret(0); };
  F["_alGetSourcei"] = [](Core& c) {
    uint32_t src = c.arg(0), what = c.arg(1), p = c.arg(2), v = 0;
    if (what == 0x1016) v = c.al_queued[src];                         // AL_BUFFERS_PROCESSED
    else if (what == 0x1015) v = c.al_queued[src];                    // AL_BUFFERS_QUEUED
    // AL_SOURCE_STATE reports AL_STOPPED, so a game that waits for a sound to
    // end goes on at once: there is no mixer here to end it.
    else if (what == 0x1010) v = 0x1014u;
    if (p) c.mem.write32(p, v);
    c.ret(0);
  };
  F["_alGetSourcef"] = [](Core& c) { if (c.arg(2)) c.mem.write32(c.arg(2), 0); c.ret(0); };

  // ---------------------------------------------------------------- time
  F["_time"] = [](Core& c) { uint32_t t = 1230768000u + (uint32_t)c.emu_time; if (c.arg(0)) c.mem.write32(c.arg(0), t); c.ret(t); };
  F["_gettimeofday"] = [](Core& c) {
    uint32_t p = c.arg(0);
    if (getenv("ASTRAL_TIMEDBG")) {
      static int n = 0;
      if (++n <= 25) fprintf(stderr, "TIME gettimeofday emu=%.4f frame=%u\n", c.emu_time, c.frames_run);
    }
    if (p) {
      c.mem.write32(p, 1230768000u + (uint32_t)c.emu_time);
      c.mem.write32(p + 4, (uint32_t)((c.emu_time - (double)(uint32_t)c.emu_time) * 1e6));
    }
    c.ret(0); };
  F["_clock"] = [](Core& c) { c.ret((uint32_t)(c.emu_time * 1000000.0)); };
  // A CF time is a double in r0:r1. It only takes part in differences, so the
  // emulated second counter is enough.
  F["_CFAbsoluteTimeGetCurrent"] = [](Core& c) { ret_double(c, c.emu_time); };
  for (const char* n : {"_usleep", "_sleep", "_nanosleep"}) F[n] = [](Core& c) { c.ret(0); };

  // ---------------------------------------------------------------- pthread (single threaded for now)
  for (const char* n : {"_pthread_mutex_init", "_pthread_mutex_lock", "_pthread_mutex_unlock", "_pthread_mutex_destroy", "_pthread_mutex_trylock",
                        "_pthread_cond_init", "_pthread_cond_destroy", "_pthread_cond_signal", "_pthread_cond_broadcast"})
    F[n] = [](Core& c) { c.ret(0); };
  F["_pthread_self"] = [](Core& c) { c.ret(0x1000); };
  F["_pthread_key_create"] = [](Core& c) { c.mem.write32(c.arg(0), c.pthread_key_next++); c.ret(0); };
  F["_pthread_getspecific"] = [](Core& c) { auto it = c.pthread_tls.find(c.arg(0)); c.ret(it == c.pthread_tls.end() ? 0 : it->second); };
  F["_pthread_setspecific"] = [](Core& c) { c.pthread_tls[c.arg(0)] = c.arg(1); c.ret(0); };
  F["_pthread_once"] = [](Core& c) {
    uint32_t ctl = c.arg(0), fn = c.arg(1);
    if (c.mem.read32(ctl) != 0x30B1BCC5u) { c.mem.write32(ctl, 0x30B1BCC5u); c.call_guest(fn, {}); }
    c.ret(0); };

  // ---------------------------------------------------------------- math (soft-float ABI: floats in r0, doubles in r0:r1)
#define MATH_F1(name, expr) F["_" name "f"] = [](Core& c) { float x = bits_to_float(c.arg(0)); ret_float(c, (float)(expr)); }; \
  F["_" name] = [](Core& c) { double x = bits_to_double(c.arg(0), c.arg(1)); ret_double(c, (expr)); };
  MATH_F1("sin", std::sin(x)) MATH_F1("cos", std::cos(x)) MATH_F1("tan", std::tan(x)) MATH_F1("sqrt", std::sqrt(x)) MATH_F1("floor", std::floor(x))
  MATH_F1("ceil", std::ceil(x)) MATH_F1("fabs", std::fabs(x)) MATH_F1("exp", std::exp(x)) MATH_F1("log", std::log(x)) MATH_F1("atan", std::atan(x))
  MATH_F1("asin", std::asin(x)) MATH_F1("acos", std::acos(x)) MATH_F1("log10", std::log10(x))
  MATH_F1("round", std::round(x)) MATH_F1("rint", std::rint(x)) MATH_F1("trunc", std::trunc(x))
  F["_powf"] = [](Core& c) { ret_float(c, std::pow(bits_to_float(c.arg(0)), bits_to_float(c.arg(1)))); };
  F["_exp2f"] = [](Core& c) { ret_float(c, std::exp2(bits_to_float(c.arg(0)))); };
  F["_exp2"] = [](Core& c) { ret_double(c, std::exp2(bits_to_double(c.arg(0), c.arg(1)))); };
  F["_pow"] = [](Core& c) { ret_double(c, std::pow(bits_to_double(c.arg(0), c.arg(1)), bits_to_double(c.arg(2), c.arg(3)))); };
  F["_atan2f"] = [](Core& c) { ret_float(c, std::atan2(bits_to_float(c.arg(0)), bits_to_float(c.arg(1)))); };
  F["_atan2"] = [](Core& c) { ret_double(c, std::atan2(bits_to_double(c.arg(0), c.arg(1)), bits_to_double(c.arg(2), c.arg(3)))); };
  F["_fmodf"] = [](Core& c) { ret_float(c, std::fmod(bits_to_float(c.arg(0)), bits_to_float(c.arg(1)))); };
  F["_fmod"] = [](Core& c) { ret_double(c, std::fmod(bits_to_double(c.arg(0), c.arg(1)), bits_to_double(c.arg(2), c.arg(3)))); };

  // ---- string scans. A JSON parser walks its text with these.
  F["_strcspn"] = [](Core& c) {
    std::string s = c.mem.cstring(c.arg(0), 1 << 20), r = c.mem.cstring(c.arg(1), 1 << 10);
    c.ret((uint32_t)strcspn(s.c_str(), r.c_str()));
  };
  F["_strspn"] = [](Core& c) {
    std::string s = c.mem.cstring(c.arg(0), 1 << 20), r = c.mem.cstring(c.arg(1), 1 << 10);
    c.ret((uint32_t)strspn(s.c_str(), r.c_str()));
  };

  // ---- SystemConfiguration reachability. This device has no network, and a
  // refusal to answer leaves a game's startup check half done.
  F["_SCNetworkReachabilityCreateWithName"] = [](Core& c) { c.ret(c.guest_alloc(16)); };
  F["_SCNetworkReachabilityCreateWithAddress"] = F["_SCNetworkReachabilityCreateWithName"];
  for (const char* n : {"_SCNetworkReachabilitySetCallback", "_SCNetworkReachabilityScheduleWithRunLoop",
                        "_SCNetworkReachabilityUnscheduleFromRunLoop", "_SCNetworkReachabilitySetDispatchQueue"})
    F[n] = [](Core& c) { c.ret(1); };
  F["_SCNetworkReachabilityGetFlags"] = [](Core& c) { if (c.arg(1)) c.mem.write32(c.arg(1), 0); c.ret(1); };

  // ---- zlib. Theme files are zips that the SDK expands itself, so the guest
  // gets the host zlib. z_stream has 32-bit pointers in the guest and 64-bit
  // ones here, so input and output go through copies.
  struct ZS { z_stream z; };
  static std::map<uint32_t, ZS*> zstreams;
  F["_zlibVersion"] = [](Core& c) { c.ret(c.alloc_cstr(ZLIB_VERSION)); };
  F["_zlibCompileFlags"] = [](Core& c) { c.ret(0); };
  F["_crc32"] = [](Core& c) {
    uint32_t crc = c.arg(0), p = c.arg(1), n = c.arg(2);
    std::vector<uint8_t> b(n);
    if (n) c.mem.read_bytes(p, b.data(), n);
    c.ret((uint32_t)crc32((uLong)crc, b.data(), (uInt)n));
  };
  F["_inflateInit2_"] = [](Core& c) {
    uint32_t g = c.arg(0);
    auto old = zstreams.find(g);
    if (old != zstreams.end()) { inflateEnd(&old->second->z); delete old->second; }
    ZS* s = new ZS();
    memset(&s->z, 0, sizeof s->z);
    int r = inflateInit2_(&s->z, (int)c.arg(1), ZLIB_VERSION, (int)sizeof(z_stream));
    zstreams[g] = s;
    c.ret((uint32_t)r);
  };
  F["_inflateInit_"] = [](Core& c) {
    uint32_t g = c.arg(0);
    auto old = zstreams.find(g);
    if (old != zstreams.end()) { inflateEnd(&old->second->z); delete old->second; }
    ZS* s = new ZS();
    memset(&s->z, 0, sizeof s->z);
    int r = inflateInit_(&s->z, ZLIB_VERSION, (int)sizeof(z_stream));
    zstreams[g] = s;
    c.ret((uint32_t)r);
  };
  F["_inflate"] = [](Core& c) {
    uint32_t g = c.arg(0);
    auto it = zstreams.find(g);
    if (it == zstreams.end()) { c.ret((uint32_t)Z_STREAM_ERROR); return; }
    z_stream& z = it->second->z;
    uint32_t in_p = c.mem.read32(g + 0), in_n = c.mem.read32(g + 4);
    uint32_t out_p = c.mem.read32(g + 12), out_n = c.mem.read32(g + 16);
    std::vector<uint8_t> in(in_n), out(out_n);
    if (in_n) c.mem.read_bytes(in_p, in.data(), in_n);
    z.next_in = in.data(); z.avail_in = in_n;
    z.next_out = out.data(); z.avail_out = out_n;
    int r = inflate(&z, (int)c.arg(1));
    uint32_t used = in_n - z.avail_in, made = out_n - z.avail_out;
    if (made) c.mem.write_bytes(out_p, out.data(), made);
    c.mem.write32(g + 0, in_p + used);
    c.mem.write32(g + 4, z.avail_in);
    c.mem.write32(g + 8, (uint32_t)z.total_in);
    c.mem.write32(g + 12, out_p + made);
    c.mem.write32(g + 16, z.avail_out);
    c.mem.write32(g + 20, (uint32_t)z.total_out);
    c.mem.write32(g + 24, z.msg ? c.alloc_cstr(z.msg) : 0);
    c.mem.write32(g + 44, (uint32_t)z.data_type);
    c.mem.write32(g + 48, (uint32_t)z.adler);
    c.ret((uint32_t)r);
  };
  F["_inflateReset"] = [](Core& c) {
    auto it = zstreams.find(c.arg(0));
    c.ret(it == zstreams.end() ? (uint32_t)Z_STREAM_ERROR : (uint32_t)inflateReset(&it->second->z));
  };
  F["_inflateEnd"] = [](Core& c) {
    auto it = zstreams.find(c.arg(0));
    if (it == zstreams.end()) { c.ret((uint32_t)Z_STREAM_ERROR); return; }
    c.ret((uint32_t)inflateEnd(&it->second->z));
    delete it->second;
    zstreams.erase(it);
  };

  // ---- ARM VFP soft-float helpers (AAPCS: floats/doubles travel in core registers)
  F["___addsf3vfp"] = [](Core& c) { ret_float(c, bits_to_float(c.arg(0)) + bits_to_float(c.arg(1))); };
  F["___subsf3vfp"] = [](Core& c) { ret_float(c, bits_to_float(c.arg(0)) - bits_to_float(c.arg(1))); };
  F["___mulsf3vfp"] = [](Core& c) { ret_float(c, bits_to_float(c.arg(0)) * bits_to_float(c.arg(1))); };
  F["___divsf3vfp"] = [](Core& c) { ret_float(c, bits_to_float(c.arg(0)) / bits_to_float(c.arg(1))); };
  F["___negsf2vfp"] = [](Core& c) { ret_float(c, -bits_to_float(c.arg(0))); };
  F["___adddf3vfp"] = [](Core& c) { ret_double(c, bits_to_double(c.arg(0), c.arg(1)) + bits_to_double(c.arg(2), c.arg(3))); };
  F["___subdf3vfp"] = [](Core& c) { ret_double(c, bits_to_double(c.arg(0), c.arg(1)) - bits_to_double(c.arg(2), c.arg(3))); };
  F["___muldf3vfp"] = [](Core& c) { ret_double(c, bits_to_double(c.arg(0), c.arg(1)) * bits_to_double(c.arg(2), c.arg(3))); };
  F["___divdf3vfp"] = [](Core& c) { ret_double(c, bits_to_double(c.arg(0), c.arg(1)) / bits_to_double(c.arg(2), c.arg(3))); };
  F["___negdf2vfp"] = [](Core& c) { ret_double(c, -bits_to_double(c.arg(0), c.arg(1))); };
  F["___extendsfdf2vfp"] = [](Core& c) { ret_double(c, (double)bits_to_float(c.arg(0))); };
  F["___truncdfsf2vfp"] = [](Core& c) { ret_float(c, (float)bits_to_double(c.arg(0), c.arg(1))); };
  F["___fixsfsi"] = [](Core& c) { c.ret((uint32_t)(int32_t)bits_to_float(c.arg(0))); };
  // The VFP variants of the int/float conversions: a float travels in a core
  // register as its bits, the same as the plain helpers above.
  F["___fixsfsivfp"] = F["___fixsfsi"];
  F["___fixunssfsivfp"] = [](Core& c) { c.ret((uint32_t)bits_to_float(c.arg(0))); };
  F["___floatsisfvfp"] = [](Core& c) { ret_float(c, (float)(int32_t)c.arg(0)); };
  F["___floatunsisfvfp"] = [](Core& c) { ret_float(c, (float)c.arg(0)); };
  F["___fixdfsi"] = [](Core& c) { c.ret((uint32_t)(int32_t)bits_to_double(c.arg(0), c.arg(1))); };
  // A double travels in two core registers, so the VFP forms read (r0, r1).
  F["___fixdfsivfp"] = F["___fixdfsi"];
  F["___fixunsdfsi"] = [](Core& c) { c.ret((uint32_t)bits_to_double(c.arg(0), c.arg(1))); };
  F["___fixunsdfdivfp"] = F["___fixunsdfsi"];
  F["___floatsidfvfp"] = [](Core& c) { ret_double(c, (double)(int32_t)c.arg(0)); };
  F["___floatunsidfvfp"] = [](Core& c) { ret_double(c, (double)c.arg(0)); };
  F["___floatsisf"] = [](Core& c) { ret_float(c, (float)(int32_t)c.arg(0)); };
  F["___floatsidf"] = [](Core& c) { ret_double(c, (double)(int32_t)c.arg(0)); };
  // These helpers return a boolean (1 = true, 0 = false); the compiler tests the
  // result with `cmp r0, #0` + beq/bne, not with the -1/0/1 ordering result.
  F["___gtsf2vfp"] = [](Core& c) { c.ret(bits_to_float(c.arg(0)) > bits_to_float(c.arg(1)) ? 1 : 0); };
  F["___gesf2vfp"] = [](Core& c) { c.ret(bits_to_float(c.arg(0)) >= bits_to_float(c.arg(1)) ? 1 : 0); };
  F["___ltsf2vfp"] = [](Core& c) { c.ret(bits_to_float(c.arg(0)) < bits_to_float(c.arg(1)) ? 1 : 0); };
  F["___lesf2vfp"] = [](Core& c) { c.ret(bits_to_float(c.arg(0)) <= bits_to_float(c.arg(1)) ? 1 : 0); };
  F["___eqsf2vfp"] = [](Core& c) { c.ret(bits_to_float(c.arg(0)) == bits_to_float(c.arg(1)) ? 1 : 0); };
  F["___nesf2vfp"] = [](Core& c) { c.ret(bits_to_float(c.arg(0)) != bits_to_float(c.arg(1)) ? 1 : 0); };
  F["___unordsf2vfp"] = [](Core& c) {
    float a = bits_to_float(c.arg(0)), b = bits_to_float(c.arg(1));
    c.ret((a != a || b != b) ? 1 : 0);
  };
  F["___gtdf2vfp"] = [](Core& c) { c.ret(bits_to_double(c.arg(0), c.arg(1)) > bits_to_double(c.arg(2), c.arg(3)) ? 1 : 0); };
  F["___gedf2vfp"] = [](Core& c) { c.ret(bits_to_double(c.arg(0), c.arg(1)) >= bits_to_double(c.arg(2), c.arg(3)) ? 1 : 0); };
  F["___ltdf2vfp"] = [](Core& c) { c.ret(bits_to_double(c.arg(0), c.arg(1)) < bits_to_double(c.arg(2), c.arg(3)) ? 1 : 0); };
  F["___ledf2vfp"] = [](Core& c) { c.ret(bits_to_double(c.arg(0), c.arg(1)) <= bits_to_double(c.arg(2), c.arg(3)) ? 1 : 0); };
  F["___eqdf2vfp"] = [](Core& c) { c.ret(bits_to_double(c.arg(0), c.arg(1)) == bits_to_double(c.arg(2), c.arg(3)) ? 1 : 0); };
  F["___nedf2vfp"] = [](Core& c) { c.ret(bits_to_double(c.arg(0), c.arg(1)) != bits_to_double(c.arg(2), c.arg(3)) ? 1 : 0); };
  F["___unorddf2vfp"] = [](Core& c) {
    double a = bits_to_double(c.arg(0), c.arg(1)), b = bits_to_double(c.arg(2), c.arg(3));
    c.ret((a != a || b != b) ? 1 : 0);
  };
  (void)rd;
}

}  // namespace astral
