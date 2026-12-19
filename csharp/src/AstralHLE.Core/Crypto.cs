// AstralHLE core (C#): SHA-1 and AES, which old games reach through CommonCrypto.
// Angry Birds encrypts its Lua scripts with CCCrypt, so these must be real.
// Port of app/src/main/cpp/crypto.cpp + crypto.h.
using System;

namespace AstralHLE;

public static class Crypto
{
    private static uint rotl32(uint v, int n) { return (v << n) | (v >> (32 - n)); }

    // ---- SHA-1
    private static void sha1_block(uint[] h, byte[] p, int o)
    {
        uint[] w = new uint[80];
        for (int i = 0; i < 16; i++)
            w[i] = ((uint)p[o + i * 4] << 24) | ((uint)p[o + i * 4 + 1] << 16) | ((uint)p[o + i * 4 + 2] << 8) | p[o + i * 4 + 3];
        for (int i = 16; i < 80; i++) w[i] = rotl32(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1);
        uint a = h[0], b = h[1], c = h[2], d = h[3], e = h[4];
        for (int i = 0; i < 80; i++)
        {
            uint f, k;
            if (i < 20) { f = (b & c) | (~b & d); k = 0x5A827999u; }
            else if (i < 40) { f = b ^ c ^ d; k = 0x6ED9EBA1u; }
            else if (i < 60) { f = (b & c) | (b & d) | (c & d); k = 0x8F1BBCDCu; }
            else { f = b ^ c ^ d; k = 0xCA62C1D6u; }
            uint t = rotl32(a, 5) + f + e + k + w[i];
            e = d; d = c; c = rotl32(b, 30); b = a; a = t;
        }
        h[0] += a; h[1] += b; h[2] += c; h[3] += d; h[4] += e;
    }

    public static void sha1(byte[] data, int len, byte[] out20)
    {
        uint[] h = { 0x67452301u, 0xEFCDAB89u, 0x98BADCFEu, 0x10325476u, 0xC3D2E1F0u };
        int full = len / 64;
        for (int i = 0; i < full; i++) sha1_block(h, data, i * 64);
        byte[] tail = new byte[128];
        int rest = len - full * 64;
        if (rest > 0) Array.Copy(data, full * 64, tail, 0, rest);
        tail[rest] = 0x80;
        int tail_len = rest + 1 + 8 <= 64 ? 64 : 128;
        ulong bits = (ulong)len * 8UL;
        for (int i = 0; i < 8; i++) tail[tail_len - 1 - i] = (byte)(bits >> (8 * i));
        for (int off = 0; off < tail_len; off += 64) sha1_block(h, tail, off);
        for (int i = 0; i < 5; i++)
        {
            out20[i * 4] = (byte)(h[i] >> 24);
            out20[i * 4 + 1] = (byte)(h[i] >> 16);
            out20[i * 4 + 2] = (byte)(h[i] >> 8);
            out20[i * 4 + 3] = (byte)h[i];
        }
    }

    // ---- AES helpers. The S-box is built from the field inverse, so no table
    // has to be typed in and checked by hand.
    private static byte gf_mul(byte a, byte b)
    {
        byte r = 0;
        for (int i = 0; i < 8; i++)
        {
            if ((b & 1) != 0) r ^= a;
            byte hi = (byte)(a & 0x80);
            a <<= 1;
            if (hi != 0) a ^= 0x1B;
            b >>= 1;
        }
        return r;
    }
    private static byte rotl8(byte v, int n) { return (byte)((v << n) | (v >> (8 - n))); }
    private static byte gf_inv(byte a)
    {
        if (a == 0) return 0;
        byte r = 1;
        for (int i = 0; i < 254; i++) r = gf_mul(r, a);
        return r;
    }

    private static readonly byte[] S = new byte[256];
    private static readonly byte[] Si = new byte[256];
    static Crypto()
    {
        for (int i = 0; i < 256; i++)
        {
            byte x = gf_inv((byte)i);
            byte v = (byte)(x ^ rotl8(x, 1) ^ rotl8(x, 2) ^ rotl8(x, 3) ^ rotl8(x, 4) ^ 0x63);
            S[i] = v;
            Si[v] = (byte)i;
        }
    }

    private static readonly byte[] kRcon = { 0x00, 0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1B, 0x36 };

    // The expanded key for 128, 192 or 256 bit keys: Nr + 1 round keys of 16 bytes.
    private static void aes_expand(byte[] key, int keylen, byte[] rk, out int nr)
    {
        int nk = keylen / 4;
        nr = nk + 6;
        int total = 4 * (nr + 1);
        Array.Copy(key, 0, rk, 0, keylen);
        for (int i = nk; i < total; i++)
        {
            byte[] t = new byte[4];
            Array.Copy(rk, (i - 1) * 4, t, 0, 4);
            if (i % nk == 0)
            {
                byte t0 = t[0];
                t[0] = (byte)(S[t[1]] ^ kRcon[i / nk]);
                t[1] = S[t[2]];
                t[2] = S[t[3]];
                t[3] = S[t0];
            }
            else if (nk > 6 && i % nk == 4)
            {
                for (int k = 0; k < 4; k++) t[k] = S[t[k]];
            }
            for (int k = 0; k < 4; k++) rk[i * 4 + k] = (byte)(rk[(i - nk) * 4 + k] ^ t[k]);
        }
    }

    private static void aes_add_round_key(byte[] st, byte[] rk, int off)
    {
        for (int i = 0; i < 16; i++) st[i] ^= rk[off + i];
    }

    private static void aes_encrypt_block(byte[] st, byte[] rk, int nr)
    {
        aes_add_round_key(st, rk, 0);
        for (int round = 1; round <= nr; round++)
        {
            for (int i = 0; i < 16; i++) st[i] = S[st[i]];
            // ShiftRows: the state is column-major, row r of column c sits at r + 4c.
            byte[] t = new byte[16];
            for (int r = 0; r < 4; r++)
                for (int c = 0; c < 4; c++) t[r + 4 * c] = st[r + 4 * ((c + r) & 3)];
            Array.Copy(t, st, 16);
            if (round != nr)
            {
                for (int c = 0; c < 4; c++)
                {
                    int o = 4 * c;
                    byte a0 = st[o], a1 = st[o + 1], a2 = st[o + 2], a3 = st[o + 3];
                    st[o] = (byte)(gf_mul(a0, 2) ^ gf_mul(a1, 3) ^ a2 ^ a3);
                    st[o + 1] = (byte)(a0 ^ gf_mul(a1, 2) ^ gf_mul(a2, 3) ^ a3);
                    st[o + 2] = (byte)(a0 ^ a1 ^ gf_mul(a2, 2) ^ gf_mul(a3, 3));
                    st[o + 3] = (byte)(gf_mul(a0, 3) ^ a1 ^ a2 ^ gf_mul(a3, 2));
                }
            }
            aes_add_round_key(st, rk, 16 * round);
        }
    }

    private static void aes_decrypt_block(byte[] st, byte[] rk, int nr)
    {
        aes_add_round_key(st, rk, 16 * nr);
        for (int round = nr - 1; round >= 0; round--)
        {
            byte[] t = new byte[16];
            for (int r = 0; r < 4; r++)
                for (int c = 0; c < 4; c++) t[r + 4 * ((c + r) & 3)] = st[r + 4 * c];
            for (int i = 0; i < 16; i++) st[i] = Si[t[i]];
            aes_add_round_key(st, rk, 16 * round);
            if (round != 0)
            {
                for (int c = 0; c < 4; c++)
                {
                    int o = 4 * c;
                    byte a0 = st[o], a1 = st[o + 1], a2 = st[o + 2], a3 = st[o + 3];
                    st[o] = (byte)(gf_mul(a0, 14) ^ gf_mul(a1, 11) ^ gf_mul(a2, 13) ^ gf_mul(a3, 9));
                    st[o + 1] = (byte)(gf_mul(a0, 9) ^ gf_mul(a1, 14) ^ gf_mul(a2, 11) ^ gf_mul(a3, 13));
                    st[o + 2] = (byte)(gf_mul(a0, 13) ^ gf_mul(a1, 9) ^ gf_mul(a2, 14) ^ gf_mul(a3, 11));
                    st[o + 3] = (byte)(gf_mul(a0, 11) ^ gf_mul(a1, 13) ^ gf_mul(a2, 9) ^ gf_mul(a3, 14));
                }
            }
        }
    }

    // Same contract as CCCrypt. CC_ALG_AES128 covers all three AES key sizes.
    public static int aes_crypt(bool decrypt, bool ecb, bool pad, byte[] key, int keylen, byte[] iv,
                                byte[] input, int inlen, byte[] output, int outlen, out int moved)
    {
        moved = 0;
        if (keylen != 16 && keylen != 24 && keylen != 32) return -4301;   // kCCParamError
        if (!pad && (inlen % 16) != 0) return -4301;
        if (!decrypt && inlen == 0) return -4301;
        byte[] rk = new byte[16 * 15];
        aes_expand(key, keylen, rk, out int nr);
        if (!decrypt)
        {
            int total = pad ? (inlen / 16 + 1) * 16 : ((inlen + 15) / 16) * 16;
            if (total > outlen) return -4306;                              // kCCBufferTooSmall
            byte[] chain = new byte[16];
            if (iv != null) Array.Copy(iv, 0, chain, 0, Math.Min(16, iv.Length));
            for (int off = 0; off < total; off += 16)
            {
                byte[] blk = new byte[16];
                for (int i = 0; i < 16; i++)
                {
                    int k = off + i;
                    byte v = k < inlen ? input[k] : (byte)(total - inlen);   // PKCS7 fill byte
                    blk[i] = ecb ? v : (byte)(v ^ chain[i]);
                }
                aes_encrypt_block(blk, rk, nr);
                if (!ecb) Array.Copy(blk, chain, 16);
                Array.Copy(blk, 0, output, off, 16);
            }
            moved = total;
            return 0;
        }
        int dtotal = (inlen / 16) * 16;
        if (dtotal > outlen) return -4306;
        byte[] dchain = new byte[16];
        if (iv != null) Array.Copy(iv, 0, dchain, 0, Math.Min(16, iv.Length));
        for (int off = 0; off < dtotal; off += 16)
        {
            byte[] blk = new byte[16];
            Array.Copy(input, off, blk, 0, 16);
            byte[] saved = new byte[16];
            Array.Copy(blk, saved, 16);
            aes_decrypt_block(blk, rk, nr);
            for (int i = 0; i < 16; i++) blk[i] = (byte)(blk[i] ^ (ecb ? 0 : dchain[i]));
            Array.Copy(saved, dchain, 16);
            Array.Copy(blk, 0, output, off, 16);
        }
        int use = dtotal;
        if (pad && dtotal != 0)
        {
            byte last = output[dtotal - 1];
            if (last >= 1 && last <= 16 && (int)last <= dtotal) use = dtotal - last;
        }
        moved = use;
        return 0;
    }
}
