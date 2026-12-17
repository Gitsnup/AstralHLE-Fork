// AstralHLE core: HLE for pthreads, the C++ runtime, stdio, NSException and NSLog.
#include "core.h"
#include <unistd.h>
#include <sys/stat.h>
#include "objc_internal.h"
#include "crypto.h"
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
// One chain per execution context: the frame loop and each guest thread have
// their own stack, and a record from one stack must never be read as a frame of
// another, or a throw looks for its handler in the wrong place.
// The chain lives in Core (Core::sjlj_heads), one entry per execution context:
// a second run in the same process must not walk the frames of the first run.

// The last exception the guest threw. A run that ends in std::terminate is
// then reported with the type and the place, not as a write to address 0.

// The name of the exception code in this file, printed in every report. A
// report without this word runs older code, whatever its build date says.
const char* eh_code_tag() { return "eh-image3"; }

// The exception table and the type table are link-time data and never change
// at run time, so the file image is the copy to trust: a game that writes over
// its __DATA (or a page that did not arrive) must not change which handler a
// throw finds. Memory is the fallback for addresses the image does not cover.
static uint8_t eh_r8(Core& c, uint32_t a) {
  uint8_t v = 0;
  if (c.image_read(a, 1, &v)) return v;
  return c.mem.read8(a);
}
static uint16_t eh_r16(Core& c, uint32_t a) {
  uint16_t v = 0;
  if (c.image_read(a, 2, &v)) return v;
  return c.mem.read16(a);
}
static uint32_t eh_r32(Core& c, uint32_t a) {
  uint32_t v = 0;
  if (c.image_read(a, 4, &v)) return v;
  return c.mem.read32(a);
}
// True when the file image itself holds only zeros for these bytes: a table
// that did not arrive, rather than one that says "no handler".
static bool eh_image_zero(Core& c, uint32_t a, uint32_t n) {
  for (uint32_t i = 0; i < n; i++) {
    uint8_t v = 0xFF;
    if (!c.image_read(a + i, 1, &v)) return false;
    if (v) return false;
  }
  return true;
}
static uint32_t eh_uleb(Core& c, uint32_t& p) {
  uint32_t r = 0; int sh = 0;
  for (;;) {
    uint8_t b = eh_r8(c, p++);
    r |= (uint32_t)(b & 0x7f) << sh;
    if (!(b & 0x80)) return r;
    sh += 7;
  }
}
static int32_t eh_sleb(Core& c, uint32_t& p) {
  int32_t r = 0; int sh = 0; uint8_t b = 0;
  do { b = eh_r8(c, p++); r |= (int32_t)(b & 0x7f) << sh; sh += 7; } while (b & 0x80);
  // The last group carries the sign: a filter of -1 must read as -1, not 127.
  if (sh < 32 && (b & 0x40)) r |= -(1 << sh);
  return r;
}
// One DW_EH_PE encoded value; FIELD is the address it is stored at.
static uint32_t eh_value(Core& c, uint8_t enc, uint32_t& p, uint32_t field) {
  uint32_t v = 0;
  switch (enc & 0x0f) {
    case 0x00: v = eh_r32(c, p); p += 4; break;
    case 0x01: v = eh_uleb(c, p); break;
    case 0x02: v = eh_r16(c, p); p += 2; break;
    case 0x03: v = eh_r32(c, p); p += 4; break;
    case 0x09: v = (uint32_t)eh_sleb(c, p); break;
    case 0x0a: v = (uint32_t)(int32_t)(int16_t)eh_r16(c, p); p += 2; break;
    case 0x0b: v = eh_r32(c, p); p += 4; break;
    default: return 0;
  }
  if ((enc & 0x70) == 0x10) v += field;      // pcrel
  if (enc & 0x80) v = v ? eh_r32(c, v) : 0;  // indirect
  return v;
}
// The class name of a typeinfo object: through guest memory, or through the
// file image when memory has lost the read-only data.
static std::string eh_type_name(Core& c, uint32_t ti) {
  if (!ti) return std::string();
  uint32_t p = eh_r32(c, ti + 4);
  std::string s = c.mem.cstring(p, 200);
  if (!s.empty() || !c.eh_from_image) return s;
  std::string out;
  for (uint32_t i = 0; i < 200; i++) {
    char ch = 0;
    if (!c.image_read(p + i, 1, &ch) || !ch) break;
    out.push_back(ch);
  }
  return out;
}
// One frame of the setjmp exception chain, read the way libstdc++ reads it.
// SITE is the call-site number the frame stored before its last call. The
// call-site table of a setjmp build holds two numbers per call site: the
// landing pad and the action to run. Returns true when this frame catches
// TYPE; PAD is then the number the frame's own switch jumps on and VALUE the
// catch index the handler reads back.
static bool eh_frame_handler(Core& c, uint32_t lsda, int32_t site, uint32_t type,
                             uint32_t& pad, uint32_t& value) {
  c.eh_reason.clear();
  if (site <= 0) { c.eh_reason = "no call site"; return false; }   // -1 means no action, 0 means terminate
  uint32_t p = lsda;
  uint8_t lp_enc = eh_r8(c, p++);
  if (lp_enc != 0xff) eh_value(c, lp_enc, p, lsda);
  uint8_t tt_enc = eh_r8(c, p++);
  uint32_t tt_slot = 0;
  if (tt_enc != 0xff) { uint32_t off = eh_uleb(c, p); tt_slot = p + off; }
  eh_r8(c, p++);                            // call-site encoding
  // Read the table length first: in one expression the compiler may use the
  // old p, and the action table then starts one byte off (as on the phone).
  uint32_t cs_len = eh_uleb(c, p);
  uint32_t action_table = p + cs_len;
  uint32_t cs_lp = 0, cs_action = 0;
  for (int32_t i = 0; i < site; i++) {
    if (p >= action_table) { c.eh_reason = "call-site table ran out"; return false; }
    cs_lp = eh_uleb(c, p);
    cs_action = eh_uleb(c, p);
  }
  if (getenv("ASTRAL_EHDBG")) fprintf(stderr, "  LSDA %08x site %d pad %u action %u\n", lsda, site, cs_lp, cs_action);
  // The landing pad number stored here is one less than the pad itself, so zero
  // is a real pad. A site without an action only runs cleanups, and this core
  // does not run those.
  if (!cs_action) { c.eh_reason = "pad " + std::to_string(cs_lp) + " runs cleanups only"; return false; }
  uint32_t ap = action_table + cs_action - 1;
  for (int guard = 0; guard < 32; guard++) {
    int32_t filter = eh_sleb(c, ap);
    int32_t disp = eh_sleb(c, ap);          // distance to the next action
    if (filter <= 0 && !disp && eh_image_zero(c, ap, 8) && cs_lp) {
      // The action table is missing (a read-only page that did not arrive, as
      // one phone run showed). The call site still has a landing pad, and the
      // build gives every such site its catch-all, so resume there instead of
      // ending the program.
      c.eh_reason = "action table is zero; using the landing pad";
      pad = cs_lp;
      value = 1;
      return true;
    }
    if (filter > 0) {                       // a positive number is a catch
      uint32_t ti = 0;
      if (tt_enc != 0xff) {                 // the type table grows downwards
        uint32_t q = tt_slot - (uint32_t)filter * 4;   // an offset from its own slot
        ti = eh_value(c, tt_enc, q, q);
      }
      bool match = ti == 0;                 // no type entry: catch (...)
      std::string caught;
      if (!match && type) {
        // The same class in another file has a different typeinfo pointer but
        // the same name, so compare the names.
        caught = eh_type_name(c, ti);
        std::string b = c.mem.cstring(c.mem.read32(type + 4), 200);
        match = !caught.empty() && caught == b;
        if (getenv("ASTRAL_EHDBG")) fprintf(stderr, "    catch %s vs %s -> %d\n", caught.c_str(), b.c_str(), (int)match);
      }
      if (match) { pad = cs_lp; value = (uint32_t)filter; return true; }
      char why[120];
      snprintf(why, sizeof why, "catch %u is type %s (ti=%08x), not the thrown type", (unsigned)filter,
               caught.empty() ? "?" : caught.c_str(), ti);
      c.eh_reason = why;
    }
    if (!disp) {
      if (c.eh_reason.empty()) c.eh_reason = "action chain has no catch";
      return false;
    }
    ap = (uint32_t)((int32_t)ap + disp);
  }
  if (c.eh_reason.empty()) c.eh_reason = "no catch action";
  return false;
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
  if (c.sstr_empty_hdr && c.mem.mapped(c.sstr_empty_hdr)) return c.sstr_empty_hdr + kCowHeader;
  c.sstr_empty_hdr = sstr_new(c, std::string()) - kCowHeader;
  c.mem.write32(c.sstr_empty_hdr + 8, 0xFFFFFFFFu);   // never freed
  return c.sstr_empty_hdr + kCowHeader;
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
    c.eh_img_ok = c.eh_img_miss = 0;
    uint32_t exc = c.arg(0), type = c.arg(1);
    c.throw_type.clear();
    if (type) c.throw_type = c.mem.cstring(c.mem.read32(type + 4), 128);
    c.throw_from = c.symbol_near(c.cpu.r[14] & ~1u);
    // libstdc++ puts its own header in front of the thrown object and points
    // the unwind code at it. The header starts with the type we were given, so
    // that a wrong guess shows up at once.
    uint32_t ue = exc - 24;
    if (c.mem.read32(ue) != type) ue = exc - 20;
    if (c.mem.read32(ue) != type) ue = exc - 24;
    std::string walked;   // one line per frame, with the reason it did not catch
    for (uint32_t fc = c.sjlj_heads[c.eh_thread_key]; fc; fc = c.mem.read32(fc)) {
      uint32_t lsda = c.mem.read32(fc + 28);
      if (!lsda) continue;
      int32_t site = (int32_t)c.mem.read32(fc + 4);
      if (getenv("ASTRAL_EHDBG")) fprintf(stderr, "EH fc=%08x site=%d lsda=%08x\n", fc, site, lsda);
      uint32_t pad = 0, value = 0;
      c.eh_reason.clear();
      bool caught_here = eh_frame_handler(c, lsda, site, type, pad, value);
      if (!caught_here) {
        // The table is link-time data. When guest memory has lost it, read the
        // same table from the file image before giving up on this frame.
        c.eh_from_image = true;
        c.eh_reason.clear();
        caught_here = eh_frame_handler(c, lsda, site, type, pad, value);
        c.eh_from_image = false;
      }
      if (!caught_here) {
        // The header words say whether the table was even readable.
        char b[200];
        snprintf(b, sizeof b, "\n[cxa]   fc=%08x site=%d lsda=%08x [%08x %08x %08x] %s", fc, site, lsda,
                 c.mem.read32(lsda), c.mem.read32(lsda + 4), c.mem.read32(lsda + 8),
                 c.eh_reason.empty() ? "no action" : c.eh_reason.c_str());
        walked += b;
        continue;
      }
      // The frame's code switches on this number after the setjmp returns, and
      // the handler reads the exception back out of the record.
      c.mem.write32(fc + 4, pad);
      c.mem.write32(fc + 8, ue);            // data[0]: the exception header
      c.mem.write32(fc + 12, value);        // data[1]: the catch index
      if (!eh_resume(c, fc)) {
        char b[160];
        snprintf(b, sizeof b, "\n[cxa]   fc=%08x site=%d pad %u action %u, but the resume values are unusable",
                 fc, site, pad, value);
        walked += b;
        continue;
      }
      c.sjlj_heads[c.eh_thread_key] = fc;
      return;
    }
    // No frame of this context catches it. Write the walk into the report: on a
    // phone there is no other way to see why the search failed.
    {
      char b[260];
      snprintf(b, sizeof b, "\n[cxa] no handler for '%s' thrown from %s, context %u (image %u ok, %u miss; %s):",
               c.throw_type.c_str(), c.throw_from.c_str(), c.eh_thread_key, c.eh_img_ok, c.eh_img_miss, eh_code_tag());
      c.log += b;
      c.log += walked.empty() ? " chain is empty" : walked;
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
    if (!c.throw_type.empty()) what += ", last exception " + c.throw_type + " thrown from " + c.throw_from;
    c.request_exit(134, what);
  };
  F["__ZSt9terminatev"] = terminate;
  F["_ZSt9terminatev"] = terminate;
  F["__ZSt10unexpectedv"] = [](Core& c) { c.request_exit(134, "std::unexpected called from " + c.symbol_near(c.cpu.r[14] & ~1u)); };
  F["___cxa_call_terminate"] = terminate;
  F["___gxx_personality_sj0"] = [](Core& c) { c.ret(0); };
  F["_Unwind_SjLj_Register"] = [](Core& c) {
    uint32_t& head = c.sjlj_heads[c.eh_thread_key];
    c.mem.write32(c.arg(0), head);
    head = c.arg(0);
    c.ret(0);
  };
  F["_Unwind_SjLj_Unregister"] = [](Core& c) {
    uint32_t& head = c.sjlj_heads[c.eh_thread_key];
    if (c.arg(0) == head) head = c.mem.read32(c.arg(0));
    c.ret(0);
  };
  F["_Unwind_SjLj_Raise_Exception"] = [](Core& c) { c.request_exit(134, "unhandled SjLj exception"); };
  F["_Unwind_SjLj_Resume"] = [](Core& c) {
    if (getenv("ASTRAL_EHDBG")) {
      uint32_t ue = c.arg(0), type = ue ? c.mem.read32(ue - 24) : 0;
      std::string n = type ? c.mem.cstring(c.mem.read32(type + 4), 128) : std::string();
      fprintf(stderr, "RESUME ue=%08x type=%08x %s from %s\n", ue, type, n.c_str(), c.symbol_near(c.cpu.r[14] & ~1u).c_str());
    }
    c.request_exit(134, "unhandled SjLj exception (resume)");
  };
  // The name says what it does: d i means a 64-bit integer, sf a single
  // float. The game divides a microsecond count with it, so a wrong reading
  // here makes its clock stand still and its splash never end.
  F["___floatdisf"] = [](Core& c) {
    int64_t v = (int64_t)(((uint64_t)c.cpu.r[1] << 32) | c.cpu.r[0]);
    c.ret(c.float_to_bits((float)v));
  };
  F["___aeabi_l2f"] = F["___floatdisf"];
  F["___floatundisf"] = [](Core& c) {
    uint64_t v = ((uint64_t)c.cpu.r[1] << 32) | c.cpu.r[0];
    c.ret(c.float_to_bits((float)v));
  };
  F["___aeabi_ul2f"] = F["___floatundisf"];
  F["___floatdidf"] = [](Core& c) {   // 64-bit integer in r0:r1 -> double in r0:r1
    int64_t v = (int64_t)(((uint64_t)c.cpu.r[1] << 32) | c.cpu.r[0]);
    double d = (double)v;
    uint64_t bits;
    memcpy(&bits, &d, sizeof bits);
    c.ret64(bits);
  };
  F["___floatundidf"] = [](Core& c) {
    uint64_t v = ((uint64_t)c.cpu.r[1] << 32) | c.cpu.r[0];
    double d = (double)v;
    uint64_t bits;
    memcpy(&bits, &d, sizeof bits);
    c.ret64(bits);
  };
  F["___fixdfdi"] = [](Core& c) {   // double in r0:r1 -> 64-bit integer in r0:r1
    uint64_t bits = ((uint64_t)c.cpu.r[1] << 32) | c.cpu.r[0];
    double d;
    memcpy(&d, &bits, sizeof d);
    c.ret64((uint64_t)(int64_t)d);
  };
  F["___fixunsdfdi"] = [](Core& c) {
    uint64_t bits = ((uint64_t)c.cpu.r[1] << 32) | c.cpu.r[0];
    double d;
    memcpy(&d, &bits, sizeof d);
    c.ret64(d > 0 ? (uint64_t)d : 0);
  };
  F["_localtime"] = [](Core& c) {
    time_t t = (time_t)(int32_t)c.arg(0);
    struct tm out;
    memset(&out, 0, sizeof out);
    if (gmtime_r(&t, &out)) {}
    // The buffer belongs to the Core, not to a function static that a second
    // run in the same process would find from the first run's heap.
    if (!c.localtime_block) c.localtime_block = c.guest_alloc(48);
    uint32_t block = c.localtime_block;
    int32_t f[9] = { out.tm_sec, out.tm_min, out.tm_hour, out.tm_mday, out.tm_mon, out.tm_year, out.tm_wday, out.tm_yday, out.tm_isdst };
    for (int i = 0; i < 9; i++) c.mem.write32(block + i * 4, (uint32_t)f[i]);
    c.mem.write32(block + 36, 0);           // tm_gmtoff
    c.mem.write32(block + 40, 0);           // tm_zone
    c.ret(block);
  };
  F["_CFUUIDCreate"] = [](Core& c) { c.ret(0xCF01); };
  F["_CFUUIDCreateString"] = [](Core& c) { c.ret(nsstring(c, "00000000-0000-0000-0000-000000000000")); };
  F["_CFBitVectorCreate"] = [](Core& c) { c.ret(0xCF02); };
  F["_CFBitVectorCreateMutableCopy"] = [](Core& c) { c.ret(0xCF03); };
  F["_CFBitVectorSetCount"] = [](Core& c) { c.ret(0); };
  F["_CFBitVectorSetBitAtIndex"] = [](Core& c) { c.ret(0); };
  F["_CFRelease"] = [](Core& c) { c.ret(0); };
  // NSLock always lets the game in: there is no other thread to fight with.
  F["NSLock|self"] = [](Core& c) { c.ret(c.cpu.r[0]); };
  F["NSLock|tryLock"] = [](Core& c) { c.ret(1); };
  F["NSLock|lock"] = [](Core& c) { c.ret(0); };
  F["NSLock|unlock"] = [](Core& c) { c.ret(0); };
  F["NSRecursiveLock|self"] = F["NSLock|self"];
  F["NSRecursiveLock|tryLock"] = F["NSLock|tryLock"];
  F["NSRecursiveLock|lock"] = F["NSLock|lock"];
  F["NSRecursiveLock|unlock"] = F["NSLock|unlock"];
  // Saving a keyed archive is not needed for play: report success and drop it.
  F["NSKeyedArchiver|archiveRootObject:toFile:"] = [](Core& c) { c.ret(1); };
  // ARM integer division helpers (__aeabi style, Apple names)
  F["___divsi3"] = [](Core& c) {
    int32_t a = (int32_t)c.arg(0), b = (int32_t)c.arg(1);
    c.ret((uint32_t)(b ? a / b : 0));
  };
  F["___udivsi3"] = [](Core& c) {
    uint32_t a = c.arg(0), b = c.arg(1);
    c.ret(b ? a / b : 0);
  };
  // 64-bit divides. The argument is split across r0:r1 and r2:r3.
  F["___divdi3"] = [](Core& c) {
    int64_t a = (int64_t)(((uint64_t)c.arg(1) << 32) | c.arg(0));
    int64_t b = (int64_t)(((uint64_t)c.arg(3) << 32) | c.arg(2));
    int64_t v = b ? a / b : 0;
    c.ret64((uint64_t)v);
  };
  F["___udivdi3"] = [](Core& c) {
    uint64_t a = ((uint64_t)c.arg(1) << 32) | c.arg(0);
    uint64_t b = ((uint64_t)c.arg(3) << 32) | c.arg(2);
    c.ret64(b ? a / b : 0);
  };
  F["___moddi3"] = [](Core& c) {
    int64_t a = (int64_t)(((uint64_t)c.arg(1) << 32) | c.arg(0));
    int64_t b = (int64_t)(((uint64_t)c.arg(3) << 32) | c.arg(2));
    int64_t v = b ? a % b : 0;
    c.ret64((uint64_t)v);
  };
  F["___umoddi3"] = [](Core& c) {
    uint64_t a = ((uint64_t)c.arg(1) << 32) | c.arg(0);
    uint64_t b = ((uint64_t)c.arg(3) << 32) | c.arg(2);
    c.ret64(b ? a % b : 0);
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
    if (getenv("ASTRAL_IODBG")) fprintf(stderr, "IO fread h=%08x sz=%u n=%u got=%zu\n", c.arg(3), sz, n, got);
    // fread counts items, and one item holds SZ bytes.
    if (got) c.mem.write_bytes(c.arg(0), t.data(), got * (sz ? sz : 1));
    c.ret((uint32_t)got);
  };
  // Lua reads a script a line at a time, so these are needed to load one.
  F["_fgets"] = [](Core& c) {
    auto it = g_files.find(c.arg(2));
    FILE* f = it == g_files.end() ? nullptr : it->second;
    if (!f || !c.arg(0) || !c.arg(1)) { c.ret(0); return; }
    std::vector<char> t((size_t)c.arg(1) + 1);
    if (!fgets(t.data(), (int)c.arg(1), f)) { if (getenv("ASTRAL_IODBG")) fprintf(stderr, "IO fgets h=%08x end\n", c.arg(2)); c.ret(0); return; }
    if (getenv("ASTRAL_IODBG")) fprintf(stderr, "IO fgets h=%08x n=%u line=%zu\n", c.arg(2), c.arg(1), strlen(t.data()));
    size_t len = strlen(t.data());
    c.mem.write_bytes(c.arg(0), (const uint8_t*)t.data(), len + 1);
    c.ret(c.arg(0));
  };
  F["_getc"] = [](Core& c) {
    auto it = g_files.find(c.arg(0));
    FILE* f = it == g_files.end() ? nullptr : it->second;
    c.ret(f ? (uint32_t)getc(f) : 0xFFFFFFFFu);
  };
  F["_fgetc"] = F["_getc"];
  F["_ungetc"] = [](Core& c) {
    auto it = g_files.find(c.arg(1));
    FILE* f = it == g_files.end() ? nullptr : it->second;
    c.ret(f ? (uint32_t)ungetc((int)c.arg(0), f) : 0xFFFFFFFFu);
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
  F["_memset_pattern16"] = [](Core& c) {
    uint32_t dst = c.arg(0), pat = c.arg(1), len = c.arg(2);
    if (!len) { c.ret(0); return; }
    uint8_t p[16] = { 0 };
    if (pat) c.mem.read_bytes(pat, p, 16);
    std::vector<uint8_t> t(len);
    for (uint32_t i = 0; i < len; i++) t[i] = p[i & 15];
    c.mem.write_bytes(dst, t.data(), len);
    c.ret(0);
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

  // ---- CommonCrypto. Angry Birds decrypts its Lua scripts with CCCrypt.
  F["_CC_SHA1"] = [](Core& c) {
    uint32_t src = c.arg(0), len = c.arg(1), out = c.arg(2);
    std::vector<uint8_t> t(len);
    if (len) c.mem.read_bytes(src, t.data(), len);
    uint8_t md[20];
    sha1(t.data(), len, md);
    if (out) c.mem.write_bytes(out, md, 20);
    c.ret(out);
  };
  F["_CCCrypt"] = [](Core& c) {
    uint32_t op = c.arg(0), alg = c.arg(1), opt = c.arg(2), key = c.arg(3);
    uint32_t keylen = c.arg(4), iv = c.arg(5), in = c.arg(6), inlen = c.arg(7);
    uint32_t out = c.arg(8), outavail = c.arg(9), moved = c.arg(10);
    if (getenv("ASTRAL_IODBG"))
      fprintf(stderr, "IO CCCrypt op=%u alg=%u opt=%u keylen=%u inlen=%u outavail=%u\n", op, alg, opt, keylen, inlen, outavail);
    std::vector<uint8_t> k(keylen), v(iv ? 16 : 0), d(inlen);
    if (keylen) c.mem.read_bytes(key, k.data(), keylen);
    if (iv) c.mem.read_bytes(iv, v.data(), 16);
    if (inlen) c.mem.read_bytes(in, d.data(), inlen);
    std::vector<uint8_t> o(outavail);
    size_t used = 0;
    int rc;
    if (alg == 0) {
      rc = aes_crypt(op == 1, (opt & 2) != 0, (opt & 1) != 0, k.data(), keylen, iv ? v.data() : nullptr,
                     d.data(), inlen, o.data(), outavail, &used);
    } else {
      rc = -4300;   // kCCUnimplemented: this game only asks for AES.
    }
    if (rc == 0) {
      if (used) c.mem.write_bytes(out, o.data(), used);
      if (moved) c.mem.write32(moved, (uint32_t)used);
    }
    if (const char* dump = getenv("ASTRAL_CCDUMP")) {
      static int n = 0;
      char path[512];
      snprintf(path, sizeof path, "%s/cc%02d.bin", dump, n++);
      if (FILE* f = fopen(path, "wb")) { if (rc == 0 && used) fwrite(o.data(), 1, used, f); fclose(f); }
    }
    c.ret((uint32_t)rc);
  };
}

}  // namespace astral
