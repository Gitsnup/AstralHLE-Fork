// AstralHLE core (C#): high-level emulation of libSystem (C library, pthread, mach, dyld).
// Port of app/src/main/cpp/hle.cpp.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace AstralHLE;

public partial class Core
{
    public string format_c(uint fmt, int first_slot, uint va_ptr, bool use_va)
    {
        var a = new HleLocal.ArgSrc { c = this, slot = first_slot, va = va_ptr, isva = use_va };
        string f = mem.cstring(fmt, 4096);
        var outp = new StringBuilder();
        for (int i = 0; i < f.Length; i++)
        {
            if (f[i] != '%') { outp.Append(f[i]); continue; }
            i++;
            if (i >= f.Length) break;
            if (f[i] == '%') { outp.Append('%'); continue; }
            var flags = new StringBuilder();
            int width = -1, prec = -1;
            while (i < f.Length && "-+ #0".IndexOf(f[i]) >= 0) flags.Append(f[i++]);
            if (i < f.Length && f[i] == '*')
            {
                width = (int)a.next32(); i++;
                if (width < 0) { flags.Append('-'); width = -width; }
            }
            else if (i < f.Length && f[i] >= '0' && f[i] <= '9')
            {
                width = 0;
                while (i < f.Length && f[i] >= '0' && f[i] <= '9') width = width * 10 + (f[i++] - '0');
            }
            if (i < f.Length && f[i] == '.')
            {
                i++; prec = 0;
                if (i < f.Length && f[i] == '*') { prec = (int)a.next32(); i++; }
                else while (i < f.Length && f[i] >= '0' && f[i] <= '9') prec = prec * 10 + (f[i++] - '0');
            }
            int lng = 0;
            while (i < f.Length && "hlzjtLq".IndexOf(f[i]) >= 0)
            {
                if (f[i] == 'l' || f[i] == 'q' || f[i] == 'j') lng++;
                i++;
            }
            if (i >= f.Length) break;
            char conv = f[i];
            string fl = flags.ToString();
            switch (conv)
            {
                case 'd':
                case 'i':
                {
                    long v = lng >= 2 ? unchecked((long)a.next64()) : (long)(int)a.next32();
                    outp.Append(HleLocal.fmt_int(v, fl, width, prec));
                    break;
                }
                case 'u':
                case 'x':
                case 'X':
                case 'o':
                {
                    ulong v = lng >= 2 ? a.next64() : (ulong)a.next32();
                    outp.Append(HleLocal.fmt_uint(v, fl, width, prec, conv));
                    break;
                }
                case 'c':
                {
                    uint v = a.next32();
                    if ((v & 0xff) != 0) outp.Append((char)(v & 0xff));
                    break;
                }
                case 'p':
                    outp.Append("0x").Append(a.next32().ToString("x"));
                    break;
                case 's':
                {
                    uint p = a.next32();
                    string sv = p != 0 ? mem.cstring(p, 8192) : "(null)";
                    outp.Append(HleLocal.fmt_str(sv, fl, width, prec));
                    break;
                }
                case '@':   // an object argument in -stringWithFormat:
                {
                    uint o = a.next32();
                    if (o != 0) outp.Append(nsstring_read(o));
                    else outp.Append("(null)");
                    break;
                }
                case 'f':
                case 'F':
                case 'e':
                case 'E':
                case 'g':
                case 'G':
                case 'a':
                case 'A':
                {
                    ulong b = a.next64();
                    double d = BitConverter.UInt64BitsToDouble(b);
                    outp.Append(HleLocal.fmt_double(d, fl, width, prec, conv));
                    break;
                }
                case 'n':
                    a.next32();
                    break;
                default:
                    outp.Append('%').Append(conv);
                    break;
            }
        }
        return outp.ToString();
    }

    public void install_hle()
    {
        var F = fns;
        // @@PART2@@

        // ---------------------------------------------------------------- startup / mach / dyld
        foreach (string n in new[] { "_mach_init_routine", "__cthread_init_routine", "___keymgr_dwarf2_register_sections", "__dyld_register_func_for_add_image",
                "__dyld_register_func_for_remove_image", "_pthread_mutexattr_init", "_pthread_mutexattr_settype", "_pthread_mutexattr_destroy",
                "_pthread_attr_init", "_pthread_attr_destroy", "_pthread_attr_setdetachstate", "_pthread_attr_setstacksize", "_signal", "_sigaction", "_setlocale_dummy" })
            F[n] = (Core c) => { c.ret(0); };
        F["_atexit"] = (Core c) => { c.ret(0); };
        F["___cxa_atexit"] = (Core c) => { c.ret(0); };
        F["___cxa_finalize"] = (Core c) => { c.ret(0); };
        // Every clock runs on emulated time. A game that waits two seconds of clock
        // waiting then waits two seconds of frames, however fast the host runs.
        F["_mach_absolute_time"] = (Core c) => { c.ret64((ulong)(c.emu_time * 1e9)); };
        F["_mach_timebase_info"] = (Core c) => { uint p = c.arg(0); c.mem.write32(p, 1); c.mem.write32(p + 4, 1); c.ret(0); };
        F["_mach_task_self"] = (Core c) => { c.ret(0x103); };
        // This device has no network interfaces, so the list of addresses is empty.
        F["_getifaddrs"] = (Core c) => { if (c.arg(0) != 0) c.mem.write32(c.arg(0), 0); c.ret(0xFFFFFFFFu); };
        F["_freeifaddrs"] = (Core c) => { c.ret(0); };
        F["__dyld_image_count"] = (Core c) => { c.ret(1); };
        F["__dyld_get_image_vmaddr_slide"] = (Core c) => { c.ret(0); };
        F["__dyld_get_image_header"] = (Core c) => { uint a = 0; foreach (Segment s in c.info.segs) if (s.name == "__TEXT") a = s.vmaddr; c.ret(a); };
        F["__NSGetArgc"] = (Core c) => { uint p = c.guest_alloc(4); c.mem.write32(p, 1); c.ret(p); };
        F["__NSGetArgv"] = (Core c) => { uint p = c.guest_alloc(4); c.mem.write32(p, c.argv_ptr_); c.ret(p); };
        F["__NSGetExecutablePath"] = (Core c) =>
        {
            string path = "/var/mobile/Applications/AstralHLE/" + c.app_name + ".app/" + c.app_name;
            uint buf = c.arg(0), szp = c.arg(1);
            if (c.mem.read32(szp) < (uint)path.Length + 1) { c.mem.write32(szp, (uint)path.Length + 1); c.ret(0xFFFFFFFFu); return; }
            HleLocal.write_cstr(c, buf, path); c.ret(0);
        };

        // ---------------------------------------------------------------- memory
        F["_malloc"] = (Core c) => { c.ret(c.guest_alloc(c.arg(0))); };
        F["_valloc"] = F["_malloc"];
        F["_calloc"] = (Core c) => { uint n = c.arg(0) * c.arg(1); uint p = c.guest_alloc(n); c.mem.fill(p, 0, (int)n); c.ret(p); };
        F["_free"] = (Core c) => { c.guest_free(c.arg(0)); };
        F["_realloc"] = (Core c) =>
        {
            uint old = c.arg(0), n = c.arg(1);
            if (old == 0) { c.ret(c.guest_alloc(n)); return; }
            uint osz = c.guest_size(old);
            if (n <= osz) { c.ret(old); return; }
            uint p = c.guest_alloc(n);
            byte[] t = new byte[osz];
            c.mem.read_bytes(old, t, (int)osz); c.mem.write_bytes(p, t, (int)osz);
            c.guest_free(old); c.ret(p);
        };
        F["_memcpy"] = (Core c) =>
        {
            uint d = c.arg(0), s = c.arg(1), n = c.arg(2);
            byte[] t = new byte[n];
            c.mem.read_bytes(s, t, (int)n); c.mem.write_bytes(d, t, (int)n); c.ret(d);
        };
        F["_memmove"] = F["_memcpy"]; F["___memcpy_chk"] = F["_memcpy"]; F["___memmove_chk"] = F["_memcpy"];
        F["_memset"] = (Core c) => { c.mem.fill(c.arg(0), (byte)c.arg(1), (int)c.arg(2)); c.ret(c.arg(0)); };
        F["___memset_chk"] = F["_memset"];
        F["_bzero"] = (Core c) => { c.mem.fill(c.arg(0), 0, (int)c.arg(1)); };
        F["_memcmp"] = (Core c) =>
        {
            uint a = c.arg(0), b = c.arg(1), n = c.arg(2); int r = 0;
            for (uint i = 0; i < n && r == 0; i++) r = (int)c.mem.read8(a + i) - (int)c.mem.read8(b + i);
            c.ret((uint)r);
        };
        F["_memchr"] = (Core c) =>
        {
            uint p = c.arg(0), n = c.arg(2); byte v = (byte)c.arg(1);
            for (uint i = 0; i < n; i++) if (c.mem.read8(p + i) == v) { c.ret(p + i); return; }
            c.ret(0);
        };

        // ---------------------------------------------------------------- strings
        F["_strlen"] = (Core c) => { uint p = c.arg(0), n = 0; while (c.mem.read8(p + n) != 0 && !c.mem.fault) n++; c.ret(n); };
        F["_strcmp"] = (Core c) =>
        {
            uint a = c.arg(0), b = c.arg(1); int r = 0;
            for (uint i = 0; ; i++) { byte x = c.mem.read8(a + i), y = c.mem.read8(b + i); if (x != y) { r = (int)x - (int)y; break; } if (x == 0) break; }
            c.ret((uint)r);
        };
        F["_strncmp"] = (Core c) =>
        {
            uint a = c.arg(0), b = c.arg(1), n = c.arg(2); int r = 0;
            for (uint i = 0; i < n; i++) { byte x = c.mem.read8(a + i), y = c.mem.read8(b + i); if (x != y) { r = (int)x - (int)y; break; } if (x == 0) break; }
            c.ret((uint)r);
        };
        F["_strcasecmp"] = (Core c) =>
        {
            uint a = c.arg(0), b = c.arg(1); int r = 0;
            for (uint i = 0; ; i++)
            {
                int x = HleLocal.ascii_tolower(c.mem.read8(a + i)), y = HleLocal.ascii_tolower(c.mem.read8(b + i));
                if (x != y) { r = x - y; break; } if (x == 0) break;
            }
            c.ret((uint)r);
        };
        F["_strncasecmp"] = (Core c) =>
        {
            uint a = c.arg(0), b = c.arg(1), n = c.arg(2); int r = 0;
            for (uint i = 0; i < n; i++)
            {
                int x = HleLocal.ascii_tolower(c.mem.read8(a + i)), y = HleLocal.ascii_tolower(c.mem.read8(b + i));
                if (x != y) { r = x - y; break; } if (x == 0) break;
            }
            c.ret((uint)r);
        };
        F["_strcpy"] = (Core c) => { uint d = c.arg(0), s = c.arg(1); uint i = 0; for (; ; i++) { byte v = c.mem.read8(s + i); c.mem.write8(d + i, v); if (v == 0) break; } c.ret(d); };
        F["___strcpy_chk"] = F["_strcpy"];
        F["_strncpy"] = (Core c) =>
        {
            uint d = c.arg(0), s = c.arg(1), n = c.arg(2); bool end = false;
            for (uint i = 0; i < n; i++) { byte v = end ? (byte)0 : c.mem.read8(s + i); if (v == 0) end = true; c.mem.write8(d + i, v); }
            c.ret(d);
        };
        F["___strncpy_chk"] = F["_strncpy"];
        F["_strcat"] = (Core c) =>
        {
            uint d = c.arg(0), s = c.arg(1), n = 0; while (c.mem.read8(d + n) != 0) n++;
            for (uint i = 0; ; i++) { byte v = c.mem.read8(s + i); c.mem.write8(d + n + i, v); if (v == 0) break; }
            c.ret(d);
        };
        F["___strcat_chk"] = F["_strcat"];
        F["_strncat"] = (Core c) =>
        {
            uint d = c.arg(0), s = c.arg(1), m = c.arg(2), n = 0; while (c.mem.read8(d + n) != 0) n++;
            uint i = 0; for (; i < m; i++) { byte v = c.mem.read8(s + i); if (v == 0) break; c.mem.write8(d + n + i, v); }
            c.mem.write8(d + n + i, 0); c.ret(d);
        };
        F["_strchr"] = (Core c) =>
        {
            uint p = c.arg(0); byte ch = (byte)c.arg(1);
            for (uint i = 0; ; i++) { byte v = c.mem.read8(p + i); if (v == ch) { c.ret(p + i); return; } if (v == 0) break; }
            c.ret(0);
        };
        F["_strrchr"] = (Core c) =>
        {
            uint p = c.arg(0); byte ch = (byte)c.arg(1); uint last = 0;
            for (uint i = 0; ; i++) { byte v = c.mem.read8(p + i); if (v == ch) last = p + i; if (v == 0) break; }
            c.ret(last);
        };
        F["_strftime"] = (Core c) =>
        {
            string fmt = c.mem.cstring(c.arg(1), 256);
            // The guest writes its own struct tm; read the fields it is known to set.
            int[] fld = new int[9];
            for (int i = 0; i < 9; i++) fld[i] = (int)c.mem.read32(c.arg(2) + (uint)(i * 4));
            string res = HleLocal.hle_strftime(fmt, fld);
            byte[] rb = Encoding.Latin1.GetBytes(res);
            if (rb.Length > 0) c.mem.write_bytes(c.arg(0), rb, rb.Length);
            c.mem.write8(c.arg(0) + (uint)rb.Length, 0);
            c.ret((uint)rb.Length);
        };
        F["_strpbrk"] = (Core c) =>
        {
            string s = c.mem.cstring(c.arg(0), 1 << 20), acc = c.mem.cstring(c.arg(1), 4096);
            int pos = acc.Length == 0 ? -1 : s.IndexOfAny(acc.ToCharArray());
            c.ret(pos < 0 ? 0 : c.arg(0) + (uint)pos);
        };
        F["_strstr"] = (Core c) =>
        {
            string h = c.mem.cstring(c.arg(0), 1 << 20), n = c.mem.cstring(c.arg(1), 4096);
            int pos = h.IndexOf(n, StringComparison.Ordinal);
            c.ret(pos < 0 ? 0 : c.arg(0) + (uint)pos);
        };
        F["_strdup"] = (Core c) => { c.ret(c.alloc_cstr(c.mem.cstring(c.arg(0), 1 << 20))); };
        F["_atoi"] = (Core c) => { int end; c.ret((uint)(int)HleLocal.hle_strtol(c.mem.cstring(c.arg(0), 64), out end, 10)); };
        F["_atol"] = F["_atoi"];
        F["_strtol"] = (Core c) =>
        {
            string s = c.mem.cstring(c.arg(0), 128); int end;
            long v = HleLocal.hle_strtol(s, out end, (int)c.arg(2));
            if (c.arg(1) != 0) c.mem.write32(c.arg(1), c.arg(0) + (uint)end);
            c.ret((uint)v);
        };
        F["_strtoul"] = F["_strtol"];
        F["_strtod"] = (Core c) =>
        {
            string s = c.mem.cstring(c.arg(0), 256); int end;
            double v = HleLocal.hle_strtod(s, out end);
            if (c.arg(1) != 0) c.mem.write32(c.arg(1), c.arg(0) + (uint)end);
            c.ret64(BitConverter.DoubleToUInt64Bits(v));
        };
        F["_atof"] = (Core c) =>
        {
            int end;
            double v = HleLocal.hle_strtod(c.mem.cstring(c.arg(0), 256), out end);
            c.ret64(BitConverter.DoubleToUInt64Bits(v));
        };
        F["_toupper"] = (Core c) => { c.ret((uint)HleLocal.ascii_toupper((int)c.arg(0))); };
        F["_tolower"] = (Core c) => { c.ret((uint)HleLocal.ascii_tolower((int)c.arg(0))); };
        F["__tolower"] = F["_tolower"];
        F["___tolower"] = F["_tolower"];
        F["__toupper"] = F["_toupper"];
        F["___toupper"] = F["_toupper"];
        F["___maskrune"] = (Core c) =>
        {   // used by isalpha() etc.: look the character class up in our rune table
            uint ch = c.arg(0) & 0xFF, mask = c.arg(1);
            bool is_data;
            uint table = c.data_symbol("__DefaultRuneLocale", out is_data);
            c.ret(c.mem.read32(table + 52 + ch * 4) & mask);
        };

        // ---------------------------------------------------------------- stdio (output only for now)
        F["_printf"] = (Core c) => { c.@out(c.format_c(c.arg(0), 1, 0, false)); c.ret(0); };
        F["_puts"] = (Core c) => { c.@out(c.mem.cstring(c.arg(0))); c.ret(0); };
        F["_putchar"] = (Core c) => { c.ret(c.arg(0)); };
        F["_fprintf"] = (Core c) => { c.@out(c.format_c(c.arg(1), 2, 0, false)); c.ret(0); };
        F["_vprintf"] = (Core c) => { c.@out(c.format_c(c.arg(0), 0, c.arg(1), true)); c.ret(0); };
        F["_vfprintf"] = (Core c) => { c.@out(c.format_c(c.arg(1), 0, c.arg(2), true)); c.ret(0); };
        F["_fputs"] = (Core c) => { c.@out(c.mem.cstring(c.arg(0))); c.ret(0); };
        F["_fflush"] = (Core c) => { c.ret(0); };
        F["_sprintf"] = (Core c) => { string s = c.format_c(c.arg(1), 2, 0, false); HleLocal.write_cstr(c, c.arg(0), s); c.ret((uint)s.Length); };
        F["___sprintf_chk"] = (Core c) => { string s = c.format_c(c.arg(3), 4, 0, false); HleLocal.write_cstr(c, c.arg(0), s); c.ret((uint)s.Length); };
        F["_snprintf"] = (Core c) =>
        {
            string s = c.format_c(c.arg(2), 3, 0, false); uint n = c.arg(1);
            if (n != 0) { string t = s.Substring(0, Math.Min(s.Length, (int)n - 1)); HleLocal.write_cstr(c, c.arg(0), t); }
            c.ret((uint)s.Length);
        };
        F["___snprintf_chk"] = (Core c) =>
        {
            string s = c.format_c(c.arg(4), 5, 0, false); uint n = c.arg(1);
            if (n != 0) { string t = s.Substring(0, Math.Min(s.Length, (int)n - 1)); HleLocal.write_cstr(c, c.arg(0), t); }
            c.ret((uint)s.Length);
        };
        F["_sscanf"] = (Core c) =>
        {
            string s = c.mem.cstring(c.arg(0), 8192);
            string f = c.mem.cstring(c.arg(1), 512);
            int si = 0, fi = 0; int slot = 2, got = 0;
            while (fi < f.Length)
            {
                if (HleLocal.is_space(f[fi])) { while (si < s.Length && HleLocal.is_space(s[si])) si++; fi++; continue; }
                if (f[fi] != '%')
                {
                    if (si < s.Length && s[si] == f[fi]) { si++; fi++; continue; }
                    break;
                }
                fi++;
                if (fi < f.Length && f[fi] == '%') { fi++; if (si < s.Length && s[si] == '%') si++; continue; }
                while (fi < f.Length && (f[fi] == '*' || (f[fi] >= '0' && f[fi] <= '9') || f[fi] == 'l' || f[fi] == 'h'))
                {
                    if (f[fi] == '*') { c.ret(0); return; }
                    fi++;
                }
                if (fi >= f.Length) break;
                char conv = f[fi++];
                if (conv != 'c') while (si < s.Length && HleLocal.is_space(s[si])) si++;
                int start = si;
                if (conv == 's' || conv == 'c')
                {
                    while (si < s.Length && !HleLocal.is_space(s[si])) si++;
                }
                else if (conv == 'd' || conv == 'i' || conv == 'u' || conv == 'x' || conv == 'X' || conv == 'f' || conv == 'g' || conv == 'e')
                {
                    while (si < s.Length && (HleLocal.is_digit(s[si]) || s[si] == '-' || s[si] == '+' || s[si] == '.' ||
                                              s[si] == 'x' || s[si] == 'X' ||
                                              (HleLocal.ascii_tolower(s[si]) >= 'a' && HleLocal.ascii_tolower(s[si]) <= 'f'))) si++;
                }
                else break;
                string tok = s.Substring(start, si - start);
                if (tok.Length == 0) break;
                uint dest = c.arg(slot++);
                if (dest == 0) break;
                if (conv == 's' || conv == 'c')
                {
                    byte[] tb = Encoding.Latin1.GetBytes(tok);
                    uint n2 = (uint)tb.Length; if (n2 > 4000) n2 = 4000;
                    c.mem.write_bytes(dest, tb, (int)n2);
                    if (conv == 's') c.mem.write8(dest + n2, 0);
                }
                else if (conv == 'd' || conv == 'i')
                {
                    int end;
                    c.mem.write32(dest, (uint)(int)HleLocal.hle_strtol(tok, out end, 0));
                }
                else if (conv == 'u' || conv == 'x' || conv == 'X')
                {
                    int end;
                    c.mem.write32(dest, (uint)HleLocal.hle_strtol(tok, out end, conv == 'u' ? 10 : 16));
                }
                else
                {
                    int end;
                    float v = (float)HleLocal.hle_strtod(tok, out end);
                    c.mem.write32(dest, BitConverter.SingleToUInt32Bits(v));
                }
                got++;
            }
            c.ret((uint)got);
        };
        F["_vsnprintf"] = (Core c) =>
        {
            string s = c.format_c(c.arg(2), 0, c.arg(3), true); uint n = c.arg(1);
            if (n != 0) { string t = s.Substring(0, Math.Min(s.Length, (int)n - 1)); HleLocal.write_cstr(c, c.arg(0), t); }
            c.ret((uint)s.Length);
        };
        F["_vsprintf"] = (Core c) => { string s = c.format_c(c.arg(1), 0, c.arg(2), true); HleLocal.write_cstr(c, c.arg(0), s); c.ret((uint)s.Length); };

        // ---------------------------------------------------------------- process / stdlib
        F["_abort"] = (Core c) => { c.request_exit(134, "abort() was called"); };
        F["_exit"] = (Core c) => { c.request_exit((int)c.arg(0), "exit() was called"); };
        F["__exit"] = F["_exit"];
        F["___stack_chk_fail"] = (Core c) => { c.request_exit(134, "stack protector check failed"); };
        F["___assert_rtn"] = (Core c) =>
        {
            string m = c.mem.cstring(c.arg(1), 200) + ": " + c.mem.cstring(c.arg(3), 200);
            c.@out("assert: " + m + "\n");
            // A failing assert in a game loop repeats forever. Stop after a few repeats so the
            // report shows the real message instead of spinning.
            if (m == c.last_assert) c.assert_repeats++;
            else { c.last_assert = m; c.assert_repeats = 0; }
            if (c.assert_repeats > 8 && !c.force_run) { c.request_exit(134, "assertion repeats: " + m); return; }
            if (c.assert_nonfatal || m.Contains("IsValid")) c.ret(0);
            else c.request_exit(134, "assertion failed: " + m);
        };
        F["b2_assert_nonfatal"] = (Core c) => { c.ret(0); };
        F["___assert_rtn_LOG"] = (Core c) => { string m = c.mem.cstring(c.arg(1), 120) + " | file " + c.mem.cstring(c.arg(0), 120) + " line " + c.arg(2); c.@out("[game] assert: " + m + "\n"); c.request_exit(134, "assertion failed: " + m); };
        F["___cxa_pure_virtual"] = (Core c) => { c.request_exit(134, "pure virtual function called"); };
        F["___cxa_guard_acquire"] = (Core c) => { c.ret(c.mem.read8(c.arg(0)) == 0 ? 1u : 0u); };
        F["___cxa_guard_release"] = (Core c) => { c.mem.write8(c.arg(0), 1); };
        F["___cxa_guard_abort"] = (Core c) => { };
        // libstdc++ std::map / std::set: the guest keeps its own red-black tree in RAM,
        // so this runs the real algorithm on guest nodes (color 0, parent 4, left 8, right 12).
        F["_ZSt29_Rb_tree_insert_and_rebalancebPSt18_Rb_tree_node_baseS0_RS_"] = (Core c) =>
        {
            Memory m = c.mem;
            uint insert_left = c.arg(0), x0 = c.arg(1), p = c.arg(2), hdr = c.arg(3);
            Func<uint, uint> rd = (uint a) => m.read32(a);
            Action<uint, uint> wr = (uint a, uint v) => m.write32(a, v);
            Action<uint> rotate_left = (uint x) =>
            {
                uint y = rd(x + 12), yl = rd(y + 8), xp = rd(x + 4);
                wr(x + 12, yl); if (yl != 0) wr(yl + 4, x);
                wr(y + 4, xp);
                if (x == rd(hdr)) wr(hdr, y);
                else if (x == rd(xp + 8)) wr(xp + 8, y);
                else wr(xp + 12, y);
                wr(y + 8, x); wr(x + 4, y);
            };
            Action<uint> rotate_right = (uint x) =>
            {
                uint y = rd(x + 8), yr = rd(y + 12), xp = rd(x + 4);
                wr(x + 8, yr); if (yr != 0) wr(yr + 4, x);
                wr(y + 4, xp);
                if (x == rd(hdr)) wr(hdr, y);
                else if (x == rd(xp + 12)) wr(xp + 12, y);
                else wr(xp + 8, y);
                wr(y + 12, x); wr(x + 4, y);
            };
            wr(x0 + 4, p); wr(x0 + 8, 0); wr(x0 + 12, 0);
            if (insert_left != 0)
            {
                wr(p + 8, x0);
                if (p == hdr) { wr(hdr, x0); wr(hdr + 12, x0); }
                else if (p == rd(hdr + 8)) wr(hdr + 8, x0);
            }
            else
            {
                wr(p + 12, x0);
                if (p == rd(hdr + 12)) wr(hdr + 12, x0);
            }
            uint x2 = x0;
            while (x2 != rd(hdr) && rd(rd(x2 + 4)) == 0)
            {
                uint xp = rd(x2 + 4), xpp = rd(xp + 4);
                if (xp == rd(xpp + 8))
                {
                    uint y = rd(xpp + 12);
                    if (y != 0 && rd(y) == 0) { wr(xp, 1); wr(y, 1); wr(xpp, 0); x2 = xpp; }
                    else
                    {
                        if (x2 == rd(xp + 12)) { x2 = xp; rotate_left(x2); }
                        wr(rd(x2 + 4), 1); wr(xpp, 0); rotate_right(xpp);
                    }
                }
                else
                {
                    uint y = rd(xpp + 8);
                    if (y != 0 && rd(y) == 0) { wr(xp, 1); wr(y, 1); wr(xpp, 0); x2 = xpp; }
                    else
                    {
                        if (x2 == rd(xp + 8)) { x2 = xp; rotate_right(x2); }
                        wr(rd(x2 + 4), 1); wr(xpp, 0); rotate_left(xpp);
                    }
                }
            }
            wr(rd(hdr), 1);
            c.ret(0);
        };
        // std::map iterator steps: the next/previous node in key order (header marks the end).
        F["__ZSt18_Rb_tree_incrementPSt18_Rb_tree_node_base"] = (Core c) =>
        {
            Memory m = c.mem;
            uint x = c.arg(0);
            if (m.read32(x + 12) != 0)
            {
                x = m.read32(x + 12);
                while (m.read32(x + 8) != 0) x = m.read32(x + 8);
            }
            else
            {
                uint y = m.read32(x + 4);
                while (x == m.read32(y + 12)) { x = y; y = m.read32(y + 4); }
                if (m.read32(x + 12) != y) x = y;
            }
            c.ret(x);
        };
        F["__ZSt18_Rb_tree_decrementPSt18_Rb_tree_node_base"] = (Core c) =>
        {
            Memory m = c.mem;
            uint x = c.arg(0);
            if (m.read32(x + 8) != 0)
            {
                uint y = m.read32(x + 8);
                while (m.read32(y + 12) != 0) y = m.read32(y + 12);
                x = y;
            }
            else
            {
                uint y = m.read32(x + 4);
                while (x == m.read32(y + 8)) { x = y; y = m.read32(y + 4); }
                x = y;
            }
            c.ret(x);
        };
        F["_getenv"] = (Core c) => { c.ret(0); };
        F["_setenv"] = (Core c) => { c.ret(0); };
        F["_abs"] = (Core c) => { int v = (int)c.arg(0); c.ret((uint)(v < 0 ? -v : v)); };
        // setjmp and longjmp back the Lua error handler and the audio callbacks.
        // The buffer is ours to define: it holds the resume address, the stack
        // pointer and the callee saved registers, in that order.
        F["_setjmp"] = (Core c) =>
        {
            uint b = c.arg(0);
            c.mem.write32(b + 0, c.cpu.r[14]);
            c.mem.write32(b + 4, c.cpu.r[13]);
            for (int i = 0; i < 8; i++) c.mem.write32(b + 8 + (uint)(i * 4), c.cpu.r[4 + i]);
            c.ret(0);
        };
        F["__setjmp"] = F["_setjmp"];
        F["_sigsetjmp"] = F["_setjmp"];
        F["_longjmp"] = (Core c) =>
        {
            uint b = c.arg(0), v = c.arg(1) != 0 ? c.arg(1) : 1, pc = c.mem.read32(b + 0);
            c.cpu.r[13] = c.mem.read32(b + 4);
            for (int i = 0; i < 8; i++) c.cpu.r[4 + i] = c.mem.read32(b + 8 + (uint)(i * 4));
            c.cpu.r[0] = v;
            c.cpu.r[14] = pc;
        };
        F["__longjmp"] = F["_longjmp"];
        F["_siglongjmp"] = F["_longjmp"];
        F["_pthread_join"] = (Core c) => { c.ret(0); };
        F["_pthread_detach"] = (Core c) => { c.ret(0); };
        F["_pthread_self"] = (Core c) => { c.ret(0x1000); };
        // A thread that waits or yields gives the rest of the frame back to us, so
        // its loop advances one step per frame instead of spinning at host speed.
        HleFn yield_fn = (Core c) => { c.ret(0); };
        F["_sched_yield"] = (Core c) =>
        {
            c.ret(0);
            if (c.thread_running)
            {
                // Return from the trap first: the next slice resumes at the instruction
                // after the call, not at the trap again.
                c.cpu.return_from_trap();
                c.thread_yield = true;
                c.stop_after_hle = true;
                // It gave the frame back: do not run it a second time in this frame.
                if (c.thread_index < c.threads.Count) c.threads[(int)c.thread_index].yielded_frame = c.frames_run;
            }
        };
        F["_usleep"] = yield_fn;
        F["_sleep"] = yield_fn;
        F["_nanosleep"] = yield_fn;
        F["_glFinish"] = yield_fn;
        F["_NSSetUncaughtExceptionHandler"] = (Core c) => { c.ret(0); };
        F["_NSGetUncaughtExceptionHandler"] = (Core c) => { c.ret(0); };
        F["___error"] = (Core c) => { if (c.ui_error_cell == 0) c.ui_error_cell = c.guest_alloc(4); c.ret(c.ui_error_cell); };
        F["_strerror"] = (Core c) => { if (c.strerror_text == 0) c.strerror_text = c.alloc_cstr("error"); c.ret(c.strerror_text); };
        F["_sysconf"] = (Core c) => { uint n = c.arg(0); c.ret(n == 29 ? 4096u : (n == 57 || n == 58) ? 1u : 0xFFFFFFFFu); };
        F["_sysctlbyname"] = (Core c) =>
        {
            string name = c.mem.cstring(c.arg(0)); uint oldp = c.arg(1), lenp = c.arg(2);
            string val = null;
            if (name == "hw.machine") val = c.device_model;
            else if (name == "hw.model") val = "N82AP";
            else if (name == "kern.osversion") val = "7E18";
            else if (name == "hw.ncpu" || name == "hw.activecpu") { if (oldp != 0) c.mem.write32(oldp, 1); if (lenp != 0) c.mem.write32(lenp, 4); c.ret(0); return; }
            else if (name == "hw.physmem" || name == "hw.memsize") { if (oldp != 0) c.mem.write32(oldp, 128u << 20); if (lenp != 0) c.mem.write32(lenp, 4); c.ret(0); return; }
            else { c.ret(0xFFFFFFFFu); return; }
            if (oldp != 0) HleLocal.write_cstr(c, oldp, val);
            if (lenp != 0) c.mem.write32(lenp, (uint)val.Length + 1);
            c.ret(0);
        };
        // The random state belongs to the Core: a second run starts from 1 again.
        F["_srand"] = (Core c) => { c.rand_state = c.arg(0); };
        F["_srandom"] = F["_srand"];
        F["_rand"] = (Core c) => { c.rand_state = c.rand_state * 1103515245u + 12345u; c.ret((c.rand_state >> 8) & 0x7FFFFFFF); };
        F["_random"] = F["_rand"];
        // arc4random uses the same seeded state, so a run repeats. Games make level
        // decoration (stars, particles) from it right after a level starts.
        F["_arc4random"] = (Core c) =>
        {
            c.rand_state = c.rand_state * 1103515245u + 12345u;
            c.ret(((c.rand_state >> 8) & 0xFFFFFF) | ((c.rand_state & 0xFF) << 24));
        };
        F["_arc4random_uniform"] = (Core c) =>
        {
            uint n = c.arg(0);
            if (n == 0) { c.ret(0); return; }
            c.rand_state = c.rand_state * 1103515245u + 12345u;
            c.ret(((c.rand_state >> 8) & 0x7FFFFFFF) % n);
        };

        // ---------------------------------------------------------------- OpenAL
        // There is no sound device behind this: the audio engine mixes the streams
        // itself. These calls only hand out ids so the game's sound thread can run.
        F["_alcOpenDevice"] = (Core c) => { c.ret(0xA1); };
        F["_alcCreateContext"] = (Core c) => { c.ret(0xA2); };
        F["_alcMakeContextCurrent"] = (Core c) => { c.ret(1); };
        F["_alcProcessContext"] = (Core c) => { c.ret(0); };
        F["_alcSuspendContext"] = (Core c) => { c.ret(0); };
        F["_alcDestroyContext"] = (Core c) => { c.ret(1); };
        F["_alcCloseDevice"] = (Core c) => { c.ret(1); };
        F["_alGenSources"] = (Core c) =>
        {
            uint n = c.arg(0), p = c.arg(1);
            for (uint i = 0; i < n && p != 0; i++) c.mem.write32(p + i * 4, c.al_id_next++);
            c.ret(0);
        };
        F["_alGenBuffers"] = F["_alGenSources"];
        foreach (string n in new[] { "_alDeleteSources", "_alDeleteBuffers", "_alSourcei", "_alSourcef", "_alSource3f",
                                     "_alSourcePause", "_alBufferData",
                                     "_alListenerf", "_alListener3f", "_alListenerfv", "_alDistanceModel", "_alDopplerFactor" })
            F[n] = (Core c) => { c.ret(0); };
        // A game that streams its music checks how many buffers were played, unqueues
        // them, fills them again and requeues them. Report every queued buffer as
        // played, or that thread waits for ever and the music never starts.
        F["_alSourceQueueBuffers"] = (Core c) => { uint src = c.arg(0); c.al_queued[src] = HleLocal.al_queued(c, src) + c.arg(1); c.ret(0); };
        F["_alSourceUnqueueBuffers"] = (Core c) =>
        {
            uint src = c.arg(0), n = c.arg(1), p = c.arg(2), have = HleLocal.al_queued(c, src);
            if (n > have) n = have;
            for (uint i = 0; i < n; i++) if (p != 0) c.mem.write32(p + i * 4, 0x2000u + i);
            c.al_queued[src] = have - n;
            c.ret(0);
        };
        F["_alSourcePlay"] = (Core c) => { c.al_playing.Add(c.arg(0)); c.ret(0); };
        F["_alSourceStop"] = (Core c) => { c.al_playing.Remove(c.arg(0)); c.ret(0); };
        F["_alGetSourcei"] = (Core c) =>
        {
            uint src = c.arg(0), what = c.arg(1), p = c.arg(2), v = 0;
            if (what == 0x1016) v = HleLocal.al_queued(c, src);        // AL_BUFFERS_PROCESSED
            else if (what == 0x1015) v = HleLocal.al_queued(c, src);   // AL_BUFFERS_QUEUED
            // AL_SOURCE_STATE reports AL_STOPPED, so a game that waits for a sound to
            // end goes on at once: there is no mixer here to end it.
            else if (what == 0x1010) v = 0x1014u;
            if (p != 0) c.mem.write32(p, v);
            c.ret(0);
        };
        F["_alGetSourcef"] = (Core c) => { if (c.arg(2) != 0) c.mem.write32(c.arg(2), 0); c.ret(0); };

        // ---------------------------------------------------------------- time
        F["_time"] = (Core c) => { uint t = 1230768000u + (uint)c.emu_time; if (c.arg(0) != 0) c.mem.write32(c.arg(0), t); c.ret(t); };
        F["_gettimeofday"] = (Core c) =>
        {
            uint p = c.arg(0);
            if (Environment.GetEnvironmentVariable("ASTRAL_TIMEDBG") != null)
            {
                if (++HleLocal.timedbg_count <= 25) Console.Error.Write(string.Format(CultureInfo.InvariantCulture, "TIME gettimeofday emu={0:F4} frame={1}\n", c.emu_time, c.frames_run));
            }
            if (p != 0)
            {
                c.mem.write32(p, 1230768000u + (uint)c.emu_time);
                c.mem.write32(p + 4, (uint)((c.emu_time - (double)(uint)c.emu_time) * 1e6));
            }
            c.ret(0);
        };
        F["_clock"] = (Core c) => { c.ret((uint)(c.emu_time * 1000000.0)); };
        // A CF time is a double in r0:r1. It only takes part in differences, so the
        // emulated second counter is enough.
        F["_CFAbsoluteTimeGetCurrent"] = (Core c) => { HleLocal.ret_double(c, c.emu_time); };
        foreach (string n in new[] { "_usleep", "_sleep", "_nanosleep" }) F[n] = (Core c) => { c.ret(0); };

        // ---------------------------------------------------------------- pthread (single threaded for now)
        foreach (string n in new[] { "_pthread_mutex_init", "_pthread_mutex_lock", "_pthread_mutex_unlock", "_pthread_mutex_destroy", "_pthread_mutex_trylock",
                                     "_pthread_cond_init", "_pthread_cond_destroy", "_pthread_cond_signal", "_pthread_cond_broadcast" })
            F[n] = (Core c) => { c.ret(0); };
        F["_pthread_self"] = (Core c) => { c.ret(0x1000); };
        F["_pthread_key_create"] = (Core c) => { c.mem.write32(c.arg(0), c.pthread_key_next++); c.ret(0); };
        F["_pthread_getspecific"] = (Core c) => { uint v; c.ret(c.pthread_tls.TryGetValue(c.arg(0), out v) ? v : 0u); };
        F["_pthread_setspecific"] = (Core c) => { c.pthread_tls[c.arg(0)] = c.arg(1); c.ret(0); };
        F["_pthread_once"] = (Core c) =>
        {
            uint ctl = c.arg(0), fn = c.arg(1);
            if (c.mem.read32(ctl) != 0x30B1BCC5u) { c.mem.write32(ctl, 0x30B1BCC5u); c.call_guest(fn); }
            c.ret(0);
        };

        // ---------------------------------------------------------------- math (soft-float ABI: floats in r0, doubles in r0:r1)
        Action<string, Func<double, double>> math1 = (string name, Func<double, double> df) =>
        {
            F["_" + name + "f"] = (Core c) => { float x = HleLocal.bits_to_float(c.arg(0)); HleLocal.ret_float(c, (float)df(x)); };
            F["_" + name] = (Core c) => { double x = HleLocal.bits_to_double(c.arg(0), c.arg(1)); HleLocal.ret_double(c, df(x)); };
        };
        math1("sin", Math.Sin); math1("cos", Math.Cos); math1("tan", Math.Tan); math1("sqrt", Math.Sqrt); math1("floor", Math.Floor);
        math1("ceil", Math.Ceiling); math1("fabs", Math.Abs); math1("exp", Math.Exp); math1("log", Math.Log); math1("atan", Math.Atan);
        math1("asin", Math.Asin); math1("acos", Math.Acos); math1("log10", Math.Log10);
        math1("round", (double x) => Math.Round(x, MidpointRounding.AwayFromZero));
        math1("rint", (double x) => Math.Round(x));
        math1("trunc", Math.Truncate);
        F["_powf"] = (Core c) => { HleLocal.ret_float(c, (float)Math.Pow(HleLocal.bits_to_float(c.arg(0)), HleLocal.bits_to_float(c.arg(1)))); };
        F["_exp2f"] = (Core c) => { HleLocal.ret_float(c, (float)Math.Pow(2.0, HleLocal.bits_to_float(c.arg(0)))); };
        F["_exp2"] = (Core c) => { HleLocal.ret_double(c, Math.Pow(2.0, HleLocal.bits_to_double(c.arg(0), c.arg(1)))); };
        F["_pow"] = (Core c) => { HleLocal.ret_double(c, Math.Pow(HleLocal.bits_to_double(c.arg(0), c.arg(1)), HleLocal.bits_to_double(c.arg(2), c.arg(3)))); };
        F["_atan2f"] = (Core c) => { HleLocal.ret_float(c, (float)Math.Atan2(HleLocal.bits_to_float(c.arg(0)), HleLocal.bits_to_float(c.arg(1)))); };
        F["_atan2"] = (Core c) => { HleLocal.ret_double(c, Math.Atan2(HleLocal.bits_to_double(c.arg(0), c.arg(1)), HleLocal.bits_to_double(c.arg(2), c.arg(3)))); };
        F["_fmodf"] = (Core c) => { float x = HleLocal.bits_to_float(c.arg(0)), y = HleLocal.bits_to_float(c.arg(1)); HleLocal.ret_float(c, (float)(x % y)); };
        F["_fmod"] = (Core c) => { double x = HleLocal.bits_to_double(c.arg(0), c.arg(1)), y = HleLocal.bits_to_double(c.arg(2), c.arg(3)); HleLocal.ret_double(c, x % y); };

        // ---- string scans. A JSON parser walks its text with these.
        F["_strcspn"] = (Core c) =>
        {
            string s = c.mem.cstring(c.arg(0), 1 << 20), r = c.mem.cstring(c.arg(1), 1 << 10);
            int k = 0; while (k < s.Length && r.IndexOf(s[k]) < 0) k++;
            c.ret((uint)k);
        };
        F["_strspn"] = (Core c) =>
        {
            string s = c.mem.cstring(c.arg(0), 1 << 20), r = c.mem.cstring(c.arg(1), 1 << 10);
            int k = 0; while (k < s.Length && r.IndexOf(s[k]) >= 0) k++;
            c.ret((uint)k);
        };

        // ---- SystemConfiguration reachability. This device has no network, and a
        // refusal to answer leaves a game's startup check half done.
        F["_SCNetworkReachabilityCreateWithName"] = (Core c) => { c.ret(c.guest_alloc(16)); };
        F["_SCNetworkReachabilityCreateWithAddress"] = F["_SCNetworkReachabilityCreateWithName"];
        foreach (string n in new[] { "_SCNetworkReachabilitySetCallback", "_SCNetworkReachabilityScheduleWithRunLoop",
                                     "_SCNetworkReachabilityUnscheduleFromRunLoop", "_SCNetworkReachabilitySetDispatchQueue" })
            F[n] = (Core c) => { c.ret(1); };
        F["_SCNetworkReachabilityGetFlags"] = (Core c) => { if (c.arg(1) != 0) c.mem.write32(c.arg(1), 0); c.ret(1); };

        // ---- zlib. Theme files are zips that the SDK expands itself, so the guest
        // gets a real inflater here (HleLocal.Inflater).
        F["_zlibVersion"] = (Core c) => { c.ret(c.alloc_cstr("1.2.8")); };
        F["_zlibCompileFlags"] = (Core c) => { c.ret(0); };
        F["_crc32"] = (Core c) =>
        {
            uint crc = c.arg(0), p = c.arg(1), n = c.arg(2);
            byte[] b = new byte[n];
            if (n > 0) c.mem.read_bytes(p, b, (int)n);
            c.ret(HleLocal.crc32_update(crc, b, (int)n));
        };
        F["_inflateInit2_"] = (Core c) =>
        {
            uint g = c.arg(0);
            HleLocal.Inflater old;
            if (HleLocal.zstreams.TryGetValue(g, out old)) HleLocal.zstreams.Remove(g);
            HleLocal.zstreams[g] = new HleLocal.Inflater((int)c.arg(1));
            c.ret(0);
        };
        F["_inflateInit_"] = (Core c) =>
        {
            uint g = c.arg(0);
            HleLocal.Inflater old;
            if (HleLocal.zstreams.TryGetValue(g, out old)) HleLocal.zstreams.Remove(g);
            HleLocal.zstreams[g] = new HleLocal.Inflater(15);
            c.ret(0);
        };
        F["_inflate"] = (Core c) =>
        {
            uint g = c.arg(0);
            HleLocal.Inflater inf;
            if (!HleLocal.zstreams.TryGetValue(g, out inf)) { c.ret(unchecked((uint)(-2))); return; }
            uint in_p = c.mem.read32(g + 0), in_n = c.mem.read32(g + 4);
            uint out_p = c.mem.read32(g + 12), out_n = c.mem.read32(g + 16);
            byte[] inb = new byte[in_n];
            if (in_n > 0) c.mem.read_bytes(in_p, inb, (int)in_n);
            byte[] outb = new byte[out_n];
            int used, made;
            int r = inf.inflate(inb, (int)in_n, outb, (int)out_n, out used, out made);
            if (made > 0) c.mem.write_bytes(out_p, outb, made);
            inf.totalIn += (ulong)used; inf.totalOut += (ulong)made;
            c.mem.write32(g + 0, in_p + (uint)used);
            c.mem.write32(g + 4, in_n - (uint)used);
            c.mem.write32(g + 8, (uint)inf.totalIn);
            c.mem.write32(g + 12, out_p + (uint)made);
            c.mem.write32(g + 16, out_n - (uint)made);
            c.mem.write32(g + 20, (uint)inf.totalOut);
            c.mem.write32(g + 24, 0);
            c.mem.write32(g + 44, 0);
            c.mem.write32(g + 48, inf.check_value);
            c.ret((uint)r);
        };
        F["_inflateReset"] = (Core c) =>
        {
            HleLocal.Inflater inf;
            if (!HleLocal.zstreams.TryGetValue(c.arg(0), out inf)) { c.ret(unchecked((uint)(-2))); return; }
            inf.reset();
            c.ret(0);
        };
        F["_inflateEnd"] = (Core c) =>
        {
            HleLocal.Inflater inf;
            if (!HleLocal.zstreams.TryGetValue(c.arg(0), out inf)) { c.ret(unchecked((uint)(-2))); return; }
            HleLocal.zstreams.Remove(c.arg(0));
            c.ret(0);
        };

        // ---- ARM VFP soft-float helpers (AAPCS: floats/doubles travel in core registers)
        F["___addsf3vfp"] = (Core c) => { HleLocal.ret_float(c, HleLocal.bits_to_float(c.arg(0)) + HleLocal.bits_to_float(c.arg(1))); };
        F["___subsf3vfp"] = (Core c) => { HleLocal.ret_float(c, HleLocal.bits_to_float(c.arg(0)) - HleLocal.bits_to_float(c.arg(1))); };
        F["___mulsf3vfp"] = (Core c) => { HleLocal.ret_float(c, HleLocal.bits_to_float(c.arg(0)) * HleLocal.bits_to_float(c.arg(1))); };
        F["___divsf3vfp"] = (Core c) => { HleLocal.ret_float(c, HleLocal.bits_to_float(c.arg(0)) / HleLocal.bits_to_float(c.arg(1))); };
        F["___negsf2vfp"] = (Core c) => { HleLocal.ret_float(c, -HleLocal.bits_to_float(c.arg(0))); };
        F["___adddf3vfp"] = (Core c) => { HleLocal.ret_double(c, HleLocal.bits_to_double(c.arg(0), c.arg(1)) + HleLocal.bits_to_double(c.arg(2), c.arg(3))); };
        F["___subdf3vfp"] = (Core c) => { HleLocal.ret_double(c, HleLocal.bits_to_double(c.arg(0), c.arg(1)) - HleLocal.bits_to_double(c.arg(2), c.arg(3))); };
        F["___muldf3vfp"] = (Core c) => { HleLocal.ret_double(c, HleLocal.bits_to_double(c.arg(0), c.arg(1)) * HleLocal.bits_to_double(c.arg(2), c.arg(3))); };
        F["___divdf3vfp"] = (Core c) => { HleLocal.ret_double(c, HleLocal.bits_to_double(c.arg(0), c.arg(1)) / HleLocal.bits_to_double(c.arg(2), c.arg(3))); };
        F["___negdf2vfp"] = (Core c) => { HleLocal.ret_double(c, -HleLocal.bits_to_double(c.arg(0), c.arg(1))); };
        F["___extendsfdf2vfp"] = (Core c) => { HleLocal.ret_double(c, (double)HleLocal.bits_to_float(c.arg(0))); };
        F["___truncdfsf2vfp"] = (Core c) => { HleLocal.ret_float(c, (float)HleLocal.bits_to_double(c.arg(0), c.arg(1))); };
        F["___fixsfsi"] = (Core c) => { c.ret((uint)(int)HleLocal.bits_to_float(c.arg(0))); };
        // The VFP variants of the int/float conversions: a float travels in a core
        // register as its bits, the same as the plain helpers above.
        F["___fixsfsivfp"] = F["___fixsfsi"];
        F["___fixunssfsivfp"] = (Core c) => { c.ret((uint)HleLocal.bits_to_float(c.arg(0))); };
        F["___floatsisfvfp"] = (Core c) => { HleLocal.ret_float(c, (float)(int)c.arg(0)); };
        F["___floatunsisfvfp"] = (Core c) => { HleLocal.ret_float(c, (float)c.arg(0)); };
        F["___fixdfsi"] = (Core c) => { c.ret((uint)(int)HleLocal.bits_to_double(c.arg(0), c.arg(1))); };
        // A double travels in two core registers, so the VFP forms read (r0, r1).
        F["___fixdfsivfp"] = F["___fixdfsi"];
        F["___fixunsdfsi"] = (Core c) => { c.ret((uint)HleLocal.bits_to_double(c.arg(0), c.arg(1))); };
        F["___fixunsdfdivfp"] = F["___fixunsdfsi"];
        F["___floatsidfvfp"] = (Core c) => { HleLocal.ret_double(c, (double)(int)c.arg(0)); };
        F["___floatunsidfvfp"] = (Core c) => { HleLocal.ret_double(c, (double)c.arg(0)); };
        F["___floatsisf"] = (Core c) => { HleLocal.ret_float(c, (float)(int)c.arg(0)); };
        F["___floatsidf"] = (Core c) => { HleLocal.ret_double(c, (double)(int)c.arg(0)); };
        // These helpers return a boolean (1 = true, 0 = false); the compiler tests the
        // result with `cmp r0, #0` + beq/bne, not with the -1/0/1 ordering result.
        F["___gtsf2vfp"] = (Core c) => { c.ret(HleLocal.bits_to_float(c.arg(0)) > HleLocal.bits_to_float(c.arg(1)) ? 1u : 0u); };
        F["___gesf2vfp"] = (Core c) => { c.ret(HleLocal.bits_to_float(c.arg(0)) >= HleLocal.bits_to_float(c.arg(1)) ? 1u : 0u); };
        F["___ltsf2vfp"] = (Core c) => { c.ret(HleLocal.bits_to_float(c.arg(0)) < HleLocal.bits_to_float(c.arg(1)) ? 1u : 0u); };
        F["___lesf2vfp"] = (Core c) => { c.ret(HleLocal.bits_to_float(c.arg(0)) <= HleLocal.bits_to_float(c.arg(1)) ? 1u : 0u); };
        F["___eqsf2vfp"] = (Core c) => { c.ret(HleLocal.bits_to_float(c.arg(0)) == HleLocal.bits_to_float(c.arg(1)) ? 1u : 0u); };
        F["___nesf2vfp"] = (Core c) => { c.ret(HleLocal.bits_to_float(c.arg(0)) != HleLocal.bits_to_float(c.arg(1)) ? 1u : 0u); };
        F["___unordsf2vfp"] = (Core c) =>
        {
            float a = HleLocal.bits_to_float(c.arg(0)), b = HleLocal.bits_to_float(c.arg(1));
            c.ret((a != a || b != b) ? 1u : 0u);
        };
        F["___gtdf2vfp"] = (Core c) => { c.ret(HleLocal.bits_to_double(c.arg(0), c.arg(1)) > HleLocal.bits_to_double(c.arg(2), c.arg(3)) ? 1u : 0u); };
        F["___gedf2vfp"] = (Core c) => { c.ret(HleLocal.bits_to_double(c.arg(0), c.arg(1)) >= HleLocal.bits_to_double(c.arg(2), c.arg(3)) ? 1u : 0u); };
        F["___ltdf2vfp"] = (Core c) => { c.ret(HleLocal.bits_to_double(c.arg(0), c.arg(1)) < HleLocal.bits_to_double(c.arg(2), c.arg(3)) ? 1u : 0u); };
        F["___ledf2vfp"] = (Core c) => { c.ret(HleLocal.bits_to_double(c.arg(0), c.arg(1)) <= HleLocal.bits_to_double(c.arg(2), c.arg(3)) ? 1u : 0u); };
        F["___eqdf2vfp"] = (Core c) => { c.ret(HleLocal.bits_to_double(c.arg(0), c.arg(1)) == HleLocal.bits_to_double(c.arg(2), c.arg(3)) ? 1u : 0u); };
        F["___nedf2vfp"] = (Core c) => { c.ret(HleLocal.bits_to_double(c.arg(0), c.arg(1)) != HleLocal.bits_to_double(c.arg(2), c.arg(3)) ? 1u : 0u); };
        F["___unorddf2vfp"] = (Core c) =>
        {
            double a = HleLocal.bits_to_double(c.arg(0), c.arg(1)), b = HleLocal.bits_to_double(c.arg(2), c.arg(3));
            c.ret((a != a || b != b) ? 1u : 0u);
        };
    }

    private static class HleLocal
    {
        public sealed class ArgSrc
        {
            public Core c; public int slot; public uint va; public bool isva;
            public uint next32()
            {
                if (isva) { uint v = c.mem.read32(va); va += 4; return v; }
                uint v2 = slot < 4 ? c.cpu.r[slot] : c.mem.read32(c.cpu.r[13] + (uint)(4 * (slot - 4)));
                slot++;
                return v2;
            }
            public ulong next64()
            {
                if (isva)
                {
                    va = (va + 7) & ~7u;
                    ulong lo = c.mem.read32(va), hi = c.mem.read32(va + 4);
                    va += 8;
                    return lo | (hi << 32);
                }
                if ((slot & 1) != 0) slot++;
                ulong lo2 = next32();
                ulong hi2 = next32();
                return lo2 | (hi2 << 32);
            }
        }

        public static double bits_to_double(uint lo, uint hi)
        {
            ulong b = ((ulong)hi << 32) | lo;
            return BitConverter.UInt64BitsToDouble(b);
        }
        public static void ret_double(Core c, double d)
        {
            c.ret64(BitConverter.DoubleToUInt64Bits(d));
        }
        public static float bits_to_float(uint v) { return BitConverter.UInt32BitsToSingle(v); }
        public static void ret_float(Core c, float f) { c.ret(BitConverter.SingleToUInt32Bits(f)); }

        public static string to_base(ulong v, int b, bool upper)
        {
            if (v == 0) return "0";
            const string lo = "0123456789abcdef";
            const string up = "0123456789ABCDEF";
            string d = upper ? up : lo;
            var sb = new StringBuilder();
            while (v != 0) { sb.Append(d[(int)(v % (ulong)b)]); v /= (ulong)b; }
            var r = new char[sb.Length];
            for (int i = 0; i < sb.Length; i++) r[i] = sb[sb.Length - 1 - i];
            return new string(r);
        }

        public static string fmt_int(long v, string flags, int width, int prec)
        {
            bool left = flags.IndexOf('-') >= 0, plus = flags.IndexOf('+') >= 0, space = flags.IndexOf(' ') >= 0,
                 zero = flags.IndexOf('0') >= 0;
            bool neg = v < 0;
            ulong mag = neg ? (ulong)(-(v + 1)) + 1 : (ulong)v;
            string digits = mag.ToString();
            if (prec >= 0)
            {
                if (prec == 0 && mag == 0) digits = "";
                else if (digits.Length < prec) digits = new string('0', prec - digits.Length) + digits;
            }
            string sign = neg ? "-" : plus ? "+" : space ? " " : "";
            if (zero && !left && prec < 0 && width > sign.Length + digits.Length)
                digits = new string('0', width - sign.Length - digits.Length) + digits;
            string r = sign + digits;
            if (width > r.Length) r = left ? r.PadRight(width) : r.PadLeft(width);
            return r;
        }

        public static string fmt_uint(ulong v, string flags, int width, int prec, char conv)
        {
            bool left = flags.IndexOf('-') >= 0, hash = flags.IndexOf('#') >= 0, zero = flags.IndexOf('0') >= 0;
            string digits;
            if (conv == 'u') digits = v.ToString();
            else if (conv == 'o') digits = to_base(v, 8, false);
            else digits = to_base(v, 16, conv == 'X');
            if (prec >= 0)
            {
                if (prec == 0 && v == 0) digits = "";
                else if (digits.Length < prec) digits = new string('0', prec - digits.Length) + digits;
            }
            string prefix = "";
            if (hash)
            {
                if (conv == 'x' && v != 0) prefix = "0x";
                else if (conv == 'X' && v != 0) prefix = "0X";
                else if (conv == 'o' && (digits.Length == 0 || digits[0] != '0')) digits = "0" + digits;
            }
            if (zero && !left && prec < 0 && width > prefix.Length + digits.Length)
                digits = new string('0', width - prefix.Length - digits.Length) + digits;
            string r = prefix + digits;
            if (width > r.Length) r = left ? r.PadRight(width) : r.PadLeft(width);
            return r;
        }

        public static string fmt_str(string s, string flags, int width, int prec)
        {
            if (prec >= 0 && s.Length > prec) s = s.Substring(0, prec);
            if (width > s.Length) s = flags.IndexOf('-') >= 0 ? s.PadRight(width) : s.PadLeft(width);
            return s;
        }

        private static string norm_exp(string body, bool upper)
        {
            int ei = body.IndexOfAny(new[] { 'e', 'E' });
            if (ei < 0) return upper ? body.ToUpperInvariant() : body;
            string mant = body.Substring(0, ei);
            string exp = body.Substring(ei + 1);
            char es = 'e';
            if (exp.Length > 0 && (exp[0] == '+' || exp[0] == '-')) { es = upper ? exp[0] : exp[0]; exp = exp.Substring(1); }
            else exp = "+" + exp;
            int ev = 0;
            int.TryParse(exp.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out ev);
            string esign = exp[0] == '-' ? "-" : "+";
            string es2 = ev.ToString("00", CultureInfo.InvariantCulture);
            return mant + (upper ? "E" : "e") + esign + es2;
        }

        private static string hex_float(double ad, int prec, bool upper)
        {
            ulong bits = BitConverter.DoubleToUInt64Bits(ad);
            int exp = (int)((bits >> 52) & 0x7ff);
            ulong mant = bits & 0xFFFFFFFFFFFFFUL;
            if (exp == 0 && mant == 0) return upper ? "0X0P+0" : "0x0p+0";
            if (exp == 0)
            {
                while ((mant & (1UL << 52)) == 0) { mant <<= 1; exp--; }
                exp++;
            }
            else
            {
                exp -= 1023;
            }
            // leading digit is 1; hex digits come from the 52 mantissa bits
            var hs = new StringBuilder();
            for (int i = 12; i >= 0; i--) hs.Append("0123456789abcdef"[(int)((mant >> (i * 4)) & 0xf)]);
            string h = hs.ToString();
            if (prec >= 0)
            {
                if (prec < h.Length) h = h.Substring(0, prec);
                else if (prec > h.Length) h = h.PadRight(prec, '0');
            }
            else
            {
                h = h.TrimEnd('0');
            }
            string e = (exp >= 0 ? "+" : "-") + Math.Abs(exp);
            string body = h.Length > 0 ? "1." + h : "1";
            string r = body + (upper ? "P" : "p") + e;
            return (upper ? "0X" : "0x") + r;
        }

        public static string fmt_double(double d, string flags, int width, int prec, char conv)
        {
            if (prec < 0) prec = 6;
            bool left = flags.IndexOf('-') >= 0, plus = flags.IndexOf('+') >= 0, space = flags.IndexOf(' ') >= 0,
                 hash = flags.IndexOf('#') >= 0, zero = flags.IndexOf('0') >= 0;
            bool upper = conv == 'E' || conv == 'F' || conv == 'G' || conv == 'A';
            char lc = char.ToLowerInvariant(conv);
            string sign = "";
            if (double.IsNaN(d))
            {
                sign = double.IsNegative(d) ? "-" : plus ? "+" : space ? " " : "";
                string t = sign + (upper ? "NAN" : "nan");
                return width > t.Length ? (left ? t.PadRight(width) : t.PadLeft(width)) : t;
            }
            if (double.IsInfinity(d))
            {
                sign = d < 0 ? "-" : plus ? "+" : space ? " " : "";
                string t = sign + (upper ? "INF" : "inf");
                return width > t.Length ? (left ? t.PadRight(width) : t.PadLeft(width)) : t;
            }
            double ad = d;
            if (ad < 0) { sign = "-"; ad = -ad; }
            else if (plus) sign = "+";
            else if (space) sign = " ";
            string body;
            if (lc == 'f')
            {
                body = ad.ToString("F" + prec, CultureInfo.InvariantCulture);
                if (prec == 0 && hash) body += ".";
            }
            else if (lc == 'e')
            {
                body = ad.ToString((prec == 0 ? "0" : "0." + new string('0', prec)) + "e+00", CultureInfo.InvariantCulture);
                if (prec == 0 && hash)
                {
                    int ei = body.IndexOfAny(new[] { 'e', 'E' });
                    if (ei >= 0) body = body.Insert(ei, ".");
                }
                body = norm_exp(body, upper);
            }
            else if (lc == 'g')
            {
                if (prec == 0) prec = 1;
                body = ad.ToString("G" + prec, CultureInfo.InvariantCulture);
                body = norm_exp(body, upper);
            }
            else
            {
                body = hex_float(ad, prec, upper);
            }
            if (zero && !left && width > sign.Length + body.Length)
                body = new string('0', width - sign.Length - body.Length) + body;
            string r = sign + body;
            if (width > r.Length) r = left ? r.PadRight(width) : r.PadLeft(width);
            return r;
        }

        public static bool is_space(char ch) { return ch == ' ' || ch == '\t' || ch == '\n' || ch == '\r' || ch == '\f' || ch == '\v'; }
        public static bool is_digit(char ch) { return ch >= '0' && ch <= '9'; }
        public static int ascii_tolower(int c) { return (c >= 'A' && c <= 'Z') ? c + 32 : c; }
        public static int ascii_toupper(int c) { return (c >= 'a' && c <= 'z') ? c - 32 : c; }

        public static long hle_strtol(string s, out int end, int radix)
        {
            int i = 0, n = s.Length;
            while (i < n && is_space(s[i])) i++;
            bool neg = false;
            if (i < n && (s[i] == '+' || s[i] == '-')) { neg = s[i] == '-'; i++; }
            int b = radix;
            if (b == 0)
            {
                if (i + 1 < n && s[i] == '0' && (s[i + 1] == 'x' || s[i + 1] == 'X')) { b = 16; i += 2; }
                else if (i < n && s[i] == '0') b = 8;
                else b = 10;
            }
            else if (b == 16 && i + 1 < n && s[i] == '0' && (s[i + 1] == 'x' || s[i + 1] == 'X')) i += 2;
            if (b < 2 || b > 36) { end = 0; return 0; }
            int start = i;
            long val = 0;
            while (i < n)
            {
                int d = digit_val(s[i]);
                if (d < 0 || d >= b) break;
                val = val * b + d;
                i++;
            }
            if (i == start) { end = 0; return 0; }
            end = i;
            return neg ? -val : val;
        }

        public static int digit_val(char ch)
        {
            if (ch >= '0' && ch <= '9') return ch - '0';
            if (ch >= 'a' && ch <= 'z') return ch - 'a' + 10;
            if (ch >= 'A' && ch <= 'Z') return ch - 'A' + 10;
            return -1;
        }

        public static double hle_strtod(string s, out int end)
        {
            int i = 0, n = s.Length;
            while (i < n && is_space(s[i])) i++;
            int start = i;
            if (i < n && (s[i] == '+' || s[i] == '-')) i++;
            int ds = i;
            while (i < n && is_digit(s[i])) i++;
            if (i < n && s[i] == '.')
            {
                i++;
                while (i < n && is_digit(s[i])) i++;
            }
            if (i == ds || (i == ds + 1 && s[ds] == '.' && i == ds + 1))
            {
                // no digits at all
            }
            int mant_end = i;
            if (i < n && (s[i] == 'e' || s[i] == 'E'))
            {
                int j = i + 1;
                if (j < n && (s[j] == '+' || s[j] == '-')) j++;
                int ed = j;
                while (j < n && is_digit(s[j])) j++;
                if (j > ed) i = j;
            }
            // special values
            string rest = s.Substring(start, Math.Min(n - start, 8));
            if (rest.StartsWith("inf", StringComparison.OrdinalIgnoreCase)) { end = start + 3; return (s.Length > start && s[start] == '-') ? double.NegativeInfinity : double.PositiveInfinity; }
            if (rest.StartsWith("+inf", StringComparison.OrdinalIgnoreCase)) { end = start + 4; return double.PositiveInfinity; }
            if (rest.StartsWith("-inf", StringComparison.OrdinalIgnoreCase)) { end = start + 4; return double.NegativeInfinity; }
            if (rest.StartsWith("nan", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("+nan", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("-nan", StringComparison.OrdinalIgnoreCase))
            {
                int e2 = start + (rest[0] == 'n' || rest[0] == 'N' ? 3 : 4);
                end = e2;
                return double.NaN;
            }
            string tok = s.Substring(start, i - start);
            double v;
            if (tok.Length == 0 || !double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
            {
                end = mant_end > start ? mant_end : 0;
                if (end == 0) return 0;
                // fallback: parse the mantissa part without an exponent
                if (!double.TryParse(s.Substring(start, mant_end - start), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) { end = 0; return 0; }
                return v;
            }
            end = i;
            return v;
        }

        public static uint crc32_update(uint crc, byte[] data, int len)
        {
            crc ^= 0xffffffffu;
            for (int i = 0; i < len; i++) crc = crc_table[(crc ^ data[i]) & 0xff] ^ (crc >> 8);
            return crc ^ 0xffffffffu;
        }

        public static readonly uint[] crc_table = MakeCrcTable();
        private static uint[] MakeCrcTable()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                t[i] = c;
            }
            return t;
        }

        public static void write_cstr(Core c, uint dest, string s)
        {
            byte[] b = Encoding.Latin1.GetBytes(s);
            if (b.Length > 0) c.mem.write_bytes(dest, b, b.Length);
            c.mem.write8(dest + (uint)b.Length, 0);
        }

        // ---- incremental zlib/gzip/raw-deflate inflater (replaces the host zlib the C++ used)
        public sealed class Inflater
        {
            const int NEED = 0, NEED_OUT = 1, DONE = 2, ERR = 3;
            public int wrap;        // 0 raw, 1 zlib, 2 gzip, 3 auto
            public int mode;        // 0 header, 1 block, 2 stored len, 3 stored copy, 4 dyn head, 5 dyn clens, 6 dyn lens, 7 symbols, 8 dist, 9 copy, 10 trailer, 11 done, 12 error
            ulong bitbuf = 0; int bitcnt = 0;
            byte[] win; int wpos = 0;
            public ulong produced = 0;
            public ulong totalIn = 0, totalOut = 0;
            uint s1 = 1, s2 = 0;          // adler32 of the output (zlib streams)
            uint crc = 0xffffffffu;       // crc32 register (gzip streams)
            bool isGzip = false, bfinal = false;
            int hdrPhase = 0, hdrIdx = 0, gzFlags = 0, gzStep = 0, gzSkip = 0;
            byte[] hdr = new byte[12];
            uint storedRemain = 0;
            int nlen = 0, ndist = 0, ncode = 0;
            int[] clens = new int[19];
            int[] lens = new int[320];
            int lensIdx = 0, repPrev = 0;
            int pendingSym = -1, pendingRep = 0, pendingVal = 0;
            int huffCode = 0, huffLen = 0;
            Dictionary<int, int> litHuff = null, distHuff = null, clHuff = null;
            int litMax = 0, distMax = 0, clMax = 0;
            uint matchLen = 0; int matchDist = 0;
            int trailerIdx = 0, trailerNeed = 0;
            byte[] inBuf = null, outBuf = null;
            int inLen = 0, inPos = 0, outLen = 0, outPos = 0;

            static readonly int[] clOrder = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };
            static readonly int[] lenBase = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258 };
            static readonly int[] lenExtra = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0 };
            static readonly int[] distBase = { 1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577 };
            static readonly int[] distExtra = { 0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13 };
            static readonly Dictionary<int, int> fixedLitHuff, fixedDistHuff;
            static readonly int fixedLitMax, fixedDistMax;

            static Inflater()
            {
                var lit = new int[288];
                for (int i = 0; i < 288; i++) lit[i] = i < 144 ? 8 : i < 256 ? 9 : i < 280 ? 7 : 8;
                bool ok;
                fixedLitHuff = build_huff(lit, 0, 288, out fixedLitMax, out ok);
                var dist = new int[32];
                for (int i = 0; i < 32; i++) dist[i] = 5;
                fixedDistHuff = build_huff(dist, 0, 32, out fixedDistMax, out ok);
            }

            static Dictionary<int, int> build_huff(int[] lengths, int off, int n, out int maxLen, out bool ok)
            {
                var blCount = new int[16];
                maxLen = 0; ok = true;
                for (int i = 0; i < n; i++)
                {
                    int l = lengths[off + i];
                    if (l < 0 || l > 15) { ok = false; continue; }
                    if (l > 0) blCount[l]++;
                    if (l > maxLen) maxLen = l;
                }
                int left = 1;
                for (int l = 1; l <= 15; l++) { left <<= 1; left -= blCount[l]; if (left < 0) ok = false; }
                var next = new int[16];
                int code = 0;
                for (int l = 1; l <= 15; l++) { code = (code + blCount[l - 1]) << 1; next[l] = code; }
                var d = new Dictionary<int, int>();
                for (int i = 0; i < n; i++)
                {
                    int l = lengths[off + i];
                    if (l != 0) d[(l << 16) | next[l]++] = i;
                }
                return d;
            }

            public Inflater(int windowBits)
            {
                // same decoding of windowBits as zlib's inflateInit2_:
                // 8..15 = zlib, 16..31 = gzip, 32..47 = auto (zlib or gzip), < 0 = raw deflate
                if (windowBits < 0) wrap = 0;
                else if (windowBits > 15) wrap = (windowBits >> 4) + 1;
                else wrap = 1;
                win = new byte[32768];
                reset();
            }

            public void reset()
            {
                mode = 0; bitbuf = 0; bitcnt = 0; wpos = 0; produced = 0; totalIn = 0; totalOut = 0; s1 = 1; s2 = 0; crc = 0xffffffffu;
                isGzip = false; bfinal = false; hdrPhase = 0; hdrIdx = 0; gzFlags = 0; gzStep = 0; gzSkip = 0;
                storedRemain = 0; pendingSym = -1; pendingRep = 0; pendingVal = 0; repPrev = 0; lensIdx = 0;
                huffCode = 0; huffLen = 0; trailerIdx = 0; trailerNeed = 0; matchLen = 0; matchDist = 0;
                litHuff = null; distHuff = null; clHuff = null; litMax = 0; distMax = 0; clMax = 0;
                if (win != null) Array.Clear(win, 0, win.Length);
            }

            public uint adler { get { return (s2 << 16) | s1; } }
            public uint check_value { get { return isGzip ? (crc ^ 0xffffffffu) : adler; } }

            bool ensure(int n)
            {
                while (bitcnt < n && inPos < inLen) { bitbuf |= (ulong)inBuf[inPos++] << bitcnt; bitcnt += 8; }
                return bitcnt >= n;
            }
            uint get(int n)
            {
                uint v = (uint)(bitbuf & ((1UL << n) - 1));
                bitbuf >>= n; bitcnt -= n;
                return v;
            }
            void align() { bitbuf = 0; bitcnt = 0; }

            void emit(byte b)
            {
                outBuf[outPos++] = b;
                win[wpos] = b; wpos = (wpos + 1) & 32767;
                produced++;
                if (isGzip) crc = crc_table[(crc ^ b) & 0xff] ^ (crc >> 8);
                else
                {
                    s1 += b; if (s1 >= 65521) s1 -= 65521;
                    s2 += s1; if (s2 >= 65521) s2 -= 65521;
                }
            }

            int data_error() { mode = 12; return ERR; }

            // Returns 0 (need more input/output), 1 (Z_STREAM_END) or -3 (Z_DATA_ERROR).
            public int inflate(byte[] inb, int inN, byte[] outb, int outN, out int used, out int made)
            {
                inBuf = inb; inLen = inN; inPos = 0;
                outBuf = outb; outLen = outN; outPos = 0;
                int res = loop();
                used = inPos; made = outPos;
                inBuf = null; outBuf = null;
                if (res == DONE) return 1;
                if (res == ERR) return -3;
                if (used > 0 || made > 0) return 0;
                return -5;
            }

            int loop()
            {
                for (;;)
                {
                    switch (mode)
                    {
                        case 0:
                            if (wrap == 0) { mode = 1; continue; }
                            if (hdrPhase == 0)
                            {
                                if (wrap == 3)
                                {
                                    if (!ensure(8)) return NEED;
                                    isGzip = (bitbuf & 0xff) == 0x1f;
                                }
                                else isGzip = wrap == 2;
                                hdrPhase = isGzip ? 1 : 10;
                                hdrIdx = 0;
                            }
                            if (hdrPhase == 1)
                            {
                                while (hdrIdx < 10)
                                {
                                    if (!ensure(8)) return NEED;
                                    hdr[hdrIdx++] = (byte)get(8);
                                }
                                if (hdr[0] != 0x1f || hdr[1] != 0x8b || hdr[2] != 8) return data_error();
                                gzFlags = hdr[3]; gzStep = 0; gzSkip = 0;
                                hdrPhase = 2;
                            }
                            if (hdrPhase == 2)
                            {
                                if (gzStep == 0)
                                {
                                    if ((gzFlags & 4) != 0)
                                    {
                                        if (!ensure(16)) return NEED;
                                        gzSkip = (int)get(16);
                                        gzStep = 1;
                                    }
                                    else gzStep = 2;
                                }
                                if (gzStep == 1)
                                {
                                    while (gzSkip > 0) { if (inPos >= inLen) return NEED; inPos++; gzSkip--; }
                                    gzStep = 2;
                                }
                                if (gzStep == 2) gzStep = (gzFlags & 8) != 0 ? 3 : 5;
                                if (gzStep == 3)
                                {
                                    for (;;)
                                    {
                                        if (!ensure(8)) return NEED;
                                        if ((byte)get(8) == 0) break;
                                    }
                                    gzStep = 5;
                                }
                                if (gzStep == 5) gzStep = (gzFlags & 16) != 0 ? 6 : 8;
                                if (gzStep == 6)
                                {
                                    for (;;)
                                    {
                                        if (!ensure(8)) return NEED;
                                        if ((byte)get(8) == 0) break;
                                    }
                                    gzStep = 8;
                                }
                                if (gzStep == 8)
                                {
                                    if ((gzFlags & 2) != 0) { gzSkip = 2; gzStep = 9; } else gzStep = 10;
                                }
                                if (gzStep == 9)
                                {
                                    while (gzSkip > 0) { if (inPos >= inLen) return NEED; inPos++; gzSkip--; }
                                    gzStep = 10;
                                }
                                if (gzStep == 10) mode = 1;
                                continue;
                            }
                            if (hdrPhase == 10)
                            {
                                while (hdrIdx < 2)
                                {
                                    if (!ensure(8)) return NEED;
                                    hdr[hdrIdx++] = (byte)get(8);
                                }
                                uint cmf = hdr[0], flg = hdr[1];
                                if (((cmf << 8) | flg) % 31 != 0 || (cmf & 0x0f) != 8) return data_error();
                                if ((flg & 0x20) != 0)
                                {
                                    if (!ensure(32)) return NEED;
                                    get(32);
                                }
                                mode = 1;
                                continue;
                            }
                            return data_error();

                        case 1: // block header
                        {
                            if (!ensure(3)) return NEED;
                            bfinal = get(1) != 0;
                            int btype = (int)get(2);
                            if (btype == 0) { align(); mode = 2; }
                            else if (btype == 1)
                            {
                                litHuff = fixedLitHuff; distHuff = fixedDistHuff; litMax = fixedLitMax; distMax = fixedDistMax;
                                huffCode = 0; huffLen = 0; pendingSym = -1;
                                mode = 7;
                            }
                            else if (btype == 2) { mode = 4; }
                            else return data_error();
                            continue;
                        }

                        case 2: // stored block lengths
                        {
                            if (!ensure(32)) return NEED;
                            uint len = get(16), nlenv = get(16);
                            if (((len ^ 0xffff) & 0xffff) != nlenv) return data_error();
                            storedRemain = len;
                            mode = 3;
                            continue;
                        }

                        case 3: // stored block copy
                        {
                            while (storedRemain > 0)
                            {
                                if (inPos >= inLen) return NEED;
                                if (outPos >= outLen) return NEED_OUT;
                                emit(inBuf[inPos++]);
                                storedRemain--;
                            }
                            if (bfinal) { if (wrap == 0) mode = 11; else { trailerIdx = 0; trailerNeed = isGzip ? 8 : 4; mode = 10; } }
                            else mode = 1;
                            continue;
                        }

                        case 4: // dynamic block header
                        {
                            if (!ensure(14)) return NEED;
                            nlen = (int)get(5) + 257;
                            ndist = (int)get(5) + 1;
                            ncode = (int)get(4) + 4;
                            if (nlen > 286 || ndist > 30) return data_error();
                            for (int i = 0; i < 19; i++) clens[i] = 0;
                            lensIdx = 0; pendingSym = -1; pendingRep = 0;
                            mode = 5;
                            continue;
                        }

                        case 5: // code-length code lengths
                        {
                            while (lensIdx < ncode)
                            {
                                if (!ensure(3)) return NEED;
                                clens[clOrder[lensIdx++]] = (int)get(3);
                            }
                            bool ok;
                            clHuff = build_huff(clens, 0, 19, out clMax, out ok);
                            if (!ok || clMax == 0) return data_error();
                            huffCode = 0; huffLen = 0; lensIdx = 0; repPrev = 0; pendingSym = -1; pendingRep = 0;
                            mode = 6;
                            continue;
                        }

                        case 6: // literal and distance code lengths
                        {
                            int total = nlen + ndist;
                            while (lensIdx < total)
                            {
                                if (pendingRep > 0)
                                {
                                    int k2 = pendingRep;
                                    if (lensIdx + k2 > total) return data_error();
                                    for (int i = 0; i < k2; i++) lens[lensIdx++] = pendingVal;
                                    pendingRep = 0;
                                    continue;
                                }
                                int sym = pendingSym;
                                if (sym < 0)
                                {
                                    while (true)
                                    {
                                        if (!ensure(1)) return NEED;
                                        huffCode = (huffCode << 1) | (int)get(1);
                                        huffLen++;
                                        if (clHuff.TryGetValue((huffLen << 16) | huffCode, out sym)) break;
                                        if (huffLen > clMax) return data_error();
                                    }
                                    huffCode = 0; huffLen = 0;
                                    pendingSym = sym;
                                }
                                if (sym < 16) { lens[lensIdx++] = sym; repPrev = sym; pendingSym = -1; continue; }
                                int eb = sym == 16 ? 2 : (sym == 17 ? 3 : 7);
                                if (!ensure(eb)) return NEED;
                                int ex = (int)get(eb);
                                pendingSym = -1;
                                int rep, val;
                                if (sym == 16)
                                {
                                    if (lensIdx == 0) return data_error();
                                    rep = 3 + ex; val = repPrev;
                                }
                                else if (sym == 17) { rep = 3 + ex; val = 0; }
                                else { rep = 11 + ex; val = 0; }
                                if (lensIdx + rep > total) return data_error();
                                pendingRep = rep; pendingVal = val; repPrev = val;
                            }
                            bool ok1, ok2;
                            litHuff = build_huff(lens, 0, nlen, out litMax, out ok1);
                            distHuff = build_huff(lens, nlen, ndist, out distMax, out ok2);
                            if (!ok1 || !ok2) return data_error();
                            if (lens[256] == 0) return data_error();
                            huffCode = 0; huffLen = 0; pendingSym = -1;
                            mode = 7;
                            continue;
                        }

                        case 7: // literal / length symbol
                        {
                            int sym = pendingSym;
                            if (sym < 0)
                            {
                                while (true)
                                {
                                    if (!ensure(1)) return NEED;
                                    huffCode = (huffCode << 1) | (int)get(1);
                                    huffLen++;
                                    if (litHuff.TryGetValue((huffLen << 16) | huffCode, out sym)) break;
                                    if (huffLen > litMax) return data_error();
                                }
                                huffCode = 0; huffLen = 0;
                            }
                            if (sym < 256)
                            {
                                if (outPos >= outLen) { pendingSym = sym; return NEED_OUT; }
                                pendingSym = -1;
                                emit((byte)sym);
                                continue;
                            }
                            if (sym == 256)
                            {
                                pendingSym = -1;
                                if (bfinal) { if (wrap == 0) mode = 11; else { align(); trailerIdx = 0; trailerNeed = isGzip ? 8 : 4; mode = 10; } }
                                else mode = 1;
                                continue;
                            }
                            if (sym > 285) return data_error();
                            pendingSym = sym;
                            int li = sym - 257;
                            int eb = lenExtra[li];
                            if (!ensure(eb)) return NEED;
                            matchLen = (uint)(lenBase[li] + (int)get(eb));
                            pendingSym = -1;
                            huffCode = 0; huffLen = 0;
                            mode = 8;
                            continue;
                        }

                        case 8: // distance symbol
                        {
                            int sym;
                            if (pendingSym >= 0) sym = pendingSym;
                            else
                            {
                                while (true)
                                {
                                    if (!ensure(1)) return NEED;
                                    huffCode = (huffCode << 1) | (int)get(1);
                                    huffLen++;
                                    if (distHuff.TryGetValue((huffLen << 16) | huffCode, out sym)) break;
                                    if (huffLen > distMax) return data_error();
                                }
                                huffCode = 0; huffLen = 0;
                            }
                            if (sym > 29) return data_error();
                            pendingSym = sym;
                            int eb = distExtra[sym];
                            if (!ensure(eb)) return NEED;
                            int dist = distBase[sym] + (int)get(eb);
                            pendingSym = -1;
                            if ((ulong)dist > produced) return data_error();
                            matchDist = dist;
                            mode = 9;
                            continue;
                        }

                        case 9: // copy match
                        {
                            while (matchLen > 0)
                            {
                                if (outPos >= outLen) return NEED_OUT;
                                byte b = win[(wpos - matchDist) & 32767];
                                emit(b);
                                matchLen--;
                            }
                            mode = 7;
                            continue;
                        }

                        case 10: // stream trailer (adler32 / crc32 + isize)
                        {
                            while (trailerIdx < trailerNeed)
                            {
                                if (!ensure(8)) return NEED;
                                hdr[trailerIdx++] = (byte)get(8);
                            }
                            if (!isGzip)
                            {
                                uint exp = ((uint)hdr[0] << 24) | ((uint)hdr[1] << 16) | ((uint)hdr[2] << 8) | hdr[3];
                                if (exp != adler) return data_error();
                            }
                            else
                            {
                                uint crcExp = (uint)hdr[0] | ((uint)hdr[1] << 8) | ((uint)hdr[2] << 16) | ((uint)hdr[3] << 24);
                                uint sizeExp = (uint)hdr[4] | ((uint)hdr[5] << 8) | ((uint)hdr[6] << 16) | ((uint)hdr[7] << 24);
                                if (crcExp != (crc ^ 0xffffffffu) || sizeExp != (uint)produced) return data_error();
                            }
                            mode = 11;
                            continue;
                        }

                        case 11:
                            return DONE;
                        default:
                            return ERR;
                    }
                }
            }
        }

        public static readonly Dictionary<uint, Inflater> zstreams = new Dictionary<uint, Inflater>();
        public static int timedbg_count = 0;
        public static uint al_queued(Core c, uint src) { uint v; return c.al_queued.TryGetValue(src, out v) ? v : 0; }

        // ---- strftime (host C library in the C++): common specifiers
        static readonly string[] dayNamesShort = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
        static readonly string[] dayNamesLong = { "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" };
        static readonly string[] monNamesShort = { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };
        static readonly string[] monNamesLong = { "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December" };

        static long days_from_civil(long y, int m, int d)
        {
            y -= m <= 2 ? 1 : 0;
            long era = (y >= 0 ? y : y - 399) / 400;
            long yoe = y - era * 400;
            long doy = (153 * (m + (m > 2 ? -3 : 9)) + 2) / 5 + d - 1;
            long doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
            return era * 146097 + doe - 719468;
        }
        static void civil_from_days(long z, out long y, out int m, out int d)
        {
            z += 719468;
            long era = (z >= 0 ? z : z - 146096) / 146097;
            long doe = z - era * 146097;
            long yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
            y = yoe + era * 400;
            long doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
            long mp = (5 * doy + 2) / 153;
            d = (int)(doy - (153 * mp + 2) / 5 + 1);
            m = (int)(mp + (mp < 10 ? 3 : -9));
            y += m <= 2 ? 1 : 0;
        }

        public static string hle_strftime(string fmt, int[] f)
        {
            int sec = f[0], min = f[1], hour = f[2], mday = f[3], mon = f[4], year = f[5], wday = f[6], yday = f[7];
            var sb = new StringBuilder();
            int fullYear = 1900 + year;
            int idxM = ((mon % 12) + 12) % 12;
            int idxW = ((wday % 7) + 7) % 7;
            int iwday = idxW == 0 ? 7 : idxW;
            long days = days_from_civil(fullYear, idxM + 1, mday);
            long epoch = days * 86400L + hour * 3600L + min * 60L + sec;
            // ISO week year and week number
            long thuDays = days + (4 - iwday);
            long isoY; int isoM, isoD;
            civil_from_days(thuDays, out isoY, out isoM, out isoD);
            long jan1Thu = days_from_civil(isoY, 1, 1);
            int isoWeek = (int)((thuDays - jan1Thu) / 7) + 1;
            int h12 = hour % 12; if (h12 == 0) h12 = 12;
            for (int i = 0; i < fmt.Length; i++)
            {
                char ch = fmt[i];
                if (ch != '%') { sb.Append(ch); continue; }
                i++;
                if (i >= fmt.Length) break;
                char c = fmt[i];
                if (c == 'E' || c == 'O') { if (i + 1 < fmt.Length) c = fmt[++i]; }
                switch (c)
                {
                    case 'a': sb.Append(dayNamesShort[idxW]); break;
                    case 'A': sb.Append(dayNamesLong[idxW]); break;
                    case 'b': case 'h': sb.Append(monNamesShort[idxM]); break;
                    case 'B': sb.Append(monNamesLong[idxM]); break;
                    case 'c': sb.Append(hle_strftime("%a %b %e %H:%M:%S %Y", f)); break;
                    case 'C': sb.Append((fullYear / 100).ToString("00")); break;
                    case 'd': sb.Append(mday.ToString("00")); break;
                    case 'D': sb.Append(hle_strftime("%m/%d/%y", f)); break;
                    case 'e': sb.Append(mday.ToString().PadLeft(2)); break;
                    case 'F': sb.Append(hle_strftime("%Y-%m-%d", f)); break;
                    case 'g': sb.Append((((isoY % 100) + 100) % 100).ToString("00")); break;
                    case 'G': sb.Append(isoY.ToString()); break;
                    case 'H': sb.Append(hour.ToString("00")); break;
                    case 'I': sb.Append(h12.ToString("00")); break;
                    case 'j': sb.Append((yday + 1).ToString("000")); break;
                    case 'k': sb.Append(hour.ToString().PadLeft(2)); break;
                    case 'l': sb.Append(h12.ToString().PadLeft(2)); break;
                    case 'm': sb.Append((idxM + 1).ToString("00")); break;
                    case 'M': sb.Append(min.ToString("00")); break;
                    case 'n': sb.Append('\n'); break;
                    case 'p': sb.Append(hour < 12 ? "AM" : "PM"); break;
                    case 'P': sb.Append(hour < 12 ? "am" : "pm"); break;
                    case 'r': sb.Append(hle_strftime("%I:%M:%S %p", f)); break;
                    case 'R': sb.Append(hle_strftime("%H:%M", f)); break;
                    case 's': sb.Append(epoch.ToString()); break;
                    case 'S': sb.Append(sec.ToString("00")); break;
                    case 't': sb.Append('\t'); break;
                    case 'T': sb.Append(hle_strftime("%H:%M:%S", f)); break;
                    case 'u': sb.Append(iwday.ToString()); break;
                    case 'U': sb.Append(((yday + 7 - idxW) / 7).ToString("00")); break;
                    case 'V': sb.Append(isoWeek.ToString("00")); break;
                    case 'w': sb.Append(idxW.ToString()); break;
                    case 'W': sb.Append(((yday + 7 - ((idxW + 6) % 7)) / 7).ToString("00")); break;
                    case 'x': sb.Append(hle_strftime("%m/%d/%y", f)); break;
                    case 'X': sb.Append(hle_strftime("%H:%M:%S", f)); break;
                    case 'y': sb.Append((((fullYear % 100) + 100) % 100).ToString("00")); break;
                    case 'Y': sb.Append(fullYear.ToString()); break;
                    case 'z': sb.Append("+0000"); break;
                    case 'Z': sb.Append("UTC"); break;
                    case '%': sb.Append('%'); break;
                    default: sb.Append('%').Append(c); break;
                }
            }
            return sb.ToString();
        }
    }
}
