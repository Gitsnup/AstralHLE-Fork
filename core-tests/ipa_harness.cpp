// Headless bring-up harness for AstralHLE.
//
//   astral_ipa_harness <game.ipa> [max_instructions] [--dir <extract_dir>]
//
// Unpacks Payload/<App>.app from the IPA, loads the real Mach-O into the core,
// runs it, and prints exactly where execution stops: the address, the nearest
// symbol, and (for a message send) the class and selector.
#include "core.h"
#include "objc_internal.h"
#include <zlib.h>
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>
#include <vector>

namespace fs = std::filesystem;

namespace {

uint16_t le16(const std::vector<uint8_t>& b, size_t o) {
  if (o + 2 > b.size()) return 0;
  return (uint16_t)(b[o] | (b[o + 1] << 8));
}
uint32_t le32(const std::vector<uint8_t>& b, size_t o) {
  if (o + 4 > b.size()) return 0;
  return (uint32_t)b[o] | ((uint32_t)b[o + 1] << 8) | ((uint32_t)b[o + 2] << 16) | ((uint32_t)b[o + 3] << 24);
}

struct ZipEntry {
  std::string name;
  uint16_t method = 0;
  uint32_t csize = 0, usize = 0, local_off = 0;
};

bool read_zip(const std::vector<uint8_t>& z, std::vector<ZipEntry>& out) {
  // End of central directory: scan the last 64 KiB + 22 bytes.
  size_t lo = z.size() > 0x10000 + 22 ? z.size() - (0x10000 + 22) : 0;
  size_t eocd = std::string::npos;
  for (size_t i = lo; i + 4 <= z.size(); i++)
    if (le32(z, i) == 0x06054b50) eocd = i;
  if (eocd == std::string::npos) { fprintf(stderr, "zip: no end-of-central-directory record\n"); return false; }
  uint32_t count = le16(z, eocd + 10), cd = le32(z, eocd + 16);
  size_t p = cd;
  for (uint32_t i = 0; i < count; i++) {
    if (le32(z, p) != 0x02014b50) { fprintf(stderr, "zip: bad central directory entry %u\n", i); return false; }
    ZipEntry e;
    e.method = le16(z, p + 10);
    e.csize = le32(z, p + 20);
    e.usize = le32(z, p + 24);
    uint16_t nlen = le16(z, p + 28), elen = le16(z, p + 30), clen = le16(z, p + 32);
    e.local_off = le32(z, p + 42);
    e.name.assign((const char*)z.data() + p + 46, nlen);
    out.push_back(e);
    p += 46 + nlen + elen + clen;
  }
  return true;
}

bool extract_entry(const std::vector<uint8_t>& z, const ZipEntry& e, std::vector<uint8_t>& out) {
  size_t lh = e.local_off;
  if (le32(z, lh) != 0x04034b50) return false;
  uint16_t nlen = le16(z, lh + 26), elen = le16(z, lh + 28);
  size_t data = lh + 30 + nlen + elen;
  if (data + e.csize > z.size()) return false;
  if (e.method == 0) {
    out.assign(z.begin() + data, z.begin() + data + e.csize);
    return true;
  }
  if (e.method != 8) { fprintf(stderr, "zip: unsupported compression method %u for %s\n", e.method, e.name.c_str()); return false; }
  out.assign(e.usize, 0);
  z_stream zs = {};
  if (inflateInit2(&zs, -15) != Z_OK) return false;
  zs.next_in = (Bytef*)z.data() + data;
  zs.avail_in = e.csize;
  zs.next_out = out.data();
  zs.avail_out = e.usize;
  int r = inflate(&zs, Z_FINISH);
  inflateEnd(&zs);
  if (r != Z_STREAM_END && r != Z_BUF_ERROR) { fprintf(stderr, "zip: inflate failed (%d) for %s\n", r, e.name.c_str()); return false; }
  return zs.total_out == e.usize;
}

// Safe relative path: no absolute paths, no "..".
bool safe_rel(const std::string& name) {
  if (name.empty() || name[0] == '/') return false;
  size_t i = 0;
  while (i < name.size()) {
    size_t j = name.find('/', i);
    std::string part = name.substr(i, j == std::string::npos ? std::string::npos : j - i);
    if (part == "..") return false;
    if (j == std::string::npos) break;
    i = j + 1;
  }
  return true;
}

std::string plist_string(const std::string& text, const std::string& key) {
  size_t k = text.find("<key>" + key + "</key>");
  if (k == std::string::npos) return std::string();
  size_t s = text.find("<string>", k);
  if (s == std::string::npos) return std::string();
  s += 8;
  size_t e = text.find("</string>", s);
  if (e == std::string::npos) return std::string();
  return text.substr(s, e - s);
}

bool is_macho(const std::vector<uint8_t>& b) {
  if (b.size() < 28) return false;
  uint32_t magic = le32(b, 0);
  // 0xbebafeca is the fat header read little endian: the bytes are big endian.
  return magic == 0xfeedface || magic == 0xfeedfacf || magic == 0xcafebabe || magic == 0xbebafeca;
}

}  // namespace

int main(int argc, char** argv) {
  std::string ipa, extract_dir, shot_path, shot2_path, sandbox_dir;
  bool session = false;   // --session: boot, then step one frame per call, like the app
  int shot2_frame = -1;
  uint64_t max_insns = 50000000ull;
  uint32_t frames = 300;
  uint32_t fb_w = 0, fb_h = 0;   // --fb: compose at another size (quality test aid)
  uint32_t ram_mb = 0;           // --ram: guest RAM limit in MB, as the app sets it
  std::string device_id;         // --device: hw.machine the app reports (iPhone2,1 and so on)
  std::vector<astral::Core::TouchEvent> touches;
  std::vector<std::string> watch;
  bool force_run = false;
  bool sound_test = false;   // --soundtest: drain the mixer like the app and report what came out
  std::string audio_out;     // --audio-out: write the mixed sound to a WAV file
  for (int i = 1; i < argc; i++) {
    std::string a = argv[i];
    if (a == "--dir" && i + 1 < argc) { extract_dir = argv[++i]; continue; }
    if (a == "--sandbox" && i + 1 < argc) { sandbox_dir = argv[++i]; continue; }
    if (a == "--session") { session = true; continue; }
    if (a == "--touch" && i + 1 < argc) {
      int f = -1; float x = 160, y = 240;
      if (sscanf(argv[++i], "%d,%f,%f", &f, &x, &y) >= 1 && f >= 0) {
        touches.push_back({(uint32_t)f, x, y, 0});   // a tap: down, move and up in one frame
        touches.push_back({(uint32_t)f, x, y, 1});
        touches.push_back({(uint32_t)f, x, y, 2});
      }
      continue;
    }
    if (a == "--drag" && i + 1 < argc) {
      int f = -1, steps = 8; float x0 = 160, y0 = 240, x1 = 160, y1 = 240;
      if (sscanf(argv[++i], "%d,%f,%f,%f,%f,%d", &f, &x0, &y0, &x1, &y1, &steps) >= 5 && f >= 0) {
        if (steps < 1) steps = 1;
        touches.push_back({(uint32_t)f, x0, y0, 0});
        for (int s = 1; s <= steps; s++) {
          float t = (float)s / steps;
          touches.push_back({(uint32_t)(f + s), x0 + (x1 - x0) * t, y0 + (y1 - y0) * t, 1});
        }
        touches.push_back({(uint32_t)(f + steps + 1), x1, y1, 2});
      }
      continue;
    }
    if (a == "--fb" && i + 1 < argc) {
      int w = 0, h = 0;
      if (sscanf(argv[++i], "%dx%d", &w, &h) == 2 && w > 0 && h > 0) { fb_w = (uint32_t)w; fb_h = (uint32_t)h; }
      continue;
    }
    if (a == "--ram" && i + 1 < argc) { ram_mb = (uint32_t)atoi(argv[++i]); continue; }
    if (a == "--device" && i + 1 < argc) { device_id = argv[++i]; continue; }
    if (a == "--frames" && i + 1 < argc) { frames = (uint32_t)atoi(argv[++i]); continue; }
    if (a == "--screenshot" && i + 1 < argc) { shot_path = argv[++i]; continue; }
    if (a == "--screenshot2" && i + 1 < argc) {
      std::string v = argv[++i];
      size_t comma = v.find(',');
      if (comma != std::string::npos) { shot2_frame = atoi(v.substr(0, comma).c_str()); shot2_path = v.substr(comma + 1); }
      continue;
    }
    if (a == "--watch-ivar" && i + 1 < argc) { watch.push_back(argv[++i]); continue; }
    if (a == "--force") { force_run = true; continue; }
    if (a == "--soundtest") { sound_test = true; continue; }
    if (a == "--audio-out" && i + 1 < argc) { audio_out = argv[++i]; continue; }
    if (a == "-h" || a == "--help") {
      fprintf(stderr, "usage: %s <game.ipa> [max_instructions] [--dir <extract_dir>] [--frames N] "
                      "[--soundtest] [--audio-out file.wav] "
                      "[--touch frame,x,y] [--drag frame,x0,y0,x1,y1[,steps]] [--screenshot out.png] "
                      "[--screenshot2 frame,out.png] [--fb WxH] "
                      "[--watch-ivar name] [--force] [--soundtest] [--audio-out file.wav]\n", argv[0]);
      return 1;
    }
    if (ipa.empty()) ipa = a;
    else max_insns = strtoull(a.c_str(), nullptr, 10);
  }
  if (ipa.empty()) {
    fprintf(stderr, "usage: %s <game.ipa> [max_instructions] [--dir <extract_dir>] [--frames N] "
                    "[--touch frame,x,y] [--screenshot out.png] [--watch-ivar name] [--force]\n", argv[0]);
    return 1;
  }

  std::ifstream in(ipa, std::ios::binary);
  if (!in) { fprintf(stderr, "cannot open %s\n", ipa.c_str()); return 1; }
  std::vector<uint8_t> zip((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  std::vector<ZipEntry> entries;
  if (!read_zip(zip, entries)) return 1;

  // Find the app bundle inside Payload/.
  std::string app_prefix;
  for (auto& e : entries) {
    if (e.name.rfind("Payload/", 0) != 0) continue;
    size_t slash = e.name.find('/', 8);   // skip "Payload/" itself
    if (slash == std::string::npos) continue;
    std::string dir = e.name.substr(0, slash);
    if (dir.size() > 4 && dir.compare(dir.size() - 4, 4, ".app") == 0) { app_prefix = dir + "/"; break; }
  }
  if (app_prefix.empty()) { fprintf(stderr, "no Payload/*.app bundle in %s\n", ipa.c_str()); return 1; }

  if (extract_dir.empty()) {
    std::string base = fs::path(ipa).stem().string();
    extract_dir = (fs::temp_directory_path() / ("astralhle-" + base)).string();
  }
  std::string app_bundle = app_prefix;
  if (!app_bundle.empty() && app_bundle.back() == '/') app_bundle.pop_back();
  fs::path app_dir = fs::path(extract_dir) / fs::path(app_bundle).filename();
  std::error_code ec;
  fs::create_directories(app_dir, ec);
  if (ec) { fprintf(stderr, "cannot create %s: %s\n", app_dir.string().c_str(), ec.message().c_str()); return 1; }

  size_t files = 0;
  for (auto& e : entries) {
    if (e.name.rfind(app_prefix, 0) != 0) continue;
    std::string rel = e.name.substr(app_prefix.size());
    if (rel.empty() || rel.back() == '/') continue;
    if (!safe_rel(rel)) continue;
    std::vector<uint8_t> data;
    if (!extract_entry(zip, e, data)) return 1;
    fs::path dest = app_dir / rel;
    fs::create_directories(dest.parent_path(), ec);
    std::ofstream out(dest, std::ios::binary);
    if (!out) { fprintf(stderr, "cannot write %s\n", dest.string().c_str()); return 1; }
    if (!data.empty()) out.write((const char*)data.data(), (std::streamsize)data.size());
    files++;
  }

  // Info.plist: read the executable name (XML plists only; binary plists fall
  // back to finding the Mach-O executable in the bundle).
  std::string exe_name, bundle_id, main_nib;
  {
    std::ifstream p(app_dir / "Info.plist", std::ios::binary);
    std::string text((std::istreambuf_iterator<char>(p)), std::istreambuf_iterator<char>());
    if (text.rfind("<?xml", 0) == 0 || text.rfind("<plist", 0) == 0) {
      exe_name = plist_string(text, "CFBundleExecutable");
      bundle_id = plist_string(text, "CFBundleIdentifier");
      main_nib = plist_string(text, "NSMainNibFile");
    }
    // Older games ship a binary Info.plist: read the key with the core's parser.
    if (main_nib.empty()) astral::read_plist_string((app_dir / "Info.plist").string(), "NSMainNibFile", main_nib);
  }
  if (exe_name.empty() || !fs::exists(app_dir / exe_name)) {
    exe_name.clear();
    for (auto& de : fs::directory_iterator(app_dir, ec)) {
      if (!de.is_regular_file()) continue;
      std::ifstream f(de.path(), std::ios::binary);
      std::vector<uint8_t> head(64);
      f.read((char*)head.data(), (std::streamsize)head.size());
      head.resize((size_t)f.gcount());
      if (!is_macho(head)) continue;
      astral::MachInfo mi;
      std::ifstream whole(de.path(), std::ios::binary);
      std::vector<uint8_t> bytes((std::istreambuf_iterator<char>(whole)), std::istreambuf_iterator<char>());
      if (astral::parse_macho(bytes, mi) && mi.filetype == 2 && mi.cputype == 12) { exe_name = de.path().filename().string(); break; }
    }
  }
  if (exe_name.empty()) { fprintf(stderr, "no 32-bit ARM executable found in %s\n", app_dir.string().c_str()); return 1; }

  std::string exe_path = (app_dir / exe_name).string();
  printf("AstralHLE headless harness\n");
  printf("IPA:        %s\n", ipa.c_str());
  printf("Bundle:     %s (%zu files)\n", app_dir.string().c_str(), files);
  if (!bundle_id.empty()) printf("Identifier: %s\n", bundle_id.c_str());
  if (!main_nib.empty()) printf("Main nib:   %s\n", main_nib.c_str());
  printf("Executable: %s\n", exe_path.c_str());
  printf("Max insns:  %llu\n\n", (unsigned long long)max_insns);

  // ASTRAL_TWICE runs a second session in the same process, as the app does
  // when a game is opened again after the first one ended.
  const int rounds = session && getenv("ASTRAL_TWICE") ? 2 : 1;
  for (int round = 0; round < rounds; round++) {
  astral::Core core;
  core.bundle_dir = app_dir.string();
  core.game_dir = app_dir.string();
  core.main_nib = main_nib;
  core.app_name = fs::path(exe_name).stem().string();   // maps /<name>.app/... guest paths
  core.assert_nonfatal = true;                          // bring-up mode: keep going after misses
  core.force_run = force_run;                           // --force: no stop on unimplemented calls
  if (ram_mb) core.ram_limit_mb = ram_mb;   // --ram: same heap size the app gives
  if (!device_id.empty()) core.device_model = device_id;   // --device: the model the app reports
  core.touch_events = touches;
  core.watch_ivars = watch;
  core.runloop_frames = frames;
  if (fb_w && fb_h) { core.ui_fb_w = fb_w; core.ui_fb_h = fb_h; }
  core.shot2_frame = shot2_frame;
  core.shot2_path = shot2_path;
  // The game writes its saves here; the default sits next to the extracted app.
  core.sandbox_dir = sandbox_dir.empty() ? (extract_dir + "/../sandbox/" + core.app_name) : sandbox_dir;
  astral::prepare_sandbox(core);
  if (session) {
    // The app's path: boot, then one frame per call, and show what the app shows.
    // --soundtest asks the sound calls to name themselves, so a silent game shows why.
    if ((sound_test || !audio_out.empty()) && !getenv("ASTRAL_AUDDBG")) setenv("ASTRAL_AUDDBG", "1", 0);
    bool ok = core.start_session(exe_path, max_insns);
    printf("Session start: %s\n", ok ? "ok" : "failed");
    // The app drains the mixer from its own thread every frame. Do the same here,
    // or the ring fills with the first seconds and the mixer stops.
    const bool capture_audio = sound_test || !audio_out.empty();
    std::vector<int16_t> heard;
    std::vector<int16_t> abuf(4096);
    for (uint32_t i = 0; i < frames && !core.exited; i++) {
      core.step_frame();
      if (capture_audio)
        for (uint32_t n; (n = core.audio.read(abuf.data(), (uint32_t)abuf.size())) > 0;)
          heard.insert(heard.end(), abuf.begin(), abuf.begin() + n);
    }
    printf("Session: %u frame(s), GL draws %llu, UI frames %llu, instructions %llu\n", core.frames_run,
           (unsigned long long)core.gl_draws, (unsigned long long)core.ui_frames, (unsigned long long)core.cpu.icount);
    printf("Stop: %s\n", core.stop_reason.empty() ? "(running)" : core.stop_reason.c_str());
    // A session that stops early shows the same report the app shows.
    if (!core.stop_reason.empty()) printf("\n--- core report ---\n%s\n", core.session_report().c_str());
    if (capture_audio) {
      uint32_t peak = 0;
      uint64_t non_zero = 0;
      double sumsq = 0;
      for (int16_t v : heard) {
        int a = v < 0 ? -v : v;
        if ((uint32_t)a > peak) peak = (uint32_t)a;
        if (v) non_zero++;
        sumsq += (double)v * (double)v;
      }
      const double seconds = (double)(heard.size() / 2) / (double)astral::AudioEngine::kRate;
      const double rms = heard.empty() ? 0.0 : std::sqrt(sumsq / (double)heard.size());
      printf("Sound: %llu frame(s) mixed, %llu voice(s) started, mixer peak %d\n",
             (unsigned long long)core.audio.mixed_frames(), (unsigned long long)core.audio.voices_started(), core.audio.peak());
      if (sound_test)
        printf("Sound test: %s  (%.2f s captured, peak %u, %llu of %zu samples non-zero, rms %.0f)\n",
               peak ? "PASS, the mixer made sound" : "FAIL, the mixer made silence", seconds, peak,
               (unsigned long long)non_zero, heard.size(), rms);
      for (size_t p = 0; (p = core.log.find("[audio]", p)) != std::string::npos;) {
        size_t e = core.log.find('\n', p);
        printf("  %s\n", core.log.substr(p, e == std::string::npos ? std::string::npos : e - p).c_str());
        if (e == std::string::npos) break;
        p = e + 1;
      }
      if (!audio_out.empty()) {
        FILE* f = fopen(audio_out.c_str(), "wb");
        const uint32_t bytes = (uint32_t)(heard.size() * 2);
        if (f) {
          uint8_t h[44] = {};
          std::memcpy(h, "RIFF", 4);
          std::memcpy(h + 8, "WAVEfmt ", 8);
          h[16] = 16; h[20] = 1;
          h[22] = (uint8_t)astral::AudioEngine::kChannels;
          h[24] = (uint8_t)astral::AudioEngine::kRate;
          h[25] = (uint8_t)(astral::AudioEngine::kRate >> 8);
          h[26] = (uint8_t)(astral::AudioEngine::kRate >> 16);
          h[27] = (uint8_t)(astral::AudioEngine::kRate >> 24);
          const uint32_t byte_rate = astral::AudioEngine::kRate * astral::AudioEngine::kChannels * 2;
          h[28] = (uint8_t)byte_rate; h[29] = (uint8_t)(byte_rate >> 8); h[30] = (uint8_t)(byte_rate >> 16); h[31] = (uint8_t)(byte_rate >> 24);
          h[32] = (uint8_t)(astral::AudioEngine::kChannels * 2);
          h[34] = 16;
          std::memcpy(h + 36, "data", 4);
          const uint32_t riff = 36 + bytes;
          for (int k = 0; k < 4; k++) { h[4 + k] = (uint8_t)(riff >> (8 * k)); h[40 + k] = (uint8_t)(bytes >> (8 * k)); }
          fwrite(h, 1, 44, f);
          if (bytes) fwrite(heard.data(), 1, bytes, f);
          fclose(f);
          printf("Sound file: %s\n", audio_out.c_str());
        } else {
          printf("Sound file FAILED: %s\n", audio_out.c_str());
        }
      }
    }
    if (!shot_path.empty()) {
      fs::path sp(shot_path);
      if (sp.has_parent_path()) fs::create_directories(sp.parent_path(), ec);
      if (core.save_ui_png(shot_path)) printf("Screenshot: %s\n", fs::absolute(sp).string().c_str());
      else printf("Screenshot FAILED: %s\n", shot_path.c_str());
    }
    if (round + 1 < rounds) { printf("\n---- second session in the same process ----\n"); continue; }
    return 0;
  }
  std::string report = core.run_report(exe_path, max_insns);
  fputs(report.c_str(), stdout);

  size_t methods = 0;
  for (auto& c : core.objc_classes) methods += c.second.guest_methods.size();
  printf("\n=== Where execution stopped ===\n");
  if (core.force_run && core.stop_reason.empty()) {
    printf("Force run kept the game going. Last missing call at 0x%08x\n", core.stop_pc);
    if (!core.stop_import.empty()) printf("Last missing C function: %s\n", core.stop_import.c_str());
  } else if (!core.stop_import.empty() || !core.stop_selector.empty()) {
    printf("Address: 0x%08x\n", core.stop_pc);
    std::string sym = core.symbol_near(core.stop_pc);
    printf("Symbol:  %s\n", sym.empty() ? "(no symbol)" : sym.c_str());
    if (!core.stop_import.empty()) printf("Missing C function: %s\n", core.stop_import.c_str());
    if (!core.stop_selector.empty()) printf("Objective-C message: [%s %s]\n", core.stop_class.c_str(), core.stop_selector.c_str());
  } else {
    printf("No missing import or message. %s\n", core.stop_reason.c_str());
  }
  printf("Guest classes: %zu, guest methods: %zu\n", core.objc_classes.size(), methods);
  if (getenv("ASTRAL_CLASSES")) {
    for (auto& c : core.objc_classes) {
      for (auto& m : c.second.guest_methods)
        if (m.first.find("touches") == 0 || m.first == "layoutSubviews" || m.first == "setOrientation:")
          printf("METHOD %s|%s imp=0x%08x\n", c.first.c_str(), m.first.c_str(), m.second);
    }
  }
  if (core.last_view_controller) {
    printf("Last view controller 0x%08x ivars:", core.last_view_controller);
    for (int i = 0; i < 32; i++) printf(" +%02x=%08x", i * 4, core.mem.read32(core.last_view_controller + i * 4));
    printf("\n");
  }
  printf("Instructions: %llu, HLE calls: %llu\n", (unsigned long long)core.cpu.icount, (unsigned long long)core.hle_calls);

  for (auto& kv : core.watch_tracks) {
    auto& tr = kv.second;
    printf("\n=== %s track (%zu samples) ===\n", kv.first.c_str(), tr.size());
    float minx = 1e9f, maxx = -1e9f, miny = 1e9f, maxy = -1e9f;
    for (size_t i = 0; i < tr.size(); i++) {
      printf("  frame %4zu: (%.1f, %.1f)\n", i * 30, tr[i].first, tr[i].second);
      minx = std::min(minx, tr[i].first); maxx = std::max(maxx, tr[i].first);
      miny = std::min(miny, tr[i].second); maxy = std::max(maxy, tr[i].second);
    }
    bool moved = tr.size() > 1 && (maxx - minx > 0.5f || maxy - miny > 0.5f);
    bool inb = minx >= 0 && maxx <= core.ui_fb_w && miny >= 0 && maxy <= core.ui_fb_h;
    printf("  moved: %s, in bounds: %s\n", moved ? "yes" : "no", inb ? "yes" : "no");
  }
  if (!shot_path.empty()) {
    fs::path sp(shot_path);
    if (sp.has_parent_path()) fs::create_directories(sp.parent_path(), ec);
    if (core.save_ui_png(shot_path)) printf("\nScreenshot: %s\n", fs::absolute(sp).string().c_str());
    else printf("\nScreenshot FAILED: %s\n", shot_path.c_str());
  }
  return 0;
  }
  return 0;
}
