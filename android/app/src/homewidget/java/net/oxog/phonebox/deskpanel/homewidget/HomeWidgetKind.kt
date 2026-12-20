package net.oxog.phonebox.deskpanel.homewidget

/**
 * Selectable home-screen widget content. Each home widget instance stores one or more of these;
 * the provider fetches the matching agent APIs and paints a text card.
 */
enum class HomeWidgetKind(val id: String, val label: String, val blurb: String) {
    SYSTEM("system", "System", "CPU, RAM, disks, uptime"),
    GPU("gpu", "GPU", "Load, VRAM, temperature"),
    SENSORS("sensors", "Sensors", "CPU temp / power (LibreHardwareMonitor)"),
    PROCESSES("processes", "Processes", "Top CPU processes"),
    SESSIONS("sessions", "Sessions", "AI coding sessions & GitHub"),
    QUOTAS("quotas", "AI quotas", "Claude, Codex, Antigravity…"),
    MUSIC("music", "Music", "Now playing"),
    SHORTCUTS("shortcuts", "Shortcuts", "Shortcut names from Settings"),
    NETWORK("network", "Network", "Ping / latency"),
    SERVERS("servers", "Servers", "iLO / iDRAC CPU, memory, drives (size · type · health)"),
    OVERVIEW("overview", "Overview", "Host + mixed snapshot");

    companion object {
        fun fromId(id: String): HomeWidgetKind? = entries.firstOrNull { it.id == id }
        val defaultSelection: Set<HomeWidgetKind> = setOf(SYSTEM, QUOTAS, MUSIC)
    }
}
