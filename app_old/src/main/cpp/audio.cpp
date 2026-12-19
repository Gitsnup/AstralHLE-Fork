// AstralHLE core: sound file decoding (WAV, CAF, MP3) and the software mixer.
#include "audio.h"
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>

#define DR_MP3_IMPLEMENTATION
#include "dr_mp3.h"

namespace astral {

namespace {

uint32_t le32(const uint8_t* p) { return p[0] | (p[1] << 8) | (p[2] << 16) | ((uint32_t)p[3] << 24); }
uint16_t le16(const uint8_t* p) { return (uint16_t)(p[0] | (p[1] << 8)); }
uint32_t be32(const uint8_t* p) { return ((uint32_t)p[0] << 24) | (p[1] << 16) | (p[2] << 8) | p[3]; }

// Converts one sample of any common PCM layout to 16-bit.
int16_t to_s16(const uint8_t* p, uint32_t bits, bool is_float, bool big_endian, bool is_signed) {
  auto rd32 = [&](const uint8_t* q) { return big_endian ? be32(q) : le32(q); };
  if (is_float && bits == 32) {
    uint32_t b = rd32(p);
    float f;
    std::memcpy(&f, &b, 4);
    float v = f * 32767.0f;
    if (v > 32767.0f) v = 32767.0f;
    if (v < -32768.0f) v = -32768.0f;
    return (int16_t)v;
  }
  if (bits == 8) {
    int v = is_signed ? (int)(int8_t)p[0] : (int)p[0] - 128;
    return (int16_t)(v * 256);
  }
  if (bits == 16) {
    uint16_t u = big_endian ? (uint16_t)((p[0] << 8) | p[1]) : le16(p);
    return (int16_t)u;
  }
  if (bits == 24) {
    int32_t v = big_endian ? (int32_t)((p[0] << 16) | (p[1] << 8) | p[2]) : (int32_t)(p[0] | (p[1] << 8) | (p[2] << 16));
    if (v & 0x800000) v -= 0x1000000;
    return (int16_t)(v >> 8);
  }
  if (bits == 32) {
    int32_t v = (int32_t)rd32(p);
    return (int16_t)(v >> 16);
  }
  return 0;
}

namespace {
// IMA ADPCM step and index tables, as in the IMA reference algorithm.
const int16_t kImaStep[89] = {
    7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66,
    73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449,
    494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272,
    2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493,
    10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767};
const int8_t kImaIndex[16] = {-1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8};

// Apple IMA4: one 34-byte packet holds 64 samples of one channel. The header
// packs the first sample in the top 9 bits and the step index in the low 7.
// The low nibble of each byte comes first.
void decode_ima4_packet(const uint8_t* p, int16_t* out) {
  const uint16_t header = (uint16_t)((p[0] << 8) | p[1]);
  int index = header & 0x7f;
  if (index > 88) index = 88;
  int32_t pred = (int32_t)(int16_t)((header >> 7) << 7);
  int step = kImaStep[index];
  for (int b = 0; b < 32; b++) {
    for (int half = 0; half < 2; half++) {
      const int nib = (p[2 + b] >> (half * 4)) & 0xf;
      int diff = step >> 3;
      if (nib & 4) diff += step;
      if (nib & 2) diff += step >> 1;
      if (nib & 1) diff += step >> 2;
      pred += (nib & 8) ? -diff : diff;
      if (pred > 32767) pred = 32767;
      if (pred < -32768) pred = -32768;
      out[b * 2 + half] = (int16_t)pred;
      index += kImaIndex[nib];
      if (index < 0) index = 0;
      if (index > 88) index = 88;
      step = kImaStep[index];
    }
  }
}
}  // namespace

bool decode_wav(const std::vector<uint8_t>& d, AudioClip& out) {
  if (d.size() < 44 || std::memcmp(d.data(), "RIFF", 4) != 0 || std::memcmp(d.data() + 8, "WAVE", 4) != 0) return false;
  uint32_t rate = 0, channels = 0, bits = 0;
  bool is_float = false;
  size_t i = 12;
  while (i + 8 <= d.size()) {
    char id[4];
    std::memcpy(id, d.data() + i, 4);
    uint32_t sz = le32(d.data() + i + 4);
    const uint8_t* body = d.data() + i + 8;
    if (!std::memcmp(id, "fmt ", 4) && i + 24 <= d.size()) {
      uint16_t fmt = le16(body);
      channels = le16(body + 2);
      rate = le32(body + 4);
      bits = le16(body + 14);
      is_float = fmt == 3;
      if (fmt != 1 && fmt != 3 && fmt != 0xFFFE) return false;
    } else if (!std::memcmp(id, "data", 4)) {
      size_t avail = d.size() - (i + 8);
      size_t take = std::min<size_t>(sz ? sz : avail, avail);
      if (!rate || !channels || !bits) return false;
      uint32_t bytes_per = bits / 8, frame_bytes = bytes_per * channels;
      if (!frame_bytes) return false;
      out.rate = rate;
      out.channels = channels;
      out.pcm.reserve(take / 2);
      for (size_t off = 0; off + frame_bytes <= take; off += frame_bytes)
        for (uint32_t ch = 0; ch < channels; ch++)
          out.pcm.push_back(to_s16(body + off + ch * bytes_per, bits, is_float, false, true));
      return !out.pcm.empty();
    }
    i += 8 + sz + (sz & 1);
  }
  return false;
}

// Apple's Core Audio Format. The sound files in old games are 'lpcm' in every
// common sample layout, or Apple IMA4, the 4:1 compressed form that most of
// them use for music and effects.
bool decode_caf(const std::vector<uint8_t>& d, AudioClip& out) {
  if (d.size() < 8 || std::memcmp(d.data(), "caff", 4) != 0) return false;
  size_t i = 8;
  uint32_t rate = 0, channels = 0, bits = 0, flags = 0;
  uint32_t bytes_per_packet = 0, frames_per_packet = 1;
  bool have_desc = false, ima4 = false;
  while (i + 12 <= d.size()) {
    uint32_t chunk = be32(d.data() + i);
    uint64_t size = ((uint64_t)be32(d.data() + i + 4) << 32) | be32(d.data() + i + 8);
    size_t body = i + 12;
    char name[5] = { (char)(chunk >> 24), (char)(chunk >> 16), (char)(chunk >> 8), (char)chunk, 0 };
    if (size == ~0ull) size = d.size() - body;   // the last chunk may say "to the end"
    if (body + size > d.size()) size = d.size() - body;
    if (!std::strcmp(name, "desc") && size >= 32) {
      uint64_t rb = 0;
      for (int k = 0; k < 8; k++) rb = (rb << 8) | d[body + k];
      double sr;
      std::memcpy(&sr, &rb, 8);
      rate = (uint32_t)(sr + 0.5);
      char fmt[5] = { (char)d[body + 8], (char)d[body + 9], (char)d[body + 10], (char)d[body + 11], 0 };
      flags = be32(d.data() + body + 12);
      channels = be32(d.data() + body + 24);
      bits = be32(d.data() + body + 28);
      bytes_per_packet = be32(d.data() + body + 16);
      frames_per_packet = be32(d.data() + body + 20);
      ima4 = std::strcmp(fmt, "ima4") == 0;
      if (!ima4 && std::strcmp(fmt, "lpcm") != 0) return false;   // other codecs are not supported
      have_desc = true;
    } else if (!std::strcmp(name, "data") && have_desc) {
      size_t start = body + 4;   // 4-byte edit count
      if (start > body + size) return false;
      size_t take = (size_t)(body + size) - start;
      if (!rate || !channels) return false;
      out.rate = rate;
      out.channels = channels;
      if (ima4) {
        // One packet is 34 bytes per channel, channel after channel, and holds
        // frames_packet samples of each.
        const uint32_t fpp = frames_per_packet ? frames_per_packet : 64;
        const size_t packet_bytes = bytes_per_packet ? bytes_per_packet : (size_t)34 * channels;
        if (!packet_bytes || fpp > 64) return false;
        int16_t decoded[64];
        std::vector<int16_t> pkt((size_t)fpp * channels);
        for (size_t off = 0; off + packet_bytes <= take; off += packet_bytes) {
          for (uint32_t ch = 0; ch < channels; ch++) {
            decode_ima4_packet(d.data() + start + off + (size_t)ch * 34, decoded);
            for (uint32_t f = 0; f < fpp; f++) pkt[(size_t)f * channels + ch] = decoded[f];
          }
          out.pcm.insert(out.pcm.end(), pkt.begin(), pkt.end());
        }
        return !out.pcm.empty();
      }
      uint32_t bytes_per = bits / 8, frame_bytes = bytes_per * channels;
      if (!frame_bytes) return false;
      bool is_float = (flags & 1) != 0, big = (flags & 2) != 0;
      for (size_t off = 0; off + frame_bytes <= take; off += frame_bytes)
        for (uint32_t ch = 0; ch < channels; ch++)
          out.pcm.push_back(to_s16(d.data() + start + off + ch * bytes_per, bits, is_float, big, true));
      return !out.pcm.empty();
    }
    // No padding: the files put the next header right after the declared
    // bytes. An odd chunk (the 63-byte 'info' that Cut the Rope 1.6 ships) made
    // every header after it one byte off, so the 'data' chunk was never found
    // and 1.6's sounds were silent.
    i = body + (size_t)size;
  }
  return false;
}

bool decode_mp3(const std::vector<uint8_t>& d, AudioClip& out) {
  drmp3 mp3;
  if (!drmp3_init_memory(&mp3, d.data(), d.size(), nullptr)) return false;
  drmp3_uint64 total = drmp3_get_pcm_frame_count(&mp3);
  if (!total) { drmp3_uninit(&mp3); return false; }
  out.rate = mp3.sampleRate;
  out.channels = mp3.channels;
  out.pcm.resize((size_t)total * mp3.channels);
  drmp3_uint64 got = drmp3_read_pcm_frames_s16(&mp3, total, out.pcm.data());
  drmp3_uninit(&mp3);
  if (!got) return false;
  out.pcm.resize((size_t)got * mp3.channels);
  return true;
}

}  // namespace

bool decode_audio(const std::vector<uint8_t>& data, AudioClip& out) {
  out = AudioClip();
  if (data.size() < 8) return false;
  if (decode_wav(data, out)) return true;
  if (decode_caf(data, out)) return true;
  if (decode_mp3(data, out)) return true;
  return false;
}

namespace {
constexpr uint32_t kRingSamples = 1u << 18;   // about 3 seconds of stereo
constexpr uint32_t kRingMask = kRingSamples - 1;

void put_le32(uint8_t* p, uint32_t v) { p[0] = v & 0xff; p[1] = (v >> 8) & 0xff; p[2] = (v >> 16) & 0xff; p[3] = (v >> 24) & 0xff; }
void put_le16(uint8_t* p, uint16_t v) { p[0] = v & 0xff; p[1] = (v >> 8) & 0xff; }
}  // namespace

AudioEngine::AudioEngine() : ring_(kRingSamples, 0) {
  const char* path = getenv("ASTRAL_AUDIO_DUMP");
  if (path && *path) {
    dump_ = fopen(path, "wb");
    if (dump_) {
      uint8_t h[44] = {};
      std::memcpy(h, "RIFF", 4);
      std::memcpy(h + 8, "WAVEfmt ", 8);
      put_le32(h + 16, 16);
      put_le16(h + 20, 1);            // PCM
      put_le16(h + 22, (uint16_t)kChannels);
      put_le32(h + 24, kRate);
      put_le32(h + 28, kRate * kChannels * 2);
      put_le16(h + 32, (uint16_t)(kChannels * 2));
      put_le16(h + 34, 16);
      std::memcpy(h + 36, "data", 4);
      fwrite(h, 1, 44, dump_);
    }
  }
}

AudioEngine::~AudioEngine() {
  if (dump_) {
    long bytes = ftell(dump_) - 44;
    if (bytes < 0) bytes = 0;
    fseek(dump_, 4, SEEK_SET);
    uint8_t v[4];
    put_le32(v, (uint32_t)(36 + bytes));
    fwrite(v, 1, 4, dump_);
    fseek(dump_, 40, SEEK_SET);
    put_le32(v, (uint32_t)bytes);
    fwrite(v, 1, 4, dump_);
    fclose(dump_);
    dump_ = nullptr;
  }
}

int AudioEngine::play(std::shared_ptr<AudioClip> clip, float gain, bool loop) {
  if (!clip || clip->pcm.empty() || !clip->channels) return 0;
  std::lock_guard<std::mutex> lk(mu_);
  int id = next_voice_++;
  Voice v;
  v.clip = std::move(clip);
  v.step = (double)v.clip->rate / (double)kRate;
  if (v.step <= 0) v.step = 1;
  v.gain = gain;
  v.loop = loop;
  v.playing = true;
  voices_[id] = std::move(v);
  started_++;
  return id;
}

int AudioEngine::open_stream(uint32_t rate, uint32_t channels, float gain) {
  auto clip = std::make_shared<AudioClip>();
  clip->rate = rate ? rate : kRate;
  clip->channels = channels ? channels : 1;
  std::lock_guard<std::mutex> lk(mu_);
  int id = next_voice_++;
  Voice v;
  v.clip = std::move(clip);
  v.step = (double)v.clip->rate / (double)kRate;
  v.gain = gain;
  v.playing = true;
  voices_[id] = std::move(v);
  started_++;
  return id;
}

bool AudioEngine::append(int voice, const int16_t* samples, size_t count) {
  if (!samples || !count) return false;
  std::lock_guard<std::mutex> lk(mu_);
  auto it = voices_.find(voice);
  if (it == voices_.end() || !it->second.clip) return false;
  it->second.clip->pcm.insert(it->second.clip->pcm.end(), samples, samples + count);
  it->second.playing = true;
  return true;
}

void AudioEngine::stop(int voice) {
  std::lock_guard<std::mutex> lk(mu_);
  auto it = voices_.find(voice);
  if (it != voices_.end()) it->second.playing = false;
}

bool AudioEngine::playing(int voice) const {
  std::lock_guard<std::mutex> lk(mu_);
  auto it = voices_.find(voice);
  return it != voices_.end() && it->second.playing;
}

void AudioEngine::set_gain(int voice, float gain) {
  std::lock_guard<std::mutex> lk(mu_);
  auto it = voices_.find(voice);
  if (it != voices_.end()) it->second.gain = gain;
}

void AudioEngine::set_loop(int voice, bool loop) {
  std::lock_guard<std::mutex> lk(mu_);
  auto it = voices_.find(voice);
  if (it != voices_.end()) it->second.loop = loop;
}

void AudioEngine::mix(uint32_t frames) {
  if (!frames) return;
  std::vector<int16_t> out;
  {
    std::lock_guard<std::mutex> lk(mu_);
    uint64_t free_samples = kRingSamples - (wr_ - rd_);
    if (free_samples < 2) return;
    uint64_t room = free_samples / 2;
    if (room < frames) frames = (uint32_t)room;
    if (!frames) return;
    out.assign((size_t)frames * 2, 0);
    for (uint32_t f = 0; f < frames; f++) {
      float l = 0, r = 0;
      for (auto& kv : voices_) {
        Voice& v = kv.second;
        if (!v.playing || !v.clip) continue;
        AudioClip& c = *v.clip;
        uint32_t n = c.frames();
        if (!n) continue;   // an empty stream waits for its first buffer
        if (v.pos >= (double)n) {
          if (v.loop) v.pos = std::fmod(v.pos, (double)n);
          else { v.playing = false; continue; }
        }
        uint32_t i0 = (uint32_t)v.pos;
        uint32_t i1 = i0 + 1;
        if (i1 >= n) i1 = v.loop ? 0 : i0;
        float frac = (float)(v.pos - (double)i0);
        auto sample = [&](uint32_t idx, uint32_t ch) -> float {
          uint32_t c2 = ch < c.channels ? ch : c.channels - 1;
          return (float)c.pcm[(size_t)idx * c.channels + c2] / 32768.0f;
        };
        float s0 = sample(i0, 0) * (1 - frac) + sample(i1, 0) * frac;
        float g = v.gain;
        if (c.channels >= 2) {
          float s1 = sample(i0, 1) * (1 - frac) + sample(i1, 1) * frac;
          l += s0 * g;
          r += s1 * g;
        } else {
          l += s0 * g;
          r += s0 * g;
        }
        v.pos += v.step;
      }
      int16_t ol = (int16_t)std::lrint(std::max(-1.0f, std::min(1.0f, l)) * 32767.0f);
      int16_t orr = (int16_t)std::lrint(std::max(-1.0f, std::min(1.0f, r)) * 32767.0f);
      out[(size_t)f * 2] = ol;
      out[(size_t)f * 2 + 1] = orr;
      int pl = ol < 0 ? -ol : ol, pr = orr < 0 ? -orr : orr;
      if (pl > peak_) peak_ = pl;
      if (pr > peak_) peak_ = pr;
    }
    for (size_t k = 0; k < out.size(); k++) ring_[(wr_ + k) & kRingMask] = out[k];
    wr_ += out.size();
    mixed_frames_ += frames;
  }
  dump_write(out.data(), out.size());
}

void AudioEngine::dump_write(const int16_t* samples, size_t count) {
  if (!dump_ || !samples) return;
  fwrite(samples, sizeof(int16_t), count, dump_);
  dump_samples_ += (uint32_t)count;
}

uint32_t AudioEngine::available() const {
  std::lock_guard<std::mutex> lk(mu_);
  return (uint32_t)(wr_ - rd_);
}

uint32_t AudioEngine::read(int16_t* out, uint32_t max_samples) {
  if (!out || !max_samples) return 0;
  std::lock_guard<std::mutex> lk(mu_);
  uint64_t have = wr_ - rd_;
  uint32_t n = (uint32_t)std::min<uint64_t>(have, max_samples);
  for (uint32_t k = 0; k < n; k++) out[k] = ring_[(rd_ + k) & kRingMask];
  rd_ += n;
  return n;
}

std::string AudioEngine::stats() {
  std::lock_guard<std::mutex> lk(mu_);
  char b[160];
  std::snprintf(b, sizeof b, "%llu frames mixed, %llu voice(s) started, %zu open, peak %d",
                (unsigned long long)mixed_frames_, (unsigned long long)started_, voices_.size(), peak_);
  return b;
}

}  // namespace astral
