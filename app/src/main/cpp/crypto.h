// SHA-1 and AES for the CommonCrypto entry points that games import.
#pragma once

#include <cstddef>
#include <cstdint>

namespace astral {

void sha1(const uint8_t* data, size_t len, uint8_t out[20]);

// Same contract as CCCrypt. CC_ALG_AES128 covers all three AES key sizes.
int aes_crypt(bool decrypt, bool ecb, bool pad, const uint8_t* key, size_t keylen, const uint8_t* iv,
              const uint8_t* in, size_t inlen, uint8_t* out, size_t outlen, size_t* moved);

}  // namespace astral
