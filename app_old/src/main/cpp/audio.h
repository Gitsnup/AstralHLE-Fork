// AstralHLE core: sound files, the mixer and the PCM ring the app plays.
#pragma once
#include <cstdint>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

namespace astral {

// One decoded sound: interleaved 16-bit samples at its own rate and channel count.
struct AudioClip {
  std::vector<int16_t> pcm;
  uint32_t rate = 44100;
  uint32_t channels = 1;
  uint32_t frames() const { return channels ? (uint32_t)(pcm.size() / channels) : 0; }
};

// Decodes a sound held in memory: WAV (RIFF), CAF (PCM) or MP3.
bool decode_audio(const std::vector<uint8_t>& data, AudioClip& out);

// Mixes playing sounds into one 44.1 kHz stereo stream. The app drains the
// stream with read(); the guest never waits for the sound device.
class AudioEngine {
 public:
  static constexpr uint32_t kRate = 44100;
  static constexpr uint32_t kChannels = 2;

  AudioEngine();
  ~AudioEngine();

  // Adds `frames` stereo frames of mixed sound (silence when nothing plays).
  void mix(uint32_t frames);
  // Copies up to `max_samples` interleaved samples; returns the count copied.
  uint32_t read(int16_t* out, uint32_t max_samples);
  uint32_t available() const;

  // A voice is one playing instance of a clip. Returns its number (never 0).
  int play(std::shared_ptr<AudioClip> clip, float gain = 1.0f, bool loop = false);
  // Starts a silent voice that the caller appends sound to (streaming queues).
  int open_stream(uint32_t rate, uint32_t channels, float gain = 1.0f);
  bool append(int voice, const int16_t* samples, size_t count);
  void stop(int voice);
  bool playing(int voice) const;
  void set_gain(int voice, float gain);
  void set_loop(int voice, bool loop);

  uint64_t mixed_frames() const { return mixed_frames_; }
  uint64_t voices_started() const { return started_; }
  int peak() const { return peak_; }
  std::string stats();

 private:
  struct Voice {
    std::shared_ptr<AudioClip> clip;
    double pos = 0;      // read position in source frames
    double step = 1;     // source frames per output frame
    float gain = 1;
    bool loop = false, playing = false;
  };

  mutable std::mutex mu_;
  std::map<int, Voice> voices_;
  int next_voice_ = 1;
  std::vector<int16_t> ring_;   // interleaved stereo output waiting for the app
  uint64_t rd_ = 0, wr_ = 0;    // sample counters (wrapped by the ring size)
  uint64_t mixed_frames_ = 0, started_ = 0;
  int peak_ = 0;
  FILE* dump_ = nullptr;        // ASTRAL_AUDIO_DUMP: the mixed stream as a WAV file
  uint32_t dump_samples_ = 0;
  void dump_write(const int16_t* samples, size_t count);
};

}  // namespace astral
