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
 * WebView launcher + Downloads hub (Manager / Phone APK / Windows EXE).
 */
class MainActivity : Activity() {
    private val io = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())

    private lateinit var web: WebView
    private lateinit var appVersion: TextView
    private lateinit var creds: CredentialStore
    private lateinit var rowManager: DownloadRow
    private lateinit var rowPhone: DownloadRow
    private lateinit var rowExe: DownloadRow
    private lateinit var rowPanel: DownloadRow
    private lateinit var downloadsSection: View
    private lateinit var btnToggleDownloads: Button
    private var downloadsExpanded = false

    private val homeUrl = "file:///android_asset/index.html"
    private val pending = mutableMapOf<AppUpdater.Kind, AppUpdater.Latest>()

    private val currentVersion: String
        get() = try {
            packageManager.getPackageInfo(packageName, 0).versionName ?: BuildConfig.VERSION_NAME
        } catch (_: Exception) {
            BuildConfig.VERSION_NAME
        }

    private data class DownloadRow(
        val root: View,
        val title: TextView,
        val state: TextView,
        val progress: ProgressBar,
        val pct: TextView,
        val check: Button,
        val download: Button,
    )

    @SuppressLint("SetJavaScriptEnabled")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        creds = CredentialStore(this)

        appVersion = findViewById(R.id.appVersion)
        web = findViewById(R.id.web)
        appVersion.text = getString(R.string.app_version_label, currentVersion)

        downloadsSection = findViewById(R.id.downloadsSection)
        btnToggleDownloads = findViewById(R.id.btnToggleDownloads)
        // Always start collapsed — do not restore expanded from savedInstanceState.
        downloadsExpanded = false
        applyDownloadsVisibility()
        btnToggleDownloads.setOnClickListener {
            downloadsExpanded = !downloadsExpanded
            applyDownloadsVisibility()
        }

        rowManager = bindRow(findViewById(R.id.rowManager), getString(R.string.dl_manager_title), AppUpdater.Kind.MANAGER)
        rowPhone = bindRow(findViewById(R.id.rowPhone), getString(R.string.dl_phone_title), AppUpdater.Kind.PHONE_APK)
        rowExe = bindRow(findViewById(R.id.rowExe), getString(R.string.dl_exe_title), AppUpdater.Kind.AGENT_EXE)
        rowPanel = bindRow(findViewById(R.id.rowPanel), getString(R.string.dl_panel_title), AppUpdater.Kind.PANEL_EXE)

        findViewById<Button>(R.id.btnCheckAll).setOnClickListener { checkAll() }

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

    private fun applyDownloadsVisibility() {
        downloadsSection.visibility = if (downloadsExpanded) View.VISIBLE else View.GONE
        btnToggleDownloads.setText(
            if (downloadsExpanded) R.string.downloads_hide else R.string.downloads_show,
        )
    }

    private fun bindRow(root: View, title: String, kind: AppUpdater.Kind): DownloadRow {
        val row = DownloadRow(
            root = root,
            title = root.findViewById(R.id.dlTitle),
            state = root.findViewById(R.id.dlState),
            progress = root.findViewById(R.id.dlProgress),
            pct = root.findViewById(R.id.dlPct),
            check = root.findViewById(R.id.dlCheck),
            download = root.findViewById(R.id.dlDownload),
        )
        row.title.text = title
        row.state.setText(R.string.dl_tap_check)
        row.download.isEnabled = false
        row.check.setOnClickListener { checkOne(kind) }
        row.download.setOnClickListener { downloadOne(kind) }
        return row
    }

    private fun rowFor(kind: AppUpdater.Kind) = when (kind) {
        AppUpdater.Kind.MANAGER -> rowManager
        AppUpdater.Kind.PHONE_APK -> rowPhone
        AppUpdater.Kind.AGENT_EXE -> rowExe
        AppUpdater.Kind.PANEL_EXE -> rowPanel
    }

    private fun checkAll() {
        for (k in AppUpdater.Kind.entries) {
            val r = rowFor(k)
            r.state.setText(R.string.dl_checking)
            r.download.isEnabled = false
            r.progress.visibility = View.GONE
            r.pct.visibility = View.GONE
        }
        io.execute {
            val catalog = runCatching { AppUpdater.checkCatalog() }.getOrDefault(emptyMap())
            main.post {
                for (k in AppUpdater.Kind.entries) {
                    applyCheckResult(k, catalog[k])
                }
            }
        }
    }

    private fun checkOne(kind: AppUpdater.Kind) {
        val row = rowFor(kind)
        row.state.setText(R.string.dl_checking)
        row.download.isEnabled = false
        row.progress.visibility = View.GONE
        row.pct.visibility = View.GONE
        io.execute {
            val latest = runCatching {
                when (kind) {
                    AppUpdater.Kind.MANAGER -> AppUpdater.checkManager()
                    AppUpdater.Kind.PHONE_APK ->
                        AppUpdater.checkPhoneApk() ?: AppUpdater.checkCatalog()[kind]
                    else -> AppUpdater.checkCatalog()[kind]
                }
            }.getOrNull()
            main.post { applyCheckResult(kind, latest) }
        }
    }

    private fun applyCheckResult(kind: AppUpdater.Kind, latest: AppUpdater.Latest?) {
        val row = rowFor(kind)
        if (latest == null) {
            pending.remove(kind)
            row.state.setText(R.string.dl_err_check)
            row.download.isEnabled = false
            return
        }
        pending[kind] = latest
        row.download.isEnabled = true
        when (kind) {
            AppUpdater.Kind.MANAGER -> {
                if (AppUpdater.isNewer(latest.version, currentVersion)) {
                    row.state.text = getString(R.string.dl_available, latest.version)
                } else {
                    row.state.text = getString(R.string.dl_up_to_date, currentVersion)
                }
            }
            else -> row.state.text = getString(R.string.dl_found, latest.version)
        }
    }

    private fun downloadOne(kind: AppUpdater.Kind) {
        val latest = pending[kind] ?: return
        val row = rowFor(kind)
        val isApk = kind == AppUpdater.Kind.MANAGER || kind == AppUpdater.Kind.PHONE_APK
        if (isApk && Build.VERSION.SDK_INT >= 26 && !packageManager.canRequestPackageInstalls()) {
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

        row.check.isEnabled = false
        row.download.isEnabled = false
        row.progress.visibility = View.VISIBLE
        row.pct.visibility = View.VISIBLE
        row.progress.progress = 0
        row.pct.text = getString(R.string.download_pct, 0)
        row.state.text = getString(R.string.dl_downloading, 0)

        io.execute {
            val dir = File(cacheDir, "downloads").also { it.mkdirs() }
            val out = File(dir, latest.fileName)
            val ok = AppUpdater.downloadTo(out, latest.downloadUrl) { pct ->
                main.post {
                    row.progress.progress = pct
                    row.pct.text = getString(R.string.download_pct, pct)
                    row.state.text = getString(R.string.dl_downloading, pct)
                }
            }
            main.post {
                row.check.isEnabled = true
                row.download.isEnabled = true
                if (!ok) {
                    row.state.setText(R.string.dl_err_download)
                    return@post
                }
                row.progress.progress = 100
                row.pct.text = getString(R.string.download_pct, 100)
                if (isApk) {
                    row.state.setText(R.string.dl_ready_install)
                    installApk(out, row)
                } else {
                    row.state.text = getString(R.string.dl_ready_file, latest.fileName)
                    shareFile(out, "application/vnd.microsoft.portable-executable")
                }
            }
        }
    }

    private fun installApk(apk: File, row: DownloadRow) {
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
            row.state.text = e.message ?: getString(R.string.dl_err_install)
            Toast.makeText(this, R.string.dl_err_install, Toast.LENGTH_LONG).show()
        }
    }

    private fun shareFile(file: File, mime: String) {
        try {
            val uri = FileProvider.getUriForFile(this, "$packageName.fileprovider", file)
            startActivity(
                Intent.createChooser(
                    Intent(Intent.ACTION_SEND).apply {
                        type = mime
                        putExtra(Intent.EXTRA_STREAM, uri)
                        addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    },
                    file.name,
                ),
            )
        } catch (e: Exception) {
            Toast.makeText(this, e.message ?: getString(R.string.dl_err_download), Toast.LENGTH_LONG).show()
        }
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
            main.post { openSettingsShell(h, p, name.trim(), user.trim(), pass) }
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
}
