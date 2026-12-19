// AstralHLE core (C#): image helpers, replaces stb_image.h and stb_image_write.h.
using System;
using System.IO;
using StbImageSharp;
using StbImageWriteSharp;

namespace AstralHLE;

public static class Png
{
    // stbi_write_png(path, w, h, 4, data, stride): data is RGBA, top row first.
    public static bool write(string path, byte[] data, int w, int h)
    {
        try
        {
            using (var fs = File.Create(path))
            {
                new ImageWriter().WritePng(data, w, h, StbImageWriteSharp.ColorComponents.RedGreenBlueAlpha, fs);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    // stbi_load_from_memory(..., 4): returns RGBA bytes or null; w/h are set on success.
    public static byte[] load(byte[] data, out int w, out int h)
    {
        w = 0; h = 0;
        try
        {
            ImageResult r = ImageResult.FromMemory(data, StbImageSharp.ColorComponents.RedGreenBlueAlpha);
            if (r == null || r.Data == null) return null;
            w = r.Width; h = r.Height;
            return r.Data;
        }
        catch
        {
            return null;
        }
    }
}
