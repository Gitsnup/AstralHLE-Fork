// AstralHLE core: HLE for OpenAL and AudioToolbox (AudioFile/AudioQueue/AudioSession).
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

void install_objc_hle_audio(Fwd& F) {
  F["_alSource3f"] = [](Core& c) { c.ret(0); };
  F["_alSourcefv"] = [](Core& c) { c.ret(0); };
  F["_alSourcei"] = [](Core& c) { c.ret(0); };
  F["_alListenerfv"] = [](Core& c) { c.ret(0); };
  // ---- OpenGLES 1.1: recorded, not rendered (rendering passes through on the device)

  // ---- OpenAL: stubbed success, no audio yet
  F["_alcOpenDevice"] = [](Core& c) { c.ret(1); };
  F["_alcGetProcAddress"] = [](Core& c) {
    // Resolve an extension entry point to the matching HLE trap so that calls
    // through the returned pointer dispatch normally.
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
  F["_alGenBuffers"] = [](Core& c) { uint32_t n = c.arg(0), p = c.arg(1); for (uint32_t i = 0; i < n && i < 64; i++) c.mem.write32(p + i * 4, i + 1); };
  F["_alGenSources"] = F["_alGenBuffers"];
  F["_alDeleteBuffers"] = [](Core& c) { c.ret(0); };
  F["_alDeleteSources"] = [](Core& c) { c.ret(0); };
  F["_alIsBuffer"] = [](Core& c) { c.ret(1); };
  F["_alIsSource"] = [](Core& c) { c.ret(1); };
  F["_alBufferData"] = [](Core& c) { c.ret(0); };
  F["_alBufferi"] = [](Core& c) { c.ret(0); };
  F["_alBufferf"] = [](Core& c) { c.ret(0); };
  F["_alSourcei"] = [](Core& c) { c.ret(0); };
  F["_alSourcef"] = [](Core& c) { c.ret(0); };
  F["_alSourcePlay"] = [](Core& c) { c.ret(0); };
  F["_alSourceStop"] = [](Core& c) { c.ret(0); };
  F["_alSourcePause"] = [](Core& c) { c.ret(0); };
  F["_alSourceQueueBuffers"] = [](Core& c) { c.ret(0); };
  F["_alSourceUnqueueBuffers"] = [](Core& c) { c.ret(0); };
  F["_alGetSourcei"] = [](Core& c) { c.mem.write32(c.arg(2), 0); };
  F["_alGetSourcef"] = [](Core& c) { c.mem.write32(c.arg(2), 0); };
  F["_alListenerf"] = [](Core& c) { c.ret(0); };
  F["_alListenerfv"] = [](Core& c) { c.ret(0); };
  F["_alDistanceModel"] = [](Core& c) { c.ret(0); };
  F["_alDopplerFactor"] = [](Core& c) { c.ret(0); };
  F["_alSpeedOfSound"] = [](Core& c) { c.ret(0); };

  // ---- AudioToolbox: success codes, no audio yet
  // ---- AudioFile: real WAV/PCM decoding from files inside the bundle
  auto wav_parse = [](const std::vector<uint8_t>& d, Core::AudioFileInfo& out) -> bool {
    if (d.size() < 44 || std::memcmp(d.data(), "RIFF", 4) != 0) return false;
    size_t i = 12;
    while (i + 8 <= d.size()) {
      char id[4]; memcpy(id, d.data() + i, 4);
      uint32_t sz = d[i+4] | (d[i+5] << 8) | (d[i+6] << 16) | ((uint32_t)d[i+7] << 24);
      if (!std::memcmp(id, "fmt ", 4) && i + 24 <= d.size()) {
        uint16_t fmt = d[i+8] | (d[i+9] << 8);
        uint16_t ch = d[i+10] | (d[i+11] << 8);
        uint32_t rate = d[i+12] | (d[i+13] << 8) | (d[i+14] << 16) | ((uint32_t)d[i+15] << 24);
        uint16_t bps = d[i+22] | (d[i+23] << 8);
        if (fmt != 1 && fmt != 3) return false;   // PCM or float only
        out.sample_rate = rate; out.channels = ch; out.bits_per_channel = bps;
        out.bytes_per_frame = ch * (bps / 8);
      } else if (!std::memcmp(id, "data", 4)) {
        size_t avail = d.size() - (i + 8);
        size_t take = std::min<size_t>(sz, avail);
        out.pcm.assign(d.begin() + (i + 8), d.begin() + (i + 8) + take);
        if (!out.sample_rate) { out.sample_rate = 44100; out.channels = 1; out.bits_per_channel = 16; out.bytes_per_frame = 2; }
        return true;
      }
      i += 8 + sz + (sz & 1);
    }
    return false;
  };
  F["_AudioFileOpenURL"] = [&wav_parse](Core& c) {
    uint32_t url = c.arg(0);
    std::string path = nsstring_read(c, url);
    if (path.empty()) {   // NSURL object: ivar 0 often holds the path string
      path = nsstring_read(c, c.mem.read32(url + 4));
    }
    if (!path.empty()) {
      uint32_t h = c.guest_alloc(8);
      Core::AudioFileInfo af;
      std::vector<uint8_t> bytes;
      if (read_bundle_file(c, path, bytes) && wav_parse(bytes, af)) {
        c.audio_files[h] = std::move(af);
        c.mem.write32(c.arg(3), h);
        c.ret(0);
        return;
      }
    }
    c.mem.write32(c.arg(3), 0);
    c.ret(-43);   // kAudioFileUnsupportedFileTypeError
  };
  F["_AudioFileClose"] = [](Core& c) { c.audio_files.erase(c.arg(0)); c.ret(0); };
  F["_AudioFileGetPropertyInfo"] = [](Core& c) {
    static const uint32_t kdfmt = 0x64666d74u, kbcnt = 0x62636e74u, kedur = 0x65647572u, kpkis = 0x706b6973u;
    uint32_t prop = c.arg(1), size = 0;
    if (prop == kdfmt) size = 36;
    else if (prop == kbcnt) size = 4;
    else if (prop == kedur) size = 8;
    else if (prop == kpkis) size = 8;
    c.mem.write32(c.arg(2), size);
    if (c.arg(3)) c.mem.write32(c.arg(3), 0);
    c.ret(0);
  };
  F["_AudioFileGetProperty"] = [](Core& c) {
    static const uint32_t kdfmt = 0x64666d74u, kbcnt = 0x62636e74u, kedur = 0x65647572u, kpkis = 0x706b6973u;
    auto it = c.audio_files.find(c.arg(0));
    if (it == c.audio_files.end() || !c.arg(3)) { c.ret(-43); return; }
    const Core::AudioFileInfo& af = it->second;
    uint32_t prop = c.arg(1), size = c.mem.read32(c.arg(2));
    auto wr32 = [&](uint32_t a, uint32_t v) { c.mem.write32(a, v); };
    auto wr64d = [&](uint32_t a, double d) { uint64_t rb; std::memcpy(&rb, &d, 8); wr32(a, (uint32_t)rb); wr32(a + 4, (uint32_t)(rb >> 32)); };
    if (prop == kdfmt && size >= 36) {
      wr64d(c.arg(3), (double)af.sample_rate);
      wr32(c.arg(3) + 8, 0x6c70636du);          // 'lpcm'
      wr32(c.arg(3) + 12, af.bits_per_channel == 32 ? 9u : 12u);   // float: IsFloat|Packed, int: Signed|Packed
      wr32(c.arg(3) + 16, af.bytes_per_frame);  // bytesPerPacket
      wr32(c.arg(3) + 20, 1);                   // framesPerPacket
      wr32(c.arg(3) + 24, af.bytes_per_frame);  // bytesPerFrame
      wr32(c.arg(3) + 28, af.channels);
      wr32(c.arg(3) + 32, af.bits_per_channel);
      c.ret(0);
    } else if (prop == kbcnt && size >= 4) {
      wr32(c.arg(3), (uint32_t)af.pcm.size());
      c.ret(0);
    } else if (prop == kedur && size >= 8) {
      double dur = af.bytes_per_frame ? (double)af.pcm.size() / af.bytes_per_frame / af.sample_rate : 0.0;
      wr64d(c.arg(3), dur);
      c.ret(0);
    } else {
      c.ret(-43);   // kAudioFileUnsupportedPropertyError
    }
  };
  F["_AudioFileReadBytes"] = [](Core& c) { c.mem.write32(c.arg(4), 0); c.ret(0); };
  F["_AudioFileReadPackets"] = [](Core& c) {
    auto it = c.audio_files.find(c.arg(0));
    if (it == c.audio_files.end()) { c.mem.write32(c.arg(2), 0); c.mem.write32(c.arg(6), 0); c.ret(-43); return; }
    uint64_t start = (uint64_t)c.arg(4) | ((uint64_t)c.arg(5) << 32);
    uint32_t want = c.mem.read32(c.arg(6));
    uint32_t frames = it->second.bytes_per_frame ? it->second.pcm.size() / it->second.bytes_per_frame : 0;
    if (start >= frames) { c.mem.write32(c.arg(2), 0); c.mem.write32(c.arg(6), 0); c.ret(0); return; }
    uint32_t n = std::min<uint64_t>(want, frames - start);
    size_t bytes = (size_t)n * it->second.bytes_per_frame;
    c.mem.write_bytes(c.arg(7), it->second.pcm.data() + (size_t)start * it->second.bytes_per_frame, bytes);
    c.mem.write32(c.arg(2), n);   // outNumPackets
    c.mem.write32(c.arg(6), n);   // ioNumPackets
    if (c.arg(3)) c.mem.write32(c.arg(3), 0);   // packet descriptions: none for PCM
    c.ret(0);
  };
  F["_AudioFileSetProperty"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueNewOutput"] = [](Core& c) { c.mem.write32(c.arg(3), c.guest_alloc(8)); c.ret(0); };
  F["_AudioQueueDispose"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueAllocateBuffer"] = [](Core& c) {
    uint32_t size = c.arg(1), out = c.arg(2);
    uint32_t data = c.guest_alloc(size ? size : 1);
    uint32_t buf = c.guest_alloc(24);
    c.mem.write32(buf, 0);                 // userData
    c.mem.write32(buf + 4, size);          // mAudioDataBytesCapacity
    c.mem.write32(buf + 8, data);          // mAudioData
    c.mem.write32(buf + 12, 0);            // mAudioDataByteSize
    c.mem.write32(buf + 16, 0);            // mUserData
    c.mem.write32(out, buf);
    c.ret(0);
  };
  F["_AudioQueueEnqueueBuffer"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueFreeBuffer"] = [](Core& c) { c.ret(0); };
  F["_AudioQueuePrime"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueStart"] = [](Core& c) {
    c.ret(0);
    // the sound engine starts right after the loading states finish; signal it
    // a few frames later so the game's init path takes the normal boot sequence
    if (c.sound_flag_addr) c.audio_queue_started = true;
  };
  F["_AudioQueueStop"] = [](Core& c) { c.ret(0); };
  F["_AudioQueuePause"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueSetProperty"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueGetProperty"] = [](Core& c) { c.mem.write32(c.arg(2), 0); c.ret(0); };
  F["_AudioQueueGetPropertySize"] = [](Core& c) { c.mem.write32(c.arg(2), 4); c.ret(0); };
  F["_AudioQueueSetParameter"] = [](Core& c) { c.ret(0); };
  F["_AudioQueueCreateTimeline"] = [](Core& c) { c.mem.write32(c.arg(2), c.guest_alloc(8)); c.ret(0); };
  F["_AudioQueueAddPropertyListener"] = [](Core& c) { c.ret(0); };
  F["_AudioSessionInitialize"] = [](Core& c) { c.ret(0); };
  F["_AudioSessionSetActive"] = [](Core& c) { c.ret(0); };
  F["_AudioSessionGetProperty"] = [](Core& c) { c.mem.write32(c.arg(2), 0); c.ret(0); };
  F["_AudioSessionGetPropertySize"] = [](Core& c) { c.mem.write32(c.arg(2), 4); c.ret(0); };
  F["_AudioSessionSetProperty"] = [](Core& c) { c.ret(0); };

}

}  // namespace astral
