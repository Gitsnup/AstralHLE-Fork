// Port of core-tests/cpu_test.cpp: ARM and Thumb interpreter checks.
using System;
using System.Collections.Generic;
using AstralHLE;

public static class CpuTest
{
    private static byte[] le_bytes(uint[] w)
    {
        byte[] b = new byte[w.Length * 4];
        for (int i = 0; i < w.Length; i++)
        {
            b[i * 4] = (byte)w[i];
            b[i * 4 + 1] = (byte)(w[i] >> 8);
            b[i * 4 + 2] = (byte)(w[i] >> 16);
            b[i * 4 + 3] = (byte)(w[i] >> 24);
        }
        return b;
    }

    private static byte[] le_bytes(ushort[] w)
    {
        byte[] b = new byte[w.Length * 2];
        for (int i = 0; i < w.Length; i++)
        {
            b[i * 2] = (byte)w[i];
            b[i * 2 + 1] = (byte)(w[i] >> 8);
        }
        return b;
    }

    public static int Run()
    {
        var m = new Memory(); Cpu c = new Cpu(); c.mem = m;
        // ARM: r0 = sum 1..10
        uint[] prog = { 0xE3A00000, 0xE3A0100A, 0xE0800001, 0xE2511001, 0x1AFFFFFC, 0xE12FFF1E };
        m.write_bytes(0x1000, le_bytes(prog));
        c.r[15] = 0x1000; c.r[14] = Const.RET_SENTINEL;
        Stop s = c.run(1000);
        Console.WriteLine($"ARM: stop={(int)s} r0={c.r[0]} (expect 55)");
        // Thumb: same loop
        ushort[] t = { 0x2000, 0x210A, 0x1840, 0x3901, 0xD1FC, 0x4770 };
        m.write_bytes(0x2000, le_bytes(t));
        Cpu d = new Cpu(); d.mem = m; d.thumb = true; d.r[15] = 0x2000; d.r[14] = Const.RET_SENTINEL;
        s = d.run(1000);
        Console.WriteLine($"Thumb: stop={(int)s} r0={d.r[0]} (expect 55)");
        // ARM: ldm/stm, mul, shifts, flags: r0=(5*7)<<2 >>1 via mov with shifts; push/pop r4,r5
        uint[] p2 = { 0xE3A04005, 0xE3A05007, 0xE92D0030, 0xE3A04000, 0xE3A05000, 0xE8BD0030, 0xE0000594, 0xE1A00100, 0xE1A000C0, 0xE12FFF1E };
        // mov r4,#5; mov r5,#7; stmfd sp!,{r4,r5}; mov r4,#0; mov r5,#0; ldmfd sp!,{r4,r5}; mul r0,r4,r5; mov r0,r0,lsl#2; mov r0,r0,asr#1; bx lr
        Cpu e = new Cpu(); e.mem = m; m.map(0x100000, 0x1000); e.r[13] = 0x100800; m.write_bytes(0x3000, le_bytes(p2));
        e.r[15] = 0x3000; e.r[14] = Const.RET_SENTINEL; s = e.run(1000);
        Console.WriteLine($"ARM2: stop={(int)s} r0={e.r[0]} (expect 70)");
        return 0;
    }
}
