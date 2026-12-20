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
import org.json.JSONArray
import org.json.JSONObject
import java.io.OutputStreamWriter
import java.net.HttpURLConnection
import java.net.URL
import java.nio.charset.StandardCharsets
import java.util.concurrent.Executors

/**
 * Full Settings for one agent with a native side menu built from the live server `#nav`.
 * Reloads from the agent (no stale cache) so menu/UI stay in sync after server updates.
 */
class SettingsShellActivity : Activity() {
    private val io = Executors.newSingleThreadExecutor()
    private val ui = Handler(Looper.getMainLooper())

    private lateinit var baseUrl: String
    private lateinit var hostExpected: String
    private lateinit var displayName: String
    private lateinit var web: WebView
    private lateinit var drawer: ScrollView
    private lateinit var scrim: View
    private lateinit var drawerList: LinearLayout
    private lateinit var drawerHeader: TextView
    private lateinit var titleView: TextView
    private var drawerOpen = false
    private var savedUser: String = ""
    private var savedPass: String = ""
    private var triedAutoLogin = false
    private var resumeReloadPending = false
    private var lastNavKey: String = ""

    data class NavItem(val id: String, val label: String)

    /** Fallback until the live `#nav` is scraped from Settings HTML. */
    private val fallbackNav = listOf(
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

    private var navItems: List<NavItem> = fallbackNav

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
        displayName = name.ifBlank { host }
        hostExpected = host.trimStart('[').trimEnd(']')
        val hostForUrl = if (host.contains(":") && !host.startsWith("[")) "[$host]" else host
        baseUrl = "http://$hostForUrl:$port"

        titleView = findViewById(R.id.title)
        titleView.text = displayName
        findViewById<TextView>(R.id.subtitle).text = "$host:$port"
        findViewById<Button>(R.id.btnMenu).setOnClickListener { toggleDrawer() }
        findViewById<Button>(R.id.btnServers).setOnClickListener { finish() }
        findViewById<Button>(R.id.btnRefresh).setOnClickListener { refreshFromServer(userInitiated = true) }

        web = findViewById(R.id.web)
        drawer = findViewById(R.id.drawer)
        scrim = findViewById(R.id.scrim)
        drawerList = findViewById(R.id.drawerList)
        drawerHeader = findViewById(R.id.drawerHeader)
        scrim.setOnClickListener { closeDrawer() }

        rebuildDrawer(navItems)
        setupWebView()

        if (savedInstanceState != null) {
            // Still hit the network so menu/UI match the current agent build.
            refreshFromServer(userInitiated = false)
            return
        }
        if (savedUser.isNotEmpty() && savedPass.isNotEmpty()) {
            titleView.text = getString(R.string.signing_in_title)
            io.execute {
                val ok = runCatching { loginApi(savedUser, savedPass) }.getOrDefault(false)
                ui.post {
                    titleView.text = displayName
                    if (!ok) Toast.makeText(this, R.string.err_auto_login, Toast.LENGTH_SHORT).show()
                    loadSettingsHash("pages")
                }
            }
        } else {
            loadSettingsHash("pages")
        }
    }

    override fun onResume() {
        super.onResume()
        if (resumeReloadPending && ::web.isInitialized) {
            refreshFromServer(userInitiated = false)
        }
        resumeReloadPending = true
    }

    private fun loadSettingsHash(section: String) {
        val hash = section.trim().trimStart('#')
        web.loadUrl("$baseUrl/#$hash")
    }

    /** Bypass WebView cache and reload Settings so server/menu changes appear. */
    private fun refreshFromServer(userInitiated: Boolean) {
        if (userInitiated) {
            Toast.makeText(this, R.string.refreshing, Toast.LENGTH_SHORT).show()
        }
        web.clearCache(true)
        val url = web.url
        if (url.isNullOrBlank() || url == "about:blank" || !url.startsWith(baseUrl)) {
            loadSettingsHash("pages")
        } else {
            web.loadUrl(url)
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
            setRequestProperty("Cache-Control", "no-cache")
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

    private fun rebuildDrawer(items: List<NavItem>) {
        navItems = items
        lastNavKey = items.joinToString("|") { "${it.id}:${it.label}" }
        // Keep header; remove dynamic rows after it
        while (drawerList.childCount > 1) {
            drawerList.removeViewAt(1)
        }
        for (item in items) {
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
        drawerList.addView(menuButton(getString(R.string.refresh)) {
            closeDrawer()
            refreshFromServer(userInitiated = true)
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
        val id = JSONObject.quote(item.id)
        web.evaluateJavascript(
            """
            (function(){
              var id = $id;
              var a = document.querySelector('nav#nav a[href="#' + id + '"], nav a[href="#' + id + '"]');
              if (a) { a.click(); return 'ok'; }
              location.hash = '#' + id;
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
        // Refresh menu labels/sections from whatever the server currently rendered.
        syncNavFromPage()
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
            // Always fetch Settings HTML/assets from the agent so updates appear immediately.
            cacheMode = WebSettings.LOAD_NO_CACHE
            useWideViewPort = true
            loadWithOverviewMode = true
        }
        web.clearCache(true)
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
                syncNavFromPage()
                // Login / admin-only nav can appear a moment after first paint.
                ui.postDelayed({ syncNavFromPage() }, 400)
                ui.postDelayed({ syncNavFromPage() }, 1200)
            }
        }
    }

    /** Read `#nav a` from the live Settings page and rebuild the native drawer when it changes. */
    private fun syncNavFromPage() {
        if (!::web.isInitialized) return
        web.evaluateJavascript(
            """
            (function(){
              var nav = document.getElementById('nav') || document.querySelector('nav');
              if (!nav) return '[]';
              var out = [];
              var links = nav.querySelectorAll('a[href^="#"]');
              for (var i = 0; i < links.length; i++) {
                var a = links[i];
                if (a.hidden) continue;
                var style = window.getComputedStyle(a);
                // Skip links the server hides for this user (e.g. .admin-only).
                // Do not use offsetParent — #nav is parked off-screen by us.
                if (style && (style.display === 'none' || style.visibility === 'hidden')) continue;
                var href = (a.getAttribute('href') || '').replace(/^#/, '').trim();
                if (!href) continue;
                var label = (a.textContent || '').replace(/\s+/g, ' ').trim();
                if (!label) label = href;
                out.push({ id: href, label: label });
              }
              return JSON.stringify(out);
            })();
            """.trimIndent(),
        ) { raw ->
            val items = parseNavJson(raw)
            if (items.isEmpty()) return@evaluateJavascript
            val key = items.joinToString("|") { "${it.id}:${it.label}" }
            if (key == lastNavKey) return@evaluateJavascript
            rebuildDrawer(items)
        }
    }

    private fun parseNavJson(raw: String?): List<NavItem> {
        if (raw.isNullOrBlank() || raw == "null") return emptyList()
        return try {
            var s = raw.trim()
            // evaluateJavascript wraps string results in JSON quotes
            if (s.startsWith("\"")) s = JSONObject("{\"v\":$s}").getString("v")
            val arr = JSONArray(s)
            val out = ArrayList<NavItem>(arr.length())
            for (i in 0 until arr.length()) {
                val o = arr.optJSONObject(i) ?: continue
                val id = o.optString("id").trim()
                val label = o.optString("label").trim()
                if (id.isEmpty()) continue
                out.add(NavItem(id, label.ifEmpty { id }))
            }
            out
        } catch (_: Exception) {
            emptyList()
        }
    }

    private fun hideWebsiteSidebar() {
        // Keep #nav in the layout tree (off-screen) so we can scrape links; display:none
        // would make getComputedStyle report every child as hidden.
        val css = """
            #nav, #mgrNav, #serversNav {
              position: absolute !important; left: -10000px !important; top: 0 !important;
              width: 1px !important; height: 1px !important; overflow: hidden !important;
              pointer-events: none !important; opacity: 0 !important;
            }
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
            if (result != null && result.contains("filled")) {
                triedAutoLogin = true
                ui.postDelayed({ syncNavFromPage() }, 500)
            }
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
