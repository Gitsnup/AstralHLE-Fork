// Host test tool: astral_cli <mach-o file> [max instructions] [bundle dir] [device] [ram_mb] [frames] [shot_frame] [shot_png]
#include "core.h"
#include <cstdio>
#include <cstdlib>
int main(int argc, char** argv) {
  if (argc < 2) { fprintf(stderr, "usage: %s <mach-o> [max_insns] [bundle_dir] [device] [ram_mb] [frames] [shot_frame] [shot_png]\n", argv[0]); return 1; }
  astral::Core core;
  if (argc > 3) core.bundle_dir = argv[3];
  core.assert_nonfatal = true;   // bring-up mode: assertions log and continue
  if (argc > 4) core.device_model = argv[4];
  if (argc > 5) core.ram_limit_mb = (uint32_t)atoi(argv[5]);
  if (argc > 6) core.runloop_frames = (uint32_t)atoi(argv[6]);
  if (argc > 7) core.shot_frame = atoi(argv[7]);
  if (argc > 8) core.shot_path = argv[8];
  if (argc > 9) {
    // touch spec "frame,x,y" e.g. 120,160,240
    unsigned tf = 0; float tx = 160, ty = 240;
    if (sscanf(argv[9], "%u,%f,%f", &tf, &tx, &ty) >= 1) {   // tap: down, move and up in one frame
      core.touch_events.push_back({tf, tx, ty, 0});
      core.touch_events.push_back({tf, tx, ty, 1});
      core.touch_events.push_back({tf, tx, ty, 2});
    }
  }
  core.state_addr = 0x313a4; core.sound_flag_addr = 0x31388;   // Touch & Go globals
  astral::g_watch_addr = core.state_watch;
  astral::g_watch_log = &core.watch_drain;
  uint64_t n = argc > 2 ? strtoull(argv[2], nullptr, 10) : 50000000ull;
  std::string r = core.run_report(argv[1], n);
  fputs(r.c_str(), stdout);
  return 0;
}
