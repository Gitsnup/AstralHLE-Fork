// AstralHLE core (C#): loader, guest allocator, import table and crash trail.
// Port of app/src/main/cpp/core.cpp.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AstralHLE;

// A crash kills the app before it can print a report. The crash trail writes the
// last log lines to <dir>/crash.txt while the game runs, and a clean end removes
// the file, so a file left behind means the last run died.
public static class CrashTrail
{
    private static FileStream g_trail_fd = null;
    private static string g_trail_path = "";

    public static void start(string dir)
    {
        clear();
        if (string.IsNullOrEmpty(dir)) return;
        string path = dir + "/crash.txt";
        try
        {
            g_trail_fd = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            g_trail_path = path;
        }
        catch
        {
            g_trail_fd = null;
            g_trail_path = "";
        }
    }

    public static void beat(ulong frame, string tail)
    {
        if (g_trail_fd == null) return;
        string t = (tail ?? "");
        if (t.Length > 1500) t = t.Substring(t.Length - 1500);
        string text = "\n--- frame " + frame + " ---\n" + t + "\n";
        try
        {
            byte[] b = Encoding.Latin1.GetBytes(text);
            g_trail_fd.Write(b, 0, b.Length);
            g_trail_fd.Flush();
        }
        catch
        {
        }
    }

    public static void clear()
    {
        if (g_trail_fd != null)
        {
            try { g_trail_fd.Close(); } catch { }
            g_trail_fd = null;
        }
        if (!string.IsNullOrEmpty(g_trail_path))
        {
            try { File.Delete(g_trail_path); } catch { }
            g_trail_path = "";
        }
    }
}

public partial class Core
{
    public Core()
    {
        cpu.mem = mem;
        gl_ctx = new GlCtx();
        mem.add_auto(0x2FF00000u, 0x30000000u);   // main thread stack
        mem.add_auto(0x40000000u, 0x60000000u);   // heap
        mem.add_auto(0x70000000u, 0xA0000000u);   // mmap area
        mem.map(Const.TRAP_BASE, Const.TRAP_END - Const.TRAP_BASE); // trap pages readable as data
        install_hle();
        install_objc_hle();
    }

    public static float bits_to_float(uint v)
    {
        return BitConverter.UInt32BitsToSingle(v);
    }

    public uint guest_alloc(uint size)
    {
        uint sz = (size + 15) & ~15u; if (sz == 0) sz = 16;
        if ((ulong)live_bytes_ + sz > (ulong)ram_limit_mb * 1024UL * 1024UL) { ram_limit_hit = true; return 0; }
        live_bytes_ += sz;
        if (free_lists_.TryGetValue(sz, out var fl) && fl.Count > 0)
        {
            uint p0 = fl[fl.Count - 1];
            fl.RemoveAt(fl.Count - 1);
            return p0;
        }
        uint p = heap_ptr_ + 8;
        heap_ptr_ += sz + 16;
        mem.write32(p - 8, sz);
        return p;
    }

    public void guest_free(uint p)
    {
        // Only a block we handed out goes back on the list. A guest also frees
        // pointers that came from elsewhere, and a wrong size would make the
        // allocator hand out a block that is still in use.
        if (p < 0x40000010u || p >= heap_ptr_) return;
        uint sz = mem.read32(p - 8);
        if (sz < 16 || (sz & 15u) != 0) return;
        if ((ulong)p + sz > (ulong)heap_ptr_) return;
        if (live_bytes_ >= sz) live_bytes_ -= sz;
        if (!free_lists_.TryGetValue(sz, out var fl)) { fl = new List<uint>(); free_lists_[sz] = fl; }
        fl.Add(p);
    }

    public uint alloc_cstr(string s)
    {
        byte[] b = Encoding.Latin1.GetBytes(s);
        uint p = guest_alloc((uint)b.Length + 1);
        mem.write_bytes(p, b, b.Length);
        mem.write8(p + (uint)b.Length, 0);
        return p;
    }

    public void @out(string s)
    {
        // A game can print a huge amount (Touch & Go does). Keep the report small.
        const int kLimit = 2 << 20;
        if (log.Length >= kLimit) return;
        string t = s.Length > 4096 ? s.Substring(0, 4096) : s;
        log.Append("  [game] ").Append(t);
        if (t.Length == 0 || t[t.Length - 1] != '\n') log.Append("\n");
    }

    public uint trap_addr(string name)
    {
        if (trap_ids_.TryGetValue(name, out var id0)) return Const.TRAP_BASE + id0 * 4;
        uint id = (uint)trap_names_.Count;
        trap_names_.Add(name); trap_ids_[name] = id;
        return Const.TRAP_BASE + id * 4;
    }

    public uint data_symbol(string name, out bool is_data)
    {
        is_data = true;
        if (data_syms_.TryGetValue(name, out var cached)) return cached;
        uint alloc(uint size)
        {
            uint a0 = data_ptr_;
            data_ptr_ += (size + 15) & ~15u;
            mem.map(a0, size);
            return a0;
        }
        uint a = 0;
        if (name == "___stack_chk_guard") { a = alloc(4); mem.write32(a, 0xA5C3E1F0u); }
        // A constant string in the binary is {isa, flags, data, length}. Its isa names
        // this class reference, so it must hold the NSString class: then a message to
        // @"..." reaches the NSString handlers, and nsstring_read reads its +8 word.
        else if (name == "___CFConstantStringClassReference") { a = alloc(4); mem.write32(a, objc_class_addr("NSString")); }
        else if (name == "___stderrp" || name == "___stdoutp" || name == "___stdinp")
        {
            uint file = alloc(88); mem.write32(file + 0x40, (uint)(name == "___stdinp" ? 0 : (name == "___stdoutp" ? 1 : 2)));
            a = alloc(4); mem.write32(a, file);
        }
        else if (name == "__DefaultRuneLocale")
        {
            a = alloc(3200);
            for (int ch = 0; ch < 256; ch++)
            {
                uint f = 0;
                bool up = ch >= 'A' && ch <= 'Z', lo = ch >= 'a' && ch <= 'z', dg = ch >= '0' && ch <= '9';
                bool sp = ch == ' ' || (ch >= 9 && ch <= 13), xd = dg || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F');
                bool pr = ch >= 32 && ch < 127, cn = ch < 32 || ch == 127, gr = ch > 32 && ch < 127;
                bool pu = gr && !up && !lo && !dg;
                if (up || lo) f |= 0x100; if (cn) f |= 0x200; if (dg) f |= 0x400; if (gr) f |= 0x800; if (lo) f |= 0x1000;
                if (pu) f |= 0x2000; if (sp) f |= 0x4000; if (up) f |= 0x8000; if (xd) f |= 0x10000; if (ch == ' ' || ch == '\t') f |= 0x20000; if (pr) f |= 0x40000;
                if (dg) f |= (uint)(ch - '0'); else if (xd) f |= (uint)(10 + ((ch | 0x20) - 'a'));
                mem.write32(a + (uint)(52 + ch * 4), f);
                mem.write32(a + (uint)(1076 + ch * 4), (uint)(up ? ch + 32 : ch));
                mem.write32(a + (uint)(2100 + ch * 4), (uint)(lo ? ch - 32 : ch));
            }
        }
        else if (name == "_CGPointZero") { a = alloc(8); mem.write32(a, 0); mem.write32(a + 4, 0); }
        else if (name == "_CGSizeZero") { a = alloc(8); mem.write32(a, 0); mem.write32(a + 4, 0); }
        else if (name == "_CGRectZero" || name == "_UIEdgeInsetsZero" || name == "_NSZeroRect")
        {
            a = alloc(16);
            for (int i = 0; i < 4; i++) mem.write32(a + (uint)(i * 4), 0);
        }
        else if (name == "_CGAffineTransformIdentity")
        {
            // A data import, not a function: the game copies these 24 bytes (a, b, c, d, tx, ty).
            a = alloc(24);
            for (int i = 0; i < 6; i++) mem.write32(a + (uint)(i * 4), (i == 0 || i == 3) ? 0x3f800000u : 0u);
        }
        else if (name == "_kCFAllocatorDefault") { a = alloc(4); mem.write32(a, 0); }
        else if (name == "_kCFTypeArrayCallBacks") { a = alloc(64); }
        else if (name == "_NSLocalizedDescriptionKey")
        {
            a = alloc(4);
            uint s = alloc(16), str = alloc_cstr("NSLocalizedDescriptionKey");
            mem.write32(s, objc_class_addr("NSString")); mem.write32(s + 4, 0x7c8);
            mem.write32(s + 8, str); mem.write32(s + 12, 26);
            mem.write32(a, s);
        }
        // A notification name constant is an NSString with the same name as the
        // symbol, without its leading underscore. An app registers it by reference,
        // so a zero slot here leaves the observer registered for every notification.
        else if (name.Length > 13 && name[0] == '_' && name.EndsWith("Notification") &&
                 (name.StartsWith("_NS") || name.StartsWith("_UI") || name.StartsWith("_MP") || name.StartsWith("_k")))
        {
            string text = name.Substring(1);
            a = alloc(4);
            uint s = alloc(16), str = alloc_cstr(text);
            mem.write32(s, objc_class_addr("NSString")); mem.write32(s + 4, 0x7c8);
            mem.write32(s + 8, str); mem.write32(s + 12, (uint)text.Length);
            mem.write32(a, s);
        }
        else if (name.StartsWith("_kABPerson")) { a = alloc(4); mem.write32(a, 0); }
        else if (name == "__objc_empty_cache" || name == "__objc_empty_vtable") { a = alloc(16); }
        else if (name == "_environ") { uint arr = alloc(8); a = alloc(4); mem.write32(a, arr); }
        else if (name == "___progname") { a = alloc(4); mem.write32(a, alloc_cstr(app_name)); }
        else if (name == "_NXArgc") { a = alloc(4); mem.write32(a, 1); }
        else if (name == "_NXArgv") { a = alloc(4); mem.write32(a, argv_ptr_); }
        else if (name == "_mach_task_self_") { a = alloc(4); mem.write32(a, 0x103); }
        else if (name == "_vm_page_size") { a = alloc(4); mem.write32(a, 4096); }
        else if (name == "_vm_page_mask") { a = alloc(4); mem.write32(a, 4095); }
        else if (name == "_vm_page_shift") { a = alloc(4); mem.write32(a, 12); }
        else if (name.StartsWith("__ZTVN10__cxxabiv"))
        {
            // Undefined C++ ABI vtables (class_type_info / si_class_type_info / vmi): the
            // game's RTTI code reads these as data. Lay out a minimal Itanium-style vtable
            // plus the matching typeinfo object and type name string.
            string cls = name.Substring(4);                      // e.g. N10__cxxabiv117__class_type_infoE
            string tname = cls;                                  // mangled type name for __ZTS
            uint tstr = alloc_cstr("_ZTS" + tname.Substring(0, tname.Length - 1));
            uint ti = alloc(16);
            uint vt = alloc(24);
            bool si = name.Contains("si_class_type_info");
            mem.write32(vt + 0, 0);                              // offset-to-top
            mem.write32(vt + 4, ti);                             // typeinfo pointer
            mem.write32(vt + 8, 0);                              // virtual slots (unused for RTTI compares)
            mem.write32(vt + 12, 0);
            mem.write32(vt + 16, 0);
            mem.write32(ti + 0, vt + 8);                         // typeinfo vptr
            mem.write32(ti + 4, tstr);                           // type name
            mem.write32(ti + 8, si ? vt : 0);                    // si: pointer to base typeinfo
            a = vt;
        }
        else if (name.StartsWith("__ZTSN10__cxxabiv"))
        {
            a = alloc_cstr("_ZTS" + name.Substring(4, name.Length - 5));
        }
        else is_data = false;
        if (is_data) data_syms_[name] = a;
        return a;
    }

    public uint symbol_addr(string name)
    {
        uint a = data_symbol(name, out bool is_data);
        return is_data ? a : trap_addr(name);
    }

    // iOS runs the C++ static constructors of a binary before main. Programs keep
    // them in __mod_init_func; without this, every static object starts unbuilt.
    public void run_module_init()
    {
        if (Environment.GetEnvironmentVariable("ASTRAL_NO_MODINIT") != null) return;
        int ran = 0, bad = 0;
        foreach (var sec in info.secs)
        {
            if (sec.name != "__mod_init_func" && sec.type() != 9) continue;   // 9 = S_MOD_INIT_FUNC_POINTERS
            for (uint off2 = 0; off2 + 4 <= sec.size; off2 += 4)
            {
                uint fn = mem.read32(sec.addr + off2);
                if (fn == 0) continue;
                bool was_exited = exited;
                string was_reason = stop_reason;
                exited = false;
                call_guest(fn);
                ran++;
                if (exited)
                {
                    bad++;
                    log.Append("Module initializer ").Append(symbol_near(fn)).Append(" stopped the run (").Append(stop_reason).Append(")\n");
                    exited = was_exited;
                    stop_reason = was_reason;
                }
            }
        }
        if (ran != 0) log.Append("Ran ").Append(ran).Append(" module initializer(s)").Append(bad != 0 ? ", " + bad + " stopped" : "").Append("\n");
    }

    public bool load_file(string path)
    {
        byte[] f;
        try { f = File.ReadAllBytes(path); }
        catch
        {
            log.Append("Cannot open ").Append(path).Append("\n");
            return false;
        }
        if (!MachInfo.parse_macho(f, info)) { log.Append("Mach-O error: ").Append(info.error).Append("\n"); return false; }
        if (info.cputype != 12) { log.Append("Unsupported CPU type\n"); return false; }
        if (info.has_crypt && info.cryptid != 0) { log.Append("This binary is still encrypted (FairPlay). A decrypted IPA is needed.\n"); return false; }
        ulong base_off = info.slice_off;
        var image = new StringBuilder();
        foreach (var s in info.segs)
        {
            if (s.name == "__PAGEZERO" || s.vmsize == 0) continue;
            mem.map(s.vmaddr, s.vmsize);
            bool copied = true;
            if (s.filesize != 0)
            {
                // Copy what the file holds, even when it is shorter than the header says:
                // the part that is there is better than zeros in the whole segment.
                ulong start = base_off + s.fileoff;
                if (start < (ulong)f.Length)
                {
                    ulong have = (ulong)f.Length - start;
                    uint n = s.filesize < have ? s.filesize : (uint)have;
                    mem.write_bytes(s.vmaddr, f, (int)start, (int)n);
                    copied = n == s.filesize;
                }
                else copied = false;
            }
            image.Append($" {s.name} {s.filesize:x6}@{s.vmaddr:x8}{(copied ? "" : "(short file)")}");
        }
        // Name every segment and its size: a segment the loader could not copy
        // leaves zeros that a game only shows much later (an exception table, say).
        log.Append("Image: ").Append(image).Append(" (file ").Append(f.Length).Append(" bytes, ").Append(info.secs.Count).Append(" sections)\n");
        mem.map(0xFFFF4000u, 0x1000);   // commpage
        file_bytes_.Clear();
        file_bytes_.AddRange(f);
        // ASTRAL_NOEHTAB zeroes the exception tables in memory. It reproduces a run
        // whose read-only data did not arrive, as a report from a phone showed.
        string no_ehtab = Environment.GetEnvironmentVariable("ASTRAL_NOEHTAB");
        if (no_ehtab != null)
        {
            // 1 zeroes the whole section; 2 keeps the first 0x30 bytes, so the call-site
            // tables stay and only the action and type tables are lost.
            int.TryParse(no_ehtab, out int ehtab_val);
            bool keep_head = ehtab_val == 2;
            ulong zeroed = 0;
            foreach (var s in info.secs)
            {
                if (s.name != "__gcc_except_tab" || s.size == 0) continue;
                uint start = keep_head ? (s.size > 0x30 ? 0x30u : 0u) : 0u;
                if (start >= s.size) continue;
                mem.fill(s.addr + start, 0, (int)(s.size - start));
                zeroed += s.size - start;
            }
            log.Append("Exception tables zeroed in memory: ").Append(zeroed).Append(" bytes\n");
        }
        // iOS starts from the nib named in Info.plist (NSMainNibFile). Read it here so the
        // core knows which screen comes first, in the app and in the harness.
        if (main_nib.Length == 0)
        {
            string dir = bundle_dir.Length == 0 ? game_dir : bundle_dir;
            if (dir.Length != 0)
            {
                string plist = dir + "/Info.plist";
                if (read_plist_string(plist, "NSMainNibFile", out string mn))
                {
                    main_nib = mn;
                    if (app_name == "game")
                    {
                        if (read_plist_string(plist, "CFBundleExecutable", out string exe) && exe.Length != 0) app_name = exe;
                    }
                }
                // The initial interface orientation: an old landscape app draws in a
                // portrait window and expects UIKit to turn it.
                if (plist_orientation == 0)
                {
                    if (read_plist_string(plist, "UIInterfaceOrientation", out string o))
                    {
                        if (o.Contains("LandscapeRight")) plist_orientation = 3;
                        else if (o.Contains("LandscapeLeft")) plist_orientation = 4;
                        else if (o.Contains("PortraitUpsideDown")) plist_orientation = 2;
                        else if (o.Contains("Portrait")) plist_orientation = 1;
                    }
                }
            }
        }
        if (main_nib.Length != 0) log.Append("Main nib: ").Append(main_nib).Append("\n");
        setup_stack();
        bind_all();
        apply_section_relocs();
        load_objc_classes();
        run_objc_load();
        log_objc_summary();
        run_module_init();
        // per-game boot overrides (Touch & Go): force the loading state machine to run
        if (sound_flag_addr != 0 && mem.mapped(sound_flag_addr)) mem.write32(sound_flag_addr, 0);
        return true;
    }

    // Reads bytes of a loaded section from the file image, so a table that guest
    // memory has lost can still be read. VA -> section -> file offset.
    public bool image_read(uint va, uint n, byte[] outBuf)
    {
        foreach (var s in info.secs)
        {
            if (s.type() == 1 || s.size == 0) continue;      // zero-fill sections have no bytes
            if (va < s.addr || (ulong)va + n > (ulong)s.addr + s.size) continue;
            ulong off = (ulong)info.slice_off + s.offset + (va - s.addr);
            if (off + n > (ulong)file_bytes_.Count) { eh_img_miss++; return false; }
            if (outBuf != null) for (uint i = 0; i < n; i++) outBuf[i] = file_bytes_[(int)(off + i)];
            eh_img_ok++;
            return true;
        }
        // The segment table answers when the section table does not: every address
        // inside a segment's file size has the same bytes in the file.
        foreach (var s in info.segs)
        {
            if (s.name == "__PAGEZERO" || s.filesize == 0) continue;
            if (va < s.vmaddr || (ulong)va + n > (ulong)s.vmaddr + s.filesize) continue;
            ulong off = (ulong)info.slice_off + s.fileoff + (va - s.vmaddr);
            if (off + n > (ulong)file_bytes_.Count) continue;
            if (outBuf != null) for (uint i = 0; i < n; i++) outBuf[i] = file_bytes_[(int)(off + i)];
            eh_img_ok++;
            return true;
        }
        eh_img_miss++;
        return false;
    }

    public string symbol_near(uint addr)
    {
        addr &= ~1u;
        uint best = 0;
        string bname = null;
        foreach (var s in info.syms)
        {
            if ((s.type & 0xe0) != 0) continue;                  // stabs and debug entries
            if ((s.type & 0x0e) != 0x0e) continue;               // N_SECT (local or external)
            uint v = s.value & ~1u;
            if (v != 0 && v <= addr && v >= best) { best = v; bname = s.name; }
        }
        if (bname == null || addr - best > 0x4000) return "";
        if (addr == best) return bname;
        return $"{bname}+0x{addr - best:x}";
    }

    public void setup_stack()
    {
        uint top = sp_top_ - 0x100;
        string path = "/var/mobile/Applications/AstralHLE/" + app_name + ".app/" + app_name;
        uint pstr = top - 0x200;
        byte[] pb = Encoding.Latin1.GetBytes(path);
        mem.write_bytes(pstr, pb, pb.Length);
        mem.write8(pstr + (uint)pb.Length, 0);
        uint sp = (top - 0x400) & ~7u;
        mem.write32(sp, 1);           // argc
        mem.write32(sp + 4, pstr);    // argv[0]
        mem.write32(sp + 8, 0);       // argv terminator
        mem.write32(sp + 12, 0);      // envp terminator
        mem.write32(sp + 16, pstr);   // apple[0]
        mem.write32(sp + 20, 0);
        argv_ptr_ = sp + 4; envp_ptr_ = sp + 12; apple_ptr_ = sp + 16;
        cpu.r[13] = sp;
    }

    public void bind_all()
    {
        int nbound = 0;
        foreach (var s in info.secs)
        {
            if (s.type() != 6 && s.type() != 7) continue;   // non-lazy / lazy symbol pointers
            uint count = s.size / 4;
            for (uint i = 0; i < count; i++)
            {
                uint idx = s.reserved1 + i;
                if (idx >= (uint)info.indirect.Count) continue;
                uint sym = info.indirect[(int)idx];
                if ((sym & 0x80000000u) != 0) continue;      // local / absolute
                if (sym >= (uint)info.syms.Count) continue;
                mem.write32(s.addr + i * 4, symbol_addr(info.syms[(int)sym].name)); nbound++;
            }
        }
        foreach (var r in info.extrels)
        {
            if (!r.ext || r.length != 2 || r.symnum >= (uint)info.syms.Count) continue;
            uint addr = r.addr;   // classic (pre-dyld_info) relocations hold a VM address
            if (!mem.mapped(addr) && info.segs.Count > 0) addr += info.segs[0].vmaddr;
            if (!mem.mapped(addr)) continue;
            mem.write32(addr, symbol_addr(info.syms[(int)r.symnum].name) + mem.read32(addr)); nbound++;
        }
        log.Append("Bound ").Append(nbound).Append(" imports (").Append(trap_names_.Count - 1).Append(" functions).\n");
    }

    public void log_objc_summary()
    {
        int m = 0;
        foreach (var c in objc_classes) m += c.Value.guest_methods.Count;
        log.Append($"Objective-C: {objc_classes.Count} guest classes, {m} guest methods parsed\n");
        if (Environment.GetEnvironmentVariable("ASTRAL_DUMP") != null)
        {
            foreach (var c in objc_classes)
            {
                log.Append("class ").Append(c.Key).Append(":\n");
                foreach (var g in c.Value.guest_methods)
                {
                    log.Append($"  {g.Key} @ {g.Value:x8}\n");
                }
            }
        }
    }
}
