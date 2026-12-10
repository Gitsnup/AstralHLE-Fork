#include <jni.h>
#include <string>
#include "core.h"

// The Java side unpacks the game's whole .app folder and passes the executable inside it. The core
// then finds the nib files and images next to that file, and maps /<name>.app/... guest paths to it.
extern "C" JNIEXPORT jstring JNICALL
Java_com_astralhle_app_AstralCore_run(JNIEnv* env, jclass, jstring execPath, jstring deviceModel, jlong maxInsns, jint ramLimitMb, jboolean forceRun) {
  const char* path = env->GetStringUTFChars(execPath, nullptr);
  const char* dev = env->GetStringUTFChars(deviceModel, nullptr);
  std::string report;
  try {
    astral::Core core;
    core.device_model = dev;
    std::string exe(path ? path : "");
    size_t slash = exe.rfind('/');
    if (slash != std::string::npos && slash > 0) {
      core.bundle_dir = exe.substr(0, slash);
      std::string name = core.bundle_dir.substr(core.bundle_dir.rfind('/') + 1);
      if (name.size() > 4 && name.compare(name.size() - 4, 4, ".app") == 0) name.resize(name.size() - 4);
      if (!name.empty()) core.app_name = name;
    }
    if (ramLimitMb > 0) core.ram_limit_mb = (uint32_t)ramLimitMb;
    core.force_run = (forceRun == JNI_TRUE);
    report = core.run_report(path, (uint64_t)maxInsns);
  } catch (const std::exception& e) {
    report = std::string("The native core stopped with an error: ") + e.what();
  } catch (...) {
    report = "The native core stopped with an unknown error.";
  }
  env->ReleaseStringUTFChars(execPath, path);
  env->ReleaseStringUTFChars(deviceModel, dev);
  // The report can contain bytes copied from the game's memory. Keep it plain ASCII so the JVM never rejects it.
  for (char& ch : report) {
    unsigned char u = (unsigned char)ch;
    if (u >= 0x80 || (u < 0x20 && ch != '\n' && ch != '\t')) ch = '?';
  }
  return env->NewStringUTF(report.c_str());
}
