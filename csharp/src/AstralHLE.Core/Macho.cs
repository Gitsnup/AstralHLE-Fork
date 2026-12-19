// AstralHLE core (C#): Mach-O (32-bit ARM) parser.
// Port of app/src/main/cpp/macho.h and macho.cpp.
using System;
using System.Collections.Generic;
using System.Text;

namespace AstralHLE;

public sealed class Segment
{
    public string name = "";
    public uint vmaddr = 0, vmsize = 0, fileoff = 0, filesize = 0, initprot = 0;
}

public sealed class Section
{
    public string seg = "", name = "";
    public uint addr = 0, size = 0, offset = 0, flags = 0, reserved1 = 0, reserved2 = 0;
    public uint reloff = 0, nreloc = 0;
    public uint type() { return flags & 0xff; }
}

public sealed class Sym
{
    public string name = "";
    public byte type = 0, sect = 0;
    public ushort desc = 0;
    public uint value = 0;
}

public sealed class ExtReloc
{
    public uint addr = 0, symnum = 0;
    public bool ext = false;
    public int length = 0;
}

public sealed class MachInfo
{
    public bool ok = false;
    public string error = "";
    public bool fat = false;
    public uint cputype = 0, cpusubtype = 0, filetype = 0, flags = 0, minos = 0;
    public uint slice_off = 0, slice_size = 0;
    public List<Segment> segs = new List<Segment>();
    public List<Section> secs = new List<Section>();
    public List<string> dylibs = new List<string>();
    public List<Sym> syms = new List<Sym>();
    public List<uint> indirect = new List<uint>();
    public List<ExtReloc> extrels = new List<ExtReloc>();
    public bool has_unixthread = false; public uint entry_pc = 0; public bool entry_thumb = false;
    public bool has_crypt = false; public uint cryptid = 0;
    public bool has_dyld_info = false;
    public uint first_writable = 0;

    public string arch_name()
    {
        if (cputype == 0x0100000c) return "arm64";
        if (cputype != 12) return "unknown cpu type " + cputype;
        switch (cpusubtype & 0xff)
        {
            case 3: return "armv4t?"; case 5: return "armv4t"; case 6: return "armv6"; case 7: return "armv5tej";
            case 8: return "xscale"; case 9: return "armv7"; case 10: return "armv7f"; case 11: return "armv7s"; case 12: return "armv7k";
            default: return "arm (subtype " + cpusubtype + ")";
        }
    }

    private static uint rd32(byte[] f, long o)
    {
        if (o + 4 > f.Length) return 0;
        return (uint)(f[o] | (f[o + 1] << 8) | (f[o + 2] << 16) | ((uint)f[o + 3] << 24));
    }
    private static uint rd32be(byte[] f, long o)
    {
        if (o + 4 > f.Length) return 0;
        return ((uint)f[o] << 24) | ((uint)f[o + 1] << 16) | ((uint)f[o + 2] << 8) | (uint)f[o + 3];
    }
    private static string fixed_str(byte[] f, long o, long n)
    {
        var sb = new StringBuilder();
        for (long i = 0; i < n && o + i < f.Length && f[o + i] != 0; i++) sb.Append((char)f[o + i]);
        return sb.ToString();
    }

    public static bool parse_macho(byte[] f, MachInfo m)
    {
        // m = MachInfo();
        m.ok = false; m.error = ""; m.fat = false;
        m.cputype = 0; m.cpusubtype = 0; m.filetype = 0; m.flags = 0; m.minos = 0;
        m.slice_off = 0; m.slice_size = 0;
        m.segs.Clear(); m.secs.Clear(); m.dylibs.Clear(); m.syms.Clear(); m.indirect.Clear(); m.extrels.Clear();
        m.has_unixthread = false; m.entry_pc = 0; m.entry_thumb = false;
        m.has_crypt = false; m.cryptid = 0;
        m.has_dyld_info = false;
        m.first_writable = 0;
        if (f.Length < 28) { m.error = "file too small"; return false; }
        long @base = 0;
        if (rd32be(f, 0) == 0xcafebabe)
        {
            m.fat = true;
            uint n = rd32be(f, 4); int best = -1; uint bestsub = 0;
            for (uint i = 0; i < n && i < 16; i++)
            {
                long e = 8 + i * 20;
                uint ct = rd32be(f, e), cs = rd32be(f, e + 4) & 0xff;
                if (ct != 12) continue;
                // prefer the oldest ARM slice (the one this core can run)
                if (best < 0 || cs < bestsub) { best = (int)i; bestsub = cs; }
            }
            if (best < 0) { m.error = "fat binary has no 32-bit ARM slice"; return false; }
            long e2 = 8 + best * 20;
            @base = rd32be(f, e2 + 8); m.slice_off = (uint)@base; m.slice_size = rd32be(f, e2 + 12);
        }
        else m.slice_size = (uint)f.Length;
        uint magic = rd32(f, @base);
        if (magic == 0xfeedfacf) { m.cputype = rd32(f, @base + 4); m.error = "64-bit Mach-O (arm64): too new for this core"; return false; }
        if (magic != 0xfeedface) { m.error = "not a Mach-O file"; return false; }
        m.cputype = rd32(f, @base + 4); m.cpusubtype = rd32(f, @base + 8); m.filetype = rd32(f, @base + 12);
        uint ncmds = rd32(f, @base + 16); m.flags = rd32(f, @base + 24);
        long off = @base + 28;
        uint symoff = 0, nsyms = 0, stroff = 0, strsize = 0, indoff = 0, nind = 0, extoff = 0, next = 0;
        for (uint i = 0; i < ncmds; i++)
        {
            if (off + 8 > f.Length) break;
            uint cmd = rd32(f, off), sz = rd32(f, off + 4);
            if (sz < 8) break;
            switch (cmd)
            {
                case 0x1:
                {
                    Segment s = new Segment(); s.name = fixed_str(f, off + 8, 16);
                    s.vmaddr = rd32(f, off + 24); s.vmsize = rd32(f, off + 28); s.fileoff = rd32(f, off + 32); s.filesize = rd32(f, off + 36); s.initprot = rd32(f, off + 44);
                    uint nsec = rd32(f, off + 48);
                    for (uint k = 0; k < nsec; k++)
                    {
                        long so = off + 56 + k * 68; Section sec = new Section();
                        sec.name = fixed_str(f, so, 16); sec.seg = fixed_str(f, so + 16, 16);
                        sec.addr = rd32(f, so + 32); sec.size = rd32(f, so + 36); sec.offset = rd32(f, so + 40);
                        sec.flags = rd32(f, so + 56); sec.reserved1 = rd32(f, so + 60); sec.reserved2 = rd32(f, so + 64);
                        sec.reloff = rd32(f, so + 48); sec.nreloc = rd32(f, so + 52);
                        m.secs.Add(sec);
                    }
                    if ((s.initprot & 2) != 0 && m.first_writable == 0) m.first_writable = s.vmaddr;
                    m.segs.Add(s); break;
                }
                case 0x2: symoff = rd32(f, off + 8); nsyms = rd32(f, off + 12); stroff = rd32(f, off + 16); strsize = rd32(f, off + 20); break;
                case 0xB: indoff = rd32(f, off + 56); nind = rd32(f, off + 60); extoff = rd32(f, off + 64); next = rd32(f, off + 68); break;
                case 0xC: case 0x80000018: case 0x8000001F:
                {
                    uint no = rd32(f, off + 8); m.dylibs.Add(fixed_str(f, off + no, sz - no)); break;
                }
                case 0x21: m.has_crypt = true; m.cryptid = rd32(f, off + 16); break;
                case 0x25: m.minos = rd32(f, off + 8); break;
                case 0x22: case 0x80000022: m.has_dyld_info = true; break;
                case 0x5: m.has_unixthread = true; m.entry_pc = rd32(f, off + 16 + 15 * 4); m.entry_thumb = (rd32(f, off + 16 + 16 * 4) & 0x20) != 0; break;
                default: break;
            }
            off += sz;
        }
        for (uint i = 0; i < nsyms; i++)
        {
            long e = @base + symoff + (long)i * 12; Sym s = new Sym();
            uint strx = rd32(f, e); s.type = f[e + 4]; s.sect = f[e + 5]; s.desc = (ushort)(f[e + 6] | (f[e + 7] << 8)); s.value = rd32(f, e + 8);
            s.name = (strx != 0 && (ulong)stroff + strx < (ulong)f.Length + (ulong)@base) ? fixed_str(f, @base + stroff + strx, 512) : "";
            m.syms.Add(s);
        }
        // (void)strsize;
        for (uint i = 0; i < nind; i++) m.indirect.Add(rd32(f, @base + indoff + (long)i * 4));
        for (uint i = 0; i < next; i++)
        {
            long e = @base + extoff + (long)i * 8; ExtReloc r = new ExtReloc();
            r.addr = rd32(f, e); uint info = rd32(f, e + 4);
            r.symnum = info & 0xFFFFFF; r.length = (int)((info >> 25) & 3); r.ext = ((info >> 27) & 1) != 0;
            m.extrels.Add(r);
        }
        m.ok = true; return true;
    }
}
