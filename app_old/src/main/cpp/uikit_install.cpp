// AstralHLE core: UIKit HLE, class hierarchy and main method table.
#include "core.h"
#include "uikit_detail.h"
#include <algorithm>
#include <cstring>
#include <string>
#include <vector>

namespace astral {
using namespace uikit_detail;

void install_uikit_hle(Core& core) {
  auto& F = core.objc_methods;
  auto& S = core.objc_hle_super;
  auto sup = [&](const char* c, const char* s) { S[c] = s; };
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
  F["UIControl|addTarget:action:forControlEvents:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0], target = c.oarg(0), selp = c.oarg(1);
    std::string sel = c.mem.cstring(selp, 120);
    if (target && !sel.empty()) {
      auto& v = c.control_targets[self];
      for (auto& t : v) if (t.target == target && t.sel == sel) { c.ret(0); return; }
      v.push_back({ target, sel });
    }
    c.ret(0);
  };
  F["UIControl|removeTarget:action:forControlEvents:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0], target = c.oarg(0);
    std::string sel = c.mem.cstring(c.oarg(1), 120);
    auto it = c.control_targets.find(self);
    if (it != c.control_targets.end()) {
      auto& v = it->second;
      for (size_t i = 0; i < v.size();) {
        if (v[i].target == target && (sel.empty() || v[i].sel == sel)) v.erase(v.begin() + i);
        else i++;
      }
    }
    c.ret(0);
  };
  F["UIControl|sendActionsForControlEvents:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    auto it = c.control_targets.find(self);
    if (it != c.control_targets.end())
      for (auto& t : it->second) if (t.target) c.objc_call(t.target, t.sel, { self });
    c.ret(0);
  };
  F["UIControl|sendAction:to:forEvent:"] = [](Core& c) {
    std::string sel = c.mem.cstring(c.oarg(0), 120);
    uint32_t target = c.oarg(1);
    if (target && !sel.empty()) c.objc_call(target, sel, { c.cpu.r[0] });
    c.ret(1);
  };
  F["UIControl|allTargets"] = [](Core& c) { c.ret(0); };
  F["UIButton|titleForState:"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 40)); };
  F["UIButton|setTitle:forState:"] = [](Core& c) {
    c.mem.write32(c.cpu.r[0] + 40, c.oarg(0));
    if (getenv("ASTRAL_TRACE")) fprintf(stderr, "[dbg] setTitle on %08x\n", c.cpu.r[0]);
    c.ret(0);
  };
  F["UIButton|setTitle:"] = F["UIButton|setTitle:forState:"];
  F["UIButton|titleLabel"] = [](Core& c) { c.ret(0); };

  // ---- UIViewController: build the view through the game's own loadView
  F["UIViewController|view"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    c.last_view_controller = self;
    auto pv = c.objc_obj_payload.find(self);
    if (pv != c.objc_obj_payload.end() && pv->second) { c.ret(pv->second); return; }
    std::string cls = c.objc_class_name_at(c.mem.read32(self));
    if (cls.empty()) {
      auto it = c.objc_obj_class.find(self);
      if (it != c.objc_obj_class.end()) cls = it->second;
    }
    uint32_t v = 0;
    // A view controller with a matching nib gets its view and outlets from it.
    if (!cls.empty()) {
      uint32_t nv = 0;
      // The Android app gives only the executable path, so the bundle folder
      // comes from game_dir there; the host tools also set bundle_dir.
      std::string nib_dir = c.bundle_dir.empty() ? c.game_dir : c.bundle_dir;
      std::string nib_file;
      if (!nib_dir.empty()) nib_path(c, cls, nib_file);
      if (!nib_file.empty() && load_nib(c, nib_file, self, &nv) && nv) {
        c.objc_obj_payload[self] = nv;
        v = nv;
      }
    }
    if (!v) {
      if (!cls.empty() && c.objc_responds_to(cls, "loadView")) c.objc_call(self, "loadView");
      pv = c.objc_obj_payload.find(self);
      v = pv == c.objc_obj_payload.end() ? 0 : pv->second;
    }
    if (!v) {
      v = c.objc_new_object("UIView");
      set_rect(c, v, 0, 0, 320, 480);
      c.mem.write32(v + 20, b32(1.0f));
      c.objc_obj_payload[self] = v;
    }
    for (auto& name : c.watch_ivars) {
      uint32_t off = c.objc_ivar_offset(cls, name);
      if (off) { uint32_t o = c.mem.read32(self + off); if (o) c.watch_objs[name] = o; }
    }
    if (!cls.empty() && c.objc_responds_to(cls, "viewDidLoad")) c.objc_call(self, "viewDidLoad");
    c.ret(v);
  };
  F["UIViewController|loadView"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    uint32_t v = c.objc_new_object("UIView");
    set_rect(c, v, 0, 0, 320, 480);
    c.mem.write32(v + 20, b32(1.0f));
    c.objc_obj_payload[self] = v;
    c.ret(0);
  };
  F["UIViewController|setView:"] = [](Core& c) { c.objc_obj_payload[c.cpu.r[0]] = c.oarg(0); c.ret(0); };
  F["UIViewController|initWithNibName:bundle:"] = [](Core& c) { c.ret(c.cpu.r[0]); };
  F["UIViewController|init"] = [](Core& c) { c.ret(c.cpu.r[0]); };
  for (const char* n : {"UIViewController|viewDidLoad", "UIViewController|viewDidUnload",
                        "UIViewController|didReceiveMemoryWarning", "UIViewController|viewWillAppear:",
                        "UIViewController|viewDidAppear:", "UIViewController|viewWillDisappear:",
                        "UIViewController|viewDidDisappear:", "UIViewController|setTitle:",
                        "UIViewController|setWantsFullScreenLayout:", "UIViewController|setHidesBottomBarWhenPushed:"})
    F[n] = [](Core& c) { c.ret(0); };
  F["UIViewController|shouldAutorotateToInterfaceOrientation:"] = [](Core& c) { c.ret(1); };
  F["UIViewController|title"] = [](Core& c) { c.ret(0); };
  F["UIViewController|navigationController"] = [](Core& c) { c.ret(0); };
  F["UIViewController|parentViewController"] = [](Core& c) { c.ret(0); };
  F["UIViewController|tabBarItem"] = [](Core& c) { c.ret(0); };
  F["UIViewController|wantsFullScreenLayout"] = [](Core& c) { c.ret(0); };

  // ---- UIScreen
  F["UIScreen|mainScreen"] = [](Core& c) {
    if (!c.ui_screen_obj) c.ui_screen_obj = c.objc_new_object("UIScreen", 8);
    c.ret(c.ui_screen_obj);
  };
  // On iPhone OS before 8 the screen is always the portrait device size
  // (320x480). A landscape app lays out in that space and UIKit turns its
  // window; the core does the same turn when it composes the screen. A
  // landscape app that does not ask for that turn gets its window laid out in
  // the landscape interface at the end of its launch (see make_window_landscape()).
  F["UIScreen|applicationFrame"] = [](Core& c) {
    float w = (float)(c.ui_fb_w < c.ui_fb_h ? c.ui_fb_w : c.ui_fb_h);
    float h = (float)(c.ui_fb_w < c.ui_fb_h ? c.ui_fb_h : c.ui_fb_w);
    write_rect(c, c.objc_stret_dest, 0, 0, w, h);
  };
  F["UIScreen|bounds"] = F["UIScreen|applicationFrame"];
  F["UIScreen|scale"] = [](Core& c) { c.ret(b32(1.0f)); };

  // ---- UIView geometry and no-op setters
  F["UIView|initWithFrame:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    set_rect(c, self, c.oargf(0), c.oargf(1), c.oargf(2), c.oargf(3));
    c.mem.write32(self + 20, b32(1.0f));
    c.ret(self);
  };
  F["UIView|frame"] = [](Core& c) {
    float r[4]; get_rect(c, c.cpu.r[0], r);
    float dw = (float)(c.ui_fb_w < c.ui_fb_h ? c.ui_fb_w : c.ui_fb_h);
    float dh = (float)(c.ui_fb_w < c.ui_fb_h ? c.ui_fb_h : c.ui_fb_w);
    float w = r[2] > 0 ? r[2] : dw, h = r[3] > 0 ? r[3] : dh;
    write_rect(c, c.objc_stret_dest, r[0], r[1], w, h);
  };
  F["UIView|bounds"] = [](Core& c) {
    float r[4]; get_rect(c, c.cpu.r[0], r);
    // A full-screen view that was never given a frame reports the screen size.
    float dw = (float)(c.ui_fb_w < c.ui_fb_h ? c.ui_fb_w : c.ui_fb_h);
    float dh = (float)(c.ui_fb_w < c.ui_fb_h ? c.ui_fb_h : c.ui_fb_w);
    float w = r[2] > 0 ? r[2] : dw, h = r[3] > 0 ? r[3] : dh;
    write_rect(c, c.objc_stret_dest, 0, 0, w, h);
  };
  F["UIView|center"] = [](Core& c) {
    float r[4]; get_rect(c, c.cpu.r[0], r);
    float cx = r[0] + r[2] / 2, cy = r[1] + r[3] / 2;
    if (c.objc_stret_dest) {   // this build returns CGPoint through a hidden buffer
      c.mem.write32(c.objc_stret_dest, b32(cx));
      c.mem.write32(c.objc_stret_dest + 4, b32(cy));
    } else {
      c.cpu.r[0] = b32(cx);
      c.cpu.r[1] = b32(cy);
    }
  };
  F["UIView|setFrame:"] = [](Core& c) {
    set_rect(c, c.cpu.r[0], c.oargf(0), c.oargf(1), c.oargf(2), c.oargf(3));
    c.ret(0);
  };
  F["UIView|setBounds:"] = [](Core& c) {
    float r[4]; get_rect(c, c.cpu.r[0], r);
    set_rect(c, c.cpu.r[0], r[0], r[1], c.oargf(2), c.oargf(3));
    c.ret(0);
  };
  F["UIView|setCenter:"] = [](Core& c) {
    float r[4]; get_rect(c, c.cpu.r[0], r);
    set_rect(c, c.cpu.r[0], c.oargf(0) - r[2] / 2, c.oargf(1) - r[3] / 2, r[2], r[3]);
    c.ret(0);
  };
  F["UIView|alpha"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 20)); };
  F["UIView|setAlpha:"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 20, c.oarg(0)); c.ret(0); };
  F["UIView|isHidden"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 24)); };
  F["UIView|setHidden:"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 24, c.oarg(0) ? 1 : 0); c.ret(0); };
  F["UIView|isOpaque"] = [](Core& c) { c.ret(1); };
  F["UIView|setOpaque:"] = [](Core& c) { c.ret(0); };
  F["UIView|backgroundColor"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 28)); };
  F["UIView|setBackgroundColor:"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 28, c.oarg(0)); c.ret(0); };
  F["UIView|superview"] = [](Core& c) { c.ret(0); };
  F["UIView|window"] = [](Core& c) { c.ret(c.ui_window); };
  F["UIView|tag"] = [](Core& c) { c.ret(0); };
  F["UIView|setTag:"] = [](Core& c) { c.ret(0); };
  F["UIView|contentMode"] = [](Core& c) { c.ret(0); };
  F["UIView|autoresizingMask"] = [](Core& c) { c.ret(0); };
  F["UIView|clipsToBounds"] = [](Core& c) { c.ret(0); };
  F["UIView|isUserInteractionEnabled"] = [](Core& c) { c.ret(1); };
  F["UIView|isMultipleTouchEnabled"] = [](Core& c) { c.ret(0); };
  F["UIView|isExclusiveTouch"] = [](Core& c) { c.ret(0); };
  F["UIView|transform"] = [](Core& c) {
    uint32_t d = c.objc_stret_dest;
    if (!d) return;
    for (int i = 0; i < 6; i++) c.mem.write32(d + i * 4, b32(i == 0 || i == 3 ? 1.0f : 0.0f));
  };
  for (const char* n : {"UIView|addSubview:", "UIView|insertSubview:atIndex:", "UIView|insertSubview:aboveSubview:",
                        "UIView|insertSubview:belowSubview:", "UIView|bringSubviewToFront:", "UIView|sendSubviewToBack:",
                        "UIView|removeFromSuperview", "UIView|setNeedsDisplay", "UIView|setNeedsDisplayInRect:",
                        "UIView|setNeedsLayout", "UIView|layoutSubviews", "UIView|layoutIfNeeded", "UIView|drawRect:",
                        "UIView|setAutoresizingMask:", "UIView|setContentMode:", "UIView|setClipsToBounds:",
                        "UIView|setUserInteractionEnabled:", "UIView|setMultipleTouchEnabled:", "UIView|setExclusiveTouch:",
                        "UIView|setTransform:", "UIView|sizeToFit", "UIView|setContentStretch:", "UIView|setClearsContextBeforeDrawing:"})
    F[n] = [](Core& c) { c.ret(0); };
  F["UIView|addSubview:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0], sub = c.oarg(0);
    if (self && sub) {
      auto& v = c.view_subviews[self];
      if (std::find(v.begin(), v.end(), sub) == v.end()) v.push_back(sub);
      c.view_superview[sub] = self;
    }
    c.ret(0);
  };
  F["UIWindow|addSubview:"] = F["UIView|addSubview:"];
  F["UIView|insertSubview:atIndex:"] = F["UIView|addSubview:"];
  install_uikit_views(core);


  // Plain C entry points belong in the import table, not the message table.
  for (auto it = core.objc_methods.begin(); it != core.objc_methods.end();) {
    if (it->first.find('|') == std::string::npos) {
      core.fns[it->first] = it->second;
      it = core.objc_methods.erase(it);
    } else {
      ++it;
    }
  }
}

}  // namespace astral
