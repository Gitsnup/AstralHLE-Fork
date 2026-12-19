// AstralHLE core: UIKit HLE, views, controls and plain C entry points.
#include "core.h"
#include "uikit_detail.h"
#include "objc_internal.h"
#include <algorithm>
#include <cstring>
#include <string>
#include <vector>

namespace astral {
namespace uikit_detail {

void install_uikit_views(Core& core) {
  auto& F = core.objc_methods;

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
    // isa+0, count+4, data ptr+8, capacity+12 (the same layout as nsarray())
    uint32_t arr = c.objc_new_object("NSArray", 16);
    uint32_t buf = c.guest_alloc(8);
    c.mem.fill(buf, 0, 8);
    c.mem.write32(buf, c.ui_window);
    c.mem.write32(arr + 4, c.ui_window ? 1 : 0);
    c.mem.write32(arr + 8, buf);
    c.mem.write32(arr + 12, 2);
    c.ret(arr);
  };
  // UIView animations are class methods on UIView in the 2.x SDK.
  F["UIView|beginAnimations:context:"] = [](Core& c) {
    c.anim_name = c.oarg(0) ? nsstring_read(c, c.oarg(0)) : std::string();
    c.anim_context = c.oarg(1);
    c.ret(0);
  };
  F["UIView|setAnimationDuration:"] = [](Core& c) { c.ret(0); };
  F["UIView|setAnimationDelegate:"] = [](Core& c) { c.anim_delegate = c.oarg(0); c.ret(0); };
  F["UIView|setAnimationDidStopSelector:"] = [](Core& c) {
    c.anim_stop_sel = c.mem.cstring(c.oarg(0), 120);
    c.ret(0);
  };
  F["UIView|commitAnimations"] = [](Core& c) {
    Core::AnimDone a;
    a.del = c.anim_delegate;
    a.sel = c.anim_stop_sel;
    a.name = c.anim_name;
    a.ctx = c.anim_context;
    c.anim_delegate = 0; c.anim_stop_sel.clear(); c.anim_name.clear(); c.anim_context = 0;
    // The did-stop method comes after the animation, not inside this call: a
    // splash that restarts its animation would otherwise recurse forever.
    if (a.del && !a.sel.empty()) c.anim_done.push_back(a);
    c.ret(0);
  };
  for (const char* n : {"UIApplication|beginAnimations:context:", "UIApplication|setAnimationDuration:",
                        "UIApplication|setAnimationDelegate:", "UIApplication|setAnimationDidStopSelector:",
                        "UIApplication|commitAnimations"})
    F[n] = [](Core& c) { c.ret(0); };
  // -invalidate: lives in objc_hle_data.cpp, next to the timer that schedules it.
  F["NSTimer|isValid"] = [](Core& c) { c.ret(c.mem.read32(c.cpu.r[0] + 20) ? 1 : 0); };
  F["UIEvent|allTouches"] = [](Core& c) { c.ret(c.touch_set_obj); };
  F["UIEvent|touchesForView:"] = [](Core& c) { c.ret(c.touch_set_obj); };
  F["UIEvent|touchesForWindow:"] = [](Core& c) { c.ret(c.touch_set_obj); };
  // The orientation the app asked for, then the one in Info.plist, then a
  // default that matches the screen the session draws at. A game rotates its
  // content from this value.
  F["UIApplication|statusBarOrientation"] = [](Core& c) {
    if (c.ui_status_bar_orientation) { c.ret((uint32_t)c.ui_status_bar_orientation); return; }
    if (c.plist_orientation) { c.ret((uint32_t)c.plist_orientation); return; }
    c.ret(c.ui_fb_w > c.ui_fb_h ? 3u : 1u);   // 3 = landscape right, 1 = portrait
  };
  F["UIApplication|statusBarFrame"] = [](Core& c) { uikit_detail::write_rect(c, c.objc_stret_dest, 0, 0, 320, 20); };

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
  F["_UIImagePNGRepresentation"] = [](Core& c) { c.ret(uikit_detail::nsdata(c, {})); };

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
    uint32_t cap = n > 8 ? n : 8;   // isa+0, count+4, data ptr+8, capacity+12
    uint32_t arr = c.objc_new_object("NSArray", 16);
    uint32_t buf = c.guest_alloc(cap * 4);
    c.mem.fill(buf, 0, cap * 4);
    for (uint32_t i = 0; i < n && i < cap; i++) c.mem.write32(buf + i * 4, c.mem.read32(values + i * 4));
    c.mem.write32(arr + 4, n);
    c.mem.write32(arr + 8, buf);
    c.mem.write32(arr + 12, cap);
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
}

}  // namespace uikit_detail

}  // namespace astral
