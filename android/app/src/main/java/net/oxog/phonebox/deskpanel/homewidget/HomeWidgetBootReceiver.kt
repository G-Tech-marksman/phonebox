package net.oxog.phonebox.deskpanel.homewidget

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/** Re-arms home-widget refresh after reboot. */
class HomeWidgetBootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent?) {
        if (intent?.action != Intent.ACTION_BOOT_COMPLETED) return
        HomeWidgetScheduler.schedule(context)
        HomeWidgetProvider.requestRefresh(context)
    }
}
