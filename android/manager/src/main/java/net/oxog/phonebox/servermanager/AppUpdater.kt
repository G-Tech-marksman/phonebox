package net.oxog.phonebox.servermanager

import java.io.BufferedInputStream
import java.io.File
import java.io.FileOutputStream
import java.net.HttpURLConnection
import java.net.URL
import java.nio.charset.StandardCharsets

/**
 * Checks / downloads the latest PhoneBox Server Manager APK (app version 1.0.x).
 * Version file: releases/download/downloads/PhoneBox-Server-Manager.version
 * APK:          releases/download/downloads/PhoneBox-Server-Manager.apk
 */
object AppUpdater {
    private const val VERSION_URL =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBox-Server-Manager.version"
    private const val APK_URL =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBox-Server-Manager.apk"

    data class Latest(val version: String, val downloadUrl: String)

    fun checkLatest(): Latest? {
        val ver = fetchText(VERSION_URL)?.lineSequence()?.firstOrNull()?.trim().orEmpty()
        if (ver.isEmpty()) return null
        return Latest(ver, APK_URL)
    }

    fun isNewer(latest: String, current: String): Boolean =
        compareSemver(latest.trim(), current.trim()) > 0

    /** Download with 0–100 progress callbacks. */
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

    private fun fetchText(url: String): String? {
        val conn = (URL(url).openConnection() as HttpURLConnection).apply {
            connectTimeout = 12_000
            readTimeout = 15_000
            instanceFollowRedirects = true
            setRequestProperty("User-Agent", "PhoneBox-ServerManager/${BuildConfig.VERSION_NAME}")
            setRequestProperty("Accept", "text/plain,*/*")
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

    /** Semver-ish: 1.0.2 > 1.0.1 > 1.0.0 */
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
