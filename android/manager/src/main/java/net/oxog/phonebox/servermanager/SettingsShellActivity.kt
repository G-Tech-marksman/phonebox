package net.oxog.phonebox.servermanager

import android.annotation.SuppressLint
import android.app.Activity
import android.graphics.Color
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.view.View
import android.view.ViewGroup
import android.webkit.CookieManager
import android.webkit.WebChromeClient
import android.webkit.WebResourceRequest
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.Button
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import org.json.JSONObject
import java.io.OutputStreamWriter
import java.net.HttpURLConnection
import java.net.URL
import java.nio.charset.StandardCharsets
import java.util.concurrent.Executors

/**
 * Full Settings for one agent with a native in-app side menu.
 * Can auto sign-in with saved username/password.
 */
class SettingsShellActivity : Activity() {
    private val io = Executors.newSingleThreadExecutor()
    private val ui = Handler(Looper.getMainLooper())

    private lateinit var baseUrl: String
    private lateinit var hostExpected: String
    private lateinit var web: WebView
    private lateinit var drawer: ScrollView
    private lateinit var scrim: View
    private lateinit var drawerList: LinearLayout
    private lateinit var titleView: TextView
    private var drawerOpen = false
    private var savedUser: String = ""
    private var savedPass: String = ""
    private var triedAutoLogin = false

    data class NavItem(val id: String, val label: String)

    private val navItems = listOf(
        NavItem("pages", "Pages"),
        NavItem("shortcuts", "Shortcuts"),
        NavItem("rules", "Rules"),
        NavItem("webhooks", "Webhooks"),
        NavItem("general", "General"),
        NavItem("wifi", "Wi-Fi & Tailscale"),
        NavItem("updates", "Updates"),
        NavItem("users", "Users"),
        NavItem("advanced", "Advanced"),
    )

    @SuppressLint("SetJavaScriptEnabled")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_settings_shell)

        val host = intent.getStringExtra(EXTRA_HOST)?.trim().orEmpty()
        val port = intent.getIntExtra(EXTRA_PORT, 1766).let { if (it in 1..65535) it else 1766 }
        val name = intent.getStringExtra(EXTRA_NAME)?.trim().orEmpty()
        savedUser = intent.getStringExtra(EXTRA_USER)?.trim().orEmpty()
        savedPass = intent.getStringExtra(EXTRA_PASS) ?: ""
        if (host.isEmpty()) {
            finish()
            return
        }
        hostExpected = host.trimStart('[').trimEnd(']')
        val hostForUrl = if (host.contains(":") && !host.startsWith("[")) "[$host]" else host
        baseUrl = "http://$hostForUrl:$port"

        titleView = findViewById(R.id.title)
        titleView.text = name.ifBlank { host }
        findViewById<TextView>(R.id.subtitle).text = "$host:$port"
        findViewById<Button>(R.id.btnMenu).setOnClickListener { toggleDrawer() }
        findViewById<Button>(R.id.btnServers).setOnClickListener { finish() }

        web = findViewById(R.id.web)
        drawer = findViewById(R.id.drawer)
        scrim = findViewById(R.id.scrim)
        drawerList = findViewById(R.id.drawerList)
        scrim.setOnClickListener { closeDrawer() }

        buildDrawer()
        setupWebView()

        if (savedInstanceState != null) {
            web.restoreState(savedInstanceState)
            return
        }
        if (savedUser.isNotEmpty() && savedPass.isNotEmpty()) {
            titleView.text = getString(R.string.signing_in_title)
            io.execute {
                val ok = runCatching { loginApi(savedUser, savedPass) }.getOrDefault(false)
                ui.post {
                    titleView.text = name.ifBlank { host }
                    if (!ok) Toast.makeText(this, R.string.err_auto_login, Toast.LENGTH_SHORT).show()
                    web.loadUrl("$baseUrl/#pages")
                }
            }
        } else {
            web.loadUrl("$baseUrl/#pages")
        }
    }

    private fun loginApi(username: String, password: String): Boolean {
        val url = URL("$baseUrl/api/auth/login")
        val conn = (url.openConnection() as HttpURLConnection).apply {
            requestMethod = "POST"
            connectTimeout = 12_000
            readTimeout = 15_000
            doOutput = true
            instanceFollowRedirects = false
            setRequestProperty("Content-Type", "application/json; charset=utf-8")
            setRequestProperty("Accept", "application/json")
            setRequestProperty("User-Agent", "PhoneBox-ServerManager/${BuildConfig.VERSION_NAME}")
        }
        return try {
            val body = JSONObject().put("username", username).put("password", password).toString()
            OutputStreamWriter(conn.outputStream, StandardCharsets.UTF_8).use { it.write(body) }
            val code = conn.responseCode
            val fields = conn.headerFields ?: emptyMap()
            for ((k, values) in fields) {
                if (k != null && k.equals("Set-Cookie", true)) {
                    for (raw in values ?: emptyList()) {
                        val part = raw.substringBefore(';').trim()
                        if (part.startsWith("pb_settings_session=", true)) {
                            CookieManager.getInstance().setCookie(baseUrl, "$part; Path=/")
                            CookieManager.getInstance().flush()
                        }
                    }
                }
            }
            code in 200..299
        } finally {
            conn.disconnect()
        }
    }

    private fun buildDrawer() {
        for (item in navItems) {
            drawerList.addView(menuButton(item.label) { openSection(item) })
        }
        drawerList.addView(divider())
        drawerList.addView(menuButton(getString(R.string.my_servers)) {
            closeDrawer()
            finish()
        })
        drawerList.addView(menuButton(getString(R.string.sign_out)) {
            closeDrawer()
            web.evaluateJavascript(
                "(function(){var b=document.getElementById('logoutBtn'); if(b) b.click();})();",
                null,
            )
            Toast.makeText(this, R.string.signed_out, Toast.LENGTH_SHORT).show()
        })
    }

    private fun menuButton(label: String, onClick: () -> Unit): TextView {
        val pad = (16 * resources.displayMetrics.density).toInt()
        return TextView(this).apply {
            text = label
            textSize = 16f
            setTextColor(Color.parseColor("#14171C"))
            setPadding(pad, pad, pad, pad)
            setOnClickListener { onClick() }
            isClickable = true
            isFocusable = true
        }
    }

    private fun divider(): View = View(this).apply {
        layoutParams = LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            (1 * resources.displayMetrics.density).toInt(),
        ).also {
            val m = (12 * resources.displayMetrics.density).toInt()
            it.setMargins(m, m / 2, m, m / 2)
        }
        setBackgroundColor(Color.parseColor("#E3E6EB"))
    }

    private fun openSection(item: NavItem) {
        titleView.text = item.label
        closeDrawer()
        web.evaluateJavascript(
            """
            (function(){
              var a = document.querySelector('nav a[href="#${item.id}"]');
              if (a) { a.click(); return 'ok'; }
              location.hash = '#${item.id}';
              return 'hash';
            })();
            """.trimIndent(),
            null,
        )
    }

    private fun toggleDrawer() {
        if (drawerOpen) closeDrawer() else openDrawer()
    }

    private fun openDrawer() {
        drawerOpen = true
        drawer.visibility = View.VISIBLE
        scrim.visibility = View.VISIBLE
        drawer.bringToFront()
        scrim.bringToFront()
    }

    private fun closeDrawer() {
        drawerOpen = false
        scrim.visibility = View.GONE
        drawer.visibility = View.GONE
    }

    @SuppressLint("SetJavaScriptEnabled")
    private fun setupWebView() {
        CookieManager.getInstance().setAcceptCookie(true)
        CookieManager.getInstance().setAcceptThirdPartyCookies(web, true)
        web.settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            mixedContentMode = WebSettings.MIXED_CONTENT_COMPATIBILITY_MODE
            cacheMode = WebSettings.LOAD_DEFAULT
            useWideViewPort = true
            loadWithOverviewMode = true
        }
        web.webChromeClient = WebChromeClient()
        web.webViewClient = object : WebViewClient() {
            override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean {
                val url = request.url ?: return false
                val host = url.host ?: return false
                if (!host.equals(hostExpected, true) && host != "localhost" && host != "127.0.0.1") return true
                if (url.path?.startsWith("/manager") == true) return true
                return false
            }

            override fun onPageFinished(view: WebView?, url: String?) {
                hideWebsiteSidebar()
                maybeFillLoginForm()
            }
        }
    }

    private fun hideWebsiteSidebar() {
        val css = """
            #nav { display: none !important; }
            #mgrNav, #serversNav { display: none !important; }
            .layout { display: block !important; grid-template-columns: 1fr !important; padding: 12px !important; max-width: none !important; }
            header { position: static !important; flex-wrap: wrap !important; }
        """.trimIndent().replace("\\", "\\\\").replace("'", "\\'").replace("\n", " ")
        web.evaluateJavascript(
            """
            (function(){
              var s = document.getElementById('pb-sm-style');
              if (!s) { s = document.createElement('style'); s.id = 'pb-sm-style'; document.documentElement.appendChild(s); }
              s.textContent = '$css';
            })();
            """.trimIndent(),
            null,
        )
    }

    private fun maybeFillLoginForm() {
        if (triedAutoLogin || savedUser.isEmpty() || savedPass.isEmpty()) return
        val u = JSONObject.quote(savedUser)
        val p = JSONObject.quote(savedPass)
        web.evaluateJavascript(
            """
            (function(){
              var gate = document.getElementById('authGate');
              var user = document.getElementById('authUser');
              var pass = document.getElementById('authPass');
              var form = document.getElementById('authForm');
              if (!user || !pass || !form) return 'no-form';
              if (gate && gate.offsetParent === null && document.body && !document.body.classList.contains('auth-locked')) return 'already';
              user.value = $u;
              pass.value = $p;
              user.dispatchEvent(new Event('input', {bubbles:true}));
              pass.dispatchEvent(new Event('input', {bubbles:true}));
              if (form.requestSubmit) form.requestSubmit();
              else form.dispatchEvent(new Event('submit', {bubbles:true, cancelable:true}));
              return 'filled';
            })();
            """.trimIndent(),
        ) { result ->
            if (result != null && result.contains("filled")) triedAutoLogin = true
        }
    }

    @Deprecated("Deprecated in Java")
    override fun onBackPressed() {
        when {
            drawerOpen -> closeDrawer()
            web.canGoBack() -> web.goBack()
            else -> @Suppress("DEPRECATION") super.onBackPressed()
        }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        web.saveState(outState)
    }

    override fun onDestroy() {
        io.shutdownNow()
        web.destroy()
        super.onDestroy()
    }

    companion object {
        const val EXTRA_NAME = "name"
        const val EXTRA_HOST = "host"
        const val EXTRA_PORT = "port"
        const val EXTRA_USER = "user"
        const val EXTRA_PASS = "pass"
    }
}
