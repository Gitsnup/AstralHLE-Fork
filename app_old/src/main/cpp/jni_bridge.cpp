#include <jni.h>
#include <string>
#include "core.h"
#include "objc_internal.h"

// The Java side unpacks the game's whole .app folder and passes the executable inside it. The core
// then finds the nib files and images next to that file, and maps /<name>.app/... guest paths to it.
namespace {

void setup_core(astral::Core& core, const std::string& exe, const char* dev, const char* sandbox,
                jint ramLimitMb, jboolean forceRun, jint fps = 0) {
  core.device_model = dev ? dev : "";
  // Everything the game writes (saves, settings, screenshots) goes here.
  core.sandbox_dir = sandbox ? sandbox : "";
  // The frame rate the app steps. One frame is one 1/fps step of emulated time.
  core.frame_hz = fps > 0 ? (uint32_t)fps : 60;
  size_t slash = exe.rfind('/');
  if (slash != std::string::npos && slash > 0) {
    core.bundle_dir = exe.substr(0, slash);
    std::string name = core.bundle_dir.substr(core.bundle_dir.rfind('/') + 1);
    if (name.size() > 4 && name.compare(name.size() - 4, 4, ".app") == 0) name.resize(name.size() - 4);
    if (!name.empty()) core.app_name = name;
  }
  if (ramLimitMb > 0) core.ram_limit_mb = (uint32_t)ramLimitMb;
  core.force_run = (forceRun == JNI_TRUE);
  // The app runs like the headless harness: a guest assertion must be logged and
  // left behind, not end the session. With force run off it still stops after a
  // few repeats, so a stuck game cannot spin.
  core.assert_nonfatal = core.force_run;
  astral::prepare_sandbox(core);
}

// The report can contain bytes copied from the game's memory. Keep it plain ASCII so the JVM never rejects it.
void sanitize(std::string& s) {
  for (char& ch : s) {
    unsigned char u = (unsigned char)ch;
    if (u >= 0x80 || (u < 0x20 && ch != '\n' && ch != '\t')) ch = '?';
  }
}

astral::Core* g_session = nullptr;   // live game owned by the Android app

}  // namespace

extern "C" JNIEXPORT jstring JNICALL
Java_com_astralhle_app_AstralCore_run(JNIEnv* env, jclass, jstring execPath, jstring deviceModel, jlong maxInsns, jint ramLimitMb, jboolean forceRun, jstring sandbox) {
  const char* path = env->GetStringUTFChars(execPath, nullptr);
  const char* dev = env->GetStringUTFChars(deviceModel, nullptr);
  const char* box = env->GetStringUTFChars(sandbox, nullptr);
  std::string report;
  try {
    astral::Core core;
    std::string exe(path ? path : "");
    setup_core(core, exe, dev, box, ramLimitMb, forceRun);
    report = core.run_report(exe, (uint64_t)maxInsns);
  } catch (const std::exception& e) {
    report = std::string("The native core stopped with an error: ") + e.what();
  } catch (...) {
    report = "The native core stopped with an unknown error.";
  }
  env->ReleaseStringUTFChars(execPath, path);
  env->ReleaseStringUTFChars(deviceModel, dev);
  env->ReleaseStringUTFChars(sandbox, box);
  sanitize(report);
  return env->NewStringUTF(report.c_str());
}

// ---- live session: boot once, then step one frame per call and copy the picture out.
extern "C" JNIEXPORT jboolean JNICALL
Java_com_astralhle_app_AstralCore_sessionStart(JNIEnv* env, jclass, jstring execPath, jstring deviceModel, jlong maxInsns, jint ramLimitMb, jboolean forceRun, jint fps, jint fbW, jint fbH, jstring sandbox) {
  const char* path = env->GetStringUTFChars(execPath, nullptr);
  const char* dev = env->GetStringUTFChars(deviceModel, nullptr);
  const char* box = env->GetStringUTFChars(sandbox, nullptr);
  bool ok = false;
  try {
    if (g_session) { delete g_session; g_session = nullptr; }
    std::string exe(path ? path : "");
    g_session = new astral::Core();
    setup_core(*g_session, exe, dev, box, ramLimitMb, forceRun, fps);
    // The screen size the game asks for, from the IPA's orientation: the core
    // composes the picture at that size, so a landscape game is not squeezed
    // into a portrait frame.
    if (fbW > 0 && fbH > 0) { g_session->ui_fb_w = (uint32_t)fbW; g_session->ui_fb_h = (uint32_t)fbH; }
    astral::crash_trail_start(g_session->sandbox_dir);
    ok = g_session->start_session(exe, (uint64_t)maxInsns);
  } catch (...) {
    ok = false;
  }
  env->ReleaseStringUTFChars(execPath, path);
  env->ReleaseStringUTFChars(deviceModel, dev);
  env->ReleaseStringUTFChars(sandbox, box);
  return ok ? JNI_TRUE : JNI_FALSE;
}

extern "C" JNIEXPORT jboolean JNICALL
Java_com_astralhle_app_AstralCore_sessionStep(JNIEnv*, jclass) {
  if (!g_session) return JNI_FALSE;
  try {
    bool ok = g_session->step_frame();
    if (ok && g_session->frames_run % 10 == 0) {
      const std::string& log = g_session->log;
      astral::crash_trail_beat(g_session->frames_run, log);
    }
    return ok ? JNI_TRUE : JNI_FALSE;
  } catch (...) {
    return JNI_FALSE;
  }
}

extern "C" JNIEXPORT jint JNICALL
Java_com_astralhle_app_AstralCore_sessionWidth(JNIEnv*, jclass) {
  return g_session ? (jint)g_session->ui_fb_w : 0;
}

extern "C" JNIEXPORT jint JNICALL
Java_com_astralhle_app_AstralCore_sessionHeight(JNIEnv*, jclass) {
  return g_session ? (jint)g_session->ui_fb_h : 0;
}

// Copies the composed frame into the caller's int array as 0xAARRGGBB.
extern "C" JNIEXPORT jboolean JNICALL
Java_com_astralhle_app_AstralCore_sessionFrame(JNIEnv* env, jclass, jintArray out) {
  if (!g_session || !out) return JNI_FALSE;
  uint32_t w = g_session->ui_fb_w, h = g_session->ui_fb_h;
  const std::vector<uint8_t>& fb = g_session->ui_fb;
  if (fb.size() < (size_t)w * h * 4 || env->GetArrayLength(out) < (jsize)(w * h)) return JNI_FALSE;
  jint* px = env->GetIntArrayElements(out, nullptr);
  if (!px) return JNI_FALSE;
  for (uint32_t i = 0; i < w * h; i++) {
    const uint8_t* p = &fb[(size_t)i * 4];
    px[i] = (jint)(0xFF000000u | ((uint32_t)p[0] << 16) | ((uint32_t)p[1] << 8) | p[2]);
  }
  env->ReleaseIntArrayElements(out, px, 0);
  return JNI_TRUE;
}

// phase: 0 = finger down, 1 = finger moved, 2 = finger up. A press stays down
// across frames, so the game sees a drag and not a series of taps.
extern "C" JNIEXPORT void JNICALL
Java_com_astralhle_app_AstralCore_sessionTouch(JNIEnv*, jclass, jfloat x, jfloat y, jint phase) {
  if (!g_session) return;
  if (phase == 0) g_session->post_touch_down((float)x, (float)y);
  else if (phase == 1) g_session->post_touch_move((float)x, (float)y);
  else g_session->post_touch_up((float)x, (float)y);
  // A crash can happen in the frame that takes the tap, so mark the trail now.
  astral::crash_trail_beat(g_session->frames_run, g_session->log + "\n[trail] touch " +
                           std::to_string((int)x) + "," + std::to_string((int)y) + " phase " + std::to_string((int)phase));
}

// ---- sound: the app drains the mixed stream into an AudioTrack.
extern "C" JNIEXPORT jint JNICALL
Java_com_astralhle_app_AstralCore_sessionAudioRate(JNIEnv*, jclass) {
  return g_session ? (jint)astral::AudioEngine::kRate : 0;
}

extern "C" JNIEXPORT jint JNICALL
Java_com_astralhle_app_AstralCore_sessionAudioChannels(JNIEnv*, jclass) {
  return g_session ? (jint)astral::AudioEngine::kChannels : 0;
}

// Copies up to out.length interleaved 16-bit samples; returns how many were written.
extern "C" JNIEXPORT jint JNICALL
Java_com_astralhle_app_AstralCore_sessionAudioRead(JNIEnv* env, jclass, jshortArray out) {
  if (!g_session || !out) return 0;
  jsize len = env->GetArrayLength(out);
  if (len <= 0) return 0;
  jshort* p = env->GetShortArrayElements(out, nullptr);
  if (!p) return 0;
  uint32_t n = 0;
  try {
    n = g_session->audio.read((int16_t*)p, (uint32_t)len);
  } catch (...) {
    n = 0;
  }
  env->ReleaseShortArrayElements(out, p, 0);
  return (jint)n;
}

extern "C" JNIEXPORT jstring JNICALL
Java_com_astralhle_app_AstralCore_sessionReport(JNIEnv* env, jclass) {
  std::string report = g_session ? g_session->session_report() : std::string("The core is not running.");
  sanitize(report);
  return env->NewStringUTF(report.c_str());
}

extern "C" JNIEXPORT void JNICALL
Java_com_astralhle_app_AstralCore_sessionEnd(JNIEnv*, jclass) {
  astral::crash_trail_clear();
  delete g_session;
  g_session = nullptr;
}
