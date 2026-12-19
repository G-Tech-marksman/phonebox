package net.oxog.phonebox.servermanager

import org.json.JSONArray
import java.io.BufferedInputStream
import java.io.File
import java.io.FileOutputStream
import java.net.HttpURLConnection
import java.net.URL
import java.nio.charset.StandardCharsets
import java.util.regex.Pattern

/**
 * Checks GitHub for a newer PhoneBox-Server-Manager.apk and downloads it for install.
 */
object AppUpdater {
    private const val REPO = "G-Tech-marksman/phonebox"
    private const val ASSET = "PhoneBox-Server-Manager.apk"
    private const val STABLE_URL =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBox-Server-Manager.apk"

    data class Latest(
        val version: String,
        val downloadUrl: String,
        val tag: String,
    )

    fun checkLatest(): Latest? {
        val url = URL("https://api.github.com/repos/$REPO/releases?per_page=30")
        val conn = (url.openConnection() as HttpURLConnection).apply {
            connectTimeout = 15_000
            readTimeout = 20_000
            setRequestProperty("Accept", "application/vnd.github+json")
            setRequestProperty("User-Agent", "PhoneBox-ServerManager")
        }
        try {
            if (conn.responseCode !in 200..299) return null
            val body = conn.inputStream.bufferedReader(StandardCharsets.UTF_8).use { it.readText() }
            val releases = JSONArray(body)
            var best: Latest? = null
            var bestScore = -1
            var fallback: Latest? = null
            for (i in 0 until releases.length()) {
                val rel = releases.optJSONObject(i) ?: continue
                if (rel.optBoolean("draft")) continue
                val tag = rel.optString("tag_name").trim()
                val assets = rel.optJSONArray("assets") ?: continue
                var apkUrl: String? = null
                for (a in 0 until assets.length()) {
                    val asset = assets.optJSONObject(a) ?: continue
                    if (asset.optString("name").equals(ASSET, true)) {
                        apkUrl = asset.optString("browser_download_url")
                        break
                    }
                }
                if (apkUrl.isNullOrBlank()) continue
                val ver = tag.trimStart('v', 'V').ifBlank { tag }
                val score = gtechScore(ver)
                if (score >= 0) {
                    if (score > bestScore) {
                        bestScore = score
                        best = Latest(ver, apkUrl, tag)
                    }
                } else if (fallback == null) {
                    fallback = Latest(ver, apkUrl, tag)
                }
            }
            return best ?: fallback ?: Latest("downloads", STABLE_URL, "downloads")
        } finally {
            conn.disconnect()
        }
    }

    fun isNewer(latest: String, current: String): Boolean {
        val a = gtechScore(latest)
        val b = gtechScore(current)
        if (a >= 0 && b >= 0) return a > b
        return latest.trimStart('v', 'V').compareTo(current.trimStart('v', 'V'), ignoreCase = true) > 0
    }

    fun downloadTo(file: File, url: String, onProgress: ((Int) -> Unit)? = null): Boolean {
        file.parentFile?.mkdirs()
        val tmp = File(file.absolutePath + ".part")
        if (tmp.exists()) tmp.delete()
        val conn = (URL(url).openConnection() as HttpURLConnection).apply {
            connectTimeout = 20_000
            readTimeout = 120_000
            instanceFollowRedirects = true
            setRequestProperty("User-Agent", "PhoneBox-ServerManager")
            setRequestProperty("Accept", "application/octet-stream,*/*")
        }
        try {
            if (conn.responseCode !in 200..299) return false
            val total = conn.contentLengthLong.takeIf { it > 0 }
            BufferedInputStream(conn.inputStream).use { input ->
                FileOutputStream(tmp).use { out ->
                    val buf = ByteArray(64 * 1024)
                    var readTotal = 0L
                    while (true) {
                        val n = input.read(buf)
                        if (n < 0) break
                        out.write(buf, 0, n)
                        readTotal += n
                        if (total != null && onProgress != null) {
                            onProgress(((100.0 * readTotal) / total).toInt().coerceIn(0, 100))
                        }
                    }
                    out.flush()
                }
            }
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

    private val GTECH = Pattern.compile("""gtech\.(\d+)""", Pattern.CASE_INSENSITIVE)

    private fun gtechScore(version: String): Int {
        val m = GTECH.matcher(version)
        if (!m.find()) return -1
        return m.group(1)?.toIntOrNull() ?: -1
    }
}
