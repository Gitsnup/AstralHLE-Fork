// AstralHLE core: HLE for Foundation containers, notifications, touches and CoreGraphics.
#include "core.h"
#include "objc_internal.h"
#include "gles.h"
#include <algorithm>
#include <cctype>
#include <cstdio>
#include <dirent.h>
#include <sys/stat.h>
#include <unistd.h>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iterator>
#include <string>
#include <vector>

namespace astral {

// Sends a notification to the observers that asked for it. NAME empty means
// every observer: a player that reports "finished" without a name.
void Core::post_notification(const std::string& name, uint32_t object, bool to_all) {
  if (notif_observers.empty()) return;
  uint32_t note = object;
  if (!name.empty()) {
    // A named notification carries its name and the object that posted it.
    note = objc_new_object("NSNotification", 12);
    mem.write32(note + 4, nsstring(*this, name));
    if (object) mem.write32(note + 8, object);
  } else if (!note) {
    note = objc_new_object("NSNotification", 12);
  }
  std::vector<NotifObserver> list = notif_observers;   // a callback may add one
  for (auto& o : list) {
    if (!o.observer || o.sel.empty()) continue;
    if (!to_all && !o.name.empty() && o.name != name) continue;
    // An observer that named an object wants that object's notifications only.
    if (o.object && o.object != object) continue;
    objc_call(o.observer, o.sel, { note });
    if (exited) return;
  }
}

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


// XML text: the five named entities and a numeric one. A game stores its names
// and numbers in these, so they must come out as plain text.
static std::string xml_unescape(const std::string& s) {
  std::string o;
  o.reserve(s.size());
  for (size_t i = 0; i < s.size(); i++) {
    if (s[i] != '&') { o += s[i]; continue; }
    size_t e = s.find(';', i);
    if (e == std::string::npos || e - i > 10) { o += s[i]; continue; }
    std::string t = s.substr(i + 1, e - i - 1);
    if (t == "amp") o += '&';
    else if (t == "lt") o += '<';
    else if (t == "gt") o += '>';
    else if (t == "quot") o += '"';
    else if (t == "apos") o += '\'';
    else if (t.size() > 1 && t[0] == '#') {
      unsigned long v = (t[1] == 'x' || t[1] == 'X') ? strtoul(t.c_str() + 2, nullptr, 16) : strtoul(t.c_str() + 1, nullptr, 10);
      if (v < 0x80) o += (char)v;
      else if (v < 0x800) { o += (char)(0xC0 | (v >> 6)); o += (char)(0x80 | (v & 0x3F)); }
      else { o += (char)(0xE0 | (v >> 12)); o += (char)(0x80 | ((v >> 6) & 0x3F)); o += (char)(0x80 | (v & 0x3F)); }
    } else { o += s.substr(i, e - i + 1); }
    i = e;
  }
  return o;
}

// ---- libxml2: a small element tree behind the calls a game makes.
// The guest gets real (guest-side) xmlDoc and xmlNode pointers with the field
// layout of libxml2, so it can pass them back and read the common fields.
struct XmlEl {
  std::string name, text;
  std::vector<std::pair<std::string, std::string>> attrs;
  std::vector<int> kids;
};
struct XmlDom {
  std::vector<XmlEl> n;
  int root = -1;
};
struct XmlStore {
  std::map<uint32_t, XmlDom> docs;                    // document handle -> tree
  std::map<uint32_t, std::pair<uint32_t, int>> node;   // node handle -> (document, index)
};
static XmlStore g_xml;

static std::string xml_escape(const std::string& s) {
  std::string o;
  o.reserve(s.size());
  for (char ch : s) {
    switch (ch) {
      case '&': o += "&amp;"; break;
      case '<': o += "&lt;"; break;
      case '>': o += "&gt;"; break;
      case '"': o += "&quot;"; break;
      default: o += ch;
    }
  }
  return o;
}

// Reads one element, its attributes and its text, then its children.
struct XmlParser {
  const std::string& s;
  size_t i = 0;
  XmlDom d;
  explicit XmlParser(const std::string& text) : s(text) {}

  void ws() { while (i < s.size() && isspace((unsigned char)s[i])) i++; }
  void skip_misc() {
    for (;;) {
      ws();
      if (s.compare(i, 4, "<!--") == 0) { size_t e = s.find("-->", i); i = e == std::string::npos ? s.size() : e + 3; }
      else if (s.compare(i, 2, "<?") == 0) { size_t e = s.find("?>", i); i = e == std::string::npos ? s.size() : e + 2; }
      else if (s.compare(i, 9, "<![CDATA[") == 0) { size_t e = s.find("]]>", i); i = e == std::string::npos ? s.size() : e + 3; }
      else if (s.compare(i, 2, "<!") == 0) { size_t e = s.find('>', i); i = e == std::string::npos ? s.size() : e + 1; }
      else return;
    }
  }
  std::string text_run() {
    std::string t;
    while (i < s.size() && s[i] != '<') t += s[i++];
    return t;
  }
  // One start tag: the name, the attributes and whether it closes itself.
  bool start_tag(XmlEl& el, bool& selfclose) {
    ws();
    if (i >= s.size() || s[i] != '<') return false;
    i++;
    size_t ns = i;
    while (i < s.size() && !isspace((unsigned char)s[i]) && s[i] != '>' && s[i] != '/') i++;
    el.name = xml_unescape(s.substr(ns, i - ns));
    if (el.name.empty() || el.name[0] == '/' || el.name[0] == '!' || el.name[0] == '?') return false;
    for (;;) {
      ws();
      if (i >= s.size()) return false;
      if (s[i] == '>') { i++; break; }
      if (s[i] == '/') { selfclose = true; i++; if (i < s.size() && s[i] == '>') i++; break; }
      size_t as = i;
      while (i < s.size() && s[i] != '=' && !isspace((unsigned char)s[i]) && s[i] != '>' && s[i] != '/') i++;
      std::string an = s.substr(as, i - as);
      ws();
      std::string av;
      if (i < s.size() && s[i] == '=') {
        i++;
        ws();
        if (i < s.size() && (s[i] == '"' || s[i] == '\'')) {
          char q = s[i++];
          size_t vs = i;
          while (i < s.size() && s[i] != q) i++;
          av = s.substr(vs, i - vs);
          if (i < s.size()) i++;
        } else {
          size_t vs = i;
          while (i < s.size() && !isspace((unsigned char)s[i]) && s[i] != '>') i++;
          av = s.substr(vs, i - vs);
        }
      }
      if (!an.empty()) el.attrs.push_back({ xml_unescape(an), xml_unescape(av) });
    }
    return true;
  }
  // One element, with its children. The index of the new element is returned.
  int element() {
    XmlEl el;
    bool selfclose = false;
    if (!start_tag(el, selfclose)) return -1;
    int self = (int)d.n.size();
    d.n.push_back(el);
    if (selfclose) return self;
    std::string t;
    for (;;) {
      t += text_run();
      ws();
      if (i >= s.size()) break;
      if (s[i] != '<') continue;
      if (i + 1 < s.size() && s[i + 1] == '/') { size_t e = s.find('>', i); i = e == std::string::npos ? s.size() : e + 1; break; }
      if (s.compare(i, 9, "<![CDATA[") == 0) {
        size_t e = s.find("]]>", i);
        t += s.substr(i + 9, (e == std::string::npos ? s.size() : e) - i - 9);
        i = e == std::string::npos ? s.size() : e + 3;
        continue;
      }
      if (s.compare(i, 4, "<!--") == 0 || s.compare(i, 2, "<?") == 0 || s.compare(i, 2, "<!") == 0) { skip_misc(); continue; }
      int ch = element();
      if (ch < 0) break;
      d.n[self].kids.push_back(ch);
    }
    std::string tt = xml_unescape(t);
    size_t b = tt.find_first_not_of(" \t\r\n");
    if (b == std::string::npos) tt.clear();
    else { size_t e2 = tt.find_last_not_of(" \t\r\n"); tt = tt.substr(b, e2 - b + 1); }
    d.n[self].text = tt;
    return self;
  }
  bool parse() {
    skip_misc();
    while (i < s.size() && s[i] != '<') i++;
    if (i >= s.size()) return false;
    int r = element();
    d.root = r;
    return r >= 0;
  }
};

// One xmlNode in guest memory. The first ten fields follow libxml2, so a
// program that reads type, name, children, parent or content sees real values.
static uint32_t xml_node_new(Core& c, uint32_t doc, int idx) {
  uint32_t a = c.guest_alloc(0x60);
  for (uint32_t k = 0; k < 0x60; k += 4) c.mem.write32(a + k, 0);
  c.mem.write32(a + 4, 1);                       // XML_ELEMENT_NODE
  c.mem.write32(a + 32, doc);
  g_xml.node[a] = { doc, idx };
  return a;
}
static uint32_t xml_build(Core& c, const XmlDom& d, int idx, uint32_t doc, uint32_t parent) {
  const XmlEl& e = d.n[(size_t)idx];
  uint32_t a = xml_node_new(c, doc, idx);
  c.mem.write32(a + 8, c.alloc_cstr(e.name));
  c.mem.write32(a + 20, parent);
  if (!e.text.empty()) c.mem.write32(a + 40, c.alloc_cstr(e.text));
  uint32_t first = 0, last = 0;
  for (int k : e.kids) {
    uint32_t ch = xml_build(c, d, k, doc, a);
    if (!first) first = ch;
    if (last) c.mem.write32(last + 24, ch);       // next sibling
    if (ch) c.mem.write32(ch + 28, last);         // prev sibling
    last = ch;
  }
  c.mem.write32(a + 12, first);
  c.mem.write32(a + 16, last);
  return a;
}
static uint32_t xml_doc_new(Core& c, const XmlDom& d) {
  uint32_t doc = c.guest_alloc(0x60);
  for (uint32_t k = 0; k < 0x60; k += 4) c.mem.write32(doc + k, 0);
  c.mem.write32(doc + 4, 9);                     // XML_DOCUMENT_NODE
  c.mem.write32(doc + 8, c.alloc_cstr("#document"));
  c.mem.write32(doc + 32, doc);
  uint32_t root = d.root >= 0 ? xml_build(c, d, d.root, doc, doc) : 0;
  c.mem.write32(doc + 12, root);
  c.mem.write32(doc + 16, root);
  g_xml.docs[doc] = d;
  return doc;
}
// Writes one element back, so a saved file has the same content it read.
static void xml_write(std::string& o, const XmlDom& d, int idx, int depth) {
  const XmlEl& e = d.n[(size_t)idx];
  o.append((size_t)depth * 2, ' ');
  o += "<" + xml_escape(e.name);
  for (auto& kv : e.attrs) o += " " + xml_escape(kv.first) + "=\"" + xml_escape(kv.second) + "\"";
  if (e.kids.empty() && e.text.empty()) { o += "/>"; return; }
  o += ">";
  if (!e.text.empty()) o += xml_escape(e.text);
  if (!e.kids.empty()) {
    o += "\n";
    for (int k : e.kids) { xml_write(o, d, k, depth + 1); o += "\n"; }
    o.append((size_t)depth * 2, ' ');
  }
  o += "</" + xml_escape(e.name) + ">";
}

// Reads an XML file from the bundle, or from an absolute host path.
static bool xml_load_file(Core& c, const std::string& path, XmlDom& out) {
  if (path.empty()) return false;
  std::vector<uint8_t> b;
  if (!read_bundle_file(c, path, b)) {
    std::ifstream in(path, std::ios::binary);
    if (!in) return false;
    b.assign(std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>());
  }
  if (b.empty()) return false;
  std::string text((const char*)b.data(), b.size());
  XmlParser p(text);
  if (!p.parse()) return false;
  out = std::move(p.d);
  return true;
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
  F["NSMutableDictionary|dictionaryWithObjectsAndKeys:"] = F["NSDictionary|dictionaryWithObjectsAndKeys:"];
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
  F["NSArray|containsObject:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0], want = c.oarg(0), n = c.mem.read32(self + 4), d = c.mem.read32(self + 8);
    for (uint32_t i = 0; i < n && d; i++) if (c.mem.read32(d + i * 4) == want) { c.ret(1); return; }
    c.ret(0);
  };
  F["NSArray|lastObject"] = [](Core& c) { uint32_t n = c.mem.read32(c.cpu.r[0] + 4); c.ret(n ? c.mem.read32(c.mem.read32(c.cpu.r[0] + 8) + (n - 1) * 4) : 0); };
  F["NSArray|firstObject"] = F["NSArray|lastObject"];
  F["NSMutableArray|addObject:"] = [](Core& c) { nsarray_append(c, c.cpu.r[0], c.oarg(0)); c.ret(0); };
  F["NSArray|addObject:"] = F["NSMutableArray|addObject:"];
  F["NSMutableArray|arrayWithCapacity:"] = [](Core& c) { c.ret(nsarray(c, {})); };
  F["NSMutableArray|arrayWithArray:"] = [](Core& c) {
    uint32_t a = c.oarg(0), n = a ? c.mem.read32(a + 4) : 0, d = a ? c.mem.read32(a + 8) : 0;
    std::vector<uint32_t> v;
    for (uint32_t i = 0; i < n && d; i++) v.push_back(c.mem.read32(d + i * 4));
    c.ret(nsarray(c, v));
  };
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
  // ---- sets. Games only use them as containers, so the array layout holds
  // them and the set selectors work on that.
  F["NSSet|set"] = F["NSMutableSet|set"] = [](Core& c) { c.ret(nsarray(c, {})); };
  F["NSSet|setWithArray:"] = F["NSMutableSet|setWithArray:"] = [](Core& c) {
    uint32_t a = c.oarg(0), n = a ? c.mem.read32(a + 4) : 0, d = a ? c.mem.read32(a + 8) : 0;
    std::vector<uint32_t> v;
    for (uint32_t i = 0; i < n && d; i++) v.push_back(c.mem.read32(d + i * 4));
    c.ret(nsarray(c, v));
  };
  F["NSSet|setWithObjects:"] = F["NSArray|arrayWithObjects:"];
  F["NSSet|addObject:"] = F["NSMutableArray|addObject:"];
  F["NSSet|count"] = F["NSArray|count"];
  F["NSMutableArray|count"] = F["NSArray|count"];
  F["NSMutableDictionary|objectForKey:"] = F["NSDictionary|objectForKey:"];
  F["NSMutableDictionary|count"] = F["NSDictionary|count"];
  F["NSArray|array"] = F["NSMutableArray|array"];
  F["NSDictionary|dictionaryWithObjects:forKeys:"] = [](Core& c) {
    // Two nil-terminated lists: values first, then their keys.
    uint32_t vals[64], keys[64];
    int nv = 0, nk = 0;
    for (int i = 0; i < 64; i++) { uint32_t v = c.oarg(i); if (!v) break; vals[nv++] = v; }
    for (int i = 0; i < 64; i++) { uint32_t k = c.oarg(nv + i); if (!k) break; keys[nk++] = k; }
    uint32_t o = c.objc_new_object("NSDictionary", 8);
    auto& d = c.objc_dicts[o];
    d.clear();
    for (int i = 0; i < nv && i < nk; i++) d.push_back({ keys[i], vals[i] });
    c.ret(o);
  };
  F["NSSet|allObjects"] = F["NSSet|array"] = [](Core& c) { c.ret(c.cpu.r[0]); };
  F["NSSet|anyObject"] = F["NSArray|lastObject"];
  F["NSSet|removeObject:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0], n = c.mem.read32(self + 4), d = c.mem.read32(self + 8), want = c.oarg(0);
    uint32_t k = 0;
    for (uint32_t i = 0; i < n; i++) {
      uint32_t v = c.mem.read32(d + i * 4);
      if (v != want) c.mem.write32(d + k++ * 4, v);
    }
    c.mem.write32(self + 4, k);
    c.ret(0);
  };
  F["NSSet|removeAllObjects"] = F["NSMutableArray|removeAllObjects"];
  F["NSSet|member:"] = F["NSSet|containsObject:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0], n = c.mem.read32(self + 4), d = c.mem.read32(self + 8), want = c.oarg(0);
    for (uint32_t i = 0; i < n; i++) if (c.mem.read32(d + i * 4) == want) { c.ret(want); return; }
    c.ret(0);
  };
  // StoreKit: no purchases are possible here, so the queue is an empty stand-in.
  F["SKPaymentQueue|defaultQueue"] = [](Core& c) { c.ret(c.objc_new_object("SKPaymentQueue", 8)); };
  F["SKPaymentQueue|addTransactionObserver:"] = [](Core& c) { c.ret(0); };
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
  F["NSURLCache|setMemoryCapacity:"] = [](Core& c) { c.ret(0); };
  F["NSURLCache|setDiskCapacity:"] = [](Core& c) { c.ret(0); };
  F["NSURLCache|cookiesForURL:"] = [](Core& c) { c.ret(0); };
  // No keyed archive is read here, so the game starts with its defaults.
  F["NSKeyedUnarchiver|unarchiveObjectWithFile:"] = [](Core& c) { c.ret(0); };
  F["NSMutableArray|removeAllObjects"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 4, 0); c.ret(0); };
  F["NSArray|removeAllObjects"] = F["NSMutableArray|removeAllObjects"];
  // A path is split into parts and the file name is dropped from the end.
  F["NSMutableArray|removeLastObject"] = [](Core& c) {
    uint32_t self = c.cpu.r[0], n = c.mem.read32(self + 4);
    if (n) c.mem.write32(self + 4, n - 1);
    c.ret(0);
  };
  F["NSArray|removeLastObject"] = F["NSMutableArray|removeLastObject"];

  // ---- NSNotificationCenter / NSFileManager / UIDevice / UIAccelerometer
  F["NSNotificationCenter|defaultCenter"] = [](Core& c) {
    if (!c.ns_notif_center) c.ns_notif_center = c.objc_new_object("NSNotificationCenter", 8);
    c.ret(c.ns_notif_center);
  };
  F["NSNotificationCenter|addObserver:selector:name:object:"] = [](Core& c) {
    Core::NotifObserver o;
    o.observer = c.oarg(0);
    o.sel = c.mem.cstring(c.oarg(1), 200);   // a SEL is its name in guest memory
    o.name = nsstring_read(c, c.oarg(2));
    o.object = c.oarg(3);
    if (o.observer && !o.sel.empty()) c.notif_observers.push_back(o);
    if (getenv("ASTRAL_NOTIFDBG"))
      fprintf(stderr, "NOTIF add obs=%08x sel=%s name='%s' obj=%08x\n", o.observer, o.sel.c_str(), o.name.c_str(), o.object);
    c.ret(0);
  };
  F["NSNotification|name"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["NSNotification|object"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 8)); };
  F["NSNotification|userInfo"] = [](Core& c) { c.ret(0); };
  // Removal must really drop the entry. A class that re-registers itself, as
  // MovieMgr does for each movie, otherwise gets one callback per registration
  // and sets itself up twice.
  F["NSNotificationCenter|removeObserver:"] = [](Core& c) {
    uint32_t observer = c.oarg(0);
    auto& v = c.notif_observers;
    v.erase(std::remove_if(v.begin(), v.end(), [&](const Core::NotifObserver& o) { return o.observer == observer; }), v.end());
    c.ret(0);
  };
  F["NSNotificationCenter|removeObserver:name:object:"] = [](Core& c) {
    uint32_t observer = c.oarg(0), name_obj = c.oarg(1), object = c.oarg(2);
    std::string name = name_obj ? nsstring_read(c, name_obj) : std::string();
    auto& v = c.notif_observers;
    v.erase(std::remove_if(v.begin(), v.end(), [&](const Core::NotifObserver& o) {
      if (o.observer != observer) return false;
      if (!name.empty() && o.name != name) return false;
      if (object && o.object != object) return false;
      return true;
    }), v.end());
    c.ret(0);
  };
  F["NSNotificationCenter|postNotification:"] = [](Core& c) { c.ret(0); };
  F["NSNotificationCenter|postNotificationName:object:"] = [](Core& c) {
    c.post_notification(nsstring_read(c, c.oarg(0)), c.oarg(1), false);
    c.ret(0);
  };
  F["NSNotificationCenter|postNotification:"] = [](Core& c) {
    c.post_notification(std::string(), c.arg(0), true);
    c.ret(0);
  };
  // ---- NSURL: a path the game passes to a movie player or a file loader
  F["NSURL|fileURLWithPath:"] = [](Core& c) {
    std::string path = nsstring_read(c, c.oarg(0));
    uint32_t u = c.objc_new_object("NSURL", 12);
    c.mem.write32(u + 4, nsstring(c, path));
    c.url_paths[u] = path;   // the path as text, for the code that opens the file
    c.ret(u);
  };
  F["NSURL|fileURLWithPath:isDirectory:"] = F["NSURL|fileURLWithPath:"];
  F["NSURL|URLWithString:"] = F["NSURL|fileURLWithPath:"];
  F["NSURL|path"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["NSURL|absoluteString"] = F["NSURL|path"];
  F["NSURL|relativePath"] = F["NSURL|path"];
  // ---- MPMoviePlayerController: no video decoder here, so play answers at
  // once with the notification the game waits for. The intro movie then ends
  // and the game goes on to its menu.
  F["MPMoviePlayerController|alloc"] = [](Core& c) { c.ret(c.objc_new_object("MPMoviePlayerController", 16)); };
  for (const char* n : {"MPMoviePlayerController|init", "MPMoviePlayerController|initWithContentURL:",
                        "MPMoviePlayerController|initWithContentURL:error:"})
    F[n] = [](Core& c) { c.ret(c.arg(0)); };
  for (const char* n : {"MPMoviePlayerController|setContentURL:", "MPMoviePlayerController|setMovieControlMode:",
                        "MPMoviePlayerController|setScalingMode:", "MPMoviePlayerController|setShouldAutoplay:",
                        "MPMoviePlayerController|setFullscreen:", "MPMoviePlayerController|setFullscreen:animated:",
                        "MPMoviePlayerController|prepareToPlay", "MPMoviePlayerController|stop",
                        "MPMoviePlayerController|pause", "MPMoviePlayerController|setControlStyle:",
                        "MPMoviePlayerController|setUseApplicationAudioSession:", "MPMoviePlayerController|setCurrentPlaybackTime:"})
    F[n] = [](Core& c) { c.ret(0); };
  F["MPMoviePlayerController|view"] = [](Core& c) { c.ret(c.objc_new_object("UIView", 32)); };
  // A real player sends the preload notice when the file is ready. MovieMgr
  // waits for it before it calls play, so send it a few frames after the load.
  F["MPMoviePlayerController|initWithContentURL:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    c.mem.write32(self + 4, c.oarg(0));   // -contentURL answers with this later
    c.pending_notifs.push_back({(int)c.frames_run + 2, "MPMoviePlayerContentPreloadDidFinishNotification", false, self});
    c.pending_notifs.push_back({(int)c.frames_run + 2, "MPMoviePlayerLoadStateDidChangeNotification", false, self});
    c.ret(self);
  };
  F["MPMoviePlayerController|contentURL"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
  F["MPMoviePlayerController|play"] = [](Core& c) {
    // Report the finish a few frames later, the way the player would.
    c.pending_notifs.push_back({(int)c.frames_run + 8, "MPMoviePlayerPlaybackDidFinishNotification", false, c.cpu.r[0]});
    c.ret(0);
  };
  F["NSFileManager|defaultManager"] = [](Core& c) {
    if (!c.ns_file_mgr) c.ns_file_mgr = c.objc_new_object("NSFileManager", 8);
    c.ret(c.ns_file_mgr);
  };
  F["NSFileManager|fileExistsAtPath:"] = [](Core& c) {
    std::string p = nsstring_read(c, c.oarg(0));
    std::string hp = host_path(c, p);
    // A directory exists too, and opening one in a C++ stream throws.
    struct stat st;
    c.ret((uint32_t)(stat((hp.empty() ? p : hp).c_str(), &st) == 0));
  };
  F["NSFileManager|fileExistsAtPath:isDirectory:"] = [](Core& c) {
    std::string p = nsstring_read(c, c.oarg(0));
    std::string hp = host_path(c, p);
    struct stat st;
    bool ok = stat((hp.empty() ? p : hp).c_str(), &st) == 0;
    if (uint32_t out = c.oarg(1)) c.mem.write32(out, (uint32_t)(ok && S_ISDIR(st.st_mode)));
    if (getenv("ASTRAL_SELDBG")) fprintf(stderr, "fileExists '%s' host='%s' -> %d\n", p.c_str(), hp.c_str(), (int)ok);
    c.ret(ok ? 1 : 0);
  };
  F["NSFileManager|removeFileAtPath:handler:"] = [](Core& c) { c.ret(1); };
  F["NSFileManager|removeItemAtPath:error:"] = [](Core& c) {
    std::string p = nsstring_read(c, c.oarg(0));
    std::string hp = host_path(c, p);
    c.ret(remove((hp.empty() ? p : hp).c_str()) == 0 ? 1 : 0);
  };
  // A theme is a zip in the bundle: the SDK makes a local copy of its files
  // before it reads them, so directory work must go to the host.
  F["NSFileManager|createDirectoryAtPath:withIntermediateDirectories:attributes:error:"] = [](Core& c) {
    std::string p = nsstring_read(c, c.oarg(0));
    std::string hp = host_path(c, p);
    std::string cur;
    for (size_t i = 0; i <= hp.size(); i++) {
      if (i == hp.size() || hp[i] == '/') {
        cur = hp.substr(0, i);
        if (!cur.empty()) mkdir(cur.c_str(), 0755);
      }
    }
    c.ret(1);
  };
  F["NSFileManager|contentsOfDirectoryAtPath:error:"] = [](Core& c) {
    std::string p = nsstring_read(c, c.oarg(0));
    std::string hp = host_path(c, p);
    std::vector<uint32_t> names;
    if (DIR* d = opendir((hp.empty() ? p : hp).c_str())) {
      while (dirent* e = readdir(d)) {
        std::string n = e->d_name;
        if (n == "." || n == "..") continue;
        names.push_back(nsstring(c, n));
      }
      closedir(d);
    }
    c.ret(nsarray(c, names));
  };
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
  F["UITouch|view"] = [](Core& c) { c.ret(c.touch_view ? c.touch_view : c.ui_delegate); };
  // UIKit measures the timestamp in seconds since boot. The emulated clock has
  // the same meaning, so a game that times a press per touch sees it move.
  F["UITouch|timestamp"] = [](Core& c) { c.ret(c.float_to_bits((float)c.emu_time)); };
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
  // A game keys its settings and save files on this string. One fixed value
  // keeps a save readable on the next run.
  F["UIDevice|uniqueIdentifier"] = [](Core& c) { c.ret(nsstring(c, "ASTRALHLE-0000-0000-0000-000000000001")); };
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
  F["UIImage|CGImage"] = [](Core& c) {
    // A CGImage hands out BGRA bytes (premultiplied first, little-endian), and
    // the engine reads them that way when it builds a texture: the image here
    // is RGBA, so give the CGImage a swapped copy. Without it Cut the Rope 1.6
    // drew its orange menu cardboard blue.
    uint32_t img = c.cpu.r[0];
    uint32_t w = c.mem.read32(img + 4), h = c.mem.read32(img + 8), src = c.mem.read32(img + 12);
    if (!w || !h || !src || w > 4096 || h > 4096) { c.ret(img); return; }
    // Only the non-power-of-two copy path of the engine's texture builder reads
    // the bytes as BGRA, and it is the path a JPEG background takes. A texture
    // whose sides are powers of two goes to GL as it is and keeps the RGBA
    // order, and so does a PNG. image_from_file marks the JPEGs at +16.
    if (c.mem.read32(img + 16) != 0x4A504547u) { c.ret(img); return; }
    if (!(w & (w - 1)) && !(h & (h - 1))) { c.ret(img); return; }
    uint32_t cg = c.objc_new_object("CGImage", 16);
    uint32_t buf = c.guest_alloc(w * h * 4);
    for (uint32_t i = 0; i < w * h; i++) {
      uint32_t v = c.mem.read32(src + i * 4);
      c.mem.write32(buf + i * 4, (v & 0xFF00FF00u) | ((v & 0xFF) << 16) | ((v >> 16) & 0xFF));
    }
    c.mem.write32(cg + 4, w); c.mem.write32(cg + 8, h); c.mem.write32(cg + 12, buf);
    c.ret(cg);
  };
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
    c.url_paths[obj] = path;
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
    if (!c.ns_defaults_obj) c.ns_defaults_obj = c.objc_new_object("NSUserDefaults", 8);
    c.ret(c.ns_defaults_obj);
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
    if (!c.ns_defaults_obj) c.ns_defaults_obj = c.objc_new_object("NSUserDefaults", 8);
    c.ret(c.ns_defaults_obj);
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

  // ---- NSXMLParser. A game's resource loader reads its XML files here. The
  // parser keeps the bytes at +4, their length at +8 and the delegate at +12.
  // -parse reads the document and calls the delegate the same way iOS does.
  F["NSXMLParser|initWithData:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0], data = c.oarg(0);
    if (getenv("ASTRAL_XMLDBG"))
      fprintf(stderr, "XML initWithData: parser=0x%08x data=0x%08x dw=%08x %08x %08x\n", self, data,
              data ? c.mem.read32(data) : 0, data ? c.mem.read32(data + 4) : 0, data ? c.mem.read32(data + 8) : 0);
    c.mem.write32(self + 4, data ? c.mem.read32(data + 8) : 0);
    c.mem.write32(self + 8, data ? c.mem.read32(data + 4) : 0);
    c.mem.write32(self + 12, 0);
    c.ret(self);
  };
  F["NSXMLParser|initWithContentsOfURL:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    c.mem.write32(self + 4, 0); c.mem.write32(self + 8, 0); c.mem.write32(self + 12, 0);
    c.ret(self);
  };
  F["NSXMLParser|initWithStream:"] = F["NSXMLParser|initWithContentsOfURL:"];
  F["NSXMLParser|setDelegate:"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 12, c.oarg(0)); c.ret(0); };
  F["NSXMLParser|setShouldProcessNamespaces:"] = [](Core& c) { c.ret(0); };
  F["NSXMLParser|setShouldReportNamespacePrefixes:"] = [](Core& c) { c.ret(0); };
  F["NSXMLParser|setShouldResolveExternalEntities:"] = [](Core& c) { c.ret(0); };
  F["NSXMLParser|parse"] = [](Core& c) {
    const uint32_t self = c.cpu.r[0];
    const uint32_t buf = c.mem.read32(self + 4), len = c.mem.read32(self + 8), del = c.mem.read32(self + 12);
    std::string doc;
    if (buf && len) {
      std::vector<uint8_t> b(len);
      c.mem.read_bytes(buf, b.data(), len);
      doc.assign((const char*)b.data(), len);
    }
    auto class_of = [&](uint32_t o) {
      std::string s = c.objc_class_name_at(c.mem.read32(o));
      if (s.empty()) { auto it = c.objc_obj_class.find(o); if (it != c.objc_obj_class.end()) s = it->second; }
      return s;
    };
    const std::string dcls = del ? class_of(del) : std::string();
    auto answers = [&](const char* sel) { return !dcls.empty() && c.objc_responds_to(dcls, sel); };
    // iOS has an old and a new set of delegate methods: use the one the game has.
    const bool start4 = answers("parser:didStartElement:namespaceURI:qualifiedName:attributes:");
    const bool start2 = !start4 && answers("parser:didStartElement:attributes:");
    const bool end3 = answers("parser:didEndElement:namespaceURI:qualifiedName:");
    const bool end1 = !end3 && answers("parser:didEndElement:");
    const bool chars = answers("parser:foundCharacters:");
    // A delegate gets one call before the first element and one after the last:
    // a document object often starts and closes its node tree there.
    const bool doc_start = answers("parserDidStartDocument:");
    const bool doc_end = answers("parserDidEndDocument:");
    // ASTRAL_XMLDBG=1 shows what a game's parser expects and what it gets.
    static const bool xmldbg = getenv("ASTRAL_XMLDBG") != nullptr;
    if (xmldbg)
      fprintf(stderr, "XML delegate=%s start4=%d start2=%d end3=%d end1=%d chars=%d doc=%zu bytes\n",
              dcls.c_str(), (int)start4, (int)start2, (int)end3, (int)end1, (int)chars, doc.size());
    auto text_node = [&](std::string& t) {
      if (t.empty()) return;
      std::string s = xml_unescape(t);
      t.clear();
      // The parser itself is the first argument of every delegate method.
      if (chars && s.find_first_not_of(" \t\r\n") != std::string::npos)
        c.objc_call(del, "parser:foundCharacters:", { self, nsstring(c, s) });
    };
    if (doc_start) c.objc_call(del, "parserDidStartDocument:", { self });
    size_t i = 0, n = doc.size();
    std::string text;
    while (i < n) {
      if (doc[i] != '<') { text += doc[i++]; continue; }
      if (doc.compare(i, 4, "<!--") == 0) { size_t e = doc.find("-->", i); i = (e == std::string::npos) ? n : e + 3; continue; }
      if (doc.compare(i, 9, "<![CDATA[") == 0) {
        size_t e = doc.find("]]>", i);
        if (e == std::string::npos) e = n;
        text += doc.substr(i + 9, e - i - 9);
        i = (e == n) ? n : e + 3;
        continue;
      }
      if (doc.compare(i, 2, "<?") == 0 || doc.compare(i, 2, "<!") == 0) { size_t e = doc.find('>', i); i = (e == std::string::npos) ? n : e + 1; continue; }
      text_node(text);
      const bool closing = i + 1 < n && doc[i + 1] == '/';
      size_t e = i + 1;
      bool quote = false;
      for (; e < n; e++) {
        char ch = doc[e];
        if (ch == '"' || ch == '\'') quote = !quote;
        else if (ch == '>' && !quote) break;
      }
      std::string tag = doc.substr(i + 1, (e < n ? e : n) - i - 1);
      if (closing && !tag.empty() && tag[0] == '/') tag.erase(0, 1);
      bool selfclose = !tag.empty() && tag.back() == '/';
      if (selfclose) tag.pop_back();
      size_t k = 0;
      while (k < tag.size() && !isspace((unsigned char)tag[k])) k++;
      const std::string name = xml_unescape(tag.substr(0, k));
      std::vector<std::pair<std::string, std::string>> attrs;
      if (!closing) {
        size_t a = k;
        while (a < tag.size()) {
          while (a < tag.size() && isspace((unsigned char)tag[a])) a++;
          size_t ns = a;
          while (a < tag.size() && tag[a] != '=' && !isspace((unsigned char)tag[a])) a++;
          std::string an = tag.substr(ns, a - ns);
          while (a < tag.size() && (isspace((unsigned char)tag[a]) || tag[a] == '=')) a++;
          if (an.empty()) break;
          std::string av;
          if (a < tag.size() && (tag[a] == '"' || tag[a] == '\'')) {
            char q = tag[a++];
            size_t vs = a;
            while (a < tag.size() && tag[a] != q) a++;
            av = tag.substr(vs, a - vs);
            if (a < tag.size()) a++;
          }
          attrs.push_back({ an, xml_unescape(av) });
        }
      }
      if (xmldbg && !name.empty()) fprintf(stderr, "XML %s%s <%s>\n", closing ? "/" : "", selfclose ? "/" : "", name.c_str());
      if (!closing && !name.empty()) {
        uint32_t dict = c.objc_new_object("NSDictionary", 8);
        auto& d = c.objc_dicts[dict];
        d.clear();
        for (auto& kv : attrs) d.push_back({ nsstring(c, kv.first), nsstring(c, kv.second) });
        uint32_t nm = nsstring(c, name);
        if (xmldbg)
          fprintf(stderr, "XML name obj=0x%08x isa=0x%08x cstr=0x%08x dict=0x%08x disa=0x%08x nscls=0x%08x\n", nm, c.mem.read32(nm),
                  c.mem.read32(nm + 4), dict, c.mem.read32(dict), c.objc_class_addr("NSString"));
        if (start4) c.objc_call(del, "parser:didStartElement:namespaceURI:qualifiedName:attributes:", { self, nm, 0u, 0u, dict });
        else if (start2) c.objc_call(del, "parser:didStartElement:attributes:", { self, nm, dict });
      }
      if ((selfclose || closing) && !name.empty()) {
        if (end3) c.objc_call(del, "parser:didEndElement:namespaceURI:qualifiedName:", { self, nsstring(c, name), 0u, 0u });
        else if (end1) c.objc_call(del, "parser:didEndElement:", { self, nsstring(c, name) });
      }
      if (c.exited) break;
      i = (e < n) ? e + 1 : n;
    }
    if (!c.exited) text_node(text);
    if (!c.exited && doc_end) c.objc_call(del, "parserDidEndDocument:", { self });
    c.ret(1);
  };

  // ---- libxml2. JellyCar reads and writes its scenes, fonts and settings here.
  F["_xmlReadFile"] = [](Core& c) {
    std::string path = c.mem.cstring(c.arg(0), 512);
    // Some programs hand over an NSString instead of a C string.
    if (path.empty() && c.arg(0) && c.objc_class_name_at(c.mem.read32(c.arg(0))) == "NSString")
      path = nsstring_read(c, c.arg(0));
    if (getenv("ASTRAL_XMLDBG"))
      fprintf(stderr, "XML readFile arg=0x%08x caller=%s path='%s'\n", c.arg(0),
              c.symbol_near(c.cpu.r[14]).c_str(), path.c_str());
    XmlDom d;
    uint32_t doc = 0;
    if (xml_load_file(c, path, d)) doc = xml_doc_new(c, d);
    if (getenv("ASTRAL_XMLDBG"))
      fprintf(stderr, "XML readFile '%s' -> doc=0x%08x elements=%zu root=%s\n", path.c_str(), doc, d.n.size(),
              d.root >= 0 ? d.n[(size_t)d.root].name.c_str() : "-");
    c.ret(doc);
  };
  F["_xmlReadMemory"] = [](Core& c) {
    uint32_t buf = c.arg(0), len = c.arg(1);
    XmlDom d;
    std::string text;
    if (buf && len) {
      std::vector<uint8_t> b(len);
      c.mem.read_bytes(buf, b.data(), len);
      text.assign((const char*)b.data(), len);
    }
    XmlParser p(text);
    uint32_t doc = 0;
    if (p.parse() && (d = std::move(p.d), true)) doc = xml_doc_new(c, d);
    if (getenv("ASTRAL_XMLDBG")) fprintf(stderr, "XML readMemory %u bytes -> doc=0x%08x\n", len, doc);
    c.ret(doc);
  };
  F["_xmlDocGetRootElement"] = [](Core& c) { c.ret(c.arg(0) ? c.mem.read32(c.arg(0) + 12) : 0); };
  F["_xmlGetProp"] = [](Core& c) {
    uint32_t n = c.arg(0);
    std::string name = c.mem.cstring(c.arg(1), 128);
    auto it = g_xml.node.find(n);
    if (it == g_xml.node.end()) { c.ret(0); return; }
    auto di = g_xml.docs.find(it->second.first);
    if (di == g_xml.docs.end()) { c.ret(0); return; }
    const XmlEl& e = di->second.n[(size_t)it->second.second];
    for (auto& kv : e.attrs)
      if (kv.first == name) {
        if (getenv("ASTRAL_XMLDBG")) fprintf(stderr, "XML getProp <%s %s='%s'>\n", e.name.c_str(), name.c_str(), kv.second.c_str());
        c.ret(c.alloc_cstr(kv.second));
        return;
      }
    c.ret(0);
  };
  F["_xmlSetProp"] = [](Core& c) {
    uint32_t n = c.arg(0);
    std::string name = c.mem.cstring(c.arg(1), 128);
    std::string val = c.arg(2) ? c.mem.cstring(c.arg(2), 4096) : std::string();
    auto it = g_xml.node.find(n);
    if (it == g_xml.node.end()) { c.ret(0); return; }
    auto di = g_xml.docs.find(it->second.first);
    if (di == g_xml.docs.end()) { c.ret(0); return; }
    XmlEl& e = di->second.n[(size_t)it->second.second];
    bool found = false;
    for (auto& kv : e.attrs)
      if (kv.first == name) { kv.second = val; found = true; break; }
    if (!found && !val.empty()) e.attrs.push_back({ name, val });
    if (getenv("ASTRAL_XMLDBG")) fprintf(stderr, "XML setProp <%s %s='%s'>\n", e.name.c_str(), name.c_str(), val.c_str());
    c.ret(1);
  };
  F["_xmlSaveFile"] = [](Core& c) {
    std::string path = c.mem.cstring(c.arg(0), 512);
    uint32_t doc = c.arg(1);
    auto di = g_xml.docs.find(doc);
    if (di == g_xml.docs.end() || di->second.root < 0) { c.ret(-1); return; }
    std::string o = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n";
    xml_write(o, di->second, di->second.root, 0);
    o += "\n";
    std::string hp = host_path(c, path, true);
    if (hp.empty()) hp = path;
    FILE* f = fopen(hp.c_str(), "wb");
    if (!f) { c.ret(-1); return; }
    fwrite(o.data(), 1, o.size(), f);
    fclose(f);
    if (getenv("ASTRAL_XMLDBG")) fprintf(stderr, "XML saveFile '%s' %zu bytes -> %s\n", path.c_str(), o.size(), hp.c_str());
    c.ret((uint32_t)o.size());
  };
  F["_xmlStrcmp"] = [](Core& c) {
    std::string a = c.mem.cstring(c.arg(0), 4096), b = c.mem.cstring(c.arg(1), 4096);
    int r = a.compare(b);
    c.ret((uint32_t)(r < 0 ? -1 : (r > 0 ? 1 : 0)));
  };
  F["_xmlStrEqual"] = [](Core& c) {
    std::string a = c.mem.cstring(c.arg(0), 4096), b = c.mem.cstring(c.arg(1), 4096);
    c.ret(a == b ? 1 : 0);
  };
  F["_xmlStrdup"] = [](Core& c) { c.ret(c.arg(0) ? c.alloc_cstr(c.mem.cstring(c.arg(0), 4096)) : 0); };
  F["_xmlFreeDoc"] = [](Core& c) {
    uint32_t doc = c.arg(0);
    for (auto it = g_xml.node.begin(); it != g_xml.node.end();)
      it = it->second.first == doc ? g_xml.node.erase(it) : std::next(it);
    g_xml.docs.erase(doc);
    c.ret(0);
  };
  F["_xmlFree"] = [](Core& c) { c.ret(0); };
  F["_xmlNodeGetContent"] = [](Core& c) {
    auto it = g_xml.node.find(c.arg(0));
    if (it == g_xml.node.end()) { c.ret(0); return; }
    auto di = g_xml.docs.find(it->second.first);
    if (di == g_xml.docs.end()) { c.ret(0); return; }
    c.ret(c.alloc_cstr(di->second.n[(size_t)it->second.second].text));
  };
  F["_xmlGetContent"] = F["_xmlNodeGetContent"];
  F["_xmlChildElementCount"] = [](Core& c) {
    uint32_t n = c.arg(0);
    uint32_t cnt = 0;
    for (uint32_t ch = n ? c.mem.read32(n + 12) : 0; ch; ch = c.mem.read32(ch + 24)) cnt++;
    c.ret(cnt);
  };
  F["_xmlFirstElementChild"] = [](Core& c) { c.ret(c.arg(0) ? c.mem.read32(c.arg(0) + 12) : 0); };
  F["_xmlNodeGetChildren"] = F["_xmlFirstElementChild"];

}

}  // namespace astral
