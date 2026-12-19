// AstralHLE core (C#): run loop, session stepping, reports and relocations.
// Port of app/src/main/cpp/core_run.cpp.
using System;
using System.Collections.Generic;
using System.Text;

namespace AstralHLE;

public partial class Core
{
    private static class CoreRunLocal
    {
        // The environment does not change during a run: read it once, not per call.
        public static readonly bool env_trace = Environment.GetEnvironmentVariable("ASTRAL_TRACE") != null;
        public static readonly bool env_nan = Environment.GetEnvironmentVariable("ASTRAL_NAN") != null;

        public sealed class CpuState
        {
            public uint[] r = new uint[16];
            public bool N, Z, C, V, thumb;
            public uint tls;
            public uint[] s = new uint[64];
            public uint fpscr;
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
            c.last_insn = st.last_insn; c.trap_index = st.trap_index; c.swi_num = st.swi_num;
            Array.Copy(st.ring, c.ring, 256); c.ringpos = st.ringpos;
            c.prev_pc = st.prev_pc; c.prev_thumb = st.prev_thumb; c.undef_note = st.undef_note;
        }

        public static string stop_text(Core c, Stop s)
        {
            switch (s)
            {
                case Stop.Limit: return "stopped: instruction limit reached";
                case Stop.Undefined:
                    return "stopped: unsupported instruction " + hex(c.cpu.last_insn) + " at " +
                           hex(c.cpu.r[15] - (c.cpu.thumb ? 2u : 4u)) + " (" + c.cpu.undef_note + ")";
                case Stop.Fault:
                    return "stopped: memory access fault at " + hex(c.mem.fault_addr) + (c.mem.fault_write ? " (write)" : " (read)") +
                           ", pc=" + hex(c.cpu.r[15]);
                case Stop.Swi:
                    return "stopped: system call (SWI #" + c.cpu.swi_num + ") at " + hex(c.cpu.r[15]) + ", r12=" + (int)c.cpu.r[12];
                case Stop.Returned: return "returned normally";
                default: return "stopped";
            }
        }
    }

    public uint call_guest(uint addr, params uint[] args)
    {
        var saved = CoreRunLocal.save_cpu(cpu);
        int i = 0;
        foreach (uint a in args) { if (i < 4) cpu.r[i] = a; i++; }
        cpu.r[14] = Const.RET_SENTINEL; cpu.thumb = (addr & 1) != 0; cpu.r[15] = addr & ~1u;
        Stop s = pump(budget_limit(200000000UL));
        uint result = cpu.r[0];
        ulong ic = cpu.icount;
        if (s == Stop.Returned)
        {
            CoreRunLocal.restore_cpu(cpu, saved);
            cpu.icount = ic;
            cpu.r[0] = result;
        }
        return result;
    }

    public bool dispatch_trap()
    {
        uint id = cpu.trap_index;
        if (id == 0 || id >= (uint)trap_names_.Count)
        {
            stop_reason = "jump to invalid trap address " + hex(cpu.r[15]);
            return false;
        }
        string name = trap_names_[(int)id];
        if (CoreRunLocal.env_trace && objc_trace.Count < 3000) objc_trace.Add("(imp) " + name);
        if (name.StartsWith("_objc_msgSend"))
        {
            bool stret = name.Contains("_stret");
            bool sup = name.Contains("Super");
            bool super2 = name.Contains("Super2");
            uint self = 0, sel = 0, start = 0;
            objc_arg_base = stret ? 3 : 2;
            objc_stret_dest = 0;
            if (stret && sup) { self = mem.read32(cpu.r[1]); sel = cpu.r[2]; objc_stret_dest = cpu.r[0]; start = mem.read32(cpu.r[1] + 4); }
            else if (stret) { self = cpu.r[1]; sel = cpu.r[2]; objc_stret_dest = cpu.r[0]; }
            else if (sup) { self = mem.read32(cpu.r[0]); sel = cpu.r[1]; start = mem.read32(cpu.r[0] + 4); }
            else { self = cpu.r[0]; sel = cpu.r[1]; }
            // The super_class field can be a classref: a slot that holds the class.
            if (start != 0 && objc_class_name_at(start).Length == 0)
            {
                uint inner = mem.read32(start);
                if (objc_class_name_at(inner).Length != 0) start = inner;
            }
            // objc_msgSendSuper2 passes the receiver's own class; lookup starts at its superclass.
            if (super2 && start != 0) start = objc_superclass(start);
            if (CoreRunLocal.env_trace && objc_trace.Count < 3000) objc_trace.Add("sel:" + mem.cstring(sel, 80));
            if (Environment.GetEnvironmentVariable("ASTRAL_MSGS") != null) msg_import = name;
            int r = objc_send(self, sel, start);
            if (Environment.GetEnvironmentVariable("ASTRAL_TRAPDBG") != null)
                Console.Error.Write($"TRAP {name} self={self:x8} sel={mem.cstring(sel, 80)} lr={cpu.r[14]:x8} sp={cpu.r[13]:x8} r={r} stop={(stop_after_hle ? 1 : 0)} reason='{stop_reason}'\n");
            if (r == 0 || exited) return false;
            if (r == 2) return true;   // jumped into a guest IMP: run it, lr still points at the caller
            if (stop_after_hle) { stop_after_hle = false; return false; }
            cpu.return_from_trap();
            if (Environment.GetEnvironmentVariable("ASTRAL_TRAPDBG") != null)
                Console.Error.Write($"TRAPRET pc={cpu.r[15]:x8} thumb={(cpu.thumb ? 1 : 0)} stop={(stop_after_hle ? 1 : 0)}\n");
            return true;
        }
        // One cache entry per trap: a C call then costs a list index, not a string
        // hash. The table never changes after the HLE install.
        if (trap_fn_state_.Count < trap_names_.Count)
        {
            while (trap_fn_state_.Count < trap_names_.Count)
            {
                trap_fn_state_.Add(0);
                trap_fn_cache_.Add(null);
            }
        }
        if (trap_fn_state_[(int)id] == 0)
        {
            if (fns.TryGetValue(name, out var fn)) { trap_fn_cache_[(int)id] = fn; trap_fn_state_[(int)id] = 1; }
            else trap_fn_state_[(int)id] = 2;
        }
        hle_calls++;
        // The last-call list is for the boot report only: a live session must not pay
        // for a string copy on every call.
        if (!session_ready)
        {
            recent_calls.Add(name);
            if (recent_calls.Count > 24) recent_calls.RemoveAt(0);
        }
        if (last_imp != name) last_imp = name;
        if (trap_fn_state_[(int)id] == 2)
        {
            stop_pc = cpu.r[14] & ~1u;
            stop_import = name;
            bool known = objc_missed.Contains("(import) " + name);
            bool can_continue = !known && objc_missed.Count < 64;
            if (can_continue) objc_missed.Add("(import) " + name);
            if (force_run || can_continue)
            {
                // The call returns 0 (nil/NULL). Force run keeps going with no cap.
                cpu.r[0] = 0;
                cpu.return_from_trap();
                return true;
            }
            string sym = symbol_near(stop_pc);
            stop_reason = "reached an import that is not implemented yet: " + name + " (called from " + hex(stop_pc) +
                          (sym.Length == 0 ? "" : " in " + sym) + ")";
            return false;
        }
        var hfn = trap_fn_cache_[(int)id];
        hfn(this);
        if (exited) return false;
        if (stop_after_hle) { stop_after_hle = false; return false; }
        cpu.return_from_trap();
        return true;
    }

    public Stop pump(ulong limit)
    {
        // ASTRAL_TRACE=1 prints progress to stderr: it shows where a game hangs.
        bool trace = Environment.GetEnvironmentVariable("ASTRAL_TRACE") != null;
        ulong next_report = 0;
        while (true)
        {
            if (cpu.icount >= limit)
            {
                // The budget covers the boot only. A live session must keep running after
                // it, or the game stops by itself a few seconds after it starts.
                if (insn_budget != 0 && cpu.icount >= insn_budget && !exited && !live_session())
                {
                    exited = true;
                    if (stop_reason.Length == 0) stop_reason = "instruction budget reached";
                }
                return Stop.Limit;
            }
            if (trace && cpu.icount >= next_report)
            {
                Console.Error.Write($"TRACE icount={cpu.icount} pc=0x{cpu.r[15]:x8} hle={hle_calls} last={last_imp} (call {recent_calls.Count}/{(recent_calls.Count == 0 ? "" : recent_calls[recent_calls.Count - 1])})\n");
                next_report = cpu.icount + 200000;
            }
            Stop s = cpu.run(limit - cpu.icount);
            if (s == Stop.Trap) { if (!dispatch_trap()) return Stop.Trap; continue; }
            // ASTRAL_FAULTDBG=1 shows the registers at a fault: the register that holds
            // the small address names what the guest dereferenced as nil.
            bool fault_dbg = s == Stop.Fault && Environment.GetEnvironmentVariable("ASTRAL_FAULTDBG") != null;
            if (fault_dbg)
            {
                var sb = new StringBuilder("PCS");
                for (int k = 0; k < 256; k++) sb.Append($" {(cpu.ring[(int)((cpu.ringpos + (uint)k) & 255u)] & ~1u):x8}");
                Console.Error.Write(sb.Append("\n").ToString());
                var sb2 = new StringBuilder("STACK");
                for (uint k = 0; k < 40; k++) sb2.Append($" {mem.read32(cpu.r[13] + k * 4):x8}");
                Console.Error.Write(sb2.Append("\n").ToString());
                // Name the objects the faulting code held: the one that is nil names the
                // resource or object the game expected and did not get.
                string cl = "";
                for (int k = 0; k < 8; k++)
                {
                    uint o = cpu.r[k];
                    string n = o != 0 ? objc_class_name_at(mem.read32(o)) : "";
                    if (n.Length == 0) { if (objc_obj_class.TryGetValue(o, out var cn)) n = cn; }
                    if (n.Length != 0) cl += " r" + k + "=" + n;
                }
                if (cl.Length != 0) Console.Error.Write("REGS" + cl + "\n");
                Console.Error.Write($"FAULT pc=0x{cpu.r[15]:x8} addr=0x{mem.fault_addr:x8} {(mem.fault_write ? "write" : "read")} lr=0x{cpu.r[14]:x8} sp=0x{cpu.r[13]:x8} r0=0x{cpu.r[0]:x8} r1=0x{cpu.r[1]:x8} r2=0x{cpu.r[2]:x8} r3=0x{cpu.r[3]:x8} r4=0x{cpu.r[4]:x8} r5=0x{cpu.r[5]:x8} r6=0x{cpu.r[6]:x8} r7=0x{cpu.r[7]:x8} last={last_imp} caller={symbol_near(cpu.r[14] & ~1u)}\n");
            }
            return s;
        }
    }

    public string run_report(string path, ulong max_insns)
    {
        log.Clear(); stop_reason = "";
        // The build stamp names the core that wrote this report.
        log.Append("AstralHLE core 0.2.0 (build C# port, " + eh_code_tag() + ")\n");
        {
            int slash = path.LastIndexOf('/');
            game_dir = slash < 0 ? "." : path.Substring(0, slash);
        }
        if (!load_file(path)) return log.ToString();
        insn_budget = cpu.icount + max_insns;
        log.Append($"Binary: {info.arch_name()}{(info.fat ? " (fat)" : "")}, minimum iOS {info.minos >> 16}.{(info.minos >> 8) & 255}, {(info.has_crypt ? "decrypted" : "no encryption info")}\n");
        if (info.minos == 0)
        {
            string cur = log.ToString();
            int k = cur.LastIndexOf(", minimum iOS 0.0", StringComparison.Ordinal);
            if (k >= 0)
            {
                log.Remove(k, 17);
                log.Insert(k, ", minimum iOS not specified");
            }
        }
        log.Append("Libraries: ").Append(info.dylibs.Count).Append(", entry point ").Append(hex(info.entry_pc)).Append(info.entry_thumb ? " (Thumb)" : " (ARM)").Append("\n");
        if ((info.cpusubtype & 0xff) >= 9) log.Append("Note: ARMv7 code can use Thumb-2/NEON, which this core does not support yet.\n");
        if (info.has_dyld_info) log.Append("Note: compressed dyld info found (not supported yet, imports may be unbound).\n");
        // static initializers, then the program entry point (as dyld would do)
        Stop s = Stop.Returned;
        uint argc = 1;
        foreach (var sec in info.secs)
        {
            if (sec.type() != 9) continue;
            for (uint i = 0; i < sec.size / 4 && s == Stop.Returned && !exited; i++)
            {
                uint fn = mem.read32(sec.addr + i * 4);
                if (fn == 0) continue;
                s = Stop.Returned;
                uint sp0 = cpu.r[13];
                var saved = CoreRunLocal.save_cpu(cpu);
                cpu.r[0] = argc; cpu.r[1] = argv_ptr_; cpu.r[2] = envp_ptr_; cpu.r[3] = apple_ptr_;
                cpu.r[14] = Const.RET_SENTINEL; cpu.thumb = (fn & 1) != 0; cpu.r[15] = fn & ~1u;
                s = pump(max_insns);
                if (s == Stop.Returned)
                {
                    ulong ic = cpu.icount;
                    CoreRunLocal.restore_cpu(cpu, saved);
                    cpu.icount = ic;
                    cpu.r[13] = sp0;
                }
                else break;
            }
        }
        if (s == Stop.Returned && !exited)
        {
            cpu.r[15] = info.entry_pc & ~1u; cpu.thumb = info.entry_thumb; cpu.r[14] = Const.RET_SENTINEL;
            s = pump(max_insns);
        }
        log.Append("\nRAM limit: ").Append(ram_limit_mb).Append(" MB, game heap in use: ").Append(live_bytes_ / 1024).Append(" KB").Append(ram_limit_hit ? " (limit reached, malloc returned NULL)" : "").Append("\n");
        log.Append("\nRun result: ");
        if (exited) log.Append("program called exit(").Append(exit_code).Append(")").Append(stop_reason.Length == 0 ? "" : " - " + stop_reason);
        else if (stop_reason.Length != 0 && s == Stop.Trap) log.Append(stop_reason);
        else log.Append(CoreRunLocal.stop_text(this, s));
        if (stop_pc == 0) stop_pc = cpu.r[15];
        log.Append("\nInstructions executed: ").Append(cpu.icount).Append(", HLE calls: ").Append(hle_calls).Append("\n");
        log.Append("GL draws: ").Append(gl_draws).Append(", texImage2D: ").Append(gl_teximgs).Append("\n");
        log.Append("Frames composed: ").Append(ui_frames).Append("\n");
        log.Append("Force run: ").Append(force_run ? "on (unimplemented calls return nil)" : "off").Append("\n");
        if (Environment.GetEnvironmentVariable("ASTRAL_THREADDBG") != null)
        {
            Console.Error.Write($"THREADS {threads.Count}\n");
            for (int i = 0; i < threads.Count; i++)
                Console.Error.Write($"  th{i} ready={(threads[i].ready ? 1 : 0)} fin={(threads[i].finished ? 1 : 0)} pc={threads[i].regs[15]:x8} lr={threads[i].regs[14]:x8} sp={threads[i].regs[13]:x8} r0={threads[i].regs[0]:x8}\n");
        }
        if (stop_reason.StartsWith("memory read fault") && last_imp.Length != 0) log.Append("fault inside import ").Append(last_imp).Append("\n");
        if (objc_trace.Count != 0)
        {
            log.Append("\nMessage trace (").Append(objc_trace.Count).Append(" dispatched, capped):\n");
            for (int i = 0; i < objc_trace.Count; i++) log.Append("  ").Append(i).Append(". ").Append(objc_trace[i]).Append("\n");
        }
        if (recent_calls.Count != 0)
        {
            log.Append("Last calls: ");
            int from = recent_calls.Count > 10 ? recent_calls.Count - 10 : 0;
            for (int i = from; i < recent_calls.Count; i++) log.Append(recent_calls[i]).Append(i + 1 < recent_calls.Count ? ", " : "");
            log.Append("\n");
        }
        if (objc_missed.Count != 0)
        {
            log.Append("\nObjective-C messages not implemented yet (").Append(objc_missed.Count).Append(" unique):\n");
            for (int i = 0; i < objc_missed.Count && i < 60; i++) log.Append("  [").Append(objc_missed[i]).Append("]\n");
            if (objc_missed.Count > 60) log.Append("  ... and ").Append(objc_missed.Count - 60).Append(" more\n");
        }
        return log.ToString();
    }

    // ------------------------------------------------------------------ live session

    // Boots the game and stops inside UIApplicationMain, just after the launch and
    // the timer setup. The app then calls step_frame() at its own pace.
    public bool start_session(string path, ulong max_insns)
    {
        session_mode = true;
        session_ready = false;
        run_report(path, max_insns);   // stops when UIApplicationMain returns
        return session_ready && !exited;
    }

    public bool step_frame()
    {
        if (!session_ready || exited) return false;
        bool ok = run_frame();
        render_ui();
        ui_frames++;
        return ok;
    }

    // AudioQueue calls a callback for each buffer it has played, so the game can
    // hand in the next piece of a stream. Run the ones that are due now.
    public void run_audio_callbacks()
    {
        if (audio_done.Count == 0) return;
        ulong now = audio.mixed_frames();
        var due = new List<AudioDone>();
        for (int i = 0; i < audio_done.Count;)
        {
            if (audio_done[i].due <= now) { due.Add(audio_done[i]); audio_done.RemoveAt(i); }
            else i++;
        }
        foreach (var d in due) call_guest(d.cb, d.user, d.queue, d.buffer);
    }

    // Touches wait in a queue, in arrival order, for the end of the next frame.
    // The frame number is filled in when the frame delivers them.
    public void post_touch(float x, float y)
    {
        touch_queue.Add(new TouchEvent { frame = 0, x = x, y = y, phase = 0 });   // a tap: press and release in the next frame
        touch_queue.Add(new TouchEvent { frame = 0, x = x, y = y, phase = 2 });
    }

    public void post_touch_down(float x, float y)
    {
        touch_queue.Add(new TouchEvent { frame = 0, x = x, y = y, phase = 0 });
    }

    public void post_touch_move(float x, float y)
    {
        touch_queue.Add(new TouchEvent { frame = 0, x = x, y = y, phase = 1 });
    }

    public void post_touch_up(float x, float y)
    {
        touch_queue.Add(new TouchEvent { frame = 0, x = x, y = y, phase = 2 });
    }

    public string session_report()
    {
        var r = new StringBuilder(log.ToString());
        r.Append("\nRun result: live session, ").Append(frames_run).Append(" frame(s)\n");
        r.Append("Instructions executed: ").Append(cpu.icount).Append(", HLE calls: ").Append(hle_calls).Append("\n");
        r.Append("GL draws: ").Append(gl_draws).Append(", texImage2D: ").Append(gl_teximgs).Append("\n");
        r.Append("Audio: ").Append(audio.stats()).Append("\n");
        r.Append("Frames composed: ").Append(ui_frames).Append("\n");
        r.Append("Screen: ").Append(ui_fb_w).Append("x").Append(ui_fb_h);
        if (gl_ctx != null)
            r.Append(", GL framebuffer: ").Append(gl_ctx.fb_w).Append("x").Append(gl_ctx.fb_h).Append(", picture turn: ").Append(present_rotation());
        r.Append("\n");
        r.Append("Touches: ").Append(touch_count[0]).Append(" down, ").Append(touch_count[1]).Append(" move, ").Append(touch_count[2]).Append(" up");
        if (touch_count[0] + touch_count[1] + touch_count[2] > 0)
            r.Append("; last at ").Append((int)(touch_report_x + 0.5f)).Append(",").Append((int)(touch_report_y + 0.5f))
             .Append(" -> ").Append(touch_report_to.Length == 0 ? "no view" : touch_report_to);
        r.Append("\n");
        r.Append("Force run: ").Append(force_run ? "on (unimplemented calls return nil)" : "off").Append("\n");
        if (objc_missed.Count != 0)
        {
            r.Append("\nCalls not implemented yet (").Append(objc_missed.Count).Append(" unique):\n");
            for (int i = 0; i < objc_missed.Count && i < 60; i++) r.Append("  [").Append(objc_missed[i]).Append("]\n");
        }
        return r.ToString();
    }

    // ------------------------------------------------------------------ Objective-C runtime

    public float oargf(int i)
    {
        float f = bits_to_float(oarg(i));
        // ASTRAL_NAN=1 names the calls that hand the HLE a NaN or infinite float.
        if (CoreRunLocal.env_nan && (float.IsNaN(f) || float.IsInfinity(f)))
            log.Append("\n[NaN] float arg ").Append(i).Append(" in ").Append(recent_calls.Count == 0 ? "?" : recent_calls[recent_calls.Count - 1]);
        return f;
    }

    public bool apply_section_relocs()
    {
        var f = file_bytes_;
        ulong base_off = info.slice_off;
        int applied = 0;
        foreach (var sec in info.secs)
        {
            if (sec.nreloc == 0 || sec.type() == 1) continue;   // skip zero-fill sections
            for (uint i = 0; i < sec.nreloc; i++)
            {
                ulong ro = base_off + sec.reloff + (ulong)i * 8;
                if (ro + 8 > (ulong)f.Count) break;
                uint w0 = (uint)f[(int)ro] | ((uint)f[(int)ro + 1] << 8) | ((uint)f[(int)ro + 2] << 16) | ((uint)f[(int)ro + 3] << 24);
                uint w1 = (uint)f[(int)ro + 4] | ((uint)f[(int)ro + 5] << 8) | ((uint)f[(int)ro + 6] << 16) | ((uint)f[(int)ro + 7] << 24);
                bool scattered = (w0 & 0x80000000u) != 0;
                uint raddr, rsym, rtype, rlen, rvalue = 0;
                bool rextern, rpcrel;
                if (scattered) { raddr = w0 & 0xFFFFFFu; rtype = (w0 >> 28) & 0xF; rlen = (w0 >> 29) & 3; rvalue = w1; rextern = false; rpcrel = ((w0 >> 30) & 1) != 0; rsym = 0; }
                else { raddr = (uint)(int)w0; rsym = w1 & 0xFFFFFFu; rpcrel = ((w1 >> 24) & 1) != 0; rlen = (w1 >> 25) & 3; rextern = ((w1 >> 27) & 1) != 0; rtype = (w1 >> 28) & 0xF; }
                if (rtype == 1) continue;   // PAIR
                if (rlen != 2) continue;    // only 4-byte relocations
                uint target = sec.addr + raddr;
                uint value = 0;
                if (rtype == 2) { i++; value = mem.read32(target); }   // LOCAL_SECTDIFF: existing content is the addend
                else if (rextern)
                {
                    if (rsym >= (uint)info.syms.Count) continue;
                    value = symbol_addr(info.syms[(int)rsym].name);
                }
                else
                {
                    if (rsym >= (uint)info.syms.Count) continue;
                    value = info.syms[(int)rsym].value;
                }
                if (scattered) value += rvalue;
                if (rpcrel) value -= target + 4;
                mem.write32(target, value);
                applied++;
            }
        }
        if (applied != 0) log.Append("Applied ").Append(applied).Append(" section relocations\n");
        return true;
    }
}
