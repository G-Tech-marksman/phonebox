package net.oxog.phonebox.deskpanel.homewidget

import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import java.util.concurrent.Executors

/** Home-screen App Widget: selectable content, resizable, refreshed from the paired agent. */
class HomeWidgetProvider : AppWidgetProvider() {

    override fun onUpdate(context: Context, appWidgetManager: AppWidgetManager, appWidgetIds: IntArray) {
        refresh(context, appWidgetManager, appWidgetIds)
        HomeWidgetScheduler.schedule(context)
    }

    override fun onDeleted(context: Context, appWidgetIds: IntArray) {
        appWidgetIds.forEach { HomeWidgetPrefs.remove(context, it) }
    }

    override fun onEnabled(context: Context) {
        HomeWidgetScheduler.schedule(context)
    }

    override fun onDisabled(context: Context) {
        HomeWidgetScheduler.cancel(context)
    }

    override fun onReceive(context: Context, intent: Intent) {
        super.onReceive(context, intent)
        if (intent.action == ACTION_REFRESH) {
            val mgr = AppWidgetManager.getInstance(context)
            val ids = mgr.getAppWidgetIds(ComponentName(context, HomeWidgetProvider::class.java))
            if (ids.isNotEmpty()) {
                refresh(context, mgr, ids)
                HomeWidgetScheduler.schedule(context)
            }
        }
    }

    companion object {
        const val ACTION_REFRESH = "net.oxog.phonebox.deskpanel.HOME_WIDGET_REFRESH"

        fun requestRefresh(context: Context) {
            context.sendBroadcast(Intent(ACTION_REFRESH).setPackage(context.packageName))
        }

        private val pool = Executors.newSingleThreadExecutor()

        private fun refresh(context: Context, manager: AppWidgetManager, ids: IntArray) {
            val app = context.applicationContext
            pool.execute {
                for (id in ids) {
                    try {
                        HomeWidgetRenderer.update(app, manager, id)
                    } catch (_: Exception) { /* keep last paint */ }
                }
            }
        }
    }
}
