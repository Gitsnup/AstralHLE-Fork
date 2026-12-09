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

}

}  // namespace astral
