// AstralHLE core (C#): HLE for Foundation containers, notifications, touches and CoreGraphics.
// Port of app/src/main/cpp/objc_hle_data.cpp.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AstralHLE;

public partial class Core
{
    // Sends a notification to the observers that asked for it. NAME empty means
    // every observer: a player that reports "finished" without a name.
    public void post_notification(string name, uint obj, bool to_all)
    {
        if (notif_observers.Count == 0) return;
        uint note = obj;
        if (name.Length != 0)
        {
            // A named notification carries its name and the object that posted it.
            note = objc_new_object("NSNotification", 12);
            mem.write32(note + 4, nsstring(name));
            if (obj != 0) mem.write32(note + 8, obj);
        }
        else if (note == 0)
        {
            note = objc_new_object("NSNotification", 12);
        }
        var list = new List<NotifObserver>(notif_observers);   // a callback may add one
        foreach (var o in list)
        {
            if (o.observer == 0 || o.sel.Length == 0) continue;
            if (!to_all && o.name.Length != 0 && o.name != name) continue;
            // An observer that named an object wants that object's notifications only.
            if (o.obj != 0 && o.obj != obj) continue;
            objc_call(o.observer, o.sel, note);
            if (exited) return;
        }
    }

    public void install_objc_hle_data(Fwd F)
    {
        // ---- NSDictionary (values kept host-side, keyed by object address)
        F["NSDictionary|dictionaryWithObjectsAndKeys:"] = (Core c) =>
        {
            uint o = c.objc_new_object("NSDictionary", 8);
            var d = ObjcHleDataLocal.dict_of(c, o);
            d.Clear();
            for (int i = 0; i < 64; i += 2)
            {
                uint v = c.oarg(i), k = c.oarg(i + 1);
                if (v == 0 && k == 0) break;
                if (k != 0) d.Add(new PairU(k, v));
                if (v == 0) break;
            }
            c.ret(o);
        };
        F["NSMutableDictionary|dictionaryWithObjectsAndKeys:"] = F["NSDictionary|dictionaryWithObjectsAndKeys:"];
        F["NSDictionary|dictionaryWithObject:forKey:"] = (Core c) =>
        {
            uint o = c.objc_new_object("NSDictionary", 8);
            ObjcHleDataLocal.dict_of(c, o).Add(new PairU(c.oarg(1), c.oarg(0)));
            c.ret(o);
        };
        F["NSDictionary|init"] = (Core c) => { ObjcHleDataLocal.dict_of(c, c.cpu.r[0]).Clear(); c.ret(c.cpu.r[0]); };
        F["NSDictionary|count"] = (Core c) =>
        {
            c.ret(c.objc_dicts.TryGetValue(c.cpu.r[0], out var it) ? (uint)it.Count : 0u);
        };
        F["NSDictionary|objectForKey:"] = (Core c) =>
        {
            bool has = c.objc_dicts.TryGetValue(c.cpu.r[0], out var it);
            string key = c.nsstring_read(c.oarg(0));
            if (has)
                foreach (var kv in it)
                    if (c.nsstring_read(kv.first) == key) { c.ret(kv.second); return; }
            c.ret(0);
        };
        F["NSMutableDictionary|setObject:forKey:"] = (Core c) =>
        {
            var d = ObjcHleDataLocal.dict_of(c, c.cpu.r[0]);
            string key = c.nsstring_read(c.oarg(1));
            for (int i = 0; i < d.Count; i++)
                if (c.nsstring_read(d[i].first) == key) { d[i] = new PairU(d[i].first, c.oarg(0)); c.ret(0); return; }
            d.Add(new PairU(c.oarg(1), c.oarg(0)));
            c.ret(0);
        };
        F["NSMutableDictionary|removeObjectForKey:"] = (Core c) =>
        {
            if (c.objc_dicts.TryGetValue(c.cpu.r[0], out var it))
            {
                string key = c.nsstring_read(c.oarg(0));
                it.RemoveAll(kv => c.nsstring_read(kv.first) == key);
            }
            c.ret(0);
        };

        // ---- NSArray
        F["NSArray|count"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
        F["NSArray|objectAtIndex:"] = (Core c) =>
        {
            uint self = c.cpu.r[0], i = c.oarg(0), n = c.mem.read32(self + 4);
            c.ret(i < n ? c.mem.read32(c.mem.read32(self + 8) + i * 4) : 0);
        };
        F["NSArray|containsObject:"] = (Core c) =>
        {
            uint self = c.cpu.r[0], want = c.oarg(0), n = c.mem.read32(self + 4), d = c.mem.read32(self + 8);
            for (uint i = 0; i < n && d != 0; i++) if (c.mem.read32(d + i * 4) == want) { c.ret(1); return; }
            c.ret(0);
        };
        F["NSArray|lastObject"] = (Core c) => { uint n = c.mem.read32(c.cpu.r[0] + 4); c.ret(n != 0 ? c.mem.read32(c.mem.read32(c.cpu.r[0] + 8) + (n - 1) * 4) : 0); };
        F["NSArray|firstObject"] = F["NSArray|lastObject"];
        F["NSMutableArray|addObject:"] = (Core c) => { c.nsarray_append(c.cpu.r[0], c.oarg(0)); c.ret(0); };
        F["NSArray|addObject:"] = F["NSMutableArray|addObject:"];
        F["NSMutableArray|arrayWithCapacity:"] = (Core c) => { c.ret(c.nsarray(new List<uint>())); };
        F["NSMutableArray|arrayWithArray:"] = (Core c) =>
        {
            uint a = c.oarg(0), n = a != 0 ? c.mem.read32(a + 4) : 0, d = a != 0 ? c.mem.read32(a + 8) : 0;
            var v = new List<uint>();
            for (uint i = 0; i < n && d != 0; i++) v.Add(c.mem.read32(d + i * 4));
            c.ret(c.nsarray(v));
        };
        F["NSMutableArray|array"] = F["NSMutableArray|arrayWithCapacity:"];
        F["NSArray|arrayWithObjects:"] = (Core c) =>
        {
            // nil-terminated list of objects starting at the first argument
            var v = new List<uint>();
            for (int i = 0; i < 64; i++) { uint o = c.oarg(i); if (o == 0) break; v.Add(o); }
            c.ret(c.nsarray(v));
        };
        F["NSMutableDictionary|dictionaryWithCapacity:"] = (Core c) =>
        {
            uint o = c.objc_new_object("NSMutableDictionary", 8);
            ObjcHleDataLocal.dict_of(c, o).Clear();
            c.ret(o);
        };
        F["NSMutableDictionary|dictionary"] = F["NSMutableDictionary|dictionaryWithCapacity:"];
        // ---- sets. Games only use them as containers, so the array layout holds
        // them and the set selectors work on that.
        HleFn set_empty = (Core c) => { c.ret(c.nsarray(new List<uint>())); };
        F["NSSet|set"] = F["NSMutableSet|set"] = set_empty;
        HleFn set_with_array = (Core c) =>
        {
            uint a = c.oarg(0), n = a != 0 ? c.mem.read32(a + 4) : 0, d = a != 0 ? c.mem.read32(a + 8) : 0;
            var v = new List<uint>();
            for (uint i = 0; i < n && d != 0; i++) v.Add(c.mem.read32(d + i * 4));
            c.ret(c.nsarray(v));
        };
        F["NSSet|setWithArray:"] = F["NSMutableSet|setWithArray:"] = set_with_array;
        F["NSSet|setWithObjects:"] = F["NSArray|arrayWithObjects:"];
        F["NSSet|addObject:"] = F["NSMutableArray|addObject:"];
        F["NSSet|count"] = F["NSArray|count"];
        F["NSMutableArray|count"] = F["NSArray|count"];
        F["NSMutableDictionary|objectForKey:"] = F["NSDictionary|objectForKey:"];
        F["NSMutableDictionary|count"] = F["NSDictionary|count"];
        F["NSArray|array"] = F["NSMutableArray|array"];
        F["NSDictionary|dictionaryWithObjects:forKeys:"] = (Core c) =>
        {
            // Two nil-terminated lists: values first, then their keys.
            uint[] vals = new uint[64], keys = new uint[64];
            int nv = 0, nk = 0;
            for (int i = 0; i < 64; i++) { uint v = c.oarg(i); if (v == 0) break; vals[nv++] = v; }
            for (int i = 0; i < 64; i++) { uint k = c.oarg(nv + i); if (k == 0) break; keys[nk++] = k; }
            uint o = c.objc_new_object("NSDictionary", 8);
            var d = ObjcHleDataLocal.dict_of(c, o);
            d.Clear();
            for (int i = 0; i < nv && i < nk; i++) d.Add(new PairU(keys[i], vals[i]));
            c.ret(o);
        };
        HleFn set_self = (Core c) => { c.ret(c.cpu.r[0]); };
        F["NSSet|allObjects"] = F["NSSet|array"] = set_self;
        F["NSSet|anyObject"] = F["NSArray|lastObject"];
        F["NSSet|removeObject:"] = (Core c) =>
        {
            uint self = c.cpu.r[0], n = c.mem.read32(self + 4), d = c.mem.read32(self + 8), want = c.oarg(0);
            uint k = 0;
            for (uint i = 0; i < n; i++)
            {
                uint v = c.mem.read32(d + i * 4);
                if (v != want) c.mem.write32(d + k++ * 4, v);
            }
            c.mem.write32(self + 4, k);
            c.ret(0);
        };
        F["NSSet|removeAllObjects"] = F["NSMutableArray|removeAllObjects"];
        HleFn set_member = (Core c) =>
        {
            uint self = c.cpu.r[0], n = c.mem.read32(self + 4), d = c.mem.read32(self + 8), want = c.oarg(0);
            for (uint i = 0; i < n; i++) if (c.mem.read32(d + i * 4) == want) { c.ret(want); return; }
            c.ret(0);
        };
        F["NSSet|member:"] = F["NSSet|containsObject:"] = set_member;
        // StoreKit: no purchases are possible here, so the queue is an empty stand-in.
        F["SKPaymentQueue|defaultQueue"] = (Core c) => { c.ret(c.objc_new_object("SKPaymentQueue", 8)); };
        F["SKPaymentQueue|addTransactionObserver:"] = (Core c) => { c.ret(0); };
        F["NSDate|date"] = (Core c) => { c.ret(c.objc_new_object("NSDate", 16)); };
        F["NSDate|timeIntervalSince1970"] = (Core c) => { c.ret((uint)c.emu_time); };
        F["NSURL|URLWithString:"] = (Core c) =>
        {
            uint o = c.objc_new_object("NSURL", 12);
            c.mem.write32(o + 8, c.oarg(0));
            c.ret(o);
        };
        F["NSURL|absoluteString"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 8)); };
        F["NSURLCache|sharedURLCache"] = (Core c) =>
        {
            if (c.ns_shared_generic == 0) c.ns_shared_generic = c.objc_new_object("NSURLCache", 8);
            c.ret(c.ns_shared_generic);
        };
        F["NSHTTPCookieStorage|sharedHTTPCookieStorage"] = F["NSURLCache|sharedURLCache"];
        F["NSURLCache|setMemoryCapacity:"] = (Core c) => { c.ret(0); };
        F["NSURLCache|setDiskCapacity:"] = (Core c) => { c.ret(0); };
        F["NSURLCache|cookiesForURL:"] = (Core c) => { c.ret(0); };
        // No keyed archive is read here, so the game starts with its defaults.
        F["NSKeyedUnarchiver|unarchiveObjectWithFile:"] = (Core c) => { c.ret(0); };
        F["NSMutableArray|removeAllObjects"] = (Core c) => { c.mem.write32(c.cpu.r[0] + 4, 0); c.ret(0); };
        F["NSArray|removeAllObjects"] = F["NSMutableArray|removeAllObjects"];
        // A path is split into parts and the file name is dropped from the end.
        F["NSMutableArray|removeLastObject"] = (Core c) =>
        {
            uint self = c.cpu.r[0], n = c.mem.read32(self + 4);
            if (n != 0) c.mem.write32(self + 4, n - 1);
            c.ret(0);
        };
        F["NSArray|removeLastObject"] = F["NSMutableArray|removeLastObject"];

        // ---- NSNotificationCenter / NSFileManager / UIDevice / UIAccelerometer
        F["NSNotificationCenter|defaultCenter"] = (Core c) =>
        {
            if (c.ns_notif_center == 0) c.ns_notif_center = c.objc_new_object("NSNotificationCenter", 8);
            c.ret(c.ns_notif_center);
        };
        F["NSNotificationCenter|addObserver:selector:name:object:"] = (Core c) =>
        {
            var o = new NotifObserver();
            o.observer = c.oarg(0);
            o.sel = c.mem.cstring(c.oarg(1), 200);   // a SEL is its name in guest memory
            o.name = c.nsstring_read(c.oarg(2));
            o.obj = c.oarg(3);
            if (o.observer != 0 && o.sel.Length != 0) c.notif_observers.Add(o);
            if (ObjcHleDataLocal.env("ASTRAL_NOTIFDBG"))
                Console.Error.Write($"NOTIF add obs={o.observer:x8} sel={o.sel} name='{o.name}' obj={o.obj:x8}\n");
            c.ret(0);
        };
        F["NSNotification|name"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
        F["NSNotification|object"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 8)); };
        F["NSNotification|userInfo"] = (Core c) => { c.ret(0); };
        // Removal must really drop the entry. A class that re-registers itself, as
        // MovieMgr does for each movie, otherwise gets one callback per registration
        // and sets itself up twice.
        F["NSNotificationCenter|removeObserver:"] = (Core c) =>
        {
            uint observer = c.oarg(0);
            c.notif_observers.RemoveAll(o => o.observer == observer);
            c.ret(0);
        };
        F["NSNotificationCenter|removeObserver:name:object:"] = (Core c) =>
        {
            uint observer = c.oarg(0), name_obj = c.oarg(1), obj = c.oarg(2);
            string name = name_obj != 0 ? c.nsstring_read(name_obj) : "";
            c.notif_observers.RemoveAll(o =>
            {
                if (o.observer != observer) return false;
                if (name.Length != 0 && o.name != name) return false;
                if (obj != 0 && o.obj != obj) return false;
                return true;
            });
            c.ret(0);
        };
        F["NSNotificationCenter|postNotification:"] = (Core c) => { c.ret(0); };
        F["NSNotificationCenter|postNotificationName:object:"] = (Core c) =>
        {
            c.post_notification(c.nsstring_read(c.oarg(0)), c.oarg(1), false);
            c.ret(0);
        };
        F["NSNotificationCenter|postNotification:"] = (Core c) =>
        {
            c.post_notification("", c.arg(0), true);
            c.ret(0);
        };
        // ---- NSURL: a path the game passes to a movie player or a file loader
        HleFn file_url_with_path = (Core c) =>
        {
            string path = c.nsstring_read(c.oarg(0));
            uint u = c.objc_new_object("NSURL", 12);
            c.mem.write32(u + 4, c.nsstring(path));
            c.url_paths[u] = path;   // the path as text, for the code that opens the file
            c.ret(u);
        };
        F["NSURL|fileURLWithPath:"] = file_url_with_path;
        F["NSURL|fileURLWithPath:isDirectory:"] = file_url_with_path;
        F["NSURL|URLWithString:"] = file_url_with_path;
        F["NSURL|path"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
        F["NSURL|absoluteString"] = F["NSURL|path"];
        F["NSURL|relativePath"] = F["NSURL|path"];
        // ---- MPMoviePlayerController: no video decoder here, so play answers at
        // once with the notification the game waits for. The intro movie then ends
        // and the game goes on to its menu.
        F["MPMoviePlayerController|alloc"] = (Core c) => { c.ret(c.objc_new_object("MPMoviePlayerController", 16)); };
        foreach (var n in new[] { "MPMoviePlayerController|init", "MPMoviePlayerController|initWithContentURL:",
                                  "MPMoviePlayerController|initWithContentURL:error:" })
            F[n] = (Core c) => { c.ret(c.arg(0)); };
        foreach (var n in new[] { "MPMoviePlayerController|setContentURL:", "MPMoviePlayerController|setMovieControlMode:",
                                  "MPMoviePlayerController|setScalingMode:", "MPMoviePlayerController|setShouldAutoplay:",
                                  "MPMoviePlayerController|setFullscreen:", "MPMoviePlayerController|setFullscreen:animated:",
                                  "MPMoviePlayerController|prepareToPlay", "MPMoviePlayerController|stop",
                                  "MPMoviePlayerController|pause", "MPMoviePlayerController|setControlStyle:",
                                  "MPMoviePlayerController|setUseApplicationAudioSession:", "MPMoviePlayerController|setCurrentPlaybackTime:" })
            F[n] = (Core c) => { c.ret(0); };
        F["MPMoviePlayerController|view"] = (Core c) => { c.ret(c.objc_new_object("UIView", 32)); };
        // A real player sends the preload notice when the file is ready. MovieMgr
        // waits for it before it calls play, so send it a few frames after the load.
        F["MPMoviePlayerController|initWithContentURL:"] = (Core c) =>
        {
            uint self = c.cpu.r[0];
            c.mem.write32(self + 4, c.oarg(0));   // -contentURL answers with this later
            c.pending_notifs.Add(new PendingNotif { frame = (int)c.frames_run + 2, name = "MPMoviePlayerContentPreloadDidFinishNotification", to_all = false, obj = self });
            c.pending_notifs.Add(new PendingNotif { frame = (int)c.frames_run + 2, name = "MPMoviePlayerLoadStateDidChangeNotification", to_all = false, obj = self });
            c.ret(self);
        };
        F["MPMoviePlayerController|contentURL"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 4)); };
        F["MPMoviePlayerController|play"] = (Core c) =>
        {
            // Report the finish a few frames later, the way the player would.
            c.pending_notifs.Add(new PendingNotif { frame = (int)c.frames_run + 8, name = "MPMoviePlayerPlaybackDidFinishNotification", to_all = false, obj = c.cpu.r[0] });
            c.ret(0);
        };
        F["NSFileManager|defaultManager"] = (Core c) =>
        {
            if (c.ns_file_mgr == 0) c.ns_file_mgr = c.objc_new_object("NSFileManager", 8);
            c.ret(c.ns_file_mgr);
        };
        F["NSFileManager|fileExistsAtPath:"] = (Core c) =>
        {
            string p = c.nsstring_read(c.oarg(0));
            string hp = c.host_path(p);
            // A directory exists too, and opening one in a C++ stream throws.
            string full = hp.Length == 0 ? p : hp;
            c.ret((File.Exists(full) || Directory.Exists(full)) ? 1u : 0u);
        };
        F["NSFileManager|fileExistsAtPath:isDirectory:"] = (Core c) =>
        {
            string p = c.nsstring_read(c.oarg(0));
            string hp = c.host_path(p);
            string full = hp.Length == 0 ? p : hp;
            bool ok = File.Exists(full) || Directory.Exists(full);
            bool isdir = ok && Directory.Exists(full);
            uint outObj = c.oarg(1);
            if (outObj != 0) c.mem.write32(outObj, isdir ? 1u : 0u);
            if (ObjcHleDataLocal.env("ASTRAL_SELDBG")) Console.Error.Write($"fileExists '{p}' host='{hp}' -> {(ok ? 1 : 0)}\n");
            c.ret(ok ? 1u : 0u);
        };
        F["NSFileManager|removeFileAtPath:handler:"] = (Core c) => { c.ret(1); };
        F["NSFileManager|removeItemAtPath:error:"] = (Core c) =>
        {
            string p = c.nsstring_read(c.oarg(0));
            string hp = c.host_path(p);
            string full = hp.Length == 0 ? p : hp;
            bool ok = false;
            try
            {
                if (Directory.Exists(full)) { Directory.Delete(full, false); ok = true; }
                else if (File.Exists(full)) { File.Delete(full); ok = true; }
            }
            catch { ok = false; }
            c.ret(ok ? 1u : 0u);
        };
        // A theme is a zip in the bundle: the SDK makes a local copy of its files
        // before it reads them, so directory work must go to the host.
        F["NSFileManager|createDirectoryAtPath:withIntermediateDirectories:attributes:error:"] = (Core c) =>
        {
            string p = c.nsstring_read(c.oarg(0));
            string hp = c.host_path(p);
            for (int i = 0; i <= hp.Length; i++)
            {
                if (i == hp.Length || hp[i] == '/')
                {
                    string cur = hp.Substring(0, i);
                    if (cur.Length != 0)
                    {
                        try { Directory.CreateDirectory(cur); } catch { }
                    }
                }
            }
            c.ret(1);
        };
        F["NSFileManager|contentsOfDirectoryAtPath:error:"] = (Core c) =>
        {
            string p = c.nsstring_read(c.oarg(0));
            string hp = c.host_path(p);
            var names = new List<uint>();
            string full = hp.Length == 0 ? p : hp;
            try
            {
                if (Directory.Exists(full))
                {
                    foreach (string entry in Directory.GetFileSystemEntries(full))
                    {
                        string n = Path.GetFileName(entry);
                        if (n == "." || n == "..") continue;
                        names.Add(c.nsstring(n));
                    }
                }
            }
            catch { }
            c.ret(c.nsarray(names));
        };
        // ---- touch event plumbing (synthetic touches injected by the run loop)
        uint touch_set = 0, touch_ui = 0;      // NSSet and UITouch objects
        F["NSSet|count"] = (Core c) => { c.ret(1); };
        F["NSSet|anyObject"] = (Core c) => { c.ret(c.touch_ui_obj); };
        F["NSSet|allObjects"] = (Core c) => { c.ret(c.arg(0)); };
        F["NSSet|objectEnumerator"] = (Core c) => { c.ret(c.touch_set_obj); };
        F["NSSet|member:"] = (Core c) => { c.ret(c.touch_ui_obj); };
        F["UITouch|locationInView:"] = (Core c) =>
        {
            if (c.objc_stret_dest != 0)
            {
                c.mem.write32(c.objc_stret_dest, c.float_to_bits(c.touch_x));
                c.mem.write32(c.objc_stret_dest + 4, c.float_to_bits(c.touch_y));
            }
            else
            {
                c.cpu.r[0] = c.float_to_bits(c.touch_x);
                c.cpu.r[1] = c.float_to_bits(c.touch_y);
            }
        };
        // The same CGPoint shape as -locationInView:, with the previous sample.
        F["UITouch|previousLocationInView:"] = (Core c) =>
        {
            if (c.objc_stret_dest != 0)
            {
                c.mem.write32(c.objc_stret_dest, c.float_to_bits(c.touch_prev_x));
                c.mem.write32(c.objc_stret_dest + 4, c.float_to_bits(c.touch_prev_y));
            }
            else
            {
                c.cpu.r[0] = c.float_to_bits(c.touch_prev_x);
                c.cpu.r[1] = c.float_to_bits(c.touch_prev_y);
            }
        };
        F["UITouch|tapCount"] = (Core c) => { c.ret(c.touch_tap_count); };
        F["UITouch|view"] = (Core c) => { c.ret(c.touch_view != 0 ? c.touch_view : c.ui_delegate); };
        // UIKit measures the timestamp in seconds since boot. The emulated clock has
        // the same meaning, so a game that times a press per touch sees it move.
        F["UITouch|timestamp"] = (Core c) => { c.ret(c.float_to_bits((float)c.emu_time)); };
        F["UITouch|phase"] = (Core c) => { c.ret((uint)c.touch_phase); };
        F["UIView|convertPoint:toView:"] = (Core c) =>
        {
            c.cpu.r[0] = c.cpu.r[2];
            c.cpu.r[1] = c.cpu.r[3];
        };
        F["UIView|convertPoint:fromView:"] = F["UIView|convertPoint:toView:"];
        F["UIDevice|currentDevice"] = (Core c) =>
        {
            if (c.ns_device == 0) c.ns_device = c.objc_new_object("UIDevice", 8);
            c.ret(c.ns_device);
        };
        F["UIDevice|systemVersion"] = (Core c) => { c.ret(c.nsstring("2.2.1")); };
        F["UIDevice|model"] = (Core c) => { c.ret(c.nsstring("iPhone")); };
        F["UIDevice|name"] = (Core c) => { c.ret(c.nsstring("iPhone")); };
        // A game keys its settings and save files on this string. One fixed value
        // keeps a save readable on the next run.
        F["UIDevice|uniqueIdentifier"] = (Core c) => { c.ret(c.nsstring("ASTRALHLE-0000-0000-0000-000000000001")); };
        F["UIDevice|orientation"] = (Core c) => { c.ret(0); };
        foreach (var n in new[] { "UIDevice|beginGeneratingDeviceOrientationNotifications", "UIDevice|endGeneratingDeviceOrientationNotifications",
                                  "UIDevice|enableDeviceOrientationNotifications", "UIDevice|setOrientation:" })
            F[n] = (Core c) => { c.ret(0); };
        F["UIAccelerometer|sharedAccelerometer"] = (Core c) =>
        {
            if (c.ns_accelerometer == 0) c.ns_accelerometer = c.objc_new_object("UIAccelerometer", 8);
            c.ret(c.ns_accelerometer);
        };
        F["UIAccelerometer|setUpdateInterval:"] = (Core c) => { c.ret(0); };
        F["UIAccelerometer|setDelegate:"] = (Core c) => { c.ret(0); };

        // ---- NSTimer
        F["NSTimer|scheduledTimerWithTimeInterval:target:selector:userInfo:repeats:"] = (Core c) =>
        {
            // NSTimeInterval is a double: an aligned register pair (r2:r3), so the real
            // arguments start at oarg(2): target, selector, userInfo, repeats.
            uint o = c.objc_new_object("NSTimer", 24);
            c.mem.write32(o + 4, c.oarg(0));
            c.mem.write32(o + 8, c.oarg(2));
            c.mem.write32(o + 12, c.oarg(3));
            c.mem.write32(o + 20, c.oarg(5));
            // The interval is a double: keep both halves so the run loop can wait for it.
            ulong bits = ((ulong)c.oarg(1) << 32) | c.oarg(0);
            double period = BitConverter.UInt64BitsToDouble(bits);
            if (period > 0 && period < 60)
            {
                c.timer_period_[o] = period;
                string b = $"\n[timer] every {period.ToString("F4", CultureInfo.InvariantCulture)} s -> {c.mem.cstring(c.oarg(3), 120)}";
                c.log.Append(b);
            }
            c.ns_timers.Add(o);
            c.ret(o);
        };
        // A stopped timer must leave the run loop. This entry is installed last, so it
        // is the one that runs: the old no-op left two mainLoop timers alive and the
        // game ran at twice its speed.
        F["NSTimer|invalidate"] = (Core c) =>
        {
            uint self = c.cpu.r[0];
            if (self == 0) { c.ret(0); return; }
            c.mem.write32(self + 20, 0);
            c.ns_timers.RemoveAll(x => x == self);
            c.timer_period_.Remove(self);
            c.timer_next_.Remove(self);
            c.ret(0);
        };

        // ---- UIImage / UIFont
        F["UIImage|imageNamed:"] = (Core c) =>
        {
            string name = c.nsstring_read(c.oarg(0));
            string basePath = (c.game_dir.Length == 0 ? c.bundle_dir : c.game_dir) + "/" + name;
            if (ObjcHleDataLocal.env("ASTRAL_TRACE")) c.@out("[dbg] imageNamed name='" + name + "' base='" + basePath + "'\n");
            uint img = c.image_from_file(basePath);
            if (img == 0)
            {
                int dot = name.LastIndexOf('.');
                if (dot < 0) img = c.image_from_file(basePath + ".png");
            }
            if (img == 0) c.@out("UIImage imageNamed: could not load " + name + "\n");
            c.ret(img);
        };
        F["UIImage|imageWithContentsOfFile:"] = (Core c) => { c.ret(c.image_from_file(c.nsstring_read(c.oarg(0)))); };
        F["UIImage|imageOrientation"] = (Core c) => { c.ret(0); };
        F["UIImage|CGImage"] = (Core c) => { c.ret(c.cpu.r[0]); };
        F["UIImage|size"] = (Core c) =>
        {
            // CGSize holds two floats. Writing the pixel counts as integers makes every
            // sprite built from an image zero-sized, so the background never covers the
            // old frame and moving sprites leave trails.
            uint w = c.float_to_bits((float)c.mem.read32(c.cpu.r[0] + 4));
            uint h = c.float_to_bits((float)c.mem.read32(c.cpu.r[0] + 8));
            if (c.objc_stret_dest != 0) { c.mem.write32(c.objc_stret_dest, w); c.mem.write32(c.objc_stret_dest + 4, h); }
            else { c.cpu.r[0] = w; c.cpu.r[1] = h; }
        };
        F["UIFont|systemFontOfSize:"] = (Core c) => { c.ret(c.objc_new_object("UIFont", 8)); };
        F["UIFont|boldSystemFontOfSize:"] = (Core c) => { c.ret(c.objc_new_object("UIFont", 8)); };
        F["UIFont|fontWithName:size:"] = (Core c) => { c.ret(c.objc_new_object("UIFont", 8)); };

        // ---- Core Foundation
        F["_CFRelease"] = (Core c) => { c.ret(0); };
        F["_CFRetain"] = (Core c) => { c.ret(c.arg(0)); };
        F["_CFStringCreateWithCString"] = (Core c) => { c.ret(c.nsstring(c.mem.cstring(c.arg(1), 4096))); };
        F["_CFStringGetCStringPtr"] = (Core c) => { c.ret(c.mem.read32(c.arg(0) + 4)); };
        F["_CFStringGetLength"] = (Core c) => { c.ret((uint)c.nsstring_read(c.arg(0)).Length); };
        HleFn cf_runloop = (Core c) => { c.ret(0x2000); };
        F["_CFRunLoopGetCurrent"] = cf_runloop;
        F["_CFRunLoopGetMain"] = cf_runloop;
        F["_CFURLCreateFromFileSystemRepresentation"] = (Core c) =>
        {
            string path = c.mem.cstring(c.arg(1), c.arg(2) != 0 ? (int)c.arg(2) : 4096);
            uint obj = c.objc_new_object("CFURL", 8);
            c.mem.write32(obj + 4, c.alloc_cstr(path));
            c.url_paths[obj] = path;
            c.ret(obj);
        };
        F["_CFURLGetFileSystemRepresentation"] = (Core c) =>
        {
            uint url = c.arg(0), resolve = c.arg(1), buf = c.arg(2), max = c.arg(3);
            string path = c.nsstring_read(url);
            if ((uint)(path.Length + 1) <= max)
            {
                c.mem.write_bytes(buf, Encoding.Latin1.GetBytes(path));
                c.mem.write8(buf + (uint)path.Length, 0);
                c.ret(1);
            }
            else c.ret(0);
        };
        F["_CFArrayGetCount"] = (Core c) => { c.ret(c.mem.read32(c.arg(0) + 4)); };
        F["_CFArrayGetValueAtIndex"] = (Core c) =>
        {
            uint self = c.arg(0), i = c.arg(1), n = c.mem.read32(self + 4);
            c.ret(i < n ? c.mem.read32(c.mem.read32(self + 8) + i * 4) : 0);
        };
        F["_CFArrayAppendValue"] = (Core c) => { c.nsarray_append(c.arg(0), c.arg(1)); c.ret(0); };
        F["_CFArrayRemoveValueAtIndex"] = (Core c) =>
        {
            uint self = c.arg(0), idx = c.arg(1), n = c.mem.read32(self + 4), buf = c.mem.read32(self + 8);
            if (idx < n)
            {
                for (uint i = idx; i + 1 < n; i++) c.mem.write32(buf + i * 4, c.mem.read32(buf + (i + 1) * 4));
                c.mem.write32(self + 4, n - 1);
            }
            c.ret(0);
        };
        F["_CFArrayRemoveAllValues"] = (Core c) => { c.mem.write32(c.arg(0) + 4, 0); c.ret(0); };
        F["_CFArraySetValueAtIndex"] = (Core c) =>
        {
            uint self = c.arg(0), idx = c.arg(1), buf = c.mem.read32(self + 8);
            if (idx < c.mem.read32(self + 4)) c.mem.write32(buf + idx * 4, c.arg(2));
            c.ret(0);
        };
        F["_CFArrayCreateMutable"] = (Core c) => { c.ret(c.nsarray(new List<uint>())); };

        // ---- NSUserDefaults: small key/value store in the game's sandbox, so the
        // settings a game writes are still there on the next run. One line per key:
        // <type><key> TAB <text value>.
        HleFn defaults_standard = (Core c) =>
        {
            if (c.ns_defaults_obj == 0) c.ns_defaults_obj = c.objc_new_object("NSUserDefaults", 8);
            c.ret(c.ns_defaults_obj);
        };
        F["NSUserDefaults|standardUserDefaults"] = defaults_standard;
        F["NSUserDefaults|alloc"] = (Core c) => { c.ret(c.objc_new_object("NSUserDefaults", 8)); };
        F["NSUserDefaults|init"] = (Core c) => { c.ret(c.arg(0)); };
        F["NSUserDefaults|setInteger:forKey:"] = (Core c) =>
        {
            ObjcHleDataLocal.defaults_put(c, "i" + c.nsstring_read(c.oarg(1)), ((int)c.oarg(0)).ToString());
            c.ret(0);
        };
        F["NSUserDefaults|setBool:forKey:"] = (Core c) =>
        {
            ObjcHleDataLocal.defaults_put(c, "b" + c.nsstring_read(c.oarg(1)), c.oarg(0) != 0 ? "1" : "0");
            c.ret(0);
        };
        F["NSUserDefaults|setFloat:forKey:"] = (Core c) =>
        {
            ObjcHleDataLocal.defaults_put(c, "f" + c.nsstring_read(c.oarg(1)), ((int)c.oarg(0)).ToString());
            c.ret(0);
        };
        F["NSUserDefaults|setDouble:forKey:"] = (Core c) =>
        {
            ulong v = (ulong)c.oarg(0) | ((ulong)c.oarg(1) << 32);
            ObjcHleDataLocal.defaults_put(c, "f" + c.nsstring_read(c.oarg(2)), ((long)v).ToString());
            c.ret(0);
        };
        F["NSUserDefaults|setObject:forKey:"] = (Core c) =>
        {
            uint obj = c.oarg(0);
            string key = c.nsstring_read(c.oarg(1));
            string cls = obj != 0 ? c.objc_class_name_at(c.mem.read32(obj)) : "";
            if (cls == "NSNumber") ObjcHleDataLocal.defaults_put(c, "i" + key, ((int)c.mem.read32(obj + 4)).ToString());
            else ObjcHleDataLocal.defaults_put(c, "s" + key, c.nsstring_read(obj));
            c.ret(0);
        };
        F["NSUserDefaults|stringForKey:"] = (Core c) =>
        {
            string v = ObjcHleDataLocal.defaults_get(c, "s" + c.nsstring_read(c.oarg(0)));
            c.ret(v.Length == 0 ? 0u : c.nsstring(v));
        };
        F["NSUserDefaults|integerForKey:"] = (Core c) =>
        {
            c.ret((uint)ObjcHleDataLocal.c_atoi(ObjcHleDataLocal.defaults_get(c, "i" + c.nsstring_read(c.oarg(0)))));
        };
        F["NSUserDefaults|intForKey:"] = F["NSUserDefaults|integerForKey:"];
        F["NSUserDefaults|boolForKey:"] = (Core c) =>
        {
            c.ret(ObjcHleDataLocal.defaults_get(c, "b" + c.nsstring_read(c.oarg(0))) == "1" ? 1u : 0u);
        };
        F["NSUserDefaults|floatForKey:"] = (Core c) =>
        {
            c.ret((uint)ObjcHleDataLocal.c_atoi(ObjcHleDataLocal.defaults_get(c, "f" + c.nsstring_read(c.oarg(0)))));
        };
        F["NSUserDefaults|doubleForKey:"] = (Core c) =>
        {
            string v = ObjcHleDataLocal.defaults_get(c, "s" + c.nsstring_read(c.oarg(0)));
            ulong d = v.Length == 0 ? 0 : (ulong)ObjcHleDataLocal.c_strtoll(v);
            c.ret((uint)d);
        };
        F["NSUserDefaults|objectForKey:"] = (Core c) =>
        {
            string key = c.nsstring_read(c.oarg(0));
            string v = ObjcHleDataLocal.defaults_get(c, "s" + key);
            if (v.Length != 0) { c.ret(c.nsstring(v)); return; }
            string i = ObjcHleDataLocal.defaults_get(c, "i" + key);
            if (i.Length == 0) { c.ret(0); return; }
            uint o = c.objc_new_object("NSNumber", 8);
            c.mem.write32(o + 4, (uint)ObjcHleDataLocal.c_atoi(i));
            c.ret(o);
        };
        F["NSUserDefaults|removeObjectForKey:"] = (Core c) =>
        {
            string key = c.nsstring_read(c.oarg(0));
            foreach (var t in new[] { "s", "i", "b", "f" }) ObjcHleDataLocal.defaults_erase(c, t + key);
            c.ret(0);
        };
        F["NSUserDefaults|synchronize"] = (Core c) => { ObjcHleDataLocal.defaults_save(c); c.ret(1); };
        F["NSUserDefaults|registerDefaults:"] = (Core c) => { c.ret(0); };

        F["NSUserDefaults|standardUserDefaults"] = defaults_standard;
        F["NSUserDefaults|init"] = (Core c) => { c.ret(c.arg(0)); };
        F["NSUserDefaults|alloc"] = (Core c) => { c.ret(c.objc_new_object("NSUserDefaults", 8)); };
        // ---- CoreGraphics / UIKit drawing
        F["_UIGraphicsPushContext"] = (Core c) => { c.ret(0); };
        F["_UIGraphicsPopContext"] = (Core c) => { c.ret(0); };
        F["_CGColorSpaceCreateDeviceRGB"] = (Core c) => { c.ret(c.objc_new_object("CGColorSpace", 8)); };
        F["_CGColorSpaceRelease"] = (Core c) => { c.ret(0); };
        F["_CGImageGetAlphaInfo"] = (Core c) => { c.ret(1); };   // kCGImageAlphaPremultipliedLast
        F["_CGImageGetColorSpace"] = (Core c) => { c.ret(c.objc_new_object("CGColorSpace", 8)); };
        F["_CGImageGetBytesPerRow"] = (Core c) => { c.ret(c.mem.read32(c.arg(0) + 4) * 4); };
        F["_CGImageGetBitsPerPixel"] = (Core c) => { c.ret(32); };
        F["_CGImageGetBitsPerComponent"] = (Core c) => { c.ret(8); };
        F["_CGImageGetBytesPerComponent"] = (Core c) => { c.ret(c.mem.read32(c.arg(0) + 4) * 4); };
        F["_CGImageIsMask"] = (Core c) => { c.ret(0); };
        F["_CGImageRelease"] = (Core c) => { c.ret(0); };
        F["_CGImageRetain"] = (Core c) => { c.ret(c.arg(0)); };
        F["_CGImageGetWidth"] = (Core c) => { c.ret(c.mem.read32(c.arg(0) + 4)); };
        F["_CGImageGetHeight"] = (Core c) => { c.ret(c.mem.read32(c.arg(0) + 8)); };
        F["_CGContextTranslateCTM"] = (Core c) => { c.ret(0); };
        F["_CGContextScaleCTM"] = (Core c) => { c.ret(0); };
        F["_CGContextConcatCTM"] = (Core c) => { c.ret(0); };
        F["_CGAffineTransformIdentity"] = (Core c) => { uint t = c.objc_new_object("CGAffineTransform", 24); for (int i = 0; i < 6; i++) c.mem.write32(t + (uint)(i * 4), i == 0 || i == 4 ? 0x3f800000u : 0u); c.ret(t); };
        F["_CGAffineTransformIsIdentity"] = (Core c) => { c.ret(1); };
        F["_CGAffineTransformScale"] = (Core c) => { uint t = c.objc_new_object("CGAffineTransform", 24); for (int i = 0; i < 6; i++) c.mem.write32(t + (uint)(i * 4), i == 0 || i == 4 ? c.arg(1) : 0u); c.ret(t); };
        F["_CGContextSetGrayFillColor"] = (Core c) => { c.ret(0); };
        F["_CGColorSpaceCreateDeviceGray"] = (Core c) => { c.ret(c.objc_new_object("CGColorSpace", 8)); };
        F["_CGBitmapContextCreate"] = (Core c) =>
        {
            // data, width, height, bitsPerComponent, bytesPerRow, colorSpace, bitmapInfo
            // Use the caller's buffer when it passes one: the guest later uploads that
            // same buffer to GL, so drawing into a private one leaves the texture blank.
            uint w = c.arg(1), h = c.arg(2), bpr = c.arg(4), data = c.arg(0);
            uint o = c.objc_new_object("CGContext", 20);
            uint buf = data != 0 ? data : c.guest_alloc(bpr * h);
            c.mem.write32(o + 4, buf); c.mem.write32(o + 8, w); c.mem.write32(o + 12, h); c.mem.write32(o + 16, bpr);
            c.ret(o);
        };
        F["_CGContextDrawImage"] = (Core c) =>
        {
            uint ctx = c.arg(0);
            // This ABI passes the CGRect words around r3/sp+0 and the image pointer at sp+4.
            uint img = c.arg(5);
            if (img == 0) { c.ret(0); return; }
            uint data = c.mem.read32(ctx + 4), bpr = c.mem.read32(ctx + 16);
            if (data == 0 || bpr == 0) { c.ret(0); return; }
            uint w = c.mem.read32(img + 4), h = c.mem.read32(img + 8), src = c.mem.read32(img + 12);
            if (w == 0 || h == 0 || src == 0) { c.ret(0); return; }
            for (uint y = 0; y < h; y++)
                for (uint x = 0; x < w && x < bpr / 4; x++)
                    c.mem.write32(data + y * bpr + x * 4, c.mem.read32(src + (y * w + x) * 4));
            c.ret(0);
        };
        F["_CGContextSetRGBFillColor"] = (Core c) => { c.ret(0); };
        F["_CGContextSetRGBStrokeColor"] = (Core c) => { c.ret(0); };
        F["_CGContextFillRect"] = (Core c) => { c.ret(0); };
        F["_CGContextClearRect"] = (Core c) => { c.ret(0); };
        F["_CGContextRelease"] = (Core c) => { c.ret(0); };
        F["_CGDataProviderCreateWithData"] = (Core c) => { c.ret(c.objc_new_object("CGDataProvider", 12)); };
        F["_CGImageCreate"] = (Core c) =>
        {
            uint obj = c.objc_new_object("UIImage", 16);
            c.mem.write32(obj + 4, c.arg(0));
            c.mem.write32(obj + 8, c.arg(1));
            c.mem.write32(obj + 12, c.arg(9));
            c.ret(obj);
        };

        // ---- NSXMLParser. A game's resource loader reads its XML files here. The
        // parser keeps the bytes at +4, their length at +8 and the delegate at +12.
        // -parse reads the document and calls the delegate the same way iOS does.
        F["NSXMLParser|initWithData:"] = (Core c) =>
        {
            uint self = c.cpu.r[0], data = c.oarg(0);
            if (ObjcHleDataLocal.env("ASTRAL_XMLDBG"))
            {
                uint dw0 = data != 0 ? c.mem.read32(data) : 0u;
                uint dw1 = data != 0 ? c.mem.read32(data + 4) : 0u;
                uint dw2 = data != 0 ? c.mem.read32(data + 8) : 0u;
                Console.Error.Write($"XML initWithData: parser=0x{self:x8} data=0x{data:x8} dw={dw0:x8} {dw1:x8} {dw2:x8}\n");
            }
            c.mem.write32(self + 4, data != 0 ? c.mem.read32(data + 8) : 0);
            c.mem.write32(self + 8, data != 0 ? c.mem.read32(data + 4) : 0);
            c.mem.write32(self + 12, 0);
            c.ret(self);
        };
        F["NSXMLParser|initWithContentsOfURL:"] = (Core c) =>
        {
            uint self = c.cpu.r[0];
            c.mem.write32(self + 4, 0); c.mem.write32(self + 8, 0); c.mem.write32(self + 12, 0);
            c.ret(self);
        };
        F["NSXMLParser|initWithStream:"] = F["NSXMLParser|initWithContentsOfURL:"];
        F["NSXMLParser|setDelegate:"] = (Core c) => { c.mem.write32(c.cpu.r[0] + 12, c.oarg(0)); c.ret(0); };
        F["NSXMLParser|setShouldProcessNamespaces:"] = (Core c) => { c.ret(0); };
        F["NSXMLParser|setShouldReportNamespacePrefixes:"] = (Core c) => { c.ret(0); };
        F["NSXMLParser|setShouldResolveExternalEntities:"] = (Core c) => { c.ret(0); };
        F["NSXMLParser|parse"] = (Core c) =>
        {
            uint self = c.cpu.r[0];
            uint buf = c.mem.read32(self + 4), len = c.mem.read32(self + 8), del = c.mem.read32(self + 12);
            string doc = "";
            if (buf != 0 && len != 0)
            {
                byte[] b = new byte[len];
                c.mem.read_bytes(buf, b, (int)len);
                doc = Encoding.Latin1.GetString(b);
            }
            string class_of(uint o)
            {
                string s = c.objc_class_name_at(c.mem.read32(o));
                if (s.Length == 0) { if (c.objc_obj_class.TryGetValue(o, out var cl)) s = cl; }
                return s;
            }
            string dcls = del != 0 ? class_of(del) : "";
            bool answers(string sel) { return dcls.Length != 0 && c.objc_responds_to(dcls, sel); }
            // iOS has an old and a new set of delegate methods: use the one the game has.
            bool start4 = answers("parser:didStartElement:namespaceURI:qualifiedName:attributes:");
            bool start2 = !start4 && answers("parser:didStartElement:attributes:");
            bool end3 = answers("parser:didEndElement:namespaceURI:qualifiedName:");
            bool end1 = !end3 && answers("parser:didEndElement:");
            bool chars = answers("parser:foundCharacters:");
            // A delegate gets one call before the first element and one after the last:
            // a document object often starts and closes its node tree there.
            bool doc_start = answers("parserDidStartDocument:");
            bool doc_end = answers("parserDidEndDocument:");
            bool xmldbg = ObjcHleDataLocal.env("ASTRAL_XMLDBG");
            if (xmldbg)
            {
                int i4 = start4 ? 1 : 0, i2 = start2 ? 1 : 0, i3 = end3 ? 1 : 0, i1 = end1 ? 1 : 0, ich = chars ? 1 : 0;
                Console.Error.Write($"XML delegate={dcls} start4={i4} start2={i2} end3={i3} end1={i1} chars={ich} doc={doc.Length} bytes\n");
            }
            void text_node(ref string t)
            {
                if (t.Length == 0) return;
                string s = ObjcHleDataLocal.xml_unescape(t);
                t = "";
                // The parser itself is the first argument of every delegate method.
                if (chars && ObjcHleDataLocal.find_first_not_of_ws(s) >= 0)
                    c.objc_call(del, "parser:foundCharacters:", self, c.nsstring(s));
            }
            if (doc_start) c.objc_call(del, "parserDidStartDocument:", self);
            int i = 0, n = doc.Length;
            string text = "";
            while (i < n)
            {
                if (doc[i] != '<') { text += doc[i++]; continue; }
                if (ObjcHleDataLocal.starts(doc, i, "<!--")) { int e0 = doc.IndexOf("-->", i, StringComparison.Ordinal); i = e0 < 0 ? n : e0 + 3; continue; }
                if (ObjcHleDataLocal.starts(doc, i, "<![CDATA["))
                {
                    int e0 = doc.IndexOf("]]>", i, StringComparison.Ordinal);
                    if (e0 < 0) e0 = n;
                    text += doc.Substring(i + 9, e0 - i - 9);
                    i = e0 == n ? n : e0 + 3;
                    continue;
                }
                if (ObjcHleDataLocal.starts(doc, i, "<?") || ObjcHleDataLocal.starts(doc, i, "<!")) { int e0 = doc.IndexOf('>', i); i = e0 < 0 ? n : e0 + 1; continue; }
                text_node(ref text);
                bool closing = i + 1 < n && doc[i + 1] == '/';
                int e = i + 1;
                bool quote = false;
                for (; e < n; e++)
                {
                    char ch = doc[e];
                    if (ch == '"' || ch == '\'') quote = !quote;
                    else if (ch == '>' && !quote) break;
                }
                string tag = doc.Substring(i + 1, (e < n ? e : n) - i - 1);
                if (closing && tag.Length > 0 && tag[0] == '/') tag = tag.Substring(1);
                bool selfclose = tag.Length > 0 && tag[tag.Length - 1] == '/';
                if (selfclose) tag = tag.Substring(0, tag.Length - 1);
                int k = 0;
                while (k < tag.Length && !ObjcHleDataLocal.is_space(tag[k])) k++;
                string name = ObjcHleDataLocal.xml_unescape(tag.Substring(0, k));
                var attrs = new List<ObjcHleDataLocal.StrPair>();
                if (!closing)
                {
                    int a = k;
                    while (a < tag.Length)
                    {
                        while (a < tag.Length && ObjcHleDataLocal.is_space(tag[a])) a++;
                        int ns = a;
                        while (a < tag.Length && tag[a] != '=' && !ObjcHleDataLocal.is_space(tag[a])) a++;
                        string an = tag.Substring(ns, a - ns);
                        while (a < tag.Length && (ObjcHleDataLocal.is_space(tag[a]) || tag[a] == '=')) a++;
                        if (an.Length == 0) break;
                        string av = "";
                        if (a < tag.Length && (tag[a] == '"' || tag[a] == '\''))
                        {
                            char q = tag[a++];
                            int vs = a;
                            while (a < tag.Length && tag[a] != q) a++;
                            av = tag.Substring(vs, a - vs);
                            if (a < tag.Length) a++;
                        }
                        attrs.Add(new ObjcHleDataLocal.StrPair(an, ObjcHleDataLocal.xml_unescape(av)));
                    }
                }
                if (xmldbg && name.Length != 0)
                {
                    string sl = closing ? "/" : "";
                    string sc = selfclose ? "/" : "";
                    Console.Error.Write($"XML {sl}{sc} <{name}>\n");
                }
                if (!closing && name.Length != 0)
                {
                    uint dict = c.objc_new_object("NSDictionary", 8);
                    var d = ObjcHleDataLocal.dict_of(c, dict);
                    d.Clear();
                    foreach (var kv in attrs) d.Add(new PairU(c.nsstring(kv.first), c.nsstring(kv.second)));
                    uint nm = c.nsstring(name);
                    if (xmldbg)
                    {
                        uint isaNm = c.mem.read32(nm), cstrNm = c.mem.read32(nm + 4), dictIsa = c.mem.read32(dict);
                        uint nscls = c.objc_class_addr("NSString");
                        Console.Error.Write($"XML name obj=0x{nm:x8} isa=0x{isaNm:x8} cstr=0x{cstrNm:x8} dict=0x{dict:x8} disa=0x{dictIsa:x8} nscls=0x{nscls:x8}\n");
                    }
                    if (start4) c.objc_call(del, "parser:didStartElement:namespaceURI:qualifiedName:attributes:", self, nm, 0u, 0u, dict);
                    else if (start2) c.objc_call(del, "parser:didStartElement:attributes:", self, nm, dict);
                }
                if ((selfclose || closing) && name.Length != 0)
                {
                    if (end3) c.objc_call(del, "parser:didEndElement:namespaceURI:qualifiedName:", self, c.nsstring(name), 0u, 0u);
                    else if (end1) c.objc_call(del, "parser:didEndElement:", self, c.nsstring(name));
                }
                if (c.exited) break;
                i = (e < n) ? e + 1 : n;
            }
            if (!c.exited) text_node(ref text);
            if (!c.exited && doc_end) c.objc_call(del, "parserDidEndDocument:", self);
            c.ret(1);
        };

        // ---- libxml2. JellyCar reads and writes its scenes, fonts and settings here.
        F["_xmlReadFile"] = (Core c) =>
        {
            string path = c.mem.cstring(c.arg(0), 512);
            // Some programs hand over an NSString instead of a C string.
            if (path.Length == 0 && c.arg(0) != 0 && c.objc_class_name_at(c.mem.read32(c.arg(0))) == "NSString")
                path = c.nsstring_read(c.arg(0));
            if (ObjcHleDataLocal.env("ASTRAL_XMLDBG"))
                Console.Error.Write($"XML readFile arg=0x{c.arg(0):x8} caller={c.symbol_near(c.cpu.r[14])} path='{path}'\n");
            ObjcHleDataLocal.XmlDom d = ObjcHleDataLocal.xml_load_file(c, path);
            uint doc = 0;
            if (d != null) doc = ObjcHleDataLocal.xml_doc_new(c, d);
            if (ObjcHleDataLocal.env("ASTRAL_XMLDBG"))
            {
                int elements = d != null ? d.n.Count : 0;
                string rootName = d != null && d.root >= 0 ? d.n[d.root].name : "-";
                Console.Error.Write($"XML readFile '{path}' -> doc=0x{doc:x8} elements={elements} root={rootName}\n");
            }
            c.ret(doc);
        };
        F["_xmlReadMemory"] = (Core c) =>
        {
            uint buf = c.arg(0), len = c.arg(1);
            string text = "";
            if (buf != 0 && len != 0)
            {
                byte[] b = new byte[len];
                c.mem.read_bytes(buf, b, (int)len);
                text = Encoding.Latin1.GetString(b);
            }
            var p = new ObjcHleDataLocal.XmlParser(text);
            uint doc = 0;
            if (p.parse()) doc = ObjcHleDataLocal.xml_doc_new(c, p.d);
            if (ObjcHleDataLocal.env("ASTRAL_XMLDBG")) Console.Error.Write($"XML readMemory {len} bytes -> doc=0x{doc:x8}\n");
            c.ret(doc);
        };
        F["_xmlDocGetRootElement"] = (Core c) => { c.ret(c.arg(0) != 0 ? c.mem.read32(c.arg(0) + 12) : 0); };
        F["_xmlGetProp"] = (Core c) =>
        {
            uint n = c.arg(0);
            string name = c.mem.cstring(c.arg(1), 128);
            if (!ObjcHleDataLocal.g_xml.node.TryGetValue(n, out var nr)) { c.ret(0); return; }
            if (!ObjcHleDataLocal.g_xml.docs.TryGetValue(nr.doc, out var dom)) { c.ret(0); return; }
            ObjcHleDataLocal.XmlEl e = dom.n[nr.idx];
            foreach (var kv in e.attrs)
                if (kv.first == name)
                {
                    if (ObjcHleDataLocal.env("ASTRAL_XMLDBG")) Console.Error.Write($"XML getProp <{e.name} {name}='{kv.second}'>\n");
                    c.ret(c.alloc_cstr(kv.second));
                    return;
                }
            c.ret(0);
        };
        F["_xmlSetProp"] = (Core c) =>
        {
            uint n = c.arg(0);
            string name = c.mem.cstring(c.arg(1), 128);
            string val = c.arg(2) != 0 ? c.mem.cstring(c.arg(2), 4096) : "";
            if (!ObjcHleDataLocal.g_xml.node.TryGetValue(n, out var nr)) { c.ret(0); return; }
            if (!ObjcHleDataLocal.g_xml.docs.TryGetValue(nr.doc, out var dom)) { c.ret(0); return; }
            ObjcHleDataLocal.XmlEl e = dom.n[nr.idx];
            bool found = false;
            for (int j = 0; j < e.attrs.Count; j++)
                if (e.attrs[j].first == name) { e.attrs[j] = new ObjcHleDataLocal.StrPair(name, val); found = true; break; }
            if (!found && val.Length != 0) e.attrs.Add(new ObjcHleDataLocal.StrPair(name, val));
            if (ObjcHleDataLocal.env("ASTRAL_XMLDBG")) Console.Error.Write($"XML setProp <{e.name} {name}='{val}'>\n");
            c.ret(1);
        };
        F["_xmlSaveFile"] = (Core c) =>
        {
            string path = c.mem.cstring(c.arg(0), 512);
            uint doc = c.arg(1);
            if (!ObjcHleDataLocal.g_xml.docs.TryGetValue(doc, out var dom) || dom.root < 0) { c.ret(0xFFFFFFFFu); return; }
            var o = new StringBuilder();
            o.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
            ObjcHleDataLocal.xml_write(o, dom, dom.root, 0);
            o.Append("\n");
            string text = o.ToString();
            string hp = c.host_path(path, true);
            if (hp.Length == 0) hp = path;
            try { File.WriteAllBytes(hp, Encoding.Latin1.GetBytes(text)); }
            catch { c.ret(0xFFFFFFFFu); return; }
            if (ObjcHleDataLocal.env("ASTRAL_XMLDBG")) Console.Error.Write($"XML saveFile '{path}' {text.Length} bytes -> {hp}\n");
            c.ret((uint)text.Length);
        };
        F["_xmlStrcmp"] = (Core c) =>
        {
            string a = c.mem.cstring(c.arg(0), 4096), b = c.mem.cstring(c.arg(1), 4096);
            int r = string.CompareOrdinal(a, b);
            c.ret(unchecked((uint)(r < 0 ? -1 : (r > 0 ? 1 : 0))));
        };
        F["_xmlStrEqual"] = (Core c) =>
        {
            string a = c.mem.cstring(c.arg(0), 4096), b = c.mem.cstring(c.arg(1), 4096);
            c.ret(a == b ? 1u : 0u);
        };
        F["_xmlStrdup"] = (Core c) => { c.ret(c.arg(0) != 0 ? c.alloc_cstr(c.mem.cstring(c.arg(0), 4096)) : 0); };
        F["_xmlFreeDoc"] = (Core c) =>
        {
            uint doc = c.arg(0);
            var keys = new List<uint>();
            foreach (var kv in ObjcHleDataLocal.g_xml.node) if (kv.Value.doc == doc) keys.Add(kv.Key);
            foreach (uint kk in keys) ObjcHleDataLocal.g_xml.node.Remove(kk);
            ObjcHleDataLocal.g_xml.docs.Remove(doc);
            c.ret(0);
        };
        F["_xmlFree"] = (Core c) => { c.ret(0); };
        HleFn xml_node_content = (Core c) =>
        {
            if (!ObjcHleDataLocal.g_xml.node.TryGetValue(c.arg(0), out var nr)) { c.ret(0); return; }
            if (!ObjcHleDataLocal.g_xml.docs.TryGetValue(nr.doc, out var dom)) { c.ret(0); return; }
            c.ret(c.alloc_cstr(dom.n[nr.idx].text));
        };
        F["_xmlNodeGetContent"] = xml_node_content;
        F["_xmlGetContent"] = xml_node_content;
        F["_xmlChildElementCount"] = (Core c) =>
        {
            uint n = c.arg(0);
            uint cnt = 0;
            for (uint ch = n != 0 ? c.mem.read32(n + 12) : 0; ch != 0; ch = c.mem.read32(ch + 24)) cnt++;
            c.ret(cnt);
        };
        HleFn xml_first_child = (Core c) => { c.ret(c.arg(0) != 0 ? c.mem.read32(c.arg(0) + 12) : 0); };
        F["_xmlFirstElementChild"] = xml_first_child;
        F["_xmlNodeGetChildren"] = xml_first_child;
    }
}

// File-local helpers of objc_hle_data.cpp.
internal static class ObjcHleDataLocal
{
    // ---- NSUserDefaults storage: <sandbox>/Library/Preferences/<app>.defaults
    public static readonly SortedDictionary<string, string> g_defaults = new SortedDictionary<string, string>(StringComparer.Ordinal);
    public static bool g_defaults_ready = false;

    public static bool env(string n) { return Environment.GetEnvironmentVariable(n) != null; }

    public static bool is_space(char ch)
    {
        return ch == ' ' || ch == '\t' || ch == '\n' || ch == '\v' || ch == '\f' || ch == '\r';
    }

    // C++ `s.compare(i, len, lit) == 0`.
    public static bool starts(string s, int i, string lit)
    {
        return i >= 0 && i + lit.Length <= s.Length && string.CompareOrdinal(s, i, lit, 0, lit.Length) == 0;
    }

    // strtoul(t + start, nullptr, radix)
    public static ulong parse_ulong(string t, int start, int radix)
    {
        int i = start;
        while (i < t.Length && is_space(t[i])) i++;
        if (i < t.Length && t[i] == '+') i++;
        ulong v = 0;
        for (; i < t.Length; i++)
        {
            char ch = t[i];
            int d;
            if (ch >= '0' && ch <= '9') d = ch - '0';
            else if (radix == 16 && ch >= 'a' && ch <= 'f') d = ch - 'a' + 10;
            else if (radix == 16 && ch >= 'A' && ch <= 'F') d = ch - 'A' + 10;
            else break;
            if (d >= radix) break;
            v = v * (ulong)radix + (ulong)d;
        }
        return v;
    }

    // C atoi / atoll (leading spaces, optional sign, digits).
    public static long c_strtoll(string s)
    {
        int i = 0;
        while (i < s.Length && is_space(s[i])) i++;
        bool neg = false;
        if (i < s.Length && (s[i] == '-' || s[i] == '+')) { neg = s[i] == '-'; i++; }
        long v = 0;
        while (i < s.Length && s[i] >= '0' && s[i] <= '9') { v = v * 10 + (s[i] - '0'); i++; }
        return neg ? -v : v;
    }
    public static int c_atoi(string s) { return unchecked((int)c_strtoll(s)); }

    // Gives the dictionary entry its empty list if it has none (C++ operator[]).
    public static List<Core.PairU> dict_of(Core c, uint o)
    {
        if (!c.objc_dicts.TryGetValue(o, out var d))
        {
            d = new List<Core.PairU>();
            c.objc_dicts[o] = d;
        }
        return d;
    }

    public static string defaults_path(Core c)
    {
        return c.sandbox_dir.Length == 0 ? "" : c.sandbox_dir + "/Library/Preferences/" + c.app_name + ".defaults";
    }
    public static void defaults_save(Core c)
    {
        string p = defaults_path(c);
        if (p.Length == 0) return;
        try
        {
            using (var fs = File.Create(p))
            {
                foreach (var kv in g_defaults)
                {
                    byte[] kb = Encoding.Latin1.GetBytes(kv.Key);
                    fs.Write(kb, 0, kb.Length);
                    fs.WriteByte((byte)'\t');
                    byte[] vb = Encoding.Latin1.GetBytes(kv.Value);
                    fs.Write(vb, 0, vb.Length);
                    fs.WriteByte((byte)'\n');
                }
            }
        }
        catch { }
    }
    public static void defaults_ready(Core c)
    {
        if (g_defaults_ready) return;
        g_defaults_ready = true;
        string p = defaults_path(c);
        if (p.Length == 0) return;
        string all;
        try
        {
            if (!File.Exists(p)) return;
            all = Encoding.Latin1.GetString(File.ReadAllBytes(p));
        }
        catch { return; }
        foreach (string raw in all.Split('\n'))
        {
            string s = raw;
            while (s.Length > 0 && (s[s.Length - 1] == '\n' || s[s.Length - 1] == '\r')) s = s.Substring(0, s.Length - 1);
            int t = s.IndexOf('\t');
            if (t < 0) continue;
            g_defaults[s.Substring(0, t)] = s.Substring(t + 1);
        }
    }
    public static void defaults_put(Core c, string key, string value)
    {
        defaults_ready(c);
        g_defaults[key] = value;
        defaults_save(c);
    }
    public static string defaults_get(Core c, string key)
    {
        defaults_ready(c);
        return g_defaults.TryGetValue(key, out var v) ? v : "";
    }
    public static void defaults_erase(Core c, string key)
    {
        defaults_ready(c);
        g_defaults.Remove(key);
        defaults_save(c);
    }

    // XML text: the five named entities and a numeric one. A game stores its names
    // and numbers in these, so they must come out as plain text.
    public static string xml_unescape(string s)
    {
        var o = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '&') { o.Append(s[i]); continue; }
            int e = s.IndexOf(';', i);
            if (e < 0 || e - i > 10) { o.Append(s[i]); continue; }
            string t = s.Substring(i + 1, e - i - 1);
            if (t == "amp") o.Append('&');
            else if (t == "lt") o.Append('<');
            else if (t == "gt") o.Append('>');
            else if (t == "quot") o.Append('"');
            else if (t == "apos") o.Append('\'');
            else if (t.Length > 1 && t[0] == '#')
            {
                bool hex = t[1] == 'x' || t[1] == 'X';
                ulong v = parse_ulong(t, hex ? 2 : 1, hex ? 16 : 10);
                if (v < 0x80) o.Append((char)v);
                else if (v < 0x800) { o.Append((char)(0xC0 | (v >> 6))); o.Append((char)(0x80 | (v & 0x3F))); }
                else { o.Append((char)(0xE0 | (v >> 12))); o.Append((char)(0x80 | ((v >> 6) & 0x3F))); o.Append((char)(0x80 | (v & 0x3F))); }
            }
            else o.Append(s.Substring(i, e - i + 1));
            i = e;
        }
        return o.ToString();
    }

    public struct StrPair
    {
        public string first, second;
        public StrPair(string a, string b) { first = a; second = b; }
    }

    // ---- libxml2: a small element tree behind the calls a game makes.
    public sealed class XmlEl
    {
        public string name = "", text = "";
        public List<StrPair> attrs = new List<StrPair>();
        public List<int> kids = new List<int>();
    }
    public sealed class XmlDom
    {
        public List<XmlEl> n = new List<XmlEl>();
        public int root = -1;
    }
    public struct NodeRef { public uint doc; public int idx; }
    public sealed class XmlStore
    {
        public Dictionary<uint, XmlDom> docs = new Dictionary<uint, XmlDom>();   // document handle -> tree
        public Dictionary<uint, NodeRef> node = new Dictionary<uint, NodeRef>(); // node handle -> (document, index)
    }
    public static readonly XmlStore g_xml = new XmlStore();

    public static string xml_escape(string s)
    {
        var o = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            switch (ch)
            {
                case '&': o.Append("&amp;"); break;
                case '<': o.Append("&lt;"); break;
                case '>': o.Append("&gt;"); break;
                case '"': o.Append("&quot;"); break;
                default: o.Append(ch); break;
            }
        }
        return o.ToString();
    }

    public static int find_first_not_of_ws(string t)
    {
        for (int k = 0; k < t.Length; k++) if (t[k] != ' ' && t[k] != '\t' && t[k] != '\r' && t[k] != '\n') return k;
        return -1;
    }
    public static int find_last_not_of_ws(string t)
    {
        for (int k = t.Length - 1; k >= 0; k--) if (t[k] != ' ' && t[k] != '\t' && t[k] != '\r' && t[k] != '\n') return k;
        return -1;
    }

    // Reads one element, its attributes and its text, then its children.
    public sealed class XmlParser
    {
        public string s;
        public int i = 0;
        public XmlDom d = new XmlDom();
        public XmlParser(string text) { s = text; }

        public void ws() { while (i < s.Length && is_space(s[i])) i++; }
        public void skip_misc()
        {
            for (;;)
            {
                ws();
                if (starts(s, i, "<!--")) { int e = s.IndexOf("-->", i, StringComparison.Ordinal); i = e < 0 ? s.Length : e + 3; }
                else if (starts(s, i, "<?")) { int e = s.IndexOf("?>", i, StringComparison.Ordinal); i = e < 0 ? s.Length : e + 2; }
                else if (starts(s, i, "<![CDATA[")) { int e = s.IndexOf("]]>", i, StringComparison.Ordinal); i = e < 0 ? s.Length : e + 3; }
                else if (starts(s, i, "<!")) { int e = s.IndexOf('>', i); i = e < 0 ? s.Length : e + 1; }
                else return;
            }
        }
        public string text_run()
        {
            var t = new StringBuilder();
            while (i < s.Length && s[i] != '<') t.Append(s[i++]);
            return t.ToString();
        }
        // One start tag: the name, the attributes and whether it closes itself.
        public bool start_tag(XmlEl el, ref bool selfclose)
        {
            ws();
            if (i >= s.Length || s[i] != '<') return false;
            i++;
            int ns = i;
            while (i < s.Length && !is_space(s[i]) && s[i] != '>' && s[i] != '/') i++;
            el.name = xml_unescape(s.Substring(ns, i - ns));
            if (el.name.Length == 0 || el.name[0] == '/' || el.name[0] == '!' || el.name[0] == '?') return false;
            for (;;)
            {
                ws();
                if (i >= s.Length) return false;
                if (s[i] == '>') { i++; break; }
                if (s[i] == '/') { selfclose = true; i++; if (i < s.Length && s[i] == '>') i++; break; }
                int @as = i;
                while (i < s.Length && s[i] != '=' && !is_space(s[i]) && s[i] != '>' && s[i] != '/') i++;
                string an = s.Substring(@as, i - @as);
                ws();
                string av = "";
                if (i < s.Length && s[i] == '=')
                {
                    i++;
                    ws();
                    if (i < s.Length && (s[i] == '"' || s[i] == '\''))
                    {
                        char q = s[i++];
                        int vs = i;
                        while (i < s.Length && s[i] != q) i++;
                        av = s.Substring(vs, i - vs);
                        if (i < s.Length) i++;
                    }
                    else
                    {
                        int vs = i;
                        while (i < s.Length && !is_space(s[i]) && s[i] != '>') i++;
                        av = s.Substring(vs, i - vs);
                    }
                }
                if (an.Length != 0) el.attrs.Add(new StrPair(xml_unescape(an), xml_unescape(av)));
            }
            return true;
        }
        // One element, with its children. The index of the new element is returned.
        public int element()
        {
            var el = new XmlEl();
            bool selfclose = false;
            if (!start_tag(el, ref selfclose)) return -1;
            int self = d.n.Count;
            d.n.Add(el);
            if (selfclose) return self;
            var t = new StringBuilder();
            for (;;)
            {
                t.Append(text_run());
                ws();
                if (i >= s.Length) break;
                if (s[i] != '<') continue;
                if (i + 1 < s.Length && s[i + 1] == '/') { int e = s.IndexOf('>', i); i = e < 0 ? s.Length : e + 1; break; }
                if (starts(s, i, "<![CDATA["))
                {
                    int e = s.IndexOf("]]>", i, StringComparison.Ordinal);
                    int stop = e < 0 ? s.Length : e;
                    t.Append(s.Substring(i + 9, stop - i - 9));
                    i = e < 0 ? s.Length : e + 3;
                    continue;
                }
                if (starts(s, i, "<!--") || starts(s, i, "<?") || starts(s, i, "<!")) { skip_misc(); continue; }
                int ch = element();
                if (ch < 0) break;
                d.n[self].kids.Add(ch);
            }
            string tt = xml_unescape(t.ToString());
            int b = find_first_not_of_ws(tt);
            if (b < 0) tt = "";
            else { int e2 = find_last_not_of_ws(tt); tt = tt.Substring(b, e2 - b + 1); }
            d.n[self].text = tt;
            return self;
        }
        public bool parse()
        {
            skip_misc();
            while (i < s.Length && s[i] != '<') i++;
            if (i >= s.Length) return false;
            int r = element();
            d.root = r;
            return r >= 0;
        }
    }

    // One xmlNode in guest memory. The first ten fields follow libxml2, so a
    // program that reads type, name, children, parent or content sees real values.
    public static uint xml_node_new(Core c, uint doc, int idx)
    {
        uint a = c.guest_alloc(0x60);
        for (uint k = 0; k < 0x60; k += 4) c.mem.write32(a + k, 0);
        c.mem.write32(a + 4, 1);                       // XML_ELEMENT_NODE
        c.mem.write32(a + 32, doc);
        g_xml.node[a] = new NodeRef { doc = doc, idx = idx };
        return a;
    }
    public static uint xml_build(Core c, XmlDom d, int idx, uint doc, uint parent)
    {
        XmlEl e = d.n[idx];
        uint a = xml_node_new(c, doc, idx);
        c.mem.write32(a + 8, c.alloc_cstr(e.name));
        c.mem.write32(a + 20, parent);
        if (e.text.Length != 0) c.mem.write32(a + 40, c.alloc_cstr(e.text));
        uint first = 0, last = 0;
        foreach (int k in e.kids)
        {
            uint ch = xml_build(c, d, k, doc, a);
            if (first == 0) first = ch;
            if (last != 0) c.mem.write32(last + 24, ch);       // next sibling
            if (ch != 0) c.mem.write32(ch + 28, last);         // prev sibling
            last = ch;
        }
        c.mem.write32(a + 12, first);
        c.mem.write32(a + 16, last);
        return a;
    }
    public static uint xml_doc_new(Core c, XmlDom d)
    {
        uint doc = c.guest_alloc(0x60);
        for (uint k = 0; k < 0x60; k += 4) c.mem.write32(doc + k, 0);
        c.mem.write32(doc + 4, 9);                     // XML_DOCUMENT_NODE
        c.mem.write32(doc + 8, c.alloc_cstr("#document"));
        c.mem.write32(doc + 32, doc);
        uint root = d.root >= 0 ? xml_build(c, d, d.root, doc, doc) : 0;
        c.mem.write32(doc + 12, root);
        c.mem.write32(doc + 16, root);
        g_xml.docs[doc] = d;
        return doc;
    }
    // Writes one element back, so a saved file has the same content it read.
    public static void xml_write(StringBuilder o, XmlDom d, int idx, int depth)
    {
        XmlEl e = d.n[idx];
        o.Append(' ', depth * 2);
        o.Append("<" + xml_escape(e.name));
        foreach (var kv in e.attrs) o.Append(" " + xml_escape(kv.first) + "=\"" + xml_escape(kv.second) + "\"");
        if (e.kids.Count == 0 && e.text.Length == 0) { o.Append("/>"); return; }
        o.Append(">");
        if (e.text.Length != 0) o.Append(xml_escape(e.text));
        if (e.kids.Count != 0)
        {
            o.Append("\n");
            foreach (int k in e.kids) { xml_write(o, d, k, depth + 1); o.Append("\n"); }
            o.Append(' ', depth * 2);
        }
        o.Append("</" + xml_escape(e.name) + ">");
    }

    // Reads an XML file from the bundle, or from an absolute host path.
    public static XmlDom xml_load_file(Core c, string path)
    {
        if (path.Length == 0) return null;
        byte[] b = null;
        if (!c.read_bundle_file(path, out b))
        {
            try
            {
                if (!File.Exists(path)) return null;
                b = File.ReadAllBytes(path);
            }
            catch { return null; }
        }
        if (b == null || b.Length == 0) return null;
        string text = Encoding.Latin1.GetString(b);
        var p = new XmlParser(text);
        if (!p.parse()) return null;
        return p.d;
    }
}
