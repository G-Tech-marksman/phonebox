package net.oxog.phonebox.deskpanel

import android.app.AlertDialog
import android.app.DownloadManager
import android.content.ActivityNotFoundException
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.widget.Toast
import androidx.core.content.FileProvider
import org.json.JSONObject
import java.io.File
import java.net.HttpURLConnection
import java.net.URL
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Checks GitHub releases for a newer PhoneBox APK and downloads/installs it
 * (same role as the agent's Updates flow, but from the phone over Wi-Fi).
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
        // Prefer /releases/latest (semver tags like v0.9.29-gtech.20)
        val latest = getJson("https://api.github.com/repos/$REPO/releases/latest")
        pickApk(latest)?.let { (ver, url, html) ->
            if (newer(ver, current)) return Offer(ver, url, html)
        }
        // Also scan recent releases for an APK (covers apk-manual-pair tag assets)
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

    /** Download the APK with DownloadManager, then prompt the package installer. */
    fun downloadAndInstall(activity: Context, offer: Offer) {
        val dm = activity.getSystemService(Context.DOWNLOAD_SERVICE) as DownloadManager
        val req = DownloadManager.Request(Uri.parse(offer.apkUrl))
            .setTitle("PhoneBox ${offer.version}")
            .setDescription("Downloading update…")
            .setNotificationVisibility(DownloadManager.Request.VISIBILITY_VISIBLE_NOTIFY_COMPLETED)
            .setDestinationInExternalFilesDir(activity, Environment.DIRECTORY_DOWNLOADS, "PhoneBox-${offer.version}.apk")
            .setAllowedOverMetered(true)
            .setAllowedOverRoaming(true)
        val id = dm.enqueue(req)
        Toast.makeText(activity, "Downloading PhoneBox ${offer.version}…", Toast.LENGTH_SHORT).show()

        val appCtx = activity.applicationContext
        val receiver = object : BroadcastReceiver() {
            override fun onReceive(context: Context, intent: Intent) {
                val done = intent.getLongExtra(DownloadManager.EXTRA_DOWNLOAD_ID, -1)
                if (done != id) return
                try {
                    appCtx.unregisterReceiver(this)
                } catch (_: Exception) { }
                val query = DownloadManager.Query().setFilterById(id)
                dm.query(query)?.use { c ->
                    if (!c.moveToFirst()) return
                    val status = c.getInt(c.getColumnIndexOrThrow(DownloadManager.COLUMN_STATUS))
                    if (status != DownloadManager.STATUS_SUCCESSFUL) {
                        Toast.makeText(appCtx, "Download failed", Toast.LENGTH_LONG).show()
                        return
                    }
                    val uriIdx = c.getColumnIndex(DownloadManager.COLUMN_LOCAL_URI)
                    val local = if (uriIdx >= 0) c.getString(uriIdx) else null
                    val file = local?.let { Uri.parse(it).path }?.let { File(it) }
                        ?: File(appCtx.getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS), "PhoneBox-${offer.version}.apk")
                    installApk(appCtx, file)
                }
            }
        }
        val filter = IntentFilter(DownloadManager.ACTION_DOWNLOAD_COMPLETE)
        if (Build.VERSION.SDK_INT >= 33)
            appCtx.registerReceiver(receiver, filter, Context.RECEIVER_NOT_EXPORTED)
        else
            @Suppress("UnspecifiedRegisterReceiverFlag")
            appCtx.registerReceiver(receiver, filter)
    }

    fun installApk(ctx: Context, file: File) {
        if (!file.exists()) {
            Toast.makeText(ctx, "APK missing", Toast.LENGTH_LONG).show()
            return
        }
        val uri = FileProvider.getUriForFile(ctx, "${ctx.packageName}.files", file)
        val intent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        try {
            ctx.startActivity(intent)
        } catch (_: ActivityNotFoundException) {
            // Fall back: open canonical download page
            ctx.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(CANONICAL_APK)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        }
    }

    fun showDialog(activity: android.app.Activity, offer: Offer) {
        AlertDialog.Builder(activity)
            .setTitle("Update available")
            .setMessage("PhoneBox ${offer.version} is on GitHub (you have ${installedVersion(activity)}).\n\nDownload and install?")
            .setPositiveButton("Download") { _, _ -> downloadAndInstall(activity, offer) }
            .setNeutralButton("Open release") { _, _ ->
                activity.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(offer.releaseUrl)))
            }
            .setNegativeButton(android.R.string.cancel, null)
            .show()
    }
}
