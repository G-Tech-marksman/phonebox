package net.oxog.phonebox.servermanager

import android.annotation.SuppressLint
import android.app.Activity
import android.os.Bundle
import android.webkit.CookieManager
import android.webkit.WebChromeClient
import android.webkit.WebResourceRequest
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.Button
import android.widget.TextView

/**
 * Full PhoneBox Settings website for one agent.
 * Keeps the website **left menu** visible (desktop layout) so you browse Pages / Updates / …
 * the same way as the first Settings page on the PC.
 */
class SettingsShellActivity : Activity() {
    private lateinit var server: ManagedServer
    private lateinit var web: WebView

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

        findViewById<TextView>(R.id.title).text = getString(R.string.settings_for, server.label())
        val ver = try {
            packageManager.getPackageInfo(packageName, 0).versionName ?: BuildConfig.VERSION_NAME
        } catch (_: Exception) {
            BuildConfig.VERSION_NAME
        }
        findViewById<TextView>(R.id.subtitle).text = "${server.address()} · app $ver"
        findViewById<Button>(R.id.btnServers).setOnClickListener { finish() }

        web = findViewById(R.id.web)
        installCookies(cookiePair)
        setupWebView()
        if (savedInstanceState == null) {
            // Same first page as the website (Pages).
            web.loadUrl(server.baseUrl() + "/#pages")
        } else {
            web.restoreState(savedInstanceState)
        }
    }

    private fun installCookies(cookiePair: String?) {
        val cm = CookieManager.getInstance()
        cm.setAcceptCookie(true)
        if (!cookiePair.isNullOrBlank()) {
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
            builtInZoomControls = true
            displayZoomControls = false
            useWideViewPort = true
            loadWithOverviewMode = false
            // Prefer desktop Settings chrome so the left nav stays a column (not the phone horizontal strip).
            userAgentString = (userAgentString ?: "") + " PhoneBoxServerManager/1"
        }
        web.webChromeClient = WebChromeClient()
        web.webViewClient = object : WebViewClient() {
            override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean {
                val url = request.url ?: return false
                val host = url.host ?: return false
                val expected = server.host.trimStart('[').trimEnd(']')
                if (!host.equals(expected, true) && host != "localhost" && host != "127.0.0.1") {
                    return true
                }
                // Stay inside Settings; /manager is redundant inside this app.
                if (url.path?.startsWith("/manager") == true) {
                    return true
                }
                return false
            }

            override fun onPageFinished(view: WebView?, url: String?) {
                forceWebsiteLeftMenu()
            }
        }
    }

    /**
     * Phone CSS collapses `#nav` into a horizontal strip. Force the desktop left menu
     * so browsing matches the Settings website first page.
     */
    private fun forceWebsiteLeftMenu() {
        val css = """
            #mgrNav { display: none !important; }
            .layout {
              display: grid !important;
              grid-template-columns: 148px minmax(0, 1fr) !important;
              gap: 12px !important;
              padding: 10px !important;
              max-width: none !important;
              margin: 0 !important;
            }
            nav#nav {
              display: flex !important;
              flex-direction: column !important;
              position: sticky !important;
              top: 8px !important;
              align-self: start !important;
              overflow-x: visible !important;
              overflow-y: auto !important;
              max-height: calc(100vh - 24px) !important;
              gap: 2px !important;
            }
            nav#nav a {
              white-space: nowrap !important;
              display: block !important;
            }
            header {
              position: static !important;
              flex-wrap: wrap !important;
            }
            body { padding-bottom: 16px !important; }
        """.trimIndent().replace("\\", "\\\\").replace("'", "\\'").replace("\n", " ")
        web.evaluateJavascript(
            """
            (function(){
              var s = document.getElementById('pb-sm-style');
              if (!s) {
                s = document.createElement('style');
                s.id = 'pb-sm-style';
                document.documentElement.appendChild(s);
              }
              s.textContent = '$css';
            })();
            """.trimIndent(),
            null,
        )
    }

    @Deprecated("Deprecated in Java")
    override fun onBackPressed() {
        when {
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
