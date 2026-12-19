package net.oxog.phonebox.servermanager

import android.annotation.SuppressLint
import android.app.Activity
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.view.View
import android.webkit.JavascriptInterface
import android.webkit.WebChromeClient
import android.webkit.WebResourceRequest
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.Button
import android.widget.ProgressBar
import android.widget.TextView
import android.widget.Toast
import androidx.core.content.FileProvider
import org.json.JSONObject
import java.io.File
import java.util.concurrent.Executors

/**
 * WebView launcher (embedded HTML → native Settings shell per server).
 * Saves username/password per host:port via [CredentialStore].
 */
class MainActivity : Activity() {
    private val io = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())

    private lateinit var web: WebView
    private lateinit var appVersion: TextView
    private lateinit var updatePanel: View
    private lateinit var updateState: TextView
    private lateinit var updateProgress: ProgressBar
    private lateinit var updatePct: TextView
    private lateinit var btnCheckUpdate: Button
    private lateinit var btnDownloadUpdate: Button
    private lateinit var creds: CredentialStore

    private val homeUrl = "file:///android_asset/index.html"
    private var pendingLatest: AppUpdater.Latest? = null

    private val currentVersion: String
        get() = try {
            packageManager.getPackageInfo(packageName, 0).versionName ?: BuildConfig.VERSION_NAME
        } catch (_: Exception) {
            BuildConfig.VERSION_NAME
        }

    @SuppressLint("SetJavaScriptEnabled")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        creds = CredentialStore(this)

        appVersion = findViewById(R.id.appVersion)
        updatePanel = findViewById(R.id.updatePanel)
        updateState = findViewById(R.id.updateState)
        updateProgress = findViewById(R.id.updateProgress)
        updatePct = findViewById(R.id.updatePct)
        btnCheckUpdate = findViewById(R.id.btnCheckUpdate)
        btnDownloadUpdate = findViewById(R.id.btnDownloadUpdate)
        web = findViewById(R.id.web)

        appVersion.text = getString(R.string.app_version_label, currentVersion)
        btnCheckUpdate.setOnClickListener { checkAppUpdate() }
        btnDownloadUpdate.setOnClickListener { downloadAppUpdate() }

        web.settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            mixedContentMode = WebSettings.MIXED_CONTENT_COMPATIBILITY_MODE
            cacheMode = WebSettings.LOAD_DEFAULT
        }
        web.addJavascriptInterface(PhoneBoxBridge(), "PhoneBoxApp")
        web.webChromeClient = WebChromeClient()
        web.webViewClient = object : WebViewClient() {
            override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean {
                val url = request.url ?: return false
                val scheme = url.scheme ?: return false
                return !(scheme.equals("http", true) || scheme.equals("https", true) || scheme.equals("file", true))
            }
        }
        if (savedInstanceState == null) web.loadUrl(homeUrl)
        else web.restoreState(savedInstanceState)
    }

    override fun onDestroy() {
        io.shutdownNow()
        web.destroy()
        super.onDestroy()
    }

    @Deprecated("Deprecated in Java")
    override fun onBackPressed() {
        when {
            web.canGoBack() -> web.goBack()
            web.url != null && web.url != homeUrl -> web.loadUrl(homeUrl)
            else -> @Suppress("DEPRECATION") super.onBackPressed()
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        web.saveState(outState)
    }

    private fun openSettingsShell(host: String, port: Int, name: String, user: String, pass: String) {
        startActivity(
            Intent(this, SettingsShellActivity::class.java).apply {
                putExtra(SettingsShellActivity.EXTRA_HOST, host)
                putExtra(SettingsShellActivity.EXTRA_PORT, port)
                putExtra(SettingsShellActivity.EXTRA_NAME, name)
                putExtra(SettingsShellActivity.EXTRA_USER, user)
                putExtra(SettingsShellActivity.EXTRA_PASS, pass)
            },
        )
    }

    private fun parsePort(port: String): Int {
        val n = port.trim().toIntOrNull()
        return if (n != null && n in 1..65535) n else 1766
    }

    inner class PhoneBoxBridge {
        @JavascriptInterface
        fun openServer(host: String, port: String, name: String, user: String, pass: String) {
            val h = host.trim()
            if (h.isEmpty()) return
            val p = parsePort(port)
            val n = name.trim()
            val u = user.trim()
            val pw = pass
            main.post { openSettingsShell(h, p, n, u, pw) }
        }

        @JavascriptInterface
        fun saveCredentials(host: String, port: String, user: String, pass: String) {
            val h = host.trim()
            if (h.isEmpty()) return
            creds.save(h, parsePort(port), user, pass)
        }

        @JavascriptInterface
        fun clearCredentials(host: String, port: String) {
            val h = host.trim()
            if (h.isEmpty()) return
            creds.clear(h, parsePort(port))
        }

        @JavascriptInterface
        fun loadCredentials(host: String, port: String): String {
            val h = host.trim()
            if (h.isEmpty()) return ""
            val c = creds.load(h, parsePort(port)) ?: return ""
            return JSONObject().put("u", c.username).put("p", c.password).toString()
        }
    }

    private fun checkAppUpdate() {
        btnCheckUpdate.isEnabled = false
        btnDownloadUpdate.visibility = View.GONE
        pendingLatest = null
        updatePanel.visibility = View.VISIBLE
        updateProgress.visibility = View.GONE
        updatePct.visibility = View.GONE
        updateState.setText(R.string.checking_app_update)
        io.execute {
            val latest = runCatching { AppUpdater.checkLatest() }.getOrNull()
            main.post {
                btnCheckUpdate.isEnabled = true
                if (latest == null) {
                    updateState.setText(R.string.err_check_app_update)
                    return@post
                }
                if (AppUpdater.isNewer(latest.version, currentVersion)) {
                    pendingLatest = latest
                    btnDownloadUpdate.visibility = View.VISIBLE
                    updateState.text = getString(R.string.app_update_available, latest.version)
                } else {
                    pendingLatest = null
                    btnDownloadUpdate.visibility = View.GONE
                    updateState.text = getString(R.string.app_up_to_date_fmt, currentVersion)
                }
            }
        }
    }

    private fun downloadAppUpdate() {
        val latest = pendingLatest ?: return
        if (Build.VERSION.SDK_INT >= 26 && !packageManager.canRequestPackageInstalls()) {
            Toast.makeText(this, R.string.allow_unknown_apps, Toast.LENGTH_LONG).show()
            try {
                startActivity(
                    Intent(
                        Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                        Uri.parse("package:$packageName"),
                    ),
                )
            } catch (_: Exception) {
                startActivity(Intent(Settings.ACTION_SECURITY_SETTINGS))
            }
            return
        }

        btnDownloadUpdate.isEnabled = false
        btnCheckUpdate.isEnabled = false
        updatePanel.visibility = View.VISIBLE
        updateProgress.visibility = View.VISIBLE
        updatePct.visibility = View.VISIBLE
        updateProgress.progress = 0
        updatePct.text = getString(R.string.download_pct, 0)
        updateState.setText(R.string.downloading_app_update)

        io.execute {
            val dir = File(cacheDir, "updates").also { it.mkdirs() }
            val apk = File(dir, "PhoneBox-Server-Manager.apk")
            val ok = AppUpdater.downloadTo(apk, latest.downloadUrl) { pct ->
                main.post {
                    updateProgress.progress = pct
                    updatePct.text = getString(R.string.download_pct, pct)
                    updateState.text = getString(R.string.downloading_app_pct, pct)
                }
            }
            main.post {
                btnDownloadUpdate.isEnabled = true
                btnCheckUpdate.isEnabled = true
                if (!ok) {
                    updateState.setText(R.string.err_download_app_update)
                    return@post
                }
                updateProgress.progress = 100
                updatePct.text = getString(R.string.download_pct, 100)
                updateState.setText(R.string.installing_app_update)
                installApk(apk)
            }
        }
    }

    private fun installApk(apk: File) {
        try {
            val uri = FileProvider.getUriForFile(this, "$packageName.fileprovider", apk)
            startActivity(
                Intent(Intent.ACTION_VIEW).apply {
                    setDataAndType(uri, "application/vnd.android.package-archive")
                    addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                },
            )
        } catch (e: Exception) {
            updateState.text = e.message ?: getString(R.string.err_install_app_update)
            Toast.makeText(this, R.string.err_install_app_update, Toast.LENGTH_LONG).show()
        }
    }
}
