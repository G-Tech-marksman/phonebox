using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Panel;

/// <summary>
/// Checks GitHub for a newer PhoneBoxPanel.exe and replaces this process after download
/// (progress 0–100%, same idea as Settings › Updates download bars).
/// </summary>
internal static class PanelUpdater
{
    private const string Owner = "G-Tech-marksman";
    private const string Repo = "phonebox";
    private const string StableExeUrl =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBoxPanel.exe";
    private const string StableVersionUrl =
        "https://github.com/G-Tech-marksman/phonebox/releases/download/downloads/PhoneBoxPanel.version";

    private static readonly HttpClient Http = CreateClient();

    internal sealed record Offer(string Version, string DownloadUrl, string FileName);

    internal static string CurrentVersion
    {
        get
        {
            var asm = typeof(PanelUpdater).Assembly;
            var info = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                // Strip any "+git" suffix from InformationalVersion
                var cut = info.IndexOfAny(['+', ' ']);
                return cut > 0 ? info[..cut] : info;
            }
            return asm.GetName().Version?.ToString(3) ?? "0.0.0";
        }
    }

    internal static async Task<Offer?> CheckAsync(CancellationToken ct = default)
    {
        // Prefer stable downloads/.version + .exe (always latest published Panel).
        try
        {
            var ver = (await Http.GetStringAsync(StableVersionUrl, ct)).Trim();
            if (ver.Length > 0 && IsNewer(ver, CurrentVersion))
                return new Offer(ver, StableExeUrl, "PhoneBoxPanel.exe");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* fall through to releases API */ }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{Owner}/{Repo}/releases?per_page=20");
            using var resp = await Http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            Offer? best = null;
            foreach (var rel in doc.RootElement.EnumerateArray())
            {
                if (rel.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) continue;
                var tag = rel.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
                if (tag.Equals("downloads", StringComparison.OrdinalIgnoreCase)) continue;
                var ver = tag.TrimStart('v');
                if (!IsNewer(ver, CurrentVersion)) continue;
                if (!rel.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
                string? url = null, name = null;
                foreach (var a in assets.EnumerateArray())
                {
                    var n = a.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
                    var u = a.TryGetProperty("browser_download_url", out var bu) ? bu.GetString() : null;
                    if (u is null) continue;
                    if (n.Equals("PhoneBoxPanel.exe", StringComparison.OrdinalIgnoreCase)
                        || (n.StartsWith("PhoneBoxPanel-", StringComparison.OrdinalIgnoreCase)
                            && n.EndsWith("-win-x64.exe", StringComparison.OrdinalIgnoreCase)))
                    {
                        url = u;
                        name = n;
                        if (n.StartsWith("PhoneBoxPanel-", StringComparison.OrdinalIgnoreCase)) break;
                    }
                }
                if (url is null) continue;
                if (best is null || IsNewer(ver, best.Version))
                    best = new Offer(ver, url, name ?? "PhoneBoxPanel.exe");
            }
            return best;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            return null;
        }
    }

    /// <summary>Downloads to a sibling .new file and schedules a swap after this process exits.</summary>
    internal static async Task DownloadAndScheduleSwapAsync(
        Offer offer,
        IProgress<int>? progress,
        CancellationToken ct = default)
    {
        var exe = Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot locate the running PhoneBoxPanel.exe");
        var dir = Path.GetDirectoryName(exe)!;
        var staged = Path.Combine(dir, Path.GetFileName(exe) + ".new");
        var bak = Path.Combine(dir, Path.GetFileName(exe) + ".old");
        var script = Path.Combine(dir, "phonebox-panel-update.cmd");

        await DownloadToFileAsync(offer.DownloadUrl, staged, progress, ct);

        // Fresh install after update: drop all Panel sessions (pairings). Backup first via Sessions if needed.
        PairingStore.DeleteStoreFile();

        // cmd waits for our PID to exit, swaps files, clears sessions again, relaunches.
        var pid = Environment.ProcessId;
        var sessions = PairingStore.StoreFilePath;
        var lines = new[]
        {
            "@echo off",
            "setlocal",
            $":wait",
            $"tasklist /FI \"PID eq {pid}\" 2>NUL | find \"{pid}\" >NUL",
            "if not errorlevel 1 (",
            "  timeout /t 1 /nobreak >NUL",
            "  goto wait",
            ")",
            $"if exist \"{bak}\" del /f /q \"{bak}\"",
            $"move /y \"{exe}\" \"{bak}\" >NUL",
            $"move /y \"{staged}\" \"{exe}\" >NUL",
            $"if exist \"{sessions}\" del /f /q \"{sessions}\"",
            $"start \"\" \"{exe}\"",
            $"del /f /q \"%~f0\"",
        };
        await File.WriteAllLinesAsync(script, lines, ct);

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{script}\"",
            WorkingDirectory = dir,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        Process.Start(psi);
    }

    private static async Task DownloadToFileAsync(string url, string path, IProgress<int>? progress, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength;
        await using var input = await resp.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buffer = new byte[81920];
        long read = 0;
        int lastPct = -1;
        while (true)
        {
            var n = await input.ReadAsync(buffer, ct);
            if (n == 0) break;
            await output.WriteAsync(buffer.AsMemory(0, n), ct);
            read += n;
            if (total is > 0)
            {
                var pct = (int)Math.Clamp(100L * read / total.Value, 0, 100);
                if (pct != lastPct)
                {
                    lastPct = pct;
                    progress?.Report(pct);
                }
            }
        }
        progress?.Report(100);
    }

    internal static bool IsNewer(string candidate, string current)
    {
        var a = Parse(candidate);
        var b = Parse(current);
        if (a is null || b is null)
            return !string.Equals(Normalize(candidate), Normalize(current), StringComparison.OrdinalIgnoreCase)
                && string.CompareOrdinal(Normalize(candidate), Normalize(current)) > 0;
        for (var i = 0; i < Math.Max(a.Count, b.Count); i++)
        {
            var x = i < a.Count ? a[i] : 0;
            var y = i < b.Count ? b[i] : 0;
            if (x != y) return x > y;
        }
        // Equal numeric core: higher gtech.N wins (numeric, not string — gtech.10 > gtech.9).
        var ca = ForkBuild(candidate);
        var cb = ForkBuild(current);
        if (ca is null && cb is null) return false;
        if (ca is null) return false;
        if (cb is null) return true;
        return ca.Value > cb.Value;
    }

    private static string Normalize(string v) => v.Trim().TrimStart('v', 'V');

    private static List<int>? Parse(string v)
    {
        var m = Regex.Match(Normalize(v), @"^(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:\.(\d+))?");
        if (!m.Success) return null;
        var list = new List<int>();
        for (var i = 1; i <= 4; i++)
            if (m.Groups[i].Success && int.TryParse(m.Groups[i].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                list.Add(n);
            else if (i <= 3) list.Add(0);
        return list;
    }

    private static int? ForkBuild(string v)
    {
        var m = Regex.Match(Normalize(v), @"-gtech\.(\d+)", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneBoxPanel-Updater");
        c.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        return c;
    }
}
