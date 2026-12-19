# AstralHLE-Fork

Fork of an Android app that is being built to run old iPhone OS games (iPhone OS 1 to iOS 6) on Android 7.0+.

## Status
Somewhat into development. The launcher, the settings and quite a lot of the high-level emulation core work. Unfortunately, there is quite some lag when being used.

## What works so far
- Lock screen, home screen and glass look, with smooth open and close animations
- Add IPA, Recent app, game icons and names read from the IPA
- Settings: quality, display mode, FPS counter and corner, graphics backend, device model, language,
  RAM limit, time and date
- Games open in portrait or landscape, as the game asks
- Floating button to close a game and capture a screenshot
- Emulation core in C++ (now C-Sharp): Mach-O loader, ARMv6 interpreter (ARM, Thumb, VFP), C library functions
- Certain games

## Notes
Not affiliated with Apple. Use only games you own.
Inspired by the open-source touchHLE project.

(c) 7.0Transformers Editz
