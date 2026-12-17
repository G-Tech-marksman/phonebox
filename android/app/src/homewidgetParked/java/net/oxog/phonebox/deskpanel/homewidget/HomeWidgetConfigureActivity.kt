package net.oxog.phonebox.deskpanel.homewidget

import android.app.Activity
import android.appwidget.AppWidgetManager
import android.content.Intent
import android.graphics.Color
import android.os.Bundle
import android.util.TypedValue
import android.view.Gravity
import android.widget.Button
import android.widget.CheckBox
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast

/**
 * Picker shown when the user adds (or reconfigures) a PhoneBox home widget:
 * choose which info panels to show on that instance.
 */
class HomeWidgetConfigureActivity : Activity() {
    private var appWidgetId = AppWidgetManager.INVALID_APPWIDGET_ID
    private val boxes = linkedMapOf<HomeWidgetKind, CheckBox>()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setResult(RESULT_CANCELED)
        appWidgetId = intent?.getIntExtra(AppWidgetManager.EXTRA_APPWIDGET_ID, AppWidgetManager.INVALID_APPWIDGET_ID)
            ?: AppWidgetManager.INVALID_APPWIDGET_ID
        if (appWidgetId == AppWidgetManager.INVALID_APPWIDGET_ID) {
            finish()
            return
        }

        val pad = dp(16)
        val root = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setBackgroundColor(Color.parseColor("#0F1318"))
            setPadding(pad, pad, pad, pad)
        }
        root.addView(TextView(this).apply {
            text = "PhoneBox home widget"
            setTextColor(Color.WHITE)
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 20f)
        })
        root.addView(TextView(this).apply {
            text = "Choose what this widget shows. You can resize it on the home screen. Tap the gear on the widget later to change this."
            setTextColor(Color.parseColor("#8A94A3"))
            setTextSize(TypedValue.COMPLEX_UNIT_SP, 14f)
            setPadding(0, dp(8), 0, dp(12))
        })

        val selected = HomeWidgetPrefs.kinds(this, appWidgetId)
        val list = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL }
        for (kind in HomeWidgetKind.entries) {
            val row = LinearLayout(this).apply {
                orientation = LinearLayout.VERTICAL
                setPadding(0, dp(6), 0, dp(6))
            }
            val cb = CheckBox(this).apply {
                text = kind.label
                setTextColor(Color.WHITE)
                isChecked = kind in selected
            }
            boxes[kind] = cb
            row.addView(cb)
            row.addView(TextView(this).apply {
                text = kind.blurb
                setTextColor(Color.parseColor("#8A94A3"))
                setTextSize(TypedValue.COMPLEX_UNIT_SP, 12f)
                setPadding(dp(32), 0, 0, 0)
            })
            list.addView(row)
        }

        val scroll = ScrollView(this).apply {
            layoutParams = LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, 0, 1f)
            addView(list)
        }
        root.addView(scroll)

        val save = Button(this).apply {
            text = "Add widget"
            setOnClickListener { saveAndFinish() }
        }
        root.addView(save, LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT).apply {
            topMargin = dp(12)
            gravity = Gravity.BOTTOM
        })
        setContentView(root)
    }

    private fun saveAndFinish() {
        val picked = boxes.filter { it.value.isChecked }.keys
        if (picked.isEmpty()) {
            Toast.makeText(this, "Pick at least one panel", Toast.LENGTH_SHORT).show()
            return
        }
        HomeWidgetPrefs.setKinds(this, appWidgetId, picked)
        val mgr = AppWidgetManager.getInstance(this)
        HomeWidgetRenderer.update(this, mgr, appWidgetId)
        HomeWidgetScheduler.schedule(this)
        val result = Intent().putExtra(AppWidgetManager.EXTRA_APPWIDGET_ID, appWidgetId)
        setResult(RESULT_OK, result)
        finish()
    }

    private fun dp(v: Int) = TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v.toFloat(), resources.displayMetrics).toInt()
}
