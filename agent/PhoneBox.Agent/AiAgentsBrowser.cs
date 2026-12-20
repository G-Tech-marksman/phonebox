using System.Diagnostics;

namespace PhoneBox.Agent;

/// <summary>
/// Opens https://cursor.com/agents inside a PhoneBox Windows WebView2 window (preferred),
/// reusing the same window / session. Falls back to Edge/Chrome --app with a PhoneBox profile.
/// </summary>
public static class AiAgentsBrowser
{
    public const string Url = "https://cursor.com/agents";

    /// <summary>%LOCALAPPDATA%\PhoneBox\cursor-agents-profile — cookies/session for Cursor Agents only.</summary>
    public static string ProfileDir => Path.Combine(AppPaths.LocalDir, "cursor-agents-profile");

    public static object Status()
    {
        var profile = ProfileDir;
        var hasProfile = Directory.Exists(profile) && Directory.EnumerateFileSystemEntries(profile).Any();
#if WINDOWS_AGENT
        var phoneboxWindow = AiAgentsHost.HasOpenWindow;
#else
        var phoneboxWindow = false;
#endif
        return new
        {
            ok = true,
            url = Url,
            profile,
            hasProfile,
            windows = OperatingSystem.IsWindows(),
            phoneboxWindow,
            mode = phoneboxWindow ? "phonebox-webview" : null,
            browser = OperatingSystem.IsWindows() ? (FindEdge() ?? FindChrome() ?? "webview2") : "default",
            hint = OperatingSystem.IsWindows()
                ? "Open pulls Cursor Agents into a PhoneBox window (WebView2). Sign in once; reopen focuses the same session."
                : "Opens Cursor Agents in your default browser (in-PhoneBox window is Windows-only).",
        };
    }

    public static object Open()
    {
        Directory.CreateDirectory(ProfileDir);
#if WINDOWS_AGENT
        return AiAgentsHost.OpenOrFocus();
#else
        return OpenExternalFallback(null);
#endif
    }

    /// <summary>Edge/Chrome --app or default browser when WebView2 is unavailable.</summary>
    public static object OpenExternalFallback(string? reason)
    {
        if (OperatingSystem.IsWindows())
        {
            var edge = FindEdge();
            if (edge is not null)
                return LaunchChromiumApp(edge, "edge-app", reason);
            var chrome = FindChrome();
            if (chrome is not null)
                return LaunchChromiumApp(chrome, "chrome-app", reason);
        }

        try
        {
            Process.Start(new ProcessStartInfo(Url) { UseShellExecute = true });
            return new
            {
                ok = true,
                mode = "default-browser",
                url = Url,
                profile = ProfileDir,
                hint = reason is null
                    ? "Opened in the default browser."
                    : "WebView2 unavailable (" + reason + "); opened in the default browser.",
            };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message, url = Url, reason };
        }
    }

    private static object LaunchChromiumApp(string exe, string mode, string? reason)
    {
        try
        {
            // Prefer focusing an existing app window for this profile/URL before spawning another.
            // (AiAgentsHost also EnumWindows; here we just launch if needed.)
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--user-data-dir=" + ProfileDir);
            psi.ArgumentList.Add("--app=" + Url);
            psi.ArgumentList.Add("--new-window");
            Process.Start(psi);
            return new
            {
                ok = true,
                mode,
                url = Url,
                profile = ProfileDir,
                exe,
                hint = reason is null
                    ? "Opened in Edge/Chrome app window (PhoneBox profile)."
                    : "WebView2 unavailable (" + reason + "); opened Edge/Chrome app window instead.",
            };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message, url = Url, mode, reason };
        }
    }

    private static string? FindEdge()
    {
        foreach (var c in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
                 })
            if (File.Exists(c)) return c;
        return null;
    }

    private static string? FindChrome()
    {
        foreach (var c in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe"),
                 })
            if (File.Exists(c)) return c;
        return null;
    }
}
