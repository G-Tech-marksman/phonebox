package net.oxog.phonebox.servermanager

import android.content.Context
import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID

data class ManagedServer(
    val id: String,
    val name: String,
    val host: String,
    val port: Int,
) {
    fun label(): String = name.ifBlank { host }
    fun address(): String = "$host:$port"
    fun baseUrl(): String {
        val h = if (host.contains(":") && !host.startsWith("[")) "[$host]" else host
        return "http://$h:$port"
    }
}

/** Persists the multi-server list in SharedPreferences (not a WebView). */
class ServerStore(ctx: Context) {
    private val prefs = ctx.getSharedPreferences(PREFS, Context.MODE_PRIVATE)

    fun load(): MutableList<ManagedServer> {
        val raw = prefs.getString(KEY, null) ?: return mutableListOf()
        return try {
            val arr = JSONArray(raw)
            val out = mutableListOf<ManagedServer>()
            for (i in 0 until arr.length()) {
                val o = arr.optJSONObject(i) ?: continue
                val host = o.optString("host").trim()
                if (host.isEmpty()) continue
                out += ManagedServer(
                    id = o.optString("id").ifBlank { UUID.randomUUID().toString() },
                    name = o.optString("name").trim(),
                    host = host,
                    port = clampPort(o.optInt("port", DEFAULT_PORT)),
                )
            }
            out
        } catch (_: Exception) {
            mutableListOf()
        }
    }

    fun save(list: List<ManagedServer>) {
        val arr = JSONArray()
        for (s in list) {
            arr.put(
                JSONObject()
                    .put("id", s.id)
                    .put("name", s.name)
                    .put("host", s.host)
                    .put("port", s.port),
            )
        }
        prefs.edit().putString(KEY, arr.toString()).apply()
    }

    companion object {
        private const val PREFS = "pb_server_manager"
        private const val KEY = "servers"
        const val DEFAULT_PORT = 1766

        fun clampPort(p: Int): Int = if (p in 1..65535) p else DEFAULT_PORT

        fun newId(): String = UUID.randomUUID().toString()
    }
}
