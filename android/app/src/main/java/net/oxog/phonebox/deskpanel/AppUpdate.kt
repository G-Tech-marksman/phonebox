package net.oxog.phonebox.deskpanel

import android.app.AlertDialog
import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.widget.Toast
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Checks GitHub releases for a newer PhoneBox APK and opens the download URL in the browser
 * (same idea as the agent's Updates flow). Avoids REQUEST_INSTALL_PACKAGES so sideload is not blocked.
 */
object AppUpdate {
    const val REPO = "G-Tech-marksman/phonebox"
    /** Stable URL always overwritten with the newest fork APK. */
    const val CANONICAL_APK =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/apk-manual-pair-3124/PhoneBox.apk"

    private val io = Executors.newSingleThreadExecutor()
    private val checking = AtomicBoolean(false)

    data class Offer(val version: String, val apkUrl: String, val releaseUrl: String)

    fun installedVersion(ctx: Context): String =
        ctx.packageManager.getPackageInfo(ctx.packageName, 0).versionName ?: "0"

    /** Compares PhoneBox / fork tags (0.9.29-gtech.N) like the agent UpdateService.Newer. */
    fun newer(candidate: String, current: String): Boolean {
        val a = parse(candidate) ?: return false
        val b = parse(current) ?: return candidate != current
        val n = maxOf(a.first.size, b.first.size)
        for (i in 0 until n) {
            val av = a.first.getOrElse(i) { 0 }
            val bv = b.first.getOrElse(i) { 0 }
            if (av != bv) return av > bv
        }
        val ab = a.second ?: -1
        val bb = b.second ?: -1
        return ab > bb
    }

    private fun parse(raw: String): Pair<List<Int>, Int?>? {
        val s = raw.trim().removePrefix("v").removePrefix("V")
        val m = Regex("""^(\d+(?:\.\d+)*)(?:-gtech\.(\d+))?""", RegexOption.IGNORE_CASE).find(s) ?: return null
        val core = m.groupValues[1].split('.').mapNotNull { it.toIntOrNull() }
        if (core.isEmpty()) return null
        val build = m.groupValues.getOrNull(2)?.takeIf { it.isNotEmpty() }?.toIntOrNull()
        return core to build
    }

    fun checkAsync(ctx: Context, onResult: (Offer?, String?) -> Unit) {
        if (!checking.compareAndSet(false, true)) {
            onResult(null, "already checking")
            return
        }
        val app = ctx.applicationContext
        val current = installedVersion(app)
        io.execute {
            try {
                val offer = findNewer(current)
                onResult(offer, null)
            } catch (e: Exception) {
                onResult(null, e.message ?: "check failed")
            } finally {
                checking.set(false)
            }
        }
    }

    fun findNewer(current: String): Offer? {
        val latest = getJson("https://api.github.com/repos/$REPO/releases/latest")
        pickApk(latest)?.let { (ver, url, html) ->
            if (newer(ver, current)) return Offer(ver, url, html)
        }
        val list = getJsonArray("https://api.github.com/repos/$REPO/releases?per_page=15")
        var best: Offer? = null
        for (i in 0 until list.length()) {
            val r = list.getJSONObject(i)
            if (r.optBoolean("draft")) continue
            val picked = pickApk(r) ?: continue
            val (ver, url, html) = picked
            if (!newer(ver, current)) continue
            if (best == null || newer(ver, best.version)) best = Offer(ver, url, html)
        }
        return best
    }

    private fun pickApk(release: JSONObject): Triple<String, String, String>? {
        val tag = release.optString("tag_name", "").trim().removePrefix("v").removePrefix("V")
        val html = release.optString("html_url", "https://github.com/$REPO/releases")
        val assets = release.optJSONArray("assets") ?: return null
        var versioned: String? = null
        var plain: String? = null
        for (i in 0 until assets.length()) {
            val a = assets.getJSONObject(i)
            val name = a.optString("name", "")
            val url = a.optString("browser_download_url", "")
            if (url.isBlank()) continue
            if (name.equals("PhoneBox.apk", ignoreCase = true)) plain = url
            if (name.startsWith("PhoneBox-", ignoreCase = true) && name.endsWith(".apk", ignoreCase = true)
                && !name.contains("Agent", ignoreCase = true) && !name.contains("Panel", ignoreCase = true)
            ) versioned = url
        }
        val url = versioned ?: plain ?: return null
        val ver = when {
            tag.isNotBlank() && !tag.startsWith("apk-", ignoreCase = true) -> tag
            versioned != null -> Regex("""PhoneBox-(.+)\.apk""", RegexOption.IGNORE_CASE)
                .find(versioned.substringAfterLast('/'))?.groupValues?.getOrNull(1) ?: tag
            else -> tag.ifBlank { "latest" }
        }
        return Triple(ver, url, html)
    }

    private fun getJson(url: String): JSONObject {
        val c = open(url)
        val text = c.inputStream.bufferedReader().use { it.readText() }
        if (c.responseCode !in 200..299) throw IllegalStateException("GitHub HTTP ${c.responseCode}")
        return JSONObject(text)
    }

    private fun getJsonArray(url: String): org.json.JSONArray {
        val c = open(url)
        val text = c.inputStream.bufferedReader().use { it.readText() }
        if (c.responseCode !in 200..299) throw IllegalStateException("GitHub HTTP ${c.responseCode}")
        return org.json.JSONArray(text)
    }

    private fun open(url: String): HttpURLConnection =
        (URL(url).openConnection() as HttpURLConnection).apply {
            connectTimeout = 12_000
            readTimeout = 20_000
            setRequestProperty("Accept", "application/vnd.github+json")
            setRequestProperty("User-Agent", "PhoneBox-Android")
            instanceFollowRedirects = true
        }

    /** Opens the APK download URL in the browser (no REQUEST_INSTALL_PACKAGES). */
    fun downloadAndInstall(activity: Context, offer: Offer) {
        val url = offer.apkUrl.ifBlank { CANONICAL_APK }
        try {
            activity.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
            Toast.makeText(activity, "Download PhoneBox ${offer.version}, then open the APK to install", Toast.LENGTH_LONG).show()
        } catch (_: ActivityNotFoundException) {
            Toast.makeText(activity, "Open this URL on the phone:\n$url", Toast.LENGTH_LONG).show()
        }
    }

    fun showDialog(activity: android.app.Activity, offer: Offer) {
        AlertDialog.Builder(activity)
            .setTitle("Update available")
            .setMessage("PhoneBox ${offer.version} is on GitHub (you have ${installedVersion(activity)}).\n\nOpen the download link?")
            .setPositiveButton("Download") { _, _ -> downloadAndInstall(activity, offer) }
            .setNeutralButton("Open release") { _, _ ->
                activity.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(offer.releaseUrl)))
            }
            .setNegativeButton(android.R.string.cancel, null)
            .show()
    }
}
