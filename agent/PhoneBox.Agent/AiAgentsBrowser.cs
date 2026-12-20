using System.Diagnostics;

namespace PhoneBox.Agent;

/// <summary>
/// Opens https://cursor.com/agents in a dedicated Windows Edge/Chrome app window with a
/// PhoneBox-owned browser profile so the Cursor login stays signed in between sessions.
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
        return new
        {
            ok = true,
            url = Url,
            profile,
            hasProfile,
            windows = OperatingSystem.IsWindows(),
            browser = OperatingSystem.IsWindows() ? (FindEdge() ?? FindChrome() ?? "default") : "default",
            hint = OperatingSystem.IsWindows()
                ? "Open opens a dedicated Edge/Chrome window. Sign in once; PhoneBox keeps that profile logged in."
                : "Opens Cursor Agents in your default browser (persistent profile is Windows-only).",
        };
    }

    public static object Open()
    {
        Directory.CreateDirectory(ProfileDir);
        if (OperatingSystem.IsWindows())
        {
            var edge = FindEdge();
            if (edge is not null)
                return LaunchChromiumApp(edge, "edge-app");
            var chrome = FindChrome();
            if (chrome is not null)
                return LaunchChromiumApp(chrome, "chrome-app");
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
                hint = "Opened in the default browser. On Windows, install Edge for a dedicated always-signed-in window.",
            };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message, url = Url };
        }
    }

    private static object LaunchChromiumApp(string exe, string mode)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // Dedicated profile = stay logged into Cursor; --app = window without full browser chrome.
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
                hint = "Signed-in session is stored under PhoneBox › cursor-agents-profile.",
            };
        }
        catch (Exception ex)
        {
            return new { ok = false, error = ex.Message, url = Url, mode };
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
