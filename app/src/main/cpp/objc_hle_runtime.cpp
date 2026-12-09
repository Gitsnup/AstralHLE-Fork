// AstralHLE core: HLE for pthreads, the C++ runtime, stdio, NSException and NSLog.
#include "core.h"
#include "objc_internal.h"
#include "gles.h"
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <string>
#include <vector>

namespace astral {

void install_objc_hle_runtime(Fwd& F) {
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
