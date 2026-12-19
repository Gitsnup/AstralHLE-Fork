// AstralHLE core (C#): paged guest memory (32-bit address space).
// Port of app/src/main/cpp/mem.h.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace AstralHLE;

// Watch globals shared by the memory and the CPU (ASTRAL_WWATCH / state watch).
public static unsafe class G
{
    // per-game state variable watch (set by the CLI; drained into Core.log)
    public static uint g_watch_addr = 0;
    public static StringBuilder g_watch_log = null;
    // ASTRAL_WWATCH=addr prints the pc of each write that touches that address.
    public static uint g_ww_addr = 0;
    public static uint g_ww_val = 0;      // ASTRAL_WVAL=value: report each write of that word
    public static bool g_ww_active = false;
    public static uint* g_ww_pc = null;

    private static readonly uint[] seen = new uint[48];
    private static int k = 0;

    public static void ww_hit(uint a, uint v, uint n)
    {
        if (g_ww_addr != 0) { if (a > g_ww_addr || g_ww_addr >= a + n) return; }
        else if (g_ww_val == 0 || v != g_ww_val) return;
        uint pc = g_ww_pc != null ? *g_ww_pc : 0;
        for (int i = 0; i < k; i++) if (seen[i] == pc) return;
        if (k < 48) seen[k++] = pc;
        uint lr = g_ww_pc != null ? g_ww_pc[-1] : 0;
        Console.Error.Write($"WW write 0x{a:x} = 0x{v:x} ({n} bytes) pc=0x{pc:x} lr=0x{lr:x}\n");
    }
}

public sealed unsafe class Memory : IDisposable
{
    private const int kTlb = 128;
    private readonly byte*[] l1_ = new byte*[1 << 20];
    private readonly List<IntPtr> pages_ = new List<IntPtr>();
    private readonly List<Range> auto_ = new List<Range>();
    private readonly uint[] tlb_tag_ = new uint[kTlb];
    private readonly byte*[] tlb_ptr_ = new byte*[kTlb];
    private uint cache_idx_ = 0xFFFFFFFFu;
    private byte* cache_ptr_ = null;

    public bool fault = false;
    public uint fault_addr = 0;
    public bool fault_write = false;

    private struct Range { public uint lo, hi; }

    public Memory() { }

    public void Dispose()
    {
        foreach (IntPtr p in pages_) NativeMemory.Free((void*)p);
        pages_.Clear();
        Array.Clear(l1_, 0, l1_.Length);
        Array.Clear(tlb_tag_, 0, tlb_tag_.Length);
        Array.Clear(tlb_ptr_, 0, tlb_ptr_.Length);
        cache_idx_ = 0xFFFFFFFFu;
        cache_ptr_ = null;
    }

    // Pages inside these ranges are created on first touch (stack, heap, mmap area).
    public void add_auto(uint lo, uint hi) { auto_.Add(new Range { lo = lo, hi = hi }); }

    public void map(uint addr, uint size)
    {
        if (size == 0) return;
        uint first = addr >> 12, last = (uint)(((ulong)addr + size - 1) >> 12);
        for (uint i = first; i <= last; i++) make(i);
    }
    public bool mapped(uint addr) { return l1_[addr >> 12] != null; }

    private byte* make(uint idx)
    {
        byte* p = l1_[idx];
        if (p == null)
        {
            p = (byte*)NativeMemory.AllocZeroed((nuint)4096);
            l1_[idx] = p;
            pages_.Add((IntPtr)p);
        }
        return p;
    }

    private bool in_auto(uint a)
    {
        for (int i = 0; i < auto_.Count; i++) if (a >= auto_[i].lo && a < auto_[i].hi) return true;
        return false;
    }

    private byte* pg(uint a, bool write)
    {
        uint idx = a >> 12;
        if (idx == cache_idx_) return cache_ptr_;
        int slot = (int)(idx & (kTlb - 1));
        byte* p = tlb_ptr_[slot];
        if (p != null && tlb_tag_[slot] == idx) { cache_idx_ = idx; cache_ptr_ = p; return p; }
        p = l1_[idx];
        if (p == null)
        {
            if (!in_auto(a))
            {
                if (!fault) { fault = true; fault_addr = a; fault_write = write; }
                return null;
            }
            p = make(idx);
        }
        tlb_tag_[slot] = idx; tlb_ptr_[slot] = p;
        cache_idx_ = idx; cache_ptr_ = p;
        return p;
    }

    public byte read8(uint a)
    {
        byte* p = pg(a, false);
        return p != null ? p[a & 0xfff] : (byte)0;
    }
    public ushort read16(uint a)
    {
        if ((a & 0xfff) <= 0xffe)
        {
            byte* p = pg(a, false);
            if (p == null) return 0;
            uint o = a & 0xfff;
            return (ushort)(p[o] | (p[o + 1] << 8));
        }
        return (ushort)(read8(a) | (read8(a + 1) << 8));
    }
    public uint read32(uint a)
    {
        if ((a & 0xfff) <= 0xffc)
        {
            byte* p = pg(a, false);
            if (p == null) return 0;
            uint o = a & 0xfff;
            return (uint)(p[o] | (p[o + 1] << 8) | (p[o + 2] << 16) | (p[o + 3] << 24));
        }
        return (uint)(read8(a) | (read8(a + 1) << 8) | (read8(a + 2) << 16) | ((uint)read8(a + 3) << 24));
    }
    public void write8(uint a, byte v)
    {
        if (G.g_ww_active) G.ww_hit(a, v, 1);
        byte* p = pg(a, true);
        if (p != null) p[a & 0xfff] = v;
    }
    public void write16(uint a, ushort v)
    {
        if (G.g_ww_active) G.ww_hit(a, v, 2);
        if ((a & 0xfff) <= 0xffe)
        {
            byte* p = pg(a, true);
            if (p != null)
            {
                uint o = a & 0xfff;
                p[o] = (byte)v; p[o + 1] = (byte)(v >> 8);
            }
            return;
        }
        write8(a, (byte)(v & 0xff)); write8(a + 1, (byte)(v >> 8));
    }
    public void write32(uint a, uint v)
    {
        if (G.g_ww_active) G.ww_hit(a, v, 4);
        if ((a & 0xfff) <= 0xffc)
        {
            byte* p = pg(a, true);
            if (p != null)
            {
                if (G.g_watch_addr != 0 && a == G.g_watch_addr && G.g_watch_log != null)
                    G.g_watch_log.Append($"\n[state] write32 0x{a:x} = {v}");
                uint o = a & 0xfff;
                p[o] = (byte)v; p[o + 1] = (byte)(v >> 8); p[o + 2] = (byte)(v >> 16); p[o + 3] = (byte)(v >> 24);
            }
            return;
        }
        for (int i = 0; i < 4; i++) write8(a + (uint)i, (byte)((v >> (8 * i)) & 0xff));
    }

    // Bulk helpers used by the loader and the HLE layer (create pages as needed).
    public void write_bytes(uint a, byte[] data, int n = -1)
    {
        if (n < 0) n = data.Length;
        fixed (byte* p = data) write_bytes(a, p, n);
    }
    public void write_bytes(uint a, byte[] data, int offset, int n)
    {
        fixed (byte* p = data) write_bytes(a, p + offset, n);
    }
    public void write_bytes(uint a, void* data, int n)
    {
        if (G.g_ww_addr != 0 && G.g_ww_addr >= a && (ulong)G.g_ww_addr < (ulong)a + (ulong)n) G.ww_hit(a, 0, (uint)n);
        else if (G.g_ww_active) for (int i = 0; i + 4 <= n; i++) G.ww_hit(a + (uint)i, ((uint*)((byte*)data + i))[0], 4);
        byte* s = (byte*)data;
        while (n > 0)
        {
            uint off = a & 0xfff; int chunk = Math.Min(n, 4096 - (int)off);
            byte* p = make(a >> 12);
            Buffer.MemoryCopy(s, p + off, 4096 - off, chunk);
            a += (uint)chunk; s += chunk; n -= chunk;
        }
    }
    public void read_bytes(uint a, byte[] outBuf, int n)
    {
        fixed (byte* p = outBuf) read_bytes(a, p, n);
    }
    public void read_bytes(uint a, byte[] outBuf, int offset, int n)
    {
        fixed (byte* p = outBuf) read_bytes(a, p + offset, n);
    }
    public void read_bytes(uint a, void* outPtr, int n)
    {
        byte* d = (byte*)outPtr;
        for (int i = 0; i < n; i++) d[i] = read8(a + (uint)i);
    }
    public void fill(uint a, byte v, int n)
    {
        for (int i = 0; i < n; i++) write8(a + (uint)i, v);
    }
    public string cstring(uint a, int max = 4096)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < max; i++)
        {
            byte c = read8(a + (uint)i);
            if (c == 0) break;
            sb.Append((char)c);
        }
        return sb.ToString();
    }
}
