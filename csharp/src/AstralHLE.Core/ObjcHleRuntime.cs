// AstralHLE core (C#): HLE for pthreads, the C++ runtime, stdio, NSException and NSLog.
// Port of app/src/main/cpp/objc_hle_runtime.cpp.
//
// C++ exceptions use the setjmp/longjmp (SjLj) scheme of old GCC Apple builds:
// GCC keeps a chain of SjLj_Function_Context records on the guest stack
// (prev+0, call_site+4, data[4]+8, personality+24, lsda+28, jbuf+32). Instead of
// libgcc, this core walks that chain, looks in the frame's exception table for
// a handler, writes the landing pad number and the exception into the record,
// and resumes the frame at the address it saved when it entered the try block.
// The chain lives in Core::sjlj_heads, one entry per execution context.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AstralHLE;

public partial class Core
{
    // The name of the exception code in this file, printed in every report. A
    // report without this word runs older code, whatever its build date says.
    public static string eh_code_tag() { return "eh-image3"; }

    public void install_objc_hle_runtime(Fwd F)
    {
        // ---- pthread / mach threads: single-threaded for now
        // Run the start routine as a guest thread on our frame loop.
        F["_pthread_create"] = (Core c) =>
        {
            uint outPtr = c.arg(0), fn = c.arg(2), arg = c.arg(3);
            if (outPtr != 0) c.mem.write32(outPtr, 0x1000 + (uint)c.threads.Count);
            c.start_guest_function(fn, arg);
            c.ret(0);
        };
        F["_pthread_self"] = (Core c) => { c.ret(0x1000); };
        F["_pthread_mach_thread_np"] = (Core c) => { c.ret(0x1000); };
        F["_pthread_cancel"] = (Core c) => { c.ret(0); };
        F["_pthread_join"] = (Core c) => { c.ret(0); };
        F["_pthread_getschedparam"] = (Core c) =>
        {
            if (c.arg(1) != 0) c.mem.write32(c.arg(1), 0);      // policy
            if (c.arg(2) != 0) { c.mem.write32(c.arg(2), 31); c.mem.write32(c.arg(2) + 4, 0); }
            c.ret(0);
        };
        F["_pthread_setschedparam"] = (Core c) => { c.ret(0); };
        F["_pthread_detach"] = (Core c) => { c.ret(0); };
        // Ending a thread must not end the program: just close that thread's slice.
        F["_pthread_exit"] = (Core c) =>
        {
            if (c.thread_running) { c.thread_end = true; c.stop_after_hle = true; return; }
            c.request_exit(0, "pthread_exit");
        };
        F["_thread_info"] = (Core c) => { c.ret(0xFFFFFFFFu); };
        F["_thread_policy_set"] = (Core c) => { c.ret(0); };

        // ---- C++ runtime support
        F["__Znwm"] = (Core c) => { c.ret(c.guest_alloc(c.arg(0) != 0 ? c.arg(0) : 1)); };
        F["__Znam"] = F["__Znwm"];
        F["__ZnwmRKSt9nothrow_t"] = F["__Znwm"];
        F["__ZnamRKSt9nothrow_t"] = F["__Znwm"];
        // ---- per-process globals (the key manager) and dlopen
        F["__keymgr_set_and_unlock_processwide_ptr"] = (Core c) =>
        {
            ObjcHleRuntimeLocal.g_keymgr[(int)c.arg(0)] = c.arg(1);
            c.ret(0);
        };
        F["__keymgr_get_and_lock_processwide_ptr"] = (Core c) =>
        {
            c.ret(ObjcHleRuntimeLocal.g_keymgr.TryGetValue((int)c.arg(0), out uint v) ? v : 0);
        };
        F["__keymgr_get_and_lock_processwide_ptr_2"] = F["__keymgr_get_and_lock_processwide_ptr"];
        F["__keymgr_set_lock"] = (Core c) => { c.ret(0); };
        F["__keymgr_unlock"] = (Core c) => { c.ret(0); };
        // A game opens a system library to look for a symbol. Nothing new can be
        // loaded here, so the open succeeds and a lookup of an unknown name is nil.
        F["_dlopen"] = (Core c) => { c.ret((c.arg(1) & 1) != 0 ? 0u : 0x0D10AD00u); };
        F["_dlclose"] = (Core c) => { c.ret(0); };
        // No library is loaded, so no symbol is found.
        F["_dlsym"] = (Core c) => { c.ret(0); };
        F["_dlerror"] = (Core c) => { c.ret(0); };

        // ---- std::string (libstdc++)
        // std::ios_base::Init only wires up the standard streams; there are none here.
        F["__ZNSt8ios_base4InitC1Ev"] = (Core c) => { c.ret(0); };
        F["__ZNSt8ios_base4InitD1Ev"] = (Core c) => { c.ret(0); };
        F["__ZNSsC1Ev"] = (Core c) => { ObjcHleRuntimeLocal.sstr_destroy(c, c.arg(0)); c.ret(c.arg(0)); };
        F["__ZNSsC2Ev"] = F["__ZNSsC1Ev"];
        F["__ZNSsC1EPKcRKSaIcE"] = (Core c) =>
        {
            ObjcHleRuntimeLocal.sstr_set(c, c.arg(0), c.arg(1) != 0 ? c.mem.cstring(c.arg(1), 1 << 16) : "");
            c.ret(c.arg(0));
        };
        F["__ZNSsC2EPKcRKSaIcE"] = F["__ZNSsC1EPKcRKSaIcE"];
        F["__ZNSsC1ERKSs"] = (Core c) => { ObjcHleRuntimeLocal.sstr_set(c, c.arg(0), ObjcHleRuntimeLocal.sstr_get(c, c.arg(1))); c.ret(c.arg(0)); };
        F["__ZNSsC2ERKSs"] = F["__ZNSsC1ERKSs"];
        F["__ZNSsD1Ev"] = (Core c) => { ObjcHleRuntimeLocal.sstr_destroy(c, c.arg(0)); };
        F["__ZNSsD2Ev"] = F["__ZNSsD1Ev"];
        F["__ZNSs6assignEPKc"] = (Core c) => { ObjcHleRuntimeLocal.sstr_set(c, c.arg(0), c.arg(1) != 0 ? c.mem.cstring(c.arg(1), 1 << 16) : ""); c.ret(c.arg(0)); };
        F["__ZNSs6assignEPKcm"] = (Core c) =>
        {
            byte[] b = new byte[(int)c.arg(2)];
            if (c.arg(2) != 0) c.mem.read_bytes(c.arg(1), b, (int)c.arg(2));
            ObjcHleRuntimeLocal.sstr_set(c, c.arg(0), Encoding.Latin1.GetString(b));
            c.ret(c.arg(0));
        };
        F["__ZNSs6assignERKSs"] = (Core c) => { ObjcHleRuntimeLocal.sstr_set(c, c.arg(0), ObjcHleRuntimeLocal.sstr_get(c, c.arg(1))); c.ret(c.arg(0)); };
        F["__ZNSs6appendEPKc"] = (Core c) =>
        {
            string s = ObjcHleRuntimeLocal.sstr_get(c, c.arg(0));
            if (c.arg(1) != 0) s += c.mem.cstring(c.arg(1), 1 << 16);
            ObjcHleRuntimeLocal.sstr_set(c, c.arg(0), s);
            c.ret(c.arg(0));
        };
        F["__ZNSs6appendEPKcm"] = (Core c) =>
        {
            string s = ObjcHleRuntimeLocal.sstr_get(c, c.arg(0));
            byte[] b = new byte[(int)c.arg(2)];
            if (c.arg(2) != 0) c.mem.read_bytes(c.arg(1), b, (int)c.arg(2));
            ObjcHleRuntimeLocal.sstr_set(c, c.arg(0), s + Encoding.Latin1.GetString(b));
            c.ret(c.arg(0));
        };
        F["__ZNSs6appendERKSs"] = (Core c) =>
        {
            ObjcHleRuntimeLocal.sstr_set(c, c.arg(0), ObjcHleRuntimeLocal.sstr_get(c, c.arg(0)) + ObjcHleRuntimeLocal.sstr_get(c, c.arg(1)));
            c.ret(c.arg(0));
        };
        F["__ZNSspLEPKc"] = F["__ZNSs6appendEPKc"];
        F["__ZNSspLERKSs"] = F["__ZNSs6appendERKSs"];
        F["__ZNSs5clearEv"] = (Core c) => { ObjcHleRuntimeLocal.sstr_set(c, c.arg(0), ""); c.ret(0); };

        F["__ZdlPv"] = (Core c) => { c.guest_free(c.arg(0)); };
        F["__ZdaPv"] = F["__ZdlPv"];
        F["__ZdlPvm"] = F["__ZdlPv"];
        F["__ZdaPvm"] = F["__ZdlPv"];
        F["__ZSt17__throw_bad_allocv"] = (Core c) => { c.request_exit(134, "C++ exception: std::bad_alloc"); };
        F["__ZSt20__throw_length_errorPKc"] = (Core c) =>
        {
            c.request_exit(134, "C++ exception: length_error (" + c.mem.cstring(c.arg(0), 100) + ")");
        };
        F["__ZSt16__throw_invalid_argumentPKc"] = (Core c) =>
        {
            c.request_exit(134, "C++ exception: invalid_argument (" + c.mem.cstring(c.arg(0), 100) + ")");
        };
        F["__ZSt19__throw_logic_errorPKc"] = (Core c) =>
        {
            c.request_exit(134, "C++ exception: logic_error (" + c.mem.cstring(c.arg(0), 100) + ")");
        };
        F["___cxa_allocate_exception"] = (Core c) => { c.ret(c.guest_alloc(c.arg(0) != 0 ? c.arg(0) : 1)); };
        F["___cxa_free_exception"] = (Core c) => { c.guest_free(c.arg(0)); };
        F["___cxa_throw"] = (Core c) =>
        {
            c.eh_img_ok = 0; c.eh_img_miss = 0;
            uint exc = c.arg(0), type = c.arg(1);
            c.throw_type = "";
            if (type != 0) c.throw_type = c.mem.cstring(c.mem.read32(type + 4), 128);
            c.throw_from = c.symbol_near(c.cpu.r[14] & ~1u);
            // libstdc++ puts its own header in front of the thrown object and points
            // the unwind code at it. The header starts with the type we were given, so
            // that a wrong guess shows up at once.
            uint ue = exc - 24;
            if (c.mem.read32(ue) != type) ue = exc - 20;
            if (c.mem.read32(ue) != type) ue = exc - 24;
            var walked = new StringBuilder();   // one line per frame, with the reason it did not catch
            uint first_fc = ObjcHleRuntimeLocal.sjlj_get(c, c.eh_thread_key);
            for (uint fc = first_fc; fc != 0; fc = c.mem.read32(fc))
            {
                uint lsda = c.mem.read32(fc + 28);
                if (lsda == 0) continue;
                int site = (int)c.mem.read32(fc + 4);
                if (Environment.GetEnvironmentVariable("ASTRAL_EHDBG") != null) Console.Error.Write($"EH fc={fc:x8} site={site} lsda={lsda:x8}\n");
                uint pad = 0, value = 0;
                c.eh_reason = "";
                bool caught_here = ObjcHleRuntimeLocal.eh_frame_handler(c, lsda, site, type, out pad, out value);
                if (!caught_here)
                {
                    // The table is link-time data. When guest memory has lost it, read the
                    // same table from the file image before giving up on this frame.
                    c.eh_from_image = true;
                    c.eh_reason = "";
                    caught_here = ObjcHleRuntimeLocal.eh_frame_handler(c, lsda, site, type, out pad, out value);
                    c.eh_from_image = false;
                }
                if (!caught_here)
                {
                    // The header words say whether the table was even readable.
                    walked.Append($"\n[cxa]   fc={fc:x8} site={site} lsda={lsda:x8} [{c.mem.read32(lsda):x8} {c.mem.read32(lsda + 4):x8} {c.mem.read32(lsda + 8):x8}] {(c.eh_reason.Length == 0 ? "no action" : c.eh_reason)}");
                    continue;
                }
                // The frame's code switches on this number after the setjmp returns, and
                // the handler reads the exception back out of the record.
                c.mem.write32(fc + 4, pad);
                c.mem.write32(fc + 8, ue);            // data[0]: the exception header
                c.mem.write32(fc + 12, value);        // data[1]: the catch index
                if (!ObjcHleRuntimeLocal.eh_resume(c, fc))
                {
                    walked.Append($"\n[cxa]   fc={fc:x8} site={site} pad {pad} action {value}, but the resume values are unusable");
                    continue;
                }
                c.sjlj_heads[c.eh_thread_key] = fc;
                return;
            }
            // No frame of this context catches it. Write the walk into the report: on a
            // phone there is no other way to see why the search failed.
            c.log.Append($"\n[cxa] no handler for '{c.throw_type}' thrown from {c.throw_from}, context {c.eh_thread_key} (image {c.eh_img_ok} ok, {c.eh_img_miss} miss; {eh_code_tag()}):");
            c.log.Append(walked.Length == 0 ? " chain is empty" : walked.ToString());
            string what = "C++ exception thrown";
            if (type != 0)
            {
                string n = c.mem.cstring(c.mem.read32(type + 4), 128);
                if (n.Length != 0) what += " (" + n + ")";
            }
            c.request_exit(134, what);
        };
        F["___cxa_begin_catch"] = (Core c) =>
        {
            if (Environment.GetEnvironmentVariable("ASTRAL_EHDBG") != null) Console.Error.Write($"CATCH begin exc={c.arg(0):x8} from {c.symbol_near(c.cpu.r[14] & ~1u)}\n");
            c.ret(c.arg(0));
        };
        F["___cxa_end_catch"] = (Core c) =>
        {
            if (Environment.GetEnvironmentVariable("ASTRAL_EHDBG") != null) Console.Error.Write($"CATCH end from {c.symbol_near(c.cpu.r[14] & ~1u)}\n");
            c.ret(0);
        };
        F["___cxa_rethrow"] = (Core c) => { c.request_exit(134, "C++ exception rethrown"); };
        F["___cxa_call_unexpected"] = (Core c) => { c.request_exit(134, "unexpected exception handler reached"); };
        // An old game calls std::terminate when a C++ exception escapes a handler.
        // Say which exception and where, instead of walking on into a null write.
        HleFn terminate = (Core c) =>
        {
            string what = "std::terminate called from " + c.symbol_near(c.cpu.r[14] & ~1u);
            if (c.throw_type.Length != 0) what += ", last exception " + c.throw_type + " thrown from " + c.throw_from;
            c.request_exit(134, what);
        };
        F["__ZSt9terminatev"] = terminate;
        F["_ZSt9terminatev"] = terminate;
        F["__ZSt10unexpectedv"] = (Core c) => { c.request_exit(134, "std::unexpected called from " + c.symbol_near(c.cpu.r[14] & ~1u)); };
        F["___cxa_call_terminate"] = terminate;
        F["___gxx_personality_sj0"] = (Core c) => { c.ret(0); };
        F["_Unwind_SjLj_Register"] = (Core c) =>
        {
            uint head = ObjcHleRuntimeLocal.sjlj_get(c, c.eh_thread_key);
            c.mem.write32(c.arg(0), head);
            c.sjlj_heads[c.eh_thread_key] = c.arg(0);
            c.ret(0);
        };
        F["_Unwind_SjLj_Unregister"] = (Core c) =>
        {
            uint head = ObjcHleRuntimeLocal.sjlj_get(c, c.eh_thread_key);
            if (c.arg(0) == head) c.sjlj_heads[c.eh_thread_key] = c.mem.read32(c.arg(0));
            c.ret(0);
        };
        F["_Unwind_SjLj_Raise_Exception"] = (Core c) => { c.request_exit(134, "unhandled SjLj exception"); };
        F["_Unwind_SjLj_Resume"] = (Core c) =>
        {
            if (Environment.GetEnvironmentVariable("ASTRAL_EHDBG") != null)
            {
                uint ue = c.arg(0), type = ue != 0 ? c.mem.read32(ue - 24) : 0;
                string n = type != 0 ? c.mem.cstring(c.mem.read32(type + 4), 128) : "";
                Console.Error.Write($"RESUME ue={ue:x8} type={type:x8} {n} from {c.symbol_near(c.cpu.r[14] & ~1u)}\n");
            }
            c.request_exit(134, "unhandled SjLj exception (resume)");
        };
        // The name says what it does: d i means a 64-bit integer, sf a single
        // float. The game divides a microsecond count with it, so a wrong reading
        // here makes its clock stand still and its splash never end.
        F["___floatdisf"] = (Core c) =>
        {
            long v = (long)(((ulong)c.cpu.r[1] << 32) | c.cpu.r[0]);
            c.ret(c.float_to_bits((float)v));
        };
        F["___aeabi_l2f"] = F["___floatdisf"];
        F["___floatundisf"] = (Core c) =>
        {
            ulong v = ((ulong)c.cpu.r[1] << 32) | c.cpu.r[0];
            c.ret(c.float_to_bits((float)v));
        };
        F["___aeabi_ul2f"] = F["___floatundisf"];
        F["___floatdidf"] = (Core c) =>   // 64-bit integer in r0:r1 -> double in r0:r1
        {
            long v = (long)(((ulong)c.cpu.r[1] << 32) | c.cpu.r[0]);
            double d = (double)v;
            c.ret64((ulong)BitConverter.DoubleToUInt64Bits(d));
        };
        F["___floatundidf"] = (Core c) =>
        {
            ulong v = ((ulong)c.cpu.r[1] << 32) | c.cpu.r[0];
            double d = (double)v;
            c.ret64((ulong)BitConverter.DoubleToUInt64Bits(d));
        };
        F["___fixdfdi"] = (Core c) =>   // double in r0:r1 -> 64-bit integer in r0:r1
        {
            ulong bits = ((ulong)c.cpu.r[1] << 32) | c.cpu.r[0];
            double d = BitConverter.UInt64BitsToDouble(bits);
            c.ret64((ulong)(long)d);
        };
        F["___fixunsdfdi"] = (Core c) =>
        {
            ulong bits = ((ulong)c.cpu.r[1] << 32) | c.cpu.r[0];
            double d = BitConverter.UInt64BitsToDouble(bits);
            c.ret64(d > 0 ? (ulong)d : 0);
        };
        F["_localtime"] = (Core c) =>
        {
            long t = (long)(int)c.arg(0);
            DateTime dt;
            try { dt = DateTimeOffset.FromUnixTimeSeconds(t).UtcDateTime; }
            catch { dt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc); }
            // The buffer belongs to the Core, not to a function static that a second
            // run in the same process would find from the first run's heap.
            if (c.localtime_block == 0) c.localtime_block = c.guest_alloc(48);
            uint block = c.localtime_block;
            int[] f = { dt.Second, dt.Minute, dt.Hour, dt.Day, dt.Month - 1, dt.Year - 1900, (int)dt.DayOfWeek, dt.DayOfYear - 1, 0 };
            for (int i = 0; i < 9; i++) c.mem.write32(block + (uint)i * 4, (uint)f[i]);
            c.mem.write32(block + 36, 0);           // tm_gmtoff
            c.mem.write32(block + 40, 0);           // tm_zone
            c.ret(block);
        };
        F["_CFUUIDCreate"] = (Core c) => { c.ret(0xCF01); };
        F["_CFUUIDCreateString"] = (Core c) => { c.ret(c.nsstring("00000000-0000-0000-0000-000000000000")); };
        F["_CFBitVectorCreate"] = (Core c) => { c.ret(0xCF02); };
        F["_CFBitVectorCreateMutableCopy"] = (Core c) => { c.ret(0xCF03); };
        F["_CFBitVectorSetCount"] = (Core c) => { c.ret(0); };
        F["_CFBitVectorSetBitAtIndex"] = (Core c) => { c.ret(0); };
        F["_CFRelease"] = (Core c) => { c.ret(0); };
        // NSLock always lets the game in: there is no other thread to fight with.
        F["NSLock|self"] = (Core c) => { c.ret(c.cpu.r[0]); };
        F["NSLock|tryLock"] = (Core c) => { c.ret(1); };
        F["NSLock|lock"] = (Core c) => { c.ret(0); };
        F["NSLock|unlock"] = (Core c) => { c.ret(0); };
        F["NSRecursiveLock|self"] = F["NSLock|self"];
        F["NSRecursiveLock|tryLock"] = F["NSLock|tryLock"];
        F["NSRecursiveLock|lock"] = F["NSLock|lock"];
        F["NSRecursiveLock|unlock"] = F["NSLock|unlock"];
        // Saving a keyed archive is not needed for play: report success and drop it.
        F["NSKeyedArchiver|archiveRootObject:toFile:"] = (Core c) => { c.ret(1); };
        // ARM integer division helpers (__aeabi style, Apple names)
        F["___divsi3"] = (Core c) =>
        {
            int a = (int)c.arg(0), b = (int)c.arg(1);
            c.ret((uint)(b != 0 ? (b == -1 ? unchecked(-a) : a / b) : 0));
        };
        F["___udivsi3"] = (Core c) =>
        {
            uint a = c.arg(0), b = c.arg(1);
            c.ret(b != 0 ? a / b : 0);
        };
        // 64-bit divides. The argument is split across r0:r1 and r2:r3.
        F["___divdi3"] = (Core c) =>
        {
            long a = (long)(((ulong)c.arg(1) << 32) | c.arg(0));
            long b = (long)(((ulong)c.arg(3) << 32) | c.arg(2));
            long v = b != 0 ? (b == -1 ? unchecked(-a) : a / b) : 0;
            c.ret64((ulong)v);
        };
        F["___udivdi3"] = (Core c) =>
        {
            ulong a = ((ulong)c.arg(1) << 32) | c.arg(0);
            ulong b = ((ulong)c.arg(3) << 32) | c.arg(2);
            c.ret64(b != 0 ? a / b : 0);
        };
        F["___moddi3"] = (Core c) =>
        {
            long a = (long)(((ulong)c.arg(1) << 32) | c.arg(0));
            long b = (long)(((ulong)c.arg(3) << 32) | c.arg(2));
            long v = b != 0 ? (b == -1 ? 0 : a % b) : 0;
            c.ret64((ulong)v);
        };
        F["___umoddi3"] = (Core c) =>
        {
            ulong a = ((ulong)c.arg(1) << 32) | c.arg(0);
            ulong b = ((ulong)c.arg(3) << 32) | c.arg(2);
            c.ret64(b != 0 ? a % b : 0);
        };
        F["___modsi3"] = (Core c) =>
        {
            int a = (int)c.arg(0), b = (int)c.arg(1);
            c.ret((uint)(b != 0 ? (b == -1 ? 0 : a % b) : 0));
        };
        F["___umodsi3"] = (Core c) =>
        {
            uint a = c.arg(0), b = c.arg(1);
            c.ret(b != 0 ? a % b : 0);
        };
        F["__Unwind_SjLj_Register"] = F["_Unwind_SjLj_Register"];
        F["__Unwind_SjLj_Unregister"] = F["_Unwind_SjLj_Unregister"];
        F["__Unwind_SjLj_Raise_Exception"] = F["_Unwind_SjLj_Raise_Exception"];
        F["__Unwind_SjLj_Resume"] = F["_Unwind_SjLj_Resume"];

        // ---- NSSearchPathForDirectoriesInDomains + minimal NSArray
        F["_NSSearchPathForDirectoriesInDomains"] = (Core c) =>
        {
            uint dir = c.arg(0);
            string basePath;
            if (dir == 5) basePath = "/var/mobile/Applications/AstralHLE/Documents";       // NSDocumentDirectory
            else if (dir == 13) basePath = "/var/mobile/Applications/AstralHLE/Library/Caches";  // NSCachesDirectory
            else if (dir == 8) basePath = "/var/mobile/Applications/AstralHLE/Library";    // NSLibraryDirectory
            else basePath = "/var/mobile/Applications/AstralHLE";
            c.ret(c.nsarray(new uint[] { c.nsstring(basePath) }));
        };
        // NSArray and NSMutableArray live in objc_hle_data.cpp. Do not register them
        // here: this file installs last and would replace them.

        // ---- stdio on top of the host filesystem
        F["_fopen"] = (Core c) =>
        {
            string gp = c.mem.cstring(c.arg(0), 1024);
            string m = c.mem.cstring(c.arg(1), 16);
            bool write = m.IndexOf('w') >= 0 || m.IndexOf('a') >= 0 || m.IndexOf('+') >= 0;
            string p = c.host_path(gp, write);
            ObjcHleRuntimeLocal.HostFile f = ObjcHleRuntimeLocal.fopen(p, m);
            c.log.Append("\n[dbg] fopen('" + gp + "' -> host '" + p + "', mode " + m + (f != null ? ") OK" : ") FAILED"));
            if (f == null) { c.ret(0); return; }
            uint h = c.objc_new_object("FILE", 8);
            ObjcHleRuntimeLocal.g_files[h] = f;
            c.ret(h);
        };
        F["_fread"] = (Core c) =>
        {
            ObjcHleRuntimeLocal.g_files.TryGetValue(c.arg(3), out var f);
            if (f == null) { if (Environment.GetEnvironmentVariable("ASTRAL_IODBG") != null) Console.Error.Write($"IO fread on a closed handle {c.arg(3):x8}\n"); c.ret(0); return; }
            uint sz = c.arg(1), n = c.arg(2);
            byte[] t = new byte[(int)((ulong)sz * n)];
            int got = ObjcHleRuntimeLocal.fread(f, t, sz != 0 ? (int)sz : 1, sz != 0 ? (int)n : 0);
            if (Environment.GetEnvironmentVariable("ASTRAL_IODBG") != null) Console.Error.Write($"IO fread h={c.arg(3):x8} sz={sz} n={n} got={got}\n");
            // fread counts items, and one item holds SZ bytes.
            if (got != 0) c.mem.write_bytes(c.arg(0), t, got * (sz != 0 ? (int)sz : 1));
            c.ret((uint)got);
        };
        // Lua reads a script a line at a time, so these are needed to load one.
        F["_fgets"] = (Core c) =>
        {
            ObjcHleRuntimeLocal.g_files.TryGetValue(c.arg(2), out var f);
            if (f == null || c.arg(0) == 0 || c.arg(1) == 0) { c.ret(0); return; }
            var line = new List<byte>();
            uint lim = c.arg(1);
            while ((uint)line.Count + 1 < lim)
            {
                int b = f.getc();
                if (b < 0) break;
                line.Add((byte)b);
                if (b == '\n') break;
            }
            if (line.Count == 0) { if (Environment.GetEnvironmentVariable("ASTRAL_IODBG") != null) Console.Error.Write($"IO fgets h={c.arg(2):x8} end\n"); c.ret(0); return; }
            if (Environment.GetEnvironmentVariable("ASTRAL_IODBG") != null) Console.Error.Write($"IO fgets h={c.arg(2):x8} n={c.arg(1)} line={line.Count}\n");
            line.Add(0);
            byte[] buf = line.ToArray();
            c.mem.write_bytes(c.arg(0), buf, buf.Length);
            c.ret(c.arg(0));
        };
        F["_getc"] = (Core c) =>
        {
            ObjcHleRuntimeLocal.g_files.TryGetValue(c.arg(0), out var f);
            if (f == null) { c.ret(0xFFFFFFFFu); return; }
            int b = f.getc();
            c.ret(b < 0 ? 0xFFFFFFFFu : (uint)b);
        };
        F["_fgetc"] = F["_getc"];
        F["_ungetc"] = (Core c) =>
        {
            ObjcHleRuntimeLocal.g_files.TryGetValue(c.arg(1), out var f);
            if (f == null) { c.ret(0xFFFFFFFFu); return; }
            int r = f.ungetc((int)c.arg(0));
            c.ret(r < 0 ? 0xFFFFFFFFu : (uint)r);
        };
        F["_fwrite"] = (Core c) =>
        {
            ObjcHleRuntimeLocal.g_files.TryGetValue(c.arg(3), out var f);
            if (f == null) { c.ret(0); return; }
            uint sz = c.arg(1), n = c.arg(2);
            byte[] t = new byte[(int)((ulong)sz * n)];
            c.mem.read_bytes(c.arg(0), t, t.Length);
            c.ret((uint)ObjcHleRuntimeLocal.fwrite(f, t, sz != 0 ? (int)sz : 1, sz != 0 ? (int)n : 0));
        };
        F["_fclose"] = (Core c) =>
        {
            if (ObjcHleRuntimeLocal.g_files.TryGetValue(c.arg(0), out var f))
            {
                f.Dispose();
                ObjcHleRuntimeLocal.g_files.Remove(c.arg(0));
            }
            c.ret(0);
        };
        F["_fseek"] = (Core c) =>
        {
            ObjcHleRuntimeLocal.g_files.TryGetValue(c.arg(0), out var f);
            c.ret(f != null ? (uint)f.seek((int)c.arg(1), (int)c.arg(2)) : 0xFFFFFFFFu);
        };
        F["_ftell"] = (Core c) =>
        {
            ObjcHleRuntimeLocal.g_files.TryGetValue(c.arg(0), out var f);
            c.ret(f != null ? unchecked((uint)f.ftell()) : 0xFFFFFFFFu);
        };
        F["_feof"] = (Core c) =>
        {
            ObjcHleRuntimeLocal.g_files.TryGetValue(c.arg(0), out var f);
            c.ret(f != null ? (uint)(f.eof ? 1 : 0) : 1u);
        };
        F["_fflush"] = (Core c) => { c.ret(0); };
        F["_ferror"] = (Core c) =>
        {
            ObjcHleRuntimeLocal.g_files.TryGetValue(c.arg(0), out var f);
            c.ret(f == null ? 0u : (uint)(f.err ? 1 : 0));
        };
        F["_clearerr"] = (Core c) =>
        {
            if (ObjcHleRuntimeLocal.g_files.TryGetValue(c.arg(0), out var f)) { f.err = false; f.eof = false; }
            c.ret(0);
        };
        F["_access"] = (Core c) =>
        {
            string hp = c.host_path(c.mem.cstring(c.arg(0), 1024));
            c.ret(hp.Length == 0 ? 0xFFFFFFFFu : (uint)ObjcHleRuntimeLocal.access(hp, (int)c.arg(1)));
        };
        // The guest runs inside its own .app folder, so a relative path is always
        // taken from the bundle. Keep chdir a no-op that succeeds for those paths.
        F["_chdir"] = (Core c) =>
        {
            string hp = c.host_path(c.mem.cstring(c.arg(0), 1024));
            c.ret(hp.Length == 0 ? 0xFFFFFFFFu : 0u);
        };
        F["_getcwd"] = (Core c) =>
        {
            string p = "/var/mobile/Applications/AstralHLE/" + c.app_name + ".app";
            uint n = c.arg(1);
            if (c.arg(0) != 0 && n > (uint)p.Length)
            {
                byte[] pb = new byte[p.Length + 1];
                Encoding.Latin1.GetBytes(p, 0, p.Length, pb, 0);
                c.mem.write_bytes(c.arg(0), pb, pb.Length);
            }
            c.ret(c.arg(0));
        };
        F["_mkdir"] = (Core c) =>
        {
            string hp = c.host_path(c.mem.cstring(c.arg(0), 1024));
            c.ret(hp.Length == 0 ? 0xFFFFFFFFu : (uint)ObjcHleRuntimeLocal.mkdir(hp));
        };
        F["_memset_pattern16"] = (Core c) =>
        {
            uint dst = c.arg(0), pat = c.arg(1), len = c.arg(2);
            if (len == 0) { c.ret(0); return; }
            byte[] p = new byte[16];
            if (pat != 0) c.mem.read_bytes(pat, p, 16);
            byte[] t = new byte[(int)len];
            for (uint i = 0; i < len; i++) t[i] = p[i & 15];
            c.mem.write_bytes(dst, t, (int)len);
            c.ret(0);
        };
        F["_remove"] = (Core c) =>
        {
            string p = c.host_path(c.mem.cstring(c.arg(0), 1024));
            c.ret((uint)ObjcHleRuntimeLocal.remove(p));
        };

        // ---- NSException / assertions / logging
        F["_NSLog"] = (Core c) =>
        {
            uint fmt = c.arg(0);
            string f = c.nsstring_read(fmt);
            if (f.Length != 0) c.@out(c.format_c(c.mem.read32(fmt + 4), 2, 0, false) + "\n");
            c.ret(0);
        };
        F["_NSException"] = (Core c) =>
        {
            string name = c.nsstring_read(c.arg(0)), reason = c.nsstring_read(c.arg(1));
            c.request_exit(134, "NSException '" + name + "': " + reason);
        };
        F["_NSInternalInconsistencyException"] = (Core c) =>
        {
            string name = c.nsstring_read(c.arg(0)), reason = c.nsstring_read(c.arg(1));
            c.request_exit(134, "NSInternalInconsistencyException '" + name + "': " + reason);
        };
        F["_NSRangeException"] = F["_NSInternalInconsistencyException"];
        F["_NSInvalidArgumentException"] = F["_NSInternalInconsistencyException"];
        F["_NSAssertionHandler"] = F["_NSInternalInconsistencyException"];
        F["_objc_exception_throw"] = (Core c) => { c.request_exit(134, "Objective-C exception thrown"); };

        // ---- CommonCrypto. Angry Birds decrypts its Lua scripts with CCCrypt.
        F["_CC_SHA1"] = (Core c) =>
        {
            uint src = c.arg(0), len = c.arg(1), outPtr = c.arg(2);
            byte[] t = new byte[(int)len];
            if (len != 0) c.mem.read_bytes(src, t, (int)len);
            byte[] md = new byte[20];
            Crypto.sha1(t, (int)len, md);
            if (outPtr != 0) c.mem.write_bytes(outPtr, md, 20);
            c.ret(outPtr);
        };
        F["_CCCrypt"] = (Core c) =>
        {
            uint op = c.arg(0), alg = c.arg(1), opt = c.arg(2), key = c.arg(3);
            uint keylen = c.arg(4), iv = c.arg(5), inPtr = c.arg(6), inlen = c.arg(7);
            uint outPtr = c.arg(8), outavail = c.arg(9), moved = c.arg(10);
            if (Environment.GetEnvironmentVariable("ASTRAL_IODBG") != null)
                Console.Error.Write($"IO CCCrypt op={op} alg={alg} opt={opt} keylen={keylen} inlen={inlen} outavail={outavail}\n");
            byte[] k = new byte[(int)keylen], v = new byte[iv != 0 ? 16 : 0], d = new byte[(int)inlen];
            if (keylen != 0) c.mem.read_bytes(key, k, (int)keylen);
            if (iv != 0) c.mem.read_bytes(iv, v, 16);
            if (inlen != 0) c.mem.read_bytes(inPtr, d, (int)inlen);
            byte[] o = new byte[(int)outavail];
            int used = 0;
            int rc;
            if (alg == 0)
            {
                rc = Crypto.aes_crypt(op == 1, (opt & 2) != 0, (opt & 1) != 0, k, (int)keylen, iv != 0 ? v : null,
                                      d, (int)inlen, o, (int)outavail, out used);
            }
            else
            {
                rc = -4300;   // kCCUnimplemented: this game only asks for AES.
            }
            if (rc == 0)
            {
                if (used != 0) c.mem.write_bytes(outPtr, o, used);
                if (moved != 0) c.mem.write32(moved, (uint)used);
            }
            string dump = Environment.GetEnvironmentVariable("ASTRAL_CCDUMP");
            if (dump != null)
            {
                int n = ObjcHleRuntimeLocal.ccdump_next();
                string path = dump + "/cc" + n.ToString("00", CultureInfo.InvariantCulture) + ".bin";
                try
                {
                    using (var f = File.Create(path))
                    {
                        if (rc == 0 && used != 0) f.Write(o, 0, used);
                    }
                }
                catch { }
            }
            c.ret((uint)rc);
        };
    }

    // File-local helpers of objc_hle_runtime.cpp (also the SjLj exception walker).
    private static class ObjcHleRuntimeLocal
    {
        public const int kCowHeader = 12;
        public static Dictionary<int, uint> g_keymgr = new Dictionary<int, uint>();
        public static Dictionary<uint, HostFile> g_files = new Dictionary<uint, HostFile>();
        private static int ccdump_n = 0;
        public static int ccdump_next() { return ccdump_n++; }

        // ---- the SjLj exception walker (static helpers of objc_hle_runtime.cpp)
        // The exception table and the type table are link-time data and never change
        // at run time, so the file image is the copy to trust; memory is the fallback.
        public static byte eh_r8(Core c, uint a)
        {
            byte[] b = new byte[1];
            if (c.image_read(a, 1, b)) return b[0];
            return c.mem.read8(a);
        }
        public static ushort eh_r16(Core c, uint a)
        {
            byte[] b = new byte[2];
            if (c.image_read(a, 2, b)) return (ushort)(b[0] | (b[1] << 8));
            return c.mem.read16(a);
        }
        public static uint eh_r32(Core c, uint a)
        {
            byte[] b = new byte[4];
            if (c.image_read(a, 4, b)) return (uint)(b[0] | (b[1] << 8) | (b[2] << 16) | (b[3] << 24));
            return c.mem.read32(a);
        }
        // True when the file image itself holds only zeros for these bytes: a table
        // that did not arrive, rather than one that says "no handler".
        public static bool eh_image_zero(Core c, uint a, uint n)
        {
            byte[] b = new byte[1];
            for (uint i = 0; i < n; i++)
            {
                if (!c.image_read(a + i, 1, b)) return false;
                if (b[0] != 0) return false;
            }
            return true;
        }
        public static uint eh_uleb(Core c, ref uint p)
        {
            uint r = 0; int sh = 0;
            for (;;)
            {
                byte b = eh_r8(c, p++);
                r |= (uint)(b & 0x7f) << sh;
                if ((b & 0x80) == 0) return r;
                sh += 7;
            }
        }
        public static int eh_sleb(Core c, ref uint p)
        {
            int r = 0; int sh = 0; byte b = 0;
            do { b = eh_r8(c, p++); r |= (int)(b & 0x7f) << sh; sh += 7; } while ((b & 0x80) != 0);
            // The last group carries the sign: a filter of -1 must read as -1, not 127.
            if (sh < 32 && (b & 0x40) != 0) r |= -(1 << sh);
            return r;
        }
        // One DW_EH_PE encoded value; FIELD is the address it is stored at.
        public static uint eh_value(Core c, byte enc, ref uint p, uint field)
        {
            uint v = 0;
            switch (enc & 0x0f)
            {
                case 0x00: v = eh_r32(c, p); p += 4; break;
                case 0x01: v = eh_uleb(c, ref p); break;
                case 0x02: v = eh_r16(c, p); p += 2; break;
                case 0x03: v = eh_r32(c, p); p += 4; break;
                case 0x09: v = (uint)eh_sleb(c, ref p); break;
                case 0x0a: v = (uint)(int)(short)eh_r16(c, p); p += 2; break;
                case 0x0b: v = eh_r32(c, p); p += 4; break;
                default: return 0;
            }
            if ((enc & 0x70) == 0x10) v += field;      // pcrel
            if ((enc & 0x80) != 0) v = v != 0 ? eh_r32(c, v) : 0;  // indirect
            return v;
        }
        // The class name of a typeinfo object: through guest memory, or through the
        // file image when memory has lost the read-only data.
        public static string eh_type_name(Core c, uint ti)
        {
            if (ti == 0) return "";
            uint p = eh_r32(c, ti + 4);
            string s = c.mem.cstring(p, 200);
            if (s.Length != 0 || !c.eh_from_image) return s;
            var sb = new StringBuilder();
            byte[] b = new byte[1];
            for (uint i = 0; i < 200; i++)
            {
                if (!c.image_read(p + i, 1, b) || b[0] == 0) break;
                sb.Append((char)b[0]);
            }
            return sb.ToString();
        }
        // One frame of the setjmp exception chain, read the way libstdc++ reads it.
        // SITE is the call-site number the frame stored before its last call. Returns
        // true when this frame catches TYPE; PAD is then the number the frame's own
        // switch jumps on and VALUE the catch index the handler reads back.
        public static bool eh_frame_handler(Core c, uint lsda, int site, uint type, out uint pad, out uint value)
        {
            pad = 0; value = 0;
            c.eh_reason = "";
            if (site <= 0) { c.eh_reason = "no call site"; return false; }   // -1 means no action, 0 means terminate
            uint p = lsda;
            byte lp_enc = eh_r8(c, p++);
            if (lp_enc != 0xff) eh_value(c, lp_enc, ref p, lsda);
            byte tt_enc = eh_r8(c, p++);
            uint tt_slot = 0;
            if (tt_enc != 0xff) { uint off = eh_uleb(c, ref p); tt_slot = p + off; }
            eh_r8(c, p++);                            // call-site encoding
            // Read the table length first: in one expression the compiler may use the
            // old p, and the action table then starts one byte off (as on the phone).
            uint cs_len = eh_uleb(c, ref p);
            uint action_table = p + cs_len;
            uint cs_lp = 0, cs_action = 0;
            for (int i = 0; i < site; i++)
            {
                if (p >= action_table) { c.eh_reason = "call-site table ran out"; return false; }
                cs_lp = eh_uleb(c, ref p);
                cs_action = eh_uleb(c, ref p);
            }
            if (Environment.GetEnvironmentVariable("ASTRAL_EHDBG") != null)
                Console.Error.Write($"  LSDA {lsda:x8} site {site} pad {cs_lp} action {cs_action}\n");
            // The landing pad number stored here is one less than the pad itself, so zero
            // is a real pad. A site without an action only runs cleanups, and this core
            // does not run those.
            if (cs_action == 0) { c.eh_reason = "pad " + cs_lp + " runs cleanups only"; return false; }
            uint ap = action_table + cs_action - 1;
            for (int guard = 0; guard < 32; guard++)
            {
                int filter = eh_sleb(c, ref ap);
                int disp = eh_sleb(c, ref ap);          // distance to the next action
                if (filter <= 0 && disp == 0 && eh_image_zero(c, ap, 8) && cs_lp != 0)
                {
                    // The action table is missing (a read-only page that did not arrive, as
                    // one phone run showed). The call site still has a landing pad, and the
                    // build gives every such site its catch-all, so resume there instead of
                    // ending the program.
                    c.eh_reason = "action table is zero; using the landing pad";
                    pad = cs_lp;
                    value = 1;
                    return true;
                }
                if (filter > 0)                       // a positive number is a catch
                {
                    uint ti = 0;
                    if (tt_enc != 0xff)               // the type table grows downwards
                    {
                        uint q = tt_slot - (uint)filter * 4;   // an offset from its own slot
                        ti = eh_value(c, tt_enc, ref q, q);
                    }
                    bool match = ti == 0;             // no type entry: catch (...)
                    string caught = "";
                    if (!match && type != 0)
                    {
                        // The same class in another file has a different typeinfo pointer but
                        // the same name, so compare the names.
                        caught = eh_type_name(c, ti);
                        string b = c.mem.cstring(c.mem.read32(type + 4), 200);
                        match = caught.Length != 0 && caught == b;
                        if (Environment.GetEnvironmentVariable("ASTRAL_EHDBG") != null)
                            Console.Error.Write($"    catch {caught} vs {b} -> {(match ? 1 : 0)}\n");
                    }
                    if (match) { pad = cs_lp; value = (uint)filter; return true; }
                    c.eh_reason = $"catch {(uint)filter} is type {(caught.Length == 0 ? "?" : caught)} (ti={ti:x8}), not the thrown type";
                }
                if (disp == 0)
                {
                    if (c.eh_reason.Length == 0) c.eh_reason = "action chain has no catch";
                    return false;
                }
                ap = (uint)((int)ap + disp);
            }
            if (c.eh_reason.Length == 0) c.eh_reason = "no catch action";
            return false;
        }
        // Returns to the frame that owns FC, the way longjmp (fc->jbuf, 1) does.
        // The compiler writes the buffer itself, right before it registers the
        // context: {frame pointer, receiver address, stack pointer}.
        public static bool eh_resume(Core c, uint fc)
        {
            uint jb = fc + 32;
            uint fp = c.mem.read32(jb);
            uint recv = c.mem.read32(jb + 4);
            uint sp = c.mem.read32(jb + 8);
            if (recv < 0x2c78 || recv > 0x160000 || sp < 0x1000 || sp >= 0xfffff000u) return false;
            c.cpu.r[13] = sp;
            c.cpu.r[7] = fp;
            c.cpu.r[11] = fp;
            c.cpu.r[0] = 1;                        // __builtin_longjmp value
            c.cpu.r[14] = recv;                    // the frame's landing pad code
            if (Environment.GetEnvironmentVariable("ASTRAL_EHDBG") != null)
                Console.Error.Write($"RES fc={fc:x8} fp={fp:x8} recv={recv:x8} sp={sp:x8}\n");
            return true;
        }
        // The setjmp chain head of one execution context (a missing entry is 0).
        public static uint sjlj_get(Core c, uint key)
        {
            return c.sjlj_heads.TryGetValue(key, out uint v) ? v : 0;
        }

        // ---- libstdc++ std::string in guest memory (the copy-on-write ABI of GCC 4)
        // The object is one pointer to the characters. In front of them sits a header:
        // length at -12, capacity at -8, reference count at -4, data at +0.
        public static string sstr_get(Core c, uint obj)
        {
            uint p = c.mem.read32(obj);
            if (p == 0) return "";
            uint n = c.mem.read32(p - kCowHeader);
            if (n == 0 || n > (1u << 20)) return "";
            byte[] b = new byte[(int)n];
            c.mem.read_bytes(p, b, (int)n);
            return Encoding.Latin1.GetString(b);
        }
        public static uint sstr_new(Core c, string s)
        {
            uint n = (uint)s.Length;
            uint rep = c.guest_alloc(n + kCowHeader + 1);
            c.mem.write32(rep, n);            // length
            c.mem.write32(rep + 4, n);        // capacity
            c.mem.write32(rep + 8, 1);        // one owner
            byte[] b = new byte[(int)n + 1];
            Encoding.Latin1.GetBytes(s, 0, s.Length, b, 0);
            c.mem.write_bytes(rep + kCowHeader, b, (int)n + 1);
            return rep + kCowHeader;          // the object holds this address
        }
        // The empty string of libstdc++ has a header that is never freed.
        public static uint sstr_empty(Core c)
        {
            if (c.sstr_empty_hdr != 0 && c.mem.mapped(c.sstr_empty_hdr)) return c.sstr_empty_hdr + kCowHeader;
            c.sstr_empty_hdr = sstr_new(c, "") - kCowHeader;
            c.mem.write32(c.sstr_empty_hdr + 8, 0xFFFFFFFFu);   // never freed
            return c.sstr_empty_hdr + kCowHeader;
        }
        public static void sstr_free(Core c, uint obj)
        {
            uint p = c.mem.read32(obj);
            if (p == 0) return;
            int rc = (int)c.mem.read32(p - 4);
            if (rc < 0) return;                       // the static empty string
            if (rc <= 1) c.guest_free(p - kCowHeader);
            else c.mem.write32(p - 4, (uint)(rc - 1));
        }
        public static void sstr_set(Core c, uint obj, string s)
        {
            sstr_free(c, obj);
            c.mem.write32(obj, sstr_new(c, s));
        }
        public static void sstr_destroy(Core c, uint obj)
        {
            sstr_free(c, obj);
            c.mem.write32(obj, sstr_empty(c));
        }

        // ---- host files behind the stdio entry points
        public sealed class HostFile : IDisposable
        {
            public FileStream fs;
            private readonly List<int> ungot = new List<int>();
            public bool eof = false, err = false;
            public HostFile(FileStream f) { fs = f; }
            public int getc()
            {
                if (ungot.Count > 0) { int v = ungot[ungot.Count - 1]; ungot.RemoveAt(ungot.Count - 1); return v; }
                int b;
                try { b = fs.ReadByte(); }
                catch { err = true; b = -1; }
                if (b < 0) { eof = true; return -1; }
                return b;
            }
            public int ungetc(int ch)
            {
                if (ch < 0) return -1;
                ungot.Add(ch & 0xff);
                eof = false;
                return ch & 0xff;
            }
            public long ftell()
            {
                return fs.Position - ungot.Count;
            }
            public int seek(int off, int whence)
            {
                try
                {
                    ungot.Clear();
                    long target = off;
                    if (whence == 1) target += fs.Position;
                    else if (whence == 2) target += fs.Length;
                    if (target < 0) return -1;
                    fs.Seek(target, SeekOrigin.Begin);
                    eof = false;
                    return 0;
                }
                catch { err = true; return -1; }
            }
            public void Dispose() { try { fs.Dispose(); } catch { } }
        }

        public static HostFile fopen(string path, string mode)
        {
            try
            {
                bool plus = mode.IndexOf('+') >= 0;
                FileMode fm; FileAccess fa;
                if (mode.IndexOf('r') >= 0) { fm = FileMode.Open; fa = plus ? FileAccess.ReadWrite : FileAccess.Read; }
                else if (mode.IndexOf('w') >= 0) { fm = FileMode.Create; fa = plus ? FileAccess.ReadWrite : FileAccess.Write; }
                else if (mode.IndexOf('a') >= 0) { fm = FileMode.OpenOrCreate; fa = plus ? FileAccess.ReadWrite : FileAccess.Write; }
                else return null;
                var fs = new FileStream(path, fm, fa, FileShare.ReadWrite);
                if (mode.IndexOf('a') >= 0) fs.Seek(0, SeekOrigin.End);
                return new HostFile(fs);
            }
            catch { return null; }
        }
        // fread counts items: each item holds SIZE bytes.
        public static int fread(HostFile f, byte[] buf, int size, int n)
        {
            if (n <= 0 || size <= 0) return 0;
            int total = 0, want = size * n;
            while (total < want)
            {
                int b = f.getc();
                if (b < 0) break;
                buf[total++] = (byte)b;
            }
            return total / size;
        }
        public static int fwrite(HostFile f, byte[] data, int size, int n)
        {
            if (n <= 0 || size <= 0) return 0;
            try
            {
                f.fs.Write(data, 0, size * n);
                f.fs.Flush();
                return n;
            }
            catch { f.err = true; return 0; }
        }
        // POSIX access(): only the existence test (F_OK) matters to the games; an
        // existing path is treated as readable and writable.
        public static int access(string p, int mode)
        {
            return (File.Exists(p) || Directory.Exists(p)) ? 0 : -1;
        }
        public static int mkdir(string p)
        {
            try
            {
                if (Directory.Exists(p) || File.Exists(p)) return -1;
                Directory.CreateDirectory(p);
                return 0;
            }
            catch { return -1; }
        }
        public static int remove(string p)
        {
            try
            {
                if (Directory.Exists(p)) { Directory.Delete(p, false); return 0; }
                if (File.Exists(p)) { File.Delete(p); return 0; }
                return -1;
            }
            catch { return -1; }
        }
    }
}
