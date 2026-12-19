// AstralHLE core (C#): class loading and message dispatch.
// Port of app/src/main/cpp/objc.cpp.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace AstralHLE;

public partial class Core
{
    public uint load_image(string name)
    {
        string @base = (game_dir.Length == 0 ? bundle_dir : game_dir) + "/" + name;
        uint img = image_from_file(@base);
        if (img == 0)
        {
            if (name.LastIndexOf('.') < 0) img = image_from_file(@base + ".png");
        }
        return img;
    }

    // --------------------------------------------------------------------------
    // Class loading: walk __objc_classlist / __objc_catlist and record every class
    // the game defines, including its instance methods, class methods and superclass.
    // Layouts are the iPhoneOS 2.x/3.x "ABI 2" (non-fragile) structures.
    // --------------------------------------------------------------------------
    public void load_objc_classes()
    {
        // CLASS_SIDE holds the metaclass list: a +method, not the -method of the
        // same name. A class that defines both keeps them apart, as the runtime does.
        void load_method_list(uint p, ObjcClass cls, bool class_side)
        {
            if (p == 0 || p >= 0xFFFF0000u) return;
            uint raw = mem.read32(p), count = mem.read32(p + 4);
            uint entsize = raw & ~3u;          // low 2 bits are method-list flags
            if (entsize == 0) entsize = 12;
            if (entsize > 64 || count == 0 || count > 4096) return;
            for (uint i = 0; i < count; i++)
            {
                uint e = p + 8 + i * entsize;
                string sel = mem.cstring(mem.read32(e), 200);
                uint imp = mem.read32(e + 8);
                // IMPs of Thumb methods have bit 0 set; keep the bit so dispatch can set
                // the Thumb state and mask it off before jumping.
                if (sel.Length != 0 && imp != 0 && (imp & ~1u) >= 0x1000u)
                {
                    var map = class_side ? cls.guest_class_methods : cls.guest_methods;
                    map[sel] = imp;
                }
            }
        }

        foreach (Section sec in info.secs)
        {
            bool classes = sec.name == "__objc_classlist";
            bool cats = sec.name == "__objc_catlist";
            if (!classes && !cats) continue;
            for (uint i = 0; i < sec.size / 4; i++)
            {
                uint p = mem.read32(sec.addr + i * 4);
                if (p == 0) continue;
                if (classes)
                {
                    // class_t: isa(+0) super(+4) cache(+8) vtable(+12) ro(+16)
                    uint super = mem.read32(p + 4);
                    // The superclass field can be a classref: a slot that holds the class.
                    if (super != 0 && mem.mapped(super) && objc_class_name_at(super).Length == 0)
                    {
                        uint target = mem.read32(super);
                        if (target != 0 && target != super && objc_class_name_at(target).Length != 0) super = target;
                    }
                    uint ro = mem.read32(p + 16);
                    if (ro == 0) continue;
                    // class_ro_t: flags(+0) instanceStart(+4) instanceSize(+8) layout(+12) name(+16) methods(+20)
                    string name = mem.cstring(mem.read32(ro + 16), 128);
                    if (name.Length == 0) continue;
                    if (!objc_classes.TryGetValue(name, out ObjcClass cls)) { cls = new ObjcClass(); objc_classes[name] = cls; }
                    cls.name = name;
                    cls.addr = p;
                    cls.super_addr = super;
                    cls.metaclass = mem.read32(p);
                    cls.instance_size = mem.read32(ro + 8);
                    load_method_list(mem.read32(ro + 20), cls, false);
                    // class_ro_t.ivars: ivar_list_t { entsizeAndFlags, count, ivar_t[] }
                    uint ivars = mem.read32(ro + 28);
                    if (ivars != 0)
                    {
                        uint es = mem.read32(ivars) & ~3u; if (es == 0) es = 20;
                        uint cnt = mem.read32(ivars + 4);
                        if (es >= 12 && cnt < 1024)
                        {
                            for (uint k = 0; k < cnt; k++)
                            {
                                uint e = ivars + 8 + k * es;
                                string ivname = mem.cstring(mem.read32(e + 4), 128);
                                if (ivname.Length != 0)
                                {
                                    if (!objc_ivars.TryGetValue(name, out var ivmap)) { ivmap = new Dictionary<string, uint>(); objc_ivars[name] = ivmap; }
                                    ivmap[ivname] = mem.read32(mem.read32(e));
                                }
                            }
                        }
                    }
                    // ASTRAL_CLSDBG=1 shows how each class struct was read: its address, the
                    // raw superclass word, the resolved name of that word and its first words.
                    if (ObjcLocal.env_clsdbg)
                    {
                        Console.Error.Write($"CLS {name} addr=0x{p:x8} super=0x{super:x8} super_name='{objc_class_name_at(super)}' ro=0x{ro:x8} isa=0x{cls.metaclass:x8} w={mem.read32(p):x8} {mem.read32(p + 4):x8} {mem.read32(p + 8):x8} {mem.read32(p + 12):x8} {mem.read32(p + 16):x8} {mem.read32(p + 20):x8}\n");
                    }
                    objc_class_by_addr[p] = name;
                    if (cls.metaclass != 0)
                    {
                        // metaclass: same layout; its ro holds the class methods
                        uint mro = mem.read32(cls.metaclass + 16);
                        if (mro != 0) load_method_list(mem.read32(mro + 20), cls, true);
                        objc_class_by_addr[cls.metaclass] = name;
                    }
                }
                else
                {
                    // category_t: name(+0) cls(+4) instanceMethods(+8) classMethods(+12) protocols(+16)
                    uint cls_addr = mem.read32(p + 4);
                    string target = objc_class_name_at(cls_addr);
                    if (target.Length == 0)
                    {
                        if (objc_class_by_addr.TryGetValue(cls_addr, out var tn)) target = tn;
                    }
                    if (target.Length == 0) continue;
                    if (!objc_classes.TryGetValue(target, out ObjcClass cls)) { cls = new ObjcClass(); objc_classes[target] = cls; }
                    load_method_list(mem.read32(p + 8), cls, false);
                    load_method_list(mem.read32(p + 12), cls, true);
                }
            }
        }
        // ASTRAL_OBJCDBG=1 lists the methods the game itself defines, with their
        // addresses, so a handler can be read in the disassembly.
        if (ObjcLocal.env_objcdbg)
        {
            foreach (var kv in objc_classes)
            {
                Console.Error.Write($"CLSMETHODS {kv.Key} addr={kv.Value.addr:x8} size={kv.Value.instance_size}\n");
                foreach (var m in kv.Value.guest_methods) Console.Error.Write($"   -{m.Key} @{m.Value:x8}\n");
            }
        }
    }

    // --------------------------------------------------------------------------
    // Message dispatch
    // --------------------------------------------------------------------------
    // dyld sends +load to every class in the image before main. A class that fills
    // a C table there leaves the table empty without this call.
    public void run_objc_load()
    {
        if (ObjcLocal.env_no_objcload) return;
        int ran = 0, bad = 0;
        foreach (var kv in objc_classes)
        {
            if (!kv.Value.guest_class_methods.ContainsKey("load")) continue;
            uint clsaddr = objc_class_addr(kv.Key);
            if (clsaddr == 0) continue;
            bool was_exited = exited;
            string was_reason = stop_reason;
            exited = false;
            objc_call(clsaddr, "load");
            ran++;
            if (exited)
            {
                bad++;
                log.Append("+load of " + kv.Key + " stopped the run (" + stop_reason + ")\n");
                exited = was_exited;
                stop_reason = was_reason;
            }
        }
        if (ran != 0) log.Append("Ran " + ran + " +load method(s)" + (bad != 0 ? ", " + bad + " stopped" : "") + "\n");
    }

    public uint objc_class_addr(string cls)
    {
        // A category on a system class adds an entry with no class struct (addr 0):
        // the class itself is the HLE trap, so do not hand out a nil class word.
        if (objc_classes.TryGetValue(cls, out var oc) && oc.addr != 0) return oc.addr;
        return trap_addr("_OBJC_CLASS_$_" + cls);
    }

    public uint objc_ivar_offset(string cls, string name)
    {
        string c = cls;
        for (int hop = 0; hop < 24 && c.Length != 0; hop++)
        {
            if (objc_ivars.TryGetValue(c, out var map) && map.TryGetValue(name, out uint off)) return off;
            if (objc_classes.TryGetValue(c, out var gc))
            {
                c = gc.super_addr != 0 ? objc_class_name_at(gc.super_addr) : "";
                continue;
            }
            if (objc_hle_super.TryGetValue(c, out var hs) && hs.Length != 0) { c = hs; continue; }
            break;
        }
        return 0;
    }

    public uint objc_superclass(uint cls_addr)
    {
        string n = objc_class_name_at(cls_addr);
        // ASTRAL_CLSDBG=1 prints what a super send resolved to, which names a class
        // table hole at the point the game uses it.
        if (n.Length == 0)
        {
            if (ObjcLocal.env_clsdbg) Console.Error.Write($"SUPER addr=0x{cls_addr:x8} -> no class name\n");
            return 0;
        }
        if (objc_classes.TryGetValue(n, out var oc))
        {
            if (ObjcLocal.env_clsdbg) Console.Error.Write($"SUPER {n} addr=0x{cls_addr:x8} super=0x{oc.super_addr:x8} name='{objc_class_name_at(oc.super_addr)}'\n");
            return oc.super_addr;
        }
        if (objc_hle_super.TryGetValue(n, out var hs) && hs.Length != 0) return objc_class_addr(hs);
        return 0;
    }

    public string objc_class_name_at(uint addr)
    {
        if (addr >= Const.TRAP_BASE && addr < Const.TRAP_END)
        {
            uint id = (addr - Const.TRAP_BASE) >> 2;
            if (id >= trap_names_.Count) return "";
            string n = trap_names_[(int)id];
            const string p = "_OBJC_CLASS_$_";
            if (n.Length > p.Length && n.StartsWith(p)) return n.Substring(p.Length);
            return "";
        }
        if (objc_class_by_addr.TryGetValue(addr, out var nm)) return nm;
        // A class struct whose metaclass field was empty when it was parsed is not in
        // the reverse map. Fill it the first time someone asks for that address.
        foreach (var kv in objc_classes)
        {
            if (kv.Value.addr == addr || (kv.Value.metaclass != 0 && kv.Value.metaclass == addr))
            {
                objc_class_by_addr[addr] = kv.Key;
                return kv.Key;
            }
        }
        return "";
    }

    public uint objc_new_object(string cls, uint bytes = 16)
    {
        uint sz = bytes;
        if (ObjcLocal.view_like(cls) && sz < 40) sz = 40;
        if (cls == "UIButton" && sz < 48) sz = 48;   // +40 holds the button title
        if (objc_classes.TryGetValue(cls, out var oc) && oc.instance_size > sz) sz = oc.instance_size;
        uint obj = guest_alloc(sz);
        mem.fill(obj, 0, (int)sz);
        mem.write32(obj, objc_class_addr(cls));
        objc_obj_class[obj] = cls;
        // ASTRAL_ALLOCDBG names every object the HLE makes, with its address. A
        // message to an object the core cannot name is then easy to place.
        if (ObjcLocal.env_allocdbg) Console.Error.Write($"ALLOC {cls,-28} @{obj:x8} ({sz})\n");
        return obj;
    }

    public uint objc_sel_addr(string sel)
    {
        if (sel_ptrs_.TryGetValue(sel, out uint a)) return a;
        a = alloc_cstr(sel);
        sel_ptrs_[sel] = a;
        return a;
    }

    public bool objc_responds_to(string cls, string sel)
    {
        string c = cls;
        for (int hop = 0; hop < 24 && c.Length != 0; hop++)
        {
            if (objc_methods.ContainsKey(c + "|" + sel)) return true;
            if (objc_classes.TryGetValue(c, out var gc))
            {
                if (gc.guest_methods.ContainsKey(sel) || gc.guest_class_methods.ContainsKey(sel)) return true;
                c = gc.super_addr != 0 ? objc_class_name_at(gc.super_addr) : "";
                continue;
            }
            if (objc_hle_super.TryGetValue(c, out var hs) && hs.Length != 0) { c = hs; continue; }
            break;
        }
        return sel == "init" || sel == "self" || sel == "class" || sel == "retain" || sel == "release" ||
               sel == "autorelease" || sel == "dealloc" || sel == "hash" || sel == "isEqual:" ||
               sel == "isKindOfClass:" || sel == "isMemberOfClass:" || sel == "respondsToSelector:" ||
               sel == "conformsToProtocol:" || sel == "description" || sel == "copy" || sel == "mutableCopy";
    }

    public int objc_send(uint self, uint sel_ptr, uint super_start = 0)
    {
        // ASTRAL_SELDBG2=1 shows the messages a guest thread sends, which is how a
        // thread that waits in a loop tells what it waits for.
        {
            bool want = ObjcLocal.sel2_who != null
                ? (!thread_running && frames_run >= (uint)ObjcLocal.sel2_start && frames_run <= (uint)ObjcLocal.sel2_start + 2)
                : thread_running;
            if (ObjcLocal.sel2 && want && ObjcLocal.sel2_n < 400)
            {
                ObjcLocal.sel2_n++;
                Console.Error.Write($"SEL2 {mem.cstring(sel_ptr, 80)} self={self:x8}\n");
            }
        }
        // A game sometimes hands objc_msgSend a pointer to the object instead of the
        // object (a C++ reference to an id, or a struct that starts with the object).
        // Follow that pointer while it leads to a class we know.
        // A class word can be a classref: a slot that holds the class. A constant
        // string keeps its isa that way, so name the class through the slot.
        string isa_name(uint w)
        {
            string n = objc_class_name_at(w);
            // Only a slot in the loader's data area can be a classref (a constant
            // string keeps its isa that way). A heap or stack slot that holds a class
            // is a copy of an object pointer, not a class word: follow it one step
            // further instead of believing it.
            if (n.Length == 0 && w >= 0x60000000u && w < data_ptr_ && mem.mapped(w))
            {
                uint t = mem.read32(w);
                if (t != w) n = objc_class_name_at(t);
            }
            return n;
        }
        bool followed = false;
        if (self != 0 && mem.mapped(self) && isa_name(mem.read32(self)).Length == 0)
        {
            // self is not an object. Walk the pointers it holds: a stack slot can point
            // to another slot (a copy of self), and only the last one holds the object.
            // An address is the object when its first word names a class we know.
            string sel0 = mem.cstring(sel_ptr, 200);
            uint p = self;
            for (int hop = 0; hop < 4 && p != 0; hop++)
            {
                if (!mem.mapped(p)) break;
                uint w = mem.read32(p);
                string n = isa_name(w);
                if (n.Length != 0)
                {                       // p is an object of class n
                    // Only take it when that object is the one that answers the message.
                    if (objc_responds_to(n, sel0)) { self = p; followed = true; }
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
        if (followed && super_start != 0 && objc_class_name_at(super_start).Length == 0)
            super_start = objc_superclass(mem.read32(self));
        // Fast path: a message that was resolved before costs one hash lookup. The
        // selector string and the class-chain walk only run the first time.
        uint isa = self != 0 ? mem.read32(self) : 0;
        ulong ckey = ((ulong)isa << 32) | sel_ptr;
        bool cacheable = super_start == 0 && isa != 0 && sel_ptr != 0;
        if (cacheable)
        {
            if (method_cache_.TryGetValue(ckey, out MethodHit h))
            {
                if (h.kind == MethodHit.kHle)
                {
                    hle_calls++;
                    if (!session_ready) { recent_calls.Add(h.name); if (recent_calls.Count > 24) recent_calls.RemoveAt(0); }
                    ObjcLocal.note_stack_args(this, h.name);
                    cpu.r[0] = self;   // stret calls put the return buffer in r0; handlers use r0 as self
                    h.fn(this);
                    ObjcLocal.note_stack_ret(this, h.name);
                    return exited ? 0 : 1;
                }
                if (h.kind == MethodHit.kGuest)
                {
                    hle_calls++;
                    if (!session_ready) { recent_calls.Add(h.name); if (recent_calls.Count > 24) recent_calls.RemoveAt(0); }
                    if (ObjcLocal.env_imp) Console.Error.Write($"IMP {h.name} -> {h.imp:x8} (cached)\n");
                    // A method takes its receiver in r0. A super send arrives with the
                    // objc_super struct pointer in r0, and a send through a pointer slot
                    // arrives with the slot address, so put the object that answered the
                    // lookup in r0. A struct-returning method keeps the return buffer in
                    // r0 and takes the receiver in r1.
                    if (objc_stret_dest != 0) cpu.r[1] = self;
                    else cpu.r[0] = self;
                    cpu.thumb = (h.imp & 1) != 0;
                    cpu.r[15] = h.imp & ~1u;
                    return 2;
                }
                // kNil: an unimplemented message that was already reported once
                if (objc_stret_dest != 0) for (int i = 0; i < 4; i++) mem.write32(objc_stret_dest + (uint)i * 4, 0);
                cpu.r[0] = 0;
                return 1;
            }
        }
        string sel = mem.cstring(sel_ptr, 200);
        if (sel.Length == 0)
        {
            if (force_run) { cpu.r[0] = 0; return 1; }
            stop_reason = "objc_msgSend with an empty selector"; return 0;
        }
        if (self == 0)
        {
            if (objc_stret_dest != 0) for (int i = 0; i < 4; i++) mem.write32(objc_stret_dest + (uint)i * 4, 0);
            cpu.r[0] = 0;
            return 1;
        }
        string direct = objc_class_name_at(self);
        bool is_class = direct.Length != 0;
        string cls = is_class ? direct : "";
        // The runtime sends +initialize once to a class before its first use. Classes
        // that build a C table there (a JSON parser's control-character set) need it.
        if (is_class && sel != "initialize" && Environment.GetEnvironmentVariable("ASTRAL_NO_OBJCINIT") == null)
        {
            var chain = new List<string>();
            for (string cs = cls; cs.Length != 0;)
            {
                if (!objc_classes.TryGetValue(cs, out var ci)) break;
                if (ci.guest_class_methods.ContainsKey("initialize")) chain.Add(cs);
                cs = ci.super_addr != 0 ? objc_class_name_at(ci.super_addr) : "";
            }
            for (int ci = chain.Count - 1; ci >= 0; ci--)
            {
                string r = chain[ci];
                if (!objc_initialized.Add(r)) continue;
                uint ca = objc_class_addr(r);
                if (ca != 0) { objc_call(ca, "initialize"); if (exited) return 0; }
            }
        }
        if (cls.Length == 0)
        {
            if (objc_obj_class.TryGetValue(self, out var cn)) cls = cn;
        }
        if (cls.Length == 0 && self != 0)
        {
            // An object the guest made itself (a stack object or one from its own
            // alloc) is not in our table; its class is in its first word.
            string n = isa_name(mem.read32(self));
            if (n.Length != 0) { cls = n; objc_obj_class[self] = n; }
        }
        if (cls.Length == 0 && force_run)
        {
            // A game sometimes messages an object it built on its own stack: the class
            // word then holds something else. If exactly one of its classes has the
            // method, that class is the one it means.
            string only = "";
            foreach (var kv in objc_classes)
            {
                if (!kv.Value.guest_methods.ContainsKey(sel)) continue;
                if (only.Length != 0) { only = ""; break; }
                only = kv.Key;
            }
            if (only.Length != 0)
            {
                cls = only;
                objc_obj_class[self] = cls;
                if (ObjcLocal.env_msgs) Console.Error.Write($"GUESSED class {cls} for {sel}\n");
            }
        }
        if (cls.Length == 0)
        {
            if (force_run)
            {
                // Name the object and the caller in the report: the address alone does
                // not say which value the game passed as the receiver.
                uint a = mem.mapped(self) ? mem.read32(self) : 0;
                string from = symbol_near(cpu.r[14] & ~1u);
                if (objc_missed.Count < 64)
                    objc_missed.Add("(receiver " + hex(self) + " isa " + hex(a) + " from " +
                                    (from.Length == 0 ? hex(cpu.r[14] & ~1u) : from) + ")|" + sel);
                if (ObjcLocal.env_msgs)
                {
                    uint b = mem.mapped(a) ? mem.read32(a) : 0;
                    uint r0 = cpu.r[0];
                    Console.Error.Write($"UNK import={msg_import} r0={r0:x8} s0={mem.read32(r0):x8} s1={mem.read32(r0 + 4):x8} s2={mem.read32(r0 + 8):x8} | self={self:x8} isa={a:x8} i0={b:x8} i1={(mem.mapped(a + 4) ? mem.read32(a + 4) : 0):x8} caller={cpu.r[14]:x8} {symbol_near(cpu.r[14])} sel={sel}\n");
                }
                cpu.r[0] = 0;
                return 1;
            }
            stop_reason = "objc_msgSend to unknown receiver " + hex(self) + " (selector '" + sel + "')";
            return 0;
        }

        if (objc_trace.Count < 3000) objc_trace.Add((super_start != 0 ? "super:" : "") + cls + "|" + sel);
        // ASTRAL_MSGS=1 prints each distinct class|selector once, with its arguments.
        if (ObjcLocal.env_msgs)
        {
            string key = cls + "|" + sel;
            if (ObjcLocal.msgs_seen.Add(key))
            {
                // A register that holds a printable string is shown as text: that names
                // the pack, file or key a game asks for.
                string peek(uint p)
                {
                    if (p == 0 || !mem.mapped(p)) return "";
                    // An NSString object (the common case for a name argument).
                    uint w = mem.read32(p);
                    string cls2 = objc_class_name_at(w);
                    if (cls2.Length == 0 && w >= 0x60000000u && w < data_ptr_ && mem.mapped(w)) cls2 = objc_class_name_at(mem.read32(w));
                    string s = cls2 == "NSString" ? nsstring_read(p) : mem.cstring(p, 64);
                    if (s.Length != 0)
                    {
                        bool printable = true;
                        foreach (char ch in s) if (ch < 0x20 || ch > 0x7e) printable = false;
                        if (printable) return "'" + s + "'";
                    }
                    // Not text: show the object words so its layout can be seen.
                    return "{" + $"{mem.read32(p):x8} {mem.read32(p + 4):x8} {mem.read32(p + 8):x8} {mem.read32(p + 12):x8}" + "}";
                }
                string v2 = peek(cpu.r[2]), v3 = peek(cpu.r[3]);
                Console.Error.Write($"MSG {key} self=0x{self:x8} r2=0x{cpu.r[2]:x8}{(v2.Length == 0 ? "" : " " + v2)} r3=0x{cpu.r[3]:x8}{(v3.Length == 0 ? "" : " " + v3)}\n");
            }
        }

        string c = super_start != 0 ? objc_class_name_at(super_start) : cls;
        if (c.Length == 0) c = cls;
        // A method of the other kind (a + method for an instance send, or the
        // reverse) answers only after the whole class chain has no method of the
        // right kind. Using it sooner lets a class method hide an inherited
        // instance method, and a method that calls itself that way never returns.
        bool have_fallback = false;
        uint fallback_imp = 0;
        string fallback_cls = "";
        int dispatch_guest(string owner, uint imp)
        {
            if (cacheable)
            {
                if (!method_cache_.TryGetValue(ckey, out MethodHit h)) { h = new MethodHit(); method_cache_[ckey] = h; }
                h.kind = MethodHit.kGuest; h.imp = imp; h.fn = null; h.name = owner + "|" + sel + " (guest)";
            }
            hle_calls++;
            recent_calls.Add(owner + "|" + sel + " (guest)");
            if (recent_calls.Count > 24) recent_calls.RemoveAt(0);
            // A method takes its receiver in r0. A super send arrives with the
            // objc_super struct pointer in r0, and a send through a pointer slot
            // arrives with the slot address, so put the object that answered the
            // lookup in r0. A struct-returning method keeps the return buffer in
            // r0 and takes the receiver in r1.
            if (objc_stret_dest != 0) cpu.r[1] = self;
            else cpu.r[0] = self;
            if (ObjcLocal.env_imp) Console.Error.Write($"IMP {owner}|{sel} -> {imp:x8}\n");
            cpu.thumb = (imp & 1) != 0;
            cpu.r[15] = imp & ~1u;   // tail-jump: lr still holds the caller's return address
            return 2;
        }
        for (int hop = 0; hop < 24; hop++)
        {
            if (c.Length == 0) break;
            if (objc_methods.TryGetValue(c + "|" + sel, out HleFn hm))
            {
                if (cacheable)
                {
                    if (!method_cache_.TryGetValue(ckey, out MethodHit h)) { h = new MethodHit(); method_cache_[ckey] = h; }
                    h.kind = MethodHit.kHle; h.imp = 0; h.fn = hm; h.name = c + "|" + sel;
                }
                hle_calls++;
                recent_calls.Add(c + "|" + sel);
                if (recent_calls.Count > 24) recent_calls.RemoveAt(0);
                ObjcLocal.note_stack_args(this, c + "|" + sel);
                cpu.r[0] = self;   // stret calls put the return buffer in r0; handlers use r0 as self
                hm(this);
                ObjcLocal.note_stack_ret(this, c + "|" + sel);
                return exited ? 0 : 1;
            }
            if (objc_classes.TryGetValue(c, out var gc))
            {
                // A send to a class looks in its +methods first, a send to an object in
                // its -methods first. The other side is a fallback, so a method the game
                // defines only once still answers both ways as before.
                var primary = is_class ? gc.guest_class_methods : gc.guest_methods;
                var other = is_class ? gc.guest_methods : gc.guest_class_methods;
                if (primary.TryGetValue(sel, out uint pimp)) return dispatch_guest(c, pimp);
                if (other.TryGetValue(sel, out uint oimp) && !have_fallback)
                {
                    have_fallback = true;
                    fallback_imp = oimp;
                    fallback_cls = c;
                }
                uint sup = gc.super_addr;
                c = sup != 0 ? objc_class_name_at(sup) : "";
                continue;
            }
            if (objc_hle_super.TryGetValue(c, out var hs) && hs.Length != 0) { c = hs; continue; }
            break;   // HLE-only class: no superclass left to follow
        }

        if (have_fallback) return dispatch_guest(fallback_cls, fallback_imp);

        // NSObject fallbacks
        // -class answers on an object and on a class: the class itself is its answer.
        if (sel == "class") { cpu.r[0] = is_class ? self : objc_class_addr(cls); return 1; }
        if (is_class && (sel == "alloc" || sel == "allocWithZone:" || sel == "new"))
        {
            uint obj = objc_new_object(cls);
            // +new is [[self alloc] init]. A class that builds its parts inside -init
            // stays an empty shell when init is skipped: Cut the Rope 1.6 makes its
            // PollenDrawer with [PollenDrawer new] and draws through the drawer ivar
            // that init creates, so its level 1 was black.
            if (sel == "new" && obj != 0) obj = objc_call(obj, "init");
            cpu.r[0] = obj;
            return 1;
        }
        if (!is_class)
        {
            if (sel == "init" || sel == "initWithZone:") { cpu.r[0] = self; return 1; }
            // A class that has no special init keeps the receiver, as NSObject does.
            // Programs test the result (if (self = [super initWithCoder:coder])), so a
            // nil answer here would skip their whole set-up.
            if (sel.StartsWith("init")) { cpu.r[0] = self; return 1; }
            if (sel == "self") { cpu.r[0] = self; return 1; }
            if (sel == "class") { cpu.r[0] = objc_class_addr(cls); return 1; }
            if (sel == "retain" || sel == "autorelease" || sel == "copy" || sel == "mutableCopy") { cpu.r[0] = self; return 1; }
            if (sel == "release" || sel == "dealloc") { cpu.r[0] = 0; return 1; }
            if (sel == "hash" || sel == "retainCount") { cpu.r[0] = self; return 1; }
            if (sel == "isEqual:") { cpu.r[0] = oarg(0) == self ? 1u : 0u; return 1; }
            if (sel == "isKindOfClass:" || sel == "isMemberOfClass:") { cpu.r[0] = 1; return 1; }
            if (sel == "isProxy") { cpu.r[0] = 1; return 1; }
            if (sel == "description") { cpu.r[0] = nsstring("<" + cls + " " + hex(self) + ">"); return 1; }
            if (sel == "respondsToSelector:")
            {
                string q = mem.cstring(oarg(0), 100);
                cpu.r[0] = objc_responds_to(cls, q) ? 1u : 0u;
                return 1;
            }
            // performSelector: runs the named method now. A game uses it to call a
            // method it holds only as a selector, so an empty answer stops its flow.
            if (sel == "performSelector:" || sel == "performSelector:withObject:" ||
                sel == "performSelector:withObject:afterDelay:" || sel == "performSelector:afterDelay:")
            {
                string q = mem.cstring(oarg(0), 200);
                if (ObjcLocal.env_seldbg)
                {
                    Console.Error.Write($"performSelector self={self:x8} selptr={oarg(0):x8} sel='{q}'\n");
                    if (q == "operateCurrentMVC")
                    {
                        if (ObjcLocal.seldbg_dumps < 5 || (frames_run % 50) == 0)
                        {
                            ObjcLocal.seldbg_dumps++;
                            uint gate_off = mem.read32(0x000b6bdc);
                            var sb = new StringBuilder();
                            sb.Append($"  frame {frames_run} gate off={gate_off:x} byte={mem.read8(self + gate_off)} root bytes:");
                            for (int i = 0; i < 64; i += 4) sb.Append($" {mem.read32(self + (uint)i):x8}");
                            sb.Append("\n");
                            Console.Error.Write(sb.ToString());
                        }
                    }
                }
                if (q.Length == 0) { cpu.r[0] = 0; return 1; }
                if (sel == "performSelector:withObject:" || sel == "performSelector:withObject:afterDelay:")
                    cpu.r[0] = objc_call(self, q, oarg(1));
                else
                    cpu.r[0] = objc_call(self, q);
                return 1;
            }
            if (sel == "conformsToProtocol:") { cpu.r[0] = 1; return 1; }
            // An archive with no stored values decodes to zero. Nib loading passes a
            // nil coder, and programs ask it for values before they touch the screen.
            if (cls == "NSCoder" || cls == "NSKeyedUnarchiver")
            {
                if (sel.StartsWith("decode") || sel == "containsValueForKey:") { cpu.r[0] = 0; return 1; }
            }
        }
        if (sel == "rangeOfString:" && ObjcLocal.env_seldbg)
            Console.Error.Write($"MISS range cls='{cls}' has={(objc_methods.ContainsKey("NSString|rangeOfString:") ? 1 : 0)} self={self:x8} isa={(mem.mapped(self) ? mem.read32(self) : 0):x8}\n");
        bool known = objc_missed.Contains(cls + "|" + sel);
        if (!known && (!force_run || objc_missed.Count < 64)) objc_missed.Add(cls + "|" + sel);
        // Force run: log the miss and keep going with nil, with no cap, so the game
        // runs even when it uses calls that are not implemented yet.
        if (force_run)
        {
            if (cacheable)
            {
                if (!method_cache_.TryGetValue(ckey, out MethodHit h)) { h = new MethodHit(); method_cache_[ckey] = h; }
                h.kind = MethodHit.kNil; h.imp = 0; h.fn = null; h.name = "";
            }
            if (objc_stret_dest != 0) for (int i = 0; i < 4; i++) mem.write32(objc_stret_dest + (uint)i * 4, 0);
            cpu.r[0] = 0;
            return 1;
        }
        stop_pc = cpu.r[14] & ~1u;
        stop_class = cls;
        stop_selector = sel;
        string call_sym = symbol_near(stop_pc);
        stop_reason = "unhandled Objective-C message '" + sel + "' to " + cls + " (receiver " + hex(self) + ", from " + hex(stop_pc) +
                      (call_sym.Length == 0 ? "" : " in " + call_sym) + ")";
        // Bring-up mode: log the miss and keep going with nil (up to a cap), so one
        // run surfaces the full list of what a game needs instead of stopping at the first.
        if (objc_missed.Count < 64)
        {
            if (objc_stret_dest != 0) for (int i = 0; i < 4; i++) mem.write32(objc_stret_dest + (uint)i * 4, 0);
            cpu.r[0] = 0;
            return 1;
        }
        return 0;
    }

    public uint objc_call(uint self_or_class, string sel, params uint[] args)
    {
        ObjcLocal.CpuSnap saved = ObjcLocal.save_cpu(cpu);
        uint sp0 = cpu.r[13];
        objc_arg_base = 2;
        objc_stret_dest = 0;
        cpu.r[0] = self_or_class;
        cpu.r[1] = objc_sel_addr(sel);
        // r2, r3 take the first two arguments; the rest go on the stack (AAPCS)
        int idx = 0;
        int slot = 2;
        int stack_args = args.Length > 2 ? args.Length - 2 : 0;
        uint sp = (sp0 - 64 - (uint)(stack_args * 4)) & ~7u;
        foreach (uint a in args)
        {
            if (slot < 4) cpu.r[slot] = a;
            else mem.write32(sp + (uint)((idx - 2) * 4), a);
            slot++;
            idx++;
        }
        cpu.r[13] = sp;
        cpu.r[14] = Const.RET_SENTINEL;
        cpu.thumb = false;
        cpu.r[15] = 0;

        uint msg_a2 = cpu.r[2], msg_a3 = cpu.r[3];
        int r = objc_send(self_or_class, cpu.r[1]);
        uint result = 0;
        ulong ic = cpu.icount;
        if (r == 2)
        {
            Stop s = pump(budget_limit(200000000000ul));
            result = cpu.r[0];
            ic = cpu.icount;
            // Propagate an unexpected stop (unhandled message, fault, ...) to the outer
            // dispatch so the report shows the real cause instead of continuing blindly.
            if (s != Stop.Returned && !exited)
            {
                // ASTRAL_MSGFAULT names the message whose method stopped: the receiver and
                // the first two arguments say which object the game handed it.
                if (Environment.GetEnvironmentVariable("ASTRAL_MSGFAULT") != null)
                    Console.Error.Write($"MSGFAULT {sel} self={self_or_class:x8} a2={msg_a2:x8} a3={msg_a3:x8} pc={cpu.r[15]:x8}\n");
                if (stop_reason.Length == 0) stop_reason = ObjcLocal.objc_stop_text(this, s);
                stop_after_hle = true;
            }
        }
        else if (r == 1 && !exited)
        {
            result = cpu.r[0];
            if (stop_after_hle) { /* propagate */ }
        }
        ObjcLocal.restore_cpu(cpu, saved);
        cpu.icount = ic;
        cpu.r[13] = sp0;
        cpu.r[0] = result;
        return result;
    }

    // ---- file-local helpers of objc.cpp
    private static class ObjcLocal
    {
        public static readonly bool env_clsdbg = Environment.GetEnvironmentVariable("ASTRAL_CLSDBG") != null;
        public static readonly bool env_objcdbg = Environment.GetEnvironmentVariable("ASTRAL_OBJCDBG") != null;
        public static readonly bool env_no_objcload = Environment.GetEnvironmentVariable("ASTRAL_NO_OBJCLOAD") != null;
        public static readonly bool env_allocdbg = Environment.GetEnvironmentVariable("ASTRAL_ALLOCDBG") != null;
        public static readonly bool env_stackret = Environment.GetEnvironmentVariable("ASTRAL_STACKRET") != null;
        public static readonly bool env_imp = Environment.GetEnvironmentVariable("ASTRAL_IMP") != null;
        public static readonly bool env_msgs = Environment.GetEnvironmentVariable("ASTRAL_MSGS") != null;
        public static readonly bool env_seldbg = Environment.GetEnvironmentVariable("ASTRAL_SELDBG") != null;

        public static readonly string sel2_env = Environment.GetEnvironmentVariable("ASTRAL_SELDBG2");
        public static readonly bool sel2 = sel2_env != null;
        public static readonly string sel2_who = sel2_env != null && sel2_env.IndexOf('m') >= 0 ? sel2_env.Substring(sel2_env.IndexOf('m')) : null;
        public static readonly int sel2_start = sel2_who != null && sel2_who.IndexOf('@') >= 0 ? atoi(sel2_who.Substring(sel2_who.IndexOf('@') + 1)) : 5;
        public static int sel2_n = 0;

        public static readonly HashSet<string> msgs_seen = new HashSet<string>();
        public static readonly HashSet<string> stackarg_seen = new HashSet<string>();
        public static int seldbg_dumps = 0;

        public static int atoi(string s)
        {
            int i = 0, v = 0; bool neg = false;
            while (i < s.Length && (s[i] == ' ' || s[i] == '\t')) i++;
            if (i < s.Length && (s[i] == '-' || s[i] == '+')) { neg = s[i] == '-'; i++; }
            while (i < s.Length && s[i] >= '0' && s[i] <= '9') { v = v * 10 + (s[i] - '0'); i++; }
            return neg ? -v : v;
        }

        public static bool view_like(string cls)
        {
            return cls == "UIView" || cls == "UIWindow" || cls == "UIImageView" || cls == "UILabel" ||
                   cls == "UIControl" || cls == "UIButton" || cls == "UIScrollView" || cls == "UIWebView" ||
                   cls == "UIAlertView" || cls == "UIActionSheet" || cls == "UIActivityIndicatorView" ||
                   cls == "UIToolbar" || cls == "UINavigationBar" || cls == "UITabBar";
        }

        // ASTRAL_STACKRET=1 reports a handler that answers with a pointer into the
        // guest's own stack. A caller that keeps such a pointer later writes over the
        // saved registers of the functions below it.
        public static void note_stack_ret(Core c, string name)
        {
            if (!env_stackret) return;
            uint ret = c.cpu.r[0], sp = c.cpu.r[13];
            if (ret >= sp && ret < sp + 0x1000)
                Console.Error.Write($"STACKRET {name} ret=0x{ret:x8} sp=0x{sp:x8}\n");
        }

        // ASTRAL_STACKRET=1 also reports a handler that is handed a pointer into the
        // caller's stack. A handler that keeps such a pointer writes over the saved
        // registers of the frames below it.
        public static void note_stack_args(Core c, string name)
        {
            if (!env_stackret) return;
            uint sp = c.cpu.r[13];
            for (int i = 2; i < 4; i++)
            {
                uint v = c.cpu.r[i];
                if (v < sp || v >= sp + 0x800) continue;
                string k = name + "#" + i;
                if (!stackarg_seen.Add(k)) continue;
                Console.Error.Write($"STACKARG {name} r{i}=0x{v:x8} sp=0x{sp:x8}\n");
            }
        }

        public static string hexs(uint v)
        {
            return $"0x{v:x8}";
        }

        public static string objc_stop_text(Core c, Stop s)
        {
            switch (s)
            {
                case Stop.Limit: return "instruction limit reached in nested call";
                case Stop.Fault:
                    {
                        string sym = c.symbol_near(c.cpu.r[15] & ~1u);
                        return "memory " + (c.mem.fault_write ? "write" : "read") + " fault at " + hexs(c.mem.fault_addr) + ", pc=" + hexs(c.cpu.r[15]) +
                               (sym.Length == 0 ? "" : " in " + sym);
                    }
                case Stop.Undefined: return "unsupported instruction " + hexs(c.cpu.last_insn) + " at pc=" + hexs(c.cpu.r[15] - (c.cpu.thumb ? 2u : 4u));
                case Stop.Swi: return "SWI #" + c.cpu.swi_num + " in nested call";
                case Stop.Trap: return "trap stopped in nested call";
                default: return "stopped in nested call";
            }
        }

        // C++ `Cpu saved = cpu;` copies the struct; in C# the Cpu is a class, so the
        // fields are copied into this snapshot and copied back afterwards.
        public sealed class CpuSnap
        {
            public uint[] r; public bool N, Z, C, V, thumb; public uint tls; public uint[] s; public uint fpscr;
            public ulong icount; public Memory mem; public uint last_insn, trap_index, swi_num;
            public uint[] ring; public uint ringpos; public uint prev_pc; public bool prev_thumb; public string undef_note;
        }

        public static CpuSnap save_cpu(Cpu c)
        {
            return new CpuSnap
            {
                r = (uint[])c.r.Clone(),
                N = c.N, Z = c.Z, C = c.C, V = c.V, thumb = c.thumb,
                tls = c.tls,
                s = c.s != null ? (uint[])c.s.Clone() : null,
                fpscr = c.fpscr,
                icount = c.icount,
                mem = c.mem,
                last_insn = c.last_insn,
                trap_index = c.trap_index,
                swi_num = c.swi_num,
                ring = c.ring != null ? (uint[])c.ring.Clone() : null,
                ringpos = c.ringpos,
                prev_pc = c.prev_pc,
                prev_thumb = c.prev_thumb,
                undef_note = c.undef_note
            };
        }

        public static void restore_cpu(Cpu c, CpuSnap s)
        {
            Array.Copy(s.r, c.r, s.r.Length);
            c.N = s.N; c.Z = s.Z; c.C = s.C; c.V = s.V; c.thumb = s.thumb;
            c.tls = s.tls;
            if (s.s != null) { if (c.s == null || c.s.Length != s.s.Length) c.s = new uint[s.s.Length]; Array.Copy(s.s, c.s, s.s.Length); }
            c.fpscr = s.fpscr;
            c.icount = s.icount;
            c.mem = s.mem;
            c.last_insn = s.last_insn;
            c.trap_index = s.trap_index;
            c.swi_num = s.swi_num;
            if (s.ring != null) { if (c.ring == null || c.ring.Length != s.ring.Length) c.ring = new uint[s.ring.Length]; Array.Copy(s.ring, c.ring, s.ring.Length); }
            c.ringpos = s.ringpos;
            c.prev_pc = s.prev_pc;
            c.prev_thumb = s.prev_thumb;
            c.undef_note = s.undef_note;
        }
    }
}
