package net.oxog.phonebox.deskpanel.homewidget

import android.app.AlarmManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.os.Build
import android.os.SystemClock

/** Wakes the home widgets about once a minute (system updatePeriodMillis alone is ≥30 min). */
object HomeWidgetScheduler {
    private const val INTERVAL_MS = 60_000L
    private const val REQ = 42001

    fun schedule(context: Context) {
        val am = context.getSystemService(Context.ALARM_SERVICE) as AlarmManager
        val pi = pending(context)
        val trigger = SystemClock.elapsedRealtime() + INTERVAL_MS
        // Inexact only — avoids SCHEDULE_EXACT_ALARM (Play Protect / OEM sideload blocks).
        try {
            if (Build.VERSION.SDK_INT >= 23)
                am.setAndAllowWhileIdle(AlarmManager.ELAPSED_REALTIME_WAKEUP, trigger, pi)
            else
                am.set(AlarmManager.ELAPSED_REALTIME_WAKEUP, trigger, pi)
        } catch (_: SecurityException) {
            am.set(AlarmManager.ELAPSED_REALTIME_WAKEUP, trigger, pi)
        }
    }

    fun cancel(context: Context) {
        val am = context.getSystemService(Context.ALARM_SERVICE) as AlarmManager
        am.cancel(pending(context))
    }

    private fun pending(context: Context): PendingIntent {
        val i = Intent(context, HomeWidgetProvider::class.java).setAction(HomeWidgetProvider.ACTION_REFRESH)
        val flags = PendingIntent.FLAG_UPDATE_CURRENT or
            if (Build.VERSION.SDK_INT >= 23) PendingIntent.FLAG_IMMUTABLE else 0
        return PendingIntent.getBroadcast(context, REQ, i, flags)
    }
}
