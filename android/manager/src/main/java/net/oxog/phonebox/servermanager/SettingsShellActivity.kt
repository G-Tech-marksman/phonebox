package net.oxog.phonebox.servermanager

import android.annotation.SuppressLint
import android.app.Activity
import android.graphics.Color
import android.os.Bundle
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

/**
 * Full Settings website for one agent, with a **native side menu** mirroring the desktop nav
 * (Pages, Shortcuts, Rules, …). The in-page website sidebar is hidden; the drawer drives sections.
 */
class SettingsShellActivity : Activity() {
    private lateinit var server: ManagedServer
    private lateinit var web: WebView
    private lateinit var drawer: ScrollView
    private lateinit var scrim: View
    private lateinit var drawerList: LinearLayout
    private lateinit var titleView: TextView
    private var drawerOpen = false
    private var currentSection = "pages"

    data class NavItem(val id: String, val label: String, val hash: String? = id)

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
        val port = ServerStore.clampPort(intent.getIntExtra(EXTRA_PORT, ServerStore.DEFAULT_PORT))
        val name = intent.getStringExtra(EXTRA_NAME)?.trim().orEmpty()
        val id = intent.getStringExtra(EXTRA_ID).orEmpty()
        val cookiePair = intent.getStringExtra(EXTRA_COOKIE)
        if (host.isEmpty()) {
            finish()
            return
        }
        server = ManagedServer(id.ifBlank { ServerStore.newId() }, name, host, port)

        titleView = findViewById(R.id.title)
        findViewById<TextView>(R.id.subtitle).text = server.address()
        titleView.text = getString(R.string.settings_for, server.label())

        web = findViewById(R.id.web)
        drawer = findViewById(R.id.drawer)
        scrim = findViewById(R.id.scrim)
        drawerList = findViewById(R.id.drawerList)

        findViewById<Button>(R.id.btnMenu).setOnClickListener { toggleDrawer() }
        findViewById<Button>(R.id.btnServers).setOnClickListener { finish() }
        scrim.setOnClickListener { closeDrawer() }

        buildDrawer()
        installCookies(cookiePair)
        setupWebView()
        if (savedInstanceState == null) {
            web.loadUrl(server.baseUrl() + "/#pages")
        } else {
            web.restoreState(savedInstanceState)
        }
    }

    private fun buildDrawer() {
        for (item in navItems) {
            drawerList.addView(menuButton(item.label) {
                openSection(item)
            })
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

    private fun divider(): View {
        return View(this).apply {
            layoutParams = LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                (1 * resources.displayMetrics.density).toInt(),
            ).also {
                val m = (12 * resources.displayMetrics.density).toInt()
                it.setMargins(m, m / 2, m, m / 2)
            }
            setBackgroundColor(Color.parseColor("#E3E6EB"))
        }
    }

    private fun openSection(item: NavItem) {
        currentSection = item.id
        titleView.text = item.label
        closeDrawer()
        val hash = item.hash ?: item.id
        // Prefer in-page nav so Settings JS keeps state; fall back to hash load.
        web.evaluateJavascript(
            """
            (function(){
              var a = document.querySelector('nav a[href="#$hash"]');
              if (a) { a.click(); return 'clicked'; }
              location.hash = '#$hash';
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
        drawer.animate().translationX(0f).setDuration(180).start()
    }

    private fun closeDrawer() {
        drawerOpen = false
        scrim.visibility = View.GONE
        drawer.visibility = View.GONE
    }

    private fun installCookies(cookiePair: String?) {
        val cm = CookieManager.getInstance()
        cm.setAcceptCookie(true)
        if (!cookiePair.isNullOrBlank()) {
            // Ensure Path=/ so Settings APIs and the shell share the session.
            val value = if (cookiePair.contains("Path=", ignoreCase = true)) cookiePair
            else "$cookiePair; Path=/"
            cm.setCookie(server.baseUrl(), value)
            cm.flush()
        }
        CookieManager.getInstance().setAcceptThirdPartyCookies(web, true)
    }

    @SuppressLint("SetJavaScriptEnabled")
    private fun setupWebView() {
        web.settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            mixedContentMode = WebSettings.MIXED_CONTENT_COMPATIBILITY_MODE
            cacheMode = WebSettings.LOAD_DEFAULT
            builtInZoomControls = false
            displayZoomControls = false
            useWideViewPort = true
            loadWithOverviewMode = true
        }
        web.webChromeClient = WebChromeClient()
        web.webViewClient = object : WebViewClient() {
            override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean {
                val url = request.url ?: return false
                val host = url.host ?: return false
                // Stay on this agent; block leaving to unrelated hosts.
                val expected = server.host.trimStart('[').trimEnd(']')
                if (!host.equals(expected, true) && host != "localhost" && host != "127.0.0.1") {
                    return true
                }
                return false
            }

            override fun onPageFinished(view: WebView?, url: String?) {
                injectAppChrome()
            }
        }
    }

    /** Hide the website’s own sidebar; our native drawer replaces it. */
    private fun injectAppChrome() {
        val css = """
            #nav { display: none !important; }
            #mgrNav { display: none !important; }
            .layout { display: block !important; grid-template-columns: 1fr !important; padding: 12px !important; }
            header { position: static !important; flex-wrap: wrap !important; }
            body { padding-bottom: 24px !important; }
        """.trimIndent().replace("'", "\\'").replace("\n", " ")
        web.evaluateJavascript(
            """
            (function(){
              if (document.getElementById('pb-sm-style')) return;
              var s = document.createElement('style');
              s.id = 'pb-sm-style';
              s.textContent = '$css';
              document.documentElement.appendChild(s);
            })();
            """.trimIndent(),
            null,
        )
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
        web.destroy()
        super.onDestroy()
    }

    companion object {
        const val EXTRA_ID = "id"
        const val EXTRA_NAME = "name"
        const val EXTRA_HOST = "host"
        const val EXTRA_PORT = "port"
        const val EXTRA_COOKIE = "cookie"
    }
}
