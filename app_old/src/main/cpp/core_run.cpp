#include "core.h"
#include "gles.h"
#include <cstdio>
#include <cmath>
#include <cstdlib>
#include <fstream>
#include <sstream>
#include <algorithm>

namespace astral {

float bits_to_float(uint32_t v);   // defined in core.cpp

// Printing helper used by the trap and stop reports.
static std::string hex(uint32_t v) { char b[16]; snprintf(b, sizeof b, "0x%08x", v); return b; }

uint32_t Core::call_guest(uint32_t addr, std::initializer_list<uint32_t> args) {
  Cpu saved = cpu;
  int i = 0; for (uint32_t a : args) { if (i < 4) cpu.r[i] = a; i++; }
  cpu.r[14] = RET_SENTINEL; cpu.thumb = addr & 1; cpu.r[15] = addr & ~1u;
  Stop s = pump(budget_limit(200000000ull));
  uint32_t result = cpu.r[0];
  uint64_t ic = cpu.icount;
  if (s == Stop::Returned) { cpu = saved; cpu.icount = ic; cpu.r[0] = result; }
  return result;
}

bool Core::dispatch_trap() {
  uint32_t id = cpu.trap_index;
  if (id == 0 || id >= trap_names_.size()) { stop_reason = "jump to invalid trap address " + hex(cpu.r[15]); return false; }
  const std::string& name = trap_names_[id];
  // The environment does not change during a run: read it once, not per call.
  static const bool env_trace = getenv("ASTRAL_TRACE") != nullptr;
  if (env_trace && objc_trace.size() < 3000) objc_trace.push_back("(imp) " + name);
  if (name.rfind("_objc_msgSend", 0) == 0) {
    bool stret = name.find("_stret") != std::string::npos;
    bool sup = name.find("Super") != std::string::npos;
    bool super2 = name.find("Super2") != std::string::npos;
    uint32_t self = 0, sel = 0, start = 0;
    objc_arg_base = stret ? 3 : 2;
    objc_stret_dest = 0;
    if (stret && sup) { self = mem.read32(cpu.r[1]); sel = cpu.r[2]; objc_stret_dest = cpu.r[0]; start = mem.read32(cpu.r[1] + 4); }
    else if (stret)   { self = cpu.r[1]; sel = cpu.r[2]; objc_stret_dest = cpu.r[0]; }
    else if (sup)     { self = mem.read32(cpu.r[0]); sel = cpu.r[1]; start = mem.read32(cpu.r[0] + 4); }
    else              { self = cpu.r[0]; sel = cpu.r[1]; }
    // The super_class field can be a classref: a slot that holds the class.
    if (start && objc_class_name_at(start).empty()) {
      uint32_t inner = mem.read32(start);
      if (!objc_class_name_at(inner).empty()) start = inner;
    }
    // objc_msgSendSuper2 passes the receiver's own class; lookup starts at its superclass.
    if (super2 && start) start = objc_superclass(start);
    if (env_trace && objc_trace.size() < 3000) objc_trace.push_back("sel:" + mem.cstring(sel, 80));
    if (getenv("ASTRAL_MSGS")) msg_import = name;
    int r = objc_send(self, sel, start);
    if (getenv("ASTRAL_TRAPDBG"))
      fprintf(stderr, "TRAP %s self=%08x sel=%s lr=%08x sp=%08x r=%d stop=%d reason='%s'\n", name.c_str(), self,
              mem.cstring(sel, 80).c_str(), cpu.r[14], cpu.r[13], r, (int)stop_after_hle, stop_reason.c_str());
    if (r == 0 || exited) return false;
    if (r == 2) return true;   // jumped into a guest IMP: run it, lr still points at the caller
    if (stop_after_hle) { stop_after_hle = false; return false; }
    cpu.return_from_trap();
    if (getenv("ASTRAL_TRAPDBG")) fprintf(stderr, "TRAPRET pc=%08x thumb=%d stop=%d\n", cpu.r[15], (int)cpu.thumb, (int)stop_after_hle);
    return true;
  }
  // One cache entry per trap: a C call then costs a vector index, not a string
  // hash. The table never changes after the HLE install, so the pointer is safe.
  if (trap_fn_state_.size() < trap_names_.size()) {
    trap_fn_state_.resize(trap_names_.size(), 0);
    trap_fn_cache_.resize(trap_names_.size(), nullptr);
  }
  if (trap_fn_state_[id] == 0) {
    auto it = fns.find(name);
    if (it != fns.end()) { trap_fn_cache_[id] = &it->second; trap_fn_state_[id] = 1; }
    else trap_fn_state_[id] = 2;
  }
  hle_calls++;
  // The last-call list is for the boot report only: a live session must not pay
  // for a string copy on every call.
  if (!session_ready) {
    recent_calls.push_back(name); if (recent_calls.size() > 24) recent_calls.erase(recent_calls.begin());
  }
  if (last_imp != name) last_imp = name;
  if (trap_fn_state_[id] == 2) {
    stop_pc = cpu.r[14] & ~1u;
    stop_import = name;
    bool known = std::find(objc_missed.begin(), objc_missed.end(), "(import) " + name) != objc_missed.end();
    bool can_continue = !known && objc_missed.size() < 64;
    if (can_continue) objc_missed.push_back("(import) " + name);
    if (force_run || can_continue) {
      // The call returns 0 (nil/NULL). Force run keeps going with no cap.
      cpu.r[0] = 0;
      cpu.return_from_trap();
      return true;
    }
    std::string sym = symbol_near(stop_pc);
    stop_reason = "reached an import that is not implemented yet: " + name + " (called from " + hex(stop_pc) +
                  (sym.empty() ? "" : " in " + sym) + ")";
    return false;
  }
  (*trap_fn_cache_[id])(*this);
  if (exited) return false;
  if (stop_after_hle) { stop_after_hle = false; return false; }
  cpu.return_from_trap();
  return true;
}

Stop Core::pump(uint64_t limit) {
  // ASTRAL_TRACE=1 prints progress to stderr: it shows where a game hangs.
  const bool trace = getenv("ASTRAL_TRACE") != nullptr;
  uint64_t next_report = 0;
  while (true) {
    if (cpu.icount >= limit) {
      // The budget covers the boot only. A live session must keep running after
      // it, or the game stops by itself a few seconds after it starts.
      if (insn_budget && cpu.icount >= insn_budget && !exited && !live_session()) {
        exited = true;
        if (stop_reason.empty()) stop_reason = "instruction budget reached";
      }
      return Stop::Limit;
    }
    if (trace && cpu.icount >= next_report) {
      fprintf(stderr, "TRACE icount=%llu pc=0x%08x hle=%llu last=%s (call %zu/%s)\n",
              (unsigned long long)cpu.icount, cpu.r[15], (unsigned long long)hle_calls, last_imp.c_str(),
              recent_calls.size(), recent_calls.empty() ? "" : recent_calls.back().c_str());
      next_report = cpu.icount + 200000;
    }
    Stop s = cpu.run(limit - cpu.icount);
    if (s == Stop::Trap) { if (!dispatch_trap()) return Stop::Trap; continue; }
    // ASTRAL_FAULTDBG=1 shows the registers at a fault: the register that holds
    // the small address names what the guest dereferenced as nil.
    if (s == Stop::Fault && getenv("ASTRAL_FAULTDBG")) {
      fprintf(stderr, "PCS");
      for (int k = 0; k < 256; k++) fprintf(stderr, " %08x", cpu.ring[(cpu.ringpos + k) & 255] & ~1u);
      fprintf(stderr, "\n");
    }
    if (s == Stop::Fault && getenv("ASTRAL_FAULTDBG")) {
      fprintf(stderr, "STACK");
      for (uint32_t k = 0; k < 40; k++) fprintf(stderr, " %08x", mem.read32(cpu.r[13] + k * 4));
      fprintf(stderr, "\n");
    }
    if (s == Stop::Fault && getenv("ASTRAL_FAULTDBG")) {
      // Name the objects the faulting code held: the one that is nil names the
      // resource or object the game expected and did not get.
      std::string cl;
      for (int k = 0; k < 8; k++) {
        uint32_t o = cpu.r[k];
        std::string n = o ? objc_class_name_at(mem.read32(o)) : std::string();
        if (n.empty()) { auto it = objc_obj_class.find(o); if (it != objc_obj_class.end()) n = it->second; }
        if (!n.empty()) cl += " r" + std::to_string(k) + "=" + n;
      }
      if (!cl.empty()) fprintf(stderr, "REGS%s\n", cl.c_str());
    }
    if (s == Stop::Fault && getenv("ASTRAL_FAULTDBG"))
      fprintf(stderr, "FAULT pc=0x%08x addr=0x%08x %s lr=0x%08x sp=0x%08x r0=0x%08x r1=0x%08x r2=0x%08x r3=0x%08x r4=0x%08x r5=0x%08x r6=0x%08x r7=0x%08x last=%s caller=%s\n",
              cpu.r[15], mem.fault_addr, mem.fault_write ? "write" : "read", cpu.r[14], cpu.r[13],
              cpu.r[0], cpu.r[1], cpu.r[2], cpu.r[3], cpu.r[4], cpu.r[5], cpu.r[6], cpu.r[7],
              last_imp.c_str(), symbol_near(cpu.r[14] & ~1u).c_str());
    return s;
  }
}

static std::string stop_text(Core& c, Stop s) {
  std::ostringstream o;
  switch (s) {
    case Stop::Limit: o << "stopped: instruction limit reached"; break;
    case Stop::Undefined: o << "stopped: unsupported instruction " << hex(c.cpu.last_insn) << " at " << hex(c.cpu.r[15] - (c.cpu.thumb ? 2 : 4)) << " (" << c.cpu.undef_note << ")"; break;
    case Stop::Fault: o << "stopped: memory access fault at " << hex(c.mem.fault_addr) << (c.mem.fault_write ? " (write)" : " (read)") << ", pc=" << hex(c.cpu.r[15]); break;
    case Stop::Swi: o << "stopped: system call (SWI #" << c.cpu.swi_num << ") at " << hex(c.cpu.r[15]) << ", r12=" << (int32_t)c.cpu.r[12]; break;
    case Stop::Returned: o << "returned normally"; break;
    default: o << "stopped"; break;
  }
  return o.str();
}

std::string Core::run_report(const std::string& path, uint64_t max_insns) {
  log.clear(); stop_reason.clear();
  // The build stamp names the core that wrote this report, so a report from a
  // phone can be matched to the source that built it.
  log += std::string("AstralHLE core 0.2.0 (build ") + __DATE__ + " " + __TIME__ + ", " + eh_code_tag() + ")\n";
  {
    size_t slash = path.rfind('/');
    game_dir = slash == std::string::npos ? std::string(".") : path.substr(0, slash);
  }
  if (!load_file(path)) return log;
  insn_budget = cpu.icount + max_insns;
  {
    char b[200];
    snprintf(b, sizeof b, "Binary: %s%s, minimum iOS %u.%u, %s\n", info.arch_name().c_str(), info.fat ? " (fat)" : "", info.minos >> 16, (info.minos >> 8) & 255,
             info.has_crypt ? "decrypted" : "no encryption info");
    log += b;
    if (!info.minos) { size_t k = log.rfind(", minimum iOS 0.0"); if (k != std::string::npos) log.replace(k, 17, ", minimum iOS not specified"); }
    log += "Libraries: " + std::to_string(info.dylibs.size()) + ", entry point " + hex(info.entry_pc) + (info.entry_thumb ? " (Thumb)" : " (ARM)") + "\n";
    if ((info.cpusubtype & 0xff) >= 9) log += "Note: ARMv7 code can use Thumb-2/NEON, which this core does not support yet.\n";
    if (info.has_dyld_info) log += "Note: compressed dyld info found (not supported yet, imports may be unbound).\n";
  }
  // static initializers, then the program entry point (as dyld would do)
  Stop s = Stop::Returned;
  uint32_t argc = 1;
  for (auto& sec : info.secs) {
    if (sec.type() != 9) continue;
    for (uint32_t i = 0; i < sec.size / 4 && s == Stop::Returned && !exited; i++) {
      uint32_t fn = mem.read32(sec.addr + i * 4);
      if (!fn) continue;
      cpu.icount += 0;
      s = Stop::Returned;
      uint32_t sp0 = cpu.r[13];
      Cpu saved = cpu;
      cpu.r[0] = argc; cpu.r[1] = argv_ptr_; cpu.r[2] = envp_ptr_; cpu.r[3] = apple_ptr_;
      cpu.r[14] = RET_SENTINEL; cpu.thumb = fn & 1; cpu.r[15] = fn & ~1u;
      s = pump(max_insns);
      if (s == Stop::Returned) { uint64_t ic = cpu.icount; cpu = saved; cpu.icount = ic; cpu.r[13] = sp0; }
      else break;
    }
  }
  if (s == Stop::Returned && !exited) {
    cpu.r[15] = info.entry_pc & ~1u; cpu.thumb = info.entry_thumb; cpu.r[14] = RET_SENTINEL;
    s = pump(max_insns);
  }
  log += "\nRAM limit: " + std::to_string(ram_limit_mb) + " MB, game heap in use: " + std::to_string(live_bytes_ / 1024) + " KB" + (ram_limit_hit ? " (limit reached, malloc returned NULL)" : "") + "\n";
  log += "\nRun result: ";
  if (exited) log += "program called exit(" + std::to_string(exit_code) + ")" + (stop_reason.empty() ? "" : " - " + stop_reason);
  else if (!stop_reason.empty() && s == Stop::Trap) log += stop_reason;
  else log += stop_text(*this, s);
  if (stop_pc == 0) stop_pc = cpu.r[15];
  log += "\nInstructions executed: " + std::to_string(cpu.icount) + ", HLE calls: " + std::to_string(hle_calls) + "\n";  log += "GL draws: " + std::to_string(gl_draws) + ", texImage2D: " + std::to_string(gl_teximgs) + "\n";
  log += "Frames composed: " + std::to_string(ui_frames) + "\n";
  log += std::string("Force run: ") + (force_run ? "on (unimplemented calls return nil)" : "off") + "\n";
  if (getenv("ASTRAL_THREADDBG")) {
    fprintf(stderr, "THREADS %zu\n", threads.size());
    for (size_t i = 0; i < threads.size(); i++)
      fprintf(stderr, "  th%zu ready=%d fin=%d pc=%08x lr=%08x sp=%08x r0=%08x\n", i, threads[i].ready, threads[i].finished,
              threads[i].regs[15], threads[i].regs[14], threads[i].regs[13], threads[i].regs[0]);
  }
  if (stop_reason.rfind("memory read fault", 0) == 0 && last_imp.size()) log += "fault inside import " + last_imp + "\n";
  if (!objc_trace.empty()) {
    log += "\nMessage trace (" + std::to_string(objc_trace.size()) + " dispatched, capped):\n";
    for (size_t i = 0; i < objc_trace.size(); i++) log += "  " + std::to_string(i) + ". " + objc_trace[i] + "\n";
  }
  if (!recent_calls.empty()) {
    log += "Last calls: ";
    size_t from = recent_calls.size() > 10 ? recent_calls.size() - 10 : 0;
    for (size_t i = from; i < recent_calls.size(); i++) log += recent_calls[i] + (i + 1 < recent_calls.size() ? ", " : "");
    log += "\n";
  }
  if (!objc_missed.empty()) {
    log += "\nObjective-C messages not implemented yet (" + std::to_string(objc_missed.size()) + " unique):\n";
    for (size_t i = 0; i < objc_missed.size() && i < 60; i++) log += "  [" + objc_missed[i] + "]\n";
    if (objc_missed.size() > 60) log += "  ... and " + std::to_string(objc_missed.size() - 60) + " more\n";
  }
  return log;
}

// ------------------------------------------------------------------ live session

// Boots the game and stops inside UIApplicationMain, just after the launch and
// the timer setup. The app then calls step_frame() at its own pace.
bool Core::start_session(const std::string& path, uint64_t max_insns) {
  session_mode = true;
  session_ready = false;
  run_report(path, max_insns);   // stops when UIApplicationMain returns
  return session_ready && !exited;
}

bool Core::step_frame() {
  if (!session_ready || exited) return false;
  bool ok = run_frame();
  render_ui();
  ui_frames++;
  return ok;
}

// AudioQueue calls a callback for each buffer it has played, so the game can
// hand in the next piece of a stream. Run the ones that are due now.
void Core::run_audio_callbacks() {
  if (audio_done.empty()) return;
  uint64_t now = audio.mixed_frames();
  std::vector<AudioDone> due;
  for (size_t i = 0; i < audio_done.size();) {
    if (audio_done[i].due <= now) { due.push_back(audio_done[i]); audio_done.erase(audio_done.begin() + i); }
    else i++;
  }
  for (auto& d : due) call_guest(d.cb, { d.user, d.queue, d.buffer });
}

// Touches wait in a queue, in arrival order, for the end of the next frame.
// The frame number is filled in when the frame delivers them.
void Core::post_touch(float x, float y) {
  touch_queue.push_back({0, x, y, 0});   // a tap: press and release in the next frame
  touch_queue.push_back({0, x, y, 2});
}

void Core::post_touch_down(float x, float y) {
  touch_queue.push_back({0, x, y, 0});
}

void Core::post_touch_move(float x, float y) {
  touch_queue.push_back({0, x, y, 1});
}

void Core::post_touch_up(float x, float y) {
  touch_queue.push_back({0, x, y, 2});
}

std::string Core::session_report() {
  std::string r = log;
  r += "\nRun result: live session, " + std::to_string(frames_run) + " frame(s)\n";
  r += "Instructions executed: " + std::to_string(cpu.icount) + ", HLE calls: " + std::to_string(hle_calls) + "\n";
  r += "GL draws: " + std::to_string(gl_draws) + ", texImage2D: " + std::to_string(gl_teximgs) + "\n";
  r += "Audio: " + audio.stats() + "\n";
  r += "Frames composed: " + std::to_string(ui_frames) + "\n";
  r += "Screen: " + std::to_string(ui_fb_w) + "x" + std::to_string(ui_fb_h);
  if (gl_ctx) r += ", GL framebuffer: " + std::to_string(gl_ctx->fb_w) + "x" + std::to_string(gl_ctx->fb_h) +
                   ", picture turn: " + std::to_string(present_rotation());
  r += "\n";
  r += "Touches: " + std::to_string(touch_count[0]) + " down, " + std::to_string(touch_count[1]) +
       " move, " + std::to_string(touch_count[2]) + " up";
  if (touch_count[0] + touch_count[1] + touch_count[2] > 0)
    r += "; last at " + std::to_string((int)(touch_report_x + 0.5f)) + "," + std::to_string((int)(touch_report_y + 0.5f)) +
         " -> " + (touch_report_to.empty() ? std::string("no view") : touch_report_to);
  r += "\n";
  r += std::string("Force run: ") + (force_run ? "on (unimplemented calls return nil)" : "off") + "\n";
  if (!objc_missed.empty()) {
    r += "\nCalls not implemented yet (" + std::to_string(objc_missed.size()) + " unique):\n";
    for (size_t i = 0; i < objc_missed.size() && i < 60; i++) r += "  [" + objc_missed[i] + "]\n";
  }
  return r;
}

// ------------------------------------------------------------------ Objective-C runtime

float Core::oargf(int i) {
  float f = bits_to_float(oarg(i));
  // ASTRAL_NAN=1 names the calls that hand the HLE a NaN or infinite float.
  static const bool env_nan = getenv("ASTRAL_NAN") != nullptr;
  if (env_nan && (std::isnan(f) || std::isinf(f)))
    log += "\n[NaN] float arg " + std::to_string(i) + " in " + (recent_calls.empty() ? std::string("?") : recent_calls.back());
  return f;
}

bool Core::apply_section_relocs() {
  const auto& f = file_bytes_;
  size_t base = info.slice_off;
  size_t applied = 0;
  for (auto& sec : info.secs) {
    if (!sec.nreloc || sec.type() == 1) continue;   // skip zero-fill sections
    for (uint32_t i = 0; i < sec.nreloc; i++) {
      size_t ro = base + sec.reloff + i * 8;
      if (ro + 8 > f.size()) break;
      uint32_t w0 = (uint32_t)f[ro] | ((uint32_t)f[ro + 1] << 8) | ((uint32_t)f[ro + 2] << 16) | ((uint32_t)f[ro + 3] << 24);
      uint32_t w1 = (uint32_t)f[ro + 4] | ((uint32_t)f[ro + 5] << 8) | ((uint32_t)f[ro + 6] << 16) | ((uint32_t)f[ro + 7] << 24);
      bool scattered = w0 & 0x80000000u;
      uint32_t raddr, rsym, rtype, rlen, rvalue = 0;
      bool rextern, rpcrel;
      if (scattered) { raddr = w0 & 0xFFFFFFu; rtype = (w0 >> 28) & 0xF; rlen = (w0 >> 29) & 3; rvalue = w1; rextern = false; rpcrel = (w0 >> 30) & 1; rsym = 0; }
      else { raddr = (uint32_t)(int32_t)w0; rsym = w1 & 0xFFFFFFu; rpcrel = (w1 >> 24) & 1; rlen = (w1 >> 25) & 3; rextern = (w1 >> 27) & 1; rtype = (w1 >> 28) & 0xF; }
      if (rtype == 1) continue;   // PAIR
      if (rlen != 2) continue;    // only 4-byte relocations
      uint32_t target = sec.addr + raddr;
      uint32_t value = 0;
      if (rtype == 2) { i++; value = mem.read32(target); }   // LOCAL_SECTDIFF: existing content is the addend
      else if (rextern) {
        if (rsym >= info.syms.size()) continue;
        value = symbol_addr(info.syms[rsym].name);
      } else {
        if (rsym >= info.syms.size()) continue;
        value = info.syms[rsym].value;
      }
      if (scattered) value += rvalue;
      if (rpcrel) value -= target + 4;
      mem.write32(target, value);
      applied++;
    }
  }
  if (applied) log += "Applied " + std::to_string(applied) + " section relocations\n";
  return true;
}

}  // namespace astral
