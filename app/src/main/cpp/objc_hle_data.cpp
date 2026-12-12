// AstralHLE core: HLE for Foundation containers, notifications, touches and CoreGraphics.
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

// ---- NSUserDefaults storage: <sandbox>/Library/Preferences/<app>.defaults
static std::map<std::string, std::string> g_defaults;
static bool g_defaults_ready = false;

static std::string defaults_path(Core& c) {
  return c.sandbox_dir.empty() ? std::string() : c.sandbox_dir + "/Library/Preferences/" + c.app_name + ".defaults";
}
static void defaults_save(Core& c) {
  std::string p = defaults_path(c);
  if (p.empty()) return;
  FILE* f = fopen(p.c_str(), "wb");
  if (!f) return;
  for (auto& kv : g_defaults) {
    fwrite(kv.first.data(), 1, kv.first.size(), f);
    fputc('\t', f);
    fwrite(kv.second.data(), 1, kv.second.size(), f);
    fputc('\n', f);
  }
  fclose(f);
}
static void defaults_ready(Core& c) {
  if (g_defaults_ready) return;
  g_defaults_ready = true;
  std::string p = defaults_path(c);
  if (p.empty()) return;
  FILE* f = fopen(p.c_str(), "rb");
  if (!f) return;
  char line[4096];
  while (fgets(line, sizeof line, f)) {
    std::string s(line);
    while (!s.empty() && (s.back() == '\n' || s.back() == '\r')) s.pop_back();
    size_t t = s.find('\t');
    if (t == std::string::npos) continue;
    g_defaults[s.substr(0, t)] = s.substr(t + 1);
  }
  fclose(f);
}
static void defaults_put(Core& c, const std::string& key, const std::string& value) {
  defaults_ready(c);
  g_defaults[key] = value;
  defaults_save(c);
}
static std::string defaults_get(Core& c, const std::string& key) {
  defaults_ready(c);
  auto it = g_defaults.find(key);
  return it == g_defaults.end() ? std::string() : it->second;
}
static void defaults_erase(Core& c, const std::string& key) {
  defaults_ready(c);
  g_defaults.erase(key);
  defaults_save(c);
}


void install_objc_hle_data(Fwd& F) {
  // ---- NSDictionary (values kept host-side, keyed by object address)
  F["NSDictionary|dictionaryWithObjectsAndKeys:"] = [](Core& c) {
    uint32_t o = c.objc_new_object("NSDictionary", 8);
    auto& d = c.objc_dicts[o];
    d.clear();
    for (int i = 0; i < 64; i += 2) {
      uint32_t v = c.oarg(i), k = c.oarg(i + 1);
      if (!v && !k) break;
      if (k) d.push_back({ k, v });
      if (!v) break;
    }
    c.ret(o);
  };
  F["NSDictionary|dictionaryWithObject:forKey:"] = [](Core& c) {
    uint32_t o = c.objc_new_object("NSDictionary", 8);
    c.objc_dicts[o].push_back({ c.oarg(1), c.oarg(0) });
    c.ret(o);
  };
  F["NSDictionary|init"] = [](Core& c) { c.objc_dicts[c.cpu.r[0]].clear(); c.ret(c.cpu.r[0]); };
  F["NSDictionary|count"] = [](Core& c) {
    auto it = c.objc_dicts.find(c.cpu.r[0]);
    c.ret(it == c.objc_dicts.end() ? 0 : (uint32_t)it->second.size());
  };
  F["NSDictionary|objectForKey:"] = [](Core& c) {
    auto it = c.objc_dicts.find(c.cpu.r[0]);
    std::string key = nsstring_read(c, c.oarg(0));
    if (it != c.objc_dicts.end())
      for (auto& kv : it->second)
        if (nsstring_read(c, kv.first) == key) { c.ret(kv.second); return; }
    c.ret(0);
  };
  F["NSMutableDictionary|setObject:forKey:"] = [](Core& c) {
    auto& d = c.objc_dicts[c.cpu.r[0]];
    std::string key = nsstring_read(c, c.oarg(1));
    for (auto& kv : d) if (nsstring_read(c, kv.first) == key) { kv.second = c.oarg(0); c.ret(0); return; }
    d.push_back({ c.oarg(1), c.oarg(0) });
    c.ret(0);
  };
  F["NSMutableDictionary|removeObjectForKey:"] = [](Core& c) {
    auto it = c.objc_dicts.find(c.cpu.r[0]);
    if (it != c.objc_dicts.end()) {
      std::string key = nsstring_read(c, c.oarg(0));
      it->second.erase(std::remove_if(it->second.begin(), it->second.end(),
                                      [&](const std::pair<uint32_t, uint32_t>& kv) { return nsstring_read(c, kv.first) == key; }),
                       it->second.end());
    }
    c.ret(0);
  };

  // ---- NSArray
  F["NSArray|count"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["NSArray|objectAtIndex:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0], i = c.oarg(0), n = c.mem.read32(self + 4);
    c.ret(i < n ? c.mem.read32(c.mem.read32(self + 8) + i * 4) : 0);
  };
  F["NSArray|lastObject"] = [](Core& c) { uint32_t n = c.mem.read32(c.cpu.r[0] + 4); c.ret(n ? c.mem.read32(c.mem.read32(c.cpu.r[0] + 8) + (n - 1) * 4) : 0); };
  F["NSArray|firstObject"] = F["NSArray|lastObject"];
  F["NSMutableArray|addObject:"] = [](Core& c) { nsarray_append(c, c.cpu.r[0], c.oarg(0)); c.ret(0); };
  F["NSArray|addObject:"] = F["NSMutableArray|addObject:"];
  F["NSMutableArray|arrayWithCapacity:"] = [](Core& c) { c.ret(nsarray(c, {})); };
  F["NSMutableArray|array"] = F["NSMutableArray|arrayWithCapacity:"];
  F["NSArray|arrayWithObjects:"] = [](Core& c) {
    // nil-terminated list of objects starting at the first argument
    std::vector<uint32_t> v;
    for (int i = 0; i < 64; i++) { uint32_t o = c.oarg(i); if (!o) break; v.push_back(o); }
    c.ret(nsarray(c, v));
  };
  F["NSMutableDictionary|dictionaryWithCapacity:"] = [](Core& c) {
    uint32_t o = c.objc_new_object("NSMutableDictionary", 8);
    c.objc_dicts[o].clear();
    c.ret(o);
  };
  F["NSMutableDictionary|dictionary"] = F["NSMutableDictionary|dictionaryWithCapacity:"];
  F["NSDate|date"] = [](Core& c) { c.ret(c.objc_new_object("NSDate", 16)); };
  F["NSDate|timeIntervalSince1970"] = [](Core& c) { c.ret((uint32_t)c.emu_time); };
  F["NSURL|URLWithString:"] = [](Core& c) {
    uint32_t o = c.objc_new_object("NSURL", 12);
    c.mem.write32(o + 8, c.oarg(0));
    c.ret(o);
  };
  F["NSURL|absoluteString"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 8)); };
  F["NSURLCache|sharedURLCache"] = [](Core& c) {
    if (!c.ns_shared_generic) c.ns_shared_generic = c.objc_new_object("NSURLCache", 8);
    c.ret(c.ns_shared_generic);
  };
  F["NSHTTPCookieStorage|sharedHTTPCookieStorage"] = F["NSURLCache|sharedURLCache"];
  F["NSMutableArray|removeAllObjects"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 4, 0); c.ret(0); };

  // ---- NSNotificationCenter / NSFileManager / UIDevice / UIAccelerometer
  F["NSNotificationCenter|defaultCenter"] = [](Core& c) {
    if (!c.ns_notif_center) c.ns_notif_center = c.objc_new_object("NSNotificationCenter", 8);
    c.ret(c.ns_notif_center);
  };
  F["NSNotificationCenter|addObserver:selector:name:object:"] = [](Core& c) { c.ret(0); };
  F["NSNotificationCenter|removeObserver:"] = [](Core& c) { c.ret(0); };
  F["NSNotificationCenter|removeObserver:name:object:"] = [](Core& c) { c.ret(0); };
  F["NSNotificationCenter|postNotification:"] = [](Core& c) { c.ret(0); };
  F["NSNotificationCenter|postNotificationName:object:"] = [](Core& c) { c.ret(0); };
  F["NSFileManager|defaultManager"] = [](Core& c) {
    if (!c.ns_file_mgr) c.ns_file_mgr = c.objc_new_object("NSFileManager", 8);
    c.ret(c.ns_file_mgr);
  };
  F["NSFileManager|fileExistsAtPath:"] = [](Core& c) {
    std::string p = nsstring_read(c, c.oarg(0));
    std::string hp = host_path(c, p);
    std::ifstream in(hp.empty() ? p : hp);
    c.ret((uint32_t)(bool)in.good());
  };
  F["NSFileManager|removeFileAtPath:handler:"] = [](Core& c) { c.ret(1); };
  // ---- touch event plumbing (synthetic touches injected by the run loop)
  uint32_t touch_set = 0, touch_ui = 0;      // NSSet and UITouch objects
  F["NSSet|count"] = [](Core& c) { c.ret(1); };
  F["NSSet|anyObject"] = [](Core& c) { c.ret(c.touch_ui_obj); };
  F["NSSet|allObjects"] = [](Core& c) { c.ret(c.arg(0)); };
  F["NSSet|objectEnumerator"] = [](Core& c) { c.ret(c.touch_set_obj); };
  F["NSSet|member:"] = [](Core& c) { c.ret(c.touch_ui_obj); };
  F["UITouch|locationInView:"] = [](Core& c) {
    if (c.objc_stret_dest) {
      c.mem.write32(c.objc_stret_dest, c.float_to_bits(c.touch_x));
      c.mem.write32(c.objc_stret_dest + 4, c.float_to_bits(c.touch_y));
    } else {
      c.cpu.r[0] = c.float_to_bits(c.touch_x);
      c.cpu.r[1] = c.float_to_bits(c.touch_y);
    }
  };
  // The same CGPoint shape as -locationInView:, with the previous sample.
  F["UITouch|previousLocationInView:"] = [](Core& c) {
    if (c.objc_stret_dest) {
      c.mem.write32(c.objc_stret_dest, c.float_to_bits(c.touch_prev_x));
      c.mem.write32(c.objc_stret_dest + 4, c.float_to_bits(c.touch_prev_y));
    } else {
      c.cpu.r[0] = c.float_to_bits(c.touch_prev_x);
      c.cpu.r[1] = c.float_to_bits(c.touch_prev_y);
    }
  };
  F["UITouch|tapCount"] = [](Core& c) { c.ret(c.touch_tap_count); };
  F["UITouch|view"] = [](Core& c) { c.ret(c.ui_delegate); };
  F["UITouch|timestamp"] = [](Core& c) { c.ret(0); };
  F["UITouch|phase"] = [](Core& c) { c.ret((uint32_t)c.touch_phase); };
  F["UIView|convertPoint:toView:"] = [](Core& c) {
    c.cpu.r[0] = c.cpu.r[2];
    c.cpu.r[1] = c.cpu.r[3];
  };
  F["UIView|convertPoint:fromView:"] = F["UIView|convertPoint:toView:"];
  F["UIDevice|currentDevice"] = [](Core& c) {
    if (!c.ns_device) c.ns_device = c.objc_new_object("UIDevice", 8);
    c.ret(c.ns_device);
  };
  F["UIDevice|systemVersion"] = [](Core& c) { c.ret(nsstring(c, "2.2.1")); };
  F["UIDevice|model"] = [](Core& c) { c.ret(nsstring(c, "iPhone")); };
  F["UIDevice|name"] = [](Core& c) { c.ret(nsstring(c, "iPhone")); };
  F["UIDevice|orientation"] = [](Core& c) { c.ret(0); };
  for (const char* n : {"UIDevice|beginGeneratingDeviceOrientationNotifications", "UIDevice|endGeneratingDeviceOrientationNotifications",
                        "UIDevice|enableDeviceOrientationNotifications", "UIDevice|setOrientation:"})
    F[n] = [](Core& c) { c.ret(0); };
  F["UIAccelerometer|sharedAccelerometer"] = [](Core& c) {
    if (!c.ns_accelerometer) c.ns_accelerometer = c.objc_new_object("UIAccelerometer", 8);
    c.ret(c.ns_accelerometer);
  };
  F["UIAccelerometer|setUpdateInterval:"] = [](Core& c) { c.ret(0); };
  F["UIAccelerometer|setDelegate:"] = [](Core& c) { c.ret(0); };

  // ---- NSTimer
  F["NSTimer|scheduledTimerWithTimeInterval:target:selector:userInfo:repeats:"] = [](Core& c) {
    // NSTimeInterval is a double: an aligned register pair (r2:r3), so the real
    // arguments start at oarg(2): target, selector, userInfo, repeats.
    uint32_t o = c.objc_new_object("NSTimer", 24);
    c.mem.write32(o + 4, c.oarg(0));
    c.mem.write32(o + 8, c.oarg(2));
    c.mem.write32(o + 12, c.oarg(3));
    c.mem.write32(o + 20, c.oarg(5));
    // The interval is a double: keep both halves so the run loop can wait for it.
    uint64_t bits = ((uint64_t)c.oarg(1) << 32) | c.oarg(0);
    double period = 0;
    memcpy(&period, &bits, 8);
    if (period > 0 && period < 60) {
      c.timer_period_[o] = period;
      char b[120];
      snprintf(b, sizeof b, "\n[timer] every %.4f s -> %s", period, c.mem.cstring(c.oarg(3), 120).c_str());
      c.log += b;
    }
    c.ns_timers.push_back(o);
    c.ret(o);
  };
  // A stopped timer must leave the run loop. This entry is installed last, so it
  // is the one that runs: the old no-op left two mainLoop timers alive and the
  // game ran at twice its speed.
  F["NSTimer|invalidate"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    if (!self) { c.ret(0); return; }
    c.mem.write32(self + 20, 0);
    for (size_t i = 0; i < c.ns_timers.size();) {
      if (c.ns_timers[i] == self) c.ns_timers.erase(c.ns_timers.begin() + i); else i++;
    }
    c.timer_period_.erase(self);
    c.timer_next_.erase(self);
    c.ret(0);
  };

  // ---- UIImage / UIFont
  F["UIImage|imageNamed:"] = [](Core& c) {
    std::string name = nsstring_read(c, c.oarg(0));
    if (getenv("ASTRAL_TRACE")) c.out("[dbg] imageNamed name='" + name + "' base='" + ((c.game_dir.empty() ? c.bundle_dir : c.game_dir) + "/" + name) + "'\n");
    std::string base = (c.game_dir.empty() ? c.bundle_dir : c.game_dir) + "/" + name;
    uint32_t img = image_from_file(c, base);
    if (!img) {
      size_t dot = name.rfind('.');
      if (dot == std::string::npos) img = image_from_file(c, base + ".png");
    }
    if (!img) c.out("UIImage imageNamed: could not load " + name + "\n");
    c.ret(img);
  };
  F["UIImage|imageWithContentsOfFile:"] = [](Core& c) { c.ret(image_from_file(c, nsstring_read(c, c.oarg(0)))); };
  F["UIImage|imageOrientation"] = [](Core& c) { c.ret(0); };
  F["UIImage|CGImage"] = [](Core& c) { c.ret(c.cpu.r[0]); };
  F["UIImage|size"] = [](Core& c) {
    // CGSize holds two floats. Writing the pixel counts as integers makes every
    // sprite built from an image zero-sized, so the background never covers the
    // old frame and moving sprites leave trails.
    uint32_t w = c.float_to_bits((float)c.mem.read32(c.cpu.r[0] + 4));
    uint32_t h = c.float_to_bits((float)c.mem.read32(c.cpu.r[0] + 8));
    if (c.objc_stret_dest) { c.mem.write32(c.objc_stret_dest, w); c.mem.write32(c.objc_stret_dest + 4, h); }
    else { c.cpu.r[0] = w; c.cpu.r[1] = h; }
  };
  F["UIFont|systemFontOfSize:"] = [](Core& c) { c.ret(c.objc_new_object("UIFont", 8)); };
  F["UIFont|boldSystemFontOfSize:"] = [](Core& c) { c.ret(c.objc_new_object("UIFont", 8)); };
  F["UIFont|fontWithName:size:"] = [](Core& c) { c.ret(c.objc_new_object("UIFont", 8)); };

  // ---- Core Foundation
  F["_CFRelease"] = [](Core& c) { c.ret(0); };
  F["_CFRetain"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_CFStringCreateWithCString"] = [](Core& c) { c.ret(nsstring(c, c.mem.cstring(c.arg(1), 4096))); };
  F["_CFStringGetCStringPtr"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0) + 4)); };
  F["_CFStringGetLength"] = [](Core& c) { c.ret((uint32_t)nsstring_read(c, c.arg(0)).size()); };
  F["_CFRunLoopGetCurrent"] = [](Core& c) { c.ret(0x2000); };
  F["_CFRunLoopGetMain"] = F["_CFRunLoopGetCurrent"];
  F["_CFURLCreateFromFileSystemRepresentation"] = [](Core& c) {
    std::string path = c.mem.cstring(c.arg(1), c.arg(2) ? c.arg(2) : 4096);
    uint32_t obj = c.objc_new_object("CFURL", 8);
    c.mem.write32(obj + 4, c.alloc_cstr(path));
    c.ret(obj);
  };
  F["_CFURLGetFileSystemRepresentation"] = [](Core& c) {
    uint32_t url = c.arg(0), resolve = c.arg(1), buf = c.arg(2), max = c.arg(3);
    std::string path = nsstring_read(c, url);
    if (path.size() + 1 <= max) { c.mem.write_bytes(buf, path.c_str(), path.size() + 1); c.ret(1); }
    else c.ret(0);
  };
  F["_CFArrayGetCount"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0) + 4)); };
  F["_CFArrayGetValueAtIndex"] = [](Core& c) {
    uint32_t self = c.arg(0), i = c.arg(1), n = c.mem.read32(self + 4);
    c.ret(i < n ? c.mem.read32(c.mem.read32(self + 8) + i * 4) : 0);
  };
  F["_CFArrayAppendValue"] = [](Core& c) { nsarray_append(c, c.arg(0), c.arg(1)); c.ret(0); };
  F["_CFArrayRemoveValueAtIndex"] = [](Core& c) {
    uint32_t self = c.arg(0), idx = c.arg(1), n = c.mem.read32(self + 4), buf = c.mem.read32(self + 8);
    if (idx < n) {
      for (uint32_t i = idx; i + 1 < n; i++) c.mem.write32(buf + i * 4, c.mem.read32(buf + (i + 1) * 4));
      c.mem.write32(self + 4, n - 1);
    }
    c.ret(0);
  };
  F["_CFArrayRemoveAllValues"] = [](Core& c) { c.mem.write32(c.arg(0) + 4, 0); c.ret(0); };
  F["_CFArraySetValueAtIndex"] = [](Core& c) {
    uint32_t self = c.arg(0), idx = c.arg(1), buf = c.mem.read32(self + 8);
    if (idx < c.mem.read32(self + 4)) c.mem.write32(buf + idx * 4, c.arg(2));
    c.ret(0);
  };
  F["_CFArrayCreateMutable"] = [](Core& c) { c.ret(nsarray(c, {})); };


  // ---- NSUserDefaults: small key/value store in the game's sandbox, so the
  // settings a game writes are still there on the next run. One line per key:
  // <type><key> TAB <text value>.
  F["NSUserDefaults|standardUserDefaults"] = [](Core& c) {
    static uint32_t shared = 0;
    if (!shared) shared = c.objc_new_object("NSUserDefaults", 8);
    c.ret(shared);
  };
  F["NSUserDefaults|alloc"] = [](Core& c) { c.ret(c.objc_new_object("NSUserDefaults", 8)); };
  F["NSUserDefaults|init"] = [](Core& c) { c.ret(c.arg(0)); };
  F["NSUserDefaults|setInteger:forKey:"] = [](Core& c) {
    defaults_put(c, "i" + nsstring_read(c, c.oarg(1)), std::to_string((int32_t)c.oarg(0)));
    c.ret(0);
  };
  F["NSUserDefaults|setBool:forKey:"] = [](Core& c) {
    defaults_put(c, "b" + nsstring_read(c, c.oarg(1)), c.oarg(0) ? "1" : "0");
    c.ret(0);
  };
  F["NSUserDefaults|setFloat:forKey:"] = [](Core& c) {
    defaults_put(c, "f" + nsstring_read(c, c.oarg(1)), std::to_string((int32_t)c.oarg(0)));
    c.ret(0);
  };
  F["NSUserDefaults|setDouble:forKey:"] = [](Core& c) {
    uint64_t v = (uint64_t)c.oarg(0) | ((uint64_t)c.oarg(1) << 32);
    defaults_put(c, "f" + nsstring_read(c, c.oarg(2)), std::to_string((int64_t)v));
    c.ret(0);
  };
  F["NSUserDefaults|setObject:forKey:"] = [](Core& c) {
    uint32_t obj = c.oarg(0);
    std::string key = nsstring_read(c, c.oarg(1));
    std::string cls = obj ? c.objc_class_name_at(c.mem.read32(obj)) : "";
    if (cls == "NSNumber") defaults_put(c, "i" + key, std::to_string((int32_t)c.mem.read32(obj + 4)));
    else defaults_put(c, "s" + key, nsstring_read(c, obj));
    c.ret(0);
  };
  F["NSUserDefaults|stringForKey:"] = [](Core& c) {
    std::string v = defaults_get(c, "s" + nsstring_read(c, c.oarg(0)));
    c.ret(v.empty() ? 0 : nsstring(c, v));
  };
  F["NSUserDefaults|integerForKey:"] = [](Core& c) {
    c.ret((uint32_t)atoi(defaults_get(c, "i" + nsstring_read(c, c.oarg(0))).c_str()));
  };
  F["NSUserDefaults|intForKey:"] = F["NSUserDefaults|integerForKey:"];
  F["NSUserDefaults|boolForKey:"] = [](Core& c) {
    c.ret(defaults_get(c, "b" + nsstring_read(c, c.oarg(0))) == "1");
  };
  F["NSUserDefaults|floatForKey:"] = [](Core& c) {
    c.ret((uint32_t)atoi(defaults_get(c, "f" + nsstring_read(c, c.oarg(0))).c_str()));
  };
  F["NSUserDefaults|doubleForKey:"] = [](Core& c) {
    std::string v = defaults_get(c, "s" + nsstring_read(c, c.oarg(0)));
    uint64_t d = v.empty() ? 0 : (uint64_t)atoll(v.c_str());
    c.ret((uint32_t)d);
  };
  F["NSUserDefaults|objectForKey:"] = [](Core& c) {
    std::string key = nsstring_read(c, c.oarg(0));
    std::string v = defaults_get(c, "s" + key);
    if (!v.empty()) { c.ret(nsstring(c, v)); return; }
    std::string i = defaults_get(c, "i" + key);
    if (i.empty()) { c.ret(0); return; }
    uint32_t o = c.objc_new_object("NSNumber", 8);
    c.mem.write32(o + 4, (uint32_t)atoi(i.c_str()));
    c.ret(o);
  };
  F["NSUserDefaults|removeObjectForKey:"] = [](Core& c) {
    std::string key = nsstring_read(c, c.oarg(0));
    for (const char* t : {"s", "i", "b", "f"}) defaults_erase(c, std::string(t) + key);
    c.ret(0);
  };
  F["NSUserDefaults|synchronize"] = [](Core& c) { defaults_save(c); c.ret(1); };
  F["NSUserDefaults|registerDefaults:"] = [](Core& c) { c.ret(0); };

  F["NSUserDefaults|standardUserDefaults"] = [](Core& c) {
    static uint32_t shared = 0;
    if (!shared) shared = c.objc_new_object("NSUserDefaults", 8);
    c.ret(shared);
  };
  F["NSUserDefaults|init"] = [](Core& c) { c.ret(c.arg(0)); };
  F["NSUserDefaults|alloc"] = [](Core& c) { c.ret(c.objc_new_object("NSUserDefaults", 8)); };
  // ---- CoreGraphics / UIKit drawing
  F["_UIGraphicsPushContext"] = [](Core& c) { c.ret(0); };
  F["_UIGraphicsPopContext"] = [](Core& c) { c.ret(0); };
  F["_CGColorSpaceCreateDeviceRGB"] = [](Core& c) { c.ret(c.objc_new_object("CGColorSpace", 8)); };
  F["_CGColorSpaceRelease"] = [](Core& c) { c.ret(0); };
  F["_CGImageGetAlphaInfo"] = [](Core& c) { c.ret(1); };   // kCGImageAlphaPremultipliedLast
  F["_CGImageGetColorSpace"] = [](Core& c) { c.ret(c.objc_new_object("CGColorSpace", 8)); };
  F["_CGImageGetBytesPerRow"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0) + 4) * 4); };
  F["_CGImageGetBitsPerPixel"] = [](Core& c) { c.ret(32); };
  F["_CGImageGetBitsPerComponent"] = [](Core& c) { c.ret(8); };
  F["_CGImageGetBytesPerComponent"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0) + 4) * 4); };
  F["_CGImageIsMask"] = [](Core& c) { c.ret(0); };
  F["_CGImageRelease"] = [](Core& c) { c.ret(0); };
  F["_CGImageRetain"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_CGImageGetWidth"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0) + 4)); };
  F["_CGImageGetHeight"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0) + 8)); };
  F["_CGContextTranslateCTM"] = [](Core& c) { c.ret(0); };
  F["_CGContextScaleCTM"] = [](Core& c) { c.ret(0); };
  F["_CGContextConcatCTM"] = [](Core& c) { c.ret(0); };
  F["_CGAffineTransformIdentity"] = [](Core& c) { uint32_t t = c.objc_new_object("CGAffineTransform", 24); for (int i = 0; i < 6; i++) c.mem.write32(t + i * 4, i == 0 || i == 4 ? 0x3f800000 : 0); c.ret(t); };
  F["_CGAffineTransformIsIdentity"] = [](Core& c) { c.ret(1); };
  F["_CGAffineTransformScale"] = [](Core& c) { uint32_t t = c.objc_new_object("CGAffineTransform", 24); for (int i = 0; i < 6; i++) c.mem.write32(t + i * 4, i == 0 || i == 4 ? c.arg(1) : 0); c.ret(t); };
  F["_CGContextSetGrayFillColor"] = [](Core& c) { c.ret(0); };
  F["_CGColorSpaceCreateDeviceGray"] = [](Core& c) { c.ret(c.objc_new_object("CGColorSpace", 8)); };
  F["_CGBitmapContextCreate"] = [](Core& c) {
    // data, width, height, bitsPerComponent, bytesPerRow, colorSpace, bitmapInfo
    // Use the caller's buffer when it passes one: the guest later uploads that
    // same buffer to GL, so drawing into a private one leaves the texture blank.
    uint32_t w = c.arg(1), h = c.arg(2), bpr = c.arg(4), data = c.arg(0);
    uint32_t o = c.objc_new_object("CGContext", 20);
    uint32_t buf = data ? data : c.guest_alloc(bpr * h);
    c.mem.write32(o + 4, buf); c.mem.write32(o + 8, w); c.mem.write32(o + 12, h); c.mem.write32(o + 16, bpr);
    c.ret(o);
  };
  F["_CGContextDrawImage"] = [](Core& c) {
    uint32_t ctx = c.arg(0);
    // This ABI passes the CGRect words around r3/sp+0 and the image pointer at sp+4.
    uint32_t img = c.arg(5);
    if (!img) { c.ret(0); return; }
    uint32_t data = c.mem.read32(ctx + 4), bpr = c.mem.read32(ctx + 16);
    if (!data || !bpr) { c.ret(0); return; }
    uint32_t w = c.mem.read32(img + 4), h = c.mem.read32(img + 8), src = c.mem.read32(img + 12);
    if (!w || !h || !src) { c.ret(0); return; }
    for (uint32_t y = 0; y < h; y++)
      for (uint32_t x = 0; x < w && x < bpr / 4; x++)
        c.mem.write32(data + y * bpr + x * 4, c.mem.read32(src + (y * w + x) * 4));
    c.ret(0);
  };
  F["_CGContextSetRGBFillColor"] = [](Core& c) { c.ret(0); };
  F["_CGContextSetRGBStrokeColor"] = [](Core& c) { c.ret(0); };
  F["_CGContextFillRect"] = [](Core& c) { c.ret(0); };
  F["_CGContextClearRect"] = [](Core& c) { c.ret(0); };
  F["_CGContextRelease"] = [](Core& c) { c.ret(0); };
  F["_CGDataProviderCreateWithData"] = [](Core& c) { c.ret(c.objc_new_object("CGDataProvider", 12)); };
  F["_CGImageCreate"] = [](Core& c) {
    uint32_t obj = c.objc_new_object("UIImage", 16);
    c.mem.write32(obj + 4, c.arg(0));
    c.mem.write32(obj + 8, c.arg(1));
    c.mem.write32(obj + 12, c.arg(9));
    c.ret(obj);
  };

}

}  // namespace astral
