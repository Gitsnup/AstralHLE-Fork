// AstralHLE core (C#): UIKit HLE, class hierarchy and main method table.
// Port of app/src/main/cpp/uikit_install.cpp.
using System;
using System.Collections.Generic;

namespace AstralHLE;

public partial class Core
{
    public void install_uikit_hle()
    {
        var F = objc_methods;
        var S = objc_hle_super;
        void sup(string c, string s) { S[c] = s; }
        sup("UIResponder", "NSObject");
        sup("UIView", "UIResponder");
        sup("UIWindow", "UIView");
        sup("UIImageView", "UIView");
        sup("UILabel", "UIView");
        sup("UIControl", "UIView");
        sup("UIButton", "UIControl");
        sup("UISlider", "UIControl");
        sup("UISwitch", "UIControl");
        sup("UITextField", "UIControl");
        sup("UIScrollView", "UIView");
        sup("UITableView", "UIScrollView");
        sup("UIToolbar", "UIView");
        sup("UINavigationBar", "UIView");
        sup("UITabBar", "UIView");
        sup("UIWebView", "UIView");
        sup("UIActivityIndicatorView", "UIView");
        sup("UIAlertView", "UIView");
        sup("UIActionSheet", "UIView");
        sup("UIViewController", "UIResponder");
        sup("UINavigationController", "UIViewController");
        sup("UITabBarController", "UIViewController");
        sup("UIApplication", "UIResponder");
        sup("UIScreen", "NSObject");
        sup("UIColor", "NSObject");
        sup("UIImage", "NSObject");
        sup("UIFont", "NSObject");
        sup("NSTimer", "NSObject");

        // ---- UIControl: a tap runs the action it was given
        F["UIControl|addTarget:action:forControlEvents:"] = (Core c) =>
        {
            uint self = c.cpu.r[0], target = c.oarg(0), selp = c.oarg(1);
            string sel = c.mem.cstring(selp, 120);
            if (target != 0 && sel.Length != 0)
            {
                if (!c.control_targets.TryGetValue(self, out var v)) { v = new List<Core.ControlTarget>(); c.control_targets[self] = v; }
                foreach (var t in v) if (t.target == target && t.sel == sel) { c.ret(0); return; }
                v.Add(new Core.ControlTarget { target = target, sel = sel });
            }
            c.ret(0);
        };
        F["UIControl|removeTarget:action:forControlEvents:"] = (Core c) =>
        {
            uint self = c.cpu.r[0], target = c.oarg(0);
            string sel = c.mem.cstring(c.oarg(1), 120);
            if (c.control_targets.TryGetValue(self, out var v))
            {
                for (int i = 0; i < v.Count;)
                {
                    if (v[i].target == target && (sel.Length == 0 || v[i].sel == sel)) v.RemoveAt(i);
                    else i++;
                }
            }
            c.ret(0);
        };
        F["UIControl|sendActionsForControlEvents:"] = (Core c) =>
        {
            uint self = c.cpu.r[0];
            if (c.control_targets.TryGetValue(self, out var v))
                foreach (var t in v) if (t.target != 0) c.objc_call(t.target, t.sel, self);
            c.ret(0);
        };
        F["UIControl|sendAction:to:forEvent:"] = (Core c) =>
        {
            string sel = c.mem.cstring(c.oarg(0), 120);
            uint target = c.oarg(1);
            if (target != 0 && sel.Length != 0) c.objc_call(target, sel, c.cpu.r[0]);
            c.ret(1);
        };
        F["UIControl|allTargets"] = (Core c) => { c.ret(0); };
        F["UIButton|titleForState:"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 40)); };
        F["UIButton|setTitle:forState:"] = (Core c) =>
        {
            c.mem.write32(c.cpu.r[0] + 40, c.oarg(0));
            if (Environment.GetEnvironmentVariable("ASTRAL_TRACE") != null) Console.Error.Write($"[dbg] setTitle on {c.cpu.r[0]:x8}\n");
            c.ret(0);
        };
        F["UIButton|setTitle:"] = F["UIButton|setTitle:forState:"];
        F["UIButton|titleLabel"] = (Core c) => { c.ret(0); };

        // ---- UIViewController: build the view through the game's own loadView
        F["UIViewController|view"] = (Core c) =>
        {
            uint self = c.cpu.r[0];
            c.last_view_controller = self;
            if (c.objc_obj_payload.TryGetValue(self, out uint pv) && pv != 0) { c.ret(pv); return; }
            string cls = UikitLocal.class_of(c, self);
            uint v = 0;
            // A view controller with a matching nib gets its view and outlets from it.
            if (cls.Length != 0)
            {
                uint nv = 0;
                // The Android app gives only the executable path, so the bundle folder
                // comes from game_dir there; the host tools also set bundle_dir.
                string nib_dir = c.bundle_dir.Length == 0 ? c.game_dir : c.bundle_dir;
                string nib_file = "";
                if (nib_dir.Length != 0) c.nib_path(cls, out nib_file);
                if (nib_file.Length != 0 && c.load_nib(nib_file, self, out nv) && nv != 0)
                {
                    c.objc_obj_payload[self] = nv;
                    v = nv;
                }
            }
            if (v == 0)
            {
                if (cls.Length != 0 && c.objc_responds_to(cls, "loadView")) c.objc_call(self, "loadView");
                v = c.objc_obj_payload.TryGetValue(self, out uint pv2) ? pv2 : 0;
            }
            if (v == 0)
            {
                v = c.objc_new_object("UIView");
                c.set_rect(v, 0, 0, 320, 480);
                c.mem.write32(v + 20, b32(1.0f));
                c.objc_obj_payload[self] = v;
            }
            foreach (string name in c.watch_ivars)
            {
                uint off = c.objc_ivar_offset(cls, name);
                if (off != 0) { uint o = c.mem.read32(self + off); if (o != 0) c.watch_objs[name] = o; }
            }
            if (cls.Length != 0 && c.objc_responds_to(cls, "viewDidLoad")) c.objc_call(self, "viewDidLoad");
            c.ret(v);
        };
        F["UIViewController|loadView"] = (Core c) =>
        {
            uint self = c.cpu.r[0];
            uint v = c.objc_new_object("UIView");
            c.set_rect(v, 0, 0, 320, 480);
            c.mem.write32(v + 20, b32(1.0f));
            c.objc_obj_payload[self] = v;
            c.ret(0);
        };
        F["UIViewController|setView:"] = (Core c) => { c.objc_obj_payload[c.cpu.r[0]] = c.oarg(0); c.ret(0); };
        F["UIViewController|initWithNibName:bundle:"] = (Core c) => { c.ret(c.cpu.r[0]); };
        F["UIViewController|init"] = (Core c) => { c.ret(c.cpu.r[0]); };
        foreach (string n in new string[]
                 {
                     "UIViewController|viewDidLoad", "UIViewController|viewDidUnload",
                     "UIViewController|didReceiveMemoryWarning", "UIViewController|viewWillAppear:",
                     "UIViewController|viewDidAppear:", "UIViewController|viewWillDisappear:",
                     "UIViewController|viewDidDisappear:", "UIViewController|setTitle:",
                     "UIViewController|setWantsFullScreenLayout:", "UIViewController|setHidesBottomBarWhenPushed:"
                 })
            F[n] = (Core c) => { c.ret(0); };
        F["UIViewController|shouldAutorotateToInterfaceOrientation:"] = (Core c) => { c.ret(1); };
        F["UIViewController|title"] = (Core c) => { c.ret(0); };
        F["UIViewController|navigationController"] = (Core c) => { c.ret(0); };
        F["UIViewController|parentViewController"] = (Core c) => { c.ret(0); };
        F["UIViewController|tabBarItem"] = (Core c) => { c.ret(0); };
        F["UIViewController|wantsFullScreenLayout"] = (Core c) => { c.ret(0); };

        // ---- UIScreen
        F["UIScreen|mainScreen"] = (Core c) =>
        {
            if (c.ui_screen_obj == 0) c.ui_screen_obj = c.objc_new_object("UIScreen", 8);
            c.ret(c.ui_screen_obj);
        };
        // On iPhone OS before 8 the screen is always the portrait device size
        // (320x480). A landscape app lays out in that space and UIKit turns its
        // window; the core does the same turn when it composes the screen. A
        // landscape app that does not ask for that turn gets its window laid out in
        // the landscape interface at the end of its launch (see make_window_landscape()).
        F["UIScreen|applicationFrame"] = (Core c) =>
        {
            float w = (float)(c.ui_fb_w < c.ui_fb_h ? c.ui_fb_w : c.ui_fb_h);
            float h = (float)(c.ui_fb_w < c.ui_fb_h ? c.ui_fb_h : c.ui_fb_w);
            c.write_rect(c.objc_stret_dest, 0, 0, w, h);
        };
        F["UIScreen|bounds"] = F["UIScreen|applicationFrame"];
        F["UIScreen|scale"] = (Core c) => { c.ret(b32(1.0f)); };

        // ---- UIView geometry and no-op setters
        F["UIView|initWithFrame:"] = (Core c) =>
        {
            uint self = c.cpu.r[0];
            c.set_rect(self, c.oargf(0), c.oargf(1), c.oargf(2), c.oargf(3));
            c.mem.write32(self + 20, b32(1.0f));
            c.ret(self);
        };
        F["UIView|frame"] = (Core c) =>
        {
            float[] r = new float[4]; c.get_rect(c.cpu.r[0], r);
            float dw = (float)(c.ui_fb_w < c.ui_fb_h ? c.ui_fb_w : c.ui_fb_h);
            float dh = (float)(c.ui_fb_w < c.ui_fb_h ? c.ui_fb_h : c.ui_fb_w);
            float w = r[2] > 0 ? r[2] : dw, h = r[3] > 0 ? r[3] : dh;
            c.write_rect(c.objc_stret_dest, r[0], r[1], w, h);
        };
        F["UIView|bounds"] = (Core c) =>
        {
            float[] r = new float[4]; c.get_rect(c.cpu.r[0], r);
            // A full-screen view that was never given a frame reports the screen size.
            float dw = (float)(c.ui_fb_w < c.ui_fb_h ? c.ui_fb_w : c.ui_fb_h);
            float dh = (float)(c.ui_fb_w < c.ui_fb_h ? c.ui_fb_h : c.ui_fb_w);
            float w = r[2] > 0 ? r[2] : dw, h = r[3] > 0 ? r[3] : dh;
            c.write_rect(c.objc_stret_dest, 0, 0, w, h);
        };
        F["UIView|center"] = (Core c) =>
        {
            float[] r = new float[4]; c.get_rect(c.cpu.r[0], r);
            float cx = r[0] + r[2] / 2, cy = r[1] + r[3] / 2;
            if (c.objc_stret_dest != 0)
            {   // this build returns CGPoint through a hidden buffer
                c.mem.write32(c.objc_stret_dest, b32(cx));
                c.mem.write32(c.objc_stret_dest + 4, b32(cy));
            }
            else
            {
                c.cpu.r[0] = b32(cx);
                c.cpu.r[1] = b32(cy);
            }
        };
        F["UIView|setFrame:"] = (Core c) =>
        {
            c.set_rect(c.cpu.r[0], c.oargf(0), c.oargf(1), c.oargf(2), c.oargf(3));
            c.ret(0);
        };
        F["UIView|setBounds:"] = (Core c) =>
        {
            float[] r = new float[4]; c.get_rect(c.cpu.r[0], r);
            c.set_rect(c.cpu.r[0], r[0], r[1], c.oargf(2), c.oargf(3));
            c.ret(0);
        };
        F["UIView|setCenter:"] = (Core c) =>
        {
            float[] r = new float[4]; c.get_rect(c.cpu.r[0], r);
            c.set_rect(c.cpu.r[0], c.oargf(0) - r[2] / 2, c.oargf(1) - r[3] / 2, r[2], r[3]);
            c.ret(0);
        };
        F["UIView|alpha"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 20)); };
        F["UIView|setAlpha:"] = (Core c) => { c.mem.write32(c.cpu.r[0] + 20, c.oarg(0)); c.ret(0); };
        F["UIView|isHidden"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 24)); };
        F["UIView|setHidden:"] = (Core c) => { c.mem.write32(c.cpu.r[0] + 24, c.oarg(0) != 0 ? 1u : 0u); c.ret(0); };
        F["UIView|isOpaque"] = (Core c) => { c.ret(1); };
        F["UIView|setOpaque:"] = (Core c) => { c.ret(0); };
        F["UIView|backgroundColor"] = (Core c) => { c.ret(c.mem.read32(c.cpu.r[0] + 28)); };
        F["UIView|setBackgroundColor:"] = (Core c) => { c.mem.write32(c.cpu.r[0] + 28, c.oarg(0)); c.ret(0); };
        F["UIView|superview"] = (Core c) => { c.ret(0); };
        F["UIView|window"] = (Core c) => { c.ret(c.ui_window); };
        F["UIView|tag"] = (Core c) => { c.ret(0); };
        F["UIView|setTag:"] = (Core c) => { c.ret(0); };
        F["UIView|contentMode"] = (Core c) => { c.ret(0); };
        F["UIView|autoresizingMask"] = (Core c) => { c.ret(0); };
        F["UIView|clipsToBounds"] = (Core c) => { c.ret(0); };
        F["UIView|isUserInteractionEnabled"] = (Core c) => { c.ret(1); };
        F["UIView|isMultipleTouchEnabled"] = (Core c) => { c.ret(0); };
        F["UIView|isExclusiveTouch"] = (Core c) => { c.ret(0); };
        F["UIView|transform"] = (Core c) =>
        {
            uint d = c.objc_stret_dest;
            if (d == 0) return;
            for (int i = 0; i < 6; i++) c.mem.write32(d + (uint)(i * 4), b32(i == 0 || i == 3 ? 1.0f : 0.0f));
        };
        foreach (string n in new string[]
                 {
                     "UIView|addSubview:", "UIView|insertSubview:atIndex:", "UIView|insertSubview:aboveSubview:",
                     "UIView|insertSubview:belowSubview:", "UIView|bringSubviewToFront:", "UIView|sendSubviewToBack:",
                     "UIView|removeFromSuperview", "UIView|setNeedsDisplay", "UIView|setNeedsDisplayInRect:",
                     "UIView|setNeedsLayout", "UIView|layoutSubviews", "UIView|layoutIfNeeded", "UIView|drawRect:",
                     "UIView|setAutoresizingMask:", "UIView|setContentMode:", "UIView|setClipsToBounds:",
                     "UIView|setUserInteractionEnabled:", "UIView|setMultipleTouchEnabled:", "UIView|setExclusiveTouch:",
                     "UIView|setTransform:", "UIView|sizeToFit", "UIView|setContentStretch:", "UIView|setClearsContextBeforeDrawing:"
                 })
            F[n] = (Core c) => { c.ret(0); };
        F["UIView|addSubview:"] = (Core c) =>
        {
            uint self = c.cpu.r[0], sub = c.oarg(0);
            if (self != 0 && sub != 0)
            {
                if (!c.view_subviews.TryGetValue(self, out var v)) { v = new List<uint>(); c.view_subviews[self] = v; }
                if (!v.Contains(sub)) v.Add(sub);
                c.view_superview[sub] = self;
            }
            c.ret(0);
        };
        F["UIWindow|addSubview:"] = F["UIView|addSubview:"];
        F["UIView|insertSubview:atIndex:"] = F["UIView|addSubview:"];
        install_uikit_views();

        // Plain C entry points belong in the import table, not the message table.
        var move = new List<string>();
        foreach (var kv in objc_methods)
            if (kv.Key.IndexOf('|') < 0) move.Add(kv.Key);
        foreach (string k in move)
        {
            fns[k] = objc_methods[k];
            objc_methods.Remove(k);
        }
    }
}
