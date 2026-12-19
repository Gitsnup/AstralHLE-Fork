// AstralHLE core (C#): PVRTC decompression (port of namespace pvrtc in gles.cpp).
// PowerVR Texture Compression (PVRTC 4bpp and 2bpp). Port of the reference decoder
// in Imagination Technologies' PowerVR SDK (PVRCore/texture/PVRTDecompress.cpp, MIT).
using System;
using System.Collections.Generic;

namespace AstralHLE;

public static unsafe class Pvrtc
{
    public struct Pixel32 { public byte r, g, b, a; }
    public struct Pixel128S { public int r, g, b, a; }
    public struct Word { public uint modulationData, colorData; }
    public sealed class WordIndices
    {
        public int[] P = new int[2], Q = new int[2], R = new int[2], S = new int[2];
    }

    private static Pixel32 getColorA(uint colorData)
    {
        Pixel32 c = default;
        if ((colorData & 0x8000) != 0)                 // opaque: RGB 554
        {
            c.r = (byte)((colorData & 0x7c00) >> 10);
            c.g = (byte)((colorData & 0x3e0) >> 5);
            c.b = (byte)((colorData & 0x1e) | ((colorData & 0x1e) >> 4));
            c.a = 0xf;
        }
        else                                           // transparent: ARGB 3443
        {
            c.r = (byte)(((colorData & 0xf00) >> 7) | ((colorData & 0xf00) >> 11));
            c.g = (byte)(((colorData & 0xf0) >> 3) | ((colorData & 0xf0) >> 7));
            c.b = (byte)(((colorData & 0xe) << 1) | ((colorData & 0xe) >> 2));
            c.a = (byte)((colorData & 0x7000) >> 11);
        }
        return c;
    }

    private static Pixel32 getColorB(uint colorData)
    {
        Pixel32 c = default;
        if ((colorData & 0x80000000u) != 0)            // opaque: RGB 555
        {
            c.r = (byte)((colorData & 0x7c000000) >> 26);
            c.g = (byte)((colorData & 0x3e00000) >> 21);
            c.b = (byte)((colorData & 0x1f0000) >> 16);
            c.a = 0xf;
        }
        else                                           // transparent: ARGB 3444
        {
            c.r = (byte)(((colorData & 0xf000000) >> 23) | ((colorData & 0xf000000) >> 27));
            c.g = (byte)(((colorData & 0xf00000) >> 19) | ((colorData & 0xf00000) >> 23));
            c.b = (byte)(((colorData & 0xf0000) >> 15) | ((colorData & 0xf0000) >> 19));
            c.a = (byte)((colorData & 0x70000000) >> 27);
        }
        return c;
    }

    // Bilinear upscale of the 2x2 word colors to the word's pixels.
    private static void interpolateColors(Pixel32 P, Pixel32 Q, Pixel32 R, Pixel32 S, Pixel128S* pPixel, int bpp)
    {
        uint wordWidth = bpp == 2 ? 8u : 4u, wordHeight = 4;
        Pixel128S hP = new Pixel128S { r = P.r, g = P.g, b = P.b, a = P.a };
        Pixel128S hQ = new Pixel128S { r = Q.r, g = Q.g, b = Q.b, a = Q.a };
        Pixel128S hR = new Pixel128S { r = R.r, g = R.g, b = R.b, a = R.a };
        Pixel128S hS = new Pixel128S { r = S.r, g = S.g, b = S.b, a = S.a };
        Pixel128S QminusP = new Pixel128S { r = hQ.r - hP.r, g = hQ.g - hP.g, b = hQ.b - hP.b, a = hQ.a - hP.a };
        Pixel128S SminusR = new Pixel128S { r = hS.r - hR.r, g = hS.g - hR.g, b = hS.b - hR.b, a = hS.a - hR.a };
        hP.r *= (int)wordWidth; hP.g *= (int)wordWidth; hP.b *= (int)wordWidth; hP.a *= (int)wordWidth;
        hR.r *= (int)wordWidth; hR.g *= (int)wordWidth; hR.b *= (int)wordWidth; hR.a *= (int)wordWidth;
        if (bpp == 2)
        {
            for (uint x = 0; x < wordWidth; x++)
            {
                Pixel128S result = new Pixel128S { r = 4 * hP.r, g = 4 * hP.g, b = 4 * hP.b, a = 4 * hP.a };
                Pixel128S dY = new Pixel128S { r = hR.r - hP.r, g = hR.g - hP.g, b = hR.b - hP.b, a = hR.a - hP.a };
                for (uint y = 0; y < wordHeight; y++)
                {
                    pPixel[y * wordWidth + x].r = (result.r >> 7) + (result.r >> 2);
                    pPixel[y * wordWidth + x].g = (result.g >> 7) + (result.g >> 2);
                    pPixel[y * wordWidth + x].b = (result.b >> 7) + (result.b >> 2);
                    pPixel[y * wordWidth + x].a = (result.a >> 5) + (result.a >> 1);
                    result.r += dY.r; result.g += dY.g; result.b += dY.b; result.a += dY.a;
                }
                hP.r += QminusP.r; hP.g += QminusP.g; hP.b += QminusP.b; hP.a += QminusP.a;
                hR.r += SminusR.r; hR.g += SminusR.g; hR.b += SminusR.b; hR.a += SminusR.a;
            }
        }
        else
        {
            for (uint y = 0; y < wordHeight; y++)
            {
                Pixel128S result = new Pixel128S { r = 4 * hP.r, g = 4 * hP.g, b = 4 * hP.b, a = 4 * hP.a };
                Pixel128S dY = new Pixel128S { r = hR.r - hP.r, g = hR.g - hP.g, b = hR.b - hP.b, a = hR.a - hP.a };
                for (uint x = 0; x < wordWidth; x++)
                {
                    pPixel[y * wordWidth + x].r = (result.r >> 6) + (result.r >> 1);
                    pPixel[y * wordWidth + x].g = (result.g >> 6) + (result.g >> 1);
                    pPixel[y * wordWidth + x].b = (result.b >> 6) + (result.b >> 1);
                    pPixel[y * wordWidth + x].a = (result.a >> 4) + (result.a);
                    result.r += dY.r; result.g += dY.g; result.b += dY.b; result.a += dY.a;
                }
                hP.r += QminusP.r; hP.g += QminusP.g; hP.b += QminusP.b; hP.a += QminusP.a;
                hR.r += SminusR.r; hR.g += SminusR.g; hR.b += SminusR.b; hR.a += SminusR.a;
            }
        }
    }

    private static void unpackModulations(Word word, int offsetX, int offsetY,
                                          int[,] modulationValues, int[,] modulationModes, int bpp)
    {
        uint WordModMode = word.colorData & 0x1;
        uint ModulationBits = word.modulationData;
        if (bpp == 2)
        {
            if (WordModMode != 0)
            {
                if ((ModulationBits & 0x1) != 0)
                {
                    if ((ModulationBits & (0x1u << 20)) != 0) WordModMode = 3;
                    else WordModMode = 2;
                    if ((ModulationBits & (0x1u << 21)) != 0) ModulationBits |= (0x1u << 20);
                    else ModulationBits &= ~(0x1u << 20);
                }
                if ((ModulationBits & 0x2) != 0) ModulationBits |= 0x1;
                else ModulationBits &= ~0x1u;
                for (byte y = 0; y < 4; y++)
                {
                    for (byte x = 0; x < 8; x++)
                    {
                        modulationModes[x + offsetX, y + offsetY] = (int)WordModMode;
                        if (((x ^ y) & 1) == 0)
                        {
                            modulationValues[x + offsetX, y + offsetY] = (int)(ModulationBits & 3);
                            ModulationBits >>= 2;
                        }
                    }
                }
            }
            else
            {
                for (byte y = 0; y < 4; y++)
                {
                    for (byte x = 0; x < 8; x++)
                    {
                        modulationModes[x + offsetX, y + offsetY] = (int)WordModMode;
                        if ((ModulationBits & 1) != 0) modulationValues[x + offsetX, y + offsetY] = 0x3;
                        else modulationValues[x + offsetX, y + offsetY] = 0x0;
                        ModulationBits >>= 1;
                    }
                }
            }
        }
        else
        {
            if (WordModMode != 0)
            {
                for (byte y = 0; y < 4; y++)
                {
                    for (byte x = 0; x < 4; x++)
                    {
                        int v = (int)(ModulationBits & 3);
                        if (v == 1) v = 4;
                        else if (v == 2) v = 14;     // +10 marks a punch-through alpha pixel
                        else if (v == 3) v = 8;
                        modulationValues[y + offsetY, x + offsetX] = v;
                        ModulationBits >>= 2;
                    }
                }
            }
            else
            {
                for (byte y = 0; y < 4; y++)
                {
                    for (byte x = 0; x < 4; x++)
                    {
                        int v = (int)(ModulationBits & 3);
                        v *= 3;
                        if (v > 3) v -= 1;
                        modulationValues[y + offsetY, x + offsetX] = v;
                        ModulationBits >>= 2;
                    }
                }
            }
        }
    }

    private static readonly int[] RepVals0 = { 0, 3, 5, 8 };

    private static int getModulationValues(int[,] modulationValues, int[,] modulationModes,
                                           uint xPos, uint yPos, int bpp)
    {
        if (bpp == 2)
        {
            if (modulationModes[xPos, yPos] == 0) return RepVals0[modulationValues[xPos, yPos]];
            if (((xPos ^ yPos) & 1) == 0) return RepVals0[modulationValues[xPos, yPos]];
            else if (modulationModes[xPos, yPos] == 1)
                return (RepVals0[modulationValues[xPos, yPos - 1]] + RepVals0[modulationValues[xPos, yPos + 1]] +
                        RepVals0[modulationValues[xPos - 1, yPos]] + RepVals0[modulationValues[xPos + 1, yPos]] + 2) / 4;
            else if (modulationModes[xPos, yPos] == 2)
                return (RepVals0[modulationValues[xPos - 1, yPos]] + RepVals0[modulationValues[xPos + 1, yPos]] + 1) / 2;
            else
                return (RepVals0[modulationValues[xPos, yPos - 1]] + RepVals0[modulationValues[xPos, yPos + 1]] + 1) / 2;
        }
        if (bpp == 4) return modulationValues[xPos, yPos];
        return 0;
    }

    private static void pvrtcGetDecompressedPixels(Word P, Word Q, Word R, Word S,
                                                   Pixel32* pColorData, int bpp)
    {
        int[,] modulationValues = new int[16, 8];
        int[,] modulationModes = new int[16, 8];
        Pixel128S* upscaledColorA = stackalloc Pixel128S[32];
        Pixel128S* upscaledColorB = stackalloc Pixel128S[32];
        uint wordWidth = 4, wordHeight = 4;
        if (bpp == 2) wordWidth = 8;
        unpackModulations(P, 0, 0, modulationValues, modulationModes, bpp);
        unpackModulations(Q, (int)wordWidth, 0, modulationValues, modulationModes, bpp);
        unpackModulations(R, 0, (int)wordHeight, modulationValues, modulationModes, bpp);
        unpackModulations(S, (int)wordWidth, (int)wordHeight, modulationValues, modulationModes, bpp);
        interpolateColors(getColorA(P.colorData), getColorA(Q.colorData), getColorA(R.colorData), getColorA(S.colorData), upscaledColorA, bpp);
        interpolateColors(getColorB(P.colorData), getColorB(Q.colorData), getColorB(R.colorData), getColorB(S.colorData), upscaledColorB, bpp);
        for (uint y = 0; y < wordHeight; y++)
        {
            for (uint x = 0; x < wordWidth; x++)
            {
                int mod = getModulationValues(modulationValues, modulationModes, x + wordWidth / 2, y + wordHeight / 2, bpp);
                bool punchthroughAlpha = false;
                if (mod > 10) { punchthroughAlpha = true; mod -= 10; }
                Pixel128S result = default;
                result.r = (upscaledColorA[y * wordWidth + x].r * (8 - mod) + upscaledColorB[y * wordWidth + x].r * mod) / 8;
                result.g = (upscaledColorA[y * wordWidth + x].g * (8 - mod) + upscaledColorB[y * wordWidth + x].g * mod) / 8;
                result.b = (upscaledColorA[y * wordWidth + x].b * (8 - mod) + upscaledColorB[y * wordWidth + x].b * mod) / 8;
                if (punchthroughAlpha) result.a = 0;
                else result.a = (upscaledColorA[y * wordWidth + x].a * (8 - mod) + upscaledColorB[y * wordWidth + x].a * mod) / 8;
                if (bpp == 2)
                {
                    pColorData[y * wordWidth + x].r = unchecked((byte)result.r);
                    pColorData[y * wordWidth + x].g = unchecked((byte)result.g);
                    pColorData[y * wordWidth + x].b = unchecked((byte)result.b);
                    pColorData[y * wordWidth + x].a = unchecked((byte)result.a);
                }
                else
                {
                    pColorData[y + x * wordHeight].r = unchecked((byte)result.r);
                    pColorData[y + x * wordHeight].g = unchecked((byte)result.g);
                    pColorData[y + x * wordHeight].b = unchecked((byte)result.b);
                    pColorData[y + x * wordHeight].a = unchecked((byte)result.a);
                }
            }
        }
    }

    private static uint wrapWordIndex(uint numWords, int word)
    {
        return (uint)((word + (int)numWords) % (int)numWords);
    }

    private static uint TwiddleUV(uint XSize, uint YSize, uint XPos, uint YPos)
    {
        uint MinDimension = XSize, MaxValue = YPos, Twiddled = 0, SrcBitPos = 1, DstBitPos = 1;
        int ShiftCount = 0;
        if (YSize < XSize) { MinDimension = YSize; MaxValue = XPos; }
        while (SrcBitPos < MinDimension)
        {
            if ((YPos & SrcBitPos) != 0) Twiddled |= DstBitPos;
            if ((XPos & SrcBitPos) != 0) Twiddled |= (DstBitPos << 1);
            SrcBitPos <<= 1;
            DstBitPos <<= 2;
            ShiftCount += 1;
        }
        MaxValue >>= ShiftCount;
        Twiddled |= (MaxValue << (2 * ShiftCount));
        return Twiddled;
    }

    private static void mapDecompressedData(Pixel32* pOutput, uint width, Pixel32* pWord, WordIndices words, int bpp)
    {
        uint wordWidth = 4, wordHeight = 4;
        if (bpp == 2) wordWidth = 8;
        for (uint y = 0; y < wordHeight / 2; y++)
        {
            for (uint x = 0; x < wordWidth / 2; x++)
            {
                pOutput[(((uint)words.P[1] * wordHeight + y + wordHeight / 2) * width + (uint)words.P[0] * wordWidth + x + wordWidth / 2)] = pWord[y * wordWidth + x];
                pOutput[(((uint)words.Q[1] * wordHeight + y + wordHeight / 2) * width + (uint)words.Q[0] * wordWidth + x)] = pWord[y * wordWidth + x + wordWidth / 2];
                pOutput[(((uint)words.R[1] * wordHeight + y) * width + (uint)words.R[0] * wordWidth + x + wordWidth / 2)] = pWord[(y + wordHeight / 2) * wordWidth + x];
                pOutput[(((uint)words.S[1] * wordHeight + y) * width + (uint)words.S[0] * wordWidth + x)] = pWord[(y + wordHeight / 2) * wordWidth + x + wordWidth / 2];
            }
        }
    }

    private static bool isPowerOf2(uint v) { return v != 0 && ((v & (v - 1)) == 0); }

    // Decode one PVRTC surface. Returns RGBA8888 pixels (0xAARRGGBB) row by row,
    // or an empty list if the size is not valid for PVRTC.
    public static List<uint> decompress(byte[] src, uint width, uint height, bool two_bit)
    {
        int bpp = two_bit ? 2 : 4;
        uint wordWidth = two_bit ? 8u : 4u, wordHeight = 4;
        List<uint> empty = new List<uint>();
        if (src == null || width < wordWidth || height < wordHeight || !isPowerOf2(width) || !isPowerOf2(height) ||
            (width % wordWidth) != 0 || (height % wordHeight) != 0)
            return empty;
        uint numXWords = width / wordWidth, numYWords = height / wordHeight;
        int npix = (int)(width * height);
        Pixel32[] pixels = new Pixel32[npix];
        Pixel32[] wordPixels = new Pixel32[(int)(wordWidth * wordHeight)];
        fixed (byte* sp = src)
        fixed (Pixel32* pp = pixels)
        fixed (Pixel32* wp = wordPixels)
        {
            uint* words32 = (uint*)sp;
            for (int wy = -1; wy < (int)numYWords - 1; wy++)
            {
                for (int wx = -1; wx < (int)numXWords - 1; wx++)
                {
                    WordIndices idx = new WordIndices();
                    idx.P[0] = (int)wrapWordIndex(numXWords, wx);     idx.P[1] = (int)wrapWordIndex(numYWords, wy);
                    idx.Q[0] = (int)wrapWordIndex(numXWords, wx + 1); idx.Q[1] = (int)wrapWordIndex(numYWords, wy);
                    idx.R[0] = (int)wrapWordIndex(numXWords, wx);     idx.R[1] = (int)wrapWordIndex(numYWords, wy + 1);
                    idx.S[0] = (int)wrapWordIndex(numXWords, wx + 1); idx.S[1] = (int)wrapWordIndex(numYWords, wy + 1);
                    uint[] off = {
                        TwiddleUV(numXWords, numYWords, (uint)idx.P[0], (uint)idx.P[1]) * 2,
                        TwiddleUV(numXWords, numYWords, (uint)idx.Q[0], (uint)idx.Q[1]) * 2,
                        TwiddleUV(numXWords, numYWords, (uint)idx.R[0], (uint)idx.R[1]) * 2,
                        TwiddleUV(numXWords, numYWords, (uint)idx.S[0], (uint)idx.S[1]) * 2,
                    };
                    Word P = new Word { modulationData = words32[off[0]], colorData = words32[off[0] + 1] };
                    Word Q = new Word { modulationData = words32[off[1]], colorData = words32[off[1] + 1] };
                    Word R = new Word { modulationData = words32[off[2]], colorData = words32[off[2] + 1] };
                    Word S = new Word { modulationData = words32[off[3]], colorData = words32[off[3] + 1] };
                    pvrtcGetDecompressedPixels(P, Q, R, S, wp, bpp);
                    mapDecompressedData(pp, width, wp, idx, bpp);
                }
            }
        }
        List<uint> outList = new List<uint>(npix);
        for (int i = 0; i < npix; i++)
            outList.Add(((uint)pixels[i].a << 24) | ((uint)pixels[i].r << 16) | ((uint)pixels[i].g << 8) | pixels[i].b);
        return outList;
    }
}
