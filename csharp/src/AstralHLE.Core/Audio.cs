// AstralHLE core (C#): sound files, the mixer and the PCM ring the app plays.
// Port of app/src/main/cpp/audio.h and audio.cpp. MP3 decoding uses NLayer
// (the C++ vendored dr_mp3.h).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NLayer;

namespace AstralHLE;

// One decoded sound: interleaved 16-bit samples at its own rate and channel count.
public sealed class AudioClip
{
    public List<short> pcm = new List<short>();
    public uint rate = 44100;
    public uint channels = 1;
    public uint frames() { return channels != 0 ? (uint)(pcm.Count / (int)channels) : 0; }
}

// Mixes playing sounds into one 44.1 kHz stereo stream. The app drains the
// stream with read(); the guest never waits for the sound device.
public sealed class AudioEngine
{
    public const uint kRate = 44100;
    public const uint kChannels = 2;

    private sealed class Voice
    {
        public AudioClip clip;
        public double pos = 0;      // read position in source frames
        public double step = 1;     // source frames per output frame
        public float gain = 1;
        public bool loop = false, playing = false;
    }

    private readonly object mu_ = new object();
    private readonly SortedDictionary<int, Voice> voices_ = new SortedDictionary<int, Voice>();
    private int next_voice_ = 1;
    private readonly short[] ring_;   // interleaved stereo output waiting for the app
    private ulong rd_ = 0, wr_ = 0;   // sample counters (wrapped by the ring size)
    private ulong mixed_frames_ = 0, started_ = 0;
    private int peak_ = 0;
    private FileStream dump_ = null;        // ASTRAL_AUDIO_DUMP: the mixed stream as a WAV file
    private uint dump_samples_ = 0;

    private const uint kRingSamples = 1u << 18;   // about 3 seconds of stereo
    private const uint kRingMask = kRingSamples - 1;

    // ---- decoding (decode_wav / decode_caf / decode_mp3 in audio.cpp)

    private static uint le32(byte[] p, int o) { return (uint)(p[o] | (p[o + 1] << 8) | (p[o + 2] << 16) | (p[o + 3] << 24)); }
    private static ushort le16(byte[] p, int o) { return (ushort)(p[o] | (p[o + 1] << 8)); }
    private static uint be32(byte[] p, int o) { return ((uint)p[o] << 24) | ((uint)p[o + 1] << 16) | ((uint)p[o + 2] << 8) | p[o + 3]; }

    private static bool tag(byte[] d, int o, string s)
    {
        if (o < 0 || o + s.Length > d.Length) return false;
        for (int k = 0; k < s.Length; k++) if (d[o + k] != (byte)s[k]) return false;
        return true;
    }

    // Converts one sample of any common PCM layout to 16-bit.
    private static short to_s16(byte[] p, int o, uint bits, bool is_float, bool big_endian, bool is_signed)
    {
        if (is_float && bits == 32)
        {
            uint b = big_endian ? be32(p, o) : le32(p, o);
            float f = BitConverter.UInt32BitsToSingle(b);
            float v = f * 32767.0f;
            if (v > 32767.0f) v = 32767.0f;
            if (v < -32768.0f) v = -32768.0f;
            return (short)v;
        }
        if (bits == 8)
        {
            int v = is_signed ? (int)(sbyte)p[o] : (int)p[o] - 128;
            return (short)(v * 256);
        }
        if (bits == 16)
        {
            ushort u = big_endian ? (ushort)((p[o] << 8) | p[o + 1]) : le16(p, o);
            return (short)u;
        }
        if (bits == 24)
        {
            int v = big_endian ? ((p[o] << 16) | (p[o + 1] << 8) | p[o + 2]) : (p[o] | (p[o + 1] << 8) | (p[o + 2] << 16));
            if ((v & 0x800000) != 0) v -= 0x1000000;
            return (short)(v >> 8);
        }
        if (bits == 32)
        {
            int v = (int)(big_endian ? be32(p, o) : le32(p, o));
            return (short)(v >> 16);
        }
        return 0;
    }

    // IMA ADPCM step and index tables, as in the IMA reference algorithm.
    private static readonly short[] kImaStep = {
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37, 41, 45, 50, 55, 60, 66,
        73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190, 209, 230, 253, 279, 307, 337, 371, 408, 449,
        494, 544, 598, 658, 724, 796, 876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272,
        2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845, 8630, 9493,
        10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767};
    private static readonly sbyte[] kImaIndex = { -1, -1, -1, -1, 2, 4, 6, 8, -1, -1, -1, -1, 2, 4, 6, 8 };

    // Apple IMA4: one 34-byte packet holds 64 samples of one channel. The header
    // packs the first sample in the top 9 bits and the step index in the low 7.
    // The low nibble of each byte comes first.
    private static void decode_ima4_packet(byte[] d, int o, short[] decoded)
    {
        ushort header = (ushort)((d[o] << 8) | d[o + 1]);
        int index = header & 0x7f;
        if (index > 88) index = 88;
        int pred = (short)((header >> 7) << 7);
        int step = kImaStep[index];
        for (int b = 0; b < 32; b++)
        {
            for (int half = 0; half < 2; half++)
            {
                int nib = (d[o + 2 + b] >> (half * 4)) & 0xf;
                int diff = step >> 3;
                if ((nib & 4) != 0) diff += step;
                if ((nib & 2) != 0) diff += step >> 1;
                if ((nib & 1) != 0) diff += step >> 2;
                pred += (nib & 8) != 0 ? -diff : diff;
                if (pred > 32767) pred = 32767;
                if (pred < -32768) pred = -32768;
                decoded[b * 2 + half] = (short)pred;
                index += kImaIndex[nib];
                if (index < 0) index = 0;
                if (index > 88) index = 88;
                step = kImaStep[index];
            }
        }
    }

    private static bool decode_wav(byte[] d, AudioClip outClip)
    {
        if (d.Length < 44 || !tag(d, 0, "RIFF") || !tag(d, 8, "WAVE")) return false;
        uint rate = 0, channels = 0, bits = 0;
        bool is_float = false;
        int i = 12;
        while (i + 8 <= d.Length)
        {
            int id = i;
            uint sz = le32(d, i + 4);
            int body = i + 8;
            if (tag(d, id, "fmt ") && i + 24 <= d.Length)
            {
                ushort fmt = le16(d, body);
                channels = le16(d, body + 2);
                rate = le32(d, body + 4);
                bits = le16(d, body + 14);
                is_float = fmt == 3;
                if (fmt != 1 && fmt != 3 && fmt != 0xFFFE) return false;
            }
            else if (tag(d, id, "data"))
            {
                int avail = d.Length - (i + 8);
                int take = (int)Math.Min((ulong)(sz != 0 ? sz : (uint)avail), (ulong)avail);
                if (rate == 0 || channels == 0 || bits == 0) return false;
                uint bytes_per = bits / 8, frame_bytes = bytes_per * channels;
                if (frame_bytes == 0) return false;
                outClip.rate = rate;
                outClip.channels = channels;
                for (int off = 0; off + (int)frame_bytes <= take; off += (int)frame_bytes)
                    for (uint ch = 0; ch < channels; ch++)
                        outClip.pcm.Add(to_s16(d, body + off + (int)(ch * bytes_per), bits, is_float, false, true));
                return outClip.pcm.Count != 0;
            }
            i += 8 + (int)sz + (int)(sz & 1);
        }
        return false;
    }

    // Apple's Core Audio Format. The sound files in old games are 'lpcm' in every
    // common sample layout, or Apple IMA4, the 4:1 compressed form that most of
    // them use for music and effects.
    private static bool decode_caf(byte[] d, AudioClip outClip)
    {
        if (d.Length < 8 || !tag(d, 0, "caff")) return false;
        int i = 8;
        uint rate = 0, channels = 0, bits = 0, flags = 0;
        uint bytes_per_packet = 0, frames_per_packet = 1;
        bool have_desc = false, ima4 = false;
        while (i + 12 <= d.Length)
        {
            uint chunk = be32(d, i);
            ulong size = ((ulong)be32(d, i + 4) << 32) | be32(d, i + 8);
            int body = i + 12;
            var nm = new StringBuilder();
            for (int k = 3; k >= 0; k--)
            {
                char ch = (char)((chunk >> (8 * k)) & 0xff);
                nm.Append(ch);
            }
            string name = nm.ToString();
            if (size == 0xFFFFFFFFFFFFFFFFUL) size = (ulong)(d.Length - body);   // "to the end"
            if ((ulong)body + size > (ulong)d.Length) size = (ulong)(d.Length - body);
            if (name == "desc" && size >= 32)
            {
                ulong rb = 0;
                for (int k = 0; k < 8; k++) rb = (rb << 8) | d[body + k];
                double sr = BitConverter.UInt64BitsToDouble(rb);
                rate = (uint)(sr + 0.5);
                string fmt = Encoding.Latin1.GetString(d, body + 8, 4);
                flags = be32(d, body + 12);
                channels = be32(d, body + 24);
                bits = be32(d, body + 28);
                bytes_per_packet = be32(d, body + 16);
                frames_per_packet = be32(d, body + 20);
                ima4 = fmt == "ima4";
                if (!ima4 && fmt != "lpcm") return false;   // other codecs are not supported
                have_desc = true;
            }
            else if (name == "data" && have_desc)
            {
                int start = body + 4;   // 4-byte edit count
                if ((ulong)start > (ulong)body + size) return false;
                int take = (int)((ulong)body + size) - start;
                if (rate == 0 || channels == 0) return false;
                outClip.rate = rate;
                outClip.channels = channels;
                if (ima4)
                {
                    // One packet is 34 bytes per channel, channel after channel, and holds
                    // frames_packet samples of each.
                    uint fpp = frames_per_packet != 0 ? frames_per_packet : 64;
                    ulong packet_bytes = bytes_per_packet != 0 ? bytes_per_packet : (ulong)34 * channels;
                    if (packet_bytes == 0 || fpp > 64) return false;
                    short[] decoded = new short[64];
                    short[] pkt = new short[(int)(fpp * channels)];
                    for (ulong off = 0; off + packet_bytes <= (ulong)take; off += packet_bytes)
                    {
                        for (uint ch = 0; ch < channels; ch++)
                        {
                            decode_ima4_packet(d, (int)((ulong)start + off + (ulong)ch * 34), decoded);
                            for (uint f = 0; f < fpp; f++) pkt[(int)(f * channels + ch)] = decoded[f];
                        }
                        for (int k = 0; k < pkt.Length; k++) outClip.pcm.Add(pkt[k]);
                    }
                    return outClip.pcm.Count != 0;
                }
                uint bytes_per = bits / 8, frame_bytes = bytes_per * channels;
                if (frame_bytes == 0) return false;
                bool is_float = (flags & 1) != 0, big = (flags & 2) != 0;
                for (int off = 0; off + (int)frame_bytes <= take; off += (int)frame_bytes)
                    for (uint ch = 0; ch < channels; ch++)
                        outClip.pcm.Add(to_s16(d, start + off + (int)(ch * bytes_per), bits, is_float, big, true));
                return outClip.pcm.Count != 0;
            }
            // No padding: the files put the next header right after the declared
            // bytes.
            i = (int)((ulong)body + size);
        }
        return false;
    }

    private static bool decode_mp3(byte[] d, AudioClip outClip)
    {
        try
        {
            using (var ms = new MemoryStream(d, false))
            using (var mp = new MpegFile(ms))
            {
                uint rate = (uint)mp.SampleRate;
                uint ch = (uint)mp.Channels;
                if (rate == 0 || ch == 0) return false;
                var pcm = new List<short>();
                byte[] buf = new byte[16384];
                while (true)
                {
                    int n = mp.ReadSamplesInt16(buf, 0, buf.Length);
                    if (n <= 0) break;
                    for (int i = 0; i + 1 < n; i += 2)
                        pcm.Add((short)(buf[i] | (buf[i + 1] << 8)));
                }
                if (pcm.Count == 0) return false;
                outClip.rate = rate;
                outClip.channels = ch;
                outClip.pcm = pcm;
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    // Decodes a sound held in memory: WAV (RIFF), CAF (PCM, IMA4) or MP3.
    public static bool decode_audio(byte[] data, out AudioClip outClip)
    {
        outClip = new AudioClip();
        if (data.Length < 8) return false;
        if (decode_wav(data, outClip)) return true;
        if (decode_caf(data, outClip)) return true;
        if (decode_mp3(data, outClip)) return true;
        return false;
    }

    // ---- engine

    private static void put_le32(byte[] p, int o, uint v) { p[o] = (byte)v; p[o + 1] = (byte)(v >> 8); p[o + 2] = (byte)(v >> 16); p[o + 3] = (byte)(v >> 24); }
    private static void put_le16(byte[] p, int o, ushort v) { p[o] = (byte)v; p[o + 1] = (byte)(v >> 8); }

    public AudioEngine()
    {
        ring_ = new short[kRingSamples];
        string path = Environment.GetEnvironmentVariable("ASTRAL_AUDIO_DUMP");
        if (!string.IsNullOrEmpty(path))
        {
            try
            {
                dump_ = new FileStream(path, FileMode.Create, FileAccess.ReadWrite);
                byte[] h = new byte[44];
                Encoding.ASCII.GetBytes("RIFF").CopyTo(h, 0);
                Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(h, 8);
                put_le32(h, 16, 16);
                put_le16(h, 20, 1);            // PCM
                put_le16(h, 22, (ushort)kChannels);
                put_le32(h, 24, kRate);
                put_le32(h, 28, kRate * kChannels * 2);
                put_le16(h, 32, (ushort)(kChannels * 2));
                put_le16(h, 34, 16);
                Encoding.ASCII.GetBytes("data").CopyTo(h, 36);
                dump_.Write(h, 0, 44);
            }
            catch
            {
                dump_ = null;
            }
        }
    }

    ~AudioEngine()
    {
        close_dump();
    }

    private void close_dump()
    {
        lock (mu_)
        {
            if (dump_ == null) return;
            long bytes = dump_.Length - 44;
            if (bytes < 0) bytes = 0;
            dump_.Seek(4, SeekOrigin.Begin);
            byte[] v = new byte[4];
            put_le32(v, 0, (uint)(36 + bytes));
            dump_.Write(v, 0, 4);
            dump_.Seek(40, SeekOrigin.Begin);
            put_le32(v, 0, (uint)bytes);
            dump_.Write(v, 0, 4);
            dump_.Dispose();
            dump_ = null;
        }
    }

    // A voice is one playing instance of a clip. Returns its number (never 0).
    public int play(AudioClip clip, float gain = 1.0f, bool loop = false)
    {
        if (clip == null || clip.pcm.Count == 0 || clip.channels == 0) return 0;
        lock (mu_)
        {
            int id = next_voice_++;
            Voice v = new Voice();
            v.clip = clip;
            v.step = (double)v.clip.rate / (double)kRate;
            if (v.step <= 0) v.step = 1;
            v.gain = gain;
            v.loop = loop;
            v.playing = true;
            voices_[id] = v;
            started_++;
            return id;
        }
    }

    // Starts a silent voice that the caller appends sound to (streaming queues).
    public int open_stream(uint rate, uint channels, float gain = 1.0f)
    {
        AudioClip clip = new AudioClip();
        clip.rate = rate != 0 ? rate : kRate;
        clip.channels = channels != 0 ? channels : 1;
        lock (mu_)
        {
            int id = next_voice_++;
            Voice v = new Voice();
            v.clip = clip;
            v.step = (double)v.clip.rate / (double)kRate;
            v.gain = gain;
            v.playing = true;
            voices_[id] = v;
            started_++;
            return id;
        }
    }

    public bool append(int voice, short[] samples, int count)
    {
        if (samples == null || count == 0) return false;
        lock (mu_)
        {
            if (!voices_.TryGetValue(voice, out Voice v) || v.clip == null) return false;
            for (int i = 0; i < count && i < samples.Length; i++) v.clip.pcm.Add(samples[i]);
            v.playing = true;
            return true;
        }
    }

    public void stop(int voice)
    {
        lock (mu_)
        {
            if (voices_.TryGetValue(voice, out Voice v)) v.playing = false;
        }
    }

    public bool playing(int voice)
    {
        lock (mu_)
        {
            return voices_.TryGetValue(voice, out Voice v) && v.playing;
        }
    }

    public void set_gain(int voice, float gain)
    {
        lock (mu_)
        {
            if (voices_.TryGetValue(voice, out Voice v)) v.gain = gain;
        }
    }

    public void set_loop(int voice, bool loop)
    {
        lock (mu_)
        {
            if (voices_.TryGetValue(voice, out Voice v)) v.loop = loop;
        }
    }

    // Adds `frames` stereo frames of mixed sound (silence when nothing plays).
    public void mix(uint frames)
    {
        if (frames == 0) return;
        short[] outArr;
        lock (mu_)
        {
            ulong free_samples = (ulong)kRingSamples - (wr_ - rd_);
            if (free_samples < 2) return;
            ulong room = free_samples / 2;
            if (room < frames) frames = (uint)room;
            if (frames == 0) return;
            outArr = new short[(int)frames * 2];
            for (uint f = 0; f < frames; f++)
            {
                float l = 0, r = 0;
                foreach (var kv in voices_)
                {
                    Voice v = kv.Value;
                    if (!v.playing || v.clip == null) continue;
                    AudioClip c = v.clip;
                    uint n = c.frames();
                    if (n == 0) continue;   // an empty stream waits for its first buffer
                    if (v.pos >= (double)n)
                    {
                        if (v.loop) v.pos = v.pos % (double)n;
                        else { v.playing = false; continue; }
                    }
                    uint i0 = (uint)v.pos;
                    uint i1 = i0 + 1;
                    if (i1 >= n) i1 = v.loop ? 0u : i0;
                    float frac = (float)(v.pos - (double)i0);
                    float sample(uint idx, uint ch)
                    {
                        uint c2 = ch < c.channels ? ch : c.channels - 1;
                        return (float)c.pcm[(int)(idx * c.channels + c2)] / 32768.0f;
                    }
                    float s0 = sample(i0, 0) * (1 - frac) + sample(i1, 0) * frac;
                    float g = v.gain;
                    if (c.channels >= 2)
                    {
                        float s1 = sample(i0, 1) * (1 - frac) + sample(i1, 1) * frac;
                        l += s0 * g;
                        r += s1 * g;
                    }
                    else
                    {
                        l += s0 * g;
                        r += s0 * g;
                    }
                    v.pos += v.step;
                }
                short ol = (short)Math.Round((double)(Math.Max(-1.0f, Math.Min(1.0f, l)) * 32767.0f));
                short orr = (short)Math.Round((double)(Math.Max(-1.0f, Math.Min(1.0f, r)) * 32767.0f));
                outArr[f * 2] = ol;
                outArr[f * 2 + 1] = orr;
                int pl = ol < 0 ? -ol : ol, pr = orr < 0 ? -orr : orr;
                if (pl > peak_) peak_ = pl;
                if (pr > peak_) peak_ = pr;
            }
            for (int k = 0; k < outArr.Length; k++) ring_[(int)((wr_ + (ulong)k) & kRingMask)] = outArr[k];
            wr_ += (ulong)outArr.Length;
            mixed_frames_ += frames;
        }
        dump_write(outArr, outArr.Length);
    }

    private void dump_write(short[] samples, int count)
    {
        if (dump_ == null || samples == null) return;
        byte[] b = new byte[count * 2];
        for (int i = 0; i < count; i++)
        {
            b[i * 2] = (byte)samples[i];
            b[i * 2 + 1] = (byte)(samples[i] >> 8);
        }
        dump_.Write(b, 0, b.Length);
        dump_samples_ += (uint)count;
    }

    public uint available()
    {
        lock (mu_)
        {
            return (uint)(wr_ - rd_);
        }
    }

    // Copies up to `max_samples` interleaved samples; returns the count copied.
    public uint read(short[] outSamples, uint maxSamples)
    {
        if (outSamples == null || maxSamples == 0) return 0;
        lock (mu_)
        {
            ulong have = wr_ - rd_;
            uint n = (uint)Math.Min(have, (ulong)maxSamples);
            if (n > (ulong)outSamples.Length) n = (uint)outSamples.Length;
            for (uint k = 0; k < n; k++) outSamples[k] = ring_[(int)((rd_ + k) & kRingMask)];
            rd_ += n;
            return n;
        }
    }

    public ulong mixed_frames() { return mixed_frames_; }
    public ulong voices_started() { return started_; }
    public int peak() { return peak_; }

    public string stats()
    {
        lock (mu_)
        {
            return string.Format("{0} frames mixed, {1} voice(s) started, {2} open, peak {3}",
                mixed_frames_, started_, voices_.Count, peak_);
        }
    }
}
