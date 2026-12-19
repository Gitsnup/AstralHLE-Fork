// AstralHLE core: minimal NSKeyedArchiver nib loader for iPhone OS 2.x.
//
// The nib is a binary plist whose $objects array holds keyed-archived UIKit
// objects. This loader creates the views, sets their frames, images, text and
// colours, adds the subviews, and applies the outlet connections by ivar name.
#include "core.h"
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <dirent.h>
#include <functional>
#include <string>
#include <vector>

namespace astral {

namespace {

struct PV {
  enum Kind { Null, Bool, Int, Real, Str, Data, UID, Array, Dict } kind = Null;
  bool b = false;
  int64_t i = 0;
  double r = 0;
  std::string s;
  std::vector<uint8_t> data;
  uint32_t uid = 0;
  std::vector<PV> arr;
  std::vector<std::pair<std::string, PV>> dict;
  const PV* get(const std::string& k) const {
    for (auto& kv : dict) if (kv.first == k) return &kv.second;
    return nullptr;
  }
};

struct BPlist {
  const std::vector<uint8_t>& f;
  uint8_t offsz = 0, refsz = 0;
  uint64_t nobj = 0, top = 0, offtab = 0;
  std::vector<uint64_t> offs;

  explicit BPlist(const std::vector<uint8_t>& bytes) : f(bytes) {}

  uint64_t rd(uint64_t o, int n) const {
    uint64_t v = 0;
    for (int i = 0; i < n; i++) v = (v << 8) | (o + i < f.size() ? f[o + i] : 0);
    return v;
  }
  // o is the offset of the marker byte; the length nibble is in that byte.
  bool read_len(uint64_t o, uint64_t& len, int& hdr) const {
    if (o >= f.size()) return false;
    uint8_t m = f[o];
    if ((m & 0xf) == 0xf) {          // low nibble 0xF: an int object holds the length
      if (o + 1 >= f.size()) return false;
      int n = 1 << (f[o + 1] & 0xf);
      len = rd(o + 2, n);
      hdr = 2 + n;
    } else {
      len = m & 0xf;
      hdr = 1;
    }
    return true;
  }
  bool obj(uint64_t idx, PV& out, int depth) const {
    if (depth > 32 || idx >= nobj || idx >= offs.size()) return false;
    uint64_t o = offs[idx];
    if (o >= f.size()) return false;
    uint8_t m = f[o], hi = m >> 4, lo = m & 0xf;
    switch (hi) {
      case 0x0:
        out.kind = PV::Bool;
        out.b = (m == 0x09);
        return true;
      case 0x1: {
        int n = 1 << lo;
        out.kind = PV::Int;
        out.i = (int64_t)rd(o + 1, n);
        return true;
      }
      case 0x2: {
        int n = 1 << lo;
        if (n == 4) {
          uint32_t b = (uint32_t)rd(o + 1, 4);
          float fl; memcpy(&fl, &b, 4); out.r = fl;
        } else {
          uint64_t b = rd(o + 1, 8);
          double d; memcpy(&d, &b, 8); out.r = d;
        }
        out.kind = PV::Real;
        return true;
      }
      case 0x3: {
        uint64_t b = rd(o + 1, 8);
        double d; memcpy(&d, &b, 8); out.r = d;
        out.kind = PV::Real;
        return true;
      }
      case 0x4: {
        uint64_t len; int hdr;
        if (!read_len(o, len, hdr)) return false;
        out.kind = PV::Data;
        size_t start = (size_t)(o + hdr);
        if (start + len > f.size()) return false;
        out.data.assign(f.begin() + start, f.begin() + start + len);
        return true;
      }
      case 0x5: {
        uint64_t len; int hdr;
        if (!read_len(o, len, hdr)) return false;
        size_t start = (size_t)(o + hdr);
        if (start + len > f.size()) return false;
        out.kind = PV::Str;
        out.s.assign((const char*)f.data() + start, (size_t)len);
        return true;
      }
      case 0x6: {
        uint64_t len; int hdr;
        if (!read_len(o, len, hdr)) return false;
        size_t start = (size_t)(o + hdr);
        out.kind = PV::Str;
        for (uint64_t k = 0; k < len; k++) {
          if (start + k * 2 + 1 >= f.size()) break;
          uint16_t ch = (uint16_t)((f[start + k * 2] << 8) | f[start + k * 2 + 1]);
          if (ch < 0x80) out.s.push_back((char)ch);
          else if (ch < 0x800) {
            out.s.push_back((char)(0xC0 | (ch >> 6)));
            out.s.push_back((char)(0x80 | (ch & 0x3F)));
          } else {
            out.s.push_back((char)(0xE0 | (ch >> 12)));
            out.s.push_back((char)(0x80 | ((ch >> 6) & 0x3F)));
            out.s.push_back((char)(0x80 | (ch & 0x3F)));
          }
        }
        return true;
      }
      case 0x8:
        out.kind = PV::UID;
        out.uid = (uint32_t)rd(o + 1, lo + 1);
        return true;
      case 0xA: {
        uint64_t count; int hdr;
        if (!read_len(o, count, hdr)) return false;
        out.kind = PV::Array;
        uint64_t p = o + hdr;
        for (uint64_t k = 0; k < count; k++) {
          uint64_t r = rd(p, refsz); p += refsz;
          PV e;
          if (!obj(r, e, depth + 1)) return false;
          out.arr.push_back(std::move(e));
        }
        return true;
      }
      case 0xD: {
        uint64_t count; int hdr;
        if (!read_len(o, count, hdr)) return false;
        out.kind = PV::Dict;
        uint64_t p = o + hdr;
        std::vector<uint64_t> keys;
        for (uint64_t k = 0; k < count; k++) { keys.push_back(rd(p, refsz)); p += refsz; }
        for (uint64_t k = 0; k < count; k++) {
          uint64_t vr = rd(p, refsz); p += refsz;
          PV key, val;
          if (!obj(keys[(size_t)k], key, depth + 1)) return false;
          if (!obj(vr, val, depth + 1)) return false;
          out.dict.push_back({key.s, std::move(val)});
        }
        return true;
      }
      default:
        return false;
    }
  }
  bool parse(PV& root) {
    if (f.size() < 40 || memcmp(f.data(), "bplist00", 8) != 0) return false;
    size_t t = f.size() - 32;
    offsz = f[t + 6];
    refsz = f[t + 7];
    nobj = rd(t + 8, 8);
    top = rd(t + 16, 8);
    offtab = rd(t + 24, 8);
    if (!offsz || !refsz || !nobj || nobj > 200000) return false;
    if (offtab + nobj * offsz > f.size()) return false;
    offs.resize((size_t)nobj);
    for (uint64_t i = 0; i < nobj; i++) offs[(size_t)i] = rd(offtab + i * offsz, offsz);
    return obj(top, root, 0);
  }
};

uint32_t b32(float f) { uint32_t b; memcpy(&b, &f, 4); return b; }

void set_rect(Core& c, uint32_t obj, float x, float y, float w, float h) {
  c.mem.write32(obj + 4, b32(x)); c.mem.write32(obj + 8, b32(y));
  c.mem.write32(obj + 12, b32(w)); c.mem.write32(obj + 16, b32(h));
}

uint32_t nsstring(Core& c, const std::string& s) {
  uint32_t o = c.objc_new_object("NSString", 8);
  c.mem.write32(o + 4, c.alloc_cstr(s));
  return o;
}

void add_subview(Core& c, uint32_t parent, uint32_t child) {
  if (!parent || !child) return;
  auto& v = c.view_subviews[parent];
  if (std::find(v.begin(), v.end(), child) == v.end()) v.push_back(child);
  c.view_superview[child] = parent;
}

// Reads one string value from an XML or a binary (bplist00) plist file.
bool read_plist_string_impl(const std::string& path, const std::string& key, std::string& out) {
  std::ifstream in(path, std::ios::binary);
  if (!in) return false;
  std::vector<uint8_t> bytes((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  if (bytes.size() > 8 && memcmp(bytes.data(), "bplist00", 8) == 0) {
    BPlist bp(bytes);
    PV root;
    if (!bp.parse(root) || root.kind != PV::Dict) return false;
    const PV* v = root.get(key);
    if (!v || v->kind != PV::Str) return false;
    out = v->s;
    return true;
  }
  std::string text(bytes.begin(), bytes.end());
  size_t k = text.find("<key>" + key + "</key>");
  if (k == std::string::npos) return false;
  size_t s = text.find("<string>", k);
  if (s == std::string::npos) return false;
  s += 8;
  size_t e = text.find("</string>", s);
  if (e == std::string::npos) return false;
  out = text.substr(s, e - s);
  return true;
}

}  // namespace

bool read_plist_string(const std::string& path, const std::string& key, std::string& out) {
  return read_plist_string_impl(path, key, out);
}

// A nib sits in the bundle root or in a language folder (English.lproj and the
// like). Newer builds move every nib into one of those folders.
bool nib_path(Core& c, const std::string& name, std::string& out) {
  std::string dir = c.bundle_dir.empty() ? c.game_dir : c.bundle_dir;
  if (dir.empty()) return false;
  std::string plain = dir + "/" + name + ".nib";
  std::ifstream test(plain, std::ios::binary);
  if (test) { out = plain; return true; }
  for (const char* lang : { "English", "en", "Base" }) {
    std::string p = dir + "/" + lang + ".lproj/" + name + ".nib";
    std::ifstream f(p, std::ios::binary);
    if (f) { out = p; return true; }
  }
  if (DIR* d = opendir(dir.c_str())) {
    std::string found;
    while (struct dirent* e = readdir(d)) {
      std::string n = e->d_name;
      if (n.size() < 6 || n.compare(n.size() - 6, 6, ".lproj") != 0) continue;
      std::string p = dir + "/" + n + "/" + name + ".nib";
      std::ifstream f(p, std::ios::binary);
      if (f) { found = p; break; }
    }
    closedir(d);
    if (!found.empty()) { out = found; return true; }
  }
  return false;
}

bool load_nib(Core& c, const std::string& path, uint32_t owner, uint32_t* out_view,
              const std::string& owner_class, uint32_t* out_window) {
  if (out_view) *out_view = 0;
  if (out_window) *out_window = 0;
  std::ifstream in(path, std::ios::binary);
  if (!in) { c.log += "\n[nib] cannot open " + path; return false; }
  std::vector<uint8_t> bytes((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  BPlist bp(bytes);
  PV root;
  if (!bp.parse(root)) { c.log += "\n[nib] bplist parse failed"; return false; }
  if (root.kind != PV::Dict) { c.log += "\n[nib] root is not a dict"; return false; }
  const PV* objs = root.get("$objects");
  const PV* top = root.get("$top");
  if (!objs || objs->kind != PV::Array || !top || top->kind != PV::Dict) {
    c.log += "\n[nib] missing $objects/$top";
    return false;
  }
  const std::vector<PV>& O = objs->arr;

  auto class_name = [&](uint32_t idx) -> std::string {
    if (idx >= O.size() || O[idx].kind != PV::Dict) return std::string();
    const PV* cl = O[idx].get("$class");
    if (!cl || cl->kind != PV::UID || cl->uid >= O.size()) return std::string();
    const PV* cn = O[cl->uid].get("$classname");
    return (cn && cn->kind == PV::Str) ? cn->s : std::string();
  };
  auto str = [&](const PV* v) -> std::string {
    if (!v) return std::string();
    if (v->kind == PV::Str) return v->s;
    if (v->kind == PV::UID && v->uid < O.size() && O[v->uid].kind == PV::Str) return O[v->uid].s;
    return std::string();
  };
  auto num = [&](const PV* v, double def = 0) -> double {
    if (!v) return def;
    if (v->kind == PV::Real) return v->r;
    if (v->kind == PV::Int) return (double)v->i;
    return def;
  };
  auto uid_of = [&](const PV* v) -> int {
    return (v && v->kind == PV::UID) ? (int)v->uid : -1;
  };
  auto array_of = [&](const PV* v) -> const std::vector<PV>* {
    if (!v || v->kind != PV::UID || v->uid >= O.size()) return nullptr;
    const PV* ns = O[v->uid].get("NS.objects");
    return (ns && ns->kind == PV::Array) ? &ns->arr : nullptr;
  };

  std::vector<uint32_t> inst(O.size(), 0);
  std::function<uint32_t(uint32_t)> make = [&](uint32_t idx) -> uint32_t {
    if (idx >= O.size()) return 0;
    if (inst[idx]) return inst[idx];
    if (O[idx].kind != PV::Dict) return 0;
    std::string cls = class_name(idx);
    if (cls.empty()) return 0;

    if (cls == "UIProxyObject") {
      std::string id = str(O[idx].get("UIProxiedObjectIdentifier"));
      inst[idx] = (id == "IBFilesOwner") ? owner : 0;
      return inst[idx];
    }
    if (cls == "UIClassSwapper") {
      cls = str(O[idx].get("UIClassName"));
      if (cls.empty()) return 0;
    }
    // A rounded rect button is a plain UIButton: same view, same title, so the
    // button methods and the drawing of a button must apply to it too.
    if (cls == "UIRoundedRectButton") cls = "UIButton";
    if (cls == "UIImageNibPlaceholder") {
      uint32_t img = c.load_image(str(O[idx].get("UIResourceName")));
      inst[idx] = img;
      return img;
    }
    if (cls == "UIFont") {
      uint32_t f = c.objc_new_object("UIFont", 8);
      c.mem.write32(f + 4, b32((float)num(O[idx].get("UIFontPointSize"), 17)));
      inst[idx] = f;
      return f;
    }
    if (cls == "UIDeviceRGBColor" || cls == "UICGColor" || cls == "UIColor") {
      uint32_t col = c.objc_new_object("UIColor", 20);
      c.mem.write32(col + 4, b32((float)num(O[idx].get("UIRed"))));
      c.mem.write32(col + 8, b32((float)num(O[idx].get("UIGreen"))));
      c.mem.write32(col + 12, b32((float)num(O[idx].get("UIBlue"))));
      c.mem.write32(col + 16, b32((float)num(O[idx].get("UIAlpha"), 1)));
      inst[idx] = col;
      return col;
    }
    if (cls == "NSArray" || cls == "NSObject" || cls == "UIRuntimeOutletConnection" ||
        cls == "UIRuntimeConnection" || cls == "UIViewTemplate")
      return 0;

    // The main nib holds the delegate itself. Give back the object the caller
    // already made, so the window/view/viewController outlets land on it.
    if (owner && !owner_class.empty() && cls == owner_class) { inst[idx] = owner; return owner; }
    uint32_t obj = c.objc_new_object(cls);
    inst[idx] = obj;
    // UIKit unarchives a nib object with -initWithCoder:. Programs put their own
    // set-up there (sounds, settings, textures), so run it when the class has one.
    if (!owner || obj != owner) {
      auto cc = c.objc_classes.find(cls);
      if (cc != c.objc_classes.end() && cc->second.guest_methods.count("initWithCoder:"))
        c.objc_call(obj, "initWithCoder:", { 0 });
    }
    float bx = 0, by = 0, bw = 0, bh = 0, cx = 0, cy = 0;
    if (const PV* b = O[idx].get("UIBounds"))
      sscanf(str(b).c_str(), "{{%f, %f}, {%f, %f}}", &bx, &by, &bw, &bh);
    if (const PV* ce = O[idx].get("UICenter"))
      sscanf(str(ce).c_str(), "{%f, %f}", &cx, &cy);
    set_rect(c, obj, cx - bw / 2, cy - bh / 2, bw, bh);
    c.mem.write32(obj + 20, b32(1.0f));
    if (const PV* im = O[idx].get("UIImage")) { uint32_t i = make((uint32_t)uid_of(im)); if (i) c.mem.write32(obj + 28, i); }
    if (const PV* tx = O[idx].get("UIText")) c.mem.write32(obj + 28, nsstring(c, str(tx)));
    if (const PV* tc = O[idx].get("UITextColor")) { uint32_t col = make((uint32_t)uid_of(tc)); if (col) c.mem.write32(obj + 32, col); }
    if (const PV* fo = O[idx].get("UIFont")) { uint32_t f = make((uint32_t)uid_of(fo)); if (f) c.mem.write32(obj + 36, f); }
    if (const PV* bg = O[idx].get("UIBackgroundColor")) { uint32_t col = make((uint32_t)uid_of(bg)); if (col) c.mem.write32(obj + 28, col); }
    if (const PV* hd = O[idx].get("UIHidden")) c.mem.write32(obj + 24, (hd->kind == PV::Bool && hd->b) ? 1 : 0);
    // A button keeps its title per state in a dictionary. Take the normal
    // state (key 0), which is what the picture shows until the game changes it.
    if (cls == "UIButton") {
      const PV* st = O[idx].get("UIButtonStatefulContent");
      if (getenv("ASTRAL_TRACE")) fprintf(stderr, "[nib] button obj %u state=%d\n", idx, st ? (int)st->kind : -1);
      if (st && st->kind == PV::UID && st->uid < O.size()) {
        const PV& sd = O[st->uid];
        // NS.keys and NS.objects can be an inline array or a reference to one.
        auto as_arr = [&](const PV* v) -> const std::vector<PV>* {
          if (!v) return nullptr;
          if (v->kind == PV::Array) return &v->arr;
          return array_of(v);
        };
        const std::vector<PV>* keys = as_arr(sd.get("NS.keys"));
        const std::vector<PV>* vals = as_arr(sd.get("NS.objects"));
        int pick = -1;
        if (keys && vals && keys->size() == vals->size()) {
          for (size_t k = 0; k < keys->size(); k++) {
            int ku = uid_of(&(*keys)[k]);
            if (ku >= 0 && (size_t)ku < O.size() && O[ku].kind == PV::Int && O[ku].i == 0) { pick = (int)k; break; }
          }
        }
        if (pick < 0 && vals && !vals->empty()) pick = 0;
        if (vals && pick >= 0 && pick < (int)vals->size()) {
          int ci = uid_of(&(*vals)[(size_t)pick]);
          if (ci >= 0 && (size_t)ci < O.size()) {
            const PV& content = O[(size_t)ci];
            if (const PV* t = content.get("UITitle")) {
              std::string title = str(t);
              if (!title.empty()) {
                c.mem.write32(obj + 40, nsstring(c, title));
                if (getenv("ASTRAL_TRACE")) fprintf(stderr, "[nib] button %08x title '%s'\n", obj, title.c_str());
              }
            }
          }
        }
      }
    }
    if (const std::vector<PV>* subs = array_of(O[idx].get("UISubviews")))
      for (auto& e : *subs) { uint32_t sv = make((uint32_t)uid_of(&e)); if (sv) add_subview(c, obj, sv); }
    return obj;
  };

  // Outlet connections: source (File's Owner) -> destination, by ivar name.
  if (const std::vector<PV>* conns = array_of(top->get("UINibConnectionsKey"))) {
    for (auto& e : *conns) {
      if (e.kind != PV::UID || e.uid >= O.size()) continue;
      const PV& conn = O[e.uid];
      // A button action: a tap on the source runs the named method of the target.
      if (class_name(e.uid) == "UIRuntimeEventConnection") {
        uint32_t btn = make((uint32_t)uid_of(conn.get("UISource")));
        uint32_t tgt = make((uint32_t)uid_of(conn.get("UIDestination")));
        std::string sel = str(conn.get("UILabel"));
        if (getenv("ASTRAL_TRACE")) fprintf(stderr, "[nib] action %s on %08x -> %08x\n", sel.c_str(), btn, tgt);
        if (btn && tgt && !sel.empty()) c.control_targets[btn].push_back({tgt, sel});
        continue;
      }
      uint32_t src = make((uint32_t)uid_of(conn.get("UISource")));
      uint32_t dst = make((uint32_t)uid_of(conn.get("UIDestination")));
      std::string label = str(conn.get("UILabel"));
      if (!src || !dst || label.empty()) continue;
      if (label == "view") c.objc_obj_payload[src] = dst;
      std::string scls = c.objc_class_name_at(c.mem.read32(src));
      if (scls.empty()) {
        auto it = c.objc_obj_class.find(src);
        if (it != c.objc_obj_class.end()) scls = it->second;
      }
      uint32_t off = c.objc_ivar_offset(scls, label);
      if (getenv("ASTRAL_TRACE")) fprintf(stderr, "[nib] outlet %s.%s off=%u dst=%08x\n", scls.c_str(), label.c_str(), off, dst);
      if (off) c.mem.write32(src + off, dst);
    }
  }

  // After the outlets are set, UIKit sends -awakeFromNib to every nib object.
  for (size_t i = 0; i < inst.size(); i++) {
    uint32_t o = inst[i];
    if (!o) continue;
    std::string cls = c.objc_class_name_at(c.mem.read32(o));
    if (cls.empty()) { auto it = c.objc_obj_class.find(o); if (it != c.objc_obj_class.end()) cls = it->second; }
    if (cls.empty()) continue;
    auto cc = c.objc_classes.find(cls);
    if (cc != c.objc_classes.end() && cc->second.guest_methods.count("awakeFromNib"))
      c.objc_call(o, "awakeFromNib", {});
  }

  uint32_t view = 0;
  if (const std::vector<PV>* tl = array_of(top->get("UINibTopLevelObjectsKey"))) {
    for (auto& e : *tl) {
      uint32_t o = make((uint32_t)uid_of(&e));
      if (!o) continue;
      std::string cls = c.objc_class_name_at(c.mem.read32(o));
      if (cls.empty()) {
        auto it = c.objc_obj_class.find(o);
        if (it != c.objc_obj_class.end()) cls = it->second;
      }
      if (!view && (cls == "UIView" || cls == "UIWindow" || cls == "UIImageView" || cls == "UILabel")) view = o;
      if (out_window && !*out_window && cls == "UIWindow") *out_window = o;
    }
  }
  if (out_view) *out_view = view;
  if (!view) c.log += "\n[nib] no top-level view (objects=" + std::to_string(O.size()) + ")";
  return view != 0;
}

}  // namespace astral
