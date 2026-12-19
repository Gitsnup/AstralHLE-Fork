// AstralHLE core (C#): sound HLE. AudioFile decodes WAV, CAF and MP3 from the
// bundle, OpenAL and AudioQueue feed the software mixer, and AVAudioPlayer and
// AudioServices work the same way. The app plays the mixed stream itself.
// Port of app/src/main/cpp/objc_hle_audio.cpp.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AstralHLE;

public partial class Core
{
    // File-local helpers of objc_hle_audio.cpp.
    private static class ObjcHleAudioLocal
    {
        public static uint al_gen_buffers_next = 1;
        public static uint al_gen_sources_next = 1;
        private static bool aud_dbg_init = false;
        private static bool aud_dbg_val = false;

        public static void wr64(Core c, uint addr, ulong v) { c.mem.write32(addr, (uint)v); c.mem.write32(addr + 4, (uint)(v >> 32)); }
        public static void wrf64(Core c, uint addr, double d) { ulong b = (ulong)BitConverter.DoubleToInt64Bits(d); wr64(c, addr, b); }

        // A path from an NSString or an NSURL. An NSURL keeps an NSString in its first
        // ivar, so reading the object as a string gives garbage: the path map is the
        // answer for every URL this core made.
        public static string url_path(Core c, uint url)
        {
            if (url == 0) return "";
            if (c.url_paths.TryGetValue(url, out string known)) return known;
            string p = c.nsstring_read(c.mem.read32(url + 4));
            if (p.Length != 0) return p;
            return c.nsstring_read(url);
        }

        public static AudioClip clip_from_guest(Core c, uint data, uint size, uint channels, uint bits)
        {
            AudioClip clip = new AudioClip();
            clip.channels = channels != 0 ? channels : 1;
            clip.rate = 44100;
            uint bps = bits / 8;
            if (bps == 0) bps = 2;
            uint frames = size / (bps * clip.channels);
            int count = (int)(frames * clip.channels);
            for (int k = 0; k < count; k++) clip.pcm.Add(0);
            for (uint f = 0; f < frames; f++)
                for (uint ch = 0; ch < clip.channels; ch++)
                {
                    uint a = data + (f * clip.channels + ch) * bps;
                    short s = 0;
                    if (bps == 1) s = (short)(((int)c.mem.read8(a) - 128) * 256);
                    else if (bps == 2) s = (short)c.mem.read16(a);
                    else s = (short)(c.mem.read32(a) >> 16);
                    clip.pcm[(int)(f * clip.channels + ch)] = s;
                }
            return clip;
        }

        // The guest's AudioStreamBasicDescription at `fmt`.
        public static void read_asbd(Core c, uint fmt, AudioQueueState q)
        {
            if (fmt == 0) return;
            ulong b = (ulong)c.mem.read32(fmt) | ((ulong)c.mem.read32(fmt + 4) << 32);
            double sr = BitConverter.UInt64BitsToDouble(b);
            if (sr > 1000 && sr < 200000) q.rate = (uint)(sr + 0.5);
            uint ch = c.mem.read32(fmt + 28);
            if (ch >= 1 && ch <= 8) q.channels = ch;
            uint bpf = c.mem.read32(fmt + 24);
            uint bits = c.mem.read32(fmt + 32);
            if (bits != 0) q.bits = bits;
            if (bpf != 0) q.bytes_per_frame = bpf;
            else q.bytes_per_frame = (q.bits / 8) * q.channels;
        }

        public static int play_clip(Core c, AudioClip clip, float gain, bool loop)
        {
            if (clip == null) return 0;
            return c.audio.play(clip, gain, loop);
        }

        // ASTRAL_AUDDBG=1: name the sound call that ran, so a silent game can be traced.
        public static bool aud_dbg()
        {
            if (!aud_dbg_init)
            {
                aud_dbg_val = Environment.GetEnvironmentVariable("ASTRAL_AUDDBG") != null;
                aud_dbg_init = true;
            }
            return aud_dbg_val;
        }

        // An AudioFile property id is four characters: 'dfmt', 'bcnt' and so on.
        public static string fourcc(uint v)
        {
            var sb = new StringBuilder();
            for (int i = 3; i >= 0; i--)
            {
                char ch = (char)((v >> (8 * i)) & 0xff);
                sb.Append((ch >= 32 && ch < 127) ? ch : '?');
            }
            return sb.ToString();
        }

        public static void aud_note(Core c, string s) { if (aud_dbg()) c.log.Append("\n[audio] " + s); }

        // The decoded PCM of a clip as little-endian 16-bit bytes.
        public static byte[] pcm_bytes(AudioClip clip)
        {
            byte[] b = new byte[clip.pcm.Count * 2];
            for (int i = 0; i < clip.pcm.Count; i++)
            {
                b[i * 2] = (byte)clip.pcm[i];
                b[i * 2 + 1] = (byte)(clip.pcm[i] >> 8);
            }
            return b;
        }
    }

    public void install_objc_hle_audio(Fwd F)
    {
        // ---- OpenAL: buffers and sources are real objects in the mixer
        const uint AL_FORMAT_MONO8 = 0x1100, AL_FORMAT_MONO16 = 0x1101;
        const uint AL_FORMAT_STEREO8 = 0x1102, AL_FORMAT_STEREO16 = 0x1103;
        const uint AL_BUFFER = 0x1009, AL_LOOPING = 0x1007, AL_GAIN = 0x100A;
        const uint AL_SOURCE_STATE = 0x1010, AL_INITIAL = 0x1011, AL_PLAYING = 0x1012,
                   AL_STOPPED = 0x1014, AL_BUFFERS_PROCESSED = 0x1016,
                   AL_BUFFERS_QUEUED = 0x1015;

        F["_alcOpenDevice"] = (Core c) => { c.ret(1); };
        F["_alcGetProcAddress"] = (Core c) =>
        {
            string n = c.mem.cstring(c.arg(1), 100);
            string under = "_" + n;
            bool found = c.fns.ContainsKey(under);
            c.ret(found ? c.trap_addr(under) : 0u);
        };
        F["_alGetProcAddress"] = F["_alcGetProcAddress"];
        F["_alcCloseDevice"] = (Core c) => { c.ret(1); };
        F["_alcCreateContext"] = (Core c) => { c.ret(1); };
        F["_alcMakeContextCurrent"] = (Core c) => { c.ret(1); };
        F["_alcDestroyContext"] = (Core c) => { c.ret(0); };
        F["_alcGetError"] = (Core c) => { c.ret(0); };
        F["_alGetError"] = (Core c) => { c.ret(0); };
        F["_alGenBuffers"] = (Core c) =>
        {
            uint n = c.arg(0), p = c.arg(1);
            for (uint i = 0; i < n && i < 256; i++)
            {
                uint id = ObjcHleAudioLocal.al_gen_buffers_next++;
                c.al_buffers[id] = new AudioClip();
                c.mem.write32(p + i * 4, id);
            }
            c.ret(0);
        };
        F["_alGenSources"] = (Core c) =>
        {
            uint n = c.arg(0), p = c.arg(1);
            for (uint i = 0; i < n && i < 256; i++)
            {
                uint id = ObjcHleAudioLocal.al_gen_sources_next++;
                c.al_sources[id] = default;
                c.mem.write32(p + i * 4, id);
            }
            c.ret(0);
        };
        F["_alDeleteBuffers"] = (Core c) => { c.al_buffers.Remove(c.arg(1)); c.ret(0); };
        F["_alDeleteSources"] = (Core c) => { c.al_sources.Remove(c.arg(1)); c.ret(0); };
        F["_alIsBuffer"] = (Core c) => { c.ret(c.al_buffers.ContainsKey(c.arg(0)) ? 1u : 0u); };
        F["_alIsSource"] = (Core c) => { c.ret(c.al_sources.ContainsKey(c.arg(0)) ? 1u : 0u); };
        F["_alBufferData"] = (Core c) =>
        {
            uint buf = c.arg(0), format = c.arg(1), data = c.arg(2), size = c.arg(3), freq = c.arg(4);
            uint ch = 1, bits = 16;
            if (format == AL_FORMAT_STEREO8) { ch = 2; bits = 8; }
            else if (format == AL_FORMAT_STEREO16) { ch = 2; bits = 16; }
            else if (format == AL_FORMAT_MONO8) { ch = 1; bits = 8; }
            AudioClip clip = ObjcHleAudioLocal.clip_from_guest(c, data, size, ch, bits);
            clip.rate = freq != 0 ? freq : 44100;
            // Bytes that came from AudioFileReadBytes keep the file's own rate and
            // channel count. A game with a stereo OpenAL device uploads a mono file's
            // bytes unchanged and still calls them stereo.
            if (c.audio_bytes.TryGetValue(data, out AudioClip known) && known != null && (long)known.pcm.Count * 2 == (long)size) clip = known;
            c.al_buffers[buf] = clip;
            ObjcHleAudioLocal.aud_note(c, "alBufferData buffer=" + buf + " format=" + hex(format) + " data=" + hex(data) +
                " size=" + size + " freq=" + freq + " -> " + clip.channels + " ch, " + clip.frames() + " frames, " + clip.rate +
                " Hz from " + c.symbol_near(c.cpu.r[14] & ~1u));
            c.ret(0);
        };
        F["_alBufferDataStatic"] = F["_alBufferData"];
        F["_alBufferi"] = (Core c) => { c.ret(0); };
        F["_alBufferf"] = (Core c) => { c.ret(0); };
        F["_alSourcei"] = (Core c) =>
        {
            uint src = c.arg(0), param = c.arg(1), value = c.arg(2);
            if (!c.al_sources.TryGetValue(src, out AlSource s)) { c.ret(0); return; }
            if (param == AL_BUFFER)
            {
                s.buffer = value;
                if (s.voice != 0) { c.audio.stop(s.voice); s.voice = 0; }
            }
            else if (param == AL_LOOPING)
            {
                s.loop = value != 0;
                if (s.voice != 0) c.audio.set_loop(s.voice, s.loop);
            }
            c.al_sources[src] = s;
            c.ret(0);
        };
        F["_alSourcef"] = (Core c) =>
        {
            uint src = c.arg(0), param = c.arg(1);
            float v = c.oargf(2);
            if (c.al_sources.TryGetValue(src, out AlSource s) && param == AL_GAIN)
            {
                s.gain = v;
                if (s.voice != 0) c.audio.set_gain(s.voice, v);
                c.al_sources[src] = s;
            }
            c.ret(0);
        };
        F["_alSourcefv"] = (Core c) => { c.ret(0); };
        F["_alSource3f"] = (Core c) => { c.ret(0); };
        F["_alSourcePlay"] = (Core c) =>
        {
            uint src = c.arg(0);
            if (c.al_sources.TryGetValue(src, out AlSource s))
            {
                if (c.al_buffers.TryGetValue(s.buffer, out AudioClip b) && b != null)
                {
                    if (s.voice != 0) c.audio.stop(s.voice);
                    s.voice = ObjcHleAudioLocal.play_clip(c, b, s.gain, s.loop);
                    c.al_sources[src] = s;
                    ObjcHleAudioLocal.aud_note(c, "alSourcePlay source " + hex(c.arg(0)) + " voice " + s.voice);
                }
                else
                {
                    ObjcHleAudioLocal.aud_note(c, "alSourcePlay source " + hex(c.arg(0)) + " has no buffer (" + s.buffer + ")");
                }
            }
            c.ret(0);
        };
        F["_alSourceStop"] = (Core c) =>
        {
            uint src = c.arg(0);
            if (c.al_sources.TryGetValue(src, out AlSource s) && s.voice != 0)
            {
                c.audio.stop(s.voice);
                s.voice = 0;
                c.al_sources[src] = s;
            }
            c.ret(0);
        };
        F["_alSourcePause"] = F["_alSourceStop"];
        F["_alSourceRewind"] = F["_alSourceStop"];
        F["_alSourceQueueBuffers"] = (Core c) =>
        {
            uint src = c.arg(0), n = c.arg(1), p = c.arg(2);
            if (!c.al_sources.TryGetValue(src, out AlSource s) || n == 0) { c.ret(0); return; }
            AudioClip stream = new AudioClip();
            if (c.al_buffers.TryGetValue(s.buffer, out AudioClip baseClip) && baseClip != null)
            {
                stream.pcm = new List<short>(baseClip.pcm);
                stream.rate = baseClip.rate;
                stream.channels = baseClip.channels;
            }
            for (uint i = 0; i < n && i < 32; i++)
            {
                if (!c.al_buffers.TryGetValue(c.mem.read32(p + i * 4), out AudioClip b) || b == null) continue;
                stream.pcm.AddRange(b.pcm);
                stream.rate = b.rate;
                stream.channels = b.channels;
            }
            if (s.voice != 0) c.audio.stop(s.voice);
            s.voice = c.audio.play(stream, s.gain, false);
            c.al_sources[src] = s;
            c.ret(0);
        };
        F["_alSourceUnqueueBuffers"] = (Core c) =>
        {
            uint n = c.arg(1), p = c.arg(2);
            for (uint i = 0; i < n && i < 32; i++) c.mem.write32(p + i * 4, 0);
            c.ret(0);
        };
        F["_alGetSourcei"] = (Core c) =>
        {
            uint src = c.arg(0), param = c.arg(1), outAddr = c.arg(2);
            int v = 0;
            if (c.al_sources.TryGetValue(src, out AlSource s))
            {
                if (param == AL_SOURCE_STATE)
                {
                    if (s.voice != 0 && c.audio.playing(s.voice)) v = (int)AL_PLAYING;
                    else v = s.voice != 0 ? (int)AL_STOPPED : (int)AL_INITIAL;
                }
                else if (param == AL_BUFFERS_PROCESSED)
                {
                    v = 0;
                }
                else if (param == AL_BUFFERS_QUEUED)
                {
                    v = 0;
                }
            }
            if (outAddr != 0) c.mem.write32(outAddr, (uint)v);
            c.ret(0);
        };
        F["_alGetSourcef"] = (Core c) => { if (c.arg(2) != 0) c.mem.write32(c.arg(2), 0); c.ret(0); };
        F["_alListenerf"] = (Core c) => { c.ret(0); };
        F["_alListener3f"] = (Core c) => { c.ret(0); };
        F["_alListenerfv"] = (Core c) => { c.ret(0); };
        F["_alDistanceModel"] = (Core c) => { c.ret(0); };
        F["_alDopplerFactor"] = (Core c) => { c.ret(0); };
        F["_alSpeedOfSound"] = (Core c) => { c.ret(0); };

        // ---- AudioFile: WAV, CAF and MP3 decoded from the bundle
        F["_AudioFileOpenURL"] = (Core c) =>
        {
            string path = ObjcHleAudioLocal.url_path(c, c.arg(0));
            if (path.Length != 0)
            {
                AudioClip clip = new AudioClip();
                bool read_ok = read_bundle_file(path, out byte[] bytes);
                if (read_ok && AudioEngine.decode_audio(bytes, out clip))
                {
                    uint h = c.guest_alloc(8);
                    AudioFileInfo af = new AudioFileInfo();
                    af.clip = clip;
                    af.sample_rate = clip.rate;
                    af.channels = clip.channels;
                    af.bits_per_channel = 16;
                    af.bytes_per_frame = clip.channels * 2;
                    c.audio_files[h] = af;
                    c.mem.write32(c.arg(3), h);
                    string b = "open '" + path + "' " + af.sample_rate + " Hz " + af.channels + " ch, " + clip.frames() + " frames";
                    ObjcHleAudioLocal.aud_note(c, b);
                    c.ret(0);
                    return;
                }
                if (Environment.GetEnvironmentVariable("ASTRAL_AUDDBG") != null)
                {
                    c.log.Append("\n[audio] cannot decode " + path);
                    Console.Error.Write($"[audio] cannot decode '{path}' read={(read_ok ? 1 : 0)} bytes={bytes.Length}\n");
                }
            }
            c.mem.write32(c.arg(3), 0);
            c.ret(unchecked((uint)(-43)));   // kAudioFileUnsupportedFileTypeError
        };
        F["_AudioFileClose"] = (Core c) => { c.audio_files.Remove(c.arg(0)); c.ret(0); };
        F["_AudioFileGetPropertyInfo"] = (Core c) =>
        {
            const uint kdfmt = 0x64666d74u, kbcnt = 0x62636e74u, kedur = 0x65647572u, kpkis = 0x706b6973u;
            const uint kpkub = 0x706b7562u, kpsze = 0x70737a65u, kpcnt = 0x70636e74u, koptm = 0x6f70746du;
            uint prop = c.arg(1), size = 0;
            if (prop == kdfmt) size = 36;
            else if (prop == kbcnt) size = 4;
            else if (prop == kedur) size = 8;
            else if (prop == kpkis) size = 8;
            else if (prop == kpkub || prop == kpsze || prop == kpcnt || prop == koptm) size = 4;
            c.mem.write32(c.arg(2), size);
            if (c.arg(3) != 0) c.mem.write32(c.arg(3), 0);
            c.ret(0);
        };
        F["_AudioFileGetProperty"] = (Core c) =>
        {
            const uint kdfmt = 0x64666d74u, kbcnt = 0x62636e74u, kedur = 0x65647572u;
            const uint kpkub = 0x706b7562u, kpsze = 0x70737a65u, kpcnt = 0x70636e74u, koptm = 0x6f70746du;
            if (!c.audio_files.TryGetValue(c.arg(0), out AudioFileInfo af) || c.arg(3) == 0) { c.ret(unchecked((uint)(-43))); return; }
            uint prop = c.arg(1), size = c.mem.read32(c.arg(2));
            if (prop == kdfmt && size >= 36)
            {
                ObjcHleAudioLocal.wrf64(c, c.arg(3), (double)af.sample_rate);
                c.mem.write32(c.arg(3) + 8, 0x6c70636du);          // 'lpcm'
                c.mem.write32(c.arg(3) + 12, 12u);                 // signed int, packed
                c.mem.write32(c.arg(3) + 16, af.bytes_per_frame);  // bytesPerPacket
                c.mem.write32(c.arg(3) + 20, 1);                   // framesPerPacket
                c.mem.write32(c.arg(3) + 24, af.bytes_per_frame);  // bytesPerFrame
                c.mem.write32(c.arg(3) + 28, af.channels);
                c.mem.write32(c.arg(3) + 32, 16);
                c.ret(0);
            }
            else if (prop == kbcnt && size >= 4)
            {
                c.mem.write32(c.arg(3), af.clip != null ? (uint)af.clip.pcm.Count * 2 : 0);
                c.ret(0);
            }
            else if (prop == kedur && size >= 8)
            {
                double dur = af.clip != null && af.sample_rate != 0 ? (double)af.clip.frames() / af.sample_rate : 0.0;
                ObjcHleAudioLocal.wrf64(c, c.arg(3), dur);
                c.ret(0);
            }
            else if ((prop == kpkub || prop == kpsze) && size >= 4)
            {
                // One frame is one packet after decoding, and it never exceeds this.
                c.mem.write32(c.arg(3), af.bytes_per_frame);
                c.ret(0);
            }
            else if (prop == kpcnt && size >= 4)
            {
                c.mem.write32(c.arg(3), af.clip != null ? af.clip.frames() : 0);
                c.ret(0);
            }
            else if (prop == koptm && size >= 4)
            {
                c.mem.write32(c.arg(3), 1);
                c.ret(0);
            }
            else
            {
                ObjcHleAudioLocal.aud_note(c, "property '" + ObjcHleAudioLocal.fourcc(prop) + "' not handled (size " + size + ")");
                c.ret(unchecked((uint)(-43)));   // kAudioFileUnsupportedPropertyError
            }
        };
        F["_AudioFileReadBytes"] = (Core c) =>
        {
            // AudioFileReadBytes(file, SInt64 inStartingByte, UInt32 *ioNumBytes, void *out).
            // The 64-bit start takes the r2:r3 pair and r1 is padding, so the two
            // pointers are the first two stack words.
            bool has = c.audio_files.TryGetValue(c.arg(0), out AudioFileInfo af);
            uint size_ptr = c.arg(4), outAddr = c.arg(5);
            ulong start = (ulong)c.arg(2) | ((ulong)c.arg(3) << 32);
            uint have = (has && af.clip != null) ? (uint)af.clip.pcm.Count * 2 : 0;
            uint from = start >= have ? have : (uint)start;
            uint want = size_ptr != 0 ? c.mem.read32(size_ptr) : 0;
            uint n = Math.Min(want, have - from);
            if (n != 0 && outAddr != 0 && has && af.clip != null)
            {
                byte[] pc = ObjcHleAudioLocal.pcm_bytes(af.clip);
                c.mem.write_bytes(outAddr, pc, (int)from, (int)n);
                c.audio_bytes[outAddr] = af.clip;   // alBufferData reuses these bytes
            }
            if (size_ptr != 0) c.mem.write32(size_ptr, n);
            ObjcHleAudioLocal.aud_note(c, "readBytes start=" + start + " want=" + want + " gave=" + n);
            c.ret(0);
        };
        F["_AudioFileReadPackets"] = (Core c) =>
        {
            if (!c.audio_files.TryGetValue(c.arg(0), out AudioFileInfo af) || af.clip == null)
            {
                c.mem.write32(c.arg(2), 0); c.mem.write32(c.arg(6), 0); c.ret(unchecked((uint)(-43))); return;
            }
            AudioClip clip = af.clip;
            ulong start = (ulong)c.arg(4) | ((ulong)c.arg(5) << 32);
            uint want = c.mem.read32(c.arg(6));
            uint total = clip.frames();
            if (start >= total) { c.mem.write32(c.arg(2), 0); c.mem.write32(c.arg(6), 0); c.ret(0); return; }
            uint n = (uint)Math.Min((ulong)want, (ulong)(total - start));
            int bytes = (int)n * (int)clip.channels * 2;
            if (bytes > 0)
            {
                byte[] pc = ObjcHleAudioLocal.pcm_bytes(clip);
                c.mem.write_bytes(c.arg(7), pc, (int)(start * clip.channels * 2), bytes);
            }
            c.mem.write32(c.arg(2), (uint)bytes);   // outNumBytes
            c.mem.write32(c.arg(6), n);             // ioNumPackets
            ObjcHleAudioLocal.aud_note(c, "readPackets want=" + want + " gave=" + n + " bytes=" + bytes);
            if (c.arg(3) != 0) c.mem.write32(c.arg(3), 0);
            c.ret(0);
        };
        F["_AudioFileSetProperty"] = (Core c) => { c.ret(0); };

        // ---- AudioQueue: a stream of buffers that the mixer plays in order
        F["_AudioQueueNewOutput"] = (Core c) =>
        {
            uint handle = c.guest_alloc(8);
            AudioQueueState q = new AudioQueueState();
            ObjcHleAudioLocal.read_asbd(c, c.arg(0), q);
            q.callback = c.arg(1);
            q.user = c.arg(2);
            q.clip = new AudioClip();
            q.clip.rate = q.rate;
            q.clip.channels = q.channels;
            q.voice = c.audio.open_stream(q.rate, q.channels);
            c.audio_queues[handle] = q;
            c.mem.write32(c.arg(6), handle);
            ObjcHleAudioLocal.aud_note(c, "queue new " + q.rate + " Hz " + q.channels + " ch callback=" + hex(c.arg(1)));
            c.ret(0);
        };
        F["_AudioQueueDispose"] = (Core c) =>
        {
            uint aq = c.arg(0);
            if (c.audio_queues.TryGetValue(aq, out AudioQueueState q))
            {
                if (q.voice != 0) c.audio.stop(q.voice);
                c.audio_queues.Remove(aq);
            }
            c.ret(0);
        };
        F["_AudioQueueAllocateBuffer"] = (Core c) =>
        {
            uint size = c.arg(1), outAddr = c.arg(2);
            uint data = c.guest_alloc(size != 0 ? size : 1);
            uint buf = c.guest_alloc(32);
            // AudioQueueBuffer, in the order the header gives it: the capacity, the
            // data pointer, the byte size the game fills in, then the user data.
            c.mem.write32(buf, size);              // mAudioDataBytesCapacity
            c.mem.write32(buf + 4, data);          // mAudioData
            c.mem.write32(buf + 8, 0);             // mAudioDataByteSize (the game sets it)
            c.mem.write32(buf + 12, 0);            // mUserData
            c.mem.write32(buf + 16, 0);            // mPacketDescriptionCapacity
            c.mem.write32(buf + 20, 0);            // mPacketDescriptions
            c.mem.write32(buf + 24, 0);            // mPacketDescriptionCount
            c.mem.write32(outAddr, buf);
            ObjcHleAudioLocal.aud_note(c, "queue buffer " + hex(buf) + " capacity " + size);
            c.ret(0);
        };
        F["_AudioQueueEnqueueBuffer"] = (Core c) =>
        {
            uint aq = c.arg(0), buf = c.arg(1);
            if (!c.audio_queues.TryGetValue(aq, out AudioQueueState q) || buf == 0) { c.ret(0); return; }
            uint size = c.mem.read32(buf + 8), data = c.mem.read32(buf + 4);
            ObjcHleAudioLocal.aud_note(c, "enqueue call " + hex(aq) + " buf " + hex(buf) + " size " + size + " data " + hex(data));
            uint bpf = q.bytes_per_frame != 0 ? q.bytes_per_frame : 2 * (q.channels != 0 ? q.channels : 1);
            uint bits = q.bits != 0 ? q.bits : 16;
            if (size != 0 && data != 0)
            {
                int frames = (int)(size / bpf);
                int chan = (int)q.channels;
                short[] pcm = new short[frames * chan];
                for (int f = 0; f < frames; f++)
                    for (uint ch = 0; ch < q.channels; ch++)
                    {
                        uint a = data + (uint)(f * bpf) + ch * (bits / 8);
                        short s = 0;
                        if (bits == 8) s = (short)(((int)c.mem.read8(a) - 128) * 256);
                        else if (bits == 24) s = (short)(((int)c.mem.read32(a) & 0xffffff) >> 8);
                        else if (bits == 32) s = (short)(c.mem.read32(a) >> 16);
                        else s = (short)c.mem.read16(a);
                        pcm[f * chan + (int)ch] = s;
                    }
                if (q.voice == 0) q.voice = c.audio.open_stream(q.rate, q.channels);
                c.audio.append(q.voice, pcm, pcm.Length);
                ObjcHleAudioLocal.aud_note(c, "enqueue " + frames + " frames on " + hex(aq) + " voice " + q.voice);
            }
            // The callback fires when the sound in this buffer has played.
            if (q.callback != 0)
            {
                uint frames = bpf != 0 ? size / bpf : 0;
                c.audio_done.Add(new AudioDone { due = c.audio.mixed_frames() + frames, cb = q.callback, user = q.user, queue = aq, buffer = buf });
            }
            c.ret(0);
        };
        F["_AudioQueueFreeBuffer"] = (Core c) => { c.ret(0); };
        F["_AudioQueuePrime"] = (Core c) => { c.ret(0); };
        F["_AudioQueueFlush"] = (Core c) => { c.ret(0); };
        F["_AudioQueueReset"] = (Core c) => { c.ret(0); };
        F["_AudioQueueStart"] = (Core c) =>
        {
            ObjcHleAudioLocal.aud_note(c, "queue start " + hex(c.arg(0)));
            c.ret(0);
            if (c.sound_flag_addr != 0) c.audio_queue_started = true;
        };
        F["_AudioQueueStop"] = (Core c) =>
        {
            if (c.audio_queues.TryGetValue(c.arg(0), out AudioQueueState q) && q.voice != 0) c.audio.stop(q.voice);
            c.ret(0);
        };
        F["_AudioQueuePause"] = F["_AudioQueueStop"];
        F["_AudioQueueSetProperty"] = (Core c) => { c.ret(0); };
        F["_AudioQueueGetProperty"] = (Core c) => { if (c.arg(2) != 0) c.mem.write32(c.arg(2), 0); c.ret(0); };
        F["_AudioQueueGetPropertySize"] = (Core c) => { c.mem.write32(c.arg(2), 4); c.ret(0); };
        F["_AudioQueueSetParameter"] = (Core c) => { c.ret(0); };
        F["_AudioQueueCreateTimeline"] = (Core c) => { c.mem.write32(c.arg(2), c.guest_alloc(8)); c.ret(0); };
        F["_AudioQueueAddPropertyListener"] = (Core c) => { c.ret(0); };
        F["_AudioQueueRemovePropertyListener"] = (Core c) => { c.ret(0); };
        F["_AudioQueueNewInput"] = F["_AudioQueueNewOutput"];
        F["_AudioQueueGetCurrentTime"] = (Core c) => { c.ret(0); };

        // ---- AudioSession: accept every call, audio always plays
        F["_AudioSessionInitialize"] = (Core c) => { c.ret(0); };
        F["_AudioSessionSetActive"] = (Core c) => { c.ret(0); };
        F["_AudioSessionSetActiveWithFlags"] = (Core c) => { c.ret(0); };
        F["_AudioSessionGetProperty"] = (Core c) => { if (c.arg(2) != 0) c.mem.write32(c.arg(2), 0); c.ret(0); };
        F["_AudioSessionGetPropertySize"] = (Core c) => { c.mem.write32(c.arg(2), 4); c.ret(0); };
        F["_AudioSessionSetProperty"] = (Core c) => { c.ret(0); };
        F["_AudioSessionAddPropertyListener"] = (Core c) => { c.ret(0); };

        // ---- AudioServices: short sounds made from a file
        F["_AudioServicesCreateSystemSoundID"] = (Core c) =>
        {
            string path = ObjcHleAudioLocal.url_path(c, c.arg(0));
            AudioClip clip = new AudioClip();
            uint id = 0;
            if (path.Length != 0 && read_bundle_file(path, out byte[] bytes) && AudioEngine.decode_audio(bytes, out clip))
            {
                id = c.next_sound_id++;
                c.sound_ids[id] = clip;
            }
            else if (Environment.GetEnvironmentVariable("ASTRAL_AUDDBG") != null)
            {
                c.log.Append("\n[audio] system sound not decoded: '" + path + "'");
            }
            c.mem.write32(c.arg(1), id);
            c.ret(id != 0 ? 0u : 0xFFFFFFFFu);
        };
        F["_AudioServicesPlaySystemSound"] = (Core c) =>
        {
            bool found = c.sound_ids.TryGetValue(c.arg(0), out AudioClip clip);
            if (found) c.audio.play(clip, 1.0f, false);
            ObjcHleAudioLocal.aud_note(c, "play system sound " + c.arg(0) + (!found ? " (unknown id)" : ""));
            c.ret(0);
        };
        F["_AudioServicesPlayAlertSound"] = F["_AudioServicesPlaySystemSound"];
        F["_AudioServicesDisposeSystemSoundID"] = (Core c) => { c.sound_ids.Remove(c.arg(0)); c.ret(0); };

        // ---- AVAudioPlayer: a decoded file with its own voice
        void av_load(Core c, AudioClip clip)
        {
            if (clip == null) { c.ret(0); return; }
            // A player without data still answers play/stop without a sound.
            uint self = c.cpu.r[0];
            c.av_players[self] = clip;
            c.ret(self);
        }
        F["AVAudioPlayer|initWithContentsOfURL:error:"] = (Core c) =>
        {
            string path = ObjcHleAudioLocal.url_path(c, c.arg(0));
            AudioClip clip = new AudioClip();
            if (path.Length != 0 && read_bundle_file(path, out byte[] bytes) && AudioEngine.decode_audio(bytes, out clip)) av_load(c, clip);
            else
            {
                if (Environment.GetEnvironmentVariable("ASTRAL_AUDDBG") != null) c.log.Append("\n[audio] AVAudioPlayer cannot open " + path);
                c.ret(0);
            }
        };
        F["AVAudioPlayer|initWithContentsOfFile:error:"] = F["AVAudioPlayer|initWithContentsOfURL:error:"];
        F["AVAudioPlayer|initWithData:error:"] = (Core c) =>
        {
            uint d = c.arg(0);
            uint len = c.mem.read32(d + 4), p = c.mem.read32(d + 8);
            byte[] bytes = null;
            if (len != 0 && p != 0)
            {
                bytes = new byte[len];
                for (uint i = 0; i < len; i++) bytes[i] = c.mem.read8(p + i);
            }
            AudioClip clip = new AudioClip();
            if (bytes != null && bytes.Length != 0 && AudioEngine.decode_audio(bytes, out clip)) av_load(c, clip);
            else c.ret(0);
        };
        F["AVAudioPlayer|play"] = (Core c) =>
        {
            c.ret(1);
            uint self = c.cpu.r[0];
            if (!c.av_players.TryGetValue(self, out AudioClip clip) || clip == null) return;
            if (c.av_voices.TryGetValue(self, out int voice) && voice != 0 && c.audio.playing(voice)) return;
            c.av_voices[self] = c.audio.play(clip, 1.0f, false);
            ObjcHleAudioLocal.aud_note(c, "AVAudioPlayer play voice " + c.av_voices[self]);
        };
        F["AVAudioPlayer|prepareToPlay"] = (Core c) => { c.ret(1); };
        F["AVAudioPlayer|stop"] = (Core c) =>
        {
            c.ret(0);
            uint self = c.cpu.r[0];
            if (c.av_voices.TryGetValue(self, out int v)) { c.audio.stop(v); c.av_voices[self] = 0; }
        };
        F["AVAudioPlayer|pause"] = F["AVAudioPlayer|stop"];
        F["AVAudioPlayer|isPlaying"] = (Core c) =>
        {
            bool ok = c.av_voices.TryGetValue(c.cpu.r[0], out int v) && v != 0 && c.audio.playing(v);
            c.ret(ok ? 1u : 0u);
        };
        F["AVAudioPlayer|setVolume:"] = (Core c) =>
        {
            float g = c.oargf(0);
            if (c.av_voices.TryGetValue(c.cpu.r[0], out int v) && v != 0) c.audio.set_gain(v, g);
            c.ret(0);
        };
        F["AVAudioPlayer|setNumberOfLoops:"] = (Core c) =>
        {
            int loops = (int)c.arg(0);
            if (c.av_voices.TryGetValue(c.cpu.r[0], out int v) && v != 0) c.audio.set_loop(v, loops < 0);
            c.ret(0);
        };
        F["AVAudioPlayer|duration"] = (Core c) =>
        {
            double d = 0.0;
            if (c.av_players.TryGetValue(c.cpu.r[0], out AudioClip clip) && clip != null && clip.rate != 0)
                d = (double)clip.frames() / clip.rate;
            ulong b = (ulong)BitConverter.DoubleToInt64Bits(d);
            c.ret64(b);
        };
        F["AVAudioPlayer|currentTime"] = (Core c) => { c.ret64(0); };
        F["AVAudioPlayer|setCurrentTime:"] = (Core c) => { c.ret(0); };
        F["AVAudioPlayer|setDelegate:"] = (Core c) => { c.ret(0); };

        // ---- AudioFileStream and ExtAudioFile (touch games stream with them)
        F["_AudioFileStreamOpen"] = (Core c) => { uint p = c.guest_alloc(4); c.mem.write32(p, 1); c.mem.write32(c.arg(3), p); c.ret(0); };
        F["_AudioFileStreamParseBytes"] = (Core c) => { c.ret(0); };
        F["_AudioFileStreamClose"] = (Core c) => { c.ret(0); };
        F["_AudioFileStreamGetProperty"] = (Core c) => { if (c.arg(3) != 0) c.mem.write32(c.arg(3), 0); c.ret(0); };
        F["_ExtAudioFileOpenURL"] = F["_AudioFileOpenURL"];
        F["_ExtAudioFileRead"] = (Core c) => { if (c.arg(1) != 0) c.mem.write32(c.arg(1), 0); c.ret(0); };
        F["_ExtAudioFileDispose"] = (Core c) => { c.ret(0); };
        F["_ExtAudioFileSetProperty"] = (Core c) => { c.ret(0); };
        F["_ExtAudioFileGetProperty"] = (Core c) => { c.ret(0); };
    }
}
