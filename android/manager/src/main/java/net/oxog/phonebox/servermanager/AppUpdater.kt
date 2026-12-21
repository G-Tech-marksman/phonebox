package net.oxog.phonebox.servermanager

import org.json.JSONArray
import java.io.BufferedInputStream
import java.io.File
import java.io.FileOutputStream
import java.net.HttpURLConnection
import java.net.URL
import java.nio.charset.StandardCharsets

/**
 * Checks / downloads PhoneBox artifacts from GitHub (Manager app, desk-panel APK, Windows agent EXE).
 */
object AppUpdater {
    private const val RELEASES_API =
        "https://api.github.com/repos/G-Tech-marksman/phonebox/releases?per_page=40"
    private const val MANAGER_VERSION_URL =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBox-Server-Manager.version"
    private const val MANAGER_APK_URL =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBox-Server-Manager.apk"
    private const val PHONE_VERSION_URL =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBox.version"
    private const val PHONE_APK_URL =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBox.apk"
    private const val AGENT_VERSION_URL =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBoxAgent.version"
    private const val AGENT_EXE_URL =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBoxAgent.exe"
    private const val PANEL_VERSION_URL =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBoxPanel.version"
    private const val PANEL_EXE_URL =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBoxPanel.exe"

    enum class Kind { MANAGER, PHONE_APK, AGENT_EXE, PANEL_EXE }

    data class Latest(
        val kind: Kind,
        val version: String,
        val downloadUrl: String,
        val fileName: String,
    )

    /** Manager channel: stable downloads/.version + .apk (always latest published Manager). */
    fun checkManager(): Latest? {
        val ver = fetchText(MANAGER_VERSION_URL)?.lineSequence()?.firstOrNull()?.trim().orEmpty()
        if (ver.isEmpty()) return null
        return Latest(Kind.MANAGER, ver, MANAGER_APK_URL, "PhoneBox-Server-Manager-$ver.apk")
    }

    /** Desk-panel phone APK channel: downloads/PhoneBox.version + PhoneBox.apk (1.0.x). */
    fun checkPhoneApk(): Latest? {
        val ver = fetchText(PHONE_VERSION_URL)?.lineSequence()?.firstOrNull()?.trim().orEmpty()
        if (ver.isEmpty()) return null
        return Latest(Kind.PHONE_APK, ver, PHONE_APK_URL, "PhoneBox-$ver.apk")
    }

    /** Windows agent EXE: downloads/PhoneBoxAgent.version + PhoneBoxAgent.exe (5.0.0+). */
    fun checkAgentExe(): Latest? {
        val ver = fetchText(AGENT_VERSION_URL)?.lineSequence()?.firstOrNull()?.trim().orEmpty()
        if (ver.isEmpty()) return null
        return Latest(Kind.AGENT_EXE, ver, AGENT_EXE_URL, "PhoneBoxAgent-$ver-win-x64.exe")
    }

    /** Windows Panel EXE: downloads/PhoneBoxPanel.version + PhoneBoxPanel.exe (2.0.0+). */
    fun checkPanelExe(): Latest? {
        val ver = fetchText(PANEL_VERSION_URL)?.lineSequence()?.firstOrNull()?.trim().orEmpty()
        if (ver.isEmpty()) return null
        return Latest(Kind.PANEL_EXE, ver, PANEL_EXE_URL, "PhoneBoxPanel-$ver-win-x64.exe")
    }

    /** Desk-panel APK + Windows EXE from recent GitHub releases (same idea as Settings › Updates). */
    fun checkCatalog(): Map<Kind, Latest> {
        val out = linkedMapOf<Kind, Latest>()
        checkManager()?.let { out[Kind.MANAGER] = it }
        checkPhoneApk()?.let { out[Kind.PHONE_APK] = it }
        checkAgentExe()?.let { out[Kind.AGENT_EXE] = it }
        checkPanelExe()?.let { out[Kind.PANEL_EXE] = it }
        val raw = fetchText(RELEASES_API) ?: return out
        val list = runCatching { JSONArray(raw) }.getOrNull() ?: return out

        var bestApk: Latest? = null
        var bestApkVer: String? = null
        var bestExe: Latest? = null
        var bestExeVer: String? = null
        var downloadsExe: Latest? = null
        var bestPanel: Latest? = null
        var bestPanelVer: String? = null
        var downloadsPanel: Latest? = null

        for (i in 0 until list.length()) {
            val rel = list.optJSONObject(i) ?: continue
            if (rel.optBoolean("draft", false)) continue
            val tag = rel.optString("tag_name").trim().trimStart('v', 'V')
            val assets = rel.optJSONArray("assets") ?: continue
            var apkUrl: String? = null
            var apkName: String? = null
            var plainApk: String? = null
            var exeUrl: String? = null
            var plainExe: String? = null
            var panelUrl: String? = null
            var plainPanel: String? = null
            for (j in 0 until assets.length()) {
                val a = assets.optJSONObject(j) ?: continue
                val name = a.optString("name")
                val url = a.optString("browser_download_url")
                if (name.isEmpty() || url.isEmpty()) continue
                when {
                    isManagerApk(name) -> { /* skip — Manager uses downloads channel */ }
                    name.equals("PhoneBox.apk", true) -> plainApk = url
                    isDeskApk(name) -> { apkUrl = url; apkName = name }
                    name.equals("PhoneBoxAgent.exe", true) -> plainExe = url
                    name.startsWith("PhoneBoxAgent-", true) && name.endsWith("-win-x64.exe", true) -> exeUrl = url
                    name.equals("PhoneBoxPanel.exe", true) -> plainPanel = url
                    name.startsWith("PhoneBoxPanel-", true) && name.endsWith("-win-x64.exe", true) -> panelUrl = url
                }
            }
            if (!out.containsKey(Kind.PHONE_APK)) {
                val deskUrl = apkUrl ?: plainApk
                if (deskUrl != null && looksLikePhoneBoxVersion(tag)) {
                    if (bestApkVer == null || compareSemver(tag, bestApkVer!!) > 0) {
                        bestApkVer = tag
                        bestApk = Latest(
                            Kind.PHONE_APK, tag, deskUrl,
                            apkName ?: "PhoneBox-$tag.apk",
                        )
                    }
                }
            }
            val agentUrl = exeUrl ?: plainExe
            if (agentUrl != null) {
                if (tag.equals("downloads", true)) {
                    downloadsExe = Latest(Kind.AGENT_EXE, "latest", AGENT_EXE_URL, "PhoneBoxAgent.exe")
                } else if (looksLikePhoneBoxVersion(tag)) {
                    if (bestExeVer == null || compareSemver(tag, bestExeVer!!) > 0) {
                        bestExeVer = tag
                        bestExe = Latest(
                            Kind.AGENT_EXE, tag, agentUrl,
                            if (exeUrl != null) nameFromUrl(agentUrl) else "PhoneBoxAgent-$tag-win-x64.exe",
                        )
                    }
                }
            }
            val panelAsset = panelUrl ?: plainPanel
            if (panelAsset != null) {
                if (tag.equals("downloads", true)) {
                    downloadsPanel = Latest(Kind.PANEL_EXE, "latest", PANEL_EXE_URL, "PhoneBoxPanel.exe")
                } else if (looksLikePhoneBoxVersion(tag)) {
                    if (bestPanelVer == null || compareSemver(tag, bestPanelVer!!) > 0) {
                        bestPanelVer = tag
                        bestPanel = Latest(
                            Kind.PANEL_EXE, tag, panelAsset,
                            if (panelUrl != null) nameFromUrl(panelAsset) else "PhoneBoxPanel-$tag-win-x64.exe",
                        )
                    }
                }
            }
        }
        if (!out.containsKey(Kind.PHONE_APK)) bestApk?.let { out[Kind.PHONE_APK] = it }
        if (!out.containsKey(Kind.AGENT_EXE)) {
            (bestExe ?: downloadsExe)?.let { out[Kind.AGENT_EXE] = it }
                ?: out.put(
                    Kind.AGENT_EXE,
                    Latest(Kind.AGENT_EXE, "latest", AGENT_EXE_URL, "PhoneBoxAgent.exe"),
                )
        }
        if (!out.containsKey(Kind.PANEL_EXE)) {
            (bestPanel ?: downloadsPanel)?.let { out[Kind.PANEL_EXE] = it }
                ?: out.put(
                    Kind.PANEL_EXE,
                    Latest(Kind.PANEL_EXE, "latest", PANEL_EXE_URL, "PhoneBoxPanel.exe"),
                )
        }
        return out
    }

    /** @deprecated use [checkManager] */
    fun checkLatest(): Latest? = checkManager()

    fun isNewer(latest: String, current: String): Boolean =
        compareSemver(latest.trim(), current.trim()) > 0

    fun downloadTo(file: File, url: String, onProgress: ((Int) -> Unit)? = null): Boolean {
        file.parentFile?.mkdirs()
        val tmp = File(file.absolutePath + ".part")
        if (tmp.exists()) tmp.delete()
        val conn = (URL(url).openConnection() as HttpURLConnection).apply {
            connectTimeout = 20_000
            readTimeout = 180_000
            instanceFollowRedirects = true
            setRequestProperty("User-Agent", "PhoneBox-ServerManager/${BuildConfig.VERSION_NAME}")
            setRequestProperty("Accept", "application/octet-stream,*/*")
        }
        try {
            if (conn.responseCode !in 200..299) return false
            val total = conn.contentLengthLong.takeIf { it > 0 }
            onProgress?.invoke(0)
            BufferedInputStream(conn.inputStream).use { input ->
                FileOutputStream(tmp).use { out ->
                    val buf = ByteArray(64 * 1024)
                    var readTotal = 0L
                    while (true) {
                        val n = input.read(buf)
                        if (n < 0) break
                        out.write(buf, 0, n)
                        readTotal += n
                        if (total != null) {
                            onProgress?.invoke(((100.0 * readTotal) / total).toInt().coerceIn(0, 100))
                        }
                    }
                    out.flush()
                }
            }
            onProgress?.invoke(100)
            if (file.exists()) file.delete()
            if (!tmp.renameTo(file)) {
                tmp.copyTo(file, overwrite = true)
                tmp.delete()
            }
            return file.exists() && file.length() > 0
        } catch (_: Exception) {
            tmp.delete()
            return false
        } finally {
            conn.disconnect()
        }
    }

    private fun isManagerApk(name: String) =
        name.equals("PhoneBox-Server-Manager.apk", true)
            || (name.startsWith("PhoneBox-", true) && name.endsWith(".apk", true)
            && name.contains("Server-Manager", true))

    private fun isDeskApk(name: String) =
        name.startsWith("PhoneBox-", true) && name.endsWith(".apk", true)
            && !name.contains("Agent", true) && !name.contains("Panel", true)
            && !name.contains("Server-Manager", true) && !name.contains("ServerManager", true)

    private fun looksLikePhoneBoxVersion(tag: String): Boolean {
        val s = tag.trim().trimStart('v', 'V')
        val core = s.substringBefore('-').substringBefore('+')
        return core.split('.').all { it.toIntOrNull() != null } && core.contains('.')
    }

    private fun nameFromUrl(url: String) = url.substringAfterLast('/').ifEmpty { "download.bin" }

    private fun fetchText(url: String): String? {
        val conn = (URL(url).openConnection() as HttpURLConnection).apply {
            connectTimeout = 12_000
            readTimeout = 20_000
            instanceFollowRedirects = true
            setRequestProperty("User-Agent", "PhoneBox-ServerManager/${BuildConfig.VERSION_NAME}")
            setRequestProperty("Accept", "application/vnd.github+json,text/plain,*/*")
        }
        return try {
            if (conn.responseCode !in 200..299) null
            else conn.inputStream.bufferedReader(StandardCharsets.UTF_8).use { it.readText() }
        } catch (_: Exception) {
            null
        } finally {
            conn.disconnect()
        }
    }

    fun compareSemver(a: String, b: String): Int {
        fun parts(s: String) = s.trimStart('v', 'V').split('.', '-', '+')
            .map { it.takeWhile { ch -> ch.isDigit() }.toIntOrNull() ?: 0 }
        val pa = parts(a)
        val pb = parts(b)
        val n = maxOf(pa.size, pb.size)
        for (i in 0 until n) {
            val x = pa.getOrElse(i) { 0 }
            val y = pb.getOrElse(i) { 0 }
            if (x != y) return x.compareTo(y)
        }
        return 0
    }
}
