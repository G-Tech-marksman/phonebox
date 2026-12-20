using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PhoneBox.Agent;

/// <summary>
/// PhoneBox-owned Windows window hosting https://cursor.com/agents in WebView2.
/// Reuses one window: Open focuses it if already open; pulls Cursor Agents into PhoneBox.
/// </summary>
public static class AiAgentsHost
{
    private static Form? _form;
    private static WebView2? _web;
    private static bool _ready;

    public static bool HasOpenWindow => _form is { IsDisposed: false };

    public static object OpenOrFocus()
    {
        Directory.CreateDirectory(AiAgentsBrowser.ProfileDir);
        // If Cursor Agents is already open anywhere (title match), focus those windows,
        // then open / focus the PhoneBox WebView2 window so the session lives inside PhoneBox.
        FocusExternalAgentsWindows();
        return UiDispatch.Run(OpenOrFocusCore);
    }

    private static object OpenOrFocusCore()
    {
        if (_form is { IsDisposed: false } existing)
        {
            if (existing.WindowState == FormWindowState.Minimized)
                existing.WindowState = FormWindowState.Normal;
            existing.Show();
            existing.BringToFront();
            existing.Activate();
            Native.SetForegroundWindow(existing.Handle);
            TryNavigateAgents();
            return new
            {
                ok = true,
                mode = "phonebox-webview",
                focused = true,
                url = AiAgentsBrowser.Url,
                profile = AiAgentsBrowser.ProfileDir,
                hint = "Brought the PhoneBox AI Agents window to the front.",
            };
        }

        try
        {
            var form = new Form
            {
                Text = "PhoneBox — AI Agents",
                Width = 1280,
                Height = 860,
                StartPosition = FormStartPosition.CenterScreen,
                MinimumSize = new System.Drawing.Size(800, 560),
                ShowInTaskbar = true,
            };
            try
            {
                using var iconStream = AppPaths.Resource("phonebox.ico");
                if (iconStream is not null)
                    form.Icon = new System.Drawing.Icon(iconStream, 32, 32);
            }
            catch { /* default icon */ }

            var web = new WebView2 { Dock = DockStyle.Fill };
            form.Controls.Add(web);
            form.FormClosed += (_, _) =>
            {
                _ready = false;
                _web = null;
                _form = null;
                try { web.Dispose(); } catch { }
                // Fallback STA (no tray yet): stop the message pump when the window closes.
                if (!UiDispatch.IsReady)
                {
                    try { Application.ExitThread(); } catch { }
                }
            };

            _form = form;
            _web = web;
            form.Show();
            form.Activate();
            Native.SetForegroundWindow(form.Handle);

            // Init WebView2 on the UI thread (async completion still on this sync context).
            _ = InitWebViewAsync(web);

            return new
            {
                ok = true,
                mode = "phonebox-webview",
                focused = false,
                url = AiAgentsBrowser.Url,
                profile = AiAgentsBrowser.ProfileDir,
                hint = "Opened Cursor Agents inside PhoneBox. Sign in once; the session stays in PhoneBox.",
            };
        }
        catch (Exception ex)
        {
            // WebView2 runtime missing — fall back to Edge/Chrome app window.
            return AiAgentsBrowser.OpenExternalFallback(ex.Message);
        }
    }

    private static async Task InitWebViewAsync(WebView2 web)
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: AiAgentsBrowser.ProfileDir);
            await web.EnsureCoreWebView2Async(env);
            web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            web.CoreWebView2.Settings.AreDevToolsEnabled = false;
            web.CoreWebView2.Navigate(AiAgentsBrowser.Url);
            _ready = true;
        }
        catch (Exception ex)
        {
            try
            {
                if (_form is { IsDisposed: false } f)
                {
                    MessageBox.Show(
                        f,
                        "WebView2 failed to start (" + ex.Message + "). Install the Microsoft Edge WebView2 Runtime, or use Edge/Chrome from the fallback.",
                        "PhoneBox AI Agents",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }
            catch { /* ignore */ }
            AiAgentsBrowser.OpenExternalFallback(ex.Message);
        }
    }

    private static void TryNavigateAgents()
    {
        if (!_ready || _web?.CoreWebView2 is null) return;
        try
        {
            var src = _web.CoreWebView2.Source ?? "";
            if (!src.Contains("cursor.com/agents", StringComparison.OrdinalIgnoreCase))
                _web.CoreWebView2.Navigate(AiAgentsBrowser.Url);
        }
        catch { /* ignore */ }
    }

    /// <summary>Focus any already-open Cursor Agents windows (PhoneBox profile Edge/Chrome app, or title match).</summary>
    private static void FocusExternalAgentsWindows()
    {
        try
        {
            Native.EnumWindows((hWnd, _) =>
            {
                if (!Native.IsWindowVisible(hWnd)) return true;
                var title = Native.GetWindowTitle(hWnd);
                if (string.IsNullOrEmpty(title)) return true;
                // Edge/Chrome --app windows and the site title often include Agents / Cursor.
                var hit =
                    title.Contains("cursor.com/agents", StringComparison.OrdinalIgnoreCase)
                    || (title.Contains("Agents", StringComparison.OrdinalIgnoreCase)
                        && title.Contains("Cursor", StringComparison.OrdinalIgnoreCase))
                    || title.Equals("PhoneBox — AI Agents", StringComparison.Ordinal);
                if (!hit) return true;
                Native.ShowWindow(hWnd, Native.SW_RESTORE);
                Native.SetForegroundWindow(hWnd);
                return true; // keep scanning — bring all matching to attention; PhoneBox window wins after
            }, 0);
        }
        catch { /* ignore */ }
    }

    private static class Native
    {
        public const int SW_RESTORE = 9;
        public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        public static string GetWindowTitle(IntPtr hWnd)
        {
            var len = GetWindowTextLength(hWnd);
            if (len <= 0) return "";
            var sb = new System.Text.StringBuilder(len + 1);
            _ = GetWindowText(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }
    }
}
