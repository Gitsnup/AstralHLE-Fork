# AstralHLE C# port — rules and shared API

This folder is a C# rewrite of the AstralHLE app. The C++ core in `app_old/src/main/cpp`
is the reference: every C# file is a faithful, line-by-line port of one or more C++
files. Keep the C++ names for fields, methods and global helpers (snake_case), so
code can be checked against the C++ source easily.

Project: `src/AstralHLE.Core/AstralHLE.Core.csproj` (net8.0, unsafe allowed,
implicit usings on, nullable off). Namespace: `AstralHLE`.

## Ground rules

1. One `partial class Core` holds all the state and the ported methods.
   Fields and nested types already exist in `Core.Fields.cs` (port of `core.h`).
   Do NOT redeclare fields that are in `Core.Fields.cs`.
2. C++ free functions that take `Core&` are instance methods of `Core` with the
   `Core&` parameter dropped (add `Core c` → call `c.foo(x)`; inside a Core method
   just `foo(x)`). This includes the helpers from `objc_internal.h` and
   `uikit_detail.h` (see the list below).
3. C++ `install_xxx(Core& c)` / `install_xxx(Fwd& F)` become instance methods of
   `Core`: `void install_xxx()` and `void install_xxx(Fwd F)`.
4. File-local helpers (C++ `static` functions, anonymous-namespace functions,
   constants, structs, file-scope `static` variables) MUST be wrapped in a nested
   static class named `<File>Local` inside `Core` (e.g. `Core.HleLocal`,
   `Core.ObjcUtilLocal`, `Core.UikitLocal`) or given names prefixed with the file
   name. Do not add generic private helper names directly to `Core`: another file
   may have the same name. Static local variables become fields of that class.
5. C++ lambdas `[](Core& c) { ... }` become C# lambdas `(Core c) => { ... }` of
   type `HleFn` (`public delegate void HleFn(Core c)`). `F["Class|sel"] = ...`
   works the same with `Fwd` (indexer) and with `Dictionary<string, HleFn>`.
6. KEEP the C++ name of the method being ported even when a C# keyword collides:
   use `@` (e.g. C++ local `in` → `@in`, `params` → `@params`, `out` → `@out`,
   `ref` → `@ref`, `object` → `obj`). Renaming a few local variables is fine.
7. `std::string` → `string` (Latin1 byte strings: `Encoding.Latin1`). C# strings
   are immutable: use `StringBuilder` (`sb.Append(...)`) or `+=` for building.
   `c.log` and `c.watch_drain` are `StringBuilder` in C# (`c.log.Append(x)`,
   `c.log.ToString()`, `c.log.Clear()`). `std::vector<uint8_t>` → `byte[]` for
   buffers passed between functions (`nsdata(byte[])`, `read_bundle_file(...,
   out byte[])`, ...), `List<byte>` for `c.ui_fb` and `Memory`-like growing buffers.
   `std::vector<T>` → `List<T>` in general; `std::map` → `SortedDictionary` when
   order matters, else `Dictionary`; `std::set` → `HashSet`.
8. Integer types: `uint8_t`→`byte`, `int8_t`→`sbyte`, `uint16_t`→`ushort`,
   `int16_t`→`short`, `uint32_t`→`uint`, `int32_t`→`int`, `uint64_t`→`ulong`,
   `int64_t`→`long`, `size_t`→`int` (or `uint` where it mixes with uint32).
   Casts that C++ does implicitly need explicit casts in C#. Unsigned wrap-around
   is the default (unchecked) in C#. C++ `char` signedness: use `sbyte` where the
   C++ code compares it as signed, otherwise `byte`.
9. `printf`/`snprintf`/`fprintf(stderr, ...)` → `string.Format`/interpolation:
   e.g. `$"0x{v:x8}"`, `$"{v}"`. `stderr` output: `Console.Error.Write(...)`.
   Do not add new log lines that the C++ code does not have.
10. `getenv("X")` → `Environment.GetEnvironmentVariable("X")` (null when unset).
11. No `goto` into scopes; no `switch` on strings in old style — normal C# switch
    is fine. `for (;;)` is fine.
12. Missing C++ includes in C#: add the `using` lines the file needs at the top
    (`System`, `System.Collections.Generic`, `System.Linq`, `System.Text`,
    `System.IO`, `System.Runtime.InteropServices`, `System.Text.RegularExpressions`).

## Third-party libraries (replacements for the vendored C headers)

- `stb_image.h` → `Png.load(byte[] data, out int w, out int h)` returns RGBA
  `byte[]` (null on failure) — file `Png.cs`.
  (`stbi_load_from_memory(data, len, &w, &h, &comp, 4)` + `stbi_image_free(p)`.)
- `stb_image_write.h` → `Png.write(string path, byte[] rgba, int w, int h)` returns
  bool — file `Png.cs`. (`stbi_write_png(path, w, h, 4, data, w*4)`.)
- `stb_truetype.h` → namespace `StbTrueTypeSharp`, class `StbTrueType` (static,
  `unsafe` methods): `stbtt_GetFontOffsetForIndex(byte* data, int index)`,
  `stbtt_InitFont(StbTrueType.stbtt_fontinfo info, byte* data, int offset)`,
  `stbtt_ScaleForPixelHeight(info, float)`,
  `stbtt_GetCodepointHMetrics(info, int cp, int* adv, int* lsb)`,
  `stbtt_GetCodepointBitmap(info, float sx, float sy, int cp, int* w, int* h, int* xoff, int* yoff)`
  → returns `byte*`,
  `stbtt_FreeBitmap(byte* bitmap, void* userdata)`,
  `stbtt_GetFontVMetrics(info, int* ascent, int* descent, int* lineGap)`.
  The font file bytes must be pinned (`fixed (byte* p = face.data)`) for these calls.
- `dr_mp3.h` → NuGet `NLayer`: `new NLayer.MpegFile(Stream stream)`;
  `mpeg.ReadSamplesInt16(byte[] buf, int index, int count)` (count = bytes of the
  buffer; returns bytes read, 0 at end); `mpeg.SampleRate`, `mpeg.Channels`.
  Test it with the harness if you can (`dotnet run` is set up in the project).

## Shared helper map (owner file, C# signature)

Already written:
- `Memory.cs`: `Memory` (read8/16/32, write8/16/32, write_bytes, read_bytes, fill,
  cstring, map, mapped, add_auto) and `static class G` (`g_watch_addr`,
  `g_watch_log` (StringBuilder), `g_ww_addr`, `g_ww_val`, `g_ww_active`, `g_ww_pc`,
  `ww_hit`).
- `Core.Fields.cs`: all `Core` fields, nested types (`TouchEvent`, `ObjcClass`,
  `MethodHit`, `AnimDone`, `NotifObserver`, `PendingNotif`, `GuestThread`,
  `MainCall`, `ControlTarget`, `AudioFileInfo`, `AudioQueueState`, `AudioDone`,
  `AlSource`, `PairF`, `PairU`), `HleFn`, `Fwd`, and inline helpers (`arg`,
  `oarg`, `ret`, `ret64`, `guest_size`, `budget_limit`, `live_session`,
  `request_exit`, `float_to_bits`).
- `Png.cs`: `Png.load`, `Png.write`.

From other files (do not redefine; just call):

- **Core.cs** (owner: core agent):
  `Core()` ctor, `CrashTrail` static class: `CrashTrail.start(string dir)`,
  `CrashTrail.beat(ulong frame, string tail)`, `CrashTrail.clear()`;
  Core methods: `uint guest_alloc(uint size)`, `void guest_free(uint p)`,
  `uint alloc_cstr(string s)`, `void out(string s)`, `uint trap_addr(string name)`,
  `uint data_symbol(string name, out bool is_data)`, `uint symbol_addr(string name)`,
  `void run_module_init()`, `bool load_file(string path)`, `bool image_read(uint va,
  uint n, byte[] outBuf)` (outBuf may be null? no: caller passes a buffer of n
  bytes; returns true on success), `string symbol_near(uint addr)`,
  `void setup_stack()`, `void bind_all()`, `void log_objc_summary()`.
- **CoreRun.cs** (owner: core-run agent):
  `uint call_guest(uint addr, params uint[] args)`, `bool dispatch_trap()`,
  `Stop pump(ulong limit_icount)`, `string run_report(string
  path, ulong max_insns)`, `bool start_session(string path, ulong max_insns)`,
  `bool step_frame()`, `void run_audio_callbacks()`, `void post_touch(float x,
  float y)`, `void post_touch_down(float x, float y)`, `void post_touch_move(float
  x, float y)`, `void post_touch_up(float x, float y)`, `string session_report()`,
  `float oargf(int i)`, `void apply_section_relocs()`.
- **Hle.cs** (owner: hle agent): `string format_c(uint fmt, int first_slot, uint
  va_list_ptr, bool use_va)`, `void install_hle()`.
- **Objc.cs** (owner: objc agent): `uint load_image(string name)`,
  `void load_objc_classes()`, `void run_objc_load()`, `uint objc_class_addr(string
  cls)`, `uint objc_superclass(uint cls_addr)`, `uint objc_ivar_offset(string cls,
  string name)`, `string objc_class_name_at(uint addr)`, `uint
  objc_new_object(string cls, uint bytes = 16)`, `uint objc_sel_addr(string sel)`,
  `bool objc_responds_to(string cls, string sel)`, `int objc_send(uint self, uint
  sel_ptr, uint super_start = 0)`, `uint objc_call(uint self_or_class, string sel,
  params uint[] args)`.
- **ObjcUtil.cs** (owner: objcutil agent): static `string hex(uint v)`,
  `static float f32b(uint b)`, `static float fbits(uint b)`, `static uint b32(float
  f)`; instance `uint nsstring(string s)`, `string nsstring_read(uint obj)`, `uint
  nsdata(byte[] bytes)`, `string host_path(string gpath, bool write = false)`,
  `bool prepare_sandbox()`, `bool read_host_file(string path, out byte[] outBytes)`,
  `uint read_file_as_nsdata(string gpath)`, `uint image_from_file(string gpath)`,
  `uint cg_context(uint data, uint w, uint h, uint bpr)`, `uint nsarray(List<uint>
  items)` (also overload for `uint[]`), `void nsarray_append(uint self, uint
  value)`, `void set_rect(uint obj, float x, float y, float w, float h)`, `void
  get_rect(uint obj, float[] r)`, `void write_rect(uint dest, float x, float y,
  float w, float h)`, `bool read_bundle_file(string path, out byte[] outBytes)`.
- **Cpu.cs** (owner: cpu agent): `static class Const { TRAP_BASE, TRAP_END,
  RET_SENTINEL }`; `enum Stop { Running, Limit, Trap, Undefined, Fault, Swi,
  Returned }`; `class Cpu` with `uint[] r`, `bool N,Z,C,V,thumb`, `uint tls`,
  `uint[] s`, `uint fpscr`, `ulong icount`, `Memory mem`, `uint last_insn,
  trap_index, swi_num`, `uint[] ring`, `uint ringpos`, `uint prev_pc`, `bool
  prev_thumb`, `string undef_note`, `Stop run(ulong max)`, `return_from_trap()`,
  private `step_arm/step_thumb/step_vfp/step_vfp_impl/cond_pass/set_nz`.
- **Macho.cs** (owner: cpu agent): classes `Segment`, `Section`, `Sym`, `ExtReloc`,
  `MachInfo` (with `arch_name()`), static `MachInfo.parse_macho(byte[] file,
  MachInfo outInfo)`.
- **Crypto.cs** (owner: objcutil agent): static class `Crypto` with `void
  sha1(byte[] data, int len, byte[] out20)` and `int aes_crypt(bool decrypt, bool
  ecb, bool pad, byte[] key, int keylen, byte[] iv, byte[] input, int inlen, byte[]
  output, int outlen, out int moved)`.
- **Audio.cs** (owner: audio agent): `sealed class AudioClip { List<short> pcm;
  uint rate, channels; uint frames(); }`; static `AudioEngine.decode_audio(byte[]
  data, out AudioClip outClip)`; `class AudioEngine` with `const uint kRate =
  44100, kChannels = 2`, `void mix(uint frames)`, `uint read(short[] outSamples,
  uint maxSamples)`, `uint available()`, `int play(AudioClip clip, float gain =
  1.0f, bool loop = false)`, `int open_stream(uint rate, uint channels, float gain
  = 1.0f)`, `bool append(int voice, short[] samples, int count)`, `void stop(int
  voice)`, `bool playing(int voice)`, `void set_gain(int voice, float gain)`,
  `void set_loop(int voice, bool loop)`, `ulong mixed_frames()`, `ulong
  voices_started()`, `int peak()`, `string stats()`.
- **Gl.cs / Pvrtc.cs** (owner: gl agent): `sealed class GlCtx` (fields of gles.h,
  `resize_fb`, `update_mvp`, ctor sets matrices identity), `GlTexture`; Core
  methods `void install_gl_hle()`, `bool gl_dump_png(string path)`; static class
  `Pvrtc` with the PVRTC decoder (namespace `pvrtc` in gles.cpp).
- **ObjcHle.cs** (owner: objchle agent): `void install_objc_hle()`; calls
  `install_uikit_hle()`, `install_objc_hle_ui(F)`, `install_objc_hle_data(F)`,
  `install_objc_hle_audio(F)`, `install_objc_hle_runtime(F)`.
- **ObjcHleRuntime.cs** (same owner): `static string eh_code_tag()`,
  `void install_objc_hle_runtime(Fwd F)`.
- **ObjcHleUi.cs** (owner: objcui agent): `void install_objc_hle_ui(Fwd F)`,
  `void start_guest_thread(uint receiver, uint sel, uint arg, uint tag = 0)`,
  `void start_guest_function(uint fn, uint arg)`, `bool thread_tick()`, `void
  run_frame()`.
- **ObjcHleData.cs** (owner: objcdata agent): `void install_objc_hle_data(Fwd F)`,
  `void post_notification(string name, uint obj, bool to_all)`.
- **ObjcHleAudio.cs** (owner: audio agent): `void install_objc_hle_audio(Fwd F)`.
- **Uikit.cs** (owner: uikit agent): `void blend(int x, int y, byte r, byte g,
  byte b, byte a)`, `void fill_rect(float x, float y, float w, float h, byte r,
  byte g, byte b, byte a)`, `void draw_image(uint img, float x, float y, float w,
  float h)`, `string str_of(uint obj)`, `void draw_text(string s, float x, float y,
  float w, float h, byte r, byte g, byte b, byte a, float font_size, bool center =
  false)`, `void color_of(uint col, out byte r, out byte g, out byte b, out byte
  a)`, `void draw_view(uint v, float ox, float oy)`, `uint view_hit_test(uint v,
  float x, float y)`, `void tap_controls(float x, float y)`, `void
  make_window_landscape()`, `uint cg_context(uint w, uint h)` (2-arg overload).
- **UikitInstall.cs / UikitMethods.cs** (owner: uikit agent):
  `void install_uikit_hle()`, `void install_uikit_views()`.
- **UikitRender.cs** (owner: uikit agent): `int present_rotation()`, `void
  render_ui()`, `void layout_guest_views()`, `bool save_ui_png(string path)`.
- **Nib.cs** (owner: nib agent): static `bool read_plist_string(string path,
  string key, out string outVal)`, `bool nib_path(string name, out string outPath)`,
  `bool load_nib(string path, uint owner, out uint out_view, string owner_class =
  "", uint[] out_window = null)` (out_window null or 1-element array).
  Helper `load_nib` in nib.cpp is called as: `load_nib(c, path, owner, &view)` →
  `load_nib(path, owner, out view)`; `load_nib(c, path, del, nullptr, dname,
  &win)` → `load_nib(path, del, out _, dname, win)` with `uint[] win = new
  uint[1];`.

## File ownership (do not edit files outside your list)

| C# file | C++ source |
|---|---|
| Core.cs | core.cpp |
| CoreRun.cs | core_run.cpp |
| Hle.cs | hle.cpp |
| Objc.cs | objc.cpp |
| ObjcUtil.cs | objc_util.cpp |
| Crypto.cs | crypto.cpp |
| Cpu.cs, Macho.cs | cpu.cpp, macho.cpp |
| Gl.cs, Pvrtc.cs | gles.cpp |
| Audio.cs, ObjcHleAudio.cs | audio.cpp, objc_hle_audio.cpp |
| ObjcHle.cs, ObjcHleRuntime.cs | objc_hle.cpp, objc_hle_runtime.cpp |
| ObjcHleUi.cs | objc_hle_ui.cpp |
| ObjcHleData.cs | objc_hle_data.cpp |
| Uikit.cs, UikitInstall.cs, UikitMethods.cs, UikitRender.cs | uikit.cpp, uikit_install.cpp, uikit_methods.cpp, uikit_render.cpp |
| Nib.cs | nib.cpp |
| AstralHLE.Cli/*.cs | core-tests/*.cpp |
| AstralHLE.Core/Memory.cs, Core.Fields.cs, Png.cs | (already written) |

## Notes for specific files

- `Core.cpu.r[]` is a managed `uint[]`. `G.g_ww_pc` must point at `cpu.r[15]`:
  pin the array with `GCHandle.Alloc(r, GCHandleType.Pinned)` in `Cpu.run` when the
  watch is active, set `G.g_ww_pc = (uint*)handle.AddrOfPinnedObject() + 15`, and
  free the handle at the end of `run`.
- `objc_hle_ui.cpp` uses `g_watch_buf` (static std::string) with `g_watch_log =
  &g_watch_buf`: in C# `G.g_watch_log` is a `StringBuilder`; keep a static
  `StringBuilder` in `ObjcHleUiLocal` and assign it to `G.g_watch_log`.
- `Core::objc_call(self, "sel", {a, b})` → `c.objc_call(self, "sel", a, b)`;
  `Core::call_guest(c, addr, {a, b})` → `c.call_guest(addr, a, b)`.
- `std::vector<uint8_t>` data from guest memory: use `byte[] buf = new
  byte[n]; mem.read_bytes(addr, buf, n)` and `mem.write_bytes(addr, buf, n)`.
- `sizeof` on structs for guest allocations: keep the C++ sizes in bytes.
- In `gles.cpp` the PVRTC decoder is `namespace pvrtc` (C++); put it in `Pvrtc.cs`
  as `public static unsafe class Pvrtc` — or keep the translated functions as
  static methods; the GL code calls `pvrtc::decompress(...)` → `Pvrtc.decompress(...)`.
