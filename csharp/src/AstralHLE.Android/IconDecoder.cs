// Port of IconDecoder.kt: decodes normal PNGs and Apple's CgBI-optimised PNGs.
using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using Android.Graphics;

namespace AstralHLE.Android;

public static class IconDecoder
{
    public static Bitmap Decode(byte[] png)
    {
        bool isCgbi = png.Length > 40 && Encoding.Latin1.GetString(png, 0, 40).Contains("CgBI");
        if (!isCgbi)
        {
            var b = BitmapFactory.DecodeByteArray(png, 0, png.Length);
            if (b != null) return b;
        }
        try { return Cgbi(png); } catch { return null; }
    }

    public static Bitmap decode(byte[] png) => Decode(png);

    private static int Be32(byte[] b, int p) =>
        ((b[p] & 0xff) << 24) | ((b[p + 1] & 0xff) << 16) | ((b[p + 2] & 0xff) << 8) | (b[p + 3] & 0xff);

    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return (pa <= pb && pa <= pc) ? a : (pb <= pc ? b : c);
    }

    private static Bitmap Cgbi(byte[] b)
    {
        int pos = 8;
        int w = 0;
        int h = 0;
        var idat = new MemoryStream();
        while (pos + 8 <= b.Length)
        {
            int len = Be32(b, pos);
            string type = Encoding.ASCII.GetString(b, pos + 4, 4);
            if (type == "IHDR")
            {
                w = Be32(b, pos + 8); h = Be32(b, pos + 12);
                if (b[pos + 16] != 8 || b[pos + 17] != 6) return null;
            }
            if (type == "IDAT") idat.Write(b, pos + 8, len);
            if (type == "IEND") break;
            pos += 12 + len;
        }
        if (w <= 0 || h <= 0) return null;
        byte[] idatBytes = idat.ToArray();
        int stride = w * 4;
        var raw = new byte[(stride + 1) * h];
        // CgBI uses raw deflate: DeflateStream reads raw deflate streams.
        using (var inf = new DeflateStream(new MemoryStream(idatBytes), CompressionMode.Decompress))
        {
            int off = 0;
            while (off < raw.Length)
            {
                int n = inf.Read(raw, off, raw.Length - off);
                if (n <= 0) break;
                off += n;
            }
        }
        var outp = new byte[stride * h];
        for (int y = 0; y < h; y++)
        {
            int f = raw[y * (stride + 1)];
            int rs = y * (stride + 1) + 1;
            int os = y * stride;
            for (int x = 0; x < stride; x++)
            {
                int rv = raw[rs + x] & 0xff;
                int a = x >= 4 ? outp[os + x - 4] & 0xff : 0;
                int up = y > 0 ? outp[os - stride + x] & 0xff : 0;
                int c = (x >= 4 && y > 0) ? outp[os - stride + x - 4] & 0xff : 0;
                int v;
                switch (f)
                {
                    case 1: v = rv + a; break;
                    case 2: v = rv + up; break;
                    case 3: v = rv + ((a + up) >> 1); break;
                    case 4: v = rv + Paeth(a, up, c); break;
                    default: v = rv; break;
                }
                outp[os + x] = unchecked((byte)v);
            }
        }
        var px = new int[w * h];
        for (int i = 0; i < w * h; i++)
        {
            // CgBI stores BGRA with premultiplied alpha
            int bl = outp[i * 4] & 0xff;
            int g = outp[i * 4 + 1] & 0xff;
            int r = outp[i * 4 + 2] & 0xff;
            int a = outp[i * 4 + 3] & 0xff;
            int rr = (a >= 1 && a <= 254) ? Math.Min(255, r * 255 / a) : r;
            int gg = (a >= 1 && a <= 254) ? Math.Min(255, g * 255 / a) : g;
            int bb = (a >= 1 && a <= 254) ? Math.Min(255, bl * 255 / a) : bl;
            px[i] = unchecked((a << 24) | (rr << 16) | (gg << 8) | bb);
        }
        return Bitmap.CreateBitmap(px, w, h, Bitmap.Config.Argb8888);
    }
}
