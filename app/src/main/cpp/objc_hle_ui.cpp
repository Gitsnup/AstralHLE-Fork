// AstralHLE core: HLE for UIApplication, the simulated run loop and UIKit objects.
#include "core.h"
#include "objc_internal.h"
#include "gles.h"
#include "uikit_detail.h"
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <string>
#include <vector>

namespace astral {

static std::string g_watch_buf;   // separate buffer for the state-write watch (never point it at Core::log)

// ---- guest threads -------------------------------------------------------
// A game often starts its engine on a second thread and draws there, while the
// main thread only handles UIKit. We give that thread its own guest stack and
// run a slice of it on every frame, which is how a real run loop gives every
// thread a turn.
void Core::start_guest_thread(uint32_t receiver, uint32_t sel, uint32_t arg, uint32_t tag) {
  if (!receiver || !sel) return;
  const uint32_t kStack = 512u * 1024u;
  GuestThread th;
  th.tag = tag;
  th.stack = guest_alloc(kStack);
  if (!th.stack) { log += "\n[dbg] thread stack allocation failed"; return; }
  Cpu saved = cpu;
  const uint32_t saved_base = objc_arg_base, saved_dest = objc_stret_dest;
  for (int i = 0; i < 16; i++) cpu.r[i] = 0;
  objc_arg_base = 2;
  objc_stret_dest = 0;
  cpu.r[0] = receiver;
  cpu.r[1] = sel;
  cpu.r[2] = arg;
  cpu.r[13] = th.stack + kStack - 64;
  cpu.r[14] = RET_SENTINEL;
  cpu.thumb = false;
  int r = objc_send(receiver, sel);
  stop_after_hle = false;
  stop_reason.clear();
  if (r == 2) {
    for (int i = 0; i < 16; i++) th.regs[i] = cpu.r[i];
    th.thumb = cpu.thumb;
    th.ready = true;
    threads.push_back(th);
    char tb[80]; snprintf(tb, sizeof tb, "\n[dbg] started guest thread at 0x%08x", th.regs[15]); log += tb;
  }
  objc_arg_base = saved_base;
  objc_stret_dest = saved_dest;
  cpu = saved;
}

void Core::start_guest_function(uint32_t fn, uint32_t arg) {
  if (!fn) return;
  const uint32_t kStack = 512u * 1024u;
  GuestThread th;
  th.stack = guest_alloc(kStack);
  if (!th.stack) return;
  for (int i = 0; i < 16; i++) th.regs[i] = 0;
  th.regs[0] = arg;
  th.regs[13] = th.stack + kStack - 64;
  th.regs[14] = RET_SENTINEL;
  th.regs[15] = fn & ~1u;
  th.thumb = (fn & 1) != 0;
  th.ready = true;
  threads.push_back(th);
  char tb[80]; snprintf(tb, sizeof tb, "\n[dbg] started guest function thread at 0x%08x", fn & ~1u); log += tb;
}

// One slice per thread per frame. A thread that returns ends; one that runs out
// of its slice keeps its registers and continues next frame.
bool Core::thread_tick() {
  for (size_t ti = 0; ti < threads.size(); ti++) {
    GuestThread& th = threads[ti];
    if (!th.ready || th.finished) continue;
    // A thread that yielded (sched_yield) already took its turn in this frame.
    // A second pass is only for a thread that waits for main-thread work; an
    // engine loop that posts its update and yields would otherwise run the
    // game twice per frame and do each frame's work twice.
    if (th.yielded_frame == frames_run) continue;
    thread_index = (uint32_t)ti;
    eh_thread_key = (uint32_t)ti + 1;   // this stack's own exception chain
    Cpu saved = cpu;
    const uint32_t saved_base = objc_arg_base, saved_dest = objc_stret_dest;
    for (int i = 0; i < 16; i++) cpu.r[i] = th.regs[i];
    cpu.thumb = th.thumb;
    objc_arg_base = 2;
    objc_stret_dest = 0;
    thread_running = true;
    thread_end = false;
    const uint64_t slice_start = cpu.icount;
    Stop s = pump(cpu.icount + thread_slice);   // an absolute count: a slice, not the nest
    const uint64_t ran = cpu.icount - slice_start;
    thread_running = false;
    for (int i = 0; i < 16; i++) th.regs[i] = cpu.r[i];
    th.thumb = cpu.thumb;
    if (s == Stop::Returned || thread_end) { th.finished = true; th.ready = false; }
    thread_end = false;
    thread_yield = false;
    (void)s;
    stop_after_hle = false;
    if (s != Stop::Returned) stop_reason.clear();
    objc_arg_base = saved_base;
    objc_stret_dest = saved_dest;
    cpu = saved;
    cpu.icount = saved.icount + ran;         // the thread's work counts for the run too
    eh_thread_key = 0;                       // back on the frame loop's stack
    if (exited) return false;
  }
  return true;
}

// One event-loop frame: fire the scheduled timers, then deliver touches and
// sample the watched outlets. The same body runs in the report (a fixed number
// of frames) and in a live session (one frame per call from the app).
bool Core::run_frame() {
  // The app keeps this log for its report. Cap it: the state watch writes many
  // lines, and a long session must not grow the log without limit.
  const size_t kLogCap = 512u * 1024u;
  auto note = [&](const std::string& s) { if (log.size() < kLogCap) log += s; };
  // One frame of the clock, one frame of sound. The guest never waits for the
  // device; the app drains the mixed stream from its own thread.
  if (frame_hz) audio.mix(AudioEngine::kRate / frame_hz);
  run_audio_callbacks();
  std::vector<uint32_t> timers = ns_timers;
  std::vector<uint32_t> keep;
  // One frame is one 1/frame_hz step of emulated time. A timer fires only when
  // its own interval has passed, so every game keeps the speed it was made for.
  // ASTRAL_CLOCKSCALE makes the emulated clock run faster than the frames. It
  // is a diagnostic: it shows whether a game that seems stuck is only waiting
  // for its own clock.
  static const double clock_scale = getenv("ASTRAL_CLOCKSCALE") ? atof(getenv("ASTRAL_CLOCKSCALE")) : 1.0;
  emu_time += clock_scale / (frame_hz ? frame_hz : 60);
  // A thread that waits for the main thread must see that work in the same
  // frame, or it only ever spins: two passes at most, so a frame stays short.
  for (int pass = 0; pass < 2; pass++) {
    if (!thread_tick()) return false;
    if (main_queue.empty()) break;
    // Work that a thread handed to the main thread runs here.
    std::vector<MainCall> q;
    q.swap(main_queue);
    frame_call = true;
    for (auto& mc : q) {
      objc_call(mc.target, mem.cstring(mc.sel, 120), { mc.arg });
      if (exited) break;
    }
    frame_call = false;
    if (exited) break;
  }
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
  // A game can start a timer from inside another timer's callback, as CTR does
  // when it hands the loop to a new controller. Keep those: replacing the list
  // with the old snapshot lost them, and the game then never updated again.
  std::vector<uint32_t> added;
  for (uint32_t t : ns_timers)
    if (std::find(timers.begin(), timers.end(), t) == timers.end()) added.push_back(t);
  ns_timers = keep;
  ns_timers.insert(ns_timers.end(), added.begin(), added.end());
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
  // A notification a stub asked for on this frame (a movie that finished).
  for (size_t i = 0; i < pending_notifs.size();) {
    if ((int)frames_run >= pending_notifs[i].frame) {
      PendingNotif n = pending_notifs[i];
      pending_notifs.erase(pending_notifs.begin() + i);
      post_notification(n.name, n.object, n.to_all);
      if (exited) return false;
    } else {
      i++;
    }
  }
  // One finished UIView animation per frame, like a did-stop callback. The
  // method gets the name, an NSNumber YES and the context from beginAnimations.
  if (!anim_done.empty()) {
    auto a = anim_done.front();
    anim_done.erase(anim_done.begin());
    uint32_t name = nsstring(*this, a.name), yes = objc_new_object("NSNumber", 8);
    mem.write32(yes + 4, 1);
    objc_call(a.del, a.sel, { name, yes, a.ctx });
    if (exited) return false;
  }
  // Synthetic touches: a press can stay down for many frames, so the game can
  // drag. Each event carries a phase: 0 = down, 1 = move, 2 = up.
  std::vector<TouchEvent> evs;
  for (auto& ev : touch_events)
    if (ev.frame == frames_run) evs.push_back(ev);
  if (touch_down_pending) { evs.push_back({frames_run, touch_x, touch_y, 0}); touch_down_pending = false; touch_down = true; }
  if (touch_moved) { evs.push_back({frames_run, touch_x, touch_y, 1}); touch_moved = false; }
  if (touch_up_pending) { evs.push_back({frames_run, touch_x, touch_y, 2}); touch_up_pending = false; touch_down = false; }
  // Old landscape apps draw into a portrait window and the core turns that
  // picture for the screen. A touch arrives in screen coordinates; turn it
  // back so the game gets the window coordinates its views are laid out in.
  int present_rot = present_rotation();
  if (present_rot && !evs.empty()) {
    const float sw = (float)ui_fb_w, sh = (float)ui_fb_h;
    const float fw = gl_ctx ? (float)gl_ctx->fb_w : sh, fh = gl_ctx ? (float)gl_ctx->fb_h : sw;
    for (auto& e : evs) {
      float x = e.x, y = e.y;
      if (x < 0) x = 0;
      if (x >= sw) x = sw - 1;
      if (y < 0) y = 0;
      if (y >= sh) y = sh - 1;
      if (present_rot == 1) {   // screen is the window turned 90 degrees counter-clockwise
        e.x = (fw - 1) - y * fw / sh;
        e.y = x * fh / sw;
      } else {                  // turned clockwise
        e.x = y * fw / sh;
        e.y = (fh - 1) - x * fh / sw;
      }
    }
  }
  // Tally the events for the report (the last one in window coordinates).
  for (auto& e : evs) {
    touch_count[e.phase == 0 ? 0 : e.phase == 1 ? 1 : 2]++;
    touch_report_x = e.x; touch_report_y = e.y;
    touch_report_to.clear();
  }
  // A press on a stored UIControl action runs it first: buttons in a message
  // box are UIKit views over a GL view, and the GL view would take the tap.
  for (auto& e : evs) {
    if (e.phase != 0) continue;
    tap_controls(e.x, e.y);
    if (exited) break;
  }
  if (exited) return false;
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
    // The view under the finger takes the touch first, as UIKit does. A game's
    // own GL view gets its touches this way whatever its class is called.
    if (ui_window) {
      uint32_t hit = view_hit_test(ui_window, evs[0].x, evs[0].y);
      for (int hop = 0; hop < 8 && hit; hop++) {
        cands.push_back(hit);
        auto sup = view_superview.find(hit);
        if (sup == view_superview.end()) break;
        hit = sup->second;
      }
    }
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
      // The same UITouch object for the whole press: UIKit hands the began,
      // moved and ended callbacks the same one, and a game that keeps it in a
      // table to find the release needs that to be true here too.
      if (e.phase == 0 || !touch_obj) touch_obj = objc_new_object("UITouch", 12);
      uint32_t tx = touch_obj;
      mem.write32(tx + 4, float_to_bits(e.x));
      mem.write32(tx + 8, float_to_bits(e.y));
      touch_view = vc;
      // The set of touches, in the same shape as our arrays (count then a
      // pointer to the objects), because a game walks it with fast
      // enumeration: [touches countByEnumeratingWithState:objects:count:].
      uint32_t ts = objc_new_object("NSSet", 8);
      uint32_t slot = guest_alloc(4);
      mem.write32(slot, tx);
      mem.write32(ts + 4, 1);
      mem.write32(ts + 8, slot);
      touch_ui_obj = tx; touch_set_obj = ts;
      uint32_t ev = objc_new_object("UIEvent", 8);   // the game reads [event allTouches]
      const char* sel = e.phase == 0 ? "touchesBegan:withEvent:"
                      : e.phase == 1 ? "touchesMoved:withEvent:" : "touchesEnded:withEvent:";
      bool takes = objc_responds_to(vcls, sel);
      if (takes) { touch_report_to = vcls; objc_call(vc, sel, { ts, ev }); }
      if (getenv("ASTRAL_TOUCHDBG"))
        note("\n[dbg] touch " + std::string(sel) + " at " + std::to_string((int)e.x) + "," + std::to_string((int)e.y) +
             " to " + vcls + (takes ? " (sent)" : " (no method)"));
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
        std::string path;
        if (!nib_path(c, c.main_nib, path)) path = dir + "/" + c.main_nib + ".nib";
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
    // A landscape app that never asked UIKit to turn its window through
    // -[UIApplication setStatusBarOrientation:] lays out in the landscape
    // interface. Its window and the views that fill the screen get that size
    // now, before the first frame, so a game that builds its view from the
    // screen bounds draws a landscape picture straight into a landscape window.
    if (c.ui_fb_w > c.ui_fb_h && !c.ui_self_turned) c.make_window_landscape();
    if (c.state_addr) c.log += "\n[dbg] post-launch state=" + std::to_string(c.mem.read32(c.state_addr)) + " flag=" + std::to_string(c.mem.read32(c.sound_flag_addr));
    if (c.state_addr) c.log += "\n[dbg] post-launch state=" + std::to_string(c.mem.read32(c.state_addr)) + " flag=" + std::to_string(c.mem.read32(c.sound_flag_addr));
    if (c.state_addr) { g_watch_addr = c.state_watch ? c.state_watch : c.state_addr; g_watch_log = &g_watch_buf; g_watch_buf.clear(); }
    c.log += std::string("\n[dbg] watch armed=") + (g_watch_addr ? "yes" : "no");   // arm the watch before the first frame    // ---- run loop: fire scheduled NSTimers (the game loop) frame by frame.
    // A game can also drive itself from a thread it started, with no timer.
    if (c.ns_timers.empty() && c.threads.empty()) {
      c.stop_after_hle = true;
      // The launch may already have stopped the run (an exception, a missing
      // call). That reason is the useful one, so keep it.
      if (c.stop_reason.empty()) c.stop_reason = "Reached the UIApplication event loop (no timers scheduled)";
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
  // ---- NSThread: the engine thread runs on our frame loop
  F["NSThread|alloc"] = [](Core& c) { c.ret(c.objc_new_object("NSThread", 24)); };
  F["NSThread|init"] = [](Core& c) { c.ret(c.cpu.r[0]); };
  F["NSThread|initWithTarget:selector:object:"] = [](Core& c) {
    uint32_t o = c.cpu.r[0];
    c.mem.write32(o + 8, c.oarg(0));    // target
    c.mem.write32(o + 12, c.oarg(1));   // selector
    c.mem.write32(o + 16, c.oarg(2));   // argument
    c.ret(o);
  };
  F["NSThread|start"] = [](Core& c) {
    uint32_t o = c.cpu.r[0];
    c.start_guest_thread(c.mem.read32(o + 8), c.mem.read32(o + 12), c.mem.read32(o + 16));
    c.ret(0);
  };
  F["NSThread|detachNewThreadSelector:toTarget:withObject:"] = [](Core& c) {
    c.start_guest_thread(c.oarg(1), c.oarg(0), c.oarg(2));
    c.ret(0);
  };
  F["NSObject|performSelectorOnMainThread:withObject:waitUntilDone:"] = [](Core& c) {
    // A game posts its main loop this way from its engine thread. Run it as its
    // own guest thread, so it can give the frame back when it presents, and
    // drop a repeat while that loop is already running.
    const uint32_t target = c.cpu.r[0], sel = c.oarg(0), arg = c.oarg(1);
    // One step of the game's loop per frame: a post that is already waiting is
    // dropped, so a fast engine loop cannot pile up work.
    for (auto& mc : c.main_queue)
      if (mc.sel == sel) { c.ret(0); return; }
    c.main_queue.push_back({ target, sel, arg });
    c.ret(0);
  };
  F["NSObject|performSelectorOnMainThread:withObject:waitUntilDone:modes:"] = F["NSObject|performSelectorOnMainThread:withObject:waitUntilDone:"];
  // The frame loop is the main thread; a guest thread we started is not.
  F["NSThread|isMainThread"] = [](Core& c) {
    uint32_t v = c.thread_running ? 0 : 1;
    if (getenv("ASTRAL_SELDBG")) {
      static int n = 0;
      if (++n <= 20) fprintf(stderr, "isMainThread self=%08x -> %u (thread=%d idx=%u)\n", c.cpu.r[0], v, (int)c.thread_running, c.thread_index);
    }
    c.ret(v);
  };
  F["NSThread|isMultiThreaded"] = [](Core& c) { c.ret(1); };
  // The same thread must give the same object: the engine compares the two.
  F["NSThread|currentThread"] = [](Core& c) {
    if (getenv("ASTRAL_SELDBG")) {
      static int n = 0;
      if (++n <= 6) {
        uint32_t pc = c.cpu.r[15] & ~1u, lr = c.cpu.r[14] & ~1u, fp = c.cpu.r[11];
        fprintf(stderr, "currentThread pc=%08x lr=%08x self=%08x thread=%d %s\n", pc, lr, c.cpu.r[0], (int)c.thread_running, c.symbol_near(lr).c_str());
        for (int i = 0; i < 6 && fp >= 0x1000 && fp < 0xfff00000u; i++) {
          uint32_t nfp = c.mem.read32(fp), ret = c.mem.read32(fp + 4);
          fprintf(stderr, "   frame %d ret=%08x %s\n", i, ret & ~1u, c.symbol_near(ret & ~1u).c_str());
          if (nfp <= fp) break;
          fp = nfp;
        }
      }
    }
    if (c.thread_running && c.thread_index < c.threads.size()) {
      uint32_t& o = c.threads[c.thread_index].obj;
      if (!o) o = c.objc_new_object("NSThread", 24);
      c.ret(o);
      return;
    }
    if (!c.ns_main_thread) c.ns_main_thread = c.objc_new_object("NSThread", 24);
    c.ret(c.ns_main_thread);
  };
  F["NSThread|mainThread"] = [](Core& c) {
    if (!c.ns_main_thread) c.ns_main_thread = c.objc_new_object("NSThread", 24);
    c.ret(c.ns_main_thread);
  };
  F["NSThread|sleepForTimeInterval:"] = [](Core& c) { c.ret(0); };
  F["NSThread|sleepUntilDate:"] = [](Core& c) { c.ret(0); };
  F["NSThread|sleepForTimeInterval:"] = [](Core& c) { c.ret(0); };   // the slice paces it
  F["NSThread|sleepUntilDate:"] = [](Core& c) { c.ret(0); };
  F["NSThread|isExecuting"] = [](Core& c) { c.ret(1); };
  F["NSThread|isFinished"] = [](Core& c) { c.ret(0); };
  F["NSThread|setName:"] = [](Core& c) { c.ret(0); };
  F["NSThread|name"] = [](Core& c) { c.ret(0); };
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
  F["UIApplication|setStatusBarOrientation:"] = [](Core& c) {
    int o = (int)c.oarg(0);   // the first argument, not self in r0
    c.ui_status_bar_orientation = o;
    // A landscape game that sets a landscape status bar orientation during its
    // launch wants the old pre-iOS 8 window: a portrait window that UIKit turns
    // for the screen, with the picture and the taps turned with it. Keep its
    // portrait layout; the launch then leaves its window alone.
    if ((o == 3 || o == 4) && c.ui_fb_w > c.ui_fb_h && c.frames_run == 0 && c.gl_draws == 0) c.ui_self_turned = true;
    c.ret(0);
  };
  F["UIApplication|setStatusBarOrientation:animated:"] = F["UIApplication|setStatusBarOrientation:"];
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
    // The drawable is the CAEAGLLayer of the EAGL view. Its size is the view's
    // frame, as on the device: an old landscape app has a portrait 320x480
    // window even though the screen around it is landscape. A game reads this
    // size back through glGetRenderbufferParameterivOES. Without a view to
    // ask, keep the size the session composes at.
    uint32_t drawable = c.oarg(1);
    bool sized = false;
    if (c.gl_ctx && drawable) {
      for (auto& kv : c.objc_obj_payload) {
        if (kv.second != drawable) continue;
        float w = uikit_detail::fbits(c.mem.read32(kv.first + 12));
        float h = uikit_detail::fbits(c.mem.read32(kv.first + 16));
        if (w >= 1 && h >= 1 && w <= 4096 && h <= 4096) {
          c.gl_ctx->resize_fb((uint32_t)w, (uint32_t)h);
          sized = true;
          break;
        }
      }
    }
    if (c.gl_ctx && !sized) c.gl_ctx->resize_fb(c.ui_fb_w, c.ui_fb_h);
    c.ret(1);
  };
  // One presented frame is one emulated frame: an engine thread that draws
  // here gives the frame back to us, so it runs at the pace of the game, not
  // as fast as the host can go.
  F["EAGLContext|presentRenderbuffer:"] = [](Core& c) {
    // A thread that presents gives the rest of its slice back. A call the frame
    // loop runs for a thread must run to its end: cutting it there would leave
    // the game's own method half done and its stack frame abandoned.
    if (c.thread_running) { c.thread_yield = true; c.stop_after_hle = true; }
    c.ret(1);
  };

  // ---- NSNumber
  F["NSNumber|numberWithBool:"] = [](Core& c) { uint32_t o = c.objc_new_object("NSNumber", 8); c.mem.write32(o + 4, c.oarg(0) ? 1 : 0); c.ret(o); };
  F["NSNumber|numberWithInt:"] = [](Core& c) { uint32_t o = c.objc_new_object("NSNumber", 8); c.mem.write32(o + 4, c.oarg(0)); c.ret(o); };
  F["NSNumber|numberWithUnsignedInt:"] = F["NSNumber|numberWithInt:"];
  F["NSNumber|numberWithFloat:"] = [](Core& c) { uint32_t o = c.objc_new_object("NSNumber", 8); c.mem.write32(o + 4, c.oarg(0)); c.ret(o); };
  F["NSNumber|numberWithDouble:"] = [](Core& c) { uint32_t o = c.objc_new_object("NSNumber", 8); c.mem.write32(o + 4, c.oarg(0)); c.ret(o); };
  // A JSON parser reads every number as NSDecimalNumber. This store keeps the
  // value where NSNumber's readers look for it, as a float.
  F["NSDecimalNumber|decimalNumberWithString:"] = [](Core& c) {
    float f = (float)atof(nsstring_read(c, c.oarg(0)).c_str());
    uint32_t bits; memcpy(&bits, &f, 4);
    uint32_t o = c.objc_new_object("NSDecimalNumber", 8);
    c.mem.write32(o + 4, bits);
    c.ret(o);
  };
  F["NSDecimalNumber|floatValue"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["NSDecimalNumber|doubleValue"] = F["NSDecimalNumber|floatValue"];
  F["NSDecimalNumber|intValue"] = [](Core& c) { c.ret((uint32_t)(int32_t)f32b(c.mem.read32(c.cpu.r[0] + 4))); };
  F["NSDecimalNumber|stringValue"] = [](Core& c) {
    char b[32]; snprintf(b, sizeof b, "%g", f32b(c.mem.read32(c.cpu.r[0] + 4)));
    c.ret(nsstring(c, b));
  };
  F["NSNumber|boolValue"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4) ? 1 : 0); };
  F["NSNumber|intValue"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["NSNumber|unsignedIntValue"] = F["NSNumber|intValue"];
  F["NSNumber|floatValue"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["NSNumber|doubleValue"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };

}

}  // namespace astral
