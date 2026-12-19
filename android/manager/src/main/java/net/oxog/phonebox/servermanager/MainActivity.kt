package net.oxog.phonebox.servermanager

import android.app.Activity
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.view.LayoutInflater
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.core.content.FileProvider
import java.io.File
import java.util.concurrent.Executors

/**
 * Native multi-server home for PhoneBox Server Manager.
 * Shows app version and can check / download the latest Server Manager APK.
 */
class MainActivity : Activity() {
    private val io = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())

    private lateinit var store: ServerStore
    private lateinit var listBox: LinearLayout
    private lateinit var empty: TextView
    private lateinit var inputName: EditText
    private lateinit var inputHost: EditText
    private lateinit var inputPort: EditText
    private lateinit var addError: TextView
    private lateinit var appVersion: TextView
    private lateinit var updateInfo: TextView
    private lateinit var updateState: TextView
    private lateinit var btnCheckUpdate: Button
    private lateinit var btnDownloadUpdate: Button

    private var servers: MutableList<ManagedServer> = mutableListOf()
    private var pendingLatest: AppUpdater.Latest? = null
    private val currentVersion: String
        get() = try {
            packageManager.getPackageInfo(packageName, 0).versionName ?: BuildConfig.VERSION_NAME
        } catch (_: Exception) {
            BuildConfig.VERSION_NAME
        }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        store = ServerStore(this)
        listBox = findViewById(R.id.serverList)
        empty = findViewById(R.id.empty)
        inputName = findViewById(R.id.inputName)
        inputHost = findViewById(R.id.inputHost)
        inputPort = findViewById(R.id.inputPort)
        addError = findViewById(R.id.addError)
        appVersion = findViewById(R.id.appVersion)
        updateInfo = findViewById(R.id.updateInfo)
        updateState = findViewById(R.id.updateState)
        btnCheckUpdate = findViewById(R.id.btnCheckUpdate)
        btnDownloadUpdate = findViewById(R.id.btnDownloadUpdate)

        appVersion.text = getString(R.string.app_version_label, currentVersion)
        updateInfo.text = getString(R.string.app_update_installed, currentVersion)

        findViewById<Button>(R.id.btnAdd).setOnClickListener { addServer() }
        btnCheckUpdate.setOnClickListener { checkAppUpdate() }
        btnDownloadUpdate.setOnClickListener { downloadAppUpdate() }
    }

    override fun onResume() {
        super.onResume()
        servers = store.load()
        render()
    }

    override fun onDestroy() {
        io.shutdownNow()
        super.onDestroy()
    }

    private fun render() {
        listBox.removeAllViews()
        empty.visibility = if (servers.isEmpty()) View.VISIBLE else View.GONE
        val inflater = LayoutInflater.from(this)
        for (s in servers) {
            val row = inflater.inflate(R.layout.item_server, listBox, false)
            row.findViewById<TextView>(R.id.serverName).text = s.label()
            row.findViewById<TextView>(R.id.serverAddr).text = s.address()
            row.findViewById<Button>(R.id.btnOpen).setOnClickListener {
                startActivity(
                    Intent(this, SettingsShellActivity::class.java)
                        .putExtra(SettingsShellActivity.EXTRA_ID, s.id)
                        .putExtra(SettingsShellActivity.EXTRA_NAME, s.name)
                        .putExtra(SettingsShellActivity.EXTRA_HOST, s.host)
                        .putExtra(SettingsShellActivity.EXTRA_PORT, s.port),
                )
            }
            row.findViewById<Button>(R.id.btnRemove).setOnClickListener {
                servers = servers.filter { it.id != s.id }.toMutableList()
                store.save(servers)
                render()
            }
            listBox.addView(row)
        }
    }

    private fun addServer() {
        addError.text = ""
        val host = inputHost.text.toString().trim()
        val name = inputName.text.toString().trim()
        val port = ServerStore.clampPort(inputPort.text.toString().toIntOrNull() ?: ServerStore.DEFAULT_PORT)
        if (host.isEmpty()) {
            addError.setText(R.string.err_host_required)
            return
        }
        if (servers.any { it.host.equals(host, true) && it.port == port }) {
            addError.setText(R.string.err_already_listed)
            return
        }
        servers.add(ManagedServer(ServerStore.newId(), name, host, port))
        store.save(servers)
        inputHost.setText("")
        inputName.setText("")
        inputPort.setText(ServerStore.DEFAULT_PORT.toString())
        Toast.makeText(this, R.string.server_added, Toast.LENGTH_SHORT).show()
        render()
    }

    private fun checkAppUpdate() {
        btnCheckUpdate.isEnabled = false
        btnDownloadUpdate.visibility = View.GONE
        pendingLatest = null
        updateState.setText(R.string.checking_app_update)
        io.execute {
            val latest = runCatching { AppUpdater.checkLatest() }.getOrNull()
            main.post {
                btnCheckUpdate.isEnabled = true
                if (latest == null) {
                    updateState.setText(R.string.err_check_app_update)
                    return@post
                }
                updateInfo.text = getString(
                    R.string.app_update_status,
                    currentVersion,
                    latest.version,
                )
                if (AppUpdater.isNewer(latest.version, currentVersion)) {
                    pendingLatest = latest
                    btnDownloadUpdate.visibility = View.VISIBLE
                    updateState.text = getString(R.string.app_update_available, latest.version)
                } else {
                    pendingLatest = null
                    btnDownloadUpdate.visibility = View.GONE
                    updateState.setText(R.string.app_up_to_date)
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
        updateState.setText(R.string.downloading_app_update)
        io.execute {
            val dir = File(cacheDir, "updates").also { it.mkdirs() }
            val apk = File(dir, "PhoneBox-Server-Manager.apk")
            val ok = AppUpdater.downloadTo(apk, latest.downloadUrl) { pct ->
                main.post {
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
                updateState.setText(R.string.installing_app_update)
                installApk(apk)
            }
        }
    }

    private fun installApk(apk: File) {
        try {
            val uri = FileProvider.getUriForFile(this, "$packageName.fileprovider", apk)
            val intent = Intent(Intent.ACTION_VIEW).apply {
                setDataAndType(uri, "application/vnd.android.package-archive")
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            startActivity(intent)
        } catch (e: Exception) {
            updateState.text = e.message ?: getString(R.string.err_install_app_update)
            Toast.makeText(this, R.string.err_install_app_update, Toast.LENGTH_LONG).show()
        }
    }
}
