package com.astralhle.app

import android.content.Context
import android.graphics.Bitmap
import android.net.Uri
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.util.Collections
import java.util.UUID
import java.util.zip.ZipEntry
import java.util.zip.ZipFile

data class Game(val id: String, val name: String, val hasIcon: Boolean, val bundleId: String = "")

/** Stores imported IPA files and the info shown on the home screen. */
object Library {
    private fun dir(c: Context) = File(c.filesDir, "games").apply { mkdirs() }
    fun ipaFile(c: Context, g: Game) = File(dir(c), g.id + ".ipa")
    fun iconFile(c: Context, g: Game) = File(dir(c), g.id + ".png")

    fun list(c: Context): List<Game> {
        val arr = JSONArray(Prefs.gamesJson(c))
        return (0 until arr.length()).map {
            val o = arr.getJSONObject(it)
            Game(o.getString("id"), o.getString("name"), o.optBoolean("icon", false), o.optString("bundle", ""))
        }
    }

    private fun save(c: Context, l: List<Game>) {
        val arr = JSONArray()
        l.forEach { arr.put(JSONObject().put("id", it.id).put("name", it.name).put("icon", it.hasIcon).put("bundle", it.bundleId)) }
        Prefs.setStr(c, "games", arr.toString())
    }

    fun remove(c: Context, g: Game) {
        ipaFile(c, g).delete(); iconFile(c, g).delete()
        if (Prefs.recentId(c) == g.id) Prefs.setStr(c, "recent", null)
        save(c, list(c).filter { it.id != g.id })
    }

    /**
     * Unpacks the game's whole .app folder to the cache, so the native core can read the executable,
     * the nib files, images and every other resource. Returns the executable inside that folder.
     */
    fun extractExecutable(c: Context, g: Game): File? {
        return try {
            ZipFile(ipaFile(c, g)).use { zip ->
                val entries = Collections.list(zip.entries())
                val plistEntry = entries.firstOrNull { infoRegex.matches(it.name) } ?: return null
                val appPrefix = plistEntry.name.removeSuffix("Info.plist")   // ends with '/'
                val info = Plist.parse(zip.getInputStream(plistEntry).readBytes())
                val exeName = info["CFBundleExecutable"] as? String ?: return null
                val bundleName = appPrefix.trimEnd('/').substringAfterLast('/')
                if (!bundleName.endsWith(".app", true)) return null
                // Drop the folder of an earlier run, so the cache holds one unpacked game at most.
                c.cacheDir.listFiles { f -> f.name.startsWith("app_") }?.forEach { it.deleteRecursively() }
                val out = File(File(c.cacheDir, "app_" + g.id), bundleName)
                out.mkdirs()
                for (e in entries) {
                    if (!e.name.startsWith(appPrefix) || e.isDirectory) continue
                    val rel = e.name.removePrefix(appPrefix)
                    if (rel.isEmpty() || rel.contains("..")) continue
                    val f = File(out, rel)
                    f.parentFile?.mkdirs()
                    zip.getInputStream(e).use { i -> f.outputStream().use { o -> i.copyTo(o) } }
                }
                val exe = File(out, exeName)
                if (!exe.isFile) return null
                exe
            }
        } catch (e: Exception) { null }
    }

    private val infoRegex = Regex("^Payload/[^/]+\\.app/Info\\.plist$")

    /** true = the game asks for portrait, false = landscape, null = the IPA does not say. */
    fun orientationOf(c: Context, g: Game): Boolean? {
        return try {
            ZipFile(ipaFile(c, g)).use { zip ->
                val e = Collections.list(zip.entries()).firstOrNull { infoRegex.matches(it.name) } ?: return null
                val info = Plist.parse(zip.getInputStream(e).readBytes())
                val single = info["UIInterfaceOrientation"] as? String
                val list = info["UISupportedInterfaceOrientations"] as? List<*>
                val s = single ?: (list?.firstOrNull() as? String)
                when {
                    s == null -> null
                    s.contains("Landscape") -> false
                    s.contains("Portrait") -> true
                    else -> null
                }
            }
        } catch (e: Exception) { null }
    }

    /** The game's own launch image (Default.png), if it has a real one. */
    fun splashOf(c: Context, g: Game): Bitmap? {
        return try {
            ZipFile(ipaFile(c, g)).use { zip ->
                val entries = Collections.list(zip.entries())
                val plist = entries.firstOrNull { infoRegex.matches(it.name) } ?: return null
                val appDir = plist.name.removeSuffix("Info.plist")
                val best = entries.filter {
                    it.name.startsWith(appDir) && it.name.removePrefix(appDir).let { n ->
                        !n.contains('/') && n.endsWith(".png", true) && (n.startsWith("Default", true) || n.startsWith("LaunchImage", true))
                    }
                }.maxByOrNull { it.size } ?: return null
                val bmp = IconDecoder.decode(zip.getInputStream(best).readBytes()) ?: return null
                if (bmp.width < 100 || bmp.height < 100) return null
                // ignore nearly black images (some games ship an empty Default.png)
                val tiny = Bitmap.createScaledBitmap(bmp, 8, 8, true); var sum = 0L
                for (y in 0 until 8) for (x in 0 until 8) { val p = tiny.getPixel(x, y); sum += ((p shr 16) and 255) + ((p shr 8) and 255) + (p and 255) }
                if (sum / (64 * 3) < 14) null else bmp
            }
        } catch (e: Exception) { null }
    }

    fun find(c: Context, id: String?): Game? = if (id == null) null else list(c).firstOrNull { it.id == id }

    private val bundleIdCache = HashMap<String, String>()

    /**
     * The app's own identifier (CFBundleIdentifier). The save folder is named after
     * it, as in touchHLE, so the same app finds its saves again when its IPA is
     * added a second time. Games imported before this field existed do not have it
     * in the library JSON, so read it from the IPA once and store it.
     */
    @Synchronized
    fun bundleId(c: Context, g: Game): String {
        if (g.bundleId.isNotBlank()) return g.bundleId
        bundleIdCache[g.id]?.let { return it }
        val id = try {
            ZipFile(ipaFile(c, g)).use { zip ->
                val e = Collections.list(zip.entries()).firstOrNull { infoRegex.matches(it.name) }
                if (e == null) "" else (Plist.parse(zip.getInputStream(e).readBytes())["CFBundleIdentifier"] as? String).orEmpty()
            }
        } catch (e: Exception) { "" }
        val clean = id.trim()
        if (clean.isNotEmpty()) {
            bundleIdCache[g.id] = clean
            save(c, list(c).map { if (it.id == g.id) it.copy(bundleId = clean) else it })
        }
        return clean
    }

    /** Names of the icon files that Info.plist lists, from old and new iOS keys. */
    private fun plistIconNames(info: Map<String, Any?>): List<String> {
        val out = LinkedHashSet<String>()
        fun add(name: String?) {
            val s = name?.trim().orEmpty()
            if (s.isEmpty()) return
            val png = if (s.endsWith(".png", true)) s else "$s.png"
            out += png
            if (!png.contains('@')) out += png.dropLast(4) + "@2x.png"
        }
        val icons = info["CFBundleIcons"] as? Map<*, *>
        val primary = icons?.get("CFBundlePrimaryIcon") as? Map<*, *>
        (primary?.get("CFBundleIconFiles") as? List<*>)?.forEach { add(it as? String) }
        add(primary?.get("CFBundleIconName") as? String)
        (info["CFBundleIconFiles"] as? List<*>)?.forEach { add(it as? String) }
        add(info["CFBundleIconFile"] as? String)
        return out.toList()
    }

    private val iconName = Regex("^(app)?icon([-_.@0-9].*)?\\.png$", RegexOption.IGNORE_CASE)

    /**
     * The game's own icon. Files named in Info.plist win. Old games have no icon
     * keys, so pick the largest top-level PNG whose name starts with "Icon"
     * (Icon.png, Icon@2x.png, Icon-Small.png, Icon-72.png). Menu art that only
     * holds "icon" in its name, like Cut the Rope's menu_audio_icons_hd.png,
     * must not match.
     */
    private fun pickIcon(entries: List<ZipEntry>, appDir: String, info: Map<String, Any?>): ZipEntry? {
        val top = entries.filter {
            !it.isDirectory && it.name.startsWith(appDir) && !it.name.removePrefix(appDir).contains('/')
        }
        val byName = top.associateBy { it.name.removePrefix(appDir) }
        val listed = plistIconNames(info).mapNotNull { byName[it] }
        if (listed.isNotEmpty()) return listed.maxByOrNull { it.size }
        return top.filter { iconName.matches(it.name.removePrefix(appDir)) }.maxByOrNull { it.size }
    }

    /** Writes the home-screen copy of an icon: a 256 x 256 PNG. */
    private fun saveIcon(c: Context, id: String, bmp: Bitmap?): Boolean {
        if (bmp == null) return false
        val scaled = Bitmap.createScaledBitmap(bmp, 256, 256, true)
        iconFile(c, Game(id, "", true)).outputStream().use { scaled.compress(Bitmap.CompressFormat.PNG, 100, it) }
        return true
    }

    private const val ICON_REV = 2

    /**
     * Older builds saved the largest PNG with "icon" in its name, so Cut the Rope
     * 1.6 showed menu_audio_icons_hd.png as its icon. Read the saved icons once
     * more with the new rule. Returns true when a game may have a new picture.
     */
    fun repairIcons(c: Context): Boolean {
        if (Prefs.getInt(c, "iconRev", 1) >= ICON_REV) return false
        val games = list(c)
        var changed = false
        val fixed = games.map { g ->
            val ipa = ipaFile(c, g)
            if (!ipa.isFile) return@map g
            val bmp = try {
                ZipFile(ipa).use { zip ->
                    val entries = Collections.list(zip.entries())
                    val plist = entries.firstOrNull { infoRegex.matches(it.name) } ?: return@use null
                    val appDir = plist.name.removeSuffix("Info.plist")
                    val info = Plist.parse(zip.getInputStream(plist).readBytes())
                    val e = pickIcon(entries, appDir, info) ?: return@use null
                    IconDecoder.decode(zip.getInputStream(e).readBytes())
                }
            } catch (e: Exception) { null }
            if (saveIcon(c, g.id, bmp)) changed = true else iconFile(c, g).delete()
            val g2 = g.copy(hasIcon = bmp != null)
            if (g2.hasIcon != g.hasIcon) changed = true
            g2
        }
        if (fixed != games) save(c, fixed)
        Prefs.setInt(c, "iconRev", ICON_REV)
        return changed
    }

    /** Copies the IPA into app storage and reads its name and icon. Run off the UI thread. */
    fun import(c: Context, uri: Uri, fallbackName: String): Game {
        val id = UUID.randomUUID().toString()
        val ipa = File(dir(c), "$id.ipa")
        val input = c.contentResolver.openInputStream(uri) ?: throw IllegalStateException("Cannot open file")
        input.use { i -> ipa.outputStream().use { o -> i.copyTo(o) } }
        try {
            return ZipFile(ipa).use { zip ->
                val entries = Collections.list(zip.entries())
                val plistEntry = entries.firstOrNull { Regex("^Payload/[^/]+\\.app/Info\\.plist$").matches(it.name) }
                    ?: throw IllegalStateException("This is not a valid IPA file")
                val appDir = plistEntry.name.removeSuffix("Info.plist")
                val info = Plist.parse(zip.getInputStream(plistEntry).readBytes())
                val name = ((info["CFBundleDisplayName"] ?: info["CFBundleName"]) as? String)
                    ?.takeIf { it.isNotBlank() } ?: fallbackName

                val iconEntry = pickIcon(entries, appDir, info)
                val bmp = iconEntry?.let { IconDecoder.decode(zip.getInputStream(it).readBytes()) }
                val hasIcon = saveIcon(c, id, bmp)
                val bundleId = (info["CFBundleIdentifier"] as? String)?.trim().orEmpty()
                val game = Game(id, name, hasIcon, bundleId)
                save(c, list(c) + game)
                game
            }
        } catch (e: Exception) {
            ipa.delete()
            throw e
        }
    }
}
