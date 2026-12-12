// Checks the crash trail: a beat writes the log tail to the file, a fault adds
// the signal line, and a clean end removes the file.
#include "core.h"
#include <csignal>
#include <cstdio>
#include <cstdlib>
#include <fstream>
#include <sstream>
#include <string>

static std::string slurp(const std::string& p) {
  std::ifstream f(p);
  std::stringstream s;
  s << f.rdbuf();
  return s.str();
}

int main(int argc, char** argv) {
  const std::string dir = "/tmp/trailtest";
  if (argc > 1 && std::string(argv[1]) == "crash") {
    astral::crash_trail_start(dir);
    astral::crash_trail_beat(60, "[dbg] a long tail\n[dbg] last line before the fault");
    raise(SIGSEGV);   // the handler writes FAULT and re-raises
    return 0;
  }
  system("mkdir -p /tmp/trailtest && rm -f /tmp/trailtest/crash.txt");
  astral::crash_trail_start(dir);
  astral::crash_trail_beat(120, "[dbg] clean run line");
  const bool exists = !slurp(dir + "/crash.txt").empty();
  astral::crash_trail_clear();
  const bool gone = slurp(dir + "/crash.txt").empty();
  printf("beat wrote file: %s\nclear removed file: %s\n", exists ? "yes" : "no", gone ? "yes" : "no");
  return (exists && gone) ? 0 : 1;
}
