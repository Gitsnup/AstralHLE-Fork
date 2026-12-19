package com.astralhle.app

/** Bridge to the native emulation core (C++). */
object AstralCore {
    private var loaded = false
    private var loadError: String? = null

    @JvmStatic external fun run(execPath: String, deviceModel: String, maxInsns: Long, ramLimitMb: Int, forceRun: Boolean, sandbox: String): String

    // ---- live session: boot the game, then step one frame per call.
    @JvmStatic external fun sessionStart(execPath: String, deviceModel: String, maxInsns: Long, ramLimitMb: Int, forceRun: Boolean, fps: Int, fbW: Int, fbH: Int, sandbox: String): Boolean
    @JvmStatic external fun sessionStep(): Boolean
    @JvmStatic external fun sessionWidth(): Int
    @JvmStatic external fun sessionHeight(): Int
    @JvmStatic external fun sessionFrame(out: IntArray): Boolean
    @JvmStatic external fun sessionTouch(x: Float, y: Float, phase: Int)
    @JvmStatic external fun sessionAudioRate(): Int
    @JvmStatic external fun sessionAudioChannels(): Int
    @JvmStatic external fun sessionAudioRead(out: ShortArray): Int
    @JvmStatic external fun sessionReport(): String
    @JvmStatic external fun sessionEnd()

    @Synchronized
    fun ensureLoaded(): Boolean {
        if (loaded) return true
        return try { System.loadLibrary("astralcore"); loaded = true; true } catch (t: Throwable) { loadError = t.message; false }
    }

    fun error(): String = loadError ?: "unknown error"
}
