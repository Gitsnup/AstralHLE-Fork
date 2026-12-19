// AstralHLE core (C#): HLE for UIApplication, the simulated run loop and UIKit objects.
// Port of app/src/main/cpp/objc_hle_ui.cpp.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AstralHLE;

public partial class Core
{
    private static class ObjcHleUiLocal
    {
        // separate buffer for the state-write watch (never point it at Core.log)
        public static readonly StringBuilder g_watch_buf = new StringBuilder();

        // ASTRAL_CLOCKSCALE makes the emulated clock run faster than the frames.
        public static readonly double clock_scale = ReadClockScale();
        private static double ReadClockScale()
        {
            string s = Environment.GetEnvironmentVariable("ASTRAL_CLOCKSCALE");
            if (s == null) return 1.0;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0.0;
        }

        // static locals of the debug prints in the C++ lambdas
        public static int ismain_n = 0;
        public static int curthread_n = 0;

        // C atof: the leading number of the string, 0 when there is none.
        public static float atof(string s)
        {
            if (s == null) return 0f;
            int i = 0;
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r' || s[i] == '\f' || s[i] == '\v')) i++;
            int start = i;
            if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
            if (i < s.Length && s[i] == '.') { i++; while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++; }
            if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
            {
                int save = i; i++;
                if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                int d0 = i;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
                if (i == d0) i = save;
            }
            if (i == start || (i == start + 1 && (s[start] == '+' || s[start] == '-'))) return 0f;
            return double.TryParse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? (float)v : 0f;
        }

        // printf "%g" of a float (6 significant digits, lowercase exponent).
        public static string format_g(float f)
        {
            return ((double)f).ToString("G6", CultureInfo.InvariantCulture).Replace("E", "e");
        }

        // C++: Cpu saved = cpu; ... cpu = saved;  (Cpu is a class in C#)
        public sealed class CpuState
        {
            public uint[] r = new uint[16];
            public bool N, Z, C, V, thumb;
            public uint tls;
            public uint[] s = new uint[64];
            public uint fpscr;
            public ulong icount;
            public uint last_insn, trap_index, swi_num;
            public uint[] ring = new uint[256];
            public uint ringpos, prev_pc;
            public bool prev_thumb;
            public string undef_note;
        }

        public static CpuState save_cpu(Cpu c)
        {
            var st = new CpuState();
            Array.Copy(c.r, st.r, 16);
            st.N = c.N; st.Z = c.Z; st.C = c.C; st.V = c.V; st.thumb = c.thumb;
            st.tls = c.tls;
            Array.Copy(c.s, st.s, 64);
            st.fpscr = c.fpscr;
            st.icount = c.icount;
            st.last_insn = c.last_insn; st.trap_index = c.trap_index; st.swi_num = c.swi_num;
            Array.Copy(c.ring, st.ring, 256); st.ringpos = c.ringpos;
            st.prev_pc = c.prev_pc; st.prev_thumb = c.prev_thumb; st.undef_note = c.undef_note;
            return st;
        }

        public static void restore_cpu(Cpu c, CpuState st)
        {
            Array.Copy(st.r, c.r, 16);
            c.N = st.N; c.Z = st.Z; c.C = st.C; c.V = st.V; c.thumb = st.thumb;
            c.tls = st.tls;
            Array.Copy(st.s, c.s, 64);
            c.fpscr = st.fpscr;
            c.icount = st.icount;
            c.last_insn = st.last_insn; c.trap_index = st.trap_index; c.swi_num = st.swi_num;
            Array.Copy(st.ring, c.ring, 256); c.ringpos = st.ringpos;
            c.prev_pc = st.prev_pc; c.prev_thumb = st.prev_thumb; c.undef_note = st.undef_note;
        }
    }

    // ---- guest threads -------------------------------------------------------
    // A game often starts its engine on a second thread and draws there, while the
    // main thread only handles UIKit. We give that thread its own guest stack and
    // run a slice of it on every frame, which is how a real run loop gives every
    // thread a turn.
    public void start_guest_thread(uint receiver, uint sel, uint arg, uint tag = 0)
    {
        if (receiver == 0 || sel == 0) return;
        const uint kStack = 512u * 1024u;
        var th = new GuestThread();
        th.tag = tag;
        th.stack = guest_alloc(kStack);
        if (th.stack == 0) { log.Append("\n[dbg] thread stack allocation failed"); return; }
        var saved = ObjcHleUiLocal.save_cpu(cpu);
        int saved_base = objc_arg_base;
        uint saved_dest = objc_stret_dest;
        for (int i = 0; i < 16; i++) cpu.r[i] = 0;
        objc_arg_base = 2;
        objc_stret_dest = 0;
        cpu.r[0] = receiver;
        cpu.r[1] = sel;
        cpu.r[2] = arg;
        cpu.r[13] = th.stack + kStack - 64;
        cpu.r[14] = Const.RET_SENTINEL;
        cpu.thumb = false;
        int r = objc_send(receiver, sel);
        stop_after_hle = false;
        stop_reason = "";
        if (r == 2)
        {
            for (int i = 0; i < 16; i++) th.regs[i] = cpu.r[i];
            th.thumb = cpu.thumb;
            th.ready = true;
            threads.Add(th);
            log.Append($"\n[dbg] started guest thread at 0x{th.regs[15]:x8}");
        }
        objc_arg_base = saved_base;
        objc_stret_dest = saved_dest;
        ObjcHleUiLocal.restore_cpu(cpu, saved);
    }

    public void start_guest_function(uint fn, uint arg)
    {
        if (fn == 0) return;
        const uint kStack = 512u * 1024u;
        var th = new GuestThread();
        th.stack = guest_alloc(kStack);
        if (th.stack == 0) return;
        for (int i = 0; i < 16; i++) th.regs[i] = 0;
        th.regs[0] = arg;
        th.regs[13] = th.stack + kStack - 64;
        th.regs[14] = Const.RET_SENTINEL;
        th.regs[15] = fn & ~1u;
        th.thumb = (fn & 1) != 0;
        th.ready = true;
        threads.Add(th);
        log.Append($"\n[dbg] started guest function thread at 0x{fn & ~1u:x8}");
    }

    // One slice per thread per frame. A thread that returns ends; one that runs out
    // of its slice keeps its registers and continues next frame.
    public bool thread_tick()
    {
        for (int ti = 0; ti < threads.Count; ti++)
        {
            GuestThread th = threads[ti];
            if (!th.ready || th.finished) continue;
            // A thread that yielded (sched_yield) already took its turn in this frame.
            // A second pass is only for a thread that waits for main-thread work; an
            // engine loop that posts its update and yields would otherwise run the
            // game twice per frame and do each frame's work twice.
            if (th.yielded_frame == frames_run) continue;
            thread_index = (uint)ti;
            eh_thread_key = (uint)ti + 1;   // this stack's own exception chain
            var saved = ObjcHleUiLocal.save_cpu(cpu);
            int saved_base = objc_arg_base;
            uint saved_dest = objc_stret_dest;
            for (int i = 0; i < 16; i++) cpu.r[i] = th.regs[i];
            cpu.thumb = th.thumb;
            objc_arg_base = 2;
            objc_stret_dest = 0;
            thread_running = true;
            thread_end = false;
            ulong slice_start = cpu.icount;
            Stop s = pump(cpu.icount + thread_slice);   // an absolute count: a slice, not the nest
            ulong ran = cpu.icount - slice_start;
            thread_running = false;
            for (int i = 0; i < 16; i++) th.regs[i] = cpu.r[i];
            th.thumb = cpu.thumb;
            if (s == Stop.Returned || thread_end) { th.finished = true; th.ready = false; }
            thread_end = false;
            thread_yield = false;
            stop_after_hle = false;
            if (s != Stop.Returned) stop_reason = "";
            objc_arg_base = saved_base;
            objc_stret_dest = saved_dest;
            ObjcHleUiLocal.restore_cpu(cpu, saved);
            cpu.icount = saved.icount + ran;         // the thread's work counts for the run too
            eh_thread_key = 0;                       // back on the frame loop's stack
            if (exited) return false;
        }
        return true;
    }

    // One event-loop frame: fire the scheduled timers, then deliver touches and
    // sample the watched outlets. The same body runs in the report (a fixed number
    // of frames) and in a live session (one frame per call from the app).
    public bool run_frame()
    {
        // The app keeps this log for its report. Cap it: the state watch writes many
        // lines, and a long session must not grow the log without limit.
        const int kLogCap = 512 * 1024;
        void note(string s) { if (log.Length < kLogCap) log.Append(s); }
        // One frame of the clock, one frame of sound. The guest never waits for the
        // device; the app drains the mixed stream from its own thread.
        if (frame_hz != 0) audio.mix(AudioEngine.kRate / frame_hz);
        run_audio_callbacks();
        var timers = new List<uint>(ns_timers);
        var keep = new List<uint>();
        // One frame is one 1/frame_hz step of emulated time. A timer fires only when
        // its own interval has passed, so every game keeps the speed it was made for.
        emu_time += ObjcHleUiLocal.clock_scale / (frame_hz != 0 ? frame_hz : 60);
        // A thread that waits for the main thread must see that work in the same
        // frame, or it only ever spins: two passes at most, so a frame stays short.
        for (int pass = 0; pass < 2; pass++)
        {
            if (!thread_tick()) return false;
            if (main_queue.Count == 0) break;
            // Work that a thread handed to the main thread runs here.
            var q = new List<MainCall>(main_queue);
            main_queue.Clear();
            frame_call = true;
            foreach (var mc in q)
            {
                objc_call(mc.target, mem.cstring(mc.sel, 120), mc.arg);
                if (exited) break;
            }
            frame_call = false;
            if (exited) break;
        }
        foreach (uint t in timers)
        {
            uint target = mem.read32(t + 8);
            string sel = mem.cstring(mem.read32(t + 12), 120);
            if (target == 0 || sel.Length == 0) continue;
            bool repeats = mem.read32(t + 20) != 0;
            // How many times this timer is due in this frame. At a low frame rate a fast
            // timer fires more than once, so the game keeps the speed it was made for.
            int fires = 1;
            if (timer_period_.TryGetValue(t, out double period) && period > 0.001)
            {
                double next = timer_next_.TryGetValue(t, out double nv) ? nv : emu_time;
                if (emu_time + 1e-6 < next) { if (repeats) keep.Add(t); continue; }   // not yet
                fires = 0;
                while (emu_time + 1e-6 >= next && fires < 4) { next += period; fires++; }
                timer_next_[t] = next;
            }
            if (frames_run < 20 || (state_watch != 0 && (frames_run % 10) == 0))
            {
                note($"\n[dbg] frame {frames_run} state={(state_addr != 0 ? mem.read32(state_addr) : 0)} flag={(sound_flag_addr != 0 ? mem.read32(sound_flag_addr) : 0)} sel='{sel}'");
            }
            for (int f = 0; f < fires; f++)
            {
                objc_call(target, sel, t);
                if (G.g_watch_log != null && G.g_watch_log.Length != 0) { note(G.g_watch_log.ToString()); G.g_watch_log.Clear(); }
                if (exited) break;
            }
            if (repeats) keep.Add(t);   // one-shot timers are removed
            if (exited) break;
        }
        // A game can start a timer from inside another timer's callback, as CTR does
        // when it hands the loop to a new controller. Keep those: replacing the list
        // with the old snapshot lost them, and the game then never updated again.
        var added = new List<uint>();
        foreach (uint t in ns_timers)
            if (!timers.Contains(t)) added.Add(t);
        ns_timers = keep;
        ns_timers.AddRange(added);
        if (shot_frame >= 0 && (int)frames_run == shot_frame)
        {
            if (gl_dump_png(shot_path)) log.Append("\n[screenshot] wrote " + shot_path + " at frame " + frames_run);
            else log.Append("\n[screenshot] FAILED writing " + shot_path);
        }
        if (shot2_frame >= 0 && (int)frames_run == shot2_frame)
        {
            if (save_ui_png(shot2_path)) log.Append("\n[screenshot] wrote " + shot2_path + " at frame " + frames_run);
            else log.Append("\n[screenshot] FAILED writing " + shot2_path);
        }
        frames_run++;
        if (audio_queue_started && sound_flag_addr != 0 && (int)frames_run >= (int)audio_flag_delay
            && mem.read32(sound_flag_addr) == 0)
        {
            mem.write32(sound_flag_addr, 1);   // sound engine is up: let the game proceed past loading
            note("\n[dbg] sound flag set at frame " + frames_run);
        }
        // A notification a stub asked for on this frame (a movie that finished).
        for (int i = 0; i < pending_notifs.Count;)
        {
            if ((int)frames_run >= pending_notifs[i].frame)
            {
                PendingNotif n = pending_notifs[i];
                pending_notifs.RemoveAt(i);
                post_notification(n.name, n.obj, n.to_all);
                if (exited) return false;
            }
            else
            {
                i++;
            }
        }
        // One finished UIView animation per frame, like a did-stop callback. The
        // method gets the name, an NSNumber YES and the context from beginAnimations.
        if (anim_done.Count != 0)
        {
            var a = anim_done[0];
            anim_done.RemoveAt(0);
            uint name = nsstring(a.name), yes = objc_new_object("NSNumber", 8);
            mem.write32(yes + 4, 1);
            objc_call(a.del, a.sel, name, yes, a.ctx);
            if (exited) return false;
        }
        // Synthetic touches: a press can stay down for many frames, so the game can
        // drag. Each event carries a phase: 0 = down, 1 = move, 2 = up.
        // Touches the app posted are added in the order they came, so an up and
        // the next down in one frame stay two separate events.
        var evs = new List<TouchEvent>();
        foreach (var ev in touch_events)
            if (ev.frame == frames_run) evs.Add(ev);
        foreach (var ev in touch_queue) { ev.frame = frames_run; evs.Add(ev); }
        touch_queue.Clear();
        // Old landscape apps draw into a portrait window and the core turns that
        // picture for the screen. A touch arrives in screen coordinates; turn it
        // back so the game gets the window coordinates its views are laid out in.
        int present_rot = present_rotation();
        if (present_rot != 0 && evs.Count != 0)
        {
            float sw = (float)ui_fb_w, sh = (float)ui_fb_h;
            float fw = gl_ctx != null ? (float)gl_ctx.fb_w : sh, fh = gl_ctx != null ? (float)gl_ctx.fb_h : sw;
            foreach (var e in evs)
            {
                float x = e.x, y = e.y;
                if (x < 0) x = 0;
                if (x >= sw) x = sw - 1;
                if (y < 0) y = 0;
                if (y >= sh) y = sh - 1;
                if (present_rot == 1)
                {   // screen is the window turned 90 degrees counter-clockwise
                    e.x = (fw - 1) - y * fw / sh;
                    e.y = x * fh / sw;
                }
                else
                {                  // turned clockwise
                    e.x = y * fw / sh;
                    e.y = (fh - 1) - x * fh / sw;
                }
            }
        }
        // Tally the events for the report (the last one in window coordinates).
        foreach (var e in evs)
        {
            touch_count[e.phase == 0 ? 0 : e.phase == 1 ? 1 : 2]++;
            touch_report_x = e.x; touch_report_y = e.y;
            touch_report_to = "";
        }
        // A press on a stored UIControl action runs it first: buttons in a message
        // box are UIKit views over a GL view, and the GL view would take the tap.
        foreach (var e in evs)
        {
            if (e.phase != 0) continue;
            tap_controls(e.x, e.y);
            if (exited) break;
        }
        if (exited) return false;
        // Games without a view controller route touches to the application delegate
        // (it is the first responder of the window's responder chain).
        string class_of(uint o)
        {
            string s = objc_class_name_at(mem.read32(o));
            if (s.Length == 0) { if (objc_obj_class.TryGetValue(o, out string cn)) s = cn; }
            return s;
        }
        uint vc = 0;
        string vcls = "";
        if (evs.Count != 0)
        {
            var cands = new List<uint>();
            // The view under the finger takes the touch first, as UIKit does. A game's
            // own GL view gets its touches this way whatever its class is called.
            if (ui_window != 0)
            {
                uint hit = view_hit_test(ui_window, evs[0].x, evs[0].y);
                for (int hop = 0; hop < 8 && hit != 0; hop++)
                {
                    cands.Add(hit);
                    if (!view_superview.TryGetValue(hit, out uint sup)) break;
                    hit = sup;
                }
            }
            foreach (var kv in objc_obj_class)
                if (kv.Value == "EAGLView") cands.Add(kv.Key);   // the GL view handles touches itself
            cands.Add(last_view_controller);
            cands.Add(ui_delegate);
            cands.Add(ui_window);
            foreach (uint cand in cands)
            {
                if (cand == 0) continue;
                string s = class_of(cand);
                if (s.Length != 0 && objc_responds_to(s, "touchesBegan:withEvent:")) { vc = cand; vcls = s; break; }
            }
        }
        if (vc != 0)
        {
            foreach (var e in evs)
            {
                // Previous sample of the same finger. A new press starts still (no
                // movement), a move reports where the finger was on the last frame.
                touch_prev_x = touch_x; touch_prev_y = touch_y;
                if (e.phase == 0) { touch_prev_x = e.x; touch_prev_y = e.y; touch_tap_count = 1; }
                touch_x = e.x; touch_y = e.y;
                touch_phase = e.phase == 0 ? 1 : e.phase == 1 ? 2 : 3;   // UITouchPhaseBegan/Moved/Ended
                // The same UITouch object for the whole press: UIKit hands the began,
                // moved and ended callbacks the same one, and a game that keeps it in a
                // table to find the release needs that to be true here too.
                if (e.phase == 0 || touch_obj == 0) touch_obj = objc_new_object("UITouch", 12);
                uint tx = touch_obj;
                mem.write32(tx + 4, float_to_bits(e.x));
                mem.write32(tx + 8, float_to_bits(e.y));
                touch_view = vc;
                // The set of touches, in the same shape as our arrays (count then a
                // pointer to the objects), because a game walks it with fast
                // enumeration: [touches countByEnumeratingWithState:objects:count:].
                uint ts = objc_new_object("NSSet", 8);
                uint slot = guest_alloc(4);
                mem.write32(slot, tx);
                mem.write32(ts + 4, 1);
                mem.write32(ts + 8, slot);
                touch_ui_obj = tx; touch_set_obj = ts;
                uint ev = objc_new_object("UIEvent", 8);   // the game reads [event allTouches]
                string sel = e.phase == 0 ? "touchesBegan:withEvent:"
                           : e.phase == 1 ? "touchesMoved:withEvent:" : "touchesEnded:withEvent:";
                bool takes = objc_responds_to(vcls, sel);
                if (takes) { touch_report_to = vcls; objc_call(vc, sel, ts, ev); }
                if (Environment.GetEnvironmentVariable("ASTRAL_TOUCHDBG") != null)
                    note("\n[dbg] touch " + sel + " at " + (int)e.x + "," + (int)e.y +
                         " to " + vcls + (takes ? " (sent)" : " (no method)"));
                if (exited) break;
            }
            note("\n[dbg] touch events at frame " + frames_run + " to " + vcls);
        }
        // sample watched outlets (ball, paddle) every 30 frames
        if ((frames_run % 30) == 0)
        {
            foreach (var kv in watch_objs)
            {
                uint o = kv.Value;
                float x = f32b(mem.read32(o + 4)) + f32b(mem.read32(o + 12)) / 2;
                float y = f32b(mem.read32(o + 8)) + f32b(mem.read32(o + 16)) / 2;
                if (!watch_tracks.TryGetValue(kv.Key, out var tr)) { tr = new List<PairF>(); watch_tracks[kv.Key] = tr; }
                tr.Add(new PairF(x, y));
            }
        }
        return !exited;
    }

    public void install_objc_hle_ui(Fwd F)
    {
        // ---- UIApplication and the event loop entry point
        F["_UIApplicationMain"] = (Core c) =>
        {
            uint principal = c.arg(2), @delegate = c.arg(3);
            string dname = @delegate != 0 ? c.nsstring_read(@delegate) : "";
            if (dname.Length == 0)
            {
                // Delegate is normally instantiated from MainWindow.nib; we skip NIB loading and
                // use the app delegate class compiled into the binary (the *AppDelegate convention).
                foreach (var kv in c.objc_classes)
                    if (kv.Key.Length >= 11 && kv.Key.EndsWith("AppDelegate", StringComparison.Ordinal)) { dname = kv.Key; break; }
            }
            string pname = principal != 0 ? c.nsstring_read(principal) : "UIApplication";
            if (c.ui_app == 0) c.ui_app = c.objc_new_object(pname);
            uint del = 0;
            if (dname.Length != 0)
            {
                uint dcls = c.objc_class_addr(dname);
                del = c.objc_call(dcls, "alloc");
                c.log.Append("\n[dbg] delegate class '" + dname + "' alloc -> " + del);
                del = c.objc_call(del, "init");
                c.log.Append("\n[dbg] init -> " + del);
                c.ui_delegate = del;
            }
            // iOS loads the main nib (NSMainNibFile) before -applicationDidFinishLaunching: it
            // builds the window, the view controllers and the delegate's outlets.
            if (del != 0 && c.main_nib.Length != 0)
            {
                string dir = c.bundle_dir.Length == 0 ? c.game_dir : c.bundle_dir;
                if (dir.Length != 0)
                {
                    uint win = 0;
                    string path;
                    if (!c.nib_path(c.main_nib, out path)) path = dir + "/" + c.main_nib + ".nib";
                    uint[] winbox = new uint[1];
                    if (c.load_nib(path, del, out _, dname, winbox))
                    {
                        win = winbox[0];
                        if (win != 0) c.ui_window = win;
                        c.log.Append("\n[nib] main nib " + c.main_nib + " loaded" + (win != 0 ? " window " + win : " (no window)"));
                    }
                    else c.log.Append("\n[nib] main nib " + c.main_nib + " not loaded");
                }
            }
            if (c.ui_window == 0)
            {
                c.ui_window = c.objc_new_object("UIWindow");
                c.set_rect(c.ui_window, 0, 0, 320, 480);
                c.mem.write32(c.ui_window + 20, b32(1.0f));
            }
            // Real UIKit lays out the views when the window becomes visible, before the
            // first draw. EAGLView builds its GL framebuffer and reads the drawable size
            // in -layoutSubviews, so -startDrawing gets a zero size without this pass.
            c.layout_guest_views();
            if (del != 0)
            {
                if (c.ui_window != 0 && c.objc_responds_to(dname, "setWindow:")) c.objc_call(del, "setWindow:", c.ui_window);
                bool a = c.objc_responds_to(dname, "applicationDidFinishLaunching:");
                bool b = c.objc_responds_to(dname, "application:didFinishLaunchingWithOptions:");
                c.log.Append("\n[dbg] responds didFinishLaunching(old/new): " + (a ? "1" : "0") + "/" + (b ? "1" : "0"));
                if (a) c.objc_call(del, "applicationDidFinishLaunching:", c.ui_app);
                else if (b) c.objc_call(del, "application:didFinishLaunchingWithOptions:", c.ui_app, 0);
            }
            else c.log.Append("\n[dbg] delegate name empty!");
            if (c.stop_after_hle) return;   // nested failure already recorded the real stop reason
            if (c.objc_responds_to(dname, "applicationDidBecomeActive:"))
            {
                c.objc_call(del, "applicationDidBecomeActive:", c.ui_app);
                if (c.stop_after_hle) return;
                c.log.Append("\n[dbg] didActive ok");
            }
            else c.log.Append("\n[dbg] didActive not implemented in game");
            // A landscape app that never asked UIKit to turn its window through
            // -[UIApplication setStatusBarOrientation:] lays out in the landscape
            // interface. Its window and the views that fill the screen get that size
            // now, before the first frame, so a game that builds its view from the
            // screen bounds draws a landscape picture straight into a landscape window.
            if (c.ui_fb_w > c.ui_fb_h && !c.ui_self_turned) c.make_window_landscape();
            if (c.state_addr != 0) c.log.Append("\n[dbg] post-launch state=" + c.mem.read32(c.state_addr) + " flag=" + c.mem.read32(c.sound_flag_addr));
            if (c.state_addr != 0) c.log.Append("\n[dbg] post-launch state=" + c.mem.read32(c.state_addr) + " flag=" + c.mem.read32(c.sound_flag_addr));
            if (c.state_addr != 0) { G.g_watch_addr = c.state_watch != 0 ? c.state_watch : c.state_addr; G.g_watch_log = ObjcHleUiLocal.g_watch_buf; ObjcHleUiLocal.g_watch_buf.Clear(); }
            c.log.Append("\n[dbg] watch armed=" + (G.g_watch_addr != 0 ? "yes" : "no"));   // arm the watch before the first frame
            // ---- run loop: fire scheduled NSTimers (the game loop) frame by frame.
            // A game can also drive itself from a thread it started, with no timer.
            if (c.ns_timers.Count == 0 && c.threads.Count == 0)
            {
                c.stop_after_hle = true;
                // The launch may already have stopped the run (an exception, a missing
                // call). That reason is the useful one, so keep it.
                if (c.stop_reason.Length == 0) c.stop_reason = "Reached the UIApplication event loop (no timers scheduled)";
                return;
            }
            if (c.session_mode)
            {
                c.session_ready = true;
                c.stop_after_hle = true;
                c.stop_reason = "session ready";
                return;
            }
            while (c.frames_run < c.runloop_frames && !c.exited && c.run_frame()) { }
            c.stop_after_hle = true;
            c.stop_reason = "Event loop ran " + c.frames_run + " frame(s) of scheduled timers";
        };
        // ---- NSThread: the engine thread runs on our frame loop
        F["NSThread|alloc"] = (Core c) => { c.ret(c.objc_new_object("NSThread", 24)); };
        F["NSThread|init"] = (Core c) => { c.ret(c.cpu.r[0]); };
        F["NSThread|initWithTarget:selector:object:"] = (Core c) =>
        {
            uint o = c.cpu.r[0];
            c.mem.write32(o + 8, c.oarg(0));    // target
            c.mem.write32(o + 12, c.oarg(1));   // selector
            c.mem.write32(o + 16, c.oarg(2));   // argument
            c.ret(o);
        };
        F["NSThread|start"] = (Core c) =>
        {
            uint o = c.cpu.r[0];
            c.start_guest_thread(c.mem.read32(o + 8), c.mem.read32(o + 12), c.mem.read32(o + 16));
            c.ret(0);
        };
        F["NSThread|detachNewThreadSelector:toTarget:withObject:"] = (Core c) =>
        {
            c.start_guest_thread(c.oarg(1), c.oarg(0), c.oarg(2));
            c.ret(0);
        };
        F["NSObject|performSelectorOnMainThread:withObject:waitUntilDone:"] = (Core c) =>
        {
            // A game posts its main loop this way from its engine thread. Run it as its
            // own guest thread, so it can give the frame back when it presents, and
            // drop a repeat while that loop is already running.
            uint target = c.cpu.r[0], sel = c.oarg(0), arg = c.oarg(1);
            // One step of the game's loop per frame: a post that is already waiting is
            // dropped, so a fast engine loop cannot pile up work.
            foreach (var mc in c.main_queue)
                if (mc.sel == sel) { c.ret(0); return; }
            c.main_queue.Add(new MainCall { target = target, sel = sel, arg = arg });
            c.ret(0);
        };
        F["NSObject|performSelectorOnMainThread:withObject:waitUntilDone:modes:"] = F["NSObject|performSelectorOnMainThread:withObject:waitUntilDone:"];
        // The frame loop is the main thread; a guest thread we started is not.
        F["NSThread|isMainThread"] = (Core c) =>
        {
            uint v = c.thread_running ? 0u : 1u;
            if (Environment.GetEnvironmentVariable("ASTRAL_SELDBG") != null)
            {
                if (++ObjcHleUiLocal.ismain_n <= 20)
                    Console.Error.Write($"isMainThread self={c.cpu.r[0]:x8} -> {v} (thread={(c.thread_running ? 1 : 0)} idx={c.thread_index})\n");
            }
            c.ret(v);
        };
        F["NSThread|isMultiThreaded"] = (Core c) => { c.ret(1); };
        // The same thread must give the same object: the engine compares the two.
        F["NSThread|currentThread"] = (Core c) =>
        {
            if (Environment.GetEnvironmentVariable("ASTRAL_SELDBG") != null)
            {
                if (++ObjcHleUiLocal.curthread_n <= 6)
                {
                    uint pc = c.cpu.r[15] & ~1u, lr = c.cpu.r[14] & ~1u, fp = c.cpu.r[11];
                    Console.Error.Write($"currentThread pc={pc:x8} lr={lr:x8} self={c.cpu.r[0]:x8} thread={(c.thread_running ? 1 : 0)} {c.symbol_near(lr)}\n");
                    for (int i = 0; i < 6 && fp >= 0x1000 && fp < 0xfff00000u; i++)
                    {
                        uint nfp = c.mem.read32(fp), ret = c.mem.read32(fp + 4);
                        Console.Error.Write($"   frame {i} ret={ret & ~1u:x8} {c.symbol_near(ret & ~1u)}\n");
                        if (nfp <= fp) break;
                        fp = nfp;
                    }
                }
            }
            if (c.thread_running && c.thread_index < (uint)c.threads.Count)
            {
                GuestThread th = c.threads[(int)c.thread_index];
                if (th.obj == 0) th.obj = c.objc_new_object("NSThread", 24);
                c.ret(th.obj);
                return;
            }
            if (c.ns_main_thread == 0) c.ns_main_thread = c.objc_new_object("NSThread", 24);
            c.ret(c.ns_main_thread);
        };
        F["NSThread|mainThread"] = (Core c) =>
        {
            if (c.ns_main_thread == 0) c.ns_main_thread = c.objc_new_object("NSThread", 24);
            c.ret(c.ns_main_thread);
        };
        F["NSThread|sleepForTimeInterval:"] = (Core c) => { c.ret(0); };
        F["NSThread|sleepUntilDate:"] = (Core c) => { c.ret(0); };
        F["NSThread|isExecuting"] = (Core c) => { c.ret(1); };
        F["NSThread|isFinished"] = (Core c) => { c.ret(0); };
        F["NSThread|setName:"] = (Core c) => { c.ret(0); };
        F["NSThread|name"] = (Core c) => { c.ret(0); };
        F["UIApplication|sharedApplication"] = (Core c) =>
        {
            if (c.ui_app == 0) c.ui_app = c.objc_new_object("UIApplication");
            c.ret(c.ui_app);
        };
        F["UIApplication|delegate"] = (Core c) => { c.ret(c.ui_delegate); };
        F["UIApplication|setDelegate:"] = (Core c) => { c.ui_delegate = c.oarg(0); c.ret(0); };
        F["UIApplication|setStatusBarHidden:"] = (Core c) => { c.ret(0); };
        foreach (string n in new[] { "UIApplication|setIdleTimerDisabled:", "UIApplication|setStatusBarStyle:",
                                     "UIApplication|setStatusBarOrientation:animated:", "UIApplication|setKeepAliveInBackground:",
                                     "UIApplication|cancelBeginBackgroundTask:", "UIApplication|registerForRemoteNotificationTypes:" })
            F[n] = (Core c) => { c.ret(0); };
        F["UIApplication|setStatusBarHidden:animated:"] = (Core c) => { c.ret(0); };
        F["UIApplication|setStatusBarStyle:"] = (Core c) => { c.ret(0); };
        F["UIApplication|setStatusBarOrientation:"] = (Core c) =>
        {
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
        F["UIApplication|setNetworkActivityIndicatorVisible:"] = (Core c) => { c.ret(0); };
        F["UIApplication|openURL:"] = (Core c) => { c.ret(1); };

        // ---- UIWindow / UIView
        // The real UIView geometry, hierarchy and hidden/alpha state live in uikit.cpp.
        // Do not register no-op versions here: a later entry would overwrite them and
        // the compositor would ignore -setFrame:, -setHidden: and -addSubview:.
        // A nib stores its window hidden. This call shows it and makes it the screen the core composes.
        F["UIWindow|makeKeyAndVisible"] = (Core c) =>
        {
            uint self = c.cpu.r[0];
            c.ui_window = self;
            c.mem.write32(self + 24, 0);
            c.mem.write32(self + 20, b32(1.0f));
            c.ret(0);
        };
        F["UIApplication|keyWindow"] = (Core c) => { c.ret(c.ui_window); };
        F["UIView|sizeWithFont:"] = (Core c) => { if (c.objc_stret_dest != 0) { c.mem.write32(c.objc_stret_dest, 0); c.mem.write32(c.objc_stret_dest + 4, 0); } };
        F["UIView|layer"] = (Core c) =>
        {
            uint self = c.cpu.r[0];
            uint lay = c.objc_obj_payload.TryGetValue(self, out uint pv) ? pv : 0;
            if (lay == 0) { lay = c.objc_new_object("CAEAGLLayer", 16); c.objc_obj_payload[self] = lay; }
            c.ret(lay);
        };
        F["CAEAGLLayer|setDrawableProperties:"] = (Core c) => { c.ret(0); };
        F["CAEAGLLayer|setOpaque:"] = (Core c) => { c.ret(0); };

        // ---- EAGLContext (OpenGLES.framework)
        F["EAGLContext|initWithAPI:"] = (Core c) => { c.ret(c.cpu.r[0]); };
        F["EAGLContext|setCurrentContext:"] = (Core c) => { c.ret(1); };
        F["EAGLContext|currentContext"] = (Core c) => { c.ret(c.cpu.r[0]); };
        F["EAGLContext|renderbufferStorage:fromDrawable:"] = (Core c) =>
        {
            // The drawable is the CAEAGLLayer of the EAGL view. Its size is the view's
            // frame, as on the device: an old landscape app has a portrait 320x480
            // window even though the screen around it is landscape. A game reads this
            // size back through glGetRenderbufferParameterivOES. Without a view to
            // ask, keep the size the session composes at.
            uint drawable = c.oarg(1);
            bool sized = false;
            if (c.gl_ctx != null && drawable != 0)
            {
                foreach (var kv in c.objc_obj_payload)
                {
                    if (kv.Value != drawable) continue;
                    float w = fbits(c.mem.read32(kv.Key + 12));
                    float h = fbits(c.mem.read32(kv.Key + 16));
                    if (w >= 1 && h >= 1 && w <= 4096 && h <= 4096)
                    {
                        c.gl_ctx.resize_fb((uint)w, (uint)h);
                        sized = true;
                        break;
                    }
                }
            }
            if (c.gl_ctx != null && !sized) c.gl_ctx.resize_fb(c.ui_fb_w, c.ui_fb_h);
            c.ret(1);
        };
        // One presented frame is one emulated frame: an engine thread that draws
        // here gives the frame back to us, so it runs at the pace of the game, not
        // as fast as the host can go.
        F["EAGLContext|presentRenderbuffer:"] = (Core c) =>
        {
            // A thread that presents gives the rest of its slice back. A call the frame
            // loop runs for a thread must run to its end: cutting it there would leave
            // the game's own method half done and its stack frame abandoned.
            if (c.thread_running) { c.thread_yield = true; c.stop_after_hle = true; }
            c.ret(1);
        };

        // ---- NSNumber
        F["NSNumber|numberWithBool:"] = (Core c) => { uint o = c.objc_new_object("NSNumber", 8); c.mem.write32(o + 4, c.oarg(0) != 0 ? 1u : 0u); c.ret(o); };
        F["NSNumber|numberWithInt:"] = (Core c) => { uint o = c.objc_new_object("NSNumber", 8); c.mem.write32(o + 4, c.oarg(0)); c.ret(o); };
        F["NSNumber|numberWithUnsignedInt:"] = F["NSNumber|numberWithInt:"];
        F["NSNumber|numberWithFloat:"] = (Core c) => { uint o = c.objc_new_object("NSNumber", 8); c.mem.write32(o + 4, c.oarg(0)); c.ret(o); };
        F["NSNumber|numberWithDouble:"] = (Core c) => { uint o = c.objc_new_object("NSNumber", 8); c.mem.write32(o + 4, c.oarg(0)); c.ret(o); };
        // A JSON parser reads every number as NSDecimalNumber. This store keeps the
        // value where NSNumber's readers look for it, as a float.
        F["NSDecimalNumber|decimalNumberWithString:"] = (Core c) =>
        {
            float f = ObjcHleUiLocal.atof(c.nsstring_read(c.oarg(0)));
            uint bits = BitConverter.SingleToUInt32Bits(f);
            uint o = c.objc_new_object("NSDecimalNumber", 8);
            c.mem.write32(o + 4, bits);
            c.ret(o);
        };
        F["NSDecimalNumber|floatValue"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
        F["NSDecimalNumber|doubleValue"] = F["NSDecimalNumber|floatValue"];
        F["NSDecimalNumber|intValue"] = (Core c) => { c.ret((uint)(int)f32b(c.mem.read32(c.cpu.r[0] + 4))); };
        F["NSDecimalNumber|stringValue"] = (Core c) =>
        {
            string b = ObjcHleUiLocal.format_g(f32b(c.mem.read32(c.cpu.r[0] + 4)));
            c.ret(c.nsstring(b));
        };
        F["NSNumber|boolValue"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 4) != 0 ? 1u : 0u); };
        F["NSNumber|intValue"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
        F["NSNumber|unsignedIntValue"] = F["NSNumber|intValue"];
        F["NSNumber|floatValue"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
        F["NSNumber|doubleValue"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
    }
}
