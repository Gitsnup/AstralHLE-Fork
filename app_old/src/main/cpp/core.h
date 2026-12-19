// AstralHLE core: loader, HLE function table and run loop.
#pragma once
#include "audio.h"
#include "cpu.h"
#include "macho.h"
#include <functional>
#include <map>
#include <set>
#include <string>
#include <unordered_map>
#include <vector>

namespace astral {

class Core;
using HleFn = std::function<void(Core&)>;
struct GlCtx;                                // software GLES 1.1 renderer (gles.cpp)

class Core {
 public:
  Core();

  Memory mem;
  GlCtx* gl_ctx = nullptr;                   // software GLES 1.1 renderer (gles.cpp)
  Cpu cpu;
  MachInfo info;
  std::string log;
  std::string device_model = "iPhone1,2";   // reported by sysctl hw.machine
  std::string bundle_dir;                   // host folder with the extracted .app (optional)
  std::string main_nib;                     // NSMainNibFile from Info.plist (the first screen)
  std::string app_name = "game";
  std::string game_dir;                      // directory containing the Mach-O (the .app bundle)
  std::string sandbox_dir;                   // host folder that holds this game's Documents/Library
  uint32_t ram_limit_mb = 256;              // cap for the game's heap (malloc returns NULL beyond it)
  bool ram_limit_hit = false;
  std::string last_imp;
  std::string msg_import;                   // name of the last *_objc_msgSend* import that ran
  bool assert_nonfatal = false;              // bring-up mode: ___assert_rtn logs and continues
  std::string last_assert;                   // last assertion text (repeats stop the game)
  int assert_repeats = 0;
  uint64_t insn_budget = 0;                  // instruction budget for the whole run (0 = none)
  bool force_run = false;                    // keep running when a call is not implemented (it returns nil)
                       // import currently executing (for fault reports)
  uint32_t live_bytes_ = 0;

  bool exited = false;
  int exit_code = 0;
  std::string stop_reason;
  uint32_t stop_pc = 0;          // guest address of the last stop (caller of a missing import)
  std::string stop_import;       // missing C function at that stop
  std::string stop_class;        // class of an unhandled Objective-C message
  std::string stop_selector;     // selector of an unhandled Objective-C message
  bool stop_after_hle = false;               // HLE asked the pump to stop (e.g. event loop reached)
  uint32_t ui_app = 0, ui_delegate = 0;      // UIApplication / its delegate singletons
  uint32_t ui_window = 0;                    // UIWindow created for the delegate (nib stand-in)
  uint32_t anim_delegate = 0;                // UIView animation delegate / did-stop selector
  std::string anim_stop_sel;
  // Animation completions run on a later frame, never inside commitAnimations:
  // a splash that animates itself would call back into commitAnimations forever.
  std::string anim_name;
  uint32_t anim_context = 0;
  struct AnimDone { uint32_t del = 0; std::string sel, name; uint32_t ctx = 0; };
  std::vector<AnimDone> anim_done;
  uint32_t ns_notif_center = 0, ns_bundle_main = 0, ns_file_mgr = 0;
  uint32_t ns_device = 0, ns_accelerometer = 0;
  uint32_t ns_shared_generic = 0;           // stand-in for NSURLCache and the cookie store
  // HLE singletons and small runtime state. They belong to one Core: a second
  // run in the same process must not see an object of the first run's heap.
  uint32_t ui_screen_obj = 0;               // -[UIScreen mainScreen]
  uint32_t ns_defaults_obj = 0;             // +[NSUserDefaults standardUserDefaults]
  // NSNotificationCenter observers, kept so a movie that "finishes" can reach
  // the game's callback instead of leaving it on a black screen.
  struct NotifObserver { uint32_t observer = 0; std::string sel, name; uint32_t object = 0; };
  std::vector<NotifObserver> notif_observers;
  // One notification to post on a later frame: a movie has no decoder here.
  struct PendingNotif { int frame = 0; std::string name; bool to_all = false; uint32_t object = 0; };
  std::vector<PendingNotif> pending_notifs;
  void post_notification(const std::string& name, uint32_t object, bool to_all);
  uint32_t localtime_block = 0;             // the tm struct -localtime answers with
  uint32_t sstr_empty_hdr = 0;              // header of the shared empty std::string
  uint32_t ui_error_cell = 0, strerror_text = 0;
  uint32_t rand_state = 1;                  // srand/rand
  uint32_t al_id_next = 1;                  // OpenAL source/buffer ids
  std::map<uint32_t, uint32_t> al_queued;   // OpenAL source -> buffers still queued
  std::set<uint32_t> al_playing;
  uint32_t pthread_key_next = 1;
  std::unordered_map<uint32_t, uint32_t> pthread_tls;
  // The chain of setjmp frames of each execution context, and the last C++
  // exception the guest threw, for a report that ends inside the throw.
  std::map<uint32_t, uint32_t> sjlj_heads;
  std::string throw_type, throw_from;
  std::string eh_reason;   // why the last setjmp frame was rejected (report)
  bool eh_from_image = false;   // read the exception table from the file image
  // Image reads made during the last throw. A report from a phone shows them,
  // so a table the file cannot answer is not mistaken for a missing handler.
  uint32_t eh_img_ok = 0, eh_img_miss = 0;
  // Bytes of a read-only section, from the file the image was loaded from. The
  // exception tables are link-time data: if guest memory lost them, they are
  // still known from the file.
  bool image_read(uint32_t va, uint32_t n, void* out);
  // A thread the game started (NSThread or pthread_create). It gets its own
  // stack and one slice of emulated time per frame, so its own loop shares our
  // frame loop instead of blocking it.
  struct GuestThread {
    uint32_t regs[16] = {};
    bool thumb = false, ready = false, finished = false;
    uint32_t stack = 0;                    // base of the stack we gave it
    uint32_t tag = 0;                      // selector, when the loop was posted to us
    uint32_t obj = 0;                      // its NSThread, so currentThread is stable
    uint32_t yielded_frame = 0xFFFFFFFFu;  // frame in which it gave its turn back
  };
  std::vector<GuestThread> threads;
  uint32_t thread_index = 0;               // the thread whose slice is running now
  // Which execution context runs now: 0 is the frame loop, a guest thread is
  // its index plus one. State that belongs to one stack (the setjmp exception
  // chain) is kept per context, because two stacks cannot share it.
  uint32_t eh_thread_key = 0;
  uint32_t ns_main_thread = 0;             // NSThread of the main thread
  uint32_t thread_slice = 300000;          // instructions a thread may run per frame
  bool thread_running = false;             // we are inside a guest thread's slice
  bool thread_end = false;                 // that thread asked to end
  bool thread_yield = false;               // that thread presented a frame; resume next frame
  bool frame_call = false;                  // a call the frame loop is running for a thread
  uint32_t nested_cap = 0;                  // cap for a nested call (0 = only the whole-run budget)
  // Calls a thread posted to the main thread; they run at the top of a frame.
  struct MainCall { uint32_t target, sel, arg; };
  std::vector<MainCall> main_queue;
  void start_guest_thread(uint32_t receiver, uint32_t sel, uint32_t arg, uint32_t tag = 0);
  void start_guest_function(uint32_t fn, uint32_t arg);
  bool thread_tick();                      // one slice of every ready thread
  std::vector<uint32_t> ns_timers;           // scheduled NSTimer objects
  // Each timer fires at its own interval, like a real run loop. Without this a
  // game with a 1/30 s timer ran at twice its speed under a 60 Hz frame loop.
  std::unordered_map<uint32_t, double> timer_period_;   // timer object -> seconds between fires
  std::unordered_map<uint32_t, double> timer_next_;     // timer object -> time of the next fire
  double emu_time = 0;                       // emulated seconds since the first frame
  uint32_t frame_hz = 60;                    // frames the app steps in one second
  uint32_t runloop_frames = 300;             // how many event-loop frames to simulate
  uint32_t frames_run = 0;
  int shot_frame = -1;                       // event-loop frame number to screenshot
  std::string shot_path;                     // PNG path for that frame
  int shot2_frame = -1;                      // optional second screenshot (before/after a test)
  std::string shot2_path;
  uint64_t gl_draws = 0, gl_teximgs = 0;     // renderer diagnostics
  uint64_t ui_frames = 0;                    // pictures composed by the UIKit compositor
  uint32_t state_watch = 0;                  // guest address logged each 10 frames (game state)
  std::string watch_drain;                   // state-writes drained from the memory watch
  uint32_t touch_set_obj = 0, touch_ui_obj = 0;   // synthetic NSSet/UITouch handed to the guest
  uint32_t last_view_controller = 0;              // last UIViewController whose -view was built

  // ---- view hierarchy and the UIKit compositor
  std::unordered_map<uint32_t, std::vector<uint32_t>> view_subviews;
  std::unordered_map<uint32_t, uint32_t> view_superview;
  std::vector<uint8_t> ui_fb;                     // RGBA8888, top row first
  // A window behind an OpenGL view is not painted: the GL picture is the screen.
  bool ui_skip_window_bg = false;
  // UIControl target/action pairs: a tap on a button runs its action.
  struct ControlTarget { uint32_t target = 0; std::string sel; };
  std::unordered_map<uint32_t, std::vector<ControlTarget>> control_targets;
  uint32_t view_hit_test(uint32_t v, float x, float y);
  void tap_controls(float x, float y);
  uint32_t ui_fb_w = 320, ui_fb_h = 480;
  // UIInterfaceOrientation the app set, 0 until it does. Games rotate their
  // picture and their touch mapping from it, so it must read back as set.
  int ui_status_bar_orientation = 0;
  int plist_orientation = 0;                 // UIInterfaceOrientation from Info.plist, 0 if none
  int present_rotation() const;              // 0 = none, 1 = turn picture counter-clockwise, 2 = clockwise
  // A landscape game that sets a landscape status bar orientation during its
  // launch lays out in a portrait window and draws its picture turned: the old
  // pre-iOS 8 way, where UIKit turns the window for the screen. The core turns
  // the picture and the taps of such a game. A landscape game that does not
  // ask for that is laid out in the landscape interface at the end of launch.
  bool ui_self_turned = false;
  void make_window_landscape();
  std::vector<std::string> watch_ivars;           // outlet names sampled every 30 frames
  std::unordered_map<std::string, uint32_t> watch_objs;
  std::unordered_map<std::string, std::vector<std::pair<float, float>>> watch_tracks;
  // One touch event. phase: 0 = finger down, 1 = finger moved, 2 = finger up.
  struct TouchEvent { uint32_t frame; float x, y; int phase = 0; };
  std::vector<TouchEvent> touch_events;
  bool save_ui_png(const std::string& path);
  uint32_t load_image(const std::string& name);
  uint32_t state_addr = 0;                   // game state variable (per-game); cleared before the run loop
  uint32_t sound_flag_addr = 0;              // sound-engine ready flag (per-game); cleared so loading states run
  bool audio_queue_started = false;          // AudioQueueStart seen; flag written a few frames later
  uint32_t float_to_bits(float f) const { uint32_t b; memcpy(&b, &f, 4); return b; }   // HLE helpers returning floats
  float touch_x = 160, touch_y = 240;        // touch location (points)
  // Previous sample of the same finger. -[UITouch previousLocationInView:] reads
  // it, and games use the difference to move a dragged object.
  float touch_prev_x = 160, touch_prev_y = 240;
  uint32_t touch_tap_count = 1;              // -[UITouch tapCount]
  // Touches the app or a UI test posted since the last frame, in the order
  // they came. The run loop delivers them at the end of the next frame. Keep
  // every event: a fast tap can put a press and its release, or the release
  // of one press and the start of the next, into the same frame. Collapsing
  // them into one press left the game's view holding the first finger and
  // it then ignored every touch after that.
  std::vector<TouchEvent> touch_queue;
  int touch_phase = 0;                       // UITouch phase of the current event (1 began, 2 moved, 3 ended)
  // One UITouch object lives for the whole press. UIKit hands the same object
  // to the began, moved and ended callbacks, and a game that matches them by
  // identity needs that.
  uint32_t touch_obj = 0;
  uint32_t touch_view = 0;                   // the view the touch was sent to (-[UITouch view])
  // Touch tally for the session report: how many touch events the core got,
  // and where the last one went. A phone report can then show whether a tap
  // reached the game at all, and which view took it.
  uint32_t touch_count[3] = {0, 0, 0};       // began, moved, ended
  float touch_report_x = 0, touch_report_y = 0;
  std::string touch_report_to;               // class of the view that took the last event, empty if none
  uint32_t audio_flag_delay = 15;             // frames to wait after AudioQueueStart before signaling
  // A message resolves once, then the (class, selector) pair is cached, like the
  // method cache a real Objective-C runtime keeps. A cached message is one hash
  // lookup and no string work, which is the main cost in a frame.
  struct MethodHit {
    enum Kind : uint8_t { kHle = 0, kGuest = 1, kNil = 2 };
    uint8_t kind = kNil;
    uint32_t imp = 0;          // guest IMP (Thumb bit kept) for kGuest
    const HleFn* fn = nullptr; // HLE handler for kHle
    std::string name;          // "Class|selector" for the report
  };
  std::unordered_map<uint64_t, MethodHit> method_cache_;   // (isa << 32) | selector
  std::vector<const HleFn*> trap_fn_cache_;   // trap index -> C function (HLE)
  std::vector<uint8_t> trap_fn_state_;        // 0 unknown, 1 found, 2 not implemented
  // Picture blit maps (GL framebuffer -> UI framebuffer), rebuilt on size change.
  std::vector<uint32_t> ui_blit_x_, ui_blit_y_;
  uint32_t ui_blit_fb_w_ = 0, ui_blit_fb_h_ = 0, ui_blit_w_ = 0, ui_blit_h_ = 0;
  std::unordered_map<uint32_t, std::vector<std::pair<uint32_t, uint32_t>>> objc_dicts;  // NSDictionary key/value pairs
  std::vector<std::string> recent_calls;    // last HLE calls (for the report)
  uint64_t hle_calls = 0;

  std::unordered_map<std::string, HleFn> fns;

  // ---- Objective-C runtime HLE
  struct ObjcClass {
    std::string name;
    uint32_t addr = 0;        // class struct address in guest memory (0 = HLE-only class)
    uint32_t metaclass = 0;
    uint32_t super_addr = 0;  // superclass struct address (0 = none / root)
    uint32_t instance_size = 16;
    std::unordered_map<std::string, uint32_t> guest_methods;        // selector -> IMP of a -method
    std::unordered_map<std::string, uint32_t> guest_class_methods;  // selector -> IMP of a +method
  };
  std::unordered_map<std::string, ObjcClass> objc_classes;       // by class name
  std::unordered_map<uint32_t, std::string> objc_class_by_addr;  // class or metaclass address -> name
  std::unordered_map<uint32_t, std::string> objc_obj_class;      // HLE-created object -> class name
  std::set<std::string> objc_initialized;                        // classes that got +initialize
  std::unordered_map<uint32_t, uint32_t> objc_obj_payload;       // HLE-created object -> payload (class-specific)
  // ---- sound: decoded files, OpenAL objects, AudioQueue streams and the mixer
  AudioEngine audio;
  struct AudioFileInfo {
    std::shared_ptr<AudioClip> clip;   // decoded, 16-bit signed
    uint32_t sample_rate = 44100;
    uint32_t channels = 1;
    uint32_t bytes_per_frame = 2;
    uint32_t bits_per_channel = 16;
  };
  std::unordered_map<uint32_t, AudioFileInfo> audio_files;
  struct AudioQueueState {
    uint32_t rate = 44100, channels = 1, bytes_per_frame = 2, bits = 16;
    int voice = 0;
    std::shared_ptr<AudioClip> clip;
    uint32_t callback = 0, user = 0;
  };
  std::unordered_map<uint32_t, AudioQueueState> audio_queues;
  // An AudioQueue buffer that has played: the game's callback refills it.
  struct AudioDone { uint64_t due; uint32_t cb, user, queue, buffer; };
  std::vector<AudioDone> audio_done;
  void run_audio_callbacks();
  std::unordered_map<uint32_t, std::shared_ptr<AudioClip>> al_buffers;
  struct AlSource {
    uint32_t buffer = 0;
    float gain = 1.0f;
    bool loop = false;
    int voice = 0;
  };
  std::unordered_map<uint32_t, AlSource> al_sources;
  std::unordered_map<uint32_t, std::shared_ptr<AudioClip>> sound_ids;
  uint32_t next_sound_id = 1;
  // A URL object (NSURL or CFURL) -> the path it was made from. The game hands
  // these to AudioFileOpenURL, AudioServices and AVAudioPlayer, and the path
  // is not always in the first ivar, so keep it here.
  std::unordered_map<uint32_t, std::string> url_paths;
  // A guest buffer that AudioFileReadBytes filled -> the clip it came from, so
  // alBufferData can use the file's own rate and channel count.
  std::unordered_map<uint32_t, std::shared_ptr<AudioClip>> audio_bytes;
  std::unordered_map<uint32_t, std::shared_ptr<AudioClip>> av_players;   // AVAudioPlayer object -> its sound
  std::unordered_map<uint32_t, int> av_voices;
  std::unordered_map<std::string, HleFn> objc_methods;           // "Class|selector" -> HLE implementation
  std::unordered_map<std::string, std::string> objc_hle_super;   // HLE-only class -> its superclass
  std::unordered_map<std::string, std::unordered_map<std::string, uint32_t>> objc_ivars;  // class -> ivar name -> offset
  std::vector<std::string> objc_missed;                          // messages we could not handle
  std::vector<std::string> objc_trace;                           // every dispatched message (capped)
  int objc_arg_base = 2;                                         // first method argument slot (2 msgSend, 3 msgSend_stret)
  uint32_t objc_stret_dest = 0;                                  // struct-return buffer for msgSend_stret
  uint32_t oarg(int i) { return arg(objc_arg_base + i); }
  float oargf(int i);                                            // soft-float: float in an argument slot
  uint32_t objc_class_addr(const std::string& cls);
  uint32_t objc_superclass(uint32_t cls_addr);
  uint32_t objc_ivar_offset(const std::string& cls, const std::string& name);
  std::string objc_class_name_at(uint32_t addr);
  uint32_t objc_new_object(const std::string& cls, uint32_t bytes = 16);
  uint32_t objc_sel_addr(const std::string& sel);
  bool objc_responds_to(const std::string& cls, const std::string& sel);
  // Returns 0 = not handled (stop_reason set), 1 = HLE handled (caller must return_from_trap), 2 = jumped into guest IMP.
  int objc_send(uint32_t self, uint32_t sel_ptr, uint32_t super_start = 0);
  // Host-side message call: runs a method to completion and returns r0 (saves/restores the CPU).
  uint32_t objc_call(uint32_t self_or_class, const std::string& sel, std::initializer_list<uint32_t> args = {});

  std::string symbol_near(uint32_t addr);   // nearest defined function symbol ("name+0xoff")
  bool load_file(const std::string& path);
  void load_objc_classes();
  void log_objc_summary();
  bool apply_section_relocs();
  void run_module_init();   // runs __mod_init_func (C++ static constructors)
  void run_objc_load();     // runs +load of every guest class, as dyld does
  // Loads, runs for up to max_insns guest instructions and returns a human readable report.
  std::string run_report(const std::string& path, uint64_t max_insns);

  // ---- live session (the Android app): boot the game, then advance one
  // timer frame at a time and copy the composed picture out.
  bool session_mode = false;          // UIApplicationMain returns after launch
  bool session_ready = false;         // launch finished and timers are armed
  bool start_session(const std::string& path, uint64_t max_insns);
  bool step_frame();                  // run one frame, then compose ui_fb
  bool run_frame();                   // one event-loop frame (timers, touches)
  void render_ui();                   // compose the view tree into ui_fb
  void post_touch(float x, float y);       // one tap: press and release on the next frame
  void post_touch_down(float x, float y);  // press and hold; send moves, then up
  void post_touch_move(float x, float y);
  void post_touch_up(float x, float y);
  std::string session_report();

  // ---- helpers for HLE functions
  uint32_t arg(int i) { return i < 4 ? cpu.r[i] : mem.read32(cpu.r[13] + 4 * (i - 4)); }
  // A live session (the Android app) runs until the player leaves the game: the
  // boot budget must not end it, so frames keep coming after the boot cost.
  bool live_session() const { return session_mode && session_ready; }
  // End of a nested run: never past the budget of the whole run.
  uint64_t budget_limit(uint64_t extra) const {
    uint64_t lim = cpu.icount + extra;
    if (nested_cap && lim > cpu.icount + nested_cap) lim = cpu.icount + nested_cap;
    if (insn_budget && !live_session() && lim > insn_budget) lim = insn_budget;
    return lim;
  }
  void ret(uint32_t v) { cpu.r[0] = v; }
  void ret64(uint64_t v) { cpu.r[0] = (uint32_t)v; cpu.r[1] = (uint32_t)(v >> 32); }
  uint32_t guest_alloc(uint32_t size);
  void guest_free(uint32_t p);
  uint32_t guest_size(uint32_t p) { return p ? mem.read32(p - 8) : 0; }
  uint32_t alloc_cstr(const std::string& s);
  uint32_t call_guest(uint32_t addr, std::initializer_list<uint32_t> args);
  void layout_guest_views();   // sends -layoutSubviews to the views that define it
  void request_exit(int code, const std::string& why) { exited = true; exit_code = code; if (stop_reason.empty()) stop_reason = why; }
  std::string format_c(uint32_t fmt, int first_slot, uint32_t va_list_ptr, bool use_va);
  void out(const std::string& s);   // game output (printf/puts/NSLog)

 private:
  std::vector<uint8_t> file_bytes_;                       // raw Mach-O (kept for reloc parsing)
  std::unordered_map<std::string, uint32_t> sel_ptrs_;    // selector string cache (guest addresses)
  std::vector<std::string> trap_names_{""};
  std::unordered_map<std::string, uint32_t> trap_ids_;
  std::unordered_map<std::string, uint32_t> data_syms_;
  uint32_t heap_ptr_ = 0x40000000;
  uint32_t data_ptr_ = 0x60000000;
  std::map<uint32_t, std::vector<uint32_t>> free_lists_;
  uint32_t sp_top_ = 0x30000000;
  uint32_t argv_ptr_ = 0, envp_ptr_ = 0, apple_ptr_ = 0;
 public:
  uint32_t trap_addr(const std::string& name);

 private:
  uint32_t symbol_addr(const std::string& name);
  uint32_t data_symbol(const std::string& name, bool& is_data);
  void bind_all();
  void setup_stack();
  Stop pump(uint64_t limit_icount);
  bool dispatch_trap();
  friend void install_hle(Core&);
  friend void install_objc_hle(Core&);
  friend void install_gl_hle(Core&);
};

// Reads one string value from an XML or binary Info.plist.
bool read_plist_string(const std::string& path, const std::string& key, std::string& out);

// Loads a keyed-archive nib. When owner_class is given, the nib's object of that
// class is the passed owner (so outlet connections land on it) instead of a new object.
// Finds a nib in the bundle root or in one of its language folders.
bool nib_path(Core& c, const std::string& name, std::string& out);

// A crash kills the app before it can print a report. The crash trail writes the
// last log lines to <dir>/crash.txt while the game runs, and the fault handler
// adds the signal number. A clean end removes the file, so a file left behind
// means the last run died.
void crash_trail_start(const std::string& dir);
void crash_trail_beat(uint64_t frame, const std::string& tail);
void crash_trail_clear();
bool load_nib(Core& c, const std::string& path, uint32_t owner, uint32_t* out_view,
              const std::string& owner_class = std::string(), uint32_t* out_window = nullptr);

// Names the exception-walk code that is linked into this core, so a report from
// a phone shows which build wrote it.
const char* eh_code_tag();

void install_hle(Core& c);
void install_objc_hle(Core& c);
void install_uikit_hle(Core& c);
void install_gl_hle(Core& c);

}  // namespace astral
