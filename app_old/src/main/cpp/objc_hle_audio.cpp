// AstralHLE core: sound HLE. AudioFile decodes WAV, CAF and MP3 from the
// bundle, OpenAL and AudioQueue feed the software mixer, and AVAudioPlayer and
// AudioServices work the same way. The app plays the mixed stream itself.
#include "core.h"
#include "objc_internal.h"
#include "gles.h"
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <string>
#include <vector>

namespace astral {

namespace {

void wr64(Core& c, uint32_t addr, uint64_t v) { c.mem.write32(addr, (uint32_t)v); c.mem.write32(addr + 4, (uint32_t)(v >> 32)); }
void wrf64(Core& c, uint32_t addr, double d) { uint64_t b; std::memcpy(&b, &d, 8); wr64(c, addr, b); }

// A path from an NSString or an NSURL. An NSURL keeps an NSString in its first
// ivar, so reading the object as a string gives garbage: the path map is the
// answer for every URL this core made.
std::string url_path(Core& c, uint32_t url) {
  if (!url) return std::string();
  auto it = c.url_paths.find(url);
  if (it != c.url_paths.end()) return it->second;
  std::string p = nsstring_read(c, c.mem.read32(url + 4));
  if (!p.empty()) return p;
  return nsstring_read(c, url);
}

std::shared_ptr<AudioClip> clip_from_guest(Core& c, uint32_t data, uint32_t size, uint32_t channels, uint32_t bits) {
  auto clip = std::make_shared<AudioClip>();
  clip->channels = channels ? channels : 1;
  clip->rate = 44100;
  uint32_t bps = bits / 8;
  if (!bps) bps = 2;
  uint32_t frames = size / (bps * clip->channels);
  clip->pcm.resize((size_t)frames * clip->channels);
  for (uint32_t f = 0; f < frames; f++)
    for (uint32_t ch = 0; ch < clip->channels; ch++) {
      uint32_t a = data + (f * clip->channels + ch) * bps;
      int16_t s = 0;
      if (bps == 1) s = (int16_t)(((int)c.mem.read8(a) - 128) * 256);
      else if (bps == 2) s = (int16_t)c.mem.read16(a);
      else s = (int16_t)(c.mem.read32(a) >> 16);
      clip->pcm[(size_t)f * clip->channels + ch] = s;
    }
  return clip;
}

// The guest's AudioStreamBasicDescription at `fmt`.
void read_asbd(Core& c, uint32_t fmt, Core::AudioQueueState& q) {
  if (!fmt) return;
  uint64_t b = (uint64_t)c.mem.read32(fmt) | ((uint64_t)c.mem.read32(fmt + 4) << 32);
  double sr;
  std::memcpy(&sr, &b, 8);
  if (sr > 1000 && sr < 200000) q.rate = (uint32_t)(sr + 0.5);
  uint32_t ch = c.mem.read32(fmt + 28);
  if (ch >= 1 && ch <= 8) q.channels = ch;
  uint32_t bpf = c.mem.read32(fmt + 24);
  uint32_t bits = c.mem.read32(fmt + 32);
  if (bits) q.bits = bits;
  if (bpf) q.bytes_per_frame = bpf;
  else q.bytes_per_frame = (q.bits / 8) * q.channels;
}

int play_clip(Core& c, const std::shared_ptr<AudioClip>& clip, float gain, bool loop) {
  if (!clip) return 0;
  return c.audio.play(clip, gain, loop);
}

// ASTRAL_AUDDBG=1: name the sound call that ran, so a silent game can be traced.
bool aud_dbg() { static const bool on = getenv("ASTRAL_AUDDBG") != nullptr; return on; }
// An AudioFile property id is four characters: 'dfmt', 'bcnt' and so on.
std::string fourcc(uint32_t v) {
  std::string s;
  for (int i = 3; i >= 0; i--) {
    char ch = (char)((v >> (8 * i)) & 0xff);
    s += (ch >= 32 && ch < 127) ? ch : '?';
  }
  return s;
}
void aud_note(Core& c, const std::string& s) { if (aud_dbg()) c.log += "\n[audio] " + s; }

}  // namespace

void install_objc_hle_audio(Fwd& F) {
  // ---- OpenAL: buffers and sources are real objects in the mixer
  static const uint32_t AL_FORMAT_MONO8 = 0x1100, AL_FORMAT_MONO16 = 0x1101;
  static const uint32_t AL_FORMAT_STEREO8 = 0x1102, AL_FORMAT_STEREO16 = 0x1103;
  static const uint32_t AL_BUFFER = 0x1009, AL_LOOPING = 0x1007, AL_GAIN = 0x100A;
  static const uint32_t AL_SOURCE_STATE = 0x1010, AL_INITIAL = 0x1011, AL_PLAYING = 0x1012,
                        AL_STOPPED = 0x1014, AL_BUFFERS_PROCESSED = 0x1016,
                        AL_BUFFERS_QUEUED = 0x1015;

  F["_alcOpenDevice"] = [](Core& c) { c.ret(1); };
  F["_alcGetProcAddress"] = [](Core& c) {
    std::string n = c.mem.cstring(c.arg(1), 100);
    std::string under = "_" + n;
    bool found = c.fns.count(under) != 0;
    c.ret(found ? c.trap_addr(under) : 0);
  };
  F["_alGetProcAddress"] = F["_alcGetProcAddress"];
  F["_alcCloseDevice"] = [](Core& c) { c.ret(1); };
  F["_alcCreateContext"] = [](Core& c) { c.ret(1); };
  F["_alcMakeContextCurrent"] = [](Core& c) { c.ret(1); };
  F["_alcDestroyContext"] = [](Core& c) { c.ret(0); };
  F["_alcGetError"] = [](Core& c) { c.ret(0); };
  F["_alGetError"] = [](Core& c) { c.ret(0); };
  F["_alGenBuffers"] = [](Core& c) {
    static uint32_t next = 1;
    uint32_t n = c.arg(0), p = c.arg(1);
    for (uint32_t i = 0; i < n && i < 256; i++) {
      uint32_t id = next++;
      c.al_buffers[id] = std::make_shared<AudioClip>();
      c.mem.write32(p + i * 4, id);
    }
    c.ret(0);
  };
  F["_alGenSources"] = [](Core& c) {
    static uint32_t next = 1;
    uint32_t n = c.arg(0), p = c.arg(1);
    for (uint32_t i = 0; i < n && i < 256; i++) {
      uint32_t id = next++;
      c.al_sources[id] = Core::AlSource();
      c.mem.write32(p + i * 4, id);
    }
    c.ret(0);
  };
  F["_alDeleteBuffers"] = [](Core& c) { c.al_buffers.erase(c.arg(1)); c.ret(0); };
  F["_alDeleteSources"] = [](Core& c) { c.al_sources.erase(c.arg(1)); c.ret(0); };
  F["_alIsBuffer"] = [](Core& c) { c.ret(c.al_buffers.count(c.arg(0)) ? 1 : 0); };
  F["_alIsSource"] = [](Core& c) { c.ret(c.al_sources.count(c.arg(0)) ? 1 : 0); };
  F["_alBufferData"] = [&](Core& c) {
    uint32_t buf = c.arg(0), format = c.arg(1), data = c.arg(2), size = c.arg(3), freq = c.arg(4);
    uint32_t ch = 1, bits = 16;
    if (format == AL_FORMAT_STEREO8) { ch = 2; bits = 8; }
    else if (format == AL_FORMAT_STEREO16) { ch = 2; bits = 16; }
    else if (format == AL_FORMAT_MONO8) { ch = 1; bits = 8; }
    auto clip = clip_from_guest(c, data, size, ch, bits);
    clip->rate = freq ? freq : 44100;
    // Bytes that came from AudioFileReadBytes keep the file's own rate and
    // channel count. A game with a stereo OpenAL device uploads a mono file's
    // bytes unchanged and still calls them stereo.
    auto known = c.audio_bytes.find(data);
    if (known != c.audio_bytes.end() && known->second && known->second->pcm.size() * 2 == size) clip = known->second;
    c.al_buffers[buf] = clip;
    aud_note(c, "alBufferData buffer=" + std::to_string(buf) + " format=" + hex(format) + " data=" + hex(data) +
             " size=" + std::to_string(size) + " freq=" + std::to_string(freq) + " -> " + std::to_string(clip->channels) +
             " ch, " + std::to_string(clip->frames()) + " frames, " + std::to_string(clip->rate) + " Hz from " +
             c.symbol_near(c.cpu.r[14] & ~1u));
    c.ret(0);
  };
  F["_alBufferDataStatic"] = F["_alBufferData"];
  F["_alBufferi"] = [](Core& c) { c.ret(0); };
  F["_alBufferf"] = [](Core& c) { c.ret(0); };
  F["_alSourcei"] = [&](Core& c) {
    uint32_t src = c.arg(0), param = c.arg(1), value = c.arg(2);
    auto it = c.al_sources.find(src);
    if (it == c.al_sources.end()) { c.ret(0); return; }
    if (param == AL_BUFFER) {
      it->second.buffer = value;
      if (it->second.voice) { c.audio.stop(it->second.voice); it->second.voice = 0; }
    } else if (param == AL_LOOPING) {
      it->second.loop = value != 0;
      if (it->second.voice) c.audio.set_loop(it->second.voice, it->second.loop);
    }
    c.ret(0);
  };
  F["_alSourcef"] = [&](Core& c) {
    uint32_t src = c.arg(0), param = c.arg(1);
    float v = c.oargf(2);
    auto it = c.al_sources.find(src);
    if (it != c.al_sources.end() && param == AL_GAIN) {
      it->second.gain = v;
      if (it->second.voice) c.audio.set_gain(it->second.voice, v);
    }
    c.ret(0);
  };
  F["_alSourcefv"] = [](Core& c) { c.ret(0); };
  F["_alSource3f"] = [](Core& c) { c.ret(0); };
  F["_alSourcePlay"] = [&](Core& c) {
    auto it = c.al_sources.find(c.arg(0));
    if (it != c.al_sources.end()) {
      auto b = c.al_buffers.find(it->second.buffer);
      if (b != c.al_buffers.end() && b->second) {
        if (it->second.voice) c.audio.stop(it->second.voice);
        it->second.voice = play_clip(c, b->second, it->second.gain, it->second.loop);
        aud_note(c, "alSourcePlay source " + hex(c.arg(0)) + " voice " + std::to_string(it->second.voice));
      } else {
        aud_note(c, "alSourcePlay source " + hex(c.arg(0)) + " has no buffer (" + std::to_string(it->second.buffer) + ")");
      }
    }
    c.ret(0);
  };
  F["_alSourceStop"] = [&](Core& c) {
    auto it = c.al_sources.find(c.arg(0));
    if (it != c.al_sources.end() && it->second.voice) { c.audio.stop(it->second.voice); it->second.voice = 0; }
    c.ret(0);
  };
  F["_alSourcePause"] = F["_alSourceStop"];
  F["_alSourceRewind"] = F["_alSourceStop"];
  F["_alSourceQueueBuffers"] = [&](Core& c) {
    uint32_t src = c.arg(0), n = c.arg(1), p = c.arg(2);
    auto it = c.al_sources.find(src);
    if (it == c.al_sources.end() || !n) { c.ret(0); return; }
    auto stream = std::make_shared<AudioClip>();
    auto base = c.al_buffers.find(it->second.buffer);
    if (base != c.al_buffers.end() && base->second) *stream = *base->second;
    for (uint32_t i = 0; i < n && i < 32; i++) {
      auto b = c.al_buffers.find(c.mem.read32(p + i * 4));
      if (b == c.al_buffers.end() || !b->second) continue;
      stream->pcm.insert(stream->pcm.end(), b->second->pcm.begin(), b->second->pcm.end());
      stream->rate = b->second->rate;
      stream->channels = b->second->channels;
    }
    if (it->second.voice) c.audio.stop(it->second.voice);
    it->second.voice = c.audio.play(stream, it->second.gain, false);
    c.ret(0);
  };
  F["_alSourceUnqueueBuffers"] = [&](Core& c) {
    uint32_t n = c.arg(1), p = c.arg(2);
    for (uint32_t i = 0; i < n && i < 32; i++) c.mem.write32(p + i * 4, 0);
    c.ret(0);
  };
  F["_alGetSourcei"] = [&](Core& c) {
    uint32_t src = c.arg(0), param = c.arg(1), out = c.arg(2);
    auto it = c.al_sources.find(src);
    int v = 0;
    if (it != c.al_sources.end()) {
      if (param == AL_SOURCE_STATE) {
        if (it->second.voice && c.audio.playing(it->second.voice)) v = AL_PLAYING;
        else v = it->second.voice ? AL_STOPPED : AL_INITIAL;
      } else if (param == AL_BUFFERS_PROCESSED) {
        v = 0;
      } else if (param == AL_BUFFERS_QUEUED) {
        v = 0;
      }
    }
    if (out) c.mem.write32(out, (uint32_t)v);
    c.ret(0);
  };
  F["_alGetSourcef"] = [](Core& c) { if (c.arg(2)) c.mem.write32(c.arg(2), 0); c.ret(0); };
  F["_alListenerf"] = [](Core& c) { c.ret(0); };
  F["_alListener3f"] = [](Core& c) { c.ret(0); };
  F["_alListenerfv"] = [](Core& c) { c.ret(0); };
  F["_alDistanceModel"] = [](Core& c) { c.ret(0); };
  F["_alDopplerFactor"] = [](Core& c) { c.ret(0); };
  F["_alSpeedOfSound"] = [](Core& c) { c.ret(0); };

  // ---- AudioFile: WAV, CAF and MP3 decoded from the bundle
  F["_AudioFileOpenURL"] = [](Core& c) {
    std::string path = url_path(c, c.arg(0));
    if (!path.empty()) {
      std::vector<uint8_t> bytes;
      auto clip = std::make_shared<AudioClip>();
      bool read_ok = read_bundle_file(c, path, bytes);
      if (read_ok && decode_audio(bytes, *clip)) {
        uint32_t h = c.guest_alloc(8);
        Core::AudioFileInfo af;
        af.clip = clip;
        af.sample_rate = clip->rate;
        af.channels = clip->channels;
        af.bits_per_channel = 16;
        af.bytes_per_frame = clip->channels * 2;
        c.audio_files[h] = af;
        c.mem.write32(c.arg(3), h);
        char b[200];
        snprintf(b, sizeof b, "open '%s' %u Hz %u ch, %u frames", path.c_str(), af.sample_rate, af.channels, clip->frames());
        aud_note(c, b);
        c.ret(0);
        return;
      }
      if (getenv("ASTRAL_AUDDBG")) {
        c.log += "\n[audio] cannot decode " + path;
        fprintf(stderr, "[audio] cannot decode '%s' read=%d bytes=%zu\n", path.c_str(), (int)read_ok, bytes.size());
      }
    }
    c.mem.write32(c.arg(3), 0);
    c.ret(-43);   // kAudioFileUnsupportedFileTypeError
  };
  F["_AudioFileClose"] = [](Core& c) { c.audio_files.erase(c.arg(0)); c.ret(0); };
  F["_AudioFileGetPropertyInfo"] = [](Core& c) {
    static const uint32_t kdfmt = 0x64666d74u, kbcnt = 0x62636e74u, kedur = 0x65647572u, kpkis = 0x706b6973u;
    static const uint32_t kpkub = 0x706b7562u, kpsze = 0x70737a65u, kpcnt = 0x70636e74u, koptm = 0x6f70746du;
    uint32_t prop = c.arg(1), size = 0;
    if (prop == kdfmt) size = 36;
    else if (prop == kbcnt) size = 4;
    else if (prop == kedur) size = 8;
    else if (prop == kpkis) size = 8;
    else if (prop == kpkub || prop == kpsze || prop == kpcnt || prop == koptm) size = 4;
    c.mem.write32(c.arg(2), size);
    if (c.arg(3)) c.mem.write32(c.arg(3), 0);
    c.ret(0);
  };
  F["_AudioFileGetProperty"] = [](Core& c) {
    static const uint32_t kdfmt = 0x64666d74u, kbcnt = 0x62636e74u, kedur = 0x65647572u;
    static const uint32_t kpkub = 0x706b7562u, kpsze = 0x70737a65u, kpcnt = 0x70636e74u, koptm = 0x6f70746du;
    auto it = c.audio_files.find(c.arg(0));
    if (it == c.audio_files.end() || !c.arg(3)) { c.ret(-43); return; }
    const Core::AudioFileInfo& af = it->second;
    uint32_t prop = c.arg(1), size = c.mem.read32(c.arg(2));
    if (prop == kdfmt && size >= 36) {
      wrf64(c, c.arg(3), (double)af.sample_rate);
      c.mem.write32(c.arg(3) + 8, 0x6c70636du);          // 'lpcm'
      c.mem.write32(c.arg(3) + 12, 12u);                 // signed int, packed
      c.mem.write32(c.arg(3) + 16, af.bytes_per_frame);  // bytesPerPacket
      c.mem.write32(c.arg(3) + 20, 1);                   // framesPerPacket
      c.mem.write32(c.arg(3) + 24, af.bytes_per_frame);  // bytesPerFrame
      c.mem.write32(c.arg(3) + 28, af.channels);
      c.mem.write32(c.arg(3) + 32, 16);
      c.ret(0);
    } else if (prop == kbcnt && size >= 4) {
      c.mem.write32(c.arg(3), af.clip ? (uint32_t)af.clip->pcm.size() * 2 : 0);
      c.ret(0);
    } else if (prop == kedur && size >= 8) {
      double dur = af.clip && af.sample_rate ? (double)af.clip->frames() / af.sample_rate : 0.0;
      wrf64(c, c.arg(3), dur);
      c.ret(0);
    } else if ((prop == kpkub || prop == kpsze) && size >= 4) {
      // One frame is one packet after decoding, and it never exceeds this.
      c.mem.write32(c.arg(3), af.bytes_per_frame);
      c.ret(0);
    } else if (prop == kpcnt && size >= 4) {
      c.mem.write32(c.arg(3), af.clip ? af.clip->frames() : 0);
      c.ret(0);
    } else if (prop == koptm && size >= 4) {
      c.mem.write32(c.arg(3), 1);
      c.ret(0);
    } else {
      aud_note(c, "property '" + fourcc(prop) + "' not handled (size " + std::to_string(size) + ")");
      c.ret(-43);   // kAudioFileUnsupportedPropertyError
    }
  };
  F["_AudioFileReadBytes"] = [](Core& c) {
    // AudioFileReadBytes(file, SInt64 inStartingByte, UInt32 *ioNumBytes, void *out).
    // The 64-bit start takes the r2:r3 pair and r1 is padding, so the two
    // pointers are the first two stack words. Reading them from r3 and r4 gave
    // the high half of the start offset (always 0): every sound was empty.
    auto it = c.audio_files.find(c.arg(0));
    const uint32_t size_ptr = c.arg(4), out = c.arg(5);
    const uint64_t start = (uint64_t)c.arg(2) | ((uint64_t)c.arg(3) << 32);
    uint32_t have = (it != c.audio_files.end() && it->second.clip) ? (uint32_t)it->second.clip->pcm.size() * 2 : 0;
    uint32_t from = start >= have ? have : (uint32_t)start;
    uint32_t want = size_ptr ? c.mem.read32(size_ptr) : 0;
    uint32_t n = std::min(want, have - from);
    if (n && out && it != c.audio_files.end() && it->second.clip) {
      c.mem.write_bytes(out, (const uint8_t*)it->second.clip->pcm.data() + from, n);
      c.audio_bytes[out] = it->second.clip;   // alBufferData reuses these bytes
    }
    if (size_ptr) c.mem.write32(size_ptr, n);
    aud_note(c, "readBytes start=" + std::to_string((unsigned long long)start) + " want=" + std::to_string(want) +
             " gave=" + std::to_string(n));
    c.ret(0);
  };
  F["_AudioFileReadPackets"] = [](Core& c) {
    auto it = c.audio_files.find(c.arg(0));
    if (it == c.audio_files.end() || !it->second.clip) {
      c.mem.write32(c.arg(2), 0); c.mem.write32(c.arg(6), 0); c.ret(-43); return;
    }
    const AudioClip& clip = *it->second.clip;
    uint64_t start = (uint64_t)c.arg(4) | ((uint64_t)c.arg(5) << 32);
    uint32_t want = c.mem.read32(c.arg(6));
    uint32_t total = clip.frames();
    if (start >= total) { c.mem.write32(c.arg(2), 0); c.mem.write32(c.arg(6), 0); c.ret(0); return; }
    uint32_t n = (uint32_t)std::min<uint64_t>(want, total - start);
    size_t bytes = (size_t)n * clip.channels * 2;
    c.mem.write_bytes(c.arg(7), clip.pcm.data() + (size_t)start * clip.channels, bytes);
    c.mem.write32(c.arg(2), (uint32_t)bytes);   // outNumBytes
    c.mem.write32(c.arg(6), n);                 // ioNumPackets
    aud_note(c, "readPackets want=" + std::to_string(want) + " gave=" + std::to_string(n) + " bytes=" + std::to_string(bytes));
    if (c.arg(3)) c.mem.write32(c.arg(3), 0);
    c.ret(0);
  };
  F["_AudioFileSetProperty"] = [](Core& c) { c.ret(0); };

  // ---- AudioQueue: a stream of buffers that the mixer plays in order
  F["_AudioQueueNewOutput"] = [&](Core& c) {
    uint32_t handle = c.guest_alloc(8);
    Core::AudioQueueState q;
    read_asbd(c, c.arg(0), q);
    q.callback = c.arg(1);
    q.user = c.arg(2);
    q.clip = std::make_shared<AudioClip>();
    q.clip->rate = q.rate;
    q.clip->channels = q.channels;
    q.voice = c.audio.open_stream(q.rate, q.channels);
    c.audio_queues[handle] = q;
    c.mem.write32(c.arg(6), handle);
    aud_note(c, "queue new " + std::to_string(q.rate) + " Hz " + std::to_string(q.channels) + " ch callback=" + hex(c.arg(1)));
    c.ret(0);
  };
  F["_AudioQueueDispose"] = [](Core& c) {
    auto it = c.audio_queues.find(c.arg(0));
    if (it != c.audio_queues.end()) { if (it->second.voice) c.audio.stop(it->second.voice); c.audio_queues.erase(it); }
    c.ret(0);
  };
  F["_AudioQueueAllocateBuffer"] = [](Core& c) {
    uint32_t size = c.arg(1), out = c.arg(2);
    uint32_t data = c.guest_alloc(size ? size : 1);
    uint32_t buf = c.guest_alloc(32);
    // AudioQueueBuffer, in the order the header gives it: the capacity, the
    // data pointer, the byte size the game fills in, then the user data.
    c.mem.write32(buf, size);              // mAudioDataBytesCapacity
    c.mem.write32(buf + 4, data);          // mAudioData
    c.mem.write32(buf + 8, 0);             // mAudioDataByteSize (the game sets it)
    c.mem.write32(buf + 12, 0);            // mUserData
    c.mem.write32(buf + 16, 0);            // mPacketDescriptionCapacity
    c.mem.write32(buf + 20, 0);            // mPacketDescriptions
    c.mem.write32(buf + 24, 0);            // mPacketDescriptionCount
    c.mem.write32(out, buf);
    aud_note(c, "queue buffer " + hex(buf) + " capacity " + std::to_string(size));
    c.ret(0);
  };
  F["_AudioQueueEnqueueBuffer"] = [&](Core& c) {
    uint32_t aq = c.arg(0), buf = c.arg(1);
    auto it = c.audio_queues.find(aq);
    if (it == c.audio_queues.end() || !buf) { c.ret(0); return; }
    Core::AudioQueueState& q = it->second;
    uint32_t size = c.mem.read32(buf + 8), data = c.mem.read32(buf + 4);
    aud_note(c, "enqueue call " + hex(aq) + " buf " + hex(buf) + " size " + std::to_string(size) + " data " + hex(data));
    uint32_t bpf = q.bytes_per_frame ? q.bytes_per_frame : 2 * (q.channels ? q.channels : 1);
    uint32_t bits = q.bits ? q.bits : 16;
    if (size && data) {
      std::vector<int16_t> pcm;
      size_t frames = size / bpf;
      pcm.resize(frames * q.channels);
      for (size_t f = 0; f < frames; f++)
        for (uint32_t ch = 0; ch < q.channels; ch++) {
          uint32_t a = data + (uint32_t)(f * bpf) + ch * (bits / 8);
          int16_t s = 0;
          if (bits == 8) s = (int16_t)(((int)c.mem.read8(a) - 128) * 256);
          else if (bits == 24) s = (int16_t)(((int)c.mem.read32(a) & 0xffffff) >> 8);
          else if (bits == 32) s = (int16_t)(c.mem.read32(a) >> 16);
          else s = (int16_t)c.mem.read16(a);
          pcm[f * q.channels + ch] = s;
        }
      if (!q.voice) q.voice = c.audio.open_stream(q.rate, q.channels);
      c.audio.append(q.voice, pcm.data(), pcm.size());
      aud_note(c, "enqueue " + std::to_string(frames) + " frames on " + hex(aq) + " voice " + std::to_string(q.voice));
    }
    // The callback fires when the sound in this buffer has played.
    if (q.callback) {
      uint32_t frames = bpf ? size / bpf : 0;
      c.audio_done.push_back({ c.audio.mixed_frames() + frames, q.callback, q.user, aq, buf });
    }
    c.ret(0);
  };
  F["_AudioQueueFreeBuffer"] = [](Core& c) { c.ret(0); };
  F["_AudioQueuePrime"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueFlush"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueReset"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueStart"] = [](Core& c) {
    aud_note(c, "queue start " + hex(c.arg(0)));
    c.ret(0);
    if (c.sound_flag_addr) c.audio_queue_started = true;
  };
  F["_AudioQueueStop"] = [](Core& c) {
    auto it = c.audio_queues.find(c.arg(0));
    if (it != c.audio_queues.end() && it->second.voice) c.audio.stop(it->second.voice);
    c.ret(0);
  };
  F["_AudioQueuePause"] = F["_AudioQueueStop"];
  F["_AudioQueueSetProperty"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueGetProperty"] = [](Core& c) { if (c.arg(2)) c.mem.write32(c.arg(2), 0); c.ret(0); };
  F["_AudioQueueGetPropertySize"] = [](Core& c) { c.mem.write32(c.arg(2), 4); c.ret(0); };
  F["_AudioQueueSetParameter"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueCreateTimeline"] = [](Core& c) { c.mem.write32(c.arg(2), c.guest_alloc(8)); c.ret(0); };
  F["_AudioQueueAddPropertyListener"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueRemovePropertyListener"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueNewInput"] = F["_AudioQueueNewOutput"];
  F["_AudioQueueGetCurrentTime"] = [](Core& c) { c.ret(0); };

  // ---- AudioSession: accept every call, audio always plays
  F["_AudioSessionInitialize"] = [](Core& c) { c.ret(0); };
  F["_AudioSessionSetActive"] = [](Core& c) { c.ret(0); };
  F["_AudioSessionSetActiveWithFlags"] = [](Core& c) { c.ret(0); };
  F["_AudioSessionGetProperty"] = [](Core& c) { if (c.arg(2)) c.mem.write32(c.arg(2), 0); c.ret(0); };
  F["_AudioSessionGetPropertySize"] = [](Core& c) { c.mem.write32(c.arg(2), 4); c.ret(0); };
  F["_AudioSessionSetProperty"] = [](Core& c) { c.ret(0); };
  F["_AudioSessionAddPropertyListener"] = [](Core& c) { c.ret(0); };

  // ---- AudioServices: short sounds made from a file
  F["_AudioServicesCreateSystemSoundID"] = [&](Core& c) {
    std::string path = url_path(c, c.arg(0));
    std::vector<uint8_t> bytes;
    auto clip = std::make_shared<AudioClip>();
    uint32_t id = 0;
    if (!path.empty() && read_bundle_file(c, path, bytes) && decode_audio(bytes, *clip)) {
      id = c.next_sound_id++;
      c.sound_ids[id] = clip;
    } else if (getenv("ASTRAL_AUDDBG")) {
      c.log += "\n[audio] system sound not decoded: '" + path + "'";
    }
    c.mem.write32(c.arg(1), id);
    c.ret(id ? 0 : -1);
  };
  F["_AudioServicesPlaySystemSound"] = [&](Core& c) {
    auto it = c.sound_ids.find(c.arg(0));
    if (it != c.sound_ids.end()) c.audio.play(it->second, 1.0f, false);
    aud_note(c, "play system sound " + std::to_string(c.arg(0)) + (it == c.sound_ids.end() ? " (unknown id)" : ""));
    c.ret(0);
  };
  F["_AudioServicesPlayAlertSound"] = F["_AudioServicesPlaySystemSound"];
  F["_AudioServicesDisposeSystemSoundID"] = [](Core& c) { c.sound_ids.erase(c.arg(0)); c.ret(0); };

  // ---- AVAudioPlayer: a decoded file with its own voice
  auto av_load = [&](Core& c, const std::shared_ptr<AudioClip>& clip) {
    if (!clip) { c.ret(0); return; }
    // A player without data still answers play/stop without a sound.
    uint32_t self = c.cpu.r[0];
    c.av_players[self] = clip;
    c.ret(self);
  };
  F["AVAudioPlayer|initWithContentsOfURL:error:"] = [&](Core& c) {
    std::string path = url_path(c, c.arg(0));
    std::vector<uint8_t> bytes;
    auto clip = std::make_shared<AudioClip>();
    if (!path.empty() && read_bundle_file(c, path, bytes) && decode_audio(bytes, *clip)) av_load(c, clip);
    else { if (getenv("ASTRAL_AUDDBG")) c.log += "\n[audio] AVAudioPlayer cannot open " + path; c.ret(0); }
  };
  F["AVAudioPlayer|initWithContentsOfFile:error:"] = F["AVAudioPlayer|initWithContentsOfURL:error:"];
  F["AVAudioPlayer|initWithData:error:"] = [&](Core& c) {
    uint32_t d = c.arg(0);
    uint32_t len = c.mem.read32(d + 4), p = c.mem.read32(d + 8);
    std::vector<uint8_t> bytes;
    if (len && p) {
      bytes.resize(len);
      for (uint32_t i = 0; i < len; i++) bytes[i] = c.mem.read8(p + i);
    }
    auto clip = std::make_shared<AudioClip>();
    if (!bytes.empty() && decode_audio(bytes, *clip)) av_load(c, clip);
    else c.ret(0);
  };
  F["AVAudioPlayer|play"] = [&](Core& c) {
    c.ret(1);
    uint32_t self = c.cpu.r[0];
    auto it = c.av_players.find(self);
    if (it == c.av_players.end() || !it->second) return;
    auto v = c.av_voices.find(self);
    if (v != c.av_voices.end() && v->second && c.audio.playing(v->second)) return;
    c.av_voices[self] = c.audio.play(it->second, 1.0f, false);
    aud_note(c, "AVAudioPlayer play voice " + std::to_string(c.av_voices[self]));
  };
  F["AVAudioPlayer|prepareToPlay"] = [](Core& c) { c.ret(1); };
  F["AVAudioPlayer|stop"] = [](Core& c) {
    c.ret(0);
    auto v = c.av_voices.find(c.cpu.r[0]);
    if (v != c.av_voices.end()) { c.audio.stop(v->second); v->second = 0; }
  };
  F["AVAudioPlayer|pause"] = F["AVAudioPlayer|stop"];
  F["AVAudioPlayer|isPlaying"] = [](Core& c) {
    auto v = c.av_voices.find(c.cpu.r[0]);
    c.ret(v != c.av_voices.end() && v->second && c.audio.playing(v->second) ? 1 : 0);
  };
  F["AVAudioPlayer|setVolume:"] = [](Core& c) {
    float g = c.oargf(0);
    auto v = c.av_voices.find(c.cpu.r[0]);
    if (v != c.av_voices.end() && v->second) c.audio.set_gain(v->second, g);
    c.ret(0);
  };
  F["AVAudioPlayer|setNumberOfLoops:"] = [](Core& c) {
    int loops = (int)c.arg(0);
    auto v = c.av_voices.find(c.cpu.r[0]);
    if (v != c.av_voices.end() && v->second) c.audio.set_loop(v->second, loops < 0);
    c.ret(0);
  };
  F["AVAudioPlayer|duration"] = [](Core& c) {
    auto it = c.av_players.find(c.cpu.r[0]);
    double d = (it != c.av_players.end() && it->second && it->second->rate) ? (double)it->second->frames() / it->second->rate : 0.0;
    uint64_t b; std::memcpy(&b, &d, 8); c.ret64(b);
  };
  F["AVAudioPlayer|currentTime"] = [](Core& c) { c.ret64(0); };
  F["AVAudioPlayer|setCurrentTime:"] = [](Core& c) { c.ret(0); };
  F["AVAudioPlayer|setDelegate:"] = [](Core& c) { c.ret(0); };

  // ---- AudioFileStream and ExtAudioFile (touch games stream with them)
  F["_AudioFileStreamOpen"] = [](Core& c) { uint32_t p = c.guest_alloc(4); c.mem.write32(p, 1); c.mem.write32(c.arg(3), p); c.ret(0); };
  F["_AudioFileStreamParseBytes"] = [](Core& c) { c.ret(0); };
  F["_AudioFileStreamClose"] = [](Core& c) { c.ret(0); };
  F["_AudioFileStreamGetProperty"] = [](Core& c) { if (c.arg(3)) c.mem.write32(c.arg(3), 0); c.ret(0); };
  F["_ExtAudioFileOpenURL"] = F["_AudioFileOpenURL"];
  F["_ExtAudioFileRead"] = [](Core& c) { if (c.arg(1)) c.mem.write32(c.arg(1), 0); c.ret(0); };
  F["_ExtAudioFileDispose"] = [](Core& c) { c.ret(0); };
  F["_ExtAudioFileSetProperty"] = [](Core& c) { c.ret(0); };
  F["_ExtAudioFileGetProperty"] = [](Core& c) { c.ret(0); };
}

}  // namespace astral
