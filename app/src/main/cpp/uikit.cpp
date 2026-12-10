// AstralHLE core: UIKit / CoreGraphics HLE for the iPhone OS 2.x view layer.
//
// The core does not load NIBs yet, so UIApplicationMain synthesizes the window
// and the view controllers build their views through -loadView / -viewDidLoad.
// Views are plain guest objects: frame at +4, alpha at +20, flags at +24 and a
// color/image pointer at +28.
#include "core.h"
#include "stb_image_write.h"
#include <algorithm>
#include <cstring>
#include <string>
#include <vector>

namespace astral {

namespace {

float fbits(uint32_t b) { float f; memcpy(&f, &b, 4); return f; }
uint32_t b32(float f) { uint32_t b; memcpy(&b, &f, 4); return b; }

void set_rect(Core& c, uint32_t obj, float x, float y, float w, float h) {
  c.mem.write32(obj + 4, b32(x)); c.mem.write32(obj + 8, b32(y));
  c.mem.write32(obj + 12, b32(w)); c.mem.write32(obj + 16, b32(h));
}
void get_rect(Core& c, uint32_t obj, float r[4]) {
  r[0] = fbits(c.mem.read32(obj + 4)); r[1] = fbits(c.mem.read32(obj + 8));
  r[2] = fbits(c.mem.read32(obj + 12)); r[3] = fbits(c.mem.read32(obj + 16));
}
void write_rect(Core& c, uint32_t dest, float x, float y, float w, float h) {
  if (!dest) return;
  c.mem.write32(dest, b32(x)); c.mem.write32(dest + 4, b32(y));
  c.mem.write32(dest + 8, b32(w)); c.mem.write32(dest + 12, b32(h));
}

uint32_t nsstring(Core& c, const std::string& s) {
  uint32_t o = c.objc_new_object("NSString", 8);
  c.mem.write32(o + 4, c.alloc_cstr(s));
  return o;
}
uint32_t nsdata(Core& c, const std::vector<uint8_t>& bytes) {
  uint32_t o = c.objc_new_object("NSData", 12);
  uint32_t buf = c.guest_alloc((uint32_t)(bytes.empty() ? 1 : bytes.size()));
  if (!bytes.empty()) c.mem.write_bytes(buf, bytes.data(), bytes.size());
  c.mem.write32(o + 4, (uint32_t)bytes.size());
  c.mem.write32(o + 8, buf);
  return o;
}
uint32_t cg_context(Core& c, uint32_t w, uint32_t h) {
  uint32_t o = c.objc_new_object("CGContext", 20);
  uint32_t buf = c.guest_alloc(w * h * 4);
  c.mem.fill(buf, 0, w * h * 4);
  c.mem.write32(o + 4, buf); c.mem.write32(o + 8, w);
  c.mem.write32(o + 12, h); c.mem.write32(o + 16, w * 4);
  return o;
}

// ---- tiny 3x5 font for the score labels (digits and letters)
const uint8_t FONT3X5[36][5] = {
  {7,5,5,5,7}, {2,6,2,2,7}, {6,1,2,4,7}, {6,1,2,1,6}, {5,5,7,1,1},
  {7,4,6,1,6}, {3,4,6,5,2}, {7,1,2,2,2}, {2,5,2,5,2}, {2,5,3,1,6},
  {2,5,7,5,5}, {6,5,6,5,6}, {3,4,4,4,3}, {6,5,5,5,6}, {7,4,6,4,7},
  {7,4,6,4,4}, {3,4,5,5,3}, {5,5,7,5,5}, {7,2,2,2,7}, {1,1,1,5,2},
  {5,5,6,5,5}, {4,4,4,4,7}, {5,7,7,5,5}, {5,7,7,5,5}, {2,5,5,5,2},
  {6,5,6,4,4}, {2,5,5,6,3}, {6,5,6,5,5}, {3,4,2,1,6}, {7,2,2,2,2},
  {5,5,5,5,3}, {5,5,5,5,2}, {5,5,7,7,5}, {5,5,2,5,5}, {5,5,2,2,2},
  {7,1,2,4,7},
};

void blend(Core& c, int x, int y, uint8_t r, uint8_t g, uint8_t b, uint8_t a) {
  if (x < 0 || y < 0 || x >= (int)c.ui_fb_w || y >= (int)c.ui_fb_h || !a) return;
  uint8_t* d = &c.ui_fb[((size_t)y * c.ui_fb_w + x) * 4];
  if (a == 255) { d[0] = r; d[1] = g; d[2] = b; d[3] = 255; return; }
  int ia = 255 - a;
  d[0] = (uint8_t)((r * a + d[0] * ia) / 255);
  d[1] = (uint8_t)((g * a + d[1] * ia) / 255);
  d[2] = (uint8_t)((b * a + d[2] * ia) / 255);
  d[3] = 255;
}
void fill_rect(Core& c, float x, float y, float w, float h, uint8_t r, uint8_t g, uint8_t b, uint8_t a) {
  int x0 = (int)x, y0 = (int)y, x1 = (int)(x + w), y1 = (int)(y + h);
  for (int yy = y0; yy < y1; yy++) for (int xx = x0; xx < x1; xx++) blend(c, xx, yy, r, g, b, a);
}
void draw_image(Core& c, uint32_t img, float x, float y, float w, float h) {
  uint32_t iw = c.mem.read32(img + 4), ih = c.mem.read32(img + 8), data = c.mem.read32(img + 12);
  if (!iw || !ih || !data || w <= 0 || h <= 0) return;
  int x0 = (int)x, y0 = (int)y, x1 = (int)(x + w), y1 = (int)(y + h);
  for (int dy = y0; dy < y1; dy++) for (int dx = x0; dx < x1; dx++) {
    int sx = (int)((dx - x) * iw / w), sy = (int)((dy - y) * ih / h);
    if (sx < 0) sx = 0; if (sx >= (int)iw) sx = (int)iw - 1;
    if (sy < 0) sy = 0; if (sy >= (int)ih) sy = (int)ih - 1;
    uint32_t p = c.mem.read32(data + (uint32_t)(sy * iw + sx) * 4);
    blend(c, dx, dy, p & 255, (p >> 8) & 255, (p >> 16) & 255, (p >> 24) & 255);
  }
}
std::string str_of(Core& c, uint32_t obj) {
  if (!obj) return std::string();
  uint32_t p4 = c.mem.read32(obj + 4), p8 = c.mem.read32(obj + 8);
  uint32_t p = (p4 < 0x1000 && p8 >= 0x1000) ? p8 : p4;
  return p ? c.mem.cstring(p, 4096) : std::string();
}
void draw_text(Core& c, const std::string& s, float x, float y, float w, float h,
               uint8_t r, uint8_t g, uint8_t b, uint8_t a, float font_size) {
  int scale = (int)(font_size / 6.0f); if (scale < 1) scale = 1;
  float tx = x + 1, ty = y + (h - 5 * scale) / 2;
  for (char ch : s) {
    int gi = -1;
    if (ch >= '0' && ch <= '9') gi = ch - '0';
    else if (ch >= 'A' && ch <= 'Z') gi = 10 + ch - 'A';
    else if (ch >= 'a' && ch <= 'z') gi = 10 + ch - 'a';
    if (gi >= 0)
      for (int row = 0; row < 5; row++)
        for (int col = 0; col < 3; col++)
          if (FONT3X5[gi][row] & (4 >> col))
            fill_rect(c, tx + col * scale, ty + row * scale, (float)scale, (float)scale, r, g, b, a);
    tx += 4 * scale;
  }
}
void color_of(Core& c, uint32_t col, uint8_t& r, uint8_t& g, uint8_t& b, uint8_t& a) {
  r = g = b = 0; a = 255;
  if (!col) return;
  auto q = [](float v) { return (uint8_t)std::min(255.0f, std::max(0.0f, v * 255)); };
  r = q(fbits(c.mem.read32(col + 4))); g = q(fbits(c.mem.read32(col + 8)));
  b = q(fbits(c.mem.read32(col + 12))); a = q(fbits(c.mem.read32(col + 16)));
}
void draw_view(Core& c, uint32_t v, float ox, float oy) {
  if (!v || c.mem.read32(v + 24)) return;   // hidden views draw nothing
  if (fbits(c.mem.read32(v + 20)) <= 0.01f) return;   // fully transparent
  float r[4]; get_rect(c, v, r);
  float x = ox + r[0], y = oy + r[1], w = r[2], h = r[3];
  std::string cls = c.objc_class_name_at(c.mem.read32(v));
  if (cls.empty()) {
    auto it = c.objc_obj_class.find(v);
    if (it != c.objc_obj_class.end()) cls = it->second;
  }
  if (cls == "UIImageView") {
    uint32_t img = c.mem.read32(v + 28);
    if (img) draw_image(c, img, x, y, w, h);
  } else if (cls == "UILabel") {
    uint32_t txt = c.mem.read32(v + 28), col = c.mem.read32(v + 32), fnt = c.mem.read32(v + 36);
    uint8_t cr, cg, cb, ca; color_of(c, col, cr, cg, cb, ca);
    float fs = fnt ? fbits(c.mem.read32(fnt + 4)) : 17.0f;
    draw_text(c, str_of(c, txt), x, y, w, h, cr, cg, cb, ca, fs);
  } else {
    uint32_t col = c.mem.read32(v + 28);
    if (col) {
      uint8_t cr, cg, cb, ca; color_of(c, col, cr, cg, cb, ca);
      fill_rect(c, x, y, w, h, cr, cg, cb, ca);
    }
  }
  auto it = c.view_subviews.find(v);
  if (it != c.view_subviews.end())
    for (uint32_t sv : it->second) draw_view(c, sv, x, y);
}

}  // namespace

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
      if (!nib_dir.empty() && load_nib(c, nib_dir + "/" + cls + ".nib", self, &nv) && nv) {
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
    static uint32_t screen = 0;
    if (!screen) screen = c.objc_new_object("UIScreen", 8);
    c.ret(screen);
  };
  F["UIScreen|applicationFrame"] = [](Core& c) { write_rect(c, c.objc_stret_dest, 0, 0, 320, 480); };
  F["UIScreen|bounds"] = [](Core& c) { write_rect(c, c.objc_stret_dest, 0, 0, 320, 480); };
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
    write_rect(c, c.objc_stret_dest, r[0], r[1], r[2], r[3]);
  };
  F["UIView|bounds"] = [](Core& c) {
    float r[4]; get_rect(c, c.cpu.r[0], r);
    write_rect(c, c.objc_stret_dest, 0, 0, r[2], r[3]);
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
  F["UIView|removeFromSuperview"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    auto it = c.view_superview.find(self);
    if (it != c.view_superview.end()) {
      auto& v = c.view_subviews[it->second];
      v.erase(std::remove(v.begin(), v.end(), self), v.end());
      c.view_superview.erase(it);
    }
    c.ret(0);
  };

  // ---- UIImageView
  F["UIImageView|initWithImage:"] = [](Core& c) {
    uint32_t self = c.cpu.r[0];
    c.mem.write32(self + 28, c.oarg(0));
    c.mem.write32(self + 20, b32(1.0f));
    c.ret(self);
  };
  F["UIImageView|setImage:"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 28, c.oarg(0)); c.ret(0); };
  F["UIImageView|image"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 28)); };
  F["UIImageView|setHighlighted:"] = [](Core& c) { c.ret(0); };
  F["UIImageView|isHighlighted"] = [](Core& c) { c.ret(0); };

  // ---- UILabel
  F["UILabel|setText:"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 28, c.oarg(0)); c.ret(0); };
  F["UILabel|text"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 28)); };
  F["UILabel|setTextColor:"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 32, c.oarg(0)); c.ret(0); };
  F["UILabel|textColor"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 32)); };
  F["UILabel|setFont:"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 36, c.oarg(0)); c.ret(0); };
  F["UILabel|font"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 36)); };
  for (const char* n : {"UILabel|setTextAlignment:", "UILabel|setLineBreakMode:", "UILabel|setAdjustsFontSizeToFitWidth:",
                        "UILabel|setMinimumFontSize:", "UILabel|setBaselineAdjustment:", "UILabel|setShadowOffset:",
                        "UILabel|setShadowColor:", "UILabel|setNumberOfLines:"})
    F[n] = [](Core& c) { c.ret(0); };

  // ---- UIWindow
  F["UIWindow|setRootViewController:"] = [](Core& c) { c.ret(0); };
  F["UIWindow|rootViewController"] = [](Core& c) { c.ret(0); };
  F["UIWindow|becomeKeyWindow"] = [](Core& c) { c.ret(0); };
  F["UIWindow|resignKeyWindow"] = [](Core& c) { c.ret(0); };

  // ---- UIApplication: window access and UIView animations
  F["UIApplication|keyWindow"] = [](Core& c) { c.ret(c.ui_window); };
  F["UIApplication|windows"] = [](Core& c) {
    uint32_t arr = c.objc_new_object("NSArray", 12);
    uint32_t buf = c.guest_alloc(8);
    c.mem.write32(buf, c.ui_window);
    c.mem.write32(arr + 4, c.ui_window ? 1 : 0);
    c.mem.write32(arr + 8, buf);
    c.ret(arr);
  };
  // UIView animations are class methods on UIView in the 2.x SDK.
  F["UIView|beginAnimations:context:"] = [](Core& c) { c.ret(0); };
  F["UIView|setAnimationDuration:"] = [](Core& c) { c.ret(0); };
  F["UIView|setAnimationDelegate:"] = [](Core& c) { c.anim_delegate = c.oarg(0); c.ret(0); };
  F["UIView|setAnimationDidStopSelector:"] = [](Core& c) {
    c.anim_stop_sel = c.mem.cstring(c.oarg(0), 120);
    c.ret(0);
  };
  F["UIView|commitAnimations"] = [](Core& c) {
    uint32_t del = c.anim_delegate;
    std::string sel = c.anim_stop_sel;
    c.anim_delegate = 0; c.anim_stop_sel.clear();
    if (del && !sel.empty()) c.objc_call(del, sel);
    c.ret(0);
  };
  for (const char* n : {"UIApplication|beginAnimations:context:", "UIApplication|setAnimationDuration:",
                        "UIApplication|setAnimationDelegate:", "UIApplication|setAnimationDidStopSelector:",
                        "UIApplication|commitAnimations"})
    F[n] = [](Core& c) { c.ret(0); };
  F["NSTimer|invalidate"] = [](Core& c) { c.mem.write32(c.cpu.r[0] + 20, 0); c.ret(0); };
  F["NSTimer|isValid"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 20) ? 1 : 0); };
  F["UIEvent|allTouches"] = [](Core& c) { c.ret(c.touch_set_obj); };
  F["UIEvent|touchesForView:"] = [](Core& c) { c.ret(c.touch_set_obj); };
  F["UIEvent|touchesForWindow:"] = [](Core& c) { c.ret(c.touch_set_obj); };
  F["UIApplication|statusBarOrientation"] = [](Core& c) { c.ret(1); };
  F["UIApplication|statusBarFrame"] = [](Core& c) { write_rect(c, c.objc_stret_dest, 0, 0, 320, 20); };

  // ---- UIColor
  auto color = [](Core& c, float r, float g, float b, float a) {
    uint32_t o = c.objc_new_object("UIColor", 20);
    c.mem.write32(o + 4, b32(r)); c.mem.write32(o + 8, b32(g));
    c.mem.write32(o + 12, b32(b)); c.mem.write32(o + 16, b32(a));
    c.ret(o);
  };
  F["UIColor|colorWithRed:green:blue:alpha:"] = [color](Core& c) {
    color(c, c.oargf(0), c.oargf(1), c.oargf(2), c.oargf(3));
  };
  F["UIColor|colorWithWhite:alpha:"] = [color](Core& c) { color(c, c.oargf(0), c.oargf(0), c.oargf(0), c.oargf(1)); };
  F["UIColor|blackColor"] = [color](Core& c) { color(c, 0, 0, 0, 1); };
  F["UIColor|whiteColor"] = [color](Core& c) { color(c, 1, 1, 1, 1); };
  F["UIColor|clearColor"] = [color](Core& c) { color(c, 0, 0, 0, 0); };
  F["UIColor|redColor"] = [color](Core& c) { color(c, 1, 0, 0, 1); };
  F["UIColor|greenColor"] = [color](Core& c) { color(c, 0, 1, 0, 1); };
  F["UIColor|blueColor"] = [color](Core& c) { color(c, 0, 0, 1, 1); };
  F["UIColor|grayColor"] = [color](Core& c) { color(c, 0.5f, 0.5f, 0.5f, 1); };
  F["UIColor|lightGrayColor"] = [color](Core& c) { color(c, 2.0f / 3, 2.0f / 3, 2.0f / 3, 1); };
  F["UIColor|darkGrayColor"] = [color](Core& c) { color(c, 1.0f / 3, 1.0f / 3, 1.0f / 3, 1); };
  F["UIColor|orangeColor"] = [color](Core& c) { color(c, 1, 0.5f, 0, 1); };
  F["UIColor|yellowColor"] = [color](Core& c) { color(c, 1, 1, 0, 1); };
  F["UIColor|purpleColor"] = [color](Core& c) { color(c, 0.5f, 0, 0.5f, 1); };
  F["UIColor|brownColor"] = [color](Core& c) { color(c, 0.6f, 0.4f, 0.2f, 1); };
  F["UIColor|cyanColor"] = [color](Core& c) { color(c, 0, 1, 1, 1); };
  F["UIColor|magentaColor"] = [color](Core& c) { color(c, 1, 0, 1, 1); };
  for (const char* n : {"UIColor|set", "UIColor|setFill", "UIColor|setStroke"})
    F[n] = [](Core& c) { c.ret(0); };
  F["UIColor|CGColor"] = [](Core& c) { c.ret(c.cpu.r[0]); };

  // ---- UIImage drawing (no-op) and UIGraphics
  for (const char* n : {"UIImage|drawAtPoint:", "UIImage|drawInRect:", "UIImage|drawAsPatternInRect:"})
    F[n] = [](Core& c) { c.ret(0); };
  F["_UIGraphicsGetCurrentContext"] = [](Core& c) { c.ret(cg_context(c, 320, 480)); };
  F["_UIGraphicsBeginImageContext"] = [](Core& c) { c.ret(0); };
  F["_UIGraphicsEndImageContext"] = [](Core& c) { c.ret(0); };
  F["_UIGraphicsGetImageFromCurrentImageContext"] = [](Core& c) { c.ret(0); };
  F["_UIImagePNGRepresentation"] = [](Core& c) { c.ret(nsdata(c, {})); };

  // ---- CoreGraphics geometry (soft-float: floats in r0..r3, then the stack)
  F["_CGRectGetMidX"] = [](Core& c) { c.ret(b32(fbits(c.arg(0)) + fbits(c.arg(2)) / 2)); };
  F["_CGRectGetMidY"] = [](Core& c) { c.ret(b32(fbits(c.arg(1)) + fbits(c.arg(3)) / 2)); };
  F["_CGRectGetWidth"] = [](Core& c) { c.ret(c.arg(2)); };
  F["_CGRectGetHeight"] = [](Core& c) { c.ret(c.arg(3)); };
  F["_CGRectGetMinX"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_CGRectGetMinY"] = [](Core& c) { c.ret(c.arg(1)); };
  F["_CGRectContainsPoint"] = [](Core& c) {
    float x = fbits(c.arg(0)), y = fbits(c.arg(1)), w = fbits(c.arg(2)), h = fbits(c.arg(3));
    float px = fbits(c.arg(4)), py = fbits(c.arg(5));
    c.ret(px >= x && px <= x + w && py >= y && py <= y + h);
  };
  F["_CGRectIntersectsRect"] = [](Core& c) {
    float ax = fbits(c.arg(0)), ay = fbits(c.arg(1)), aw = fbits(c.arg(2)), ah = fbits(c.arg(3));
    float bx = fbits(c.arg(4)), by = fbits(c.arg(5)), bw = fbits(c.arg(6)), bh = fbits(c.arg(7));
    c.ret(ax < bx + bw && bx < ax + aw && ay < by + bh && by < ay + ah);
  };

  // ---- CoreGraphics drawing entry points (recorded as no-ops)
  for (const char* n : {"_CGContextAddArc", "_CGContextAddArcToPoint", "_CGContextClip", "_CGContextDrawLinearGradient",
                        "_CGContextMoveToPoint", "_CGContextRestoreGState", "_CGContextSaveGState",
                        "_CGContextSetFillColorWithColor", "_CGContextSetLineWidth", "_CGContextSetStrokeColorWithColor",
                        "_CGContextStrokePath", "_CGContextSetLineCap", "_CGContextSetLineJoin", "_CGContextSetAlpha",
                        "_CGContextSetBlendMode", "_CGContextSetShadowWithColor", "_CGContextBeginPath",
                        "_CGContextClosePath", "_CGContextAddLineToPoint", "_CGContextAddRect", "_CGContextFillPath",
                        "_CGContextStrokeRect", "_CGContextSetGrayStrokeColor", "_CGContextSetGrayFillColor"})
    F[n] = [](Core& c) { c.ret(0); };
  F["_CGGradientCreateWithColors"] = [](Core& c) { c.ret(c.objc_new_object("CGGradient", 8)); };
  F["_CGGradientRelease"] = [](Core& c) { c.ret(0); };
  F["_CATransform3DMakeScale"] = [](Core& c) {
    uint32_t d = c.arg(0);
    if (!d) return;
    float sx = fbits(c.arg(1)), sy = fbits(c.arg(2)), sz = fbits(c.arg(3));
    for (int i = 0; i < 16; i++) c.mem.write32(d + i * 4, 0);
    c.mem.write32(d + 0, b32(sx)); c.mem.write32(d + 20, b32(sy));
    c.mem.write32(d + 40, b32(sz)); c.mem.write32(d + 60, b32(1.0f));
  };

  // ---- Core Foundation
  F["_CFArrayCreate"] = [](Core& c) {
    uint32_t values = c.arg(1), n = c.arg(2);
    uint32_t arr = c.objc_new_object("NSArray", 12);
    uint32_t buf = c.guest_alloc((n ? n : 1) * 4);
    for (uint32_t i = 0; i < n; i++) c.mem.write32(buf + i * 4, c.mem.read32(values + i * 4));
    c.mem.write32(arr + 4, n);
    c.mem.write32(arr + 8, buf);
    c.ret(arr);
  };
  F["_CFStringAppendCharacters"] = [](Core& c) { c.ret(0); };

  // ---- AddressBook: not needed for the main path
  for (const char* n : {"_ABAddressBookAddRecord", "_ABAddressBookCopyArrayOfAllPeople", "_ABAddressBookCreate",
                        "_ABAddressBookRemoveRecord", "_ABAddressBookSave", "_ABMultiValueAddValueAndLabel",
                        "_ABMultiValueCopyLabelAtIndex", "_ABMultiValueCopyValueAtIndex", "_ABMultiValueCreateMutable",
                        "_ABMultiValueGetCount", "_ABPersonCreate", "_ABPersonSetImageData", "_ABRecordCopyValue",
                        "_ABRecordGetRecordType", "_ABRecordSetValue"})
    F[n] = [](Core& c) { c.ret(0); };

  // ---- libc odds and ends
  F["_strnstr"] = [](Core& c) {
    std::string hay = c.mem.cstring(c.arg(0), c.arg(2) ? c.arg(2) : 4096);
    std::string needle = c.mem.cstring(c.arg(1), 256);
    size_t p = hay.find(needle);
    c.ret(p == std::string::npos ? 0 : c.arg(0) + (uint32_t)p);
  };
  F["_uname"] = [](Core& c) {
    uint32_t p = c.arg(0);
    if (!p) { c.ret(0); return; }
    const char* vals[5] = {"Darwin", "iPhone", "9.0.0", "Darwin Kernel Version 9.0.0", "armv6"};
    for (int i = 0; i < 5; i++) {
      c.mem.fill(p + i * 256, 0, 256);
      c.mem.write_bytes(p + i * 256, vals[i], strlen(vals[i]));
    }
    c.ret(0);
  };

  // ---- Objective-C runtime helpers
  F["_objc_getProperty"] = [](Core& c) { c.ret(c.mem.read32(c.arg(0) + c.arg(2))); };
  F["_objc_setProperty"] = [](Core& c) { c.mem.write32(c.arg(0) + c.arg(2), c.arg(3)); c.ret(0); };
  F["_objc_sync_enter"] = [](Core& c) { c.ret(0); };
  F["_objc_sync_exit"] = [](Core& c) { c.ret(0); };
  F["_objc_begin_catch"] = [](Core& c) { c.ret(c.arg(0)); };
  F["_objc_end_catch"] = [](Core& c) { c.ret(0); };
  F["_objc_enumerationMutation"] = [](Core& c) { c.ret(0); };
  F["___objc_personality_v0"] = [](Core& c) { c.ret(0); };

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

bool Core::save_ui_png(const std::string& path) {
  ui_fb.assign((size_t)ui_fb_w * ui_fb_h * 4, 0);
  for (size_t i = 0; i < ui_fb.size(); i += 4) ui_fb[i + 3] = 255;
  uint32_t root = ui_window;
  if (!root || view_subviews[root].empty()) {
    if (last_view_controller) {
      auto it = objc_obj_payload.find(last_view_controller);
      if (it != objc_obj_payload.end()) root = it->second;
    }
  }
  if (root) draw_view(*this, root, 0, 0);
  return stbi_write_png(path.c_str(), (int)ui_fb_w, (int)ui_fb_h, 4, ui_fb.data(), (int)ui_fb_w * 4) != 0;
}

}  // namespace astral
