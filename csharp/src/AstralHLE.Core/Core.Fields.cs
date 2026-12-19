// AstralHLE core (C#): fields and inline helpers of Core (port of app/src/main/cpp/core.h).
// The methods are spread over the other partial class files (Core.cs, CoreRun.cs, Hle.cs, ...).
using System;
using System.Collections.Generic;
using System.Text;

namespace AstralHLE;

public delegate void HleFn(Core c);

// Routes "Class|selector" keys into the message-dispatch table and plain C
// function names into the import table.
public sealed class Fwd
{
    public Core c;
    public Fwd(Core c) { this.c = c; }
    public HleFn this[string k]
    {
        get
        {
            if (k.IndexOf('|') < 0) return c.fns.TryGetValue(k, out var f) ? f : null;
            return c.objc_methods.TryGetValue(k, out var m) ? m : null;
        }
        set
        {
            if (k.IndexOf('|') < 0) c.fns[k] = value; else c.objc_methods[k] = value;
        }
    }
}

public partial class Core : IDisposable
{
    public Memory mem = new Memory();
    public GlCtx gl_ctx = null;                 // software GLES 1.1 renderer (Gl.cs)
    public Cpu cpu = new Cpu();
    public MachInfo info = new MachInfo();
    public StringBuilder log = new StringBuilder();
    public string device_model = "iPhone1,2";   // reported by sysctl hw.machine
    public string bundle_dir = "";              // host folder with the extracted .app (optional)
    public string main_nib = "";                // NSMainNibFile from Info.plist (the first screen)
    public string app_name = "game";
    public string game_dir = "";                // directory containing the Mach-O (the .app bundle)
    public string sandbox_dir = "";             // host folder that holds this game's Documents/Library
    public uint ram_limit_mb = 256;             // cap for the game's heap (malloc returns NULL beyond it)
    public bool ram_limit_hit = false;
    public string last_imp = "";
    public string msg_import = "";              // name of the last *_objc_msgSend* import that ran
    public bool assert_nonfatal = false;        // bring-up mode: ___assert_rtn logs and continues
    public string last_assert = "";             // last assertion text (repeats stop the game)
    public int assert_repeats = 0;
    public ulong insn_budget = 0;               // instruction budget for the whole run (0 = none)
    public bool force_run = false;              // keep running when a call is not implemented (it returns nil)
    public uint live_bytes_ = 0;

    public bool exited = false;
    public int exit_code = 0;
    public string stop_reason = "";
    public uint stop_pc = 0;                    // guest address of the last stop (caller of a missing import)
    public string stop_import = "";             // missing C function at that stop
    public string stop_class = "";              // class of an unhandled Objective-C message
    public string stop_selector = "";           // selector of an unhandled Objective-C message
    public bool stop_after_hle = false;         // HLE asked the pump to stop (e.g. event loop reached)
    public uint ui_app = 0, ui_delegate = 0;    // UIApplication / its delegate singletons
    public uint ui_window = 0;                  // UIWindow created for the delegate (nib stand-in)
    public uint anim_delegate = 0;              // UIView animation delegate / did-stop selector
    public string anim_stop_sel = "";
    public string anim_name = "";
    public uint anim_context = 0;
    public sealed class AnimDone { public uint del = 0; public string sel = "", name = ""; public uint ctx = 0; }
    public List<AnimDone> anim_done = new List<AnimDone>();
    public uint ns_notif_center = 0, ns_bundle_main = 0, ns_file_mgr = 0;
    public uint ns_device = 0, ns_accelerometer = 0;
    public uint ns_shared_generic = 0;          // stand-in for NSURLCache and the cookie store
    public uint ui_screen_obj = 0;              // -[UIScreen mainScreen]
    public uint ns_defaults_obj = 0;            // +[NSUserDefaults standardUserDefaults]
    public sealed class NotifObserver { public uint observer = 0; public string sel = "", name = ""; public uint obj = 0; }
    public List<NotifObserver> notif_observers = new List<NotifObserver>();
    public sealed class PendingNotif { public int frame = 0; public string name = ""; public bool to_all = false; public uint obj = 0; }
    public List<PendingNotif> pending_notifs = new List<PendingNotif>();
    public uint localtime_block = 0;            // the tm struct -localtime answers with
    public uint sstr_empty_hdr = 0;             // header of the shared empty std::string
    public uint ui_error_cell = 0, strerror_text = 0;
    public uint rand_state = 1;                 // srand/rand
    public uint al_id_next = 1;                 // OpenAL source/buffer ids
    public Dictionary<uint, uint> al_queued = new Dictionary<uint, uint>();   // OpenAL source -> buffers still queued
    public HashSet<uint> al_playing = new HashSet<uint>();
    public uint pthread_key_next = 1;
    public Dictionary<uint, uint> pthread_tls = new Dictionary<uint, uint>();
    public SortedDictionary<uint, uint> sjlj_heads = new SortedDictionary<uint, uint>();
    public string throw_type = "", throw_from = "";
    public string eh_reason = "";
    public bool eh_from_image = false;
    public uint eh_img_ok = 0, eh_img_miss = 0;

    public sealed class GuestThread
    {
        public uint[] regs = new uint[16];
        public bool thumb = false, ready = false, finished = false;
        public uint stack = 0;
        public uint tag = 0;
        public uint obj = 0;
        public uint yielded_frame = 0xFFFFFFFFu;
    }
    public List<GuestThread> threads = new List<GuestThread>();
    public uint thread_index = 0;
    public uint eh_thread_key = 0;
    public uint ns_main_thread = 0;             // NSThread of the main thread
    public uint thread_slice = 300000;          // instructions a thread may run per frame
    public bool thread_running = false;
    public bool thread_end = false;
    public bool thread_yield = false;
    public bool frame_call = false;
    public uint nested_cap = 0;                 // cap for a nested call (0 = only the whole-run budget)
    public sealed class MainCall { public uint target, sel, arg; }
    public List<MainCall> main_queue = new List<MainCall>();
    public List<uint> ns_timers = new List<uint>();   // scheduled NSTimer objects
    public Dictionary<uint, double> timer_period_ = new Dictionary<uint, double>();  // timer -> seconds between fires
    public Dictionary<uint, double> timer_next_ = new Dictionary<uint, double>();    // timer -> time of the next fire
    public double emu_time = 0;                 // emulated seconds since the first frame
    public uint frame_hz = 60;                  // frames the app steps in one second
    public uint runloop_frames = 300;           // how many event-loop frames to simulate
    public uint frames_run = 0;
    public int shot_frame = -1;                 // event-loop frame number to screenshot
    public string shot_path = "";               // PNG path for that frame
    public int shot2_frame = -1;                // optional second screenshot (before/after a test)
    public string shot2_path = "";
    public ulong gl_draws = 0, gl_teximgs = 0;   // renderer diagnostics
    public ulong ui_frames = 0;                 // pictures composed by the UIKit compositor
    public uint state_watch = 0;                // guest address logged each 10 frames (game state)
    public StringBuilder watch_drain = new StringBuilder();   // state-writes drained from the memory watch (C++: std::string)
    public uint touch_set_obj = 0, touch_ui_obj = 0;   // synthetic NSSet/UITouch handed to the guest
    public uint last_view_controller = 0;       // last UIViewController whose -view was built

    // ---- view hierarchy and the UIKit compositor
    public Dictionary<uint, List<uint>> view_subviews = new Dictionary<uint, List<uint>>();
    public Dictionary<uint, uint> view_superview = new Dictionary<uint, uint>();
    public List<byte> ui_fb = new List<byte>();   // RGBA8888, top row first
    public bool ui_skip_window_bg = false;        // a window behind an OpenGL view is not painted
    public sealed class ControlTarget { public uint target = 0; public string sel = ""; }
    public Dictionary<uint, List<ControlTarget>> control_targets = new Dictionary<uint, List<ControlTarget>>();
    public uint ui_fb_w = 320, ui_fb_h = 480;
    public int ui_status_bar_orientation = 0;   // UIInterfaceOrientation the app set, 0 until it does
    public int plist_orientation = 0;           // UIInterfaceOrientation from Info.plist, 0 if none
    public bool ui_self_turned = false;
    public List<string> watch_ivars = new List<string>();    // outlet names sampled every 30 frames
    public Dictionary<string, uint> watch_objs = new Dictionary<string, uint>();
    public struct PairF { public float first, second; public PairF(float a, float b) { first = a; second = b; } }
    public struct PairU { public uint first, second; public PairU(uint a, uint b) { first = a; second = b; } }
    public Dictionary<string, List<PairF>> watch_tracks = new Dictionary<string, List<PairF>>();
    // One touch event. phase: 0 = finger down, 1 = finger moved, 2 = finger up.
    public sealed class TouchEvent { public uint frame; public float x, y; public int phase = 0; }
    public List<TouchEvent> touch_events = new List<TouchEvent>();
    public uint state_addr = 0;                 // game state variable (per-game); cleared before the run loop
    public uint sound_flag_addr = 0;            // sound-engine ready flag (per-game)
    public bool audio_queue_started = false;    // AudioQueueStart seen; flag written a few frames later
    public float touch_x = 160, touch_y = 240;  // touch location (points)
    public float touch_prev_x = 160, touch_prev_y = 240;
    public uint touch_tap_count = 1;            // -[UITouch tapCount]
    public List<TouchEvent> touch_queue = new List<TouchEvent>();
    public int touch_phase = 0;                 // UITouch phase of the current event (1 began, 2 moved, 3 ended)
    public uint touch_obj = 0;
    public uint touch_view = 0;                 // the view the touch was sent to (-[UITouch view])
    public uint[] touch_count = new uint[3];    // began, moved, ended
    public float touch_report_x = 0, touch_report_y = 0;
    public string touch_report_to = "";         // class of the view that took the last event, empty if none
    public uint audio_flag_delay = 15;          // frames to wait after AudioQueueStart before signaling
    public sealed class MethodHit
    {
        public const byte kHle = 0, kGuest = 1, kNil = 2;
        public byte kind = kNil;
        public uint imp = 0;                    // guest IMP (Thumb bit kept) for kGuest
        public HleFn fn = null;                 // HLE handler for kHle
        public string name = "";                // "Class|selector" for the report
    }
    public Dictionary<ulong, MethodHit> method_cache_ = new Dictionary<ulong, MethodHit>();   // (isa << 32) | selector
    public List<HleFn> trap_fn_cache_ = new List<HleFn>();   // trap index -> C function (HLE)
    public List<byte> trap_fn_state_ = new List<byte>();     // 0 unknown, 1 found, 2 not implemented
    // Picture blit maps (GL framebuffer -> UI framebuffer), rebuilt on size change.
    public List<uint> ui_blit_x_ = new List<uint>(), ui_blit_y_ = new List<uint>();
    public uint ui_blit_fb_w_ = 0, ui_blit_fb_h_ = 0, ui_blit_w_ = 0, ui_blit_h_ = 0;
    public Dictionary<uint, List<PairU>> objc_dicts = new Dictionary<uint, List<PairU>>();   // NSDictionary key/value pairs
    public List<string> recent_calls = new List<string>();    // last HLE calls (for the report)
    public ulong hle_calls = 0;

    public Dictionary<string, HleFn> fns = new Dictionary<string, HleFn>();

    // ---- Objective-C runtime HLE
    public sealed class ObjcClass
    {
        public string name = "";
        public uint addr = 0;        // class struct address in guest memory (0 = HLE-only class)
        public uint metaclass = 0;
        public uint super_addr = 0;  // superclass struct address (0 = none / root)
        public uint instance_size = 16;
        public Dictionary<string, uint> guest_methods = new Dictionary<string, uint>();        // selector -> IMP of a -method
        public Dictionary<string, uint> guest_class_methods = new Dictionary<string, uint>();  // selector -> IMP of a +method
    }
    public Dictionary<string, ObjcClass> objc_classes = new Dictionary<string, ObjcClass>();       // by class name
    public Dictionary<uint, string> objc_class_by_addr = new Dictionary<uint, string>();  // class or metaclass address -> name
    public Dictionary<uint, string> objc_obj_class = new Dictionary<uint, string>();      // HLE-created object -> class name
    public HashSet<string> objc_initialized = new HashSet<string>();                      // classes that got +initialize
    public Dictionary<uint, uint> objc_obj_payload = new Dictionary<uint, uint>();        // HLE-created object -> payload

    // ---- sound: decoded files, OpenAL objects, AudioQueue streams and the mixer
    public AudioEngine audio = new AudioEngine();
    public sealed class AudioFileInfo
    {
        public AudioClip clip;       // decoded, 16-bit signed
        public uint sample_rate = 44100;
        public uint channels = 1;
        public uint bytes_per_frame = 2;
        public uint bits_per_channel = 16;
    }
    public Dictionary<uint, AudioFileInfo> audio_files = new Dictionary<uint, AudioFileInfo>();
    public sealed class AudioQueueState
    {
        public uint rate = 44100, channels = 1, bytes_per_frame = 2, bits = 16;
        public int voice = 0;
        public AudioClip clip;
        public uint callback = 0, user = 0;
    }
    public Dictionary<uint, AudioQueueState> audio_queues = new Dictionary<uint, AudioQueueState>();
    // An AudioQueue buffer that has played: the game's callback refills it.
    public struct AudioDone { public ulong due; public uint cb, user, queue, buffer; }
    public List<AudioDone> audio_done = new List<AudioDone>();
    public Dictionary<uint, AudioClip> al_buffers = new Dictionary<uint, AudioClip>();
    public struct AlSource { public uint buffer; public float gain; public bool loop; public int voice; }
    public Dictionary<uint, AlSource> al_sources = new Dictionary<uint, AlSource>();
    public Dictionary<uint, AudioClip> sound_ids = new Dictionary<uint, AudioClip>();
    public uint next_sound_id = 1;
    public Dictionary<uint, string> url_paths = new Dictionary<uint, string>();
    public Dictionary<uint, AudioClip> audio_bytes = new Dictionary<uint, AudioClip>();
    public Dictionary<uint, AudioClip> av_players = new Dictionary<uint, AudioClip>();   // AVAudioPlayer object -> its sound
    public Dictionary<uint, int> av_voices = new Dictionary<uint, int>();
    public Dictionary<string, HleFn> objc_methods = new Dictionary<string, HleFn>();           // "Class|selector" -> HLE implementation
    public Dictionary<string, string> objc_hle_super = new Dictionary<string, string>();   // HLE-only class -> its superclass
    public Dictionary<string, Dictionary<string, uint>> objc_ivars = new Dictionary<string, Dictionary<string, uint>>();  // class -> ivar name -> offset
    public List<string> objc_missed = new List<string>();                          // messages we could not handle
    public List<string> objc_trace = new List<string>();                           // every dispatched message (capped)
    public int objc_arg_base = 2;                                                 // first method argument slot
    public uint objc_stret_dest = 0;                                              // struct-return buffer for msgSend_stret

    // ---- live session (the Android app): boot the game, then advance one timer frame at a time.
    public bool session_mode = false;           // UIApplicationMain returns after launch
    public bool session_ready = false;          // launch finished and timers are armed

    // ---- private state (core.h, private section)
    public List<byte> file_bytes_ = new List<byte>();             // raw Mach-O (kept for reloc parsing)
    public Dictionary<string, uint> sel_ptrs_ = new Dictionary<string, uint>();   // selector string cache (guest addresses)
    public List<string> trap_names_ = new List<string> { "" };
    public Dictionary<string, uint> trap_ids_ = new Dictionary<string, uint>();
    public Dictionary<string, uint> data_syms_ = new Dictionary<string, uint>();
    public uint heap_ptr_ = 0x40000000;
    public uint data_ptr_ = 0x60000000;
    public SortedDictionary<uint, List<uint>> free_lists_ = new SortedDictionary<uint, List<uint>>();
    public uint sp_top_ = 0x30000000;
    public uint argv_ptr_ = 0, envp_ptr_ = 0, apple_ptr_ = 0;

    // ---- helpers declared inline in core.h
    public uint float_to_bits(float f) { return (uint)BitConverter.SingleToUInt32Bits(f); }
    public uint oarg(int i) { return arg(objc_arg_base + i); }
    public uint arg(int i) { return i < 4 ? cpu.r[i] : mem.read32(cpu.r[13] + (uint)(4 * (i - 4))); }
    public bool live_session() { return session_mode && session_ready; }
    // End of a nested run: never past the budget of the whole run.
    public ulong budget_limit(ulong extra)
    {
        ulong lim = cpu.icount + extra;
        if (nested_cap != 0 && lim > cpu.icount + nested_cap) lim = cpu.icount + nested_cap;
        if (insn_budget != 0 && !live_session() && lim > insn_budget) lim = insn_budget;
        return lim;
    }
    public void ret(uint v) { cpu.r[0] = v; }
    public void ret64(ulong v) { cpu.r[0] = (uint)v; cpu.r[1] = (uint)(v >> 32); }
    public uint guest_size(uint p) { return p != 0 ? mem.read32(p - 8) : 0; }
    public void request_exit(int code, string why)
    {
        exited = true; exit_code = code;
        if (stop_reason.Length == 0) stop_reason = why;
    }

    public void Dispose()
    {
        mem.Dispose();
    }
}
