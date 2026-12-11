// AstralHLE core: HLE for UIApplication, the simulated run loop and UIKit objects.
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

static std::string g_watch_buf;   // separate buffer for the state-write watch (never point it at Core::log)

// One event-loop frame: fire the scheduled timers, then deliver touches and
// sample the watched outlets. The same body runs in the report (a fixed number
// of frames) and in a live session (one frame per call from the app).
bool Core::run_frame() {
  // The app keeps this log for its report. Cap it: the state watch writes many
  // lines, and a long session must not grow the log without limit.
  const size_t kLogCap = 512u * 1024u;
  auto note = [&](const std::string& s) { if (log.size() < kLogCap) log += s; };
  std::vector<uint32_t> timers = ns_timers;
  std::vector<uint32_t> keep;
  // One frame is one 1/frame_hz step of emulated time. A timer fires only when
  // its own interval has passed, so every game keeps the speed it was made for.
  emu_time += 1.0 / (frame_hz ? frame_hz : 60);
  for (uint32_t t : timers) {
    uint32_t target = mem.read32(t + 8);
    std::string sel = mem.cstring(mem.read32(t + 12), 120);
    if (!target || sel.empty()) continue;
    const bool repeats = mem.read32(t + 20) != 0;
    // How many times this timer is due in this frame. At a low frame rate a fast
    // timer fires more than once, so the game keeps the speed it was made for.
    int fires = 1;
    auto pi = timer_period_.find(t);
    if (pi != timer_period_.end() && pi->second > 0.001) {
      auto ni = timer_next_.find(t);
      double next = ni == timer_next_.end() ? emu_time : ni->second;
      if (emu_time + 1e-6 < next) { if (repeats) keep.push_back(t); continue; }   // not yet
      fires = 0;
      while (emu_time + 1e-6 >= next && fires < 4) { next += pi->second; fires++; }
      timer_next_[t] = next;
    }
    if (frames_run < 20 || (state_watch && (frames_run % 10) == 0)) {
      char db[200]; snprintf(db, sizeof db, "\n[dbg] frame %u state=%u flag=%u sel='%s'", frames_run,
                             state_addr ? mem.read32(state_addr) : 0,
                             sound_flag_addr ? mem.read32(sound_flag_addr) : 0, sel.c_str());
      note(db);
    }
    for (int f = 0; f < fires; f++) {
      objc_call(target, sel, { t });
      if (g_watch_log && !g_watch_log->empty()) { note(*g_watch_log); g_watch_log->clear(); }
      if (exited) break;
    }
    if (repeats) keep.push_back(t);   // one-shot timers are removed
    if (exited) break;
  }
  ns_timers = keep;
  if (shot_frame >= 0 && (int)frames_run == shot_frame) {
    if (gl_dump_png(*this, shot_path.c_str())) log += "\n[screenshot] wrote " + shot_path + " at frame " + std::to_string(frames_run);
    else log += "\n[screenshot] FAILED writing " + shot_path;
  }
  if (shot2_frame >= 0 && (int)frames_run == shot2_frame) {
    if (save_ui_png(shot2_path)) log += "\n[screenshot] wrote " + shot2_path + " at frame " + std::to_string(frames_run);
    else log += "\n[screenshot] FAILED writing " + shot2_path;
  }
  frames_run++;
  if (audio_queue_started && sound_flag_addr && (int)frames_run >= (int)audio_flag_delay
      && mem.read32(sound_flag_addr) == 0) {
    mem.write32(sound_flag_addr, 1);   // sound engine is up: let the game proceed past loading
    note("\n[dbg] sound flag set at frame " + std::to_string(frames_run));
  }
  // Synthetic touches: a press can stay down for many frames, so the game can
  // drag. Each event carries a phase: 0 = down, 1 = move, 2 = up.
  std::vector<TouchEvent> evs;
  for (auto& ev : touch_events)
    if (ev.frame == frames_run) evs.push_back(ev);
  if (touch_down_pending) { evs.push_back({frames_run, touch_x, touch_y, 0}); touch_down_pending = false; touch_down = true; }
  if (touch_moved) { evs.push_back({frames_run, touch_x, touch_y, 1}); touch_moved = false; }
  if (touch_up_pending) { evs.push_back({frames_run, touch_x, touch_y, 2}); touch_up_pending = false; touch_down = false; }
  // Games without a view controller route touches to the application delegate
  // (it is the first responder of the window's responder chain).
  auto class_of = [&](uint32_t o) {
    std::string s = objc_class_name_at(mem.read32(o));
    if (s.empty()) { auto it = objc_obj_class.find(o); if (it != objc_obj_class.end()) s = it->second; }
    return s;
  };
  uint32_t vc = 0;
  std::string vcls;
  if (!evs.empty()) {
    std::vector<uint32_t> cands;
    for (auto& kv : objc_obj_class)
      if (kv.second == "EAGLView") cands.push_back(kv.first);   // the GL view handles touches itself
    cands.push_back(last_view_controller);
    cands.push_back(ui_delegate);
    cands.push_back(ui_window);
    for (uint32_t cand : cands) {
      if (!cand) continue;
      std::string s = class_of(cand);
      if (!s.empty() && objc_responds_to(s, "touchesBegan:withEvent:")) { vc = cand; vcls = s; break; }
    }
  }
  if (vc) {
    for (auto& e : evs) {
      // Previous sample of the same finger. A new press starts still (no
      // movement), a move reports where the finger was on the last frame.
      touch_prev_x = touch_x; touch_prev_y = touch_y;
      if (e.phase == 0) { touch_prev_x = e.x; touch_prev_y = e.y; touch_tap_count = 1; }
      touch_x = e.x; touch_y = e.y;
      touch_phase = e.phase == 0 ? 1 : e.phase == 1 ? 2 : 3;   // UITouchPhaseBegan/Moved/Ended
      uint32_t tx = objc_new_object("UITouch", 12);
      mem.write32(tx + 4, float_to_bits(e.x));
      mem.write32(tx + 8, float_to_bits(e.y));
      uint32_t ts = objc_new_object("NSSet", 8);
      mem.write32(ts + 4, tx);
      touch_ui_obj = tx; touch_set_obj = ts;
      uint32_t ev = objc_new_object("UIEvent", 8);   // the game reads [event allTouches]
      const char* sel = e.phase == 0 ? "touchesBegan:withEvent:"
                      : e.phase == 1 ? "touchesMoved:withEvent:" : "touchesEnded:withEvent:";
      if (objc_responds_to(vcls, sel)) objc_call(vc, sel, { ts, ev });
      if (exited) break;
    }
    note("\n[dbg] touch events at frame " + std::to_string(frames_run) + " to " + vcls);
  }
  // sample watched outlets (ball, paddle) every 30 frames
  if ((frames_run % 30) == 0) {
    for (auto& kv : watch_objs) {
      uint32_t o = kv.second;
      float x = f32b(mem.read32(o + 4)) + f32b(mem.read32(o + 12)) / 2;
      float y = f32b(mem.read32(o + 8)) + f32b(mem.read32(o + 16)) / 2;
      watch_tracks[kv.first].push_back({x, y});
    }
  }
  return !exited;
}

void install_objc_hle_ui(Fwd& F) {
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
    uint32_t del = 0;
    if (!dname.empty()) {
      uint32_t dcls = c.objc_class_addr(dname);
      del = c.objc_call(dcls, "alloc");
      c.log += "\n[dbg] delegate class '" + dname + "' alloc -> " + std::to_string(del);
      del = c.objc_call(del, "init");
      c.log += "\n[dbg] init -> " + std::to_string(del);
      c.ui_delegate = del;
    }
    // iOS loads the main nib (NSMainNibFile) before -applicationDidFinishLaunching: it
    // builds the window, the view controllers and the delegate's outlets.
    if (del && !c.main_nib.empty()) {
      std::string dir = c.bundle_dir.empty() ? c.game_dir : c.bundle_dir;
      if (!dir.empty()) {
        uint32_t win = 0;
        std::string path = dir + "/" + c.main_nib + ".nib";
        if (load_nib(c, path, del, nullptr, dname, &win)) {
          if (win) c.ui_window = win;
          c.log += "\n[nib] main nib " + c.main_nib + " loaded" + (win ? " window " + std::to_string(win) : std::string(" (no window)"));
        } else c.log += "\n[nib] main nib " + c.main_nib + " not loaded";
      }
    }
    if (!c.ui_window) {
      c.ui_window = c.objc_new_object("UIWindow");
      set_rect(c, c.ui_window, 0, 0, 320, 480);
      c.mem.write32(c.ui_window + 20, b32(1.0f));
    }
    // Real UIKit lays out the views when the window becomes visible, before the
    // first draw. EAGLView builds its GL framebuffer and reads the drawable size
    // in -layoutSubviews, so -startDrawing gets a zero size without this pass.
    c.layout_guest_views();
    if (del) {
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
    if (c.session_mode) {
      c.session_ready = true;
      c.stop_after_hle = true;
      c.stop_reason = "session ready";
      return;
    }
    while (c.frames_run < c.runloop_frames && !c.exited && c.run_frame()) {}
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
  // The real UIView geometry, hierarchy and hidden/alpha state live in uikit.cpp.
  // Do not register no-op versions here: a later entry would overwrite them and
  // the compositor would ignore -setFrame:, -setHidden: and -addSubview:.
  // A nib stores its window hidden. This call shows it and makes it the screen the core composes.
  F["UIWindow|makeKeyAndVisible"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    c.ui_window = self;
    c.mem.write32(self + 24, 0);
    c.mem.write32(self + 20, b32(1.0f));
    c.ret(0);
  };
  F["UIApplication|keyWindow"] = [](Core& c) { c.ret(c.ui_window); };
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
  F["EAGLContext|renderbufferStorage:fromDrawable:"] = [](Core& c) {
    // The drawable is the window-sized CAEAGLLayer. Give the software GL
    // framebuffer the screen size, because the game asks for it next through
    // glGetRenderbufferParameterivOES and stores it as its view size.
    if (c.gl_ctx) c.gl_ctx->resize_fb(c.ui_fb_w, c.ui_fb_h);
    c.ret(1);
  };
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

}

}  // namespace astral
