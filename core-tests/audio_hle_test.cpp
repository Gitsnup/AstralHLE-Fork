// Host check: a sound file goes through the OpenAL HLE into the mixer and comes
// out as samples. It uses the same functions the games call.
#include "core.h"
#include <cstdio>
#include <fstream>
#include <iterator>
#include <vector>

using namespace astral;

static void set_args(Core& c, std::initializer_list<uint32_t> args) {
  for (int i = 0; i < 16; i++) c.cpu.r[i] = 0;
  int i = 0;
  for (uint32_t a : args) c.cpu.r[i++] = a;
}

static uint32_t read_word(Core& c, uint32_t addr) { return c.mem.read32(addr); }

int main(int argc, char** argv) {
  if (argc < 2) { fprintf(stderr, "usage: %s sound.caf\n", argv[0]); return 2; }
  std::ifstream in(argv[1], std::ios::binary);
  std::vector<uint8_t> bytes((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  AudioClip clip;
  if (!decode_audio(bytes, clip)) { fprintf(stderr, "decode failed\n"); return 1; }
  printf("decoded %u frames, %u ch, %u Hz\n", clip.frames(), clip.channels, clip.rate);

  Core c;
  c.bundle_dir = "/tmp";
  // The HLE table is filled by the normal install path; a tiny Core is enough.
  install_objc_hle(c);
  auto has = [&](const char* n) { return c.fns.count(n) != 0; };
  if (!has("_alGenBuffers") || !has("_alBufferData") || !has("_alSourcePlay")) {
    fprintf(stderr, "OpenAL HLE missing\n");
    return 1;
  }

  uint32_t ids = c.guest_alloc(16);
  set_args(c, { 1, ids });
  c.fns["_alGenBuffers"](c);
  uint32_t buffer = read_word(c, ids);
  set_args(c, { 1, ids });
  c.fns["_alGenSources"](c);
  uint32_t source = read_word(c, ids);

  uint32_t pcm = c.guest_alloc((uint32_t)clip.pcm.size() * 2);
  c.mem.write_bytes(pcm, clip.pcm.data(), clip.pcm.size() * 2);
  uint32_t format = clip.channels == 2 ? 0x1103 : 0x1101;   // STEREO16 / MONO16
  set_args(c, { buffer, format, pcm, (uint32_t)clip.pcm.size() * 2, clip.rate });
  c.fns["_alBufferData"](c);
  set_args(c, { source, 0x1009, buffer });   // AL_BUFFER
  c.fns["_alSourcei"](c);
  set_args(c, { source });
  c.fns["_alSourcePlay"](c);

  c.audio.mix(4410);
  std::vector<int16_t> out(4410 * 2);
  uint32_t n = c.audio.read(out.data(), (uint32_t)out.size());
  int peak = 0;
  for (uint32_t i = 0; i < n; i++) { int a = out[i] < 0 ? -out[i] : out[i]; if (a > peak) peak = a; }
  printf("mixed %u samples, peak %d\n", n, peak);
  return peak > 0 ? 0 : 1;
}
