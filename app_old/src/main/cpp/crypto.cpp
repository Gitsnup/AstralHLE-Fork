// AstralHLE core: SHA-1 and AES, which old games reach through CommonCrypto.
// Angry Birds encrypts its Lua scripts with CCCrypt, so these must be real.
#include "crypto.h"

#include <cstring>

namespace astral {

namespace {

uint32_t rotl32(uint32_t v, int n) { return (v << n) | (v >> (32 - n)); }

// ---- SHA-1
void sha1_block(uint32_t h[5], const uint8_t* p) {
  uint32_t w[80];
  for (int i = 0; i < 16; i++)
    w[i] = ((uint32_t)p[i * 4] << 24) | ((uint32_t)p[i * 4 + 1] << 16) | ((uint32_t)p[i * 4 + 2] << 8) | p[i * 4 + 3];
  for (int i = 16; i < 80; i++) w[i] = rotl32(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1);
  uint32_t a = h[0], b = h[1], c = h[2], d = h[3], e = h[4];
  for (int i = 0; i < 80; i++) {
    uint32_t f, k;
    if (i < 20) { f = (b & c) | (~b & d); k = 0x5A827999u; }
    else if (i < 40) { f = b ^ c ^ d; k = 0x6ED9EBA1u; }
    else if (i < 60) { f = (b & c) | (b & d) | (c & d); k = 0x8F1BBCDCu; }
    else { f = b ^ c ^ d; k = 0xCA62C1D6u; }
    uint32_t t = rotl32(a, 5) + f + e + k + w[i];
    e = d; d = c; c = rotl32(b, 30); b = a; a = t;
  }
  h[0] += a; h[1] += b; h[2] += c; h[3] += d; h[4] += e;
}

// ---- AES helpers. The S-box is built from the field inverse, so no table
// has to be typed in and checked by hand.
uint8_t gf_mul(uint8_t a, uint8_t b) {
  uint8_t r = 0;
  for (int i = 0; i < 8; i++) {
    if (b & 1) r ^= a;
    uint8_t hi = a & 0x80;
    a <<= 1;
    if (hi) a ^= 0x1B;
    b >>= 1;
  }
  return r;
}
uint8_t rotl8(uint8_t v, int n) { return (uint8_t)((v << n) | (v >> (8 - n))); }
uint8_t gf_inv(uint8_t a) {
  if (!a) return 0;
  uint8_t r = 1;
  for (int i = 0; i < 254; i++) r = gf_mul(r, a);
  return r;
}

struct AesTables {
  uint8_t s[256], si[256];
  AesTables() {
    for (int i = 0; i < 256; i++) {
      uint8_t x = gf_inv((uint8_t)i);
      uint8_t v = (uint8_t)(x ^ rotl8(x, 1) ^ rotl8(x, 2) ^ rotl8(x, 3) ^ rotl8(x, 4) ^ 0x63);
      s[i] = v;
      si[v] = (uint8_t)i;
    }
  }
};
const AesTables& tables() { static AesTables t; return t; }

const uint8_t kRcon[11] = { 0x00, 0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1B, 0x36 };

// The expanded key for 128, 192 or 256 bit keys: Nr + 1 round keys of 16 bytes.
void aes_expand(const uint8_t* key, int keylen, uint8_t* rk, int& nr) {
  const AesTables& T = tables();
  int nk = keylen / 4;
  nr = nk + 6;
  int total = 4 * (nr + 1);
  uint8_t* w = rk;
  std::memcpy(w, key, (size_t)keylen);
  for (int i = nk; i < total; i++) {
    uint8_t t[4];
    std::memcpy(t, w + (i - 1) * 4, 4);
    if (i % nk == 0) {
      uint8_t t0 = t[0];
      t[0] = (uint8_t)(T.s[t[1]] ^ kRcon[i / nk]);
      t[1] = T.s[t[2]];
      t[2] = T.s[t[3]];
      t[3] = T.s[t0];
    } else if (nk > 6 && i % nk == 4) {
      for (int k = 0; k < 4; k++) t[k] = T.s[t[k]];
    }
    for (int k = 0; k < 4; k++) w[i * 4 + k] = (uint8_t)(w[(i - nk) * 4 + k] ^ t[k]);
  }
}

void aes_add_round_key(uint8_t* st, const uint8_t* rk) {
  for (int i = 0; i < 16; i++) st[i] ^= rk[i];
}

void aes_encrypt_block(uint8_t* st, const uint8_t* rk, int nr) {
  const AesTables& T = tables();
  aes_add_round_key(st, rk);
  for (int round = 1; round <= nr; round++) {
    for (int i = 0; i < 16; i++) st[i] = T.s[st[i]];
    // ShiftRows: the state is column-major, row r of column c sits at r + 4c.
    uint8_t t[16];
    for (int r = 0; r < 4; r++)
      for (int c = 0; c < 4; c++) t[r + 4 * c] = st[r + 4 * ((c + r) & 3)];
    std::memcpy(st, t, 16);
    if (round != nr) {
      for (int c = 0; c < 4; c++) {
        uint8_t* col = st + 4 * c;
        uint8_t a0 = col[0], a1 = col[1], a2 = col[2], a3 = col[3];
        col[0] = (uint8_t)(gf_mul(a0, 2) ^ gf_mul(a1, 3) ^ a2 ^ a3);
        col[1] = (uint8_t)(a0 ^ gf_mul(a1, 2) ^ gf_mul(a2, 3) ^ a3);
        col[2] = (uint8_t)(a0 ^ a1 ^ gf_mul(a2, 2) ^ gf_mul(a3, 3));
        col[3] = (uint8_t)(gf_mul(a0, 3) ^ a1 ^ a2 ^ gf_mul(a3, 2));
      }
    }
    aes_add_round_key(st, rk + 16 * round);
  }
}

void aes_decrypt_block(uint8_t* st, const uint8_t* rk, int nr) {
  const AesTables& T = tables();
  aes_add_round_key(st, rk + 16 * nr);
  for (int round = nr - 1; round >= 0; round--) {
    uint8_t t[16];
    for (int r = 0; r < 4; r++)
      for (int c = 0; c < 4; c++) t[r + 4 * ((c + r) & 3)] = st[r + 4 * c];
    for (int i = 0; i < 16; i++) st[i] = T.si[t[i]];
    aes_add_round_key(st, rk + 16 * round);
    if (round != 0) {
      for (int c = 0; c < 4; c++) {
        uint8_t* col = st + 4 * c;
        uint8_t a0 = col[0], a1 = col[1], a2 = col[2], a3 = col[3];
        col[0] = (uint8_t)(gf_mul(a0, 14) ^ gf_mul(a1, 11) ^ gf_mul(a2, 13) ^ gf_mul(a3, 9));
        col[1] = (uint8_t)(gf_mul(a0, 9) ^ gf_mul(a1, 14) ^ gf_mul(a2, 11) ^ gf_mul(a3, 13));
        col[2] = (uint8_t)(gf_mul(a0, 13) ^ gf_mul(a1, 9) ^ gf_mul(a2, 14) ^ gf_mul(a3, 11));
        col[3] = (uint8_t)(gf_mul(a0, 11) ^ gf_mul(a1, 13) ^ gf_mul(a2, 9) ^ gf_mul(a3, 14));
      }
    }
  }
}

}  // namespace

void sha1(const uint8_t* data, size_t len, uint8_t out[20]) {
  uint32_t h[5] = { 0x67452301u, 0xEFCDAB89u, 0x98BADCFEu, 0x10325476u, 0xC3D2E1F0u };
  size_t full = len / 64;
  for (size_t i = 0; i < full; i++) sha1_block(h, data + i * 64);
  uint8_t tail[128];
  size_t rest = len - full * 64;
  std::memset(tail, 0, sizeof tail);
  if (rest) std::memcpy(tail, data + full * 64, rest);
  tail[rest] = 0x80;
  size_t tail_len = rest + 1 + 8 <= 64 ? 64 : 128;
  uint64_t bits = (uint64_t)len * 8;
  for (int i = 0; i < 8; i++) tail[tail_len - 1 - i] = (uint8_t)(bits >> (8 * i));
  for (size_t off = 0; off < tail_len; off += 64) sha1_block(h, tail + off);
  for (int i = 0; i < 5; i++) {
    out[i * 4] = (uint8_t)(h[i] >> 24);
    out[i * 4 + 1] = (uint8_t)(h[i] >> 16);
    out[i * 4 + 2] = (uint8_t)(h[i] >> 8);
    out[i * 4 + 3] = (uint8_t)h[i];
  }
}

int aes_crypt(bool decrypt, bool ecb, bool pad, const uint8_t* key, size_t keylen, const uint8_t* iv,
              const uint8_t* in, size_t inlen, uint8_t* out, size_t outlen, size_t* moved) {
  if (keylen != 16 && keylen != 24 && keylen != 32) return -4301;   // kCCParamError
  if (!pad && (inlen % 16) != 0) return -4301;
  if (!decrypt && !inlen) return -4301;
  uint8_t rk[16 * 15];
  int nr = 0;
  aes_expand(key, (int)keylen, rk, nr);
  if (!decrypt) {
    size_t total = pad ? (inlen / 16 + 1) * 16 : ((inlen + 15) / 16) * 16;
    if (total > outlen) return -4306;                              // kCCBufferTooSmall
    uint8_t chain[16];
    std::memcpy(chain, iv ? iv : (const uint8_t*)"\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0", 16);
    for (size_t off = 0; off < total; off += 16) {
      uint8_t blk[16];
      for (int i = 0; i < 16; i++) {
        size_t k = off + (size_t)i;
        uint8_t v = k < inlen ? in[k] : (uint8_t)(total - inlen);   // PKCS7 fill byte
        blk[i] = ecb ? v : (uint8_t)(v ^ chain[i]);
      }
      aes_encrypt_block(blk, rk, nr);
      if (!ecb) std::memcpy(chain, blk, 16);
      std::memcpy(out + off, blk, 16);
    }
    if (moved) *moved = total;
    return 0;
  }
  size_t total = (inlen / 16) * 16;
  if (total > outlen) return -4306;
  uint8_t chain[16];
  std::memcpy(chain, iv ? iv : (const uint8_t*)"\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0\0", 16);
  for (size_t off = 0; off < total; off += 16) {
    uint8_t blk[16];
    std::memcpy(blk, in + off, 16);
    uint8_t saved[16];
    std::memcpy(saved, blk, 16);
    aes_decrypt_block(blk, rk, nr);
    for (int i = 0; i < 16; i++) blk[i] = (uint8_t)(blk[i] ^ (ecb ? 0 : chain[i]));
    std::memcpy(chain, saved, 16);
    std::memcpy(out + off, blk, 16);
  }
  size_t use = total;
  if (pad && total) {
    uint8_t last = out[total - 1];
    if (last >= 1 && last <= 16 && (size_t)last <= total) use = total - last;
  }
  if (moved) *moved = use;
  return 0;
}

}  // namespace astral
