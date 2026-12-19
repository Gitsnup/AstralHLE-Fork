// AstralHLE core: HLE registrations for Foundation, UIKit, GLES, OpenAL and AudioToolbox.
#include "core.h"
#include "objc_internal.h"
#include "gles.h"
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <string>
#include <vector>

namespace astral {

void install_objc_hle(Core& core) {
  install_gl_hle(core);
  install_uikit_hle(core);
  Fwd F{core};

  // ---- objc runtime entry points
  for (const char* n : {"_objc_msgSend", "_objc_msgSend_stret", "_objc_msgSendSuper", "_objc_msgSendSuper2",
                        "_objc_msgSendSuper_stret", "_objc_msgSend_fpret"})
    F[n] = [](Core& c) { c.ret(0); };   // dispatched in Core::dispatch_trap, this is a fallback

  F["_objc_copyStruct"] = [](Core& c) {
    uint32_t dst = c.arg(0), src = c.arg(1), n = c.arg(2);
    std::vector<uint8_t> t(n ? n : 1);
    c.mem.read_bytes(src, t.data(), t.size());
    c.mem.write_bytes(dst, t.data(), t.size());
    c.ret(dst);
  };
  // Keep this in step with the handler in uikit_methods.cpp: a property setter
  // that drops its value leaves the getter nil for the rest of the game.
  F["_objc_setProperty"] = [](Core& c) { c.mem.write32(c.arg(0) + c.arg(2), c.arg(3)); c.ret(0); };
  F["_objc_retain"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_objc_retainAutoreleasedReturnValue"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_objc_retainAutoreleaseReturnValue"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_objc_autorelease"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_objc_autoreleaseReturnValue"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_objc_release"] = [](Core& c) { c.ret(0); };
  F["_objc_getClass"] = [](Core& c) { c.ret(c.objc_class_addr(c.mem.cstring(c.arg(0), 128))); };
  F["_objc_lookUpClass"] = F["_objc_getClass"];
  F["_objc_msgLookup"] = F["_objc_getClass"];
  F["_object_getClass"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0))); };
  F["_class_getSuperclass"] = [](Core& c) {
    std::string name = c.objc_class_name_at(c.arg(0));
    auto it = name.empty() ? c.objc_classes.end() : c.objc_classes.find(name);
    if (it != c.objc_classes.end() && it->second.super_addr) { c.ret(it->second.super_addr); return; }
    if (!name.empty()) c.ret(c.objc_class_addr("NSObject"));
  };
  F["_NSClassFromString"] = [](Core& c) {
    uint32_t ns = c.arg(0);
    std::string name = ns ? c.mem.cstring(c.mem.read32(ns + 4), 200) : std::string();
    c.ret(name.empty() ? 0 : c.objc_class_addr(name));
  };
  F["_class_getName"] = [](Core& c) { c.ret(c.alloc_cstr(c.objc_class_name_at(c.arg(0)))); };

  // ---- NSString
  F["NSString|stringWithUTF8String:"] = [](Core& c) { c.ret(nsstring(c, c.mem.cstring(c.oarg(0), 4096))); };
  F["NSString|stringWithCString:"] = F["NSString|stringWithUTF8String:"];
  F["NSString|stringWithString:"] = [](Core& c) { c.ret(nsstring(c, nsstring_read(c, c.oarg(0)))); };
  // An NSRange comes back in r0:r1. NSNotFound is not zero: a caller that
  // tests the location treats zero as "found at the start".
  F["NSString|rangeOfString:"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]), q = nsstring_read(c, c.oarg(0));
    size_t p = q.empty() ? 0 : s.find(q);
    uint32_t loc = 0, len = 0;
    if (q.empty()) { loc = 0; len = 0; }
    else if (p == std::string::npos) { loc = 0x7fffffffu; len = 0; }
    else { loc = (uint32_t)p; len = (uint32_t)q.size(); }
    // The compiler returns NSRange through a hidden buffer, so the two words
    // must go there; a caller that reads r0/r1 only sees stale registers.
    if (c.objc_stret_dest) {
      c.mem.write32(c.objc_stret_dest, loc);
      c.mem.write32(c.objc_stret_dest + 4, len);
      c.cpu.r[0] = c.objc_stret_dest;
    } else {
      c.cpu.r[0] = loc;
      c.cpu.r[1] = len;
    }
  };
  F["NSString|rangeOfString:options:"] = F["NSString|rangeOfString:"];
  F["NSCharacterSet|characterSetWithCharactersInString:"] = [](Core& c) {
    c.ret(nsstring(c, nsstring_read(c, c.oarg(0))));
  };
  F["NSString|rangeOfCharacterFromSet:"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]), set = nsstring_read(c, c.oarg(0));
    uint32_t loc = 0x7fffffffu, len = 0;
    for (size_t i = 0; i < s.size(); i++)
      if (set.find(s[i]) != std::string::npos) { loc = (uint32_t)i; len = 1; break; }
    if (c.objc_stret_dest) {
      c.mem.write32(c.objc_stret_dest, loc);
      c.mem.write32(c.objc_stret_dest + 4, len);
      c.cpu.r[0] = c.objc_stret_dest;
    } else { c.cpu.r[0] = loc; c.cpu.r[1] = len; }
  };
  F["NSString|stringWithFormat:"] = [](Core& c) {
    std::string f = nsstring_read(c, c.oarg(0));
    // A compiler constant string keeps its bytes at +8, an HLE one at +4.
    uint32_t fo = c.oarg(0), f4 = fo ? c.mem.read32(fo + 4) : 0, f8 = fo ? c.mem.read32(fo + 8) : 0;
    uint32_t fp = (f4 < 0x1000 && f8 >= 0x1000) ? f8 : f4;
    std::string s = fp ? c.format_c(fp, c.objc_arg_base + 1, 0, false) : std::string();
    if (getenv("ASTRAL_SELDBG")) fprintf(stderr, "stringWithFormat '%s' -> '%s' (base=%u)\n", f.c_str(), s.c_str(), c.objc_arg_base);
    c.ret(nsstring(c, s));
  };
  F["NSString|init"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr("")); c.ret(c.cpu.r[0]); };
  F["NSString|initWithString:"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(nsstring_read(c, c.oarg(0)))); c.ret(c.cpu.r[0]); };
  F["NSString|initWithUTF8String:"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(c.mem.cstring(c.oarg(0), 4096))); c.ret(c.cpu.r[0]); };
  F["NSString|initWithCString:"] = F["NSString|initWithUTF8String:"];
  F["NSString|initWithFormat:"] = [](Core& c) {
    uint32_t fmt = c.oarg(0);
    uint32_t f4 = fmt ? c.mem.read32(fmt + 4) : 0, f8 = fmt ? c.mem.read32(fmt + 8) : 0;
    uint32_t fp = (f4 < 0x1000 && f8 >= 0x1000) ? f8 : f4;
    c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(fp ? c.format_c(fp, c.objc_arg_base + 1, 0, false) : std::string()));
    c.ret(c.cpu.r[0]);
  };
  F["NSString|initWithBytesNoCopy:length:encoding:freeWhenDone:"] = [](Core& c) {
    uint32_t bytes = c.oarg(0), len = c.oarg(1);
    std::string s = c.mem.cstring(bytes, len ? len : 4096);
    c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(s));
    c.ret(c.cpu.r[0]);
  };
  F["NSString|initWithData:encoding:"] = [](Core& c) {
    uint32_t data = c.oarg(0);
    uint32_t len = c.mem.read32(data + 4), p = c.mem.read32(data + 8);
    c.mem.write32(c.cpu.r[0] + 4, c.alloc_cstr(c.mem.cstring(p, len ? len : 4096)));
    c.ret(c.cpu.r[0]);
  };
  F["NSString|UTF8String"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };  // A string to bytes: UTF-8 and ASCII give the same bytes for the names and
  // paths the games encode. The result is an NSData with the same layout as
  // nsdata(): length at +4, buffer at +8.
  F["NSString|dataUsingEncoding:"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]);
    if (getenv("ASTRAL_XMLDBG"))
      fprintf(stderr, "XML dataUsingEncoding: self=0x%08x w=%08x %08x %08x %08x str='%s' caller=%s\n", c.cpu.r[0],
              c.mem.read32(c.cpu.r[0]), c.mem.read32(c.cpu.r[0] + 4), c.mem.read32(c.cpu.r[0] + 8),
              c.mem.read32(c.cpu.r[0] + 12), s.c_str(), c.symbol_near(c.cpu.r[14] & ~1u).c_str());
    c.ret(nsdata(c, std::vector<uint8_t>(s.begin(), s.end())));
  };
  F["NSString|dataUsingEncoding:allowLossyConversion:"] = F["NSString|dataUsingEncoding:"];
  // Paths: a game splits one into parts to build a file name, then joins them
  // again. The parts of "/a/b" are ("/", "a", "b").
  F["NSString|pathComponents"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]);
    std::vector<uint32_t> v;
    size_t i = 0;
    if (!s.empty() && s[0] == '/') v.push_back(nsstring(c, "/"));
    while (i < s.size()) {
      while (i < s.size() && s[i] == '/') i++;
      size_t st = i;
      while (i < s.size() && s[i] != '/') i++;
      if (i > st) v.push_back(nsstring(c, s.substr(st, i - st)));
    }
    c.ret(nsarray(c, v));
  };
  F["NSString|pathWithComponents:"] = [](Core& c) {
    uint32_t a = c.oarg(0);
    uint32_t n = a ? c.mem.read32(a + 4) : 0, d = a ? c.mem.read32(a + 8) : 0;
    std::string out;
    for (uint32_t i = 0; i < n; i++) {
      std::string s = nsstring_read(c, d ? c.mem.read32(d + i * 4) : 0);
      if (s.empty()) continue;
      if (!out.empty() && out.back() != '/') out += '/';
      out += s[0] == '/' ? s.substr(1) : s;
    }
    if (out.empty()) out = "/";
    c.ret(nsstring(c, out));
  };
  F["NSString|cString"] = F["NSString|UTF8String"];
  // The bytes of a string in a named encoding. The games ask for UTF-8 (4)
  // or ASCII (1); the bytes are the same for the names and paths they use.
  F["NSString|cStringUsingEncoding:"] = [](Core& c) { c.ret(c.alloc_cstr(nsstring_read(c, c.cpu.r[0]))); };
  // CGAffineTransform is six floats and comes back through a hidden pointer
  // in r0, so the first real argument sits in r1.
  F["_CGAffineTransformMakeRotation"] = [](Core& c) {
    uint32_t d = c.arg(0);
    float a = fbits(c.arg(1));
    float sn = sinf(a), cs = cosf(a);
    uint32_t v[6] = { b32(cs), b32(sn), b32(-sn), b32(cs), 0, 0 };
    for (int i = 0; i < 6; i++) c.mem.write32(d + i * 4, v[i]);
    c.ret(d);
  };
  F["_CGAffineTransformMakeTranslation"] = [](Core& c) {
    uint32_t d = c.arg(0);
    uint32_t v[6] = { b32(1), 0, 0, b32(1), c.arg(1), c.arg(2) };
    for (int i = 0; i < 6; i++) c.mem.write32(d + i * 4, v[i]);
    c.ret(d);
  };
  F["_CGAffineTransformMakeScale"] = [](Core& c) {
    uint32_t d = c.arg(0);
    uint32_t v[6] = { c.arg(1), 0, 0, c.arg(2), 0, 0 };
    for (int i = 0; i < 6; i++) c.mem.write32(d + i * 4, v[i]);
    c.ret(d);
  };
  F["_CGAffineTransformConcat"] = [](Core& c) {
    uint32_t d = c.arg(0), a = c.arg(1), b = c.arg(2);
    float t1[6], t2[6];
    for (int i = 0; i < 6; i++) { t1[i] = fbits(c.mem.read32(a + i * 4)); t2[i] = fbits(c.mem.read32(b + i * 4)); }
    float r[6] = { t1[0] * t2[0] + t1[1] * t2[2], t1[0] * t2[1] + t1[1] * t2[3],
                   t1[2] * t2[0] + t1[3] * t2[2], t1[2] * t2[1] + t1[3] * t2[3],
                   t1[4] * t2[0] + t1[5] * t2[2] + t2[4], t1[4] * t2[1] + t1[5] * t2[3] + t2[5] };
    for (int i = 0; i < 6; i++) c.mem.write32(d + i * 4, b32(r[i]));
    c.ret(d);
  };
  // Reads the top-level string entries of an XML plist into an NSDictionary.
  // Cut the Rope 1.6 opens its Info.plist this way for CFBundleVersion, which
  // the About screen prints; a missing value read "ver. (null)". Numbers,
  // dates, arrays and nested dictionaries are skipped.
  F["NSDictionary|dictionaryWithContentsOfFile:"] = [](Core& c) {
    std::string gp = nsstring_read(c, c.oarg(0));
    uint32_t obj = c.objc_new_object("NSDictionary", 8);
    std::string hp = host_path(c, gp);
    if (hp.empty()) hp = gp;
    if (getenv("ASTRAL_XMLDBG")) c.log += "\n[plist] dictionaryWithContentsOfFile: '" + gp + "' -> '" + hp + "'";
    std::ifstream in(hp, std::ios::binary);
    if (!in) { c.ret(obj); return; }
    std::string t((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
    size_t pos = t.find("<dict>");
    if (pos == std::string::npos) { c.ret(obj); return; }   // a binary plist stays empty
    pos += 6;
    auto ws = [&](size_t p) { while (p < t.size() && isspace((unsigned char)t[p])) p++; return p; };
    while (true) {
      pos = ws(pos);
      if (pos >= t.size() || t.compare(pos, 7, "</dict>") == 0) break;
      if (t.compare(pos, 5, "<key>") != 0) break;
      size_t ke = t.find("</key>", pos + 5);
      if (ke == std::string::npos) break;
      std::string key = t.substr(pos + 5, ke - pos - 5);
      pos = ws(ke + 6);
      if (t.compare(pos, 8, "<string>") == 0) {
        size_t ve = t.find("</string>", pos + 8);
        if (ve == std::string::npos) break;
        c.objc_dicts[obj].push_back({ nsstring(c, key), nsstring(c, t.substr(pos + 8, ve - pos - 8)) });
        pos = ve + 9;
        continue;
      }
      if (pos >= t.size() || t[pos] != '<') break;
      size_t ge = t.find('>', pos);
      if (ge == std::string::npos) break;
      std::string tag = t.substr(pos + 1, ge - pos - 1);
      if (!tag.empty() && tag.back() == '/') { pos = ge + 1; continue; }   // <true/>, <array/>
      size_t name_end = tag.find_first_of(" \t\r\n");
      std::string name = tag.substr(0, name_end == std::string::npos ? tag.size() : name_end);
      int depth = 1;
      size_t p = ge + 1;
      while (p < t.size() && depth > 0) {
        size_t o = t.find('<', p);
        if (o == std::string::npos) { p = t.size(); break; }
        if (t.compare(o, 4, "<!--") == 0) { size_t e = t.find("-->", o); p = e == std::string::npos ? t.size() : e + 3; continue; }
        size_t g = t.find('>', o);
        if (g == std::string::npos) { p = t.size(); break; }
        std::string tg = t.substr(o + 1, g - o - 1);
        if (tg == name) depth++;
        else if (tg == "/" + name) depth--;
        p = g + 1;
      }
      pos = p;
    }
    if (getenv("ASTRAL_XMLDBG")) c.log += " entries=" + std::to_string(c.objc_dicts[obj].size());
    c.ret(obj);
  };
  F["NSString|lossyCString"] = F["NSString|UTF8String"];
  F["NSString|length"] = [](Core& c) { c.ret((uint32_t)nsstring_read(c, c.cpu.r[0]).size()); };
  F["NSString|intValue"] = [](Core& c) { c.ret((uint32_t)atoi(nsstring_read(c, c.cpu.r[0]).c_str())); };
  F["NSString|floatValue"] = [](Core& c) { float f = (float)atof(nsstring_read(c, c.cpu.r[0]).c_str()); uint32_t b; memcpy(&b, &f, 4); c.ret(b); };
  F["NSString|doubleValue"] = [](Core& c) {
    double d = atof(nsstring_read(c, c.cpu.r[0]).c_str());
    uint64_t b; memcpy(&b, &d, 8); c.ret64(b);
  };
  F["NSString|isEqualToString:"] = [](Core& c) { c.ret((uint32_t)(nsstring_read(c, c.cpu.r[0]) == nsstring_read(c, c.oarg(0)))); };
  F["NSString|isEqual:"] = [](Core& c) { c.ret((uint32_t)(nsstring_read(c, c.cpu.r[0]) == nsstring_read(c, c.oarg(0)))); };
  F["NSString|hasPrefix:"] = [](Core& c) { std::string s = nsstring_read(c, c.cpu.r[0]), p = nsstring_read(c, c.oarg(0)); c.ret((uint32_t)(s.size() >= p.size() && s.compare(0, p.size(), p) == 0)); };
  F["NSString|hasSuffix:"] = [](Core& c) { std::string s = nsstring_read(c, c.cpu.r[0]), p = nsstring_read(c, c.oarg(0)); c.ret((uint32_t)(s.size() >= p.size() && s.compare(s.size() - p.size(), p.size(), p) == 0)); };
  F["NSString|compare:"] = [](Core& c) { std::string s = nsstring_read(c, c.cpu.r[0]), o = nsstring_read(c, c.oarg(0)); c.ret((uint32_t)(s < o ? -1 : s > o ? 1 : 0)); };
  F["NSString|caseInsensitiveCompare:"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]), o = nsstring_read(c, c.oarg(0));
    auto low = [](std::string t) { for (auto& ch : t) ch = (char)tolower((unsigned char)ch); return t; };
    std::string a = low(s), b = low(o);
    c.ret((uint32_t)(a < b ? -1 : a > b ? 1 : 0));
  };
  F["NSString|substringFromIndex:"] = [](Core& c) { std::string s = nsstring_read(c, c.cpu.r[0]); uint32_t i = c.oarg(0); c.ret(nsstring(c, i < s.size() ? s.substr(i) : "")); };
  F["NSString|substringToIndex:"] = [](Core& c) { std::string s = nsstring_read(c, c.cpu.r[0]); uint32_t i = c.oarg(0); c.ret(nsstring(c, i <= s.size() ? s.substr(0, i) : s)); };
  F["NSString|substringWithRange:"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]);
    uint32_t loc = c.oarg(0), len = c.oarg(1);
    c.ret(nsstring(c, loc <= s.size() ? s.substr(loc, len) : ""));
  };
  F["NSString|stringByAppendingPathComponent:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    std::string a = nsstring_read(c, self), b = nsstring_read(c, c.oarg(0));
    if (!a.empty() && a.back() != '/') a += '/';
    c.ret(nsstring(c, a + b));
  };
  F["NSString|stringByDeletingLastPathComponent"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]);
    size_t p = s.find_last_of('/');
    c.ret(nsstring(c, p == std::string::npos ? std::string(".") : p == 0 ? std::string("/") : s.substr(0, p)));
  };
  F["NSString|lastPathComponent"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]);
    size_t p = s.find_last_of('/');
    c.ret(nsstring(c, p == std::string::npos ? s : s.substr(p + 1)));
  };
  // A loader splits "level.xml" into a base name and an extension, then asks
  // the bundle for the pair. A nil answer here made it read the bundle folder
  // itself, so the level data never arrived and the loader never finished.
  F["NSString|pathExtension"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]);
    size_t slash = s.find_last_of('/');
    size_t dot = s.find_last_of('.');
    if (dot == std::string::npos || (slash != std::string::npos && dot < slash)) { c.ret(nsstring(c, "")); return; }
    c.ret(nsstring(c, s.substr(dot + 1)));
  };
  F["NSString|stringByDeletingPathExtension"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]);
    size_t slash = s.find_last_of('/');
    size_t dot = s.find_last_of('.');
    if (dot != std::string::npos && (slash == std::string::npos || dot > slash)) s.erase(dot);
    c.ret(nsstring(c, s));
  };
  F["NSString|getCharacters:"] = [](Core& c) {   // UTF-16 text into a caller buffer
    std::string s = nsstring_read(c, c.cpu.r[0]);
    uint32_t p = c.oarg(0);
    for (size_t i = 0; i < s.size(); i++) {
      uint16_t u = (unsigned char)s[i];
      c.mem.write8(p + i * 2, (uint8_t)u);
      c.mem.write8(p + i * 2 + 1, (uint8_t)(u >> 8));
    }
  };
  F["NSString|stringByAppendingPathExtension:"] = [](Core& c) {
    std::string a = nsstring_read(c, c.cpu.r[0]), b = nsstring_read(c, c.oarg(0));
    c.ret(nsstring(c, a + "." + b));
  };
  F["NSString|stringByAppendingString:"] = [](Core& c) { c.ret(nsstring(c, nsstring_read(c, c.cpu.r[0]) + nsstring_read(c, c.oarg(0)))); };
  F["NSString|compare:options:"] = [](Core& c) {
    std::string a = nsstring_read(c, c.cpu.r[0]), b = nsstring_read(c, c.oarg(0));
    c.ret((uint32_t)(a < b ? -1 : a > b ? 1 : 0));
  };
  F["NSString|stringByReplacingOccurrencesOfString:withString:"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]), f = nsstring_read(c, c.oarg(0)), t = nsstring_read(c, c.oarg(1));
    if (f.empty()) { c.ret(c.cpu.r[0]); return; }
    size_t p = 0;
    while ((p = s.find(f, p)) != std::string::npos) { s.replace(p, f.size(), t); p += t.size(); }
    c.ret(nsstring(c, s));
  };
  F["NSString|componentsSeparatedByString:"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]), sep = nsstring_read(c, c.oarg(0));
    std::vector<uint32_t> parts;
    if (sep.empty()) { parts.push_back(nsstring(c, s)); }
    else {
      size_t p = 0, q;
      while ((q = s.find(sep, p)) != std::string::npos) { parts.push_back(nsstring(c, s.substr(p, q - p))); p = q + sep.size(); }
      parts.push_back(nsstring(c, s.substr(p)));
    }
    c.ret(nsarray(c, parts));
  };
  F["NSString|lengthOfBytesUsingEncoding:"] = [](Core& c) { c.ret((uint32_t)nsstring_read(c, c.cpu.r[0]).size()); };
  F["NSString|stringWithCString:encoding:"] = [](Core& c) { c.ret(nsstring(c, c.mem.cstring(c.oarg(0), 1 << 20))); };
  F["NSMutableString|stringWithCapacity:"] = [](Core& c) { c.ret(nsstring(c, std::string())); };
  // A mutable string keeps its text behind the pointer at +4, so appending can
  // swap in a longer buffer and every holder of the object sees the new text.
  F["NSString|appendString:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    if (c.mem.read32(self + 4) < 0x1000) return;   // a constant string is read-only
    c.mem.write32(self + 4, c.alloc_cstr(nsstring_read(c, self) + nsstring_read(c, c.oarg(0))));
  };
  F["NSMutableString|appendString:"] = F["NSString|appendString:"];
  F["NSString|stringByAppendingFormat:"] = [](Core& c) { c.ret(nsstring(c, nsstring_read(c, c.cpu.r[0]))); };
  // A number prints as its value; the games here only show counters with it.
  F["NSNumber|stringValue"] = [](Core& c) {
    uint32_t o = c.cpu.r[0];
    int32_t v = (int32_t)c.mem.read32(o + 4);
    c.ret(nsstring(c, std::to_string(v)));
  };
  F["NSArray|arrayByAddingObject:"] = [](Core& c) {
    uint32_t a = c.cpu.r[0], n = c.mem.read32(a + 4), d = c.mem.read32(a + 8);
    std::vector<uint32_t> v;
    for (uint32_t i = 0; i < n && d; i++) v.push_back(c.mem.read32(d + i * 4));
    v.push_back(c.oarg(0));
    c.ret(nsarray(c, v));
  };
  F["NSMutableData|data"] = [](Core& c) { c.ret(nsdata(c, {})); };
  // Fast enumeration: the loop asks for a batch of objects, then for none.
  auto fast_enum = [](Core& c) {
    uint32_t self = c.cpu.r[0], state = c.oarg(0);
    uint32_t n = c.mem.read32(self + 4), d = c.mem.read32(self + 8);
    uint32_t pos = state ? c.mem.read32(state) : n;
    if (!state || !d || pos >= n) { c.ret(0); return; }
    c.mem.write32(state, n);              // the next call finds it done
    c.mem.write32(state + 4, d + pos * 4);
    c.mem.write32(state + 8, state + 20); // mutations pointer
    c.mem.write32(state + 20, 1);
    c.ret(n - pos);
  };
  F["NSArray|countByEnumeratingWithState:objects:count:"] = fast_enum;
  F["NSMutableArray|countByEnumeratingWithState:objects:count:"] = fast_enum;
  F["NSSet|countByEnumeratingWithState:objects:count:"] = fast_enum;
  F["NSMutableSet|countByEnumeratingWithState:objects:count:"] = fast_enum;
  F["NSMutableDictionary|countByEnumeratingWithState:objects:count:"] = [](Core& c) { c.ret(0); };
  F["NSDictionary|countByEnumeratingWithState:objects:count:"] = [](Core& c) { c.ret(0); };
  F["NSLocale|currentLocale"] = [](Core& c) { c.ret(c.objc_new_object("NSLocale", 8)); };
  F["NSLocale|localeIdentifier"] = [](Core& c) { c.ret(nsstring(c, "en_US")); };
  F["NSLocale|preferredLanguages"] = [](Core& c) { c.ret(nsarray(c, { nsstring(c, "en") })); };
  // NSProcessInfo answers the few facts a game reads at boot. The uptime grows
  // with the emulated frames, so a game that waits on it makes progress.
  F["NSProcessInfo|processInfo"] = [](Core& c) { c.ret(c.objc_new_object("NSProcessInfo", 8)); };
  F["NSProcessInfo|processName"] = [](Core& c) { c.ret(nsstring(c, c.app_name)); };
  F["NSProcessInfo|systemUptime"] = [](Core& c) { c.ret(b32((float)c.frames_run / 60.0f)); };
  F["NSProcessInfo|processorCount"] = [](Core& c) { c.ret(1); };
  F["NSProcessInfo|operatingSystemVersionString"] = [](Core& c) { c.ret(nsstring(c, "iPhone OS 3.2")); };
  F["NSString|uppercaseString"] = [](Core& c) {
    std::string s = nsstring_read(c, c.cpu.r[0]);
    for (auto& ch : s) ch = (char)toupper((unsigned char)ch);
    c.ret(nsstring(c, s));
  };
  F["NSTimeZone|localTimeZone"] = [](Core& c) { c.ret(c.objc_new_object("NSTimeZone", 8)); };
  F["NSTimeZone|systemTimeZone"] = F["NSTimeZone|localTimeZone"];
  F["NSTimeZone|secondsFromGMT"] = [](Core& c) { c.ret(0); };
  F["NSTimeZone|name"] = [](Core& c) { c.ret(nsstring(c, "GMT")); };
  F["NSFileManager|removeItemAtPath:error:"] = [](Core& c) {
    std::string p = host_path(c, nsstring_read(c, c.oarg(0)));
    c.ret(p.empty() ? 0 : (uint32_t)(remove(p.c_str()) == 0));
  };
  F["NSThread|isCancelled"] = [](Core& c) { c.ret(0); };

  // ---- NSData
  F["NSData|dataWithContentsOfFile:"] = [](Core& c) { c.ret(read_file_as_nsdata(c, nsstring_read(c, c.oarg(0)))); };
  F["NSData|dataWithContentsOfFile:options:error:"] = F["NSData|dataWithContentsOfFile:"];
  F["NSMutableData|dataWithContentsOfFile:"] = F["NSData|dataWithContentsOfFile:"];
  F["NSMutableData|dataWithContentsOfFile:options:error:"] = F["NSData|dataWithContentsOfFile:"];
  F["NSString|stringWithContentsOfFile:encoding:error:"] = [](Core& c) {
    std::string p = host_path(c, nsstring_read(c, c.oarg(0)));
    std::ifstream f(p, std::ios::binary);
    if (!f) { c.ret(0); return; }
    std::string s((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
    c.ret(nsstring(c, s));
  };
  F["NSData|dataWithBytes:length:"] = [](Core& c) {
    uint32_t p = c.oarg(0), n = c.oarg(1);
    std::vector<uint8_t> bytes(n);
    if (n) c.mem.read_bytes(p, bytes.data(), n);
    c.ret(nsdata(c, bytes));
  };
  F["NSData|bytes"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 8)); };
  F["NSData|length"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["NSData|data"] = [](Core& c) { c.ret(c.cpu.r[0]); };
  F["NSData|init"] = [](Core& c) { c.ret(c.cpu.r[0]); };

  // ---- NSBundle
  F["NSBundle|mainBundle"] = [](Core& c) {
    uint32_t obj = c.objc_new_object("NSBundle", 8);
    c.mem.write32(obj + 4, c.alloc_cstr("/var/mobile/Applications/AstralHLE/" + c.app_name + ".app"));
    c.ret(obj);
  };
  F["NSBundle|bundlePath"] = [](Core& c) {
    c.ret(nsstring(c, "/var/mobile/Applications/AstralHLE/" + c.app_name + ".app"));
  };
  F["NSBundle|resourcePath"] = F["NSBundle|bundlePath"];
  F["NSBundle|pathForResource:ofType:"] = [](Core& c) {
    std::string name = nsstring_read(c, c.oarg(0)), type = nsstring_read(c, c.oarg(1));
    std::string path = "/var/mobile/Applications/AstralHLE/" + c.app_name + ".app/" + name;
    if (!type.empty()) path += "." + type;
    c.ret(nsstring(c, path));
  };
  // The directory is part of the path: a pack lives in its own folder.
  F["NSBundle|pathForResource:ofType:inDirectory:"] = [](Core& c) {
    std::string name = nsstring_read(c, c.oarg(0)), type = nsstring_read(c, c.oarg(1)), dir = nsstring_read(c, c.oarg(2));
    std::string path = "/var/mobile/Applications/AstralHLE/" + c.app_name + ".app/";
    if (!dir.empty()) path += dir + "/";
    path += name;
    if (!type.empty()) path += "." + type;
    if (getenv("ASTRAL_XMLDBG"))
      fprintf(stderr, "XML bundle name='%s' type='%s' dir='%s' -> '%s'\n", name.c_str(), type.c_str(), dir.c_str(), path.c_str());
    c.ret(nsstring(c, path));
  };
  // Info.plist values, read from the bundle the game was imported from. The
  // About screen prints "ver. %@" with CFBundleVersion: without it the text
  // read "ver. (null)".
  auto info_value = [](Core& c, const std::string& key, std::string& out) -> bool {
    std::string dir = c.bundle_dir.empty() ? c.game_dir : c.bundle_dir;
    if (key.empty() || dir.empty()) return false;
    return read_plist_string(dir + "/Info.plist", key, out);
  };
  F["NSBundle|infoDictionary"] = [info_value](Core& c) {
    uint32_t d = c.objc_new_object("NSDictionary", 8);
    for (const char* k : { "CFBundleVersion", "CFBundleShortVersionString", "CFBundleIdentifier",
                           "CFBundleName", "CFBundleDisplayName", "CFBundleExecutable",
                           "CFBundleDevelopmentRegion" }) {
      std::string v;
      if (info_value(c, k, v)) c.objc_dicts[d].push_back({ nsstring(c, k), nsstring(c, v) });
    }
    c.ret(d);
  };
  F["NSBundle|objectForInfoDictionaryKey:"] = [info_value](Core& c) {
    std::string key = nsstring_read(c, c.oarg(0)), v;
    if (!info_value(c, key, v) && key == "CFBundleShortVersionString")
      info_value(c, "CFBundleVersion", v);   // older plists have only this one
    c.ret(v.empty() ? 0 : nsstring(c, v));
  };
  // -loadNibNamed:owner: builds the nib next to the executable and connects its outlets.
  F["NSBundle|loadNibNamed:owner:"] = [](Core& c) {
    std::string name = nsstring_read(c, c.oarg(0));
    uint32_t owner = c.oarg(1);
    if (name.size() > 4 && name.compare(name.size() - 4, 4, ".nib") == 0) name.resize(name.size() - 4);
    uint32_t view = 0;
    std::string path;
    if (!name.empty()) nib_path(c, name, path);
    if (getenv("ASTRAL_TRACE")) fprintf(stderr, "[nib] loadNibNamed '%s' -> '%s'\n", name.c_str(), path.c_str());
    bool ok = !path.empty() && load_nib(c, path, owner, &view);
    c.ret(ok ? 1 : 0);
  };
  F["NSBundle|loadNibNamed:owner:options:"] = F["NSBundle|loadNibNamed:owner:"];
  F["NSBundle|bundleIdentifier"] = [](Core& c) { c.ret(nsstring(c, "com.astralhle." + c.app_name)); };


  install_objc_hle_ui(F);
  install_objc_hle_data(F);
  install_objc_hle_audio(F);
  install_objc_hle_runtime(F);
}

}  // namespace astral
