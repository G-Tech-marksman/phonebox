package net.oxog.phonebox.deskpanel

import android.app.AlertDialog
import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.widget.Toast
import androidx.core.content.FileProvider
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.io.FileInputStream
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/**
 * In-app APK updates from this fork's GitHub releases. Check compares version names;
 * Update downloads the APK, verifies SHA-256 against the release SUMS when present,
 * asks for REQUEST_INSTALL_PACKAGES / unknown-sources if needed, then opens the local
 * APK via FileProvider for the system installer.
 */
object AppUpdate {
    const val REPO = "G-Tech-marksman/phonebox"
    /** Stable URL always overwritten with the newest fork APK. */
    const val CANONICAL_APK =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/apk-manual-pair-3124/PhoneBox.apk"
    private const val UPDATE_AUTHORITY = "net.oxog.phonebox.deskpanel.updates"
    private const val PREFS = "phonebox_app_update"
    private const val PREF_PENDING_APK = "pending_apk"

    private val io = Executors.newSingleThreadExecutor()
    private val checking = AtomicBoolean(false)
    private val updating = AtomicBoolean(false)
    private val pendingInstall = AtomicReference<File?>(null)

    data class Offer(
        val version: String,
        val apkUrl: String,
        val releaseUrl: String,
        val currentVersion: String = "",
        val sha256: String? = null,
        val apkName: String = "",
    )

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

    /** True when [candidate] and [current] parse to the same core + gtech build. */
    fun sameVersion(candidate: String, current: String): Boolean {
        val a = parse(candidate) ?: return candidate.trim().equals(current.trim(), ignoreCase = true)
        val b = parse(current) ?: return false
        return a == b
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
                onResult(findNewer(current), null)
            } catch (e: Exception) {
                onResult(null, e.message ?: "check failed")
            } finally {
                checking.set(false)
            }
        }
    }

    /**
     * Newest non-draft release that has a PhoneBox APK and a version newer than [current].
     * Skips agent-only Latest tags (same idea as PickAgentRelease on the PC).
     */
    fun findNewer(current: String): Offer? {
        val list = getJsonArray("https://api.github.com/repos/$REPO/releases?per_page=20")
        var best: Offer? = null
        for (i in 0 until list.length()) {
            val r = list.getJSONObject(i)
            if (r.optBoolean("draft")) continue
            val picked = pickApk(r, current) ?: continue
            if (!newer(picked.version, current)) continue
            if (best == null || newer(picked.version, best.version)) best = picked
        }
        return best
    }

    private fun pickApk(release: JSONObject, current: String): Offer? {
        val tag = release.optString("tag_name", "").trim().removePrefix("v").removePrefix("V")
        if (tag.startsWith("apk-", ignoreCase = true)) return null
        val html = release.optString("html_url", "https://github.com/$REPO/releases")
        val assets = release.optJSONArray("assets") ?: return null
        var versionedUrl: String? = null
        var versionedName: String? = null
        var plainUrl: String? = null
        var plainName: String? = null
        var sumsUrl: String? = null
        for (i in 0 until assets.length()) {
            val a = assets.getJSONObject(i)
            val name = a.optString("name", "")
            val url = a.optString("browser_download_url", "")
            if (url.isBlank()) continue
            when {
                name.startsWith("SHA256SUMS", ignoreCase = true) -> sumsUrl = url
                name.equals("PhoneBox.apk", ignoreCase = true) -> {
                    plainUrl = url; plainName = name
                }
                // PhoneBox-<digit>.<digit>….apk only — not PhoneBox-debug-* / PhoneBox-19-content-* diagnostics
                isVersionedPhoneApk(name) -> {
                    versionedUrl = url; versionedName = name
                }
            }
        }
        val url = versionedUrl ?: plainUrl ?: return null
        val apkName = versionedName ?: plainName ?: "PhoneBox.apk"
        val ver = when {
            tag.isNotBlank() -> tag
            versionedName != null -> Regex("""PhoneBox-(.+)\.apk""", RegexOption.IGNORE_CASE)
                .find(versionedName)?.groupValues?.getOrNull(1) ?: return null
            else -> return null
        }
        val sha = sumsUrl?.let { fetchSha256(it, apkName) }
        return Offer(ver, url, html, current, sha, apkName)
    }

    /** True for release APKs like PhoneBox-0.9.29-gtech.32.apk (not debug/diagnostic names). */
    fun isVersionedPhoneApk(name: String): Boolean {
        if (!name.startsWith("PhoneBox-", ignoreCase = true) || !name.endsWith(".apk", ignoreCase = true)) return false
        if (name.contains("Agent", ignoreCase = true) || name.contains("Panel", ignoreCase = true)) return false
        val rest = name.removePrefix("PhoneBox-").removePrefix("phonebox-")
        val dot = rest.indexOf('.')
        return dot > 0 && rest[0].isDigit() && rest.substring(0, dot).all { it.isDigit() }
    }

    /** Looks up the hex digest for [apkName] in a GitHub release SUMS file. */
    fun parseSums(text: String, apkName: String): String? {
        val want = apkName.trim()
        for (line in text.lineSequence()) {
            val t = line.trim()
            if (t.isEmpty() || t.startsWith("#")) continue
            val parts = t.split(Regex("""\s+"""))
            if (parts.size < 2) continue
            val hash = parts[0].lowercase()
            val name = parts.last().removePrefix("*").substringAfterLast('/')
            if (hash.length == 64 && hash.all { it in "0123456789abcdef" } && name.equals(want, ignoreCase = true))
                return hash
        }
        return null
    }

    fun sha256File(file: File): String {
        val md = MessageDigest.getInstance("SHA-256")
        FileInputStream(file).use { input ->
            val buf = ByteArray(64 * 1024)
            while (true) {
                val n = input.read(buf)
                if (n <= 0) break
                md.update(buf, 0, n)
            }
        }
        return md.digest().joinToString("") { "%02x".format(it) }
    }

    private fun fetchSha256(sumsUrl: String, apkName: String): String? {
        return try {
            val c = open(sumsUrl)
            val text = c.inputStream.bufferedReader().use { it.readText() }
            if (c.responseCode !in 200..299) null else parseSums(text, apkName)
        } catch (_: Exception) {
            null
        }
    }

    private fun getJsonArray(url: String): JSONArray {
        val c = open(url)
        val text = c.inputStream.bufferedReader().use { it.readText() }
        if (c.responseCode !in 200..299) throw IllegalStateException("GitHub HTTP ${c.responseCode}")
        return JSONArray(text)
    }

    private fun open(url: String): HttpURLConnection =
        (URL(url).openConnection() as HttpURLConnection).apply {
            connectTimeout = 12_000
            readTimeout = 60_000
            setRequestProperty("Accept", "application/vnd.github+json")
            setRequestProperty("User-Agent", "PhoneBox-Android")
            instanceFollowRedirects = true
        }

    /**
     * Downloads the APK, verifies SHA-256 when SUMS exist, refuses a same-version payload,
     * copies into Downloads when possible, requests install permission if needed, then
     * opens the local APK with the system package installer.
     */
    fun downloadAndInstall(activity: Context, offer: Offer) {
        if (!updating.compareAndSet(false, true)) {
            Toast.makeText(activity, "Update already in progress…", Toast.LENGTH_SHORT).show()
            return
        }
        val app = activity.applicationContext
        toast(
            app,
            if (offer.sha256 != null) "Downloading PhoneBox ${offer.version} (SHA-256 verify)…"
            else "Downloading PhoneBox ${offer.version}…"
        )
        io.execute {
            try {
                if (offer.currentVersion.isNotBlank() && !newer(offer.version, offer.currentVersion)) {
                    throw IllegalStateException("Not newer than installed ${offer.currentVersion}")
                }
                val file = downloadToCache(app, offer)
                if (offer.sha256 != null) {
                    val got = sha256File(file)
                    if (!got.equals(offer.sha256, ignoreCase = true)) {
                        file.delete()
                        throw IllegalStateException(
                            "SHA-256 mismatch (expected ${offer.sha256.take(12)}…, got ${got.take(12)}…)"
                        )
                    }
                }
                copyToDownloads(file)
                rememberPending(app, file)
                Handler(Looper.getMainLooper()).post {
                    if (!ensureInstallPermission(activity, file)) {
                        updating.set(false)
                        return@post
                    }
                    try {
                        launchInstaller(activity, file)
                        toast(
                            app,
                            buildString {
                                append("PhoneBox ${offer.version}")
                                if (offer.sha256 != null) append(" SHA-256 OK")
                                append(" — confirm install")
                            }
                        )
                    } catch (e: Exception) {
                        toast(app, e.message ?: "Could not open installer")
                        openBrowser(app, offer.apkUrl.ifBlank { CANONICAL_APK })
                    } finally {
                        updating.set(false)
                    }
                }
            } catch (e: Exception) {
                try {
                    openBrowser(app, offer.apkUrl.ifBlank { CANONICAL_APK })
                    toast(app, "Opened download for ${offer.version}: ${e.message}")
                } catch (_: Exception) {
                    toast(app, e.message ?: "Update failed")
                } finally {
                    updating.set(false)
                }
            }
        }
    }

    /**
     * After the user returns from Settings › Install unknown apps, resume a pending install.
     * Call from [android.app.Activity.onResume].
     */
    fun resumePendingInstall(activity: Context) {
        val file = pendingInstall.get()
            ?: activity.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
                .getString(PREF_PENDING_APK, null)?.let { File(it) }
            ?: return
        if (!file.isFile || file.length() < 10_000) {
            clearPending(activity)
            return
        }
        if (!canInstallPackages(activity)) return
        try {
            launchInstaller(activity, file)
            clearPending(activity)
            toast(activity, "Continue install for ${file.name}")
        } catch (e: Exception) {
            toast(activity, e.message ?: "Could not open installer")
        }
    }

    fun canInstallPackages(ctx: Context): Boolean {
        return if (Build.VERSION.SDK_INT >= 26) {
            ctx.packageManager.canRequestPackageInstalls()
        } else {
            true
        }
    }

    /** Opens the system “allow from this source” screen when needed; returns true when install can proceed now. */
    private fun ensureInstallPermission(ctx: Context, file: File): Boolean {
        if (canInstallPackages(ctx)) return true
        rememberPending(ctx, file)
        toast(ctx, "Allow PhoneBox to install updates, then return here")
        try {
            val intent = Intent(
                Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                Uri.parse("package:${ctx.packageName}")
            ).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            ctx.startActivity(intent)
        } catch (_: ActivityNotFoundException) {
            ctx.startActivity(
                Intent(Settings.ACTION_SECURITY_SETTINGS).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            )
        }
        return false
    }

    private fun launchInstaller(ctx: Context, file: File) {
        val uri = FileProvider.getUriForFile(ctx, UPDATE_AUTHORITY, file)
        val intent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        ctx.startActivity(intent)
    }

    private fun rememberPending(ctx: Context, file: File) {
        pendingInstall.set(file)
        ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
            .edit()
            .putString(PREF_PENDING_APK, file.absolutePath)
            .apply()
    }

    private fun clearPending(ctx: Context) {
        pendingInstall.set(null)
        ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
            .edit()
            .remove(PREF_PENDING_APK)
            .apply()
    }

    private fun downloadToCache(ctx: Context, offer: Offer): File {
        val dir = File(ctx.cacheDir, "updates").apply { mkdirs() }
        val name = offer.apkName.ifBlank { "PhoneBox-${offer.version}.apk" }
            .replace(Regex("""[^\w.\-]+"""), "_")
        val dest = File(dir, name)
        if (dest.exists()) dest.delete()
        val c = open(offer.apkUrl.ifBlank { CANONICAL_APK })
        if (c.responseCode !in 200..299) throw IllegalStateException("Download HTTP ${c.responseCode}")
        c.inputStream.use { input ->
            dest.outputStream().use { output -> input.copyTo(output) }
        }
        if (dest.length() < 10_000) {
            dest.delete()
            throw IllegalStateException("Download too small")
        }
        return dest
    }

    private fun copyToDownloads(file: File) {
        try {
            val dir = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS)
            if (!dir.exists()) dir.mkdirs()
            file.copyTo(File(dir, file.name), overwrite = true)
        } catch (_: Exception) {
            // cache copy + FileProvider install is enough
        }
    }

    private fun openBrowser(ctx: Context, url: String) {
        try {
            ctx.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        } catch (_: ActivityNotFoundException) {
            toast(ctx, "Open this URL on the phone:\n$url")
        }
    }

    private fun toast(ctx: Context, msg: String) {
        Handler(Looper.getMainLooper()).post {
            Toast.makeText(ctx, msg, Toast.LENGTH_LONG).show()
        }
    }

    fun showDialog(activity: android.app.Activity, offer: Offer) {
        val current = offer.currentVersion.ifBlank { installedVersion(activity) }
        val hashLine = offer.sha256?.let { "\nSHA-256: ${it.take(16)}…" }
            ?: "\n(no SUMS on that release — still version-checked)"
        AlertDialog.Builder(activity)
            .setTitle("Update available")
            .setMessage("Installed: $current\nLatest: ${offer.version}$hashLine\n\nDownload, verify, allow install permission if asked, then confirm install?")
            .setPositiveButton("Update") { _, _ -> downloadAndInstall(activity, offer) }
            .setNeutralButton("Open release") { _, _ ->
                activity.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(offer.releaseUrl)))
            }
            .setNegativeButton(android.R.string.cancel, null)
            .show()
    }

    fun showUpToDate(activity: android.app.Activity) {
        val v = installedVersion(activity)
        AlertDialog.Builder(activity)
            .setTitle("Up to date")
            .setMessage("PhoneBox $v is the newest APK release on GitHub.")
            .setPositiveButton(android.R.string.ok, null)
            .show()
    }
}
