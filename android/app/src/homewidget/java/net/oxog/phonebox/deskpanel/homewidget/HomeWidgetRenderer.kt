package net.oxog.phonebox.deskpanel.homewidget

import android.app.PendingIntent
import android.appwidget.AppWidgetManager
import android.content.Context
import android.content.Intent
import android.os.Build
import android.widget.RemoteViews
import net.oxog.phonebox.deskpanel.AgentLink
import net.oxog.phonebox.deskpanel.MainActivity
import net.oxog.phonebox.deskpanel.R
import org.json.JSONArray
import org.json.JSONObject
import java.util.Locale
import kotlin.math.roundToInt

/** Fetches agent JSON and paints a [RemoteViews] card for one home widget instance. */
object HomeWidgetRenderer {

    fun update(ctx: Context, manager: AppWidgetManager, appWidgetId: Int) {
        val kinds = HomeWidgetPrefs.kinds(ctx, appWidgetId)
        val views = RemoteViews(ctx.packageName, R.layout.home_widget)
        val open = Intent(ctx, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_REORDER_TO_FRONT)
        val cfg = Intent(ctx, HomeWidgetConfigureActivity::class.java)
            .putExtra(AppWidgetManager.EXTRA_APPWIDGET_ID, appWidgetId)
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        val flags = PendingIntent.FLAG_UPDATE_CURRENT or
            if (Build.VERSION.SDK_INT >= 23) PendingIntent.FLAG_IMMUTABLE else 0
        views.setOnClickPendingIntent(R.id.home_widget_root, PendingIntent.getActivity(ctx, appWidgetId, open, flags))
        views.setOnClickPendingIntent(R.id.home_widget_configure, PendingIntent.getActivity(ctx, 10_000 + appWidgetId, cfg, flags))

        val title = when {
            kinds.size == 1 -> kinds.first().label
            kinds.isEmpty() -> "PhoneBox"
            else -> "PhoneBox · ${kinds.size} panels"
        }
        views.setTextViewText(R.id.home_widget_title, title)

        try {
            val body = buildBody(ctx, kinds)
            views.setTextViewText(R.id.home_widget_body, body)
        } catch (e: Exception) {
            views.setTextViewText(R.id.home_widget_body, "Offline — open PhoneBox and pair.\n(${e.message ?: "error"})")
        }
        manager.updateAppWidget(appWidgetId, views)
    }

    private fun buildBody(ctx: Context, kinds: Set<HomeWidgetKind>): String {
        val link = AgentLink(ctx)
        val sections = mutableListOf<String>()
        val needState = kinds.any {
            it == HomeWidgetKind.SYSTEM || it == HomeWidgetKind.GPU || it == HomeWidgetKind.SENSORS ||
                it == HomeWidgetKind.MUSIC || it == HomeWidgetKind.NETWORK || it == HomeWidgetKind.OVERVIEW
        }
        val state = if (needState) jsonGet(link, "/api/state") else null
        if (state?.optInt("code", 200) == 503 || state?.has("error") == true && state.optString("error") == "offline")
            return "Offline — pair a computer in PhoneBox."

        for (kind in HomeWidgetKind.entries) {
            if (kind !in kinds) continue
            val block = when (kind) {
                HomeWidgetKind.SYSTEM -> formatSystem(state)
                HomeWidgetKind.GPU -> formatGpu(state)
                HomeWidgetKind.SENSORS -> formatSensors(state)
                HomeWidgetKind.PROCESSES -> formatProcs(link)
                HomeWidgetKind.SESSIONS -> formatSessions(link)
                HomeWidgetKind.QUOTAS -> formatQuotas(link)
                HomeWidgetKind.MUSIC -> formatMusic(link, state)
                HomeWidgetKind.SHORTCUTS -> formatShortcuts(link)
                HomeWidgetKind.NETWORK -> formatNetwork(state)
                HomeWidgetKind.SERVERS -> formatServers(link)
                HomeWidgetKind.OVERVIEW -> formatOverview(state)
            }
            if (block.isNotBlank()) sections += "${kind.label}\n$block"
        }
        return sections.joinToString("\n\n").ifBlank { "No data yet — open PhoneBox." }
    }

    private fun jsonGet(link: AgentLink, path: String): JSONObject {
        val reply = link.request("GET", path)
        val text = reply.body.bufferedReader().use { it.readText() }
        if (reply.code !in 200..299) throw IllegalStateException("HTTP ${reply.code}")
        return JSONObject(text)
    }

    private fun formatOverview(state: JSONObject?): String {
        if (state == null) return "—"
        val host = state.optString("host", "PC")
        val pc = state.optJSONObject("pc")
        val cpu = pc?.optDouble("cpu")?.takeIf { !it.isNaN() }?.let { "${it.roundToInt()}%" }
        val ram = if (pc != null) {
            val used = pc.optDouble("ramUsedGb", Double.NaN)
            val total = pc.optDouble("ramTotalGb", Double.NaN)
            if (!used.isNaN() && !total.isNaN()) String.format(Locale.US, "%.1f/%.0f GB", used, total) else null
        } else null
        return listOfNotNull(host, cpu?.let { "CPU $it" }, ram?.let { "RAM $it" }).joinToString(" · ")
    }

    private fun formatSystem(state: JSONObject?): String {
        val pc = state?.optJSONObject("pc") ?: return "—"
        val lines = mutableListOf<String>()
        pc.optDouble("cpu").takeIf { !it.isNaN() }?.let { lines += "CPU ${it.roundToInt()}%" }
        val used = pc.optDouble("ramUsedGb", Double.NaN)
        val total = pc.optDouble("ramTotalGb", Double.NaN)
        if (!used.isNaN() && !total.isNaN()) lines += String.format(Locale.US, "RAM %.1f / %.0f GB", used, total)
        val disks = pc.optJSONArray("disks")
        if (disks != null) {
            for (i in 0 until minOf(disks.length(), 2)) {
                val d = disks.optJSONObject(i) ?: continue
                lines += String.format(Locale.US, "%s %.0f/%.0f GB", d.optString("name", "Disk"),
                    d.optDouble("usedGb", 0.0), d.optDouble("totalGb", 0.0))
            }
        }
        val up = pc.optLong("uptimeSec", 0L)
        if (up > 0) lines += "Up ${formatUptime(up)}"
        return lines.joinToString("\n").ifBlank { "—" }
    }

    private fun formatGpu(state: JSONObject?): String {
        val pc = state?.optJSONObject("pc") ?: return "—"
        val gpu = pc.optJSONObject("gpu") ?: pc.optJSONArray("gpus")?.optJSONObject(0) ?: return "No GPU data"
        val name = gpu.optString("name", "GPU").take(28)
        val parts = mutableListOf(name)
        gpu.optDouble("load").takeIf { !it.isNaN() }?.let { parts += "${it.roundToInt()}%" }
        gpu.optDouble("temp").takeIf { !it.isNaN() }?.let { parts += "${it.roundToInt()}°C" }
        val vUsed = gpu.optDouble("memUsedGb", Double.NaN)
        val vTotal = gpu.optDouble("memTotalGb", Double.NaN)
        if (!vUsed.isNaN() && !vTotal.isNaN()) parts += String.format(Locale.US, "%.1f/%.0f GB", vUsed, vTotal)
        return parts.joinToString(" · ")
    }

    private fun formatSensors(state: JSONObject?): String {
        val pc = state?.optJSONObject("pc") ?: return "—"
        val lines = mutableListOf<String>()
        pc.optDouble("cpuTemp").takeIf { !it.isNaN() }?.let { lines += "CPU ${it.roundToInt()}°C" }
            ?: lines.add("CPU temp — needs LibreHardwareMonitor")
        pc.optDouble("cpuPower").takeIf { !it.isNaN() }?.let { lines += "Power ${it.roundToInt()} W" }
        val cpuName = pc.optString("cpuName", "").take(36)
        if (cpuName.isNotBlank()) lines += cpuName
        return lines.joinToString("\n")
    }

    private fun formatProcs(link: AgentLink): String {
        val j = jsonGet(link, "/api/procs?top=5")
        val arr = j.optJSONArray("groups") ?: j.optJSONArray("procs") ?: return "—"
        val lines = mutableListOf<String>()
        for (i in 0 until minOf(arr.length(), 5)) {
            val p = arr.optJSONObject(i) ?: continue
            val name = p.optString("name", p.optString("title", "?")).take(18)
            val cpu = p.optDouble("cpu", Double.NaN).takeIf { !it.isNaN() }?.let { "${it.roundToInt()}%" } ?: ""
            lines += "$name $cpu".trim()
        }
        return lines.joinToString("\n").ifBlank { "—" }
    }

    private fun formatSessions(link: AgentLink): String {
        val j = jsonGet(link, "/api/work")
        val sessions = j.optJSONArray("sessions") ?: JSONArray()
        val lines = mutableListOf<String>()
        for (i in 0 until minOf(sessions.length(), 4)) {
            val s = sessions.optJSONObject(i) ?: continue
            val agent = s.optString("agent", s.optString("kind", "AI")).take(12)
            val state = s.optString("state", s.optString("status", "")).take(12)
            val title = s.optString("title", s.optString("cwd", "")).take(20)
            lines += listOf(agent, state, title).filter { it.isNotBlank() }.joinToString(" · ")
        }
        val gh = j.optJSONObject("github")
        val prs = gh?.optJSONArray("pulls") ?: gh?.optJSONArray("reviews")
        if (prs != null && prs.length() > 0) lines += "GitHub: ${prs.length()} item(s)"
        return lines.joinToString("\n").ifBlank { "No active sessions" }
    }

    private fun formatQuotas(link: AgentLink): String {
        val j = jsonGet(link, "/api/quotas")
        val providers = j.optJSONArray("providers") ?: return "—"
        val lines = mutableListOf<String>()
        for (i in 0 until providers.length()) {
            val p = providers.optJSONObject(i) ?: continue
            val name = p.optString("name", p.optString("id", "?")).take(14)
            val left = when {
                p.has("remaining") && !p.isNull("remaining") -> "${p.opt("remaining")}"
                p.has("percent") && !p.isNull("percent") -> "${p.optDouble("percent").roundToInt()}%"
                p.has("used") && p.has("limit") -> "${p.opt("used")}/${p.opt("limit")}"
                else -> p.optString("label", "")
            }.take(16)
            if (left.isNotBlank()) lines += "$name $left" else lines += name
        }
        return lines.joinToString("\n").ifBlank { "No quota data" }
    }

    private fun formatMusic(link: AgentLink, state: JSONObject?): String {
        val media = try {
            jsonGet(link, "/api/media").optJSONObject("media")
        } catch (_: Exception) {
            state?.optJSONObject("media")
        } ?: return "Nothing playing"
        val title = media.optString("title", "").ifBlank { media.optString("track", "") }
        val artist = media.optString("artist", "").ifBlank { media.optString("subtitle", "") }
        val app = media.optString("app", media.optString("source", ""))
        if (title.isBlank() && artist.isBlank()) return "Nothing playing"
        return listOfNotNull(title.take(40).ifBlank { null }, artist.take(36).ifBlank { null }, app.take(20).ifBlank { null })
            .joinToString("\n")
    }

    private fun formatShortcuts(link: AgentLink): String {
        val cfg = jsonGet(link, "/api/config").optJSONObject("config") ?: return "—"
        val shortcuts = cfg.optJSONArray("shortcuts") ?: return "No shortcuts"
        val lines = mutableListOf<String>()
        for (i in 0 until minOf(shortcuts.length(), 8)) {
            val s = shortcuts.optJSONObject(i) ?: continue
            val label = s.optString("label", s.optString("name", s.optString("id", "?"))).take(28)
            if (label.isNotBlank()) lines += "• $label"
        }
        return lines.joinToString("\n").ifBlank { "No shortcuts" }
    }

    private fun formatNetwork(state: JSONObject?): String {
        val ping = state?.optJSONObject("ping") ?: return "—"
        val ms = ping.optDouble("ms", Double.NaN).takeIf { !it.isNaN() }
            ?: ping.optDouble("latency", Double.NaN).takeIf { !it.isNaN() }
        val host = ping.optString("host", ping.optString("target", ""))
        return when {
            ms != null && host.isNotBlank() -> String.format(Locale.US, "%s · %.0f ms", host, ms)
            ms != null -> String.format(Locale.US, "%.0f ms", ms)
            else -> "No ping data"
        }
    }

    private fun formatServers(link: AgentLink): String {
        val j = jsonGet(link, "/api/bmc")
        val arr = j.optJSONArray("servers") ?: return "No BMC servers"
        if (arr.length() == 0) return "Add BMC in Settings › Servers monitors"
        val lines = mutableListOf<String>()
        for (i in 0 until minOf(arr.length(), 4)) {
            val s = arr.optJSONObject(i) ?: continue
            val name = s.optString("name", s.optString("host", "BMC")).take(18)
            if (!s.optBoolean("ok", false)) {
                lines += "$name · ${s.optString("error", "error").take(24)}"
                continue
            }
            val temp = s.optDouble("cpuTempC", Double.NaN).takeIf { !it.isNaN() }
                ?.let { "${it.roundToInt()}°C" }
            val memGiB = s.optInt("memoryGiB", -1).takeIf { it > 0 }?.let { "${it}GB" }
            val memHealth = s.optString("memoryHealth", "").takeIf { it.isNotBlank() }
            val mem = listOfNotNull(memGiB, memHealth).joinToString(" ").ifBlank { null }
            val drives = s.optJSONArray("drives")
            var worst = "OK"
            var ssd = 0
            var hdd = 0
            if (drives != null) {
                for (d in 0 until drives.length()) {
                    val dj = drives.optJSONObject(d) ?: continue
                    val h = dj.optString("health", "").lowercase(Locale.US)
                    if (h == "critical") worst = "Critical"
                    else if (h == "warning" && worst != "Critical") worst = "Warn"
                    when (dj.optString("mediaType", "").uppercase(Locale.US)) {
                        "SSD" -> ssd++
                        "HDD" -> hdd++
                    }
                }
                if (drives.length() > 0) {
                    val type = listOfNotNull(
                        ssd.takeIf { it > 0 }?.let { "$it SSD" },
                        hdd.takeIf { it > 0 }?.let { "$it HDD" },
                    ).joinToString("/").ifBlank { "${drives.length()} disk" }
                    worst = "$type · $worst"
                }
            }
            lines += listOfNotNull(name, temp, mem, worst.takeIf { it.isNotBlank() }).joinToString(" · ")
        }
        return lines.joinToString("\n").ifBlank { "—" }
    }

    private fun formatUptime(sec: Long): String {
        val d = sec / 86400
        val h = (sec % 86400) / 3600
        val m = (sec % 3600) / 60
        return when {
            d > 0 -> "${d}d ${h}h"
            h > 0 -> "${h}h ${m}m"
            else -> "${m}m"
        }
    }
}
