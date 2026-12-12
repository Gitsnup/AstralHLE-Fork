// AstralHLE core: HLE for pthreads, the C++ runtime, stdio, NSException and NSLog.
#include "core.h"
#include <unistd.h>
#include <sys/stat.h>
#include "objc_internal.h"
#include "gles.h"
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <map>
#include <string>
#include <vector>

namespace astral {

// ---- C++ exceptions, the setjmp/longjmp scheme that old Apple builds use
// GCC keeps a chain of SjLj_Function_Context records on the guest stack:
//   prev+0, call_site+4, data[4]+8, personality+24, lsda+28, jbuf+32
// libgcc would walk this chain and longjmp into the frame that catches. This
// core does the same: it looks in the frame's exception table for a handler,
// writes the landing pad number and the exception into the record, and
// resumes the frame at the address it saved when it entered the try block.
static uint32_t sjlj_head = 0;    // innermost registered guest context

// The last exception the guest threw. A run that ends in std::terminate is
// then reported with the type and the place, not as a write to address 0.
static std::string g_throw_type;
static std::string g_throw_from;

static uint32_t eh_uleb(Core& c, uint32_t& p) {
  uint32_t r = 0; int sh = 0;
  for (;;) {
    uint8_t b = c.mem.read8(p++);
    r |= (uint32_t)(b & 0x7f) << sh;
    if (!(b & 0x80)) return r;
    sh += 7;
  }
}
static int32_t eh_sleb(Core& c, uint32_t& p) {
  int32_t r = 0; int sh = 0; uint8_t b;
  do { b = c.mem.read8(p++); r |= (int32_t)(b & 0x7f) << sh; sh += 7; } while (b & 0x80);
  return r;
}
// One DW_EH_PE encoded value; FIELD is the address it is stored at.
static uint32_t eh_value(Core& c, uint8_t enc, uint32_t& p, uint32_t field) {
  uint32_t v = 0;
  switch (enc & 0x0f) {
    case 0x00: v = c.mem.read32(p); p += 4; break;
    case 0x01: v = eh_uleb(c, p); break;
    case 0x02: v = c.mem.read16(p); p += 2; break;
    case 0x03: v = c.mem.read32(p); p += 4; break;
    case 0x09: v = (uint32_t)eh_sleb(c, p); break;
    case 0x0a: v = (uint32_t)(int32_t)(int16_t)c.mem.read16(p); p += 2; break;
    case 0x0b: v = c.mem.read32(p); p += 4; break;
    default: return 0;
  }
  if (enc & 0x80) v = v ? c.mem.read32(v) : 0;
  if ((enc & 0x70) == 0x10) v += field;      // pcrel
  return v;
}
// Landing pad number for call site SITE in the frame that owns LSDA, or 0 when
// the frame has no handler for TYPE (a null TYPE matches catch (...)).
// The call-site table holds one entry of four numbers per call site: start,
// length, landing pad and action. The setjmp record keeps the call-site number
// in its own field, so SITE counts entries, not fields.
static uint32_t eh_landing_pad(Core& c, uint32_t lsda, uint32_t site, uint32_t type, uint32_t& selector) {
  uint32_t p = lsda;
  uint8_t lp_enc = c.mem.read8(p++);
  if (lp_enc != 0xff) eh_value(c, lp_enc, p, lsda);
  uint8_t tt_enc = c.mem.read8(p++);
  uint32_t tt_base = 0;
  if (tt_enc != 0xff) { uint32_t off = eh_uleb(c, p); tt_base = p + off; }
  c.mem.read8(p++);                                            // call-site format
  uint32_t cs_end = p + eh_uleb(c, p);
  if (p + 4 > cs_end || !site) return 0;
  for (uint32_t i = 1; i < site; i++) {
    for (int k = 0; k < 4; k++) eh_uleb(c, p);
    if (p >= cs_end) return 0;
  }
  uint32_t start_pc = eh_uleb(c, p);                           // first instruction
  uint32_t span = eh_uleb(c, p);                               // length
  uint32_t pad = eh_uleb(c, p);
  uint32_t action = eh_uleb(c, p);
  if (getenv("ASTRAL_EHDBG")) fprintf(stderr, "  LSDA %08x site %u start %u len %u pad %u action %u\n", lsda, site, start_pc, span, pad, action);
  // A site with no action only runs cleanups. Its landing pad is not a catch,
  // so the search goes on in the next frame instead of ending the run.
  if (!pad || !action) return 0;
  uint32_t ap = cs_end + action - 1;
  for (int guard = 0; guard < 16; guard++) {
    int32_t filter = eh_sleb(c, ap);
    uint32_t index = (uint32_t)filter >> 1;
    bool match = index == 0;                                   // catch (...)
    if (!match && tt_base) {
      uint32_t slot = tt_base + (index - 1) * 4, q = slot;
      uint32_t ti = eh_value(c, tt_enc & 0x0f, q, slot);
      if (!type || ti == type) match = true;
      else if (ti && type) {
        // The same class thrown from another file has a different typeinfo
        // pointer but the same name, so compare names too.
        std::string a = c.mem.cstring(c.mem.read32(ti + 4), 200);
        std::string b = c.mem.cstring(c.mem.read32(type + 4), 200);
        match = !a.empty() && a == b;
      }
    }
    if (getenv("ASTRAL_EHDBG")) fprintf(stderr, "    filter %d index %u match %d\n", filter, index, (int)match);
    if (match) { selector = index; return pad; }
    if (!(filter & 1)) break;
  }
  return 0;
}
// Returns to the frame that owns FC, the way longjmp (fc->jbuf, 1) does.
// The compiler writes the buffer itself, right before it registers the
// context: {frame pointer, receiver address, stack pointer}. The receiver
// reads the pad number and the exception back out of the record on the stack,
// so those three values are all this needs.
static bool eh_resume(Core& c, uint32_t fc) {
  uint32_t jb = fc + 32;
  uint32_t fp = c.mem.read32(jb);
  uint32_t recv = c.mem.read32(jb + 4);
  uint32_t sp = c.mem.read32(jb + 8);
  if (recv < 0x2c78 || recv > 0x160000 || sp < 0x1000 || sp >= 0xfffff000u) return false;
  c.cpu.r[13] = sp;
  c.cpu.r[7] = fp;
  c.cpu.r[11] = fp;
  c.cpu.r[0] = 1;                        // __builtin_longjmp value
  c.cpu.r[14] = recv;                    // the frame's landing pad code
  if (getenv("ASTRAL_EHDBG")) fprintf(stderr, "RES fc=%08x fp=%08x recv=%08x sp=%08x\n", fc, fp, recv, sp);
  return true;
}
// Handles the guest holds for files it opened (see _fopen below).
static std::map<uint32_t, FILE*> g_files;

// ---- libstdc++ std::string in guest memory (the copy-on-write ABI of GCC 4)
// The object is one pointer to the characters. In front of them sits a header:
// length at -12, capacity at -8, reference count at -4, data at +0. The game
// reads the characters and the length directly (c_str and size are inline), so
// that header must always be right.
static const int kCowHeader = 12;
static std::string sstr_get(Core& c, uint32_t obj) {
  uint32_t p = c.mem.read32(obj);
  if (!p) return std::string();
  uint32_t n = c.mem.read32(p - kCowHeader);
  if (!n || n > (1u << 20)) return std::string();
  std::string s;
  s.resize(n);
  c.mem.read_bytes(p, &s[0], n);
  return s;
}
static uint32_t sstr_new(Core& c, const std::string& s) {
  uint32_t n = (uint32_t)s.size();
  uint32_t rep = c.guest_alloc(n + kCowHeader + 1);
  c.mem.write32(rep, n);            // length
  c.mem.write32(rep + 4, n);        // capacity
  c.mem.write32(rep + 8, 1);        // one owner
  c.mem.write_bytes(rep + kCowHeader, s.c_str(), n + 1);
  return rep + kCowHeader;          // the object holds this address
}
// The empty string of libstdc++ has a header that is never freed.
static uint32_t sstr_empty(Core& c) {
  static uint32_t cached = 0;
  if (cached && c.mem.mapped(cached)) return cached;
  cached = sstr_new(c, std::string()) - kCowHeader;
  c.mem.write32(cached + 8, 0xFFFFFFFFu);   // never freed
  return cached + kCowHeader;
}
static void sstr_free(Core& c, uint32_t obj) {
  uint32_t p = c.mem.read32(obj);
  if (!p) return;
  int32_t rc = (int32_t)c.mem.read32(p - 4);
  if (rc < 0) return;                       // the static empty string
  if (rc <= 1) c.guest_free(p - kCowHeader);
  else c.mem.write32(p - 4, (uint32_t)(rc - 1));
}
static void sstr_set(Core& c, uint32_t obj, const std::string& s) {
  sstr_free(c, obj);
  c.mem.write32(obj, sstr_new(c, s));
}
static void sstr_destroy(Core& c, uint32_t obj) {
  sstr_free(c, obj);
  c.mem.write32(obj, sstr_empty(c));
}

// The key manager of libSystem keeps one pointer per key for the whole process.
// A library (the C++ runtime, malloc zones) stores its own state there.
static std::map<int, uint32_t> g_keymgr;

void install_objc_hle_runtime(Fwd& F) {
  // ---- pthread / mach threads: single-threaded for now
  // Run the start routine as a guest thread on our frame loop.
  F["_pthread_create"] = [](Core& c) {
    uint32_t out = c.arg(0), fn = c.arg(2), arg = c.arg(3);
    if (out) c.mem.write32(out, 0x1000 + (uint32_t)c.threads.size());
    c.start_guest_function(fn, arg);
    c.ret(0);
  };
  F["_pthread_self"] = [](Core& c) { c.ret(0x1000); };
  F["_pthread_mach_thread_np"] = [](Core& c) { c.ret(0x1000); };
  F["_pthread_cancel"] = [](Core& c) { c.ret(0); };
  F["_pthread_join"] = [](Core& c) { c.ret(0); };
  F["_pthread_getschedparam"] = [](Core& c) {
    if (c.arg(1)) c.mem.write32(c.arg(1), 0);      // policy
    if (c.arg(2)) { c.mem.write32(c.arg(2), 31); c.mem.write32(c.arg(2) + 4, 0); }
    c.ret(0);
  };
  F["_pthread_setschedparam"] = [](Core& c) { c.ret(0); };
  F["_pthread_detach"] = [](Core& c) { c.ret(0); };
  // Ending a thread must not end the program: just close that thread's slice.
  F["_pthread_exit"] = [](Core& c) {
    if (c.thread_running) { c.thread_end = true; c.stop_after_hle = true; return; }
    c.request_exit(0, "pthread_exit");
  };
  F["_thread_info"] = [](Core& c) { c.ret(-1); };
  F["_thread_policy_set"] = [](Core& c) { c.ret(0); };

  // ---- C++ runtime support
  F["__Znwm"] = [](Core& c) { c.ret(c.guest_alloc(c.arg(0) ? c.arg(0) : 1)); };
  F["__Znam"] = F["__Znwm"];
  F["__ZnwmRKSt9nothrow_t"] = F["__Znwm"];
  F["__ZnamRKSt9nothrow_t"] = F["__Znwm"];
  // ---- per-process globals (the key manager) and dlopen
  F["__keymgr_set_and_unlock_processwide_ptr"] = [](Core& c) { g_keymgr[(int)c.arg(0)] = c.arg(1); c.ret(0); };
  F["__keymgr_get_and_lock_processwide_ptr"] = [](Core& c) {
    auto it = g_keymgr.find((int)c.arg(0));
    c.ret(it == g_keymgr.end() ? 0 : it->second);
  };
  F["__keymgr_get_and_lock_processwide_ptr_2"] = F["__keymgr_get_and_lock_processwide_ptr"];
  F["__keymgr_set_lock"] = [](Core& c) { c.ret(0); };
  F["__keymgr_unlock"] = [](Core& c) { c.ret(0); };
  // A game opens a system library to look for a symbol. Nothing new can be
  // loaded here, so the open succeeds and a lookup of an unknown name is nil.
  F["_dlopen"] = [](Core& c) { c.ret((c.arg(1) & 1) ? 0u : 0x0D10AD00u); };
  F["_dlclose"] = [](Core& c) { c.ret(0); };
  // No library is loaded, so no symbol is found.
  F["_dlsym"] = [](Core& c) { c.ret(0); };
  F["_dlerror"] = [](Core& c) { c.ret(0); };

  // ---- std::string (libstdc++)
  // std::ios_base::Init only wires up the standard streams; there are none here.
  F["__ZNSt8ios_base4InitC1Ev"] = [](Core& c) { c.ret(0); };
  F["__ZNSt8ios_base4InitD1Ev"] = [](Core& c) { c.ret(0); };
  F["__ZNSsC1Ev"] = [](Core& c) { sstr_destroy(c, c.arg(0)); c.ret(c.arg(0)); };
  F["__ZNSsC2Ev"] = F["__ZNSsC1Ev"];
  F["__ZNSsC1EPKcRKSaIcE"] = [](Core& c) {
    sstr_set(c, c.arg(0), c.arg(1) ? c.mem.cstring(c.arg(1), 1 << 16) : std::string());
    c.ret(c.arg(0));
  };
  F["__ZNSsC2EPKcRKSaIcE"] = F["__ZNSsC1EPKcRKSaIcE"];
  F["__ZNSsC1ERKSs"] = [](Core& c) { sstr_set(c, c.arg(0), sstr_get(c, c.arg(1))); c.ret(c.arg(0)); };
  F["__ZNSsC2ERKSs"] = F["__ZNSsC1ERKSs"];
  F["__ZNSsD1Ev"] = [](Core& c) { sstr_destroy(c, c.arg(0)); };
  F["__ZNSsD2Ev"] = F["__ZNSsD1Ev"];
  F["__ZNSs6assignEPKc"] = [](Core& c) { sstr_set(c, c.arg(0), c.arg(1) ? c.mem.cstring(c.arg(1), 1 << 16) : std::string()); c.ret(c.arg(0)); };
  F["__ZNSs6assignEPKcm"] = [](Core& c) {
    std::string s; s.resize(c.arg(2));
    if (c.arg(2)) c.mem.read_bytes(c.arg(1), &s[0], c.arg(2));
    sstr_set(c, c.arg(0), s);
    c.ret(c.arg(0));
  };
  F["__ZNSs6assignERKSs"] = [](Core& c) { sstr_set(c, c.arg(0), sstr_get(c, c.arg(1))); c.ret(c.arg(0)); };
  F["__ZNSs6appendEPKc"] = [](Core& c) {
    std::string s = sstr_get(c, c.arg(0));
    if (c.arg(1)) s += c.mem.cstring(c.arg(1), 1 << 16);
    sstr_set(c, c.arg(0), s);
    c.ret(c.arg(0));
  };
  F["__ZNSs6appendEPKcm"] = [](Core& c) {
    std::string s = sstr_get(c, c.arg(0));
    std::string t; t.resize(c.arg(2));
    if (c.arg(2)) c.mem.read_bytes(c.arg(1), &t[0], c.arg(2));
    sstr_set(c, c.arg(0), s + t);
    c.ret(c.arg(0));
  };
  F["__ZNSs6appendERKSs"] = [](Core& c) {
    sstr_set(c, c.arg(0), sstr_get(c, c.arg(0)) + sstr_get(c, c.arg(1)));
    c.ret(c.arg(0));
  };
  F["__ZNSspLEPKc"] = F["__ZNSs6appendEPKc"];
  F["__ZNSspLERKSs"] = F["__ZNSs6appendERKSs"];
  F["__ZNSs5clearEv"] = [](Core& c) { sstr_set(c, c.arg(0), std::string()); c.ret(0); };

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
    uint32_t exc = c.arg(0), type = c.arg(1);
    g_throw_type.clear();
    if (type) g_throw_type = c.mem.cstring(c.mem.read32(type + 4), 128);
    g_throw_from = c.symbol_near(c.cpu.r[14] & ~1u);
    for (uint32_t fc = sjlj_head; fc; fc = c.mem.read32(fc)) {
      uint32_t site = c.mem.read32(fc + 4), lsda = c.mem.read32(fc + 28);
      if (!lsda || site > 4096) continue;
      uint32_t selector = 0;
      if (getenv("ASTRAL_EHDBG")) {
        std::string hx;
        for (int k = 0; k < 8; k++) { char b[8]; snprintf(b, sizeof b, " %02x", c.mem.read8(lsda + k)); hx += b; }
        fprintf(stderr, "EH fc=%08x site=%u lsda=%08x bytes:%s\n", fc, site, lsda, hx.c_str());
      }
      uint32_t pad = eh_landing_pad(c, lsda, site, type, selector);
      if (getenv("ASTRAL_EHDBG")) fprintf(stderr, "  -> pad=%u\n", pad);
      if (!pad) continue;
      // The frame keeps the call-site number in its own field: the code after
      // the setjmp switches on that number to reach the landing pad, so it must
      // not be replaced here.
      c.mem.write32(fc + 8, exc);           // data[0]: the exception object
      c.mem.write32(fc + 12, selector);     // data[1]: selector
      if (!eh_resume(c, fc)) continue;
      sjlj_head = fc;
      return;
    }
    std::string what = "C++ exception thrown";
    if (type) {
      std::string n = c.mem.cstring(c.mem.read32(type + 4), 128);
      if (!n.empty()) what += " (" + n + ")";
    }
    c.request_exit(134, what);
  };
  F["___cxa_begin_catch"] = [](Core& c) {
    if (getenv("ASTRAL_EHDBG")) fprintf(stderr, "CATCH begin exc=%08x from %s\n", c.arg(0), c.symbol_near(c.cpu.r[14] & ~1u).c_str());
    c.ret(c.arg(0));
  };
  F["___cxa_end_catch"] = [](Core& c) {
    if (getenv("ASTRAL_EHDBG")) fprintf(stderr, "CATCH end from %s\n", c.symbol_near(c.cpu.r[14] & ~1u).c_str());
    c.ret(0);
  };
  F["___cxa_rethrow"] = [](Core& c) { c.request_exit(134, "C++ exception rethrown"); };
  F["___cxa_call_unexpected"] = [](Core& c) { c.request_exit(134, "unexpected exception handler reached"); };
  // An old game calls std::terminate when a C++ exception escapes a handler.
  // Say which exception and where, instead of walking on into a null write.
  auto terminate = [](Core& c) {
    std::string what = "std::terminate called from " + c.symbol_near(c.cpu.r[14] & ~1u);
    if (!g_throw_type.empty()) what += ", last exception " + g_throw_type + " thrown from " + g_throw_from;
    c.request_exit(134, what);
  };
  F["__ZSt9terminatev"] = terminate;
  F["_ZSt9terminatev"] = terminate;
  F["__ZSt10unexpectedv"] = [](Core& c) { c.request_exit(134, "std::unexpected called from " + c.symbol_near(c.cpu.r[14] & ~1u)); };
  F["___cxa_call_terminate"] = terminate;
  F["___gxx_personality_sj0"] = [](Core& c) { c.ret(0); };
  F["_Unwind_SjLj_Register"] = [](Core& c) {
    c.mem.write32(c.arg(0), sjlj_head);
    sjlj_head = c.arg(0);
    c.ret(0);
  };
  F["_Unwind_SjLj_Unregister"] = [](Core& c) {
    if (c.arg(0) == sjlj_head) sjlj_head = c.mem.read32(c.arg(0));
    c.ret(0);
  };
  F["_Unwind_SjLj_Raise_Exception"] = [](Core& c) { c.request_exit(134, "unhandled SjLj exception"); };
  F["_Unwind_SjLj_Resume"] = [](Core& c) { c.request_exit(134, "unhandled SjLj exception (resume)"); };
  F["___floatdisf"] = [](Core& c) {   // double in r0:r1 -> float in r0
    uint64_t bits = ((uint64_t)c.cpu.r[1] << 32) | c.cpu.r[0];
    double d;
    memcpy(&d, &bits, sizeof d);
    c.ret(c.float_to_bits((float)d));
  };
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
    c.ret(nsarray(c, { nsstring(c, base) }));
  };
  // NSArray and NSMutableArray live in objc_hle_data.cpp. Do not register them
  // here: this file installs last and would replace them.

  // ---- stdio on top of the host filesystem
  F["_fopen"] = [](Core& c) {
    std::string gp = c.mem.cstring(c.arg(0), 1024);
    std::string m = c.mem.cstring(c.arg(1), 16);
    bool write = m.find('w') != std::string::npos || m.find('a') != std::string::npos || m.find('+') != std::string::npos;
    std::string p = host_path(c, gp, write);
    FILE* f = fopen(p.c_str(), m.c_str());
    c.log += "\n[dbg] fopen('" + gp + "' -> host '" + p + "', mode " + m + (f ? ") OK" : ") FAILED");
    if (!f) { c.ret(0); return; }
    uint32_t h = c.objc_new_object("FILE", 8);
    g_files[h] = f;
    c.ret(h);
  };
  F["_fread"] = [](Core& c) {
    auto it = g_files.find(c.arg(3));
    FILE* f = it == g_files.end() ? nullptr : it->second;
    if (!f) { if (getenv("ASTRAL_IODBG")) fprintf(stderr, "IO fread on a closed handle %08x\n", c.arg(3)); c.ret(0); return; }
    uint32_t sz = c.arg(1), n = c.arg(2);
    std::vector<uint8_t> t((size_t)sz * n);
    size_t got = fread(t.data(), sz ? sz : 1, sz ? n : 0, f);
    if (got) c.mem.write_bytes(c.arg(0), t.data(), got);
    c.ret((uint32_t)got);
  };
  F["_fwrite"] = [](Core& c) {
    auto it = g_files.find(c.arg(3));
    FILE* f = it == g_files.end() ? nullptr : it->second;
    if (!f) { c.ret(0); return; }
    uint32_t sz = c.arg(1), n = c.arg(2);
    std::vector<uint8_t> t((size_t)sz * n);
    c.mem.read_bytes(c.arg(0), t.data(), t.size());
    c.ret((uint32_t)fwrite(t.data(), sz ? sz : 1, sz ? n : 0, f));
  };
  F["_fclose"] = [](Core& c) {
    auto it = g_files.find(c.arg(0));
    if (it != g_files.end()) { if (it->second) fclose(it->second); g_files.erase(it); }
    c.ret(0);
  };
  F["_fseek"] = [](Core& c) {
    auto it = g_files.find(c.arg(0));
    FILE* f = it == g_files.end() ? nullptr : it->second;
    c.ret(f ? (uint32_t)fseek(f, (long)(int32_t)c.arg(1), (int)c.arg(2)) : (uint32_t)-1);
  };
  F["_ftell"] = [](Core& c) {
    auto it = g_files.find(c.arg(0));
    FILE* f = it == g_files.end() ? nullptr : it->second;
    c.ret(f ? (uint32_t)ftell(f) : 0xFFFFFFFFu);
  };
  F["_feof"] = [](Core& c) {
    auto it = g_files.find(c.arg(0));
    FILE* f = it == g_files.end() ? nullptr : it->second;
    c.ret(f ? (uint32_t)feof(f) : 1);
  };
  F["_fflush"] = [](Core& c) { c.ret(0); };
  F["_ferror"] = [](Core& c) {
    auto it = g_files.find(c.arg(0));
    c.ret(it == g_files.end() || !it->second ? 0u : (uint32_t)(ferror(it->second) != 0));
  };
  F["_clearerr"] = [](Core& c) {
    auto it = g_files.find(c.arg(0));
    if (it != g_files.end() && it->second) clearerr(it->second);
    c.ret(0);
  };
  F["_access"] = [](Core& c) {
    std::string hp = host_path(c, c.mem.cstring(c.arg(0), 1024));
    c.ret(hp.empty() ? 0xFFFFFFFFu : (uint32_t)access(hp.c_str(), (int)c.arg(1)));
  };
  // The guest runs inside its own .app folder, so a relative path is always
  // taken from the bundle. Keep chdir a no-op that succeeds for those paths.
  F["_chdir"] = [](Core& c) {
    std::string hp = host_path(c, c.mem.cstring(c.arg(0), 1024));
    c.ret(hp.empty() ? 0xFFFFFFFFu : 0u);
  };
  F["_getcwd"] = [](Core& c) {
    std::string p = std::string("/var/mobile/Applications/AstralHLE/") + c.app_name + ".app";
    uint32_t n = c.arg(1);
    if (c.arg(0) && n > p.size()) c.mem.write_bytes(c.arg(0), (const uint8_t*)p.c_str(), p.size() + 1);
    c.ret(c.arg(0));
  };
  F["_mkdir"] = [](Core& c) {
    std::string hp = host_path(c, c.mem.cstring(c.arg(0), 1024));
    c.ret(hp.empty() ? 0xFFFFFFFFu : (uint32_t)mkdir(hp.c_str(), 0777));
  };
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
