package net.oxog.phonebox.servermanager

import org.json.JSONObject
import java.io.BufferedReader
import java.io.InputStreamReader
import java.io.OutputStreamWriter
import java.net.HttpURLConnection
import java.net.URL
import java.nio.charset.StandardCharsets
import java.util.concurrent.atomic.AtomicReference

/**
 * Same-origin-style Settings API client for one agent host.
 * Uses HttpURLConnection (not a WebView) so CORS does not apply; keeps the session cookie in memory.
 */
class AgentClient(private val baseUrl: String) {
    private val sessionCookie = AtomicReference<String?>(null)

    data class Result(val code: Int, val body: String) {
        val ok: Boolean get() = code in 200..299
        fun json(): JSONObject = JSONObject(if (body.isBlank()) "{}" else body)
        fun errorMessage(): String = try {
            json().optString("error").ifBlank { "HTTP $code" }
        } catch (_: Exception) {
            "HTTP $code"
        }
    }

    fun clearSession() {
        sessionCookie.set(null)
    }

    /** Full `name=value` cookie pair for WebView CookieManager, or null. */
    fun sessionCookiePair(): String? = sessionCookie.get()

    fun sessionToken(): String? {
        val pair = sessionCookie.get() ?: return null
        val i = pair.indexOf('=')
        return if (i >= 0) pair.substring(i + 1) else null
    }

    fun get(path: String, timeoutMs: Int = 12_000): Result =
        request("GET", path, null, timeoutMs)

    fun postJson(path: String, body: JSONObject?, timeoutMs: Int = 30_000): Result =
        request("POST", path, body?.toString() ?: "{}", timeoutMs)

    fun postEmpty(path: String, timeoutMs: Int = 30_000): Result =
        request("POST", path, null, timeoutMs)

    fun authStatus(): Result = get("/api/auth/status")

    fun info(): Result = get("/api/info")

    fun lan(): Result = get("/api/lan")

    fun updateStatus(): Result = get("/api/update")

    fun login(username: String, password: String): Result {
        val body = JSONObject().put("username", username).put("password", password)
        return postJson("/api/auth/login", body)
    }

    fun logout(): Result = postEmpty("/api/auth/logout")

    fun checkUpdate(): Result = postEmpty("/api/update/check", timeoutMs = 60_000)

    fun applyUpdate(): Result = postEmpty("/api/update/apply")

    private fun request(method: String, path: String, jsonBody: String?, timeoutMs: Int): Result {
        val url = URL(baseUrl.trimEnd('/') + path)
        val conn = (url.openConnection() as HttpURLConnection).apply {
            requestMethod = method
            connectTimeout = timeoutMs
            readTimeout = timeoutMs
            doInput = true
            instanceFollowRedirects = false
            setRequestProperty("Accept", "application/json")
            setRequestProperty("User-Agent", "PhoneBox-ServerManager/1")
            sessionCookie.get()?.let { setRequestProperty("Cookie", it) }
            if (jsonBody != null) {
                doOutput = true
                setRequestProperty("Content-Type", "application/json; charset=utf-8")
            }
        }
        try {
            if (jsonBody != null) {
                OutputStreamWriter(conn.outputStream, StandardCharsets.UTF_8).use { it.write(jsonBody) }
            }
            val code = conn.responseCode
            captureCookies(conn)
            val stream = if (code in 200..299) conn.inputStream else (conn.errorStream ?: conn.inputStream)
            val text = stream?.use { inp ->
                BufferedReader(InputStreamReader(inp, StandardCharsets.UTF_8)).readText()
            } ?: ""
            return Result(code, text)
        } finally {
            conn.disconnect()
        }
    }

    private fun captureCookies(conn: HttpURLConnection) {
        // API 21+: getHeaderFields; keep pb_settings_session when present.
        val fields = conn.headerFields ?: return
        val sets = fields.entries
            .filter { it.key != null && it.key.equals("Set-Cookie", ignoreCase = true) }
            .flatMap { it.value ?: emptyList() }
        for (raw in sets) {
            val part = raw.substringBefore(';').trim()
            if (part.startsWith("${SettingsAuthCookie}=", ignoreCase = true)) {
                sessionCookie.set(part)
                return
            }
        }
    }

    companion object {
        const val SettingsAuthCookie = "pb_settings_session"
    }
}
