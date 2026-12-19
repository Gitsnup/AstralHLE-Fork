// AstralHLE core (C#): ARMv6 (ARM + Thumb-1) interpreter + VFPv2.
// Port of app/src/main/cpp/cpu.h and cpu.cpp.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace AstralHLE;

public static class Const
{
    public const uint TRAP_BASE = 0xE0000000u;     // calls into HLE functions land here
    public const uint TRAP_END = 0xE0100000u;
    public const uint RET_SENTINEL = 0xE00FFFF0u;  // "return to host"
}

public enum Stop { Running, Limit, Trap, Undefined, Fault, Swi, Returned }

public sealed unsafe class Cpu
{
    public uint[] r = new uint[16];
    public bool N = false, Z = false, C = false, V = false, thumb = false;
    public uint tls = 0;
    public uint[] s = new uint[64];     // VFP single registers (doubles overlay pairs)
    public uint fpscr = 0;
    public ulong icount = 0;
    public Memory mem = null;
    public uint last_insn = 0;
    public uint trap_index = 0;
    public uint swi_num = 0;
    public uint[] ring = new uint[256];   // the last 256 branch targets
    public uint ringpos = 0;
    public uint prev_pc = 0;
    public bool prev_thumb = false;
    public string undef_note = "";

    // File-local state (C++ function statics).
    private static class CpuLocal
    {
        public static List<uint> bps = new List<uint>();
        public static bool bps_init = false;
        public static long bp_hits = 0;
        public static bool ww_init = false;
        public static bool pc_trace_init = false;
        public static string pc_trace = null;
        public static long tn = 0;
        public static bool vfpnan_init = false;
        public static bool vfpnan_watch = false;
        public static GCHandle rpin = default(GCHandle);
        public static uint[] pinned_arr = null;

        public static bool parse_hex_range(string s, out uint lo, out uint hi)
        {
            lo = 0; hi = 0xFFFFFFFFu;
            int comma = s.IndexOf(',');
            if (comma < 0) return false;
            if (!uint.TryParse(s.Substring(0, comma), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out lo)) return false;
            if (!uint.TryParse(s.Substring(comma + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out hi)) return false;
            return true;
        }
    }

    private static uint ror32(uint v, int n) { n &= 31; return n != 0 ? (v >> n) | (v << (32 - n)) : v; }

    private static uint adc32(uint a, uint b, uint cin, out bool c, out bool v)
    {
        ulong u = (ulong)a + b + cin;
        uint res = (uint)u;
        c = ((u >> 32) & 1) != 0;
        v = (((~(a ^ b)) & (a ^ res)) >> 31) != 0;
        return res;
    }

    private static float u2f(uint v) { return BitConverter.UInt32BitsToSingle(v); }
    private static uint f2u(float f) { return BitConverter.SingleToUInt32Bits(f); }
    private static double u2d(ulong v) { return BitConverter.UInt64BitsToDouble(v); }
    private static ulong d2u(double d) { return BitConverter.DoubleToUInt64Bits(d); }

    public void return_from_trap()
    {
        uint lr = r[14];
        thumb = (lr & 1) != 0;
        r[15] = lr & ~1u;
    }

    private void set_nz(uint v) { N = (v >> 31) != 0; Z = (v == 0); }

    private bool cond_pass(uint c)
    {
        switch (c)
        {
            case 0: return Z;
            case 1: return !Z;
            case 2: return C;
            case 3: return !C;
            case 4: return N;
            case 5: return !N;
            case 6: return V;
            case 7: return !V;
            case 8: return C && !Z;
            case 9: return !C || Z;
            case 10: return N == V;
            case 11: return N != V;
            case 12: return !Z && (N == V);
            case 13: return Z || (N != V);
            default: return true;
        }
    }

    public Stop run(ulong max)
    {
        // ASTRAL_BP=addr[,addr...] prints the registers each time the pc reaches one.
        if (!CpuLocal.bps_init)
        {
            CpuLocal.bps_init = true;
            string e = Environment.GetEnvironmentVariable("ASTRAL_BP");
            if (e != null)
            {
                string s = e;
                int p = 0;
                while (p < s.Length)
                {
                    int q = s.IndexOf(',', p);
                    if (q < 0) q = s.Length;
                    if (uint.TryParse(s.Substring(p, q - p), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint b))
                        CpuLocal.bps.Add(b);
                    p = q + 1;
                }
            }
        }
        // ASTRAL_WWATCH=addr: mem.h reports writes to that address with the pc.
        if (!CpuLocal.ww_init)
        {
            CpuLocal.ww_init = true;
            string w = Environment.GetEnvironmentVariable("ASTRAL_WWATCH");
            if (w != null && uint.TryParse(w, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint a0)) G.g_ww_addr = a0;
            w = Environment.GetEnvironmentVariable("ASTRAL_WVAL");
            if (w != null && uint.TryParse(w, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint v0)) G.g_ww_val = v0;
            G.g_ww_active = G.g_ww_addr != 0 || G.g_ww_val != 0;   // the write path tests one flag, not two globals
        }
        // g_ww_pc = &r[15]: keep the r array pinned while the watch is active.
        if (G.g_ww_active)
        {
            if (!CpuLocal.rpin.IsAllocated || !ReferenceEquals(CpuLocal.pinned_arr, r))
            {
                if (CpuLocal.rpin.IsAllocated) CpuLocal.rpin.Free();
                CpuLocal.rpin = GCHandle.Alloc(r, GCHandleType.Pinned);
                CpuLocal.pinned_arr = r;
            }
            G.g_ww_pc = (uint*)CpuLocal.rpin.AddrOfPinnedObject() + 15;
        }
        else G.g_ww_pc = null;
        // A fault stops the run that caused it. Clear the flag here so the next run
        // starts clean: a sticky flag would make every later frame stop after one
        // instruction. run_report still reads the details after the run returns.
        mem.fault = false;
        ulong end = icount + max;
        // Read the environment once, not on every instruction.
        if (!CpuLocal.pc_trace_init)
        {
            CpuLocal.pc_trace_init = true;
            CpuLocal.pc_trace = Environment.GetEnvironmentVariable("ASTRAL_PCTRACE");
        }
        string pc_trace = CpuLocal.pc_trace;
        bool trace_pc = pc_trace != null;
        bool any_bps = CpuLocal.bps.Count != 0;
        while (icount < end)
        {
            uint pc = r[15];
            if (pc >= Const.TRAP_BASE && pc < Const.TRAP_END)
            {
                if (pc == Const.RET_SENTINEL) return Stop.Returned;
                trap_index = (pc - Const.TRAP_BASE) >> 2;
                return Stop.Trap;
            }
            if (trace_pc && CpuLocal.tn < 6000)
            {
                if (CpuLocal.parse_hex_range(pc_trace, out uint lo, out uint hi) && pc >= lo && pc <= hi)
                {
                    Console.Error.Write($"PCT {pc:x8} r0={r[0]:x8} r1={r[1]:x8} r2={r[2]:x8} r3={r[3]:x8} lr={r[14]:x8} ic={icount}\n");
                    CpuLocal.tn++;
                }
            }
            if (any_bps && CpuLocal.bp_hits < 400)
            {
                foreach (uint b in CpuLocal.bps)
                    if (pc == b)
                    {
                        Console.Error.Write($"BP {pc:x8} lr={r[14]:x8} r0={r[0]:x8} r1={r[1]:x8} r2={r[2]:x8} r3={r[3]:x8} r4={r[4]:x8} sp={r[13]:x8} ic={icount}\n");
                        CpuLocal.bp_hits++;
                        break;
                    }
            }
            // Keep the places where control did not fall through: a fault can then be
            // read back as the way the run got there.
            if (ringpos == 0 || pc != prev_pc + (prev_thumb ? 2u : 4u)) ring[ringpos++ & 255] = pc | (thumb ? 1u : 0u);
            prev_pc = pc; prev_thumb = thumb;
            Stop st = thumb ? step_thumb() : step_arm();
            icount++;
            if (st != Stop.Running) return st;
            if (mem.fault) return Stop.Fault;
        }
        return Stop.Limit;
    }

    // ---------------------------------------------------------------- ARM state
    private Stop step_arm()
    {
        uint pc = r[15];
        uint insn = mem.read32(pc);
        last_insn = insn;
        uint cond = insn >> 28;
        uint RP(int n) { return n == 15 ? pc + 8 : r[n]; }

        if (cond == 0xF)
        {
            if ((insn & 0xFE000000u) == 0xFA000000u)
            {  // BLX imm
                int off = ((int)(insn << 8)) >> 6;
                off |= (int)(((insn >> 24) & 1) << 1);
                r[14] = pc + 4; thumb = true; r[15] = pc + 8 + (uint)off;
                return Stop.Running;
            }
            if ((insn & 0x0D70F000u) == 0x0550F000u) { r[15] = pc + 4; return Stop.Running; }  // PLD
            undef_note = "unconditional-space instruction"; return Stop.Undefined;
        }
        if (!cond_pass(cond)) { r[15] = pc + 4; return Stop.Running; }
        r[15] = pc + 4;

        // ---- special encodings in the data-processing space
        if ((insn & 0x0FFFFFF0u) == 0x012FFF10u)
        {  // BX
            uint t = RP((int)(insn & 15)); thumb = (t & 1) != 0; r[15] = t & ~1u; return Stop.Running;
        }
        if ((insn & 0x0FFFFFF0u) == 0x012FFF30u)
        {  // BLX reg
            uint t = RP((int)(insn & 15)); r[14] = pc + 4; thumb = (t & 1) != 0; r[15] = t & ~1u; return Stop.Running;
        }
        if ((insn & 0x0FFF0FF0u) == 0x016F0F10u)
        {  // CLZ
            uint v = RP((int)(insn & 15)); uint n = 0;
            if (v == 0) n = 32; else while ((v & 0x80000000u) == 0) { v <<= 1; n++; }
            r[(int)((insn >> 12) & 15)] = n; return Stop.Running;
        }
        if ((insn & 0x0FBF0FFFu) == 0x010F0000u)
        {  // MRS
            r[(int)((insn >> 12) & 15)] = (N ? 0x80000000u : 0u) | (Z ? 0x40000000u : 0u) | (C ? 0x20000000u : 0u) | (V ? 0x10000000u : 0u) | (thumb ? 0x20u : 0u) | 0x10u;
            return Stop.Running;
        }
        if ((insn & 0x0FB0F000u) == 0x0320F000u || (insn & 0x0FB0FFF0u) == 0x0120F000u)
        {  // MSR (flags only)
            uint v;
            if ((insn & 0x02000000u) != 0) v = ror32(insn & 0xFF, (int)(((insn >> 8) & 15) * 2)); else v = RP((int)(insn & 15));
            if ((insn & 0x00400000u) == 0 && (insn & 0x00080000u) != 0) { N = (v >> 31) != 0; Z = ((v >> 30) & 1) != 0; C = ((v >> 29) & 1) != 0; V = ((v >> 28) & 1) != 0; }
            return Stop.Running;
        }
        if ((insn & 0x0FFFFFF0u) == 0x0320F000u || insn == 0xE320F000u) return Stop.Running;  // NOP / hints

        uint top = (insn >> 25) & 7;

        // ---- multiply, swap, halfword transfers (000 space with bits 7 and 4 set)
        if (top == 0 && (insn & 0x90) == 0x90)
        {
            if ((insn & 0x0FC000F0u) == 0x00000090u)
            {  // MUL / MLA
                int rd = (int)((insn >> 16) & 15), rn = (int)((insn >> 12) & 15), rs = (int)((insn >> 8) & 15), rm = (int)(insn & 15);
                uint res = r[rm] * r[rs];
                if ((insn & (1u << 21)) != 0) res += r[rn];
                r[rd] = res; if ((insn & (1u << 20)) != 0) set_nz(res);
                return Stop.Running;
            }
            if ((insn & 0x0F8000F0u) == 0x00800090u)
            {  // UMULL/UMLAL/SMULL/SMLAL
                int hi = (int)((insn >> 16) & 15), lo = (int)((insn >> 12) & 15), rs = (int)((insn >> 8) & 15), rm = (int)(insn & 15);
                bool sgn = (insn & (1u << 22)) != 0, acc = (insn & (1u << 21)) != 0;
                ulong prod = sgn ? (ulong)((long)(int)r[rm] * (long)(int)r[rs]) : (ulong)r[rm] * (ulong)r[rs];
                if (acc) prod += ((ulong)r[hi] << 32) | r[lo];
                r[lo] = (uint)prod; r[hi] = (uint)(prod >> 32);
                if ((insn & (1u << 20)) != 0) { N = (r[hi] >> 31) != 0; Z = (prod == 0); }
                return Stop.Running;
            }
            if ((insn & 0x0FB00FF0u) == 0x01000090u)
            {  // SWP/SWPB
                int rn = (int)((insn >> 16) & 15), rd = (int)((insn >> 12) & 15), rm = (int)(insn & 15);
                uint addr = r[rn];
                if ((insn & (1u << 22)) != 0) { byte t = mem.read8(addr); mem.write8(addr, (byte)r[rm]); r[rd] = t; }
                else { uint t = mem.read32(addr); mem.write32(addr, r[rm]); r[rd] = t; }
                return Stop.Running;
            }
            if ((insn & 0x60) != 0)
            {  // LDRH/STRH/LDRSB/LDRSH/LDRD/STRD
                bool P = (insn & (1u << 24)) != 0, U = (insn & (1u << 23)) != 0, Iimm = (insn & (1u << 22)) != 0, W = (insn & (1u << 21)) != 0, L = (insn & (1u << 20)) != 0;
                int rn = (int)((insn >> 16) & 15), rd = (int)((insn >> 12) & 15), sh = (int)((insn >> 5) & 3);
                uint off = Iimm ? (((insn >> 4) & 0xF0) | (insn & 0xF)) : RP((int)(insn & 15));
                uint bas = RP(rn);
                uint addr = P ? (U ? bas + off : bas - off) : bas;
                uint nb = U ? bas + off : bas - off;
                if (!L && sh >= 2)
                {  // LDRD (sh==2) / STRD (sh==3)
                    if (sh == 2) { r[rd] = mem.read32(addr); r[rd + 1] = mem.read32(addr + 4); }
                    else { mem.write32(addr, r[rd]); mem.write32(addr + 4, r[rd + 1]); }
                    if (!P || W) r[rn] = nb;
                    return Stop.Running;
                }
                uint val = 0;
                if (L)
                {
                    if (sh == 1) val = mem.read16(addr);
                    else if (sh == 2) val = (uint)(int)(sbyte)mem.read8(addr);
                    else val = (uint)(int)(short)mem.read16(addr);
                    if (!P || W) r[rn] = nb;
                    if (rd == 15) { r[15] = val & ~1u; } else r[rd] = val;
                }
                else
                {
                    mem.write16(addr, (ushort)(rd == 15 ? pc + 12 : r[rd]));
                    if (!P || W) r[rn] = nb;
                }
                return Stop.Running;
            }
            undef_note = "unknown 000-space instruction"; return Stop.Undefined;
        }

        // ---- ARMv6 media instructions (extend, reverse)
        if (top == 3 && (insn & 0x10) != 0)
        {
            int rd = (int)((insn >> 12) & 15), rn = (int)((insn >> 16) & 15), rm = (int)(insn & 15);
            int rot = (int)(((insn >> 10) & 3) * 8);
            uint m = ror32(r[rm], rot);
            uint m3 = insn & 0x0FF003F0u;
            if (m3 == 0x06A00070u) { r[rd] = (uint)(int)(sbyte)m + (rn == 15 ? 0u : r[rn]); return Stop.Running; }
            if (m3 == 0x06B00070u) { r[rd] = (uint)(int)(short)m + (rn == 15 ? 0u : r[rn]); return Stop.Running; }
            if (m3 == 0x06E00070u) { r[rd] = (m & 0xFF) + (rn == 15 ? 0u : r[rn]); return Stop.Running; }
            if (m3 == 0x06F00070u) { r[rd] = (m & 0xFFFF) + (rn == 15 ? 0u : r[rn]); return Stop.Running; }
            if ((insn & 0x0FFF0FF0u) == 0x06BF0F30u) { uint v = r[rm]; r[rd] = (v >> 24) | ((v >> 8) & 0xFF00u) | ((v << 8) & 0xFF0000u) | (v << 24); return Stop.Running; }
            if ((insn & 0x0FFF0FF0u) == 0x06BF0FB0u) { uint v = r[rm]; r[rd] = ((v >> 8) & 0x00FF00FFu) | ((v << 8) & 0xFF00FF00u); return Stop.Running; }
            if ((insn & 0x0FFF0FF0u) == 0x06FF0FB0u) { uint v = r[rm]; r[rd] = (uint)(int)(short)(((v & 0xFFu) << 8) | ((v >> 8) & 0xFFu)); return Stop.Running; }
            // Signed most-significant-word multiply: SMMUL (accumulator is PC),
            // SMMLA and SMMLS. The result is the top half of the 64-bit product,
            // rounded.
            uint msm = insn & 0x0FF000F0u;
            if (msm == 0x07500000u || msm == 0x07500010u || msm == 0x075000C0u || msm == 0x075000D0u)
            {
                int d = (int)((insn >> 16) & 15), a = (int)((insn >> 12) & 15);
                int mi = (int)(insn & 15), si = (int)((insn >> 8) & 15);
                long acc = (a == 15) ? 0L : ((long)(int)r[a] << 32);
                long prod = (long)(int)r[mi] * (long)(int)r[si];
                long sum = ((insn & 0xC0) == 0xC0) ? acc - prod : acc + prod;
                uint res = (uint)((sum + 0x80000000L) >> 32);
                if (d == 15) r[15] = res; else r[d] = res;
                return Stop.Running;
            }
            undef_note = "unsupported ARMv6 media instruction"; return Stop.Undefined;
        }
        // ---- data processing
        if (top == 0 || top == 1)
        {
            int op = (int)((insn >> 21) & 15), rn = (int)((insn >> 16) & 15), rd = (int)((insn >> 12) & 15);
            bool S = (insn & (1u << 20)) != 0;
            bool carry = C;
            uint op2 = 0;
            bool regshift = false;
            if ((insn & (1u << 25)) != 0)
            {
                int rot = (int)(((insn >> 8) & 15) * 2);
                op2 = ror32(insn & 0xFF, rot);
                if (rot != 0) carry = (op2 >> 31) != 0;
            }
            else
            {
                int rm = (int)(insn & 15), type = (int)((insn >> 5) & 3);
                uint val; int amt;
                if ((insn & 0x10) != 0)
                {
                    regshift = true;
                    val = rm == 15 ? pc + 12 : r[rm];
                    amt = (int)(r[(int)((insn >> 8) & 15)] & 0xFF);
                    if (amt == 0) { op2 = val; }
                    else switch (type)
                    {
                        case 0: if (amt < 32) { carry = ((val >> (32 - amt)) & 1) != 0; op2 = val << amt; } else if (amt == 32) { carry = (val & 1) != 0; op2 = 0; } else { carry = false; op2 = 0; } break;
                        case 1: if (amt < 32) { carry = ((val >> (amt - 1)) & 1) != 0; op2 = val >> amt; } else if (amt == 32) { carry = (val >> 31) != 0; op2 = 0; } else { carry = false; op2 = 0; } break;
                        case 2: if (amt < 32) { carry = (((int)val >> (amt - 1)) & 1) != 0; op2 = (uint)((int)val >> amt); } else { carry = (val >> 31) != 0; op2 = (uint)((int)val >> 31); } break;
                        default: { int armt = amt & 31; if (armt == 0) { carry = (val >> 31) != 0; op2 = val; } else { op2 = ror32(val, armt); carry = (op2 >> 31) != 0; } break; }
                    }
                }
                else
                {
                    val = RP(rm); amt = (int)((insn >> 7) & 31);
                    switch (type)
                    {
                        case 0: if (amt != 0) { carry = ((val >> (32 - amt)) & 1) != 0; op2 = val << amt; } else op2 = val; break;
                        case 1: if (amt != 0) { carry = ((val >> (amt - 1)) & 1) != 0; op2 = val >> amt; } else { carry = (val >> 31) != 0; op2 = 0; } break;
                        case 2: if (amt != 0) { carry = (((int)val >> (amt - 1)) & 1) != 0; op2 = (uint)((int)val >> amt); } else { carry = (val >> 31) != 0; op2 = (uint)((int)val >> 31); } break;
                        default: if (amt != 0) { op2 = ror32(val, amt); carry = (op2 >> 31) != 0; } else { op2 = ((C ? 1u : 0u) << 31) | (val >> 1); carry = (val & 1) != 0; } break;
                    }
                }
            }
            uint a = (rn == 15) ? (regshift ? pc + 12 : pc + 8) : r[rn];
            uint res = 0; bool c2 = C, v2 = V; bool logical = false;
            switch (op)
            {
                case 0: res = a & op2; logical = true; break;
                case 1: res = a ^ op2; logical = true; break;
                case 2: res = adc32(a, ~op2, 1, out c2, out v2); break;
                case 3: res = adc32(op2, ~a, 1, out c2, out v2); break;
                case 4: res = adc32(a, op2, 0, out c2, out v2); break;
                case 5: res = adc32(a, op2, C ? 1u : 0u, out c2, out v2); break;
                case 6: res = adc32(a, ~op2, C ? 1u : 0u, out c2, out v2); break;
                case 7: res = adc32(op2, ~a, C ? 1u : 0u, out c2, out v2); break;
                case 8: res = a & op2; logical = true; break;
                case 9: res = a ^ op2; logical = true; break;
                case 10: res = adc32(a, ~op2, 1, out c2, out v2); break;
                case 11: res = adc32(a, op2, 0, out c2, out v2); break;
                case 12: res = a | op2; logical = true; break;
                case 13: res = op2; logical = true; break;
                case 14: res = a & ~op2; logical = true; break;
                default: res = ~op2; logical = true; break;
            }
            bool writes = !(op >= 8 && op <= 11);
            if (S || !writes)
            {
                if (!(rd == 15 && writes))
                {
                    set_nz(res);
                    if (logical) C = carry; else { C = c2; V = v2; }
                }
            }
            if (writes) { if (rd == 15) r[15] = res & ~3u; else r[rd] = res; }
            return Stop.Running;
        }

        // ---- single data transfer
        if (top == 2 || top == 3)
        {
            bool Ireg = (insn & (1u << 25)) != 0, P = (insn & (1u << 24)) != 0, U = (insn & (1u << 23)) != 0, B = (insn & (1u << 22)) != 0, W = (insn & (1u << 21)) != 0, L = (insn & (1u << 20)) != 0;
            int rn = (int)((insn >> 16) & 15), rd = (int)((insn >> 12) & 15);
            uint off;
            if (!Ireg) off = insn & 0xFFF;
            else
            {
                uint val = RP((int)(insn & 15)); int amt = (int)((insn >> 7) & 31), type = (int)((insn >> 5) & 3);
                switch (type)
                {
                    case 0: off = val << amt; break;
                    case 1: off = amt != 0 ? val >> amt : 0u; break;
                    case 2: off = amt != 0 ? (uint)((int)val >> amt) : (uint)((int)val >> 31); break;
                    default: off = amt != 0 ? ror32(val, amt) : (((C ? 1u : 0u) << 31) | (val >> 1)); break;
                }
            }
            uint bas = RP(rn);
            uint nb = U ? bas + off : bas - off;
            uint addr = P ? nb : bas;
            if (L)
            {
                uint val = B ? mem.read8(addr) : mem.read32(addr);
                if (!P || W) r[rn] = nb;
                if (rd == 15) { thumb = (val & 1) != 0; r[15] = val & ~1u; } else r[rd] = val;
            }
            else
            {
                uint val = (rd == 15) ? pc + 12 : r[rd];
                if (B) mem.write8(addr, (byte)val); else mem.write32(addr, val);
                if (!P || W) r[rn] = nb;
            }
            return Stop.Running;
        }

        // ---- block data transfer
        if (top == 4)
        {
            bool P = (insn & (1u << 24)) != 0, U = (insn & (1u << 23)) != 0, W = (insn & (1u << 21)) != 0, L = (insn & (1u << 20)) != 0;
            int rn = (int)((insn >> 16) & 15); uint list = insn & 0xFFFF;
            uint cnt = (uint)BitOperations.PopCount(list);
            uint bas = RP(rn);
            uint start = U ? (P ? bas + 4 : bas) : (P ? bas - 4u * cnt : bas - 4u * cnt + 4);
            uint nb = U ? bas + 4u * cnt : bas - 4u * cnt;
            uint addr = start;
            for (int i = 0; i < 16; i++)
            {
                if ((list & (1u << i)) == 0) continue;
                if (L)
                {
                    uint v = mem.read32(addr);
                    if (i == 15) { thumb = (v & 1) != 0; r[15] = v & ~1u; } else r[i] = v;
                }
                else mem.write32(addr, i == 15 ? pc + 12 : (i == rn ? bas : r[i]));
                addr += 4;
            }
            if (W && !(L && (list & (1u << rn)) != 0)) r[rn] = nb;
            return Stop.Running;
        }

        // ---- branch
        if (top == 5)
        {
            int off = ((int)(insn << 8)) >> 6;
            if ((insn & (1u << 24)) != 0) r[14] = pc + 4;
            r[15] = pc + 8 + (uint)off;
            return Stop.Running;
        }

        // ---- coprocessor / SWI
        if (top == 7)
        {
            if ((insn & (1u << 24)) != 0) { swi_num = insn & 0xFFFFFF; return Stop.Swi; }
            uint cp = (insn >> 8) & 15;
            if ((insn & 0x10) != 0 && cp == 15)
            {  // MRC/MCR p15
                uint crn = (insn >> 16) & 15, crm = insn & 15, op2 = (insn >> 5) & 7;
                int rt = (int)((insn >> 12) & 15);
                bool toarm = (insn & (1u << 20)) != 0;
                if (crn == 13 && crm == 0 && op2 == 3) { if (toarm) r[rt] = tls; else tls = r[rt]; }
                else if (toarm) r[rt] = 0;   // ID registers etc.
                return Stop.Running;         // cache maintenance etc. are no-ops
            }
            if (cp == 10 || cp == 11) return step_vfp(insn, pc);
            undef_note = "coprocessor instruction"; return Stop.Undefined;
        }
        if (top == 6)
        {
            uint cp = (insn >> 8) & 15;
            if (cp == 10 || cp == 11 || (insn & 0x0FE00000u) == 0x0C400000u) return step_vfp(insn, pc);
            undef_note = "coprocessor load/store"; return Stop.Undefined;
        }
        undef_note = "unknown instruction"; return Stop.Undefined;
    }
    // ---------------------------------------------------------------- Thumb state
    private Stop step_thumb()
    {
        uint pc = r[15];
        uint h = mem.read16(pc);
        last_insn = h;
        r[15] = pc + 2;
        uint pc4 = pc + 4;
        uint RT(int n) { return n == 15 ? pc4 : r[n]; }
        void flags_logic(uint v) { set_nz(v); }

        switch (h >> 11)
        {
            case 0: case 1: case 2:
            {  // shift by immediate
                int op = (int)((h >> 11) & 3), rs = (int)((h >> 3) & 7), rd = (int)(h & 7), amt = (int)((h >> 6) & 31);
                uint v = r[rs], res;
                if (op == 0) { if (amt != 0) { C = ((v >> (32 - amt)) & 1) != 0; res = v << amt; } else res = v; }
                else if (op == 1) { if (amt != 0) { C = ((v >> (amt - 1)) & 1) != 0; res = v >> amt; } else { C = (v >> 31) != 0; res = 0; } }
                else { if (amt != 0) { C = (((int)v >> (amt - 1)) & 1) != 0; res = (uint)((int)v >> amt); } else { C = (v >> 31) != 0; res = (uint)((int)v >> 31); } }
                r[rd] = res; flags_logic(res); return Stop.Running;
            }
            case 3:
            {  // add/subtract
                int rd = (int)(h & 7), rs = (int)((h >> 3) & 7);
                bool imm = (h & (1 << 10)) != 0, sub = (h & (1 << 9)) != 0;
                uint b = imm ? (uint)((h >> 6) & 7) : r[(int)((h >> 6) & 7)], a = r[rs], res; bool c, v;
                if (sub) res = adc32(a, ~b, 1, out c, out v); else res = adc32(a, b, 0, out c, out v);
                r[rd] = res; set_nz(res); C = c; V = v; return Stop.Running;
            }
            case 4: case 5: case 6: case 7:
            {  // mov/cmp/add/sub imm8
                int op = (int)((h >> 11) & 3), rd = (int)((h >> 8) & 7);
                uint imm = h & 0xFF, a = r[rd], res; bool c, v;
                if (op == 0) { res = imm; set_nz(res); r[rd] = res; return Stop.Running; }
                if (op == 1) { res = adc32(a, ~imm, 1, out c, out v); set_nz(res); C = c; V = v; return Stop.Running; }
                if (op == 2) res = adc32(a, imm, 0, out c, out v); else res = adc32(a, ~imm, 1, out c, out v);
                r[rd] = res; set_nz(res); C = c; V = v; return Stop.Running;
            }
            case 8:
            {
                if ((h >> 10) == 0x10)
                {  // ALU operations
                    int op = (int)((h >> 6) & 15), rs = (int)((h >> 3) & 7), rd = (int)(h & 7);
                    uint a = r[rd], b = r[rs], res = 0; bool c = C, v = V; bool arith = false, wr = true;
                    switch (op)
                    {
                        case 0: res = a & b; break;
                        case 1: res = a ^ b; break;
                        case 2: { int s = (int)(b & 0xFF); if (s == 0) res = a; else if (s < 32) { C = ((a >> (32 - s)) & 1) != 0; res = a << s; } else if (s == 32) { C = (a & 1) != 0; res = 0; } else { C = false; res = 0; } break; }
                        case 3: { int s = (int)(b & 0xFF); if (s == 0) res = a; else if (s < 32) { C = ((a >> (s - 1)) & 1) != 0; res = a >> s; } else if (s == 32) { C = (a >> 31) != 0; res = 0; } else { C = false; res = 0; } break; }
                        case 4: { int s = (int)(b & 0xFF); if (s == 0) res = a; else if (s < 32) { C = (((int)a >> (s - 1)) & 1) != 0; res = (uint)((int)a >> s); } else { C = (a >> 31) != 0; res = (uint)((int)a >> 31); } break; }
                        case 5: res = adc32(a, b, C ? 1u : 0u, out c, out v); arith = true; break;
                        case 6: res = adc32(a, ~b, C ? 1u : 0u, out c, out v); arith = true; break;
                        case 7: { int s = (int)(b & 0xFF); if (s == 0) res = a; else { s &= 31; if (s == 0) { C = (a >> 31) != 0; res = a; } else { res = ror32(a, s); C = (res >> 31) != 0; } } break; }
                        case 8: res = a & b; wr = false; break;
                        case 9: res = adc32(0, ~b, 1, out c, out v); arith = true; break;
                        case 10: res = adc32(a, ~b, 1, out c, out v); arith = true; wr = false; break;
                        case 11: res = adc32(a, b, 0, out c, out v); arith = true; wr = false; break;
                        case 12: res = a | b; break;
                        case 13: res = a * b; break;
                        case 14: res = a & ~b; break;
                        default: res = ~b; break;
                    }
                    set_nz(res); if (arith) { C = c; V = v; }
                    if (wr) r[rd] = res;
                    return Stop.Running;
                }
                if ((h >> 10) == 0x11)
                {  // hi register operations
                    int op = (int)((h >> 8) & 3), rd = (int)(((h >> 4) & 8) | (h & 7)), rs = (int)((h >> 3) & 15);
                    uint b = RT(rs);
                    if (op == 0) { uint res = RT(rd) + b; if (rd == 15) r[15] = res & ~1u; else r[rd] = res; return Stop.Running; }
                    if (op == 1) { bool c, v; uint res = adc32(RT(rd), ~b, 1, out c, out v); set_nz(res); C = c; V = v; return Stop.Running; }
                    if (op == 2) { if (rd == 15) r[15] = b & ~1u; else r[rd] = b; return Stop.Running; }
                    if ((h & 0x80) != 0) r[14] = (pc + 2) | 1;  // BLX reg
                    thumb = (b & 1) != 0; r[15] = b & ~1u; return Stop.Running;
                }
                undef_note = "thumb 0100 00/01 decode"; return Stop.Undefined;
            }
            case 9:
            {  // LDR PC-relative
                int rd = (int)((h >> 8) & 7); uint addr = (pc4 & ~3u) + (h & 0xFF) * 4;
                r[rd] = mem.read32(addr); return Stop.Running;
            }
            case 10: case 11:
            {  // load/store register offset
                int op = (int)((h >> 9) & 7), rm = (int)((h >> 6) & 7), rn = (int)((h >> 3) & 7), rd = (int)(h & 7);
                uint addr = r[rn] + r[rm];
                switch (op)
                {
                    case 0: mem.write32(addr, r[rd]); break;
                    case 1: mem.write16(addr, (ushort)r[rd]); break;
                    case 2: mem.write8(addr, (byte)r[rd]); break;
                    case 3: r[rd] = (uint)(int)(sbyte)mem.read8(addr); break;
                    case 4: r[rd] = mem.read32(addr); break;
                    case 5: r[rd] = mem.read16(addr); break;
                    case 6: r[rd] = mem.read8(addr); break;
                    default: r[rd] = (uint)(int)(short)mem.read16(addr); break;
                }
                return Stop.Running;
            }
            case 12: case 13: case 14: case 15:
            {  // load/store word/byte immediate
                int rn = (int)((h >> 3) & 7), rd = (int)(h & 7), imm = (int)((h >> 6) & 31);
                bool B = (h & (1u << 12)) != 0, L = (h & (1u << 11)) != 0;
                uint addr = r[rn] + (B ? (uint)imm : (uint)imm * 4);
                if (L) r[rd] = B ? mem.read8(addr) : mem.read32(addr);
                else if (B) mem.write8(addr, (byte)r[rd]); else mem.write32(addr, r[rd]);
                return Stop.Running;
            }
            case 16: case 17:
            {  // halfword immediate
                int rn = (int)((h >> 3) & 7), rd = (int)(h & 7), imm = (int)(((h >> 6) & 31) * 2);
                uint addr = r[rn] + (uint)imm;
                if ((h & (1u << 11)) != 0) r[rd] = mem.read16(addr); else mem.write16(addr, (ushort)r[rd]);
                return Stop.Running;
            }
            case 18: case 19:
            {  // SP-relative
                int rd = (int)((h >> 8) & 7); uint addr = r[13] + (h & 0xFF) * 4;
                if ((h & (1u << 11)) != 0) r[rd] = mem.read32(addr); else mem.write32(addr, r[rd]);
                return Stop.Running;
            }
            case 20: case 21:
            {  // ADD Rd, PC/SP, #imm
                int rd = (int)((h >> 8) & 7); uint imm = (h & 0xFF) * 4;
                r[rd] = ((h & (1u << 11)) != 0) ? r[13] + imm : (pc4 & ~3u) + imm; return Stop.Running;
            }
            case 22: case 23:
            {  // miscellaneous
                if ((h & 0xFF00) == 0xB000) { uint imm = (h & 0x7F) * 4; if ((h & 0x80) != 0) r[13] -= imm; else r[13] += imm; return Stop.Running; }
                if ((h & 0xFE00) == 0xB400)
                {  // PUSH
                    uint list = h & 0xFF; uint cnt = (uint)BitOperations.PopCount(list) + ((h >> 8) & 1u);
                    uint sp = r[13] - 4u * cnt, a = sp;
                    for (int i = 0; i < 8; i++) if ((list & (1u << i)) != 0) { mem.write32(a, r[i]); a += 4; }
                    if ((h & 0x100) != 0) mem.write32(a, r[14]);
                    r[13] = sp; return Stop.Running;
                }
                if ((h & 0xFE00) == 0xBC00)
                {  // POP
                    uint a = r[13];
                    for (int i = 0; i < 8; i++) if ((h & (1u << i)) != 0) { r[i] = mem.read32(a); a += 4; }
                    if ((h & 0x100) != 0) { uint v = mem.read32(a); a += 4; thumb = (v & 1) != 0; r[15] = v & ~1u; }
                    r[13] = a; return Stop.Running;
                }
                if ((h & 0xFF00) == 0xB200)
                {  // SXTH SXTB UXTH UXTB
                    uint v = r[(int)((h >> 3) & 7)]; int rd = (int)(h & 7);
                    switch ((h >> 6) & 3) { case 0: r[rd] = (uint)(int)(short)v; break; case 1: r[rd] = (uint)(int)(sbyte)v; break; case 2: r[rd] = v & 0xFFFF; break; default: r[rd] = v & 0xFF; break; }
                    return Stop.Running;
                }
                if ((h & 0xFF00) == 0xBA00)
                {  // REV REV16 REVSH
                    uint v = r[(int)((h >> 3) & 7)]; int rd = (int)(h & 7); uint o = (h >> 6) & 3;
                    if (o == 0) r[rd] = (v >> 24) | ((v >> 8) & 0xFF00u) | ((v << 8) & 0xFF0000u) | (v << 24);
                    else if (o == 1) r[rd] = ((v >> 8) & 0x00FF00FFu) | ((v << 8) & 0xFF00FF00u);
                    else r[rd] = (uint)(int)(short)(((v & 0xFFu) << 8) | ((v >> 8) & 0xFFu));
                    return Stop.Running;
                }
                if ((h & 0xFFE8) == 0xB660 || h == 0xBF00) return Stop.Running;  // CPS, NOP
                undef_note = "thumb misc (BKPT or unsupported)"; return Stop.Undefined;
            }
            case 24: case 25:
            {  // LDMIA/STMIA
                int rn = (int)((h >> 8) & 7); uint a = r[rn]; bool L = (h & (1u << 11)) != 0; uint list = h & 0xFF;
                for (int i = 0; i < 8; i++) if ((list & (1u << i)) != 0) { if (L) r[i] = mem.read32(a); else mem.write32(a, r[i]); a += 4; }
                if (!(L && (list & (1u << rn)) != 0)) r[rn] = a;
                return Stop.Running;
            }
            case 26: case 27:
            {  // conditional branch / SWI
                uint c = (h >> 8) & 15;
                if (c == 15) { swi_num = h & 0xFF; return Stop.Swi; }
                if (c == 14) { undef_note = "thumb undefined (cond 1110)"; return Stop.Undefined; }
                if (cond_pass(c)) r[15] = pc4 + (uint)((int)(sbyte)(h & 0xFF) * 2);
                return Stop.Running;
            }
            case 28:
            {  // unconditional branch
                int off = (int)((h & 0x7FF) << 21) >> 20;
                r[15] = pc4 + (uint)off; return Stop.Running;
            }
            case 29:
            {  // BLX suffix
                uint t = (r[14] + ((h & 0x7FF) << 1)) & ~3u;
                r[14] = (pc + 2) | 1; thumb = false; r[15] = t; return Stop.Running;
            }
            case 30:
            {  // BL prefix
                int off = (int)((h & 0x7FF) << 21) >> 9;
                r[14] = pc4 + (uint)off; return Stop.Running;
            }
            default:
            {  // 31: BL suffix
                uint t = r[14] + ((h & 0x7FF) << 1);
                r[14] = (pc + 2) | 1; r[15] = t; return Stop.Running;
            }
        }
    }
    // ---------------------------------------------------------------- VFPv2
    // ASTRAL_VFPNAN=1 reports every VFP write that makes a NaN or an infinity,
    // with the instruction address: it names the code that breaks a game's maths.
    private Stop step_vfp(uint insn, uint pc)
    {
        if (!CpuLocal.vfpnan_init)
        {
            CpuLocal.vfpnan_init = true;
            CpuLocal.vfpnan_watch = Environment.GetEnvironmentVariable("ASTRAL_VFPNAN") != null;
        }
        if (!CpuLocal.vfpnan_watch) return step_vfp_impl(insn, pc);
        uint[] before = new uint[64];
        Array.Copy(s, before, 64);
        Stop st = step_vfp_impl(insn, pc);
        for (int i = 0; i < 64; i++)
        {
            if (s[i] == before[i]) continue;
            float f = u2f(s[i]);
            if (float.IsNaN(f) || float.IsInfinity(f))
            {
                double df = (double)f;
                double bf = (double)u2f(before[i]);
                Console.Error.Write(string.Format(CultureInfo.InvariantCulture,
                    "VFPNAN pc=0x{0:x8} insn=0x{1:x8} s{2}={3:x8}({4:G6}) was={5:x8}({6:G6}) lr=0x{7:x8}\n",
                    pc, insn, i, s[i], df, before[i], bf, r[14]));
            }
        }
        return st;
    }

    private Stop step_vfp_impl(uint insn, uint pc)
    {
        bool dbl = ((insn >> 8) & 15) == 11;
        ulong getD(uint n) { return (ulong)s[n * 2] | ((ulong)s[n * 2 + 1] << 32); }
        void setD(uint n, ulong v) { s[n * 2] = (uint)v; s[n * 2 + 1] = (uint)(v >> 32); }
        uint vd = (insn >> 12) & 15, vn = (insn >> 16) & 15, vm = insn & 15;
        uint D = (insn >> 22) & 1, Nb = (insn >> 7) & 1, M = (insn >> 5) & 1;
        uint sd = (vd << 1) | D, sn = (vn << 1) | Nb, sm = (vm << 1) | M;
        uint dd = (D << 4) | vd, dn = (Nb << 4) | vn, dm = (M << 4) | vm;
        uint top = (insn >> 25) & 7;

        if (top == 6)
        {
            if ((insn & 0x0FE00000u) == 0x0C400000u)
            {  // VMOV core <-> VFP, two registers
                int rt = (int)((insn >> 12) & 15), rt2 = (int)((insn >> 16) & 15);
                bool toarm = (insn & (1u << 20)) != 0;
                if (dbl) { if (toarm) { r[rt] = s[dm * 2]; r[rt2] = s[dm * 2 + 1]; } else { s[dm * 2] = r[rt]; s[dm * 2 + 1] = r[rt2]; } }
                else { if (toarm) { r[rt] = s[sm]; r[rt2] = s[sm + 1]; } else { s[sm] = r[rt]; s[sm + 1] = r[rt2]; } }
                return Stop.Running;
            }
            bool P = (insn & (1u << 24)) != 0, U = (insn & (1u << 23)) != 0, W = (insn & (1u << 21)) != 0, L = (insn & (1u << 20)) != 0;
            int rn = (int)((insn >> 16) & 15); uint imm = insn & 0xFF;
            uint bas = rn == 15 ? ((pc + 8) & ~3u) : r[rn];
            if (P && !W)
            {  // VLDR / VSTR
                uint addr = U ? bas + imm * 4 : bas - imm * 4;
                if (dbl) { if (L) { setD(dd, (ulong)mem.read32(addr) | ((ulong)mem.read32(addr + 4) << 32)); } else { ulong v = getD(dd); mem.write32(addr, (uint)v); mem.write32(addr + 4, (uint)(v >> 32)); } }
                else { if (L) s[sd] = mem.read32(addr); else mem.write32(addr, s[sd]); }
                return Stop.Running;
            }
            // VLDM / VSTM (and VPUSH / VPOP)
            uint start = U ? bas : bas - imm * 4;
            uint addr2 = start;
            if (dbl) { uint count = imm / 2; for (uint i = 0; i < count; i++) { uint reg = dd + i; if (L) { setD(reg & 31, (ulong)mem.read32(addr2) | ((ulong)mem.read32(addr2 + 4) << 32)); } else { ulong v = getD(reg & 31); mem.write32(addr2, (uint)v); mem.write32(addr2 + 4, (uint)(v >> 32)); } addr2 += 8; } }
            else { for (uint i = 0; i < imm; i++) { uint reg = (sd + i) & 63; if (L) s[reg] = mem.read32(addr2); else mem.write32(addr2, s[reg]); addr2 += 4; } }
            if (W) r[rn] = U ? bas + imm * 4 : bas - imm * 4;
            return Stop.Running;
        }

        // top == 7
        if ((insn & 0x10) != 0)
        {  // register transfers
            int rt = (int)((insn >> 12) & 15);
            if ((insn & 0x0FE00F7Fu) == 0x0E000A10u)
            {
                if ((insn & (1u << 20)) != 0) r[rt] = s[sn]; else s[sn] = rt == 15 ? pc + 8 : r[rt];
                return Stop.Running;  // VMOV Sn <-> Rt
            }
            if ((insn & 0x0FFF0FFFu) == 0x0EF10A10u)
            {  // VMRS
                if (rt == 15) { N = (fpscr >> 31) != 0; Z = ((fpscr >> 30) & 1) != 0; C = ((fpscr >> 29) & 1) != 0; V = ((fpscr >> 28) & 1) != 0; } else r[rt] = fpscr;
                return Stop.Running;
            }
            if ((insn & 0x0FFF0FFFu) == 0x0EE10A10u) { fpscr = r[rt]; return Stop.Running; }  // VMSR
            undef_note = "unsupported VFP register transfer"; return Stop.Undefined;
        }
        uint opc1 = ((insn >> 20) & 0xB);   // bits 23,21,20 (bit22 is D)
        uint opbits = (insn >> 6) & 1;
        void binop(int kind)
        {  // kind: 0 add 1 sub 2 mul 3 nmul 4 div 5 mla 6 mls 7 nmla 8 nmls
            if (dbl)
            {
                double a = u2d(getD(dn)), b = u2d(getD(dm)), acc = u2d(getD(dd)), res = 0;
                switch (kind)
                {
                    case 0: res = a + b; break; case 1: res = a - b; break; case 2: res = a * b; break; case 3: res = -(a * b); break; case 4: res = a / b; break;
                    case 5: res = acc + a * b; break; case 6: res = acc - a * b; break; case 7: res = -acc - a * b; break; default: res = -acc + a * b; break;
                }
                setD(dd, d2u(res));
            }
            else
            {
                float a = u2f(s[sn]), b = u2f(s[sm]), acc = u2f(s[sd]), res = 0;
                switch (kind)
                {
                    case 0: res = a + b; break; case 1: res = a - b; break; case 2: res = a * b; break; case 3: res = -(a * b); break; case 4: res = a / b; break;
                    case 5: res = acc + a * b; break; case 6: res = acc - a * b; break; case 7: res = -acc - a * b; break; default: res = -acc + a * b; break;
                }
                s[sd] = f2u(res);
            }
        }
        // VCVT between floating-point and integer. 1011 = int -> float,
        // 1100 = float -> u32, 1101 = float -> s32.
        uint vcvt_kind = insn & 0x0FFF0E10u;
        if (vcvt_kind == 0x0EB80A00u || vcvt_kind == 0x0EF80A00u)
        {   // int -> float (bit7: 0 = u32, 1 = s32)
            bool sgn = (insn & (1u << 7)) != 0, dflag = vcvt_kind == 0x0EF80A00u;
            if (dbl) setD(dflag ? 16u + vd : vd, d2u(sgn ? (double)(int)s[sm] : (double)s[sm]));
            else s[(vd << 1) | (dflag ? 1u : 0u)] = f2u(sgn ? (float)(int)s[sm] : (float)s[sm]);
            return Stop.Running;
        }
        if (vcvt_kind == 0x0EBC0A00u || vcvt_kind == 0x0EFC0A00u ||   // float -> u32
            vcvt_kind == 0x0EBD0A00u || vcvt_kind == 0x0EFD0A00u)
        {   // float -> s32
            bool sgn = vcvt_kind == 0x0EBD0A00u || vcvt_kind == 0x0EFD0A00u;
            bool dflag = vcvt_kind == 0x0EFC0A00u || vcvt_kind == 0x0EFD0A00u;
            bool trunc = (insn & (1u << 7)) != 0;                       // 1 = to zero, 0 = to nearest
            double x = dbl ? u2d(getD(dm)) : (double)u2f(s[sm]);
            double r = trunc ? Math.Truncate(x) : Math.Round(x, MidpointRounding.ToEven);
            s[(vd << 1) | (dflag ? 1u : 0u)] = sgn ? unchecked((uint)(int)r) : unchecked((uint)r);
            return Stop.Running;
        }
        switch (opc1)
        {
            case 0x0: binop(opbits != 0 ? 6 : 5); return Stop.Running;     // VMLA / VMLS
            case 0x1: binop(opbits != 0 ? 7 : 8); return Stop.Running;     // VNMLS(0) / VNMLA(1)
            case 0x2: binop(opbits != 0 ? 3 : 2); return Stop.Running;     // VMUL / VNMUL
            case 0x3: binop(opbits != 0 ? 1 : 0); return Stop.Running;     // VADD / VSUB
            case 0x8: binop(4); return Stop.Running;                  // VDIV
            case 0xB: break;                                           // VMOV/VABS/VSQRT/VCMP/VCVT: opc2 decides below
            default: undef_note = "unsupported VFP data-processing instruction"; return Stop.Undefined;
        }
        uint opc2 = vn, opc3 = (insn >> 6) & 3;
        void setflags(double a, double b, bool unordered)
        {
            uint f = unordered ? 0x30000000u : (a == b ? 0x60000000u : (a < b ? 0x80000000u : 0x20000000u));
            fpscr = (fpscr & 0x0FFFFFFFu) | f;
        }
        switch (opc2)
        {
            case 0:  // VMOV reg / VABS
                if (opc3 == 1) { if (dbl) setD(dd, getD(dm)); else s[sd] = s[sm]; return Stop.Running; }
                if (opc3 == 3) { if (dbl) setD(dd, getD(dm) & 0x7FFFFFFFFFFFFFFFul); else s[sd] = s[sm] & 0x7FFFFFFFu; return Stop.Running; }
                break;
            case 1:  // VNEG / VSQRT
                if (opc3 == 1) { if (dbl) setD(dd, getD(dm) ^ 0x8000000000000000ul); else s[sd] = s[sm] ^ 0x80000000u; return Stop.Running; }
                if (opc3 == 3) { if (dbl) setD(dd, d2u(Math.Sqrt(u2d(getD(dm))))); else s[sd] = f2u(MathF.Sqrt(u2f(s[sm]))); return Stop.Running; }
                break;
            case 4: case 5:
            {  // VCMP / VCMPE (register or with zero)
                double a = dbl ? u2d(getD(dd)) : (double)u2f(s[sd]);
                double b = opc2 == 5 ? 0.0 : (dbl ? u2d(getD(dm)) : (double)u2f(s[sm]));
                setflags(a, b, double.IsNaN(a) || double.IsNaN(b)); return Stop.Running;
            }
            case 7:  // VCVT between double and single / fixed-point
                if (opc3 == 3)
                {
                    if (dbl) s[sd] = f2u((float)u2d(getD(dm)));   // F32.F64
                    else setD(dd, d2u((double)u2f(s[sm])));        // F64.F32
                    return Stop.Running;
                }
                if ((insn & 0x030u) == 0)
                {                       // VCVT fixed-point <-> float
                    uint frac = ((insn >> 16) & 7) | (((insn >> 7) & 1) << 3) | (((insn >> 21) & 3) << 1);  // bits 18:16,7,21:20
                    double scale = (double)(1u << (int)frac);
                    if ((insn & (1u << 17)) != 0)
                    {                        // fixed -> float
                        if (dbl) { setD(dd, d2u((double)(int)s[sm] / scale)); }
                        else { s[sd] = f2u((float)((int)s[sm] / scale)); }
                    }
                    else
                    {                                       // float -> fixed
                        if (dbl) { double v = u2d(getD(dm)) * scale; setD(dd, d2u(v)); }
                        else { float v = u2f(s[sm]) * (float)scale; s[sd] = f2u(v); }
                    }
                    return Stop.Running;
                }
                break;
            case 8:  // VCVT integer -> float
                if ((opc3 & 1) != 0)
                {
                    bool sgn = (insn & (1u << 7)) != 0; uint iv = s[sm];
                    double v = sgn ? (double)(int)iv : (double)iv;
                    if (dbl) setD(dd, d2u(v)); else s[sd] = f2u((float)v);
                    return Stop.Running;
                }
                break;
            case 12: case 13:
            {  // VCVT float -> integer (12: unsigned, 13: signed)
                double v = dbl ? u2d(getD(dm)) : (double)u2f(s[sm]);
                bool to_zero = (insn & (1u << 7)) != 0;
                if (!to_zero) v = Math.Round(v, MidpointRounding.ToEven); else v = Math.Truncate(v);
                uint outv;
                if (double.IsNaN(v)) outv = 0;
                else if (opc2 == 13) outv = v >= 2147483647.0 ? 0x7FFFFFFFu : (v <= -2147483648.0 ? 0x80000000u : unchecked((uint)(int)v));
                else outv = v <= 0 ? 0u : (v >= 4294967295.0 ? 0xFFFFFFFFu : unchecked((uint)v));
                s[sd] = outv; return Stop.Running;
            }
            default: break;
        }
        undef_note = "unsupported VFP extension instruction"; return Stop.Undefined;
    }
}
