// AstralHLE core: class loading and message dispatch.
#include "core.h"
#include "objc_internal.h"
#include "gles.h"
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <set>
#include <string>
#include <vector>

namespace astral {

uint32_t Core::load_image(const std::string& name) {
  std::string base = (game_dir.empty() ? bundle_dir : game_dir) + "/" + name;
  uint32_t img = image_from_file(*this, base);
  if (!img) {
    size_t dot = name.rfind('.');
    if (dot == std::string::npos) img = image_from_file(*this, base + ".png");
  }
  return img;
}

// --------------------------------------------------------------------------
// Class loading: walk __objc_classlist / __objc_catlist and record every class
// the game defines, including its instance methods, class methods and superclass.
// Layouts are the iPhoneOS 2.x/3.x "ABI 2" (non-fragile) structures.
// --------------------------------------------------------------------------
void Core::load_objc_classes() {
  // CLASS_SIDE holds the metaclass list: a +method, not the -method of the
  // same name. A class that defines both keeps them apart, as the runtime does.
  auto load_method_list = [&](uint32_t p, ObjcClass& cls, bool class_side) {
    if (!p || p >= 0xFFFF0000u) return;
    uint32_t raw = mem.read32(p), count = mem.read32(p + 4);
    uint32_t entsize = raw & ~3u;          // low 2 bits are method-list flags
    if (!entsize) entsize = 12;
    if (entsize > 64 || !count || count > 4096) return;
    for (uint32_t i = 0; i < count; i++) {
      uint32_t e = p + 8 + i * entsize;
      std::string sel = mem.cstring(mem.read32(e), 200);
      uint32_t imp = mem.read32(e + 8);
      // IMPs of Thumb methods have bit 0 set; keep the bit so dispatch can set
      // the Thumb state and mask it off before jumping.
      if (!sel.empty() && imp && (imp & ~1u) >= 0x1000u)
        (class_side ? cls.guest_class_methods : cls.guest_methods)[sel] = imp;
    }
  };

  for (auto& sec : info.secs) {
    bool classes = sec.name == "__objc_classlist";
    bool cats = sec.name == "__objc_catlist";
    if (!classes && !cats) continue;
    for (uint32_t i = 0; i < sec.size / 4; i++) {
      uint32_t p = mem.read32(sec.addr + i * 4);
      if (!p) continue;
      if (classes) {
        // class_t: isa(+0) super(+4) cache(+8) vtable(+12) ro(+16)
        uint32_t super = mem.read32(p + 4);
        // The superclass field can be a classref: a slot that holds the class.
        if (super && mem.mapped(super) && objc_class_name_at(super).empty()) {
          uint32_t target = mem.read32(super);
          if (target && target != super && !objc_class_name_at(target).empty()) super = target;
        }
        uint32_t ro = mem.read32(p + 16);
        if (!ro) continue;
        // class_ro_t: flags(+0) instanceStart(+4) instanceSize(+8) layout(+12) name(+16) methods(+20)
        std::string name = mem.cstring(mem.read32(ro + 16), 128);
        if (name.empty()) continue;
        ObjcClass& cls = objc_classes[name];
        cls.name = name;
        cls.addr = p;
        cls.super_addr = super;
        cls.metaclass = mem.read32(p);
        cls.instance_size = mem.read32(ro + 8);
        load_method_list(mem.read32(ro + 20), cls, false);
        // class_ro_t.ivars: ivar_list_t { entsizeAndFlags, count, ivar_t[] }
        uint32_t ivars = mem.read32(ro + 28);
        if (ivars) {
          uint32_t es = mem.read32(ivars) & ~3u; if (!es) es = 20;
          uint32_t cnt = mem.read32(ivars + 4);
          if (es >= 12 && cnt < 1024) {
            for (uint32_t k = 0; k < cnt; k++) {
              uint32_t e = ivars + 8 + k * es;
              std::string in = mem.cstring(mem.read32(e + 4), 128);
              if (!in.empty()) objc_ivars[name][in] = mem.read32(mem.read32(e));
            }
          }
        }
        // ASTRAL_CLSDBG=1 shows how each class struct was read: its address, the
        // raw superclass word, the resolved name of that word and its first words.
        static const bool env_clsdbg = getenv("ASTRAL_CLSDBG") != nullptr;
        if (env_clsdbg) {
          fprintf(stderr, "CLS %s addr=0x%08x super=0x%08x super_name='%s' ro=0x%08x isa=0x%08x w=%08x %08x %08x %08x %08x %08x\n",
                  name.c_str(), p, super, objc_class_name_at(super).c_str(), ro, cls.metaclass,
                  mem.read32(p), mem.read32(p + 4), mem.read32(p + 8), mem.read32(p + 12),
                  mem.read32(p + 16), mem.read32(p + 20));
        }
        objc_class_by_addr[p] = name;
        if (cls.metaclass) {
          // metaclass: same layout; its ro holds the class methods
          uint32_t mro = mem.read32(cls.metaclass + 16);
          if (mro) load_method_list(mem.read32(mro + 20), cls, true);
          objc_class_by_addr[cls.metaclass] = name;
        }
      } else {
        // category_t: name(+0) cls(+4) instanceMethods(+8) classMethods(+12) protocols(+16)
        uint32_t cls_addr = mem.read32(p + 4);
        std::string target = objc_class_name_at(cls_addr);
        if (target.empty()) {
          auto it = objc_class_by_addr.find(cls_addr);
          if (it != objc_class_by_addr.end()) target = it->second;
        }
        if (target.empty()) continue;
        ObjcClass& cls = objc_classes[target];
        load_method_list(mem.read32(p + 8), cls, false);
        load_method_list(mem.read32(p + 12), cls, true);
      }
    }
  }
  // ASTRAL_OBJCDBG=1 lists the methods the game itself defines, with their
  // addresses, so a handler can be read in the disassembly.
  if (getenv("ASTRAL_OBJCDBG")) {
    for (auto& kv : objc_classes) {
      fprintf(stderr, "CLSMETHODS %s addr=%08x size=%u\n", kv.first.c_str(), kv.second.addr, kv.second.instance_size);
      for (auto& m : kv.second.guest_methods) fprintf(stderr, "   -%s @%08x\n", m.first.c_str(), m.second);
    }
  }
}

// --------------------------------------------------------------------------
// Message dispatch
// --------------------------------------------------------------------------
// dyld sends +load to every class in the image before main. A class that fills
// a C table there leaves the table empty without this call.
void Core::run_objc_load() {
  static const bool off = getenv("ASTRAL_NO_OBJCLOAD") != nullptr;
  if (off) return;
  int ran = 0, bad = 0;
  for (auto& kv : objc_classes) {
    if (!kv.second.guest_class_methods.count("load")) continue;
    uint32_t clsaddr = objc_class_addr(kv.first);
    if (!clsaddr) continue;
    bool was_exited = exited;
    std::string was_reason = stop_reason;
    exited = false;
    objc_call(clsaddr, "load", {});
    ran++;
    if (exited) {
      bad++;
      log += "+load of " + kv.first + " stopped the run (" + stop_reason + ")\n";
      exited = was_exited;
      stop_reason = was_reason;
    }
  }
  if (ran) log += "Ran " + std::to_string(ran) + " +load method(s)" + (bad ? ", " + std::to_string(bad) + " stopped" : "") + "\n";
}

uint32_t Core::objc_class_addr(const std::string& cls) {
  auto it = objc_classes.find(cls);
  // A category on a system class adds an entry with no class struct (addr 0):
  // the class itself is the HLE trap, so do not hand out a nil class word.
  if (it != objc_classes.end() && it->second.addr) return it->second.addr;
  return trap_addr("_OBJC_CLASS_$_" + cls);
}

uint32_t Core::objc_ivar_offset(const std::string& cls, const std::string& name) {
  std::string c = cls;
  for (int hop = 0; hop < 24 && !c.empty(); hop++) {
    auto it = objc_ivars.find(c);
    if (it != objc_ivars.end()) {
      auto jt = it->second.find(name);
      if (jt != it->second.end()) return jt->second;
    }
    auto gc = objc_classes.find(c);
    if (gc != objc_classes.end()) { c = gc->second.super_addr ? objc_class_name_at(gc->second.super_addr) : std::string(); continue; }
    auto hs = objc_hle_super.find(c);
    if (hs != objc_hle_super.end() && !hs->second.empty()) { c = hs->second; continue; }
    break;
  }
  return 0;
}

uint32_t Core::objc_superclass(uint32_t cls_addr) {
  std::string n = objc_class_name_at(cls_addr);
  // ASTRAL_CLSDBG=1 prints what a super send resolved to, which names a class
  // table hole at the point the game uses it.
  static const bool env_clsdbg = getenv("ASTRAL_CLSDBG") != nullptr;
  if (n.empty()) {
    if (env_clsdbg) fprintf(stderr, "SUPER addr=0x%08x -> no class name\n", cls_addr);
    return 0;
  }
  auto it = objc_classes.find(n);
  if (it != objc_classes.end()) {
    if (env_clsdbg) fprintf(stderr, "SUPER %s addr=0x%08x super=0x%08x name='%s'\n", n.c_str(), cls_addr,
                            it->second.super_addr, objc_class_name_at(it->second.super_addr).c_str());
    return it->second.super_addr;
  }
  auto hs = objc_hle_super.find(n);
  if (hs != objc_hle_super.end() && !hs->second.empty()) return objc_class_addr(hs->second);
  return 0;
}

std::string Core::objc_class_name_at(uint32_t addr) {
  if (addr >= TRAP_BASE && addr < TRAP_END) {
    uint32_t id = (addr - TRAP_BASE) >> 2;
    if (id >= trap_names_.size()) return std::string();
    const std::string& n = trap_names_[id];
    const char* p = "_OBJC_CLASS_$_";
    size_t pl = strlen(p);
    if (n.size() > pl && n.compare(0, pl, p) == 0) return n.substr(pl);
    return std::string();
  }
  auto it = objc_class_by_addr.find(addr);
  if (it != objc_class_by_addr.end()) return it->second;
  // A class struct whose metaclass field was empty when it was parsed is not in
  // the reverse map. Fill it the first time someone asks for that address.
  for (auto& kv : objc_classes) {
    if (kv.second.addr == addr || (kv.second.metaclass && kv.second.metaclass == addr)) {
      objc_class_by_addr[addr] = kv.first;
      return kv.first;
    }
  }
  return std::string();
}

// View-like HLE objects keep a frame, alpha, flags and a color/image pointer.
static bool view_like(const std::string& cls) {
  return cls == "UIView" || cls == "UIWindow" || cls == "UIImageView" || cls == "UILabel" ||
         cls == "UIControl" || cls == "UIButton" || cls == "UIScrollView" || cls == "UIWebView" ||
         cls == "UIAlertView" || cls == "UIActionSheet" || cls == "UIActivityIndicatorView" ||
         cls == "UIToolbar" || cls == "UINavigationBar" || cls == "UITabBar";
}

uint32_t Core::objc_new_object(const std::string& cls, uint32_t bytes) {
  uint32_t sz = bytes;
  if (view_like(cls) && sz < 40) sz = 40;
  if (cls == "UIButton" && sz < 48) sz = 48;   // +40 holds the button title
  auto it = objc_classes.find(cls);
  if (it != objc_classes.end() && it->second.instance_size > sz) sz = it->second.instance_size;
  uint32_t obj = guest_alloc(sz);
  mem.fill(obj, 0, sz);
  mem.write32(obj, objc_class_addr(cls));
  objc_obj_class[obj] = cls;
  // ASTRAL_ALLOCDBG names every object the HLE makes, with its address. A
  // message to an object the core cannot name is then easy to place.
  static const bool alloc_dbg = getenv("ASTRAL_ALLOCDBG") != nullptr;
  if (alloc_dbg) fprintf(stderr, "ALLOC %-28s @%08x (%u)\n", cls.c_str(), obj, sz);
  return obj;
}

uint32_t Core::objc_sel_addr(const std::string& sel) {
  auto it = sel_ptrs_.find(sel);
  if (it != sel_ptrs_.end()) return it->second;
  uint32_t a = alloc_cstr(sel);
  sel_ptrs_[sel] = a;
  return a;
}

bool Core::objc_responds_to(const std::string& cls, const std::string& sel) {
  std::string c = cls;
  for (int hop = 0; hop < 24 && !c.empty(); hop++) {
    if (objc_methods.count(c + "|" + sel)) return true;
    auto gc = objc_classes.find(c);
    if (gc != objc_classes.end()) {
      if (gc->second.guest_methods.count(sel) || gc->second.guest_class_methods.count(sel)) return true;
      c = gc->second.super_addr ? objc_class_name_at(gc->second.super_addr) : std::string();
      continue;
    }
    auto hs = objc_hle_super.find(c);
    if (hs != objc_hle_super.end() && !hs->second.empty()) { c = hs->second; continue; }
    break;
  }
  return sel == "init" || sel == "self" || sel == "class" || sel == "retain" || sel == "release" ||
         sel == "autorelease" || sel == "dealloc" || sel == "hash" || sel == "isEqual:" ||
         sel == "isKindOfClass:" || sel == "isMemberOfClass:" || sel == "respondsToSelector:" ||
         sel == "conformsToProtocol:" || sel == "description" || sel == "copy" || sel == "mutableCopy";
}

// ASTRAL_STACKRET=1 reports a handler that answers with a pointer into the
// guest's own stack. A caller that keeps such a pointer later writes over the
// saved registers of the functions below it.
static void note_stack_ret(Core& c, const std::string& name) {
  static const bool on = getenv("ASTRAL_STACKRET") != nullptr;
  if (!on) return;
  uint32_t ret = c.cpu.r[0], sp = c.cpu.r[13];
  if (ret >= sp && ret < sp + 0x1000)
    fprintf(stderr, "STACKRET %s ret=0x%08x sp=0x%08x\n", name.c_str(), ret, sp);
}

// ASTRAL_STACKRET=1 also reports a handler that is handed a pointer into the
// caller's stack. A handler that keeps such a pointer writes over the saved
// registers of the frames below it.
static void note_stack_args(Core& c, const std::string& name) {
  static const bool on = getenv("ASTRAL_STACKRET") != nullptr;
  if (!on) return;
  static std::set<std::string> seen;
  uint32_t sp = c.cpu.r[13];
  for (int i = 2; i < 4; i++) {
    uint32_t v = c.cpu.r[i];
    if (v < sp || v >= sp + 0x800) continue;
    std::string k = name + "#" + std::to_string(i);
    if (!seen.insert(k).second) continue;
    fprintf(stderr, "STACKARG %s r%d=0x%08x sp=0x%08x\n", name.c_str(), i, v, sp);
  }
}

int Core::objc_send(uint32_t self, uint32_t sel_ptr, uint32_t super_start) {
  // ASTRAL_SELDBG2=1 shows the messages a guest thread sends, which is how a
  // thread that waits in a loop tells what it waits for.
  {
    static const bool sel2 = getenv("ASTRAL_SELDBG2") != nullptr;
    static const char* sel2_who = getenv("ASTRAL_SELDBG2") ? strchr(getenv("ASTRAL_SELDBG2"), 'm') : nullptr;
    static int sel2_n = 0;
    static int sel2_start = sel2_who && strchr(sel2_who, '@') ? atoi(strchr(sel2_who, '@') + 1) : 5;
    const bool want = sel2_who ? (!thread_running && frames_run >= (uint32_t)sel2_start && frames_run <= (uint32_t)sel2_start + 2) : thread_running;
    if (sel2 && want && sel2_n < 400) { sel2_n++; fprintf(stderr, "SEL2 %s self=%08x\n", mem.cstring(sel_ptr, 80).c_str(), self); }
  }
  // A game sometimes hands objc_msgSend a pointer to the object instead of the
  // object (a C++ reference to an id, or a struct that starts with the object).
  // Follow that pointer while it leads to a class we know.
  // A class word can be a classref: a slot that holds the class. A constant
  // string keeps its isa that way, so name the class through the slot.
  auto isa_name = [&](uint32_t w) -> std::string {
    std::string n = objc_class_name_at(w);
    // Only a slot in the loader's data area can be a classref (a constant
    // string keeps its isa that way). A heap or stack slot that holds a class
    // is a copy of an object pointer, not a class word: follow it one step
    // further instead of believing it.
    if (n.empty() && w >= 0x60000000u && w < data_ptr_ && mem.mapped(w)) {
      uint32_t t = mem.read32(w);
      if (t != w) n = objc_class_name_at(t);
    }
    return n;
  };
  bool followed = false;
  if (self && mem.mapped(self) && isa_name(mem.read32(self)).empty()) {
    // self is not an object. Walk the pointers it holds: a stack slot can point
    // to another slot (a copy of self), and only the last one holds the object.
    // An address is the object when its first word names a class we know.
    const std::string sel = mem.cstring(sel_ptr, 200);
    uint32_t p = self;
    for (int hop = 0; hop < 4 && p; hop++) {
      if (!mem.mapped(p)) break;
      uint32_t w = mem.read32(p);
      std::string n = isa_name(w);
      if (!n.empty()) {                       // p is an object of class n
        // Only take it when that object is the one that answers the message.
        if (objc_responds_to(n, sel)) { self = p; followed = true; }
        break;
      }
      if (w < 0x1000 || w >= 0xF0000000u || !mem.mapped(w)) break;
      p = w;                                  // w is a pointer: look through it
    }
  }
  // A super send starts at the class the caller named; when the receiver came
  // from such a slot, that class is not the real one. Keep the named class when
  // it can be named: for objc_msgSendSuper2 it is the class of the receiver, and
  // its own superclass is where the lookup must start.
  if (followed && super_start && objc_class_name_at(super_start).empty())
    super_start = objc_superclass(mem.read32(self));
  // Fast path: a message that was resolved before costs one hash lookup. The
  // selector string and the class-chain walk only run the first time.
  const uint32_t isa = self ? mem.read32(self) : 0;
  const uint64_t ckey = ((uint64_t)isa << 32) | sel_ptr;
  const bool cacheable = !super_start && isa && sel_ptr;
  if (cacheable) {
    auto hit = method_cache_.find(ckey);
    if (hit != method_cache_.end()) {
      MethodHit& h = hit->second;
      if (h.kind == MethodHit::kHle) {
        hle_calls++;
        if (!session_ready) { recent_calls.push_back(h.name); if (recent_calls.size() > 24) recent_calls.erase(recent_calls.begin()); }
        note_stack_args(*this, h.name);
        cpu.r[0] = self;   // stret calls put the return buffer in r0; handlers use r0 as self
        h.fn->operator()(*this);
        note_stack_ret(*this, h.name);
        return exited ? 0 : 1;
      }
      if (h.kind == MethodHit::kGuest) {
        hle_calls++;
        if (!session_ready) { recent_calls.push_back(h.name); if (recent_calls.size() > 24) recent_calls.erase(recent_calls.begin()); }
        if (getenv("ASTRAL_IMP")) fprintf(stderr, "IMP %s -> %08x (cached)\n", h.name.c_str(), h.imp);
        // A method takes its receiver in r0. A super send arrives with the
        // objc_super struct pointer in r0, and a send through a pointer slot
        // arrives with the slot address, so put the object that answered the
        // lookup in r0. A struct-returning method keeps the return buffer in
        // r0 and takes the receiver in r1.
        if (objc_stret_dest) cpu.r[1] = self;
        else cpu.r[0] = self;
        cpu.thumb = h.imp & 1;
        cpu.r[15] = h.imp & ~1u;
        return 2;
      }
      // kNil: an unimplemented message that was already reported once
      if (objc_stret_dest) for (int i = 0; i < 4; i++) mem.write32(objc_stret_dest + i * 4, 0);
      cpu.r[0] = 0;
      return 1;
    }
  }
  std::string sel = mem.cstring(sel_ptr, 200);
  if (sel.empty()) {
    if (force_run) { cpu.r[0] = 0; return 1; }
    stop_reason = "objc_msgSend with an empty selector"; return 0;
  }
  if (!self) {
    if (objc_stret_dest) for (int i = 0; i < 4; i++) mem.write32(objc_stret_dest + i * 4, 0);
    cpu.r[0] = 0;
    return 1;
  }
  std::string direct = objc_class_name_at(self);
  bool is_class = !direct.empty();
  std::string cls = is_class ? direct : std::string();
  // The runtime sends +initialize once to a class before its first use. Classes
  // that build a C table there (a JSON parser's control-character set) need it.
  if (is_class && sel != "initialize" && !getenv("ASTRAL_NO_OBJCINIT")) {
    std::vector<std::string> chain;
    for (std::string cs = cls; !cs.empty();) {
      auto ci = objc_classes.find(cs);
      if (ci == objc_classes.end()) break;
      if (ci->second.guest_class_methods.count("initialize")) chain.push_back(cs);
      cs = ci->second.super_addr ? objc_class_name_at(ci->second.super_addr) : std::string();
    }
    for (auto r = chain.rbegin(); r != chain.rend(); ++r) {
      if (!objc_initialized.insert(*r).second) continue;
      uint32_t ca = objc_class_addr(*r);
      if (ca) { objc_call(ca, "initialize", {}); if (exited) return 0; }
    }
  }
  if (cls.empty()) {
    auto it = objc_obj_class.find(self);
    if (it != objc_obj_class.end()) cls = it->second;
  }
  if (cls.empty() && self) {
    // An object the guest made itself (a stack object or one from its own
    // alloc) is not in our table; its class is in its first word.
    std::string n = isa_name(mem.read32(self));
    if (!n.empty()) { cls = n; objc_obj_class[self] = n; }
  }
  if (cls.empty() && force_run) {
    // A game sometimes messages an object it built on its own stack: the class
    // word then holds something else. If exactly one of its classes has the
    // method, that class is the one it means.
    std::string only;
    for (auto& kv : objc_classes) {
      if (!kv.second.guest_methods.count(sel)) continue;
      if (!only.empty()) { only.clear(); break; }
      only = kv.first;
    }
    if (!only.empty()) {
      cls = only;
      objc_obj_class[self] = cls;
      if (getenv("ASTRAL_MSGS")) fprintf(stderr, "GUESSED class %s for %s\n", cls.c_str(), sel.c_str());
    }
  }
  if (cls.empty()) {
    if (force_run) {
      // Name the object and the caller in the report: the address alone does
      // not say which value the game passed as the receiver.
      uint32_t a = mem.mapped(self) ? mem.read32(self) : 0;
      std::string from = symbol_near(cpu.r[14] & ~1u);
      if (objc_missed.size() < 64)
        objc_missed.push_back("(receiver " + hex(self) + " isa " + hex(a) + " from " +
                              (from.empty() ? hex(cpu.r[14] & ~1u) : from) + ")|" + sel);
      if (getenv("ASTRAL_MSGS")) {
        uint32_t b = mem.mapped(a) ? mem.read32(a) : 0;
        uint32_t r0 = cpu.r[0];
        fprintf(stderr, "UNK import=%s r0=%08x s0=%08x s1=%08x s2=%08x | self=%08x isa=%08x i0=%08x i1=%08x caller=%08x %s sel=%s\n", msg_import.c_str(), r0,
                mem.read32(r0), mem.read32(r0 + 4), mem.read32(r0 + 8), self, a, b,
                mem.mapped(a + 4) ? mem.read32(a + 4) : 0, cpu.r[14], symbol_near(cpu.r[14]).c_str(), sel.c_str());
      }
      cpu.r[0] = 0;
      return 1;
    }
    stop_reason = "objc_msgSend to unknown receiver " + hex(self) + " (selector '" + sel + "')";
    return 0;
  }

  if (objc_trace.size() < 3000) objc_trace.push_back((super_start ? "super:" : "") + cls + "|" + sel);
  // ASTRAL_MSGS=1 prints each distinct class|selector once, with its arguments.
  static const bool env_msgs = getenv("ASTRAL_MSGS") != nullptr;
  if (env_msgs) {
    static std::set<std::string> seen;
    std::string key = cls + "|" + sel;
    if (seen.insert(key).second) {
      // A register that holds a printable string is shown as text: that names
      // the pack, file or key a game asks for.
      auto peek = [&](uint32_t p) -> std::string {
        if (!p || !mem.mapped(p)) return std::string();
        // An NSString object (the common case for a name argument).
        uint32_t w = mem.read32(p);
        std::string cls = objc_class_name_at(w);
        if (cls.empty() && w >= 0x60000000u && w < data_ptr_ && mem.mapped(w)) cls = objc_class_name_at(mem.read32(w));
        std::string s = cls == "NSString" ? nsstring_read(*this, p) : mem.cstring(p, 64);
        if (!s.empty()) {
          bool printable = true;
          for (char ch : s) if ((unsigned char)ch < 0x20 || (unsigned char)ch > 0x7e) printable = false;
          if (printable) return "'" + s + "'";
        }
        // Not text: show the object words so its layout can be seen.
        char b[80];
        snprintf(b, sizeof b, "{%08x %08x %08x %08x}", mem.read32(p), mem.read32(p + 4), mem.read32(p + 8), mem.read32(p + 12));
        return b;
      };
      fprintf(stderr, "MSG %s self=0x%08x r2=0x%08x%s r3=0x%08x%s\n", key.c_str(), self, cpu.r[2],
              peek(cpu.r[2]).empty() ? "" : (" " + peek(cpu.r[2])).c_str(), cpu.r[3],
              peek(cpu.r[3]).empty() ? "" : (" " + peek(cpu.r[3])).c_str());
    }
  }

  std::string c = super_start ? objc_class_name_at(super_start) : cls;
  if (c.empty()) c = cls;
  // A method of the other kind (a + method for an instance send, or the
  // reverse) answers only after the whole class chain has no method of the
  // right kind. Using it sooner lets a class method hide an inherited
  // instance method, and a method that calls itself that way never returns.
  bool have_fallback = false;
  uint32_t fallback_imp = 0;
  std::string fallback_cls;
  auto dispatch_guest = [&](const std::string& owner, uint32_t imp) -> int {
    if (cacheable) { MethodHit& h = method_cache_[ckey]; h.kind = MethodHit::kGuest; h.imp = imp; h.fn = nullptr; h.name = owner + "|" + sel + " (guest)"; }
    hle_calls++;
    recent_calls.push_back(owner + "|" + sel + " (guest)");
    if (recent_calls.size() > 24) recent_calls.erase(recent_calls.begin());
    // A method takes its receiver in r0. A super send arrives with the
    // objc_super struct pointer in r0, and a send through a pointer slot
    // arrives with the slot address, so put the object that answered the
    // lookup in r0. A struct-returning method keeps the return buffer in
    // r0 and takes the receiver in r1.
    if (objc_stret_dest) cpu.r[1] = self;
    else cpu.r[0] = self;
    if (getenv("ASTRAL_IMP")) fprintf(stderr, "IMP %s|%s -> %08x\n", owner.c_str(), sel.c_str(), imp);
    cpu.thumb = imp & 1;
    cpu.r[15] = imp & ~1u;   // tail-jump: lr still holds the caller's return address
    return 2;
  };
  for (int hop = 0; hop < 24; hop++) {
    if (c.empty()) break;
    auto hm = objc_methods.find(c + "|" + sel);
    if (hm != objc_methods.end()) {
      if (cacheable) { MethodHit& h = method_cache_[ckey]; h.kind = MethodHit::kHle; h.imp = 0; h.fn = &hm->second; h.name = c + "|" + sel; }
      hle_calls++;
      recent_calls.push_back(c + "|" + sel);
      if (recent_calls.size() > 24) recent_calls.erase(recent_calls.begin());
      note_stack_args(*this, c + "|" + sel);
      cpu.r[0] = self;   // stret calls put the return buffer in r0; handlers use r0 as self
      hm->second(*this);
      note_stack_ret(*this, c + "|" + sel);
      return exited ? 0 : 1;
    }
    auto gc = objc_classes.find(c);
    if (gc != objc_classes.end()) {
      // A send to a class looks in its +methods first, a send to an object in
      // its -methods first. The other side is a fallback, so a method the game
      // defines only once still answers both ways as before.
      auto& primary = is_class ? gc->second.guest_class_methods : gc->second.guest_methods;
      auto& other = is_class ? gc->second.guest_methods : gc->second.guest_class_methods;
      auto gm = primary.find(sel);
      if (gm != primary.end()) return dispatch_guest(c, gm->second);
      auto om = other.find(sel);
      if (om != other.end() && !have_fallback) {
        have_fallback = true;
        fallback_imp = om->second;
        fallback_cls = c;
      }
      uint32_t sup = gc->second.super_addr;
      c = sup ? objc_class_name_at(sup) : std::string();
      continue;
    }
    auto hs = objc_hle_super.find(c);
    if (hs != objc_hle_super.end() && !hs->second.empty()) { c = hs->second; continue; }
    break;   // HLE-only class: no superclass left to follow
  }

  if (have_fallback) return dispatch_guest(fallback_cls, fallback_imp);

  // NSObject fallbacks
  // -class answers on an object and on a class: the class itself is its answer.
  if (sel == "class") { cpu.r[0] = is_class ? self : objc_class_addr(cls); return 1; }
  if (is_class && (sel == "alloc" || sel == "allocWithZone:" || sel == "new")) {
    uint32_t obj = objc_new_object(cls);
    // +new is [[self alloc] init]. A class that builds its parts inside -init
    // stays an empty shell when init is skipped: Cut the Rope 1.6 makes its
    // PollenDrawer with [PollenDrawer new] and draws through the drawer ivar
    // that init creates, so its level 1 was black.
    if (sel == "new" && obj) obj = objc_call(obj, "init", {});
    cpu.r[0] = obj;
    return 1;
  }
  if (!is_class) {
    if (sel == "init" || sel == "initWithZone:") { cpu.r[0] = self; return 1; }
    // A class that has no special init keeps the receiver, as NSObject does.
    // Programs test the result (if (self = [super initWithCoder:coder])), so a
    // nil answer here would skip their whole set-up.
    if (sel.rfind("init", 0) == 0) { cpu.r[0] = self; return 1; }
    if (sel == "self") { cpu.r[0] = self; return 1; }
    if (sel == "class") { cpu.r[0] = objc_class_addr(cls); return 1; }
    if (sel == "retain" || sel == "autorelease" || sel == "copy" || sel == "mutableCopy") { cpu.r[0] = self; return 1; }
    if (sel == "release" || sel == "dealloc") { cpu.r[0] = 0; return 1; }
    if (sel == "hash" || sel == "retainCount") { cpu.r[0] = self; return 1; }
    if (sel == "isEqual:") { cpu.r[0] = oarg(0) == self; return 1; }
    if (sel == "isKindOfClass:" || sel == "isMemberOfClass:") { cpu.r[0] = 1; return 1; }
    if (sel == "isProxy") { cpu.r[0] = 1; return 1; }
    if (sel == "description") { cpu.r[0] = nsstring(*this, "<" + cls + " " + hex(self) + ">"); return 1; }
    if (sel == "respondsToSelector:") {
      std::string q = mem.cstring(oarg(0), 100);
      cpu.r[0] = objc_responds_to(cls, q);
      return 1;
    }
    // performSelector: runs the named method now. A game uses it to call a
    // method it holds only as a selector, so an empty answer stops its flow.
    if (sel == "performSelector:" || sel == "performSelector:withObject:" ||
        sel == "performSelector:withObject:afterDelay:" || sel == "performSelector:afterDelay:") {
      std::string q = mem.cstring(oarg(0), 200);
      if (getenv("ASTRAL_SELDBG")) {
        fprintf(stderr, "performSelector self=%08x selptr=%08x sel='%s'\n", self, oarg(0), q.c_str());
        if (q == "operateCurrentMVC") {
          static int dumps = 0;
          if (dumps < 5 || (frames_run % 50) == 0) {
            dumps++;
            uint32_t gate_off = mem.read32(0x000b6bdc);
            fprintf(stderr, "  frame %u gate off=%x byte=%u root bytes:", frames_run, gate_off, mem.read8(self + gate_off));
            for (int i = 0; i < 64; i += 4) fprintf(stderr, " %08x", mem.read32(self + i));
            fprintf(stderr, "\n");
          }
        }
      }
      if (q.empty()) { cpu.r[0] = 0; return 1; }
      if (sel == "performSelector:withObject:" || sel == "performSelector:withObject:afterDelay:")
        cpu.r[0] = objc_call(self, q, { oarg(1) });
      else
        cpu.r[0] = objc_call(self, q);
      return 1;
    }
    if (sel == "conformsToProtocol:") { cpu.r[0] = 1; return 1; }
    // An archive with no stored values decodes to zero. Nib loading passes a
    // nil coder, and programs ask it for values before they touch the screen.
    if (cls == "NSCoder" || cls == "NSKeyedUnarchiver") {
      if (sel.rfind("decode", 0) == 0 || sel == "containsValueForKey:") { cpu.r[0] = 0; return 1; }
    }
  }
  if (sel == "rangeOfString:" && getenv("ASTRAL_SELDBG"))
    fprintf(stderr, "MISS range cls='%s' has=%d self=%08x isa=%08x\n", cls.c_str(),
            (int)objc_methods.count("NSString|rangeOfString:"), self, mem.mapped(self) ? mem.read32(self) : 0);
  bool known = std::find(objc_missed.begin(), objc_missed.end(), cls + "|" + sel) != objc_missed.end();
  if (!known && (!force_run || objc_missed.size() < 64)) objc_missed.push_back(cls + "|" + sel);
  // Force run: log the miss and keep going with nil, with no cap, so the game
  // runs even when it uses calls that are not implemented yet.
  if (force_run) {
    if (cacheable) { MethodHit& h = method_cache_[ckey]; h.kind = MethodHit::kNil; h.imp = 0; h.fn = nullptr; h.name.clear(); }
    if (objc_stret_dest) for (int i = 0; i < 4; i++) mem.write32(objc_stret_dest + i * 4, 0);
    cpu.r[0] = 0;
    return 1;
  }
  stop_pc = cpu.r[14] & ~1u;
  stop_class = cls;
  stop_selector = sel;
  std::string call_sym = symbol_near(stop_pc);
  stop_reason = "unhandled Objective-C message '" + sel + "' to " + cls + " (receiver " + hex(self) + ", from " + hex(stop_pc) +
                (call_sym.empty() ? "" : " in " + call_sym) + ")";
  // Bring-up mode: log the miss and keep going with nil (up to a cap), so one
  // run surfaces the full list of what a game needs instead of stopping at the first.
  if (objc_missed.size() < 64) {
    if (objc_stret_dest) for (int i = 0; i < 4; i++) mem.write32(objc_stret_dest + i * 4, 0);
    cpu.r[0] = 0;
    return 1;
  }
  return 0;
}

static std::string hexs(uint32_t v) { char b[16]; snprintf(b, sizeof b, "0x%08x", v); return b; }

static std::string objc_stop_text(Core& c, Stop s) {
  switch (s) {
    case Stop::Limit: return "instruction limit reached in nested call";
    case Stop::Fault: {
      std::string sym = c.symbol_near(c.cpu.r[15] & ~1u);
      return "memory " + std::string(c.mem.fault_write ? "write" : "read") + " fault at " + hexs(c.mem.fault_addr) + ", pc=" + hexs(c.cpu.r[15]) +
             (sym.empty() ? "" : " in " + sym);
    }
    case Stop::Undefined: return "unsupported instruction " + hexs(c.cpu.last_insn) + " at pc=" + hexs(c.cpu.r[15] - (c.cpu.thumb ? 2 : 4));
    case Stop::Swi: return "SWI #" + std::to_string(c.cpu.swi_num) + " in nested call";
    case Stop::Trap: return "trap stopped in nested call";
    default: return "stopped in nested call";
  }
}

uint32_t Core::objc_call(uint32_t self_or_class, const std::string& sel, std::initializer_list<uint32_t> args) {
  Cpu saved = cpu;
  uint32_t sp0 = cpu.r[13];
  objc_arg_base = 2;
  objc_stret_dest = 0;
  cpu.r[0] = self_or_class;
  cpu.r[1] = objc_sel_addr(sel);
  // r2, r3 take the first two arguments; the rest go on the stack (AAPCS)
  size_t idx = 0;
  int slot = 2;
  size_t stack_args = args.size() > 2 ? args.size() - 2 : 0;
  uint32_t sp = (sp0 - 64 - (uint32_t)(stack_args * 4)) & ~7u;
  for (uint32_t a : args) {
    if (slot < 4) cpu.r[slot] = a;
    else mem.write32(sp + (idx - 2) * 4, a);
    slot++;
    idx++;
  }
  cpu.r[13] = sp;
  cpu.r[14] = RET_SENTINEL;
  cpu.thumb = false;
  cpu.r[15] = 0;

  const uint32_t msg_a2 = cpu.r[2], msg_a3 = cpu.r[3];
  int r = objc_send(self_or_class, cpu.r[1]);
  uint32_t result = 0;
  uint64_t ic = cpu.icount;
  if (r == 2) {
    Stop s = pump(budget_limit(200000000000ull));
    result = cpu.r[0];
    ic = cpu.icount;
    // Propagate an unexpected stop (unhandled message, fault, ...) to the outer
    // dispatch so the report shows the real cause instead of continuing blindly.
    if (s != Stop::Returned && !exited) {
      // ASTRAL_MSGFAULT names the message whose method stopped: the receiver and
      // the first two arguments say which object the game handed it.
      if (getenv("ASTRAL_MSGFAULT"))
        fprintf(stderr, "MSGFAULT %s self=%08x a2=%08x a3=%08x pc=%08x\n", sel.c_str(), self_or_class, msg_a2, msg_a3, cpu.r[15]);
      if (stop_reason.empty()) stop_reason = objc_stop_text(*this, s);
      stop_after_hle = true;
    }
  } else if (r == 1 && !exited) {
    result = cpu.r[0];
    if (stop_after_hle) { /* propagate */ }
  }
  cpu = saved;
  cpu.icount = ic;
  cpu.r[13] = sp0;
  cpu.r[0] = result;
  return result;
}

}  // namespace astral
