package net.oxog.phonebox.deskpanel.homewidget

import android.content.Context

/** Per–app-widget-id selection of [HomeWidgetKind]s. */
object HomeWidgetPrefs {
    private const val PREFS = "home-widgets"

    private fun prefs(ctx: Context) = ctx.applicationContext.getSharedPreferences(PREFS, Context.MODE_PRIVATE)

    fun kinds(ctx: Context, appWidgetId: Int): Set<HomeWidgetKind> {
        val raw = prefs(ctx).getString(key(appWidgetId), null) ?: return HomeWidgetKind.defaultSelection
        return raw.split(',').mapNotNull { HomeWidgetKind.fromId(it.trim()) }.toSet()
            .ifEmpty { HomeWidgetKind.defaultSelection }
    }

    fun setKinds(ctx: Context, appWidgetId: Int, kinds: Set<HomeWidgetKind>) {
        val value = kinds.joinToString(",") { it.id }
        prefs(ctx).edit().putString(key(appWidgetId), value).apply()
    }

    fun remove(ctx: Context, appWidgetId: Int) {
        prefs(ctx).edit().remove(key(appWidgetId)).apply()
    }

    fun allIds(ctx: Context): IntArray =
        prefs(ctx).all.keys.mapNotNull { it.removePrefix("w").toIntOrNull() }.toIntArray()

    private fun key(id: Int) = "w$id"
}
