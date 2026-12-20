using System.Text.Json;

namespace PhoneBox.Panel;

/// <summary>
/// Pulls the panel UI (<c>www</c>) from the paired agent so Settings › Updates on the agent
/// refreshes widget JS/CSS on the desk Panel without a separate Panel EXE install.
/// </summary>
internal static class PanelWwwSync
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public static string AssetsWwwDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PhoneBox", "panel-assets", "assets", "www");

    public static string StampPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PhoneBox", "panel-assets", "agent-www.version");

    public static string? CurrentStamp()
    {
        try
        {
            return File.Exists(StampPath) ? File.ReadAllText(StampPath).Trim() : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// True when LocalAppData holds an agent-synced www that should beat the Panel's embedded UI.
    /// False when the stamp is missing or this Panel EXE is newer than the last agent sync.
    /// </summary>
    public static bool PreferSyncedAssets()
    {
        var stamp = CurrentStamp();
        if (string.IsNullOrEmpty(stamp)) return false;
        // Panel EXE ahead of last agent sync → use embedded www until the agent catches up.
        if (PanelUpdater.IsNewer(PanelUpdater.CurrentVersion, stamp)) return false;
        return true;
    }

    /// <summary>
    /// Clears a stale agent sync when this Panel build is newer, so Resolve can extract embedded www.
    /// </summary>
    public static void InvalidateIfPanelNewer()
    {
        var stamp = CurrentStamp();
        if (string.IsNullOrEmpty(stamp)) return;
        if (!PanelUpdater.IsNewer(PanelUpdater.CurrentVersion, stamp)) return;
        try { if (File.Exists(StampPath)) File.Delete(StampPath); } catch { /* ignore */ }
        // Force ExtractEmbedded to rewrite assets/www (files may still be from the older agent).
        try
        {
            var sha = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PhoneBox", "panel-assets", "www.sha256");
            if (File.Exists(sha)) File.Delete(sha);
        }
        catch { /* ignore */ }
    }

    /// <summary>
    /// Downloads agent www into <see cref="AssetsWwwDir"/> when the agent version differs from the stamp.
    /// Returns true when files changed (caller should clear WebView cache and navigate).
    /// </summary>
    public static async Task<bool> TrySyncAsync(AgentClient client, CancellationToken ct = default)
    {
        if (!client.IsConnected) return false;
        try
        {
            var (status, _, body) = await client.ProxyAsync("GET", "/api/panel-www", null, null, ct).ConfigureAwait(false);
            if (status is < 200 or >= 300 || body.Length == 0) return false;
            var manifest = JsonSerializer.Deserialize<Manifest>(body, JsonOpts);
            if (manifest?.Version is not { Length: > 0 } ver || manifest.Files is not { Count: > 0 })
                return false;

            var stamp = CurrentStamp();
            if (string.Equals(stamp, ver, StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(AssetsWwwDir, "index.html")))
                return false;

            var dest = AssetsWwwDir;
            var staging = dest + ".staging-" + Guid.NewGuid().ToString("n")[..8];
            try
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
                Directory.CreateDirectory(staging);

                var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in manifest.Files)
                {
                    if (!IsSafeWwwFile(file)) continue;
                    var (fs, _, bytes) = await client.ProxyAsync(
                        "GET", "/api/panel-www/" + file.Replace('\\', '/'), null, null, ct).ConfigureAwait(false);
                    if (fs is < 200 or >= 300 || bytes.Length == 0)
                        throw new InvalidOperationException($"Could not download panel UI file {file} ({fs})");
                    var path = Path.Combine(staging, file.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await File.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false);
                    kept.Add(file.Replace('\\', '/'));
                }

                if (!File.Exists(Path.Combine(staging, "index.html")))
                    throw new InvalidOperationException("Agent panel UI is missing index.html");

                // Publish in place — never Directory.Delete(dest). WebView2 keeps a live folder mapping to
                // panel-assets/assets/www; deleting it mid-session stripped CSS/JS and broke the left page
                // bar and gauges (same look as a half-loaded Panel).
                Directory.CreateDirectory(dest);
                foreach (var src in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(staging, src);
                    var dst = Path.Combine(dest, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                    File.Copy(src, dst, overwrite: true);
                }
                if (Directory.Exists(dest))
                {
                    foreach (var existing in Directory.EnumerateFiles(dest, "*", SearchOption.AllDirectories))
                    {
                        var rel = Path.GetRelativePath(dest, existing).Replace('\\', '/');
                        if (!kept.Contains(rel))
                        {
                            try { File.Delete(existing); } catch { /* file in use */ }
                        }
                    }
                }

                var root = Path.GetDirectoryName(Path.GetDirectoryName(dest))!; // …/panel-assets
                Directory.CreateDirectory(root);
                await File.WriteAllTextAsync(StampPath, ver, ct).ConfigureAwait(false);
                return true;
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    try { Directory.Delete(staging, recursive: true); } catch { /* ignore */ }
                }
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSafeWwwFile(string file)
    {
        if (string.IsNullOrWhiteSpace(file) || file.Contains("..", StringComparison.Ordinal)) return false;
        file = file.Replace('\\', '/');
        return System.Text.RegularExpressions.Regex.IsMatch(file, @"^(widgets/)?[A-Za-z0-9_.-]+$");
    }

    private sealed class Manifest
    {
        public string? Version { get; set; }
        public List<string>? Files { get; set; }
    }
}
