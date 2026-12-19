package net.oxog.phonebox.servermanager

import android.app.Activity
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import org.json.JSONObject
import java.util.concurrent.Executors

/**
 * Native management screen for one agent: sign-in, status, updates, download links.
 * Talks to Settings APIs over HTTP — no WebView / HTML Settings shell.
 */
class ServerActivity : Activity() {
    private val io = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())

    private lateinit var client: AgentClient
    private lateinit var server: ManagedServer

    private lateinit var statusLine: TextView
    private lateinit var loginCard: LinearLayout
    private lateinit var statusCard: LinearLayout
    private lateinit var updatesCard: LinearLayout
    private lateinit var statusBody: TextView
    private lateinit var updatesBody: TextView
    private lateinit var updatesState: TextView
    private lateinit var loginError: TextView
    private lateinit var inputUser: EditText
    private lateinit var inputPass: EditText
    private lateinit var btnApply: Button

    private var authenticated = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_server)

        val host = intent.getStringExtra(EXTRA_HOST)?.trim().orEmpty()
        val port = ServerStore.clampPort(intent.getIntExtra(EXTRA_PORT, ServerStore.DEFAULT_PORT))
        val name = intent.getStringExtra(EXTRA_NAME)?.trim().orEmpty()
        val id = intent.getStringExtra(EXTRA_ID).orEmpty()
        if (host.isEmpty()) {
            finish()
            return
        }
        server = ManagedServer(id.ifBlank { ServerStore.newId() }, name, host, port)
        client = AgentClient(server.baseUrl())

        findViewById<TextView>(R.id.title).text = server.label()
        findViewById<TextView>(R.id.subtitle).text = server.address()
        findViewById<Button>(R.id.btnBack).setOnClickListener { finish() }

        statusLine = findViewById(R.id.statusLine)
        loginCard = findViewById(R.id.loginCard)
        statusCard = findViewById(R.id.statusCard)
        updatesCard = findViewById(R.id.updatesCard)
        statusBody = findViewById(R.id.statusBody)
        updatesBody = findViewById(R.id.updatesBody)
        updatesState = findViewById(R.id.updatesState)
        loginError = findViewById(R.id.loginError)
        inputUser = findViewById(R.id.inputUser)
        inputPass = findViewById(R.id.inputPass)
        btnApply = findViewById(R.id.btnApplyUpdate)

        findViewById<Button>(R.id.btnLogin).setOnClickListener { doLogin() }
        findViewById<Button>(R.id.btnRefresh).setOnClickListener { refreshAll() }
        findViewById<Button>(R.id.btnLogout).setOnClickListener { doLogout() }
        findViewById<Button>(R.id.btnCheckUpdate).setOnClickListener { checkUpdate() }
        btnApply.setOnClickListener { applyUpdate() }
        findViewById<Button>(R.id.btnFullSettings)?.setOnClickListener {
            openFullSettings(client.sessionCookiePair())
        }

        findViewById<Button>(R.id.btnDlManager).setOnClickListener {
            openUrl(URL_MANAGER_APK)
        }
        findViewById<Button>(R.id.btnDlDesk).setOnClickListener { openUrl(URL_DESK_APK) }
        findViewById<Button>(R.id.btnDlExe).setOnClickListener { openUrl(URL_AGENT_EXE) }

        statusLine.setText(R.string.connecting)
        probe()
    }

    override fun onDestroy() {
        io.shutdownNow()
        super.onDestroy()
    }

    private fun openUrl(url: String) {
        try {
            startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)))
        } catch (_: Exception) {
            Toast.makeText(this, R.string.err_open_link, Toast.LENGTH_SHORT).show()
        }
    }

    private fun probe() {
        io.execute {
            val info = runCatching { client.info() }.getOrNull()
            val auth = runCatching { client.authStatus() }.getOrNull()
            main.post {
                if (info == null || !info.ok) {
                    statusLine.text = getString(R.string.unreachable, server.address())
                    showLoggedOut()
                    return@post
                }
                val ver = info.json().optString("version", "?")
                statusLine.text = getString(R.string.reachable, ver)
                authenticated = auth?.ok == true && auth.json().optBoolean("authenticated")
                if (authenticated) {
                    showLoggedIn()
                    refreshAll()
                } else {
                    showLoggedOut()
                }
            }
        }
    }

    private fun showLoggedOut() {
        authenticated = false
        loginCard.visibility = View.VISIBLE
        statusCard.visibility = View.GONE
        updatesCard.visibility = View.GONE
    }

    private fun showLoggedIn() {
        authenticated = true
        loginCard.visibility = View.GONE
        statusCard.visibility = View.VISIBLE
        updatesCard.visibility = View.VISIBLE
    }

    private fun doLogin() {
        loginError.text = ""
        val user = inputUser.text.toString().trim()
        val pass = inputPass.text.toString()
        if (user.isEmpty() || pass.isEmpty()) {
            loginError.setText(R.string.err_credentials)
            return
        }
        statusLine.setText(R.string.signing_in)
        io.execute {
            val r = runCatching { client.login(user, pass) }.getOrElse {
                main.post {
                    loginError.text = it.message ?: getString(R.string.err_network)
                    statusLine.setText(R.string.sign_in)
                }
                return@execute
            }
            main.post {
                if (!r.ok) {
                    loginError.text = r.errorMessage()
                    statusLine.setText(R.string.sign_in)
                    return@post
                }
                inputPass.setText("")
                Toast.makeText(this, R.string.signed_in, Toast.LENGTH_SHORT).show()
                showLoggedIn()
                refreshAll()
                openFullSettings(client.sessionCookiePair())
            }
        }
    }

    private fun openFullSettings(cookiePair: String?) {
        startActivity(
            Intent(this, SettingsShellActivity::class.java)
                .putExtra(SettingsShellActivity.EXTRA_ID, server.id)
                .putExtra(SettingsShellActivity.EXTRA_NAME, server.name)
                .putExtra(SettingsShellActivity.EXTRA_HOST, server.host)
                .putExtra(SettingsShellActivity.EXTRA_PORT, server.port)
                .putExtra(SettingsShellActivity.EXTRA_COOKIE, cookiePair),
        )
    }

    private fun doLogout() {
        io.execute {
            runCatching { client.logout() }
            client.clearSession()
            main.post {
                showLoggedOut()
                statusLine.setText(R.string.signed_out)
            }
        }
    }

    private fun refreshAll() {
        statusLine.setText(R.string.refreshing)
        io.execute {
            val info = runCatching { client.info() }.getOrNull()
            val lan = runCatching { client.lan() }.getOrNull()
            val upd = runCatching { client.updateStatus() }.getOrNull()
            val auth = runCatching { client.authStatus() }.getOrNull()
            main.post {
                if (auth?.ok == true && !auth.json().optBoolean("authenticated")) {
                    client.clearSession()
                    showLoggedOut()
                    statusLine.setText(R.string.session_expired)
                    return@post
                }
                if (info?.ok != true) {
                    statusBody.text = getString(R.string.err_refresh)
                    statusLine.setText(R.string.refresh_failed)
                    return@post
                }
                val ij = info.json()
                val lines = mutableListOf<String>()
                lines += "Agent: ${ij.optString("version")}"
                lines += "OS: ${ij.optString("os")}"
                lines += "Phone: ${
                    when {
                        ij.optBoolean("connected") -> ij.optString("via", "connected")
                        else -> "not connected"
                    }
                }"
                if (lan?.ok == true) {
                    val lj = lan.json()
                    val hosts = lj.optJSONArray("advertised")
                    val hostList = buildString {
                        if (hosts != null) for (i in 0 until hosts.length()) {
                            if (isNotEmpty()) append(", ")
                            append(hosts.optString(i))
                        }
                    }
                    lines += "LAN: ${if (lj.optBoolean("active")) "on" else "off"} · port ${lj.optInt("port")}"
                    if (hostList.isNotBlank()) lines += "Advertise: $hostList"
                }
                val user = auth?.json()?.optJSONObject("user")
                if (user != null) lines += "Signed in: ${user.optString("username")} (${user.optString("role")})"
                statusBody.text = lines.joinToString("\n")
                statusLine.setText(R.string.up_to_date_status)
                renderUpdate(upd)
            }
        }
    }

    private fun renderUpdate(upd: AgentClient.Result?) {
        if (upd == null || !upd.ok) {
            updatesBody.text = getString(R.string.err_update_status)
            btnApply.visibility = View.GONE
            return
        }
        val root = upd.json()
        val s = root.optJSONObject("status") ?: JSONObject()
        val agentVer = s.optString("agentVersion", "?")
        val latest = s.optString("latest", "—")
        val agentUpdate = s.optBoolean("agentUpdate") && root.optBoolean("installed")
        val appUpdate = s.optBoolean("appUpdate")
        val lines = mutableListOf<String>()
        lines += "Installed: $agentVer"
        lines += "Latest: $latest"
        lines += if (agentUpdate) "Agent update available" else "Agent up to date"
        lines += if (appUpdate) "Phone app update available (USB)" else "Phone app: ${s.optString("appVersion").ifBlank { "not seen" }}"
        if (s.optString("apkLatest").isNotBlank()) lines += "Desk APK: ${s.optString("apkLatest")}"
        if (s.optString("managerApkLatest").isNotBlank()) lines += "Manager APK: ${s.optString("managerApkLatest")}"
        if (s.optString("agentExeLatest").isNotBlank()) lines += "EXE: ${s.optString("agentExeLatest")}"
        updatesBody.text = lines.joinToString("\n")
        updatesState.text = s.optString("state").ifBlank { "" }
        btnApply.visibility = if (agentUpdate || appUpdate) View.VISIBLE else View.GONE
    }

    private fun checkUpdate() {
        updatesState.setText(R.string.checking)
        io.execute {
            val r = runCatching { client.checkUpdate() }.getOrNull()
            main.post {
                if (r == null || !r.ok) {
                    updatesState.text = r?.errorMessage() ?: getString(R.string.err_network)
                    return@post
                }
                // Re-fetch wrapped /api/update for installed flag + full status
                refreshAll()
                Toast.makeText(this, R.string.check_done, Toast.LENGTH_SHORT).show()
            }
        }
    }

    private fun applyUpdate() {
        updatesState.setText(R.string.updating)
        io.execute {
            val r = runCatching { client.applyUpdate() }.getOrNull()
            main.post {
                if (r == null || !(r.ok || r.code == 202)) {
                    updatesState.text = r?.errorMessage() ?: getString(R.string.err_network)
                    return@post
                }
                Toast.makeText(this, R.string.update_started, Toast.LENGTH_LONG).show()
                main.postDelayed({ refreshAll() }, 2500)
            }
        }
    }

    companion object {
        const val EXTRA_ID = "id"
        const val EXTRA_NAME = "name"
        const val EXTRA_HOST = "host"
        const val EXTRA_PORT = "port"

        const val URL_MANAGER_APK =
            "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBox-Server-Manager.apk"
        const val URL_DESK_APK =
            "https://github.com/G-Tech-marksman/phonebox/releases/download/apk-manual-pair-3124/PhoneBox.apk"
        const val URL_AGENT_EXE =
            "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBoxAgent.exe"
    }
}
