using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed record UpdateStatus(string AgentVersion, string? AppVersion, string? Latest, string? ReleaseUrl,
    bool AgentUpdate, bool AppUpdate, long? LastCheck, string State, string? Error, int? Progress,
    string? ApkLatest = null, string? ApkUrl = null, string? ApkName = null,
    string? ManagerApkLatest = null, string? ManagerApkUrl = null, string? ManagerApkName = null,
    string? AgentExeLatest = null, string? AgentExeUrl = null, string? AgentExeName = null,
    string? PanelExeLatest = null, string? PanelExeUrl = null, string? PanelExeName = null,
    string? WidgetsApkLatest = null, string? WidgetsApkUrl = null, string? WidgetsApkName = null,
    string? LhmZipLatest = null, string? LhmZipUrl = null, string? LhmZipName = null);

/// <summary>
/// Keeps the agent and the phone app up to date from GitHub releases (PhoneBox-&lt;v&gt;.apk / PhoneBox.apk and
/// PhoneBoxAgent-&lt;v&gt;-&lt;rid&gt;.zip, rid = win-x64, linux-x64, linux-arm64, osx-arm64 or osx-x64):
///  - phone: installed with "adb install -r" while the phone is on USB (no prompt on the phone). Android refuses
///    an APK signed with a different key, and the agent never uninstalls to force it. Settings → Updates can also
///    check and download the latest APK asset for sideload without USB.
///  - agent: files are swapped in place (running files are renamed to *.old, which Windows allows) and the agent
///    restarts itself. Only when running from the installed location, never from a build folder. An agent running
///    from PhoneBox.app (the macOS disk image, PhoneBox-&lt;v&gt;-&lt;rid&gt;.dmg) replaces the whole app from the new image.
/// </summary>
public sealed class UpdateService(ConfigStore cfg, AdbReverse adb, IHostApplicationLifetime life, ILogger<UpdateService> log) : BackgroundService
{
    // Properties (not static readonly): Windows service redirects AppPaths after process start.
    private static string DefaultInstallDir => AppPaths.InstallDir;
    private static readonly string ExeName = OperatingSystem.IsWindows() ? "PhoneBoxAgent.exe" : "PhoneBoxAgent";
    private static string Downloads => Path.Combine(AppPaths.LocalDir, "updates");
    internal string DownloadsDir { get; init; } = Path.Combine(AppPaths.LocalDir, "updates");
    /// <summary>Install folder the zip/self-update writes into (overridable in tests).</summary>
    internal string InstallDir { get; init; } = AppPaths.InstallDir;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly SemaphoreSlim _gate = new(1, 1);

    private Release? _latest;
    private Release? _latestApk;
    private Release? _latestManagerApk;
    private Release? _latestAgentExe;
    private Release? _latestPanelExe;
    private Release? _latestWidgetsApk;
    private Release? _latestLhmZip;
    private long? _lastCheck;
    private string _state = "idle";
    private string? _error;
    private int? _progress;
    // phones whose app update failed for _phoneRetryFor; kept apart from AppVersion, which any phone's request sets
    private volatile string[] _phoneRetry = [];
    private volatile string? _phoneRetryFor;

    /// <summary>Largest agent zip accepted via Settings › Updates upload (self-contained win-x64 is ~70–180 MB).</summary>
    public const long MaxUploadBytes = 512L * 1024 * 1024;

    /// <summary>Phone app version, reported by the app on every request (X-PhoneBox-App header).</summary>
    public static volatile string? AppVersion;

    public static bool RunningInstalled => SameFolder(AppContext.BaseDirectory, DefaultInstallDir);

    /// <summary>The PhoneBox.app this agent runs from (macOS disk image installs), else null.</summary>
    internal static string? BundleDir(string baseDirectory)
    {
        var exeDir = Resolved(baseDirectory);
        if (!exeDir.EndsWith("/Contents/MacOS", StringComparison.Ordinal)) return null;
        var app = Path.GetDirectoryName(Path.GetDirectoryName(exeDir));
        return app is not null && app.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? app : null;
    }

    public static bool RunningInBundle => OperatingSystem.IsMacOS() && BundleDir(AppContext.BaseDirectory) is not null;

    /// <summary>The agent can replace itself: from the install folder (setup, zip) or as PhoneBox.app (disk image).</summary>
    public static bool CanUpdateAgent => RunningInstalled || RunningInBundle;

    /// <summary>
    /// On macOS/Linux the .NET host reports the agent's folder with symbolic links resolved, while the install folder
    /// comes from HOME / XDG_DATA_HOME and may go through one (a home folder moved to another disk and linked back), so
    /// both sides are resolved before comparing.
    /// </summary>
    internal static bool SameFolder(string a, string b) =>
        string.Equals(Resolved(a), Resolved(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Resolved(string folder)
    {
        var full = Path.GetFullPath(folder).TrimEnd('\\', '/');
        if (OperatingSystem.IsWindows()) return full;
        IntPtr real;
        try { real = realpath(full, IntPtr.Zero); } // null when the folder does not exist: compare the path as it is
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return full; } // runs at startup: never fail it
        if (real == IntPtr.Zero) return full;
        try { return (Marshal.PtrToStringUTF8(real) ?? full).TrimEnd('/'); }
        finally { free(real); }
    }

    [DllImport("libc")] private static extern IntPtr realpath(string path, IntPtr resolved);
    [DllImport("libc")] private static extern void free(IntPtr pointer);

    /// <summary>Release used for desk-panel APK install/download: APK-capable pick, else the agent release when it has an APK.</summary>
    private Release? ApkSource =>
        _latestApk?.Apk is not null ? _latestApk : _latest?.Apk is not null ? _latest : null;

    private Release? ManagerApkSource =>
        _latestManagerApk?.ManagerApk is not null ? _latestManagerApk
        : _latest?.ManagerApk is not null ? _latest : null;

    private Release? AgentExeSource =>
        _latestAgentExe?.AgentExe is not null ? _latestAgentExe
        : _latest?.AgentExe is not null ? _latest : null;

    private Release? PanelExeSource =>
        _latestPanelExe?.PanelExe is not null ? _latestPanelExe
        : _latest?.PanelExe is not null ? _latest : null;

    private Release? WidgetsApkSource =>
        _latestWidgetsApk?.WidgetsApk is not null ? _latestWidgetsApk
        : _latest?.WidgetsApk is not null ? _latest : null;

    private Release? LhmZipSource =>
        _latestLhmZip?.LhmZip is not null ? _latestLhmZip
        : _latest?.LhmZip is not null ? _latest : null;

    /// <summary>A phone whose app update to the latest release failed has not had a successful retry yet.</summary>
    private bool PhoneRetryPending => ApkSource?.Version is { } latest && _phoneRetryFor == latest
        && _phoneRetry.Any(cfg.Get().UsesUsbDevice);

    public UpdateStatus Status()
    {
        var latest = _latest?.Version;
        var retry = PhoneRetryPending;
        var apk = ApkSource;
        var apkVer = apk?.Apk is not null ? apk.Version : null;
        var mgr = ManagerApkSource;
        var exe = AgentExeSource;
        var panel = PanelExeSource;
        var widgets = WidgetsApkSource;
        var lhm = LhmZipSource;
        return new UpdateStatus(AppPaths.Version, AppVersion, latest, _latest?.Url,
            latest is not null && Newer(latest, AppPaths.Version) && (RunningInBundle ? _latest!.AgentDmg : _latest!.AgentZip) is not null,
            apkVer is not null && (AppVersion is not null && Newer(apkVer, AppVersion) || retry),
            _lastCheck, _state, _error, _progress,
            apkVer, apk?.Apk, apk?.Apk is not null ? AssetName(apk.Apk) : null,
            mgr?.ManagerApk is not null ? mgr.Version : null,
            mgr?.ManagerApk,
            mgr?.ManagerApk is not null ? AssetName(mgr.ManagerApk) : null,
            exe?.AgentExe is not null ? exe.Version : null,
            exe?.AgentExe,
            exe?.AgentExe is not null ? AssetName(exe.AgentExe) : null,
            panel?.PanelExe is not null ? panel.Version : null,
            panel?.PanelExe,
            panel?.PanelExe is not null ? AssetName(panel.PanelExe) : null,
            widgets?.WidgetsApk is not null ? widgets.Version : null,
            widgets?.WidgetsApk,
            widgets?.WidgetsApk is not null ? AssetName(widgets.WidgetsApk) : null,
            lhm?.LhmZip is not null ? lhm.Version : null,
            lhm?.LhmZip,
            lhm?.LhmZip is not null ? AssetName(lhm.LhmZip) : null);
    }

    /// <summary>0–100 while a download or zip receive is in progress; null when idle or unknown size.</summary>
    internal static int? ProgressPercent(long read, long? total) =>
        total is > 0 ? (int)Math.Clamp(Math.Round(100.0 * read / total.Value), 0, 100) : null;

    private void SetProgress(int? percent) => _progress = percent is null ? null : Math.Clamp(percent.Value, 0, 100);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneBox/" + AppPaths.Version);
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        CleanupOldFiles();
        if (RunningInBundle) CleanupBundleLeftovers(BundleDir(AppContext.BaseDirectory)!);
        if (RunningInstalled) RemoveFrameworkDependentLeftovers(DefaultInstallDir, SingleFile);
        await Task.Delay(TimeSpan.FromSeconds(20), ct);
        var nextCheck = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            if (DateTime.UtcNow >= nextCheck)
            {
                await CheckAsync(ct);
                // a failed check (GitHub answering 504 now and then) is retried soon instead of in 6 hours
                nextCheck = DateTime.UtcNow + (_error?.StartsWith("Update check failed") == true ? TimeSpan.FromMinutes(15) : TimeSpan.FromHours(6));
            }
            if (cfg.Get().Updates.Auto) await ApplyAsync(ct, automatic: true);
            await Task.Delay(TimeSpan.FromMinutes(1), ct);
        }
    }

    public async Task CheckAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try { await CheckCoreAsync(ct); }
        finally { _gate.Release(); }
    }

    /// <summary>The check itself; the caller holds <see cref="_gate"/> (it is not reentrant).</summary>
    private async Task CheckCoreAsync(CancellationToken ct)
    {
        try
        {
            _state = "checking";
            var updates = cfg.Get().Updates;
            var repo = NormalizeRepo(updates.Repo) ?? "G-Tech-marksman/phonebox";
            var branch = string.IsNullOrWhiteSpace(updates.Branch) ? null : updates.Branch.Trim();
            // Never trust /releases/latest alone: APK-only tags (gtech.20+) were marked Latest and left the
            // agent with no zip, so Update now could not move past the last agent-capable release (gtech.19).
            // Desk-panel APK, Server Manager APK, and portable agent EXE are separate picks.
            using var list = JsonDocument.Parse(await ApiStringAsync($"https://api.github.com/repos/{repo}/releases?per_page=40", ct));
            JsonElement? r = PickAgentRelease(list.RootElement, AppPaths.Rid, branch);
            JsonElement? apkRel = PickApkRelease(list.RootElement, branch);
            JsonElement? mgrRel = PickManagerApkRelease(list.RootElement, branch);
            JsonElement? exeRel = PickAgentExeRelease(list.RootElement, "win-x64", branch);
            JsonElement? panelRel = PickPanelExeRelease(list.RootElement, "win-x64", branch);
            JsonElement? widgetsRel = PickWidgetsApkRelease(list.RootElement, branch);
            JsonElement? lhmRel = PickLhmZipRelease(list.RootElement, branch);
            if (r is null)
            {
                using var latest = JsonDocument.Parse(await ApiStringAsync($"https://api.github.com/repos/{repo}/releases/latest", ct));
                r = latest.RootElement.Clone();
            }
            apkRel ??= r;
            mgrRel ??= r;
            exeRel ??= r;
            panelRel ??= r;
            widgetsRel ??= r;
            lhmRel ??= r;
            var release = r.Value;
            var apkRelease = apkRel!.Value;
            var mgrRelease = mgrRel!.Value;
            var exeRelease = exeRel!.Value;
            var panelRelease = panelRel!.Value;
            var widgetsRelease = widgetsRel!.Value;
            var lhmRelease = lhmRel!.Value;
            RememberAssetApiUrls(release);
            RememberAssetApiUrls(apkRelease);
            RememberAssetApiUrls(mgrRelease);
            RememberAssetApiUrls(exeRelease);
            RememberAssetApiUrls(panelRelease);
            RememberAssetApiUrls(widgetsRelease);
            RememberAssetApiUrls(lhmRelease);
            _latest = SelectAssets(release, AppPaths.Rid);
            _latestApk = await ResolveDeskPanelReleaseVersionAsync(
                SelectAssets(apkRelease, AppPaths.Rid), apkRelease, ct);
            _latestManagerApk = await ResolveManagerReleaseVersionAsync(
                SelectAssets(mgrRelease, AppPaths.Rid), mgrRelease, ct);
            _latestAgentExe = await ResolveAgentExeReleaseVersionAsync(
                SelectAssets(exeRelease, "win-x64"), exeRelease, ct);
            _latestPanelExe = await ResolvePanelExeReleaseVersionAsync(
                SelectAssets(panelRelease, "win-x64"), panelRelease, ct);
            _latestWidgetsApk = await ResolveWidgetsReleaseVersionAsync(
                SelectAssets(widgetsRelease, AppPaths.Rid), widgetsRelease, ct);
            _latestLhmZip = await ResolveLhmReleaseVersionAsync(
                SelectAssets(lhmRelease, AppPaths.Rid), lhmRelease, ct);
            _lastCheck = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _error = null;
            _state = "idle";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // Never include the configured PAT in the status line (ex.Message can carry request URLs only).
            _error = "Update check failed: " + RedactToken(ex.Message);
            _state = "idle";
        }
    }

    /// <summary>
    /// When the desk-panel pick is <c>downloads</c>, read <c>PhoneBox.version</c> so Settings shows <c>1.0.1</c>.
    /// </summary>
    private async Task<Release> ResolveDeskPanelReleaseVersionAsync(Release selected, JsonElement release, CancellationToken ct)
    {
        if (selected.Apk is null) return selected;
        if (Version.TryParse(selected.Version.Split('-', '+')[0], out var ver)
            && ver.Major >= 1
            && !selected.Version.Contains("gtech", StringComparison.OrdinalIgnoreCase))
            return selected;

        string? versionUrl = null;
        if (release.TryGetProperty("assets", out var assets))
        {
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                if (!name.Equals("PhoneBox.version", StringComparison.OrdinalIgnoreCase)) continue;
                versionUrl = a.GetProperty("browser_download_url").GetString();
                break;
            }
        }
        if (versionUrl is null) return selected;
        try
        {
            var body = (await _http.GetStringAsync(versionUrl, ct)).Trim();
            string? line = null;
            foreach (var part in body.Split('\n', '\r'))
            {
                var t = part.Trim();
                if (t.Length > 0) { line = t; break; }
            }
            if (string.IsNullOrWhiteSpace(line)) return selected;
            return selected with { Version = line.TrimStart('v', 'V') };
        }
        catch
        {
            return selected;
        }
    }

    /// <summary>
    /// When the Manager pick is <c>downloads</c> (or another non-semver tag), read
    /// <c>PhoneBox-Server-Manager.version</c> so Settings shows <c>1.0.2</c> instead of the tag name.
    /// </summary>
    private async Task<Release> ResolveManagerReleaseVersionAsync(Release selected, JsonElement release, CancellationToken ct)
    {
        if (selected.ManagerApk is null) return selected;
        // manager-v* tags already normalize to 1.0.x via SelectAssets.
        if (TryParseManagerAppVersion("manager-v" + selected.Version, out _)) return selected;
        if (Version.TryParse(selected.Version.Split('-', '+')[0], out var ver)
            && ver.Major >= 1
            && !selected.Version.Contains("gtech", StringComparison.OrdinalIgnoreCase))
            return selected;

        string? versionUrl = null;
        if (release.TryGetProperty("assets", out var assets))
        {
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                if (!name.Equals("PhoneBox-Server-Manager.version", StringComparison.OrdinalIgnoreCase)) continue;
                versionUrl = a.GetProperty("browser_download_url").GetString();
                break;
            }
        }
        if (versionUrl is null) return selected;
        try
        {
            var body = (await _http.GetStringAsync(versionUrl, ct)).Trim();
            string? line = null;
            foreach (var part in body.Split('\n', '\r'))
            {
                var t = part.Trim();
                if (t.Length > 0) { line = t; break; }
            }
            if (string.IsNullOrWhiteSpace(line)) return selected;
            return selected with { Version = line.TrimStart('v', 'V') };
        }
        catch
        {
            return selected;
        }
    }

    /// <summary>
    /// Newest non-draft release that includes a PhoneBoxAgent zip (or macOS dmg) for <paramref name="rid"/>.
    /// When <paramref name="branch"/> is set, only releases targeting that commitish are considered first; if none
    /// have an agent package, falls back to any branch.
    /// </summary>
    public static JsonElement? PickAgentRelease(JsonElement releases, string rid, string? branch = null)
    {
        JsonElement? best = null;
        string? bestVer = null;
        JsonElement? bestAny = null;
        string? bestAnyVer = null;
        foreach (var item in releases.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            var selected = SelectAssets(item, rid);
            var hasAgent = selected.AgentZip is not null || selected.AgentDmg is not null;
            if (!hasAgent) continue;
            var target = item.TryGetProperty("target_commitish", out var tc) ? tc.GetString() : null;
            var branchMatch = branch is null
                || string.Equals(target, branch, StringComparison.OrdinalIgnoreCase);
            if (branchMatch && (bestVer is null || Newer(selected.Version, bestVer)))
            {
                best = item.Clone();
                bestVer = selected.Version;
            }
            if (bestAnyVer is null || Newer(selected.Version, bestAnyVer))
            {
                bestAny = item.Clone();
                bestAnyVer = selected.Version;
            }
        }
        return best ?? bestAny;
    }

    /// <summary>
    /// Desk-panel APK for Settings › Updates / sideload.
    /// Prefer stable <c>downloads/PhoneBox.apk</c> + <c>PhoneBox.version</c> (1.0.x with current widgets),
    /// then locked TRY1 / gtech.19 mirrors, then the newest versioned lean APK.
    /// </summary>
    public static JsonElement? PickApkRelease(JsonElement releases, string? branch = null)
    {
        JsonElement? knownGood = null;
        var knownGoodRank = int.MaxValue;
        JsonElement? downloads = null;
        JsonElement? best = null;
        string? bestVer = null;
        JsonElement? bestAny = null;
        string? bestAnyVer = null;
        foreach (var item in releases.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            var selected = SelectAssets(item, "win-x64");
            if (selected.Apk is null) continue;
            var tag = item.TryGetProperty("tag_name", out var tn) ? tn.GetString() ?? "" : "";
            var target = item.TryGetProperty("target_commitish", out var tc) ? tc.GetString() : null;
            var branchMatch = branch is null
                || string.Equals(target, branch, StringComparison.OrdinalIgnoreCase);

            var rank = CanonicalDeskPanelTagRank(tag);
            if (rank >= 0 && branchMatch && rank < knownGoodRank)
            {
                knownGood = item.Clone();
                knownGoodRank = rank;
            }
            if (string.Equals(tag, "downloads", StringComparison.OrdinalIgnoreCase) && branchMatch)
                downloads = item.Clone();

            if (!TryParsePhoneBoxVersion(selected.Version, out _)) continue;
            if (branchMatch && (bestVer is null || Newer(selected.Version, bestVer)))
            {
                best = item.Clone();
                bestVer = selected.Version;
            }
            if (bestAnyVer is null || Newer(selected.Version, bestAnyVer))
            {
                bestAny = item.Clone();
                bestAnyVer = selected.Version;
            }
        }
        return downloads ?? knownGood ?? best ?? bestAny;
    }

    /// <summary>Lower rank = preferred locked lean APK tag. -1 = not a known-good tag.</summary>
    internal static int CanonicalDeskPanelTagRank(string tag)
    {
        if (string.Equals(tag, "apk-manual-pair-3124", StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.Equals(tag, "v0.9.29-gtech.19", StringComparison.OrdinalIgnoreCase)) return 1;
        if (string.Equals(tag, "0.9.29-gtech.19", StringComparison.OrdinalIgnoreCase)) return 1;
        return -1;
    }

    /// <summary>
    /// Release that includes <c>PhoneBox-Server-Manager.apk</c>.
    /// Prefer dedicated Manager tags (<c>manager-v1.0.2</c>), then the stable <c>downloads</c> channel,
    /// then a PhoneBox <c>gtech.N</c> release that still bundles the APK (legacy).
    /// Manager app versions are independent of agent <c>gtech.N</c>, so a newer agent tag must not win
    /// over an older Manager APK attached to it.
    /// </summary>
    public static JsonElement? PickManagerApkRelease(JsonElement releases, string? branch = null)
    {
        JsonElement? bestManager = null;
        string? bestManagerVer = null;
        JsonElement? downloads = null;
        JsonElement? best = null;
        string? bestVer = null;
        JsonElement? bestAny = null;
        string? bestAnyVer = null;
        JsonElement? fallback = null;
        foreach (var item in releases.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            var selected = SelectAssets(item, "win-x64");
            if (selected.ManagerApk is null) continue;
            var tag = item.TryGetProperty("tag_name", out var tn) ? tn.GetString() ?? "" : "";
            var target = item.TryGetProperty("target_commitish", out var tc) ? tc.GetString() : null;
            var branchMatch = branch is null
                || string.Equals(target, branch, StringComparison.OrdinalIgnoreCase);

            if (TryParseManagerAppVersion(tag, out var managerVer))
            {
                if (branchMatch && (bestManagerVer is null || Newer(managerVer, bestManagerVer)))
                {
                    bestManager = item.Clone();
                    bestManagerVer = managerVer;
                }
                continue;
            }

            if (tag.Equals("downloads", StringComparison.OrdinalIgnoreCase))
            {
                downloads ??= item.Clone();
                continue;
            }

            if (!TryParsePhoneBoxVersion(selected.Version, out _))
            {
                fallback ??= item.Clone();
                continue;
            }
            if (branchMatch && (bestVer is null || Newer(selected.Version, bestVer)))
            {
                best = item.Clone();
                bestVer = selected.Version;
            }
            if (bestAnyVer is null || Newer(selected.Version, bestAnyVer))
            {
                bestAny = item.Clone();
                bestAnyVer = selected.Version;
            }
        }
        return bestManager ?? downloads ?? best ?? bestAny ?? fallback;
    }

    /// <summary>
    /// Parses Manager-only tags such as <c>manager-v1.0.2</c> / <c>manager-1.0.2</c> into <c>1.0.2</c>.
    /// </summary>
    internal static bool TryParseManagerAppVersion(string? raw, out string version)
    {
        version = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (!s.StartsWith("manager", StringComparison.OrdinalIgnoreCase)) return false;
        s = s[7..]; // strip "manager"
        if (s.StartsWith('-')) s = s[1..];
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var cut = s.IndexOfAny(['+', '-']);
        if (cut >= 0) s = s[..cut];
        if (!Version.TryParse(s, out var ver)) return false;
        version = ver.ToString();
        return true;
    }

    /// <summary>
    /// Newest non-draft release with a portable Windows agent EXE
    /// (<c>PhoneBoxAgent-&lt;v&gt;-win-x64.exe</c> or <c>PhoneBoxAgent.exe</c>). Prefer versioned assets; fall back to
    /// a stable <c>downloads</c>-style tag.
    /// </summary>
    public static JsonElement? PickAgentExeRelease(JsonElement releases, string rid = "win-x64", string? branch = null)
    {
        JsonElement? best = null;
        string? bestVer = null;
        JsonElement? bestAny = null;
        string? bestAnyVer = null;
        JsonElement? fallback = null;
        foreach (var item in releases.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            var selected = SelectAssets(item, rid);
            if (selected.AgentExe is null) continue;
            var target = item.TryGetProperty("target_commitish", out var tc) ? tc.GetString() : null;
            var branchMatch = branch is null
                || string.Equals(target, branch, StringComparison.OrdinalIgnoreCase);
            if (!TryParsePhoneBoxVersion(selected.Version, out _))
            {
                fallback ??= item.Clone();
                continue;
            }
            if (branchMatch && (bestVer is null || Newer(selected.Version, bestVer)))
            {
                best = item.Clone();
                bestVer = selected.Version;
            }
            if (bestAnyVer is null || Newer(selected.Version, bestAnyVer))
            {
                bestAny = item.Clone();
                bestAnyVer = selected.Version;
            }
        }
        return best ?? bestAny ?? fallback;
    }


    /// <summary>
    /// Newest non-draft release with a portable Windows Panel EXE
    /// (<c>PhoneBoxPanel-&lt;v&gt;-win-x64.exe</c> or <c>PhoneBoxPanel.exe</c>).
    /// Prefer dedicated Panel tags (<c>panel-v2.1.0</c>), then the stable <c>downloads</c> channel,
    /// then a PhoneBox <c>gtech.N</c> release that still bundles the EXE (legacy).
    /// Panel versions are independent of agent tags (<c>v5.0.0</c>), so a newer agent release that
    /// happens to ship an older Panel EXE must not win over <c>panel-v*</c> / <c>downloads</c>.
    /// </summary>
    public static JsonElement? PickPanelExeRelease(JsonElement releases, string rid = "win-x64", string? branch = null)
    {
        JsonElement? bestPanel = null;
        string? bestPanelVer = null;
        JsonElement? downloads = null;
        JsonElement? best = null;
        string? bestVer = null;
        JsonElement? bestAny = null;
        string? bestAnyVer = null;
        JsonElement? fallback = null;
        foreach (var item in releases.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            var selected = SelectAssets(item, rid);
            if (selected.PanelExe is null) continue;
            var tag = item.TryGetProperty("tag_name", out var tn) ? tn.GetString() ?? "" : "";
            var target = item.TryGetProperty("target_commitish", out var tc) ? tc.GetString() : null;
            var branchMatch = branch is null
                || string.Equals(target, branch, StringComparison.OrdinalIgnoreCase);

            if (TryParsePanelAppVersion(tag, out var panelVer))
            {
                if (branchMatch && (bestPanelVer is null || Newer(panelVer, bestPanelVer)))
                {
                    bestPanel = item.Clone();
                    bestPanelVer = panelVer;
                }
                continue;
            }

            if (tag.Equals("downloads", StringComparison.OrdinalIgnoreCase))
            {
                downloads ??= item.Clone();
                continue;
            }

            if (!TryParsePhoneBoxVersion(selected.Version, out _))
            {
                fallback ??= item.Clone();
                continue;
            }
            if (branchMatch && (bestVer is null || Newer(selected.Version, bestVer)))
            {
                best = item.Clone();
                bestVer = selected.Version;
            }
            if (bestAnyVer is null || Newer(selected.Version, bestAnyVer))
            {
                bestAny = item.Clone();
                bestAnyVer = selected.Version;
            }
        }
        return bestPanel ?? downloads ?? best ?? bestAny ?? fallback;
    }

    /// <summary>
    /// Parses Panel-only tags such as <c>panel-v2.1.0</c> / <c>panel-2.1.0</c> into <c>2.1.0</c>.
    /// </summary>
    internal static bool TryParsePanelAppVersion(string? raw, out string version)
    {
        version = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (!s.StartsWith("panel", StringComparison.OrdinalIgnoreCase)) return false;
        s = s[5..]; // strip "panel"
        if (s.StartsWith('-')) s = s[1..];
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var cut = s.IndexOfAny(['+', '-']);
        if (cut >= 0) s = s[..cut];
        if (!Version.TryParse(s, out var ver)) return false;
        version = ver.ToString();
        return true;
    }

    private void RememberAssetApiUrls(JsonElement release)
    {
        if (!release.TryGetProperty("assets", out var assets)) return;
        foreach (var a in assets.EnumerateArray())
            if (a.GetProperty("browser_download_url").GetString() is { } url && a.TryGetProperty("url", out var api) && api.GetString() is { } apiUrl)
                _apiUrls[url] = apiUrl;
    }

    /// <summary>
    /// Turns a github.com URL or <c>owner/name</c> into <c>owner/name</c>. Null when the value is empty or malformed.
    /// </summary>
    public static string? NormalizeRepo(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var s = input.Trim().TrimEnd('/');
        if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("github.com/", StringComparison.OrdinalIgnoreCase) || s.StartsWith("www.github.com/", StringComparison.OrdinalIgnoreCase))
        {
            if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return null;
            if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                && !uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase)) return null;
            var parts = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return null;
            s = parts[0] + "/" + parts[1];
        }
        var slash = s.IndexOf('/');
        if (slash <= 0 || slash != s.LastIndexOf('/') || slash >= s.Length - 1) return null;
        var owner = s[..slash];
        var name = s[(slash + 1)..];
        if (owner.Length is 0 or > 100 || name.Length is 0 or > 100) return null;
        if (owner.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
            || name.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.'))) return null;
        return owner + "/" + name;
    }

    private string? ConfiguredToken()
    {
        var t = cfg.Get().Updates.Token?.Trim();
        return string.IsNullOrEmpty(t) ? null : t;
    }

    private string RedactToken(string message)
    {
        var t = ConfiguredToken();
        return t is null ? message : message.Replace(t, "[redacted]", StringComparison.Ordinal);
    }

    /// <summary>Installs whatever is newer: the phone app first (needs USB), then the agent (restarts it).</summary>
    /// <param name="automatic">Called by the once-a-minute loop: an app update that already failed for this release is not tried again by itself.</param>
    public async Task ApplyAsync(CancellationToken ct = default, bool automatic = false)
    {
        var s = Status();
        if (!s.AppUpdate && !s.AgentUpdate) return;
        if (!await _gate.WaitAsync(0, ct)) return;
        try
        {
            // the agent was just replaced and is restarting: this (old) process still sees the update as pending,
            // and a second swap would trip over its own files
            if (_state == "restarting") return;
            var attempted = false;
            var failed = false;
            if (s.AppUpdate && adb.Connected)
            {
                attempted = true;
                // a phone that refuses the app must not keep the agent itself from updating
                try { await UpdatePhoneAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failed = true;
                    _error = ex.Message;
                    log.LogWarning("phone update failed: {Msg}", ex.Message);
                }
            }
            if (s.AgentUpdate && CanUpdateAgent && !(automatic && RunningInBundle && _bundleFailedVersion is { } failed1 && failed1 == _latest?.Version))
            {
                attempted = true;
                if (RunningInBundle) await UpdateBundleAsync(ct);
                else await UpdateAgentAsync(ct);
            }
            // A phone still waiting for its retry (unplugged during this round, so nothing was installed on it) keeps the
            // reason its update failed: the update stays pending in Status and needs that explanation next to it.
            if (attempted && !failed && !PhoneRetryPending) _error = null;
            // Settings › Updates expects a restart after every successful apply (zip path does the same).
            if (attempted && !failed && _state != "restarting")
            {
                log.LogInformation("update finished, restarting agent");
                _state = "restarting";
                SetProgress(100);
                AppRestart.Requested = true;
                life.StopApplication();
            }
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            log.LogWarning("update failed: {Msg}", ex.Message);
        }
        finally
        {
            if (_state != "restarting")
            {
                _state = "idle";
                SetProgress(null);
            }
            _gate.Release();
        }
    }

    /// <summary>
    /// Installs an agent zip uploaded from Settings › Updates, then restarts. Only for an installed (non-bundle) agent.
    /// </summary>
    public async Task ApplyFromZipAsync(Stream zipStream, long? contentLength, CancellationToken ct = default)
    {
        if (!RunningInstalled)
            throw new InvalidOperationException("this copy is not in the install folder, so it cannot update itself from a zip");
        if (!await _gate.WaitAsync(0, ct))
            throw new InvalidOperationException("an update is already running");
        string? zipPath = null;
        try
        {
            _error = null;
            _state = "uploading";
            SetProgress(0);
            Directory.CreateDirectory(DownloadsDir);
            zipPath = Path.Combine(DownloadsDir, "agent-upload-" + Guid.NewGuid().ToString("N") + ".zip");
            await using (var dst = File.Create(zipPath))
                await CopyWithProgressAsync(zipStream, dst, contentLength, ct);
            SetProgress(100);
            _state = "updating agent";
            InstallAgentFromZip(zipPath, "upload");
            log.LogInformation("agent updated from uploaded zip, restarting");
            _state = "restarting";
            SetProgress(100);
            AppRestart.Requested = true;
            life.StopApplication();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _error = ex.Message;
            log.LogWarning("zip update failed: {Msg}", ex.Message);
            throw;
        }
        finally
        {
            if (zipPath is not null) try { File.Delete(zipPath); } catch { }
            if (_state != "restarting")
            {
                _state = "idle";
                SetProgress(null);
            }
            _gate.Release();
        }
    }

    /// <summary>
    /// Installs the phone app on the connected phones that do not have it, from the GitHub release of this agent's
    /// version (or the latest one): for agents installed on their own, e.g. with winget or Scoop.
    /// </summary>
    public async Task<string?> InstallAppAsync(CancellationToken ct = default)
    {
        var targets = adb.MissingApp.Where(cfg.Get().UsesUsbDevice).ToArray();
        if (targets.Length == 0) return "no connected phone is missing the app";
        if (!await _gate.WaitAsync(0, ct)) return "an update is already running";
        try
        {
            _state = "installing the phone app";
            if (ApkSource?.Apk is null) { await CheckCoreAsync(ct); _state = "installing the phone app"; } // not CheckAsync: this method already holds the gate
            var release = ApkSource;
            if (release?.Apk is null) return "could not find the phone app in the GitHub releases";
            var apk = await VerifiedDownloadAsync(release.Apk, ApkLocalName(release), ct, release: release);
            var adbExe = AdbReverse.FindAdb(cfg.Get().AdbPath) ?? throw new InvalidOperationException("adb not found");
            var failed = new List<string>();
            var attempted = false;
            foreach (var serial in targets)
            {
                try
                {
                    if (!cfg.Get().UsesUsbDevice(serial)) continue;
                    attempted = true;
                    var output = await InstallAsync(adbExe, serial, apk, replace: false, ct);
                    if (!output.Contains("Success")) failed.Add($"installing on {serial} failed: {output.Trim().Split('\n').LastOrDefault()}");
                    else log.LogInformation("phone app {Version} installed on {Serial}", release.Version, serial);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failed.Add($"installing on {serial} failed: {ex.Message}");
                }
            }
            return failed.Count > 0 ? string.Join("; ", failed)
                : attempted ? null : "no connected phone is missing the app";
        }
        catch (Exception ex) { return ex.Message; }
        finally
        {
            _state = "idle";
            SetProgress(null);
            _gate.Release();
        }
    }

    private async Task UpdatePhoneAsync(CancellationToken ct)
    {
        _state = "updating phone app";
        SetProgress(null);
        var release = ApkSource ?? throw new InvalidOperationException("could not find the phone app in the GitHub releases");
        // decided before the download: a phone that already has the new app can report it while the APK downloads,
        // and must not turn this into a retry that skips the phones that never got it
        var appCurrent = AppVersion is not null && !Newer(release.Version, AppVersion);
        var apk = await VerifiedDownloadAsync(release.Apk!, ApkLocalName(release), ct, release: release);
        var adbExe = AdbReverse.FindAdb(cfg.Get().AdbPath) ?? throw new InvalidOperationException("adb not found");
        var connected = adb.Devices.Split(", ", StringSplitOptions.RemoveEmptyEntries);
        var retry = _phoneRetryFor == release.Version ? _phoneRetry : [];
        var targets = PhoneTargets(connected, appCurrent, retry);
        var attempted = new HashSet<string>();
        var failed = new List<(string Serial, string Why)>();
        foreach (var serial in targets)
        {
            if (!cfg.Get().UsesUsbDevice(serial)) continue;
            string output;
            try
            {
                // updated another way meanwhile (by hand, or from a store): nothing to install, and no retry left (#353)
                var current = AppCurrentOn(await InstalledDumpAsync(adbExe, serial, ct), release.Version);
                if (!cfg.Get().UsesUsbDevice(serial)) continue;
                attempted.Add(serial);
                if (current)
                {
                    log.LogInformation("phone app on {Serial} is already {Version}", serial, release.Version);
                    continue;
                }
                output = await InstallAsync(adbExe, serial, apk, replace: true, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                attempted.Add(serial);
                failed.Add((serial, ex.Message)); // a phone that hangs (time limit) must not cost the others their update
                continue;
            }
            if (!output.Contains("Success"))
            {
                // the next phone still gets its update (a refused one, e.g. signed with another key, keeps its app)
                failed.Add((serial, output.Trim().Split('\n').LastOrDefault() ?? ""));
                continue;
            }
            log.LogInformation("phone app on {Serial} updated to {Version}", serial, release.Version);
            try { await Run(adbExe, ["-s", serial, "shell", "am", "start", "-n", AdbReverse.PanelActivity], ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogInformation("{Serial}: could not open the panel after the update ({Msg})", serial, ex.Message); // updated anyway
            }
        }
        _phoneRetry = NextPhoneRetry(retry, attempted.ToArray(), failed.Select(f => f.Serial).Concat(targets.Except(attempted)).ToArray());
        _phoneRetryFor = release.Version;
        // a phone that failed keeps the update pending (Status), whatever version the other phones report
        if (failed.Count > 0) throw new InvalidOperationException("phone update failed on " + string.Join("; ", failed.Select(f => $"{f.Serial}: {f.Why}")));
        if (attempted.Count > 0) AppVersion = release.Version;
    }

    /// <summary>
    /// Downloads the latest desk-panel APK into the updates folder for a browser download (Settings → Updates).
    /// Uses the same GitHub releases flow and checksum check as USB install.
    /// </summary>
    public async Task<(string? Path, string? FileName, string? Error)> PrepareApkDownloadAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) return (null, null, "an update is already running");
        try
        {
            _state = "downloading phone app";
            SetProgress(null);
            if (ApkSource?.Apk is null)
            {
                await CheckCoreAsync(ct);
                _state = "downloading phone app";
            }
            var release = ApkSource;
            if (release?.Apk is null) return (null, null, "could not find PhoneBox.apk in the GitHub releases");
            var name = ApkLocalName(release);
            var path = await VerifiedDownloadAsync(release.Apk, name, ct, release: release);
            return (path, name, null);
        }
        catch (Exception ex) { return (null, null, RedactToken(ex.Message)); }
        finally
        {
            _state = "idle";
            SetProgress(null);
            _gate.Release();
        }
    }

    /// <summary>Downloads PhoneBox Server Manager APK for sideload (Settings → Updates).</summary>
    public async Task<(string? Path, string? FileName, string? Error)> PrepareManagerApkDownloadAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) return (null, null, "an update is already running");
        try
        {
            _state = "downloading phone manager";
            SetProgress(null);
            // Always refresh so version + URL match GitHub (avoids a stale in-memory pick).
            await CheckCoreAsync(ct);
            _state = "downloading phone manager";
            var release = ManagerApkSource;
            if (release?.ManagerApk is null)
                return (null, null, "could not find PhoneBox-Server-Manager.apk in the GitHub releases");
            var name = ManagerApkLocalName(release);
            var path = await VerifiedDownloadAsync(release.ManagerApk, name, ct, release: release);
            return (path, name, null);
        }
        catch (Exception ex) { return (null, null, RedactToken(ex.Message)); }
        finally
        {
            _state = "idle";
            SetProgress(null);
            _gate.Release();
        }
    }

    /// <summary>Downloads the portable Windows agent EXE for a browser save (Settings → Updates).</summary>
    public async Task<(string? Path, string? FileName, string? Error)> PrepareAgentExeDownloadAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) return (null, null, "an update is already running");
        try
        {
            _state = "downloading agent exe";
            SetProgress(null);
            if (AgentExeSource?.AgentExe is null)
            {
                await CheckCoreAsync(ct);
                _state = "downloading agent exe";
            }
            var release = AgentExeSource;
            if (release?.AgentExe is null)
                return (null, null, "could not find PhoneBoxAgent.exe in the GitHub releases");
            var name = AgentExeLocalName(release);
            var path = await VerifiedDownloadAsync(release.AgentExe, name, ct, release: release);
            return (path, name, null);
        }
        catch (Exception ex) { return (null, null, RedactToken(ex.Message)); }
        finally
        {
            _state = "idle";
            SetProgress(null);
            _gate.Release();
        }
    }

    /// <summary>Downloads the portable Windows Panel EXE for a browser save (Settings → Updates).</summary>
    public async Task<(string? Path, string? FileName, string? Error)> PreparePanelExeDownloadAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) return (null, null, "an update is already running");
        try
        {
            _state = "downloading panel exe";
            SetProgress(null);
            await CheckCoreAsync(ct);
            _state = "downloading panel exe";
            var release = PanelExeSource;
            if (release?.PanelExe is null)
                return (null, null, "could not find PhoneBoxPanel.exe in the GitHub releases");
            var name = PanelExeLocalName(release);
            var path = await VerifiedDownloadAsync(release.PanelExe, name, ct, release: release);
            return (path, name, null);
        }
        catch (Exception ex) { return (null, null, RedactToken(ex.Message)); }
        finally
        {
            _state = "idle";
            SetProgress(null);
            _gate.Release();
        }
    }

    /// <summary>Downloads the home-widgets desk-panel APK channel (Settings → Updates).</summary>
    public async Task<(string? Path, string? FileName, string? Error)> PrepareWidgetsApkDownloadAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) return (null, null, "an update is already running");
        try
        {
            _state = "downloading widgets apk";
            SetProgress(null);
            await CheckCoreAsync(ct);
            _state = "downloading widgets apk";
            var release = WidgetsApkSource;
            if (release?.WidgetsApk is null)
                return (null, null, "could not find PhoneBoxWidgets.apk in the GitHub releases");
            var name = WidgetsApkLocalName(release);
            var path = await VerifiedDownloadAsync(release.WidgetsApk, name, ct, release: release);
            return (path, name, null);
        }
        catch (Exception ex) { return (null, null, RedactToken(ex.Message)); }
        finally
        {
            _state = "idle";
            SetProgress(null);
            _gate.Release();
        }
    }

    /// <summary>Downloads the bundled LibreHardwareMonitor portable zip (Settings → Updates).</summary>
    public async Task<(string? Path, string? FileName, string? Error)> PrepareLhmZipDownloadAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) return (null, null, "an update is already running");
        try
        {
            _state = "downloading librehardwaremonitor";
            SetProgress(null);
            await CheckCoreAsync(ct);
            _state = "downloading librehardwaremonitor";
            var release = LhmZipSource;
            if (release?.LhmZip is null)
                return (null, null, "could not find LibreHardwareMonitor.zip in the GitHub releases");
            var name = LhmZipLocalName(release);
            var path = await VerifiedDownloadAsync(release.LhmZip, name, ct, release: release);
            return (path, name, null);
        }
        catch (Exception ex) { return (null, null, RedactToken(ex.Message)); }
        finally
        {
            _state = "idle";
            SetProgress(null);
            _gate.Release();
        }
    }

    /// <summary>Local filename for a downloaded desk-panel APK: keep <c>PhoneBox.apk</c> as-is, else <c>PhoneBox-&lt;v&gt;.apk</c>.</summary>
    internal static string ApkLocalName(Release release)
    {
        var asset = release.Apk is not null ? AssetName(release.Apk) : "PhoneBox.apk";
        if (asset.Equals("PhoneBox.apk", StringComparison.OrdinalIgnoreCase)) return asset;
        return $"PhoneBox-{release.Version}.apk";
    }

    internal static string ManagerApkLocalName(Release release)
    {
        var asset = release.ManagerApk is not null ? AssetName(release.ManagerApk) : "PhoneBox-Server-Manager.apk";
        if (!asset.Equals("PhoneBox-Server-Manager.apk", StringComparison.OrdinalIgnoreCase)) return asset;
        var ver = release.Version?.Trim() ?? "";
        if (ver.Length > 0
            && !ver.Equals("downloads", StringComparison.OrdinalIgnoreCase)
            && (TryParseManagerAppVersion("manager-v" + ver, out _) || TryParsePhoneBoxVersion(ver, out _)))
            return $"PhoneBox-Server-Manager-{ver}.apk";
        return asset;
    }

    internal static string AgentExeLocalName(Release release)
    {
        var asset = release.AgentExe is not null ? AssetName(release.AgentExe) : "PhoneBoxAgent.exe";
        if (asset.Equals("PhoneBoxAgent.exe", StringComparison.OrdinalIgnoreCase)
            && TryParsePhoneBoxVersion(release.Version, out _))
            return $"PhoneBoxAgent-{release.Version}-win-x64.exe";
        return asset;
    }

    internal static string WidgetsApkLocalName(Release release)
    {
        var asset = release.WidgetsApk is not null ? AssetName(release.WidgetsApk) : "PhoneBoxWidgets.apk";
        if (asset.Equals("PhoneBoxWidgets.apk", StringComparison.OrdinalIgnoreCase)
            && TryParsePhoneBoxVersion(release.Version, out _))
            return $"PhoneBox-{release.Version}-widgets.apk";
        return asset;
    }

    internal static string LhmZipLocalName(Release release)
    {
        var asset = release.LhmZip is not null ? AssetName(release.LhmZip) : "LibreHardwareMonitor.zip";
        if (asset.Equals("LibreHardwareMonitor.zip", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(release.Version)
            && !release.Version.Equals("downloads", StringComparison.OrdinalIgnoreCase))
            return $"LibreHardwareMonitor-{release.Version}.zip";
        return asset;
    }

    internal static string PanelExeLocalName(Release release)
    {
        var asset = release.PanelExe is not null ? AssetName(release.PanelExe) : "PhoneBoxPanel.exe";
        if (asset.Equals("PhoneBoxPanel.exe", StringComparison.OrdinalIgnoreCase)
            && TryParsePhoneBoxVersion(release.Version, out _))
            return $"PhoneBoxPanel-{release.Version}-win-x64.exe";
        return asset;
    }

    // Next to PhoneBox.app, so the swap is a rename on one volume.
    private const string BundleStaging = ".PhoneBox-update.app", BundleOld = ".PhoneBox-old.app";

    /// <summary>
    /// PhoneBox.app (macOS disk image): download the release's .dmg (checked against SHA256SUMS like every asset), copy
    /// the new PhoneBox.app out of it, check its signature, swap it for the running one and restart. The app is replaced
    /// as a whole, because a bundle's signature seals its files: swapping only the executable would break it.
    /// </summary>
    private async Task UpdateBundleAsync(CancellationToken ct)
    {
        try { await UpdateBundleCoreAsync(ct); }
        // A failure that trying again will not change (a folder that is not writable, a signature that does not match) is
        // remembered for this release: the loop that runs every minute must not download and check the image again each time.
        catch (Exception ex) when (ex is not OperationCanceledException && !Transient(ex, ct))
        {
            _bundleFailedVersion = _latest?.Version;
            throw;
        }
    }

    // the release whose app update failed for a reason that a retry does not fix; a newer release, or Install update by hand, tries again
    private volatile string? _bundleFailedVersion;

    private async Task UpdateBundleCoreAsync(CancellationToken ct)
    {
        _state = "updating agent";
        var app = BundleDir(AppContext.BaseDirectory)!;
        var parent = Path.GetDirectoryName(app)!;
        var staging = Path.Combine(parent, BundleStaging);
        // before the download: an app in a folder the user cannot write to fails at once, not after 50 MB
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        try { Directory.CreateDirectory(staging); Directory.Delete(staging); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new InvalidOperationException($"{parent} is not writable, so PhoneBox.app cannot update itself there; move it to ~/Applications or install the new version by hand");
        }
        var dmg = await VerifiedDownloadAsync(_latest!.AgentDmg!, $"PhoneBox-{_latest.Version}-{AppPaths.Rid}.dmg", ct, requireSums: true);
        try
        {
            await ExtractAppAsync(dmg, staging, ct);
            var verify = new ProcessStartInfo("/usr/bin/codesign");
            foreach (var arg in new[] { "--verify", "--deep", "--strict", staging }) verify.ArgumentList.Add(arg);
            var signed = await ToolProcess.RunAsync(verify, TimeSpan.FromMinutes(1), ct);
            if (signed.ExitCode != 0) throw new InvalidOperationException("the new PhoneBox.app's signature does not verify; the update was not installed: " + (signed.Output + signed.Error).Trim());
            // The new app must be signed by the identity of the one that runs. A valid signature alone would accept any
            // certificate (SHA256SUMS comes from the same release as the image). A copy signed ad hoc (a build from source) has
            // only a hash as its requirement, which cannot be pinned.
            var running = await DesignatedRequirementAsync(app, ct);
            if (!CodeHashOnly(running))
            {
                var pin = new ProcessStartInfo("/usr/bin/codesign");
                foreach (var arg in new[] { "--verify", "-R=" + running, staging }) pin.ArgumentList.Add(arg);
                var pinned = await ToolProcess.RunAsync(pin, TimeSpan.FromMinutes(1), ct);
                if (pinned.ExitCode != 0) throw new InvalidOperationException("the new PhoneBox.app is not signed by the same identity as the running one; the update was not installed: " + (pinned.Output + pinned.Error).Trim());
            }
            else log.LogWarning("the running PhoneBox.app is signed ad hoc (its requirement is only a code hash), so the update's signing identity cannot be checked against it");
            // The path is read now: once the running app is renamed, the OS no longer says where it lives.
            AppRestart.Executable = Environment.ProcessPath;
            SwapBundle(app, staging);
        }
        catch
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
            throw;
        }
        log.LogInformation("agent updated to {Version}, restarting", _latest.Version);
        _state = "restarting";
        AppRestart.Requested = true;
        life.StopApplication();
    }

    /// <summary>The designated requirement codesign reports for a signed app or binary; throws when it cannot be read.</summary>
    internal static async Task<string> DesignatedRequirementAsync(string path, CancellationToken ct)
    {
        var start = new ProcessStartInfo("/usr/bin/codesign");
        foreach (var arg in new[] { "-d", "-r-", path }) start.ArgumentList.Add(arg);
        var result = await ToolProcess.RunAsync(start, TimeSpan.FromMinutes(1), ct);
        // A lookup that failed is not "ad hoc": it must not turn the identity check off
        if (result.ExitCode != 0 || ParseDesignatedRequirement(result.Output + "\n" + result.Error) is not { } requirement)
            throw new InvalidOperationException("could not read the running PhoneBox.app's signing requirement, so the update's signer cannot be checked and it was not installed: " + (result.Output + result.Error).Trim());
        return requirement;
    }

    internal static string? ParseDesignatedRequirement(string codesignOutput)
    {
        const string prefix = "designated => ";
        foreach (var line in codesignOutput.Split('\n'))
            if (line.StartsWith(prefix, StringComparison.Ordinal)) return line[prefix.Length..].Trim();
        return null;
    }

    /// <summary>
    /// True only for an ad hoc signature, whose whole requirement is the hash of that one build (cdhash H"..."): there is no
    /// identity to pin. Any other requirement is enforced on the update, and an empty one is refused.
    /// </summary>
    internal static bool CodeHashOnly(string? requirement)
    {
        if (string.IsNullOrWhiteSpace(requirement)) throw new InvalidOperationException("the running PhoneBox.app has an empty signing requirement, so the update's signer cannot be checked and it was not installed");
        // the whole expression, nothing before or after: "cdhash H"..." or anchor apple generic" is not a plain hash
        return System.Text.RegularExpressions.Regex.IsMatch(requirement.Trim(), "^cdhash H\"[0-9a-fA-F]+\"$");
    }

    /// <summary>Copies PhoneBox.app out of a disk image into <paramref name="destination"/> (the image is mounted read-only and detached again).</summary>
    internal static async Task ExtractAppAsync(string dmg, string destination, CancellationToken ct)
    {
        var mount = Path.Combine(Path.GetTempPath(), "phonebox-dmg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(mount);
        try
        {
            var attach = new ProcessStartInfo("/usr/bin/hdiutil");
            foreach (var arg in new[] { "attach", dmg, "-nobrowse", "-readonly", "-noverify", "-mountpoint", mount }) attach.ArgumentList.Add(arg);
            var attached = await ToolProcess.RunAsync(attach, TimeSpan.FromMinutes(2), ct);
            // "Resource temporarily unavailable" (EAGAIN): the disk image service is busy for a moment; try again
            for (var retry = 0; retry < 3 && attached.ExitCode != 0 && (attached.Output + attached.Error).Contains("temporarily unavailable", StringComparison.OrdinalIgnoreCase); retry++)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                attached = await ToolProcess.RunAsync(attach, TimeSpan.FromMinutes(2), ct);
            }
            if (attached.ExitCode != 0) throw new InvalidOperationException("could not open the disk image: " + (attached.Output + attached.Error).Trim());
            try
            {
                var source = Path.Combine(mount, "PhoneBox.app");
                if (!Directory.Exists(source)) throw new InvalidOperationException("the disk image has no PhoneBox.app");
                var copy = new ProcessStartInfo("/usr/bin/ditto"); // keeps the signature, permissions and extended attributes
                copy.ArgumentList.Add(source);
                copy.ArgumentList.Add(destination);
                var copied = await ToolProcess.RunAsync(copy, TimeSpan.FromMinutes(2), ct);
                if (copied.ExitCode != 0) throw new InvalidOperationException("could not copy PhoneBox.app out of the disk image: " + (copied.Output + copied.Error).Trim());
            }
            finally
            {
                var detach = new ProcessStartInfo("/usr/bin/hdiutil");
                foreach (var arg in new[] { "detach", mount, "-force" }) detach.ArgumentList.Add(arg);
                try { await ToolProcess.RunAsync(detach, TimeSpan.FromMinutes(1), CancellationToken.None); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(mount); } catch { } // an empty folder once detached
        }
    }

    /// <summary>Puts <paramref name="staging"/> where <paramref name="app"/> is, in two renames; the old app is kept aside until the new one is in place.</summary>
    internal static void SwapBundle(string app, string staging)
    {
        var old = Path.Combine(Path.GetDirectoryName(app)!, BundleOld);
        if (Directory.Exists(old)) Directory.Delete(old, true);
        Directory.Move(app, old); // a running app can be renamed: its open files stay valid
        try { Directory.Move(staging, app); }
        catch
        {
            Directory.Move(old, app);
            throw;
        }
        try { Directory.Delete(old, true); } catch { } // the next start removes what is left
    }

    private static void CleanupBundleLeftovers(string app)
    {
        var parent = Path.GetDirectoryName(app)!;
        foreach (var name in new[] { BundleStaging, BundleOld })
            try { var path = Path.Combine(parent, name); if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    private async Task UpdateAgentAsync(CancellationToken ct)
    {
        _state = "updating agent";
        SetProgress(null);
        var zip = await VerifiedDownloadAsync(_latest!.AgentZip!, $"PhoneBoxAgent-{_latest.Version}.zip", ct);
        InstallAgentFromZip(zip, _latest.Version);
        log.LogInformation("agent updated to {Version}, restarting", _latest.Version);
        _state = "restarting";
        SetProgress(100);
        AppRestart.Requested = true;
        life.StopApplication();
    }

    /// <summary>Extracts an agent zip into the install folder (running files renamed to *.old), without restarting.</summary>
    internal void InstallAgentFromZip(string zip, string label)
    {
        var staging = Path.Combine(DownloadsDir, "agent-" + label);
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        ZipFile.ExtractToDirectory(zip, staging);
        if (!File.Exists(Path.Combine(staging, ExeName))) throw new InvalidOperationException($"the agent package has no {ExeName}");

        foreach (var src in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(staging, src);
            var dst = Path.Combine(InstallDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            if (File.Exists(dst))
            {
                var old = dst + ".old";
                if (File.Exists(old)) File.Delete(old);
                File.Move(dst, old); // works even while the file is in use
            }
            File.Move(src, dst);
        }
        if (!OperatingSystem.IsWindows()) // zip files do not keep the executable bit
            File.SetUnixFileMode(Path.Combine(InstallDir, ExeName), (UnixFileMode)0b111_101_101);
    }

    /// <summary>Release asset download links → the same assets on api.github.com (filled by <see cref="CheckAsync"/>).</summary>
    private readonly Dictionary<string, string> _apiUrls = [];

    private async Task<string> DownloadAsync(string url, string name, CancellationToken ct)
    {
        Directory.CreateDirectory(DownloadsDir);
        var path = Path.Combine(DownloadsDir, name);
        var meta = path + ".url";
        // Reuse only when the same URL was fetched before — a stable name like PhoneBox-Server-Manager.apk
        // used to keep serving an older APK after Check showed a newer Manager version.
        if (File.Exists(path) && File.Exists(meta)
            && string.Equals((await File.ReadAllTextAsync(meta, ct)).Trim(), url, StringComparison.Ordinal))
            return path;
        if (File.Exists(path)) File.Delete(path);
        if (File.Exists(meta)) File.Delete(meta);
        var tmp = path + ".part";
        try { await DownloadToAsync(url, null, tmp, ct); }
        catch (Exception ex) when (Transient(ex, ct) && _apiUrls.TryGetValue(url, out var api))
        {
            // github.com's download links sometimes answer 504 while the API serves the same file fine
            log.LogInformation("download of {Name} failed ({Msg}); trying the GitHub API", name, ex.Message);
            try { await DownloadToAsync(api, "application/octet-stream", tmp, ct); }
            catch (Exception ex2) when (Transient(ex2, ct))
            {
                var token = ConfiguredToken() ?? await GhTokenAsync(ct);
                if (token is null) throw;
                await DownloadToAsync(api, "application/octet-stream", tmp, ct, token);
            }
        }
        File.Move(tmp, path, true);
        await File.WriteAllTextAsync(meta, url, ct);
        return path;
    }

    /// <summary>
    /// GET on api.github.com. Uses the settings PAT when set; otherwise anonymous, then the GitHub CLI's token on
    /// transient failures. The token is sent to api.github.com only (.NET drops Authorization on download redirects).
    /// </summary>
    private async Task<string> ApiStringAsync(string url, CancellationToken ct)
    {
        var configured = ConfiguredToken();
        if (configured is not null && IsGitHubApi(url))
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new("Bearer", configured);
            using var res = await _http.SendAsync(req, ct);
            res.EnsureSuccessStatusCode();
            return await res.Content.ReadAsStringAsync(ct);
        }
        try { return await _http.GetStringAsync(url, ct); }
        catch (Exception ex) when (Transient(ex, ct))
        {
            var token = await GhTokenAsync(ct);
            if (token is null) throw;
            log.LogInformation("GitHub API without a token failed ({Msg}); retrying with the gh CLI's token", RedactToken(ex.Message));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (IsGitHubApi(url)) req.Headers.Authorization = new("Bearer", token);
            using var res = await _http.SendAsync(req, ct);
            res.EnsureSuccessStatusCode();
            return await res.Content.ReadAsStringAsync(ct);
        }
    }

    /// <summary>A failed request worth another route: an HTTP error or HttpClient's own timeout (not our cancellation).</summary>
    public static bool Transient(Exception ex, CancellationToken ct) =>
        ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested);

    /// <summary>The only host the GitHub CLI's token is ever sent to.</summary>
    public static bool IsGitHubApi(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>The GitHub CLI's token (gh auth token), or null when gh is missing or not signed in.</summary>
    private static async Task<string?> GhTokenAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            var t = (await GitHubMonitor.Gh(["auth", "token"], cts.Token)).Trim();
            return t.Length > 0 && !t.Contains(' ') ? t : null;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    private async Task DownloadToAsync(string url, string? accept, string file, CancellationToken ct, string? token = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (accept is not null) { req.Headers.Accept.Clear(); req.Headers.Accept.ParseAdd(accept); }
        if (token is not null && IsGitHubApi(url)) req.Headers.Authorization = new("Bearer", token);
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        res.EnsureSuccessStatusCode();
        await using var src = await res.Content.ReadAsStreamAsync(ct);
        await using var dst = File.Create(file);
        // GitHub often sends Content-Length: report % so Settings can show the same bar as zip upload
        if (_state is "updating agent" or "updating phone app" or "installing the phone app" or "downloading phone app")
            SetProgress(0);
        await CopyWithProgressAsync(src, dst, res.Content.Headers.ContentLength, ct);
        if (_state is "updating agent" or "updating phone app" or "installing the phone app" or "downloading phone app")
            SetProgress(100);
    }

    /// <summary>Copies <paramref name="src"/> to <paramref name="dst"/> and updates <see cref="_progress"/> when the total size is known.</summary>
    internal async Task CopyWithProgressAsync(Stream src, Stream dst, long? total, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long read = 0;
        int n;
        while ((n = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, n), ct);
            read += n;
            if (total is > MaxUploadBytes) throw new InvalidOperationException($"the package is larger than {MaxUploadBytes / (1024 * 1024)} MB");
            if (read > MaxUploadBytes) throw new InvalidOperationException($"the package is larger than {MaxUploadBytes / (1024 * 1024)} MB");
            var pct = ProgressPercent(read, total);
            if (pct is not null) SetProgress(pct);
        }
    }

    /// <summary>Removes *.old files left behind by the previous update, plus old downloads.</summary>
    private static void CleanupOldFiles()
    {
        try
        {
            if (Directory.Exists(DefaultInstallDir))
                foreach (var f in Directory.EnumerateFiles(DefaultInstallDir, "*.old", SearchOption.AllDirectories))
                    try { File.Delete(f); } catch { }
            if (Directory.Exists(Downloads))
                foreach (var f in Directory.EnumerateFileSystemEntries(Downloads).Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-7)))
                    try { if (Directory.Exists(f)) Directory.Delete(f, true); else File.Delete(f); } catch { }
        }
        catch { }
    }

    /// <summary>True when this agent runs as a self-contained single file (the release builds).</summary>
#pragma warning disable IL3000 // empty in a single-file app: that is exactly what this checks
    internal static bool SingleFile => string.IsNullOrEmpty(typeof(UpdateService).Assembly.Location);
#pragma warning restore IL3000

    /// <summary>
    /// Files of the framework-dependent agent (releases up to 0.9.6). The updater only adds and replaces files, so an
    /// install updated to a single-file release keeps them; the single-file agent never loads them.
    /// </summary>
    internal static readonly string[] FrameworkDependentFiles =
    [
        "PhoneBoxAgent.dll", "PhoneBoxAgent.deps.json", "PhoneBoxAgent.runtimeconfig.json",
        "NAudio.dll", "NAudio.Core.dll", "NAudio.Midi.dll", "NAudio.Wasapi.dll", "NAudio.WinMM.dll",
        "WinRT.Runtime.dll", "Microsoft.Windows.SDK.NET.dll", "System.Numerics.Tensors.dll",
    ];

    /// <summary>
    /// Deletes <see cref="FrameworkDependentFiles"/> from a single-file install. Does nothing for a framework-dependent
    /// agent (a source install by install.ps1 / install.sh needs them), so either kind can replace the other.
    /// </summary>
    internal static void RemoveFrameworkDependentLeftovers(string dir, bool singleFile)
    {
        if (!singleFile || !Directory.Exists(dir)) return;
        foreach (var name in FrameworkDependentFiles)
            try { File.Delete(Path.Combine(dir, name)); } catch { } // missing files are fine; File.Delete ignores them
    }

    /// <summary>
    /// True when <paramref name="candidate"/> is a newer PhoneBox release than <paramref name="current"/>.
    /// Accepts plain tags (<c>0.9.29</c>) and fork builds (<c>0.9.29-gtech.15</c>). A higher core version always
    /// wins; on the same core, a higher <c>label.N</c> build wins, and a numbered fork build is newer than a plain core.
    /// </summary>
    internal static bool Newer(string candidate, string current)
    {
        if (!TryParsePhoneBoxVersion(candidate, out var cand) || !TryParsePhoneBoxVersion(current, out var cur))
            return false;
        var cmp = cand.Core.CompareTo(cur.Core);
        if (cmp != 0) return cmp > 0;
        if (cand.Build is int cb && cur.Build is int ub) return cb > ub;
        // same core: fork build (gtech.N) beats a plain 0.9.29; plain is never "newer" than a fork build
        return cand.Build is not null && cur.Build is null;
    }

    /// <summary>
    /// Parses <c>0.9.29</c>, <c>v0.9.29-gtech.15</c>, or an informational version with <c>+metadata</c>.
    /// <see cref="Build"/> is the trailing integer of a <c>-label.N</c> suffix (e.g. 15 for gtech.15).
    /// </summary>
    internal static bool TryParsePhoneBoxVersion(string? raw, out (Version Core, int? Build) parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];
        var dash = s.IndexOf('-');
        var corePart = dash < 0 ? s : s[..dash];
        if (!Version.TryParse(corePart, out var core)) return false;
        int? build = null;
        if (dash >= 0)
        {
            var suffix = s[(dash + 1)..];
            var dot = suffix.LastIndexOf('.');
            if (dot >= 0 && int.TryParse(suffix[(dot + 1)..], System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= 0)
                build = n;
            else
                build = 0; // unknown -suffix: still not equal to a plain core
        }
        parsed = (core, build);
        return true;
    }

    /// <summary>
    /// Runs adb for the updater, bounded and reaped like every other tool (<see cref="ToolProcess"/>): an install that
    /// never returns (a stuck phone or cable) would otherwise hold the update gate until the agent restarts, and a
    /// cancelled update would leave adb running. A slow phone can take a while to install, hence the generous default.
    /// Each argument is passed on its own (ArgumentList), so a path with spaces or quotes needs no quoting.
    /// </summary>
    private static async Task<string> Run(string file, string[] args, CancellationToken ct, TimeSpan? timeout = null)
    {
        var start = new ProcessStartInfo(file);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        var result = await ToolProcess.RunAsync(start, timeout ?? TimeSpan.FromMinutes(3), ct);
        return result.Output + result.Error;
    }

    internal sealed record Release(string Version, string? Url, string? Apk, string? AgentZip, string? Sums,
        string? AgentDmg = null, string? ManagerApk = null, string? AgentExe = null, string? PanelExe = null,
        string? WidgetsApk = null, string? LhmZip = null);

    /// <summary>Lean desk-panel APK only — not Server Manager / widgets / Agent / Panel packages.</summary>
    internal static bool IsDeskPanelApkName(string name) =>
        name.Equals("PhoneBox.apk", StringComparison.OrdinalIgnoreCase)
        || name.Equals("TRY1-KNOWN-INSTALLS-gtech19.apk", StringComparison.OrdinalIgnoreCase)
        || name.Equals("PhoneBox-gtech.19-known-good.apk", StringComparison.OrdinalIgnoreCase)
        || name.Equals("PhoneBox-INSTALL-gtech19-c6af5b66.apk", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("PhoneBox-", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("Agent", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("Panel", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("Server-Manager", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("ServerManager", StringComparison.OrdinalIgnoreCase)
            && !name.Contains("widgets", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("PhoneBoxWidgets.apk", StringComparison.OrdinalIgnoreCase));

    internal static bool IsWidgetsApkName(string name) =>
        name.Equals("PhoneBoxWidgets.apk", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("PhoneBox-", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)
            && name.Contains("widgets", StringComparison.OrdinalIgnoreCase));

    internal static bool IsLhmZipName(string name) =>
        name.Equals("LibreHardwareMonitor.zip", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("LibreHardwareMonitor-", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

    internal static bool IsManagerApkName(string name) =>
        name.Equals("PhoneBox-Server-Manager.apk", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("PhoneBox-", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)
            && name.Contains("Server-Manager", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Desk-panel APK, Server Manager APK, portable agent EXE, this machine's agent zip/dmg, and SHA256SUMS of a release.
    /// </summary>
    internal static bool IsPanelExeName(string name) =>
        name.Equals("PhoneBoxPanel.exe", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("PhoneBoxPanel-", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

    internal static Release SelectAssets(JsonElement release, string rid)
    {
        string? apk = null, plainApk = null, zip = null, sums = null, dmg = null, managerApk = null, exe = null, plainExe = null;
        string? panelExe = null, plainPanel = null, widgetsApk = null, plainWidgets = null, lhmZip = null, plainLhm = null;
        foreach (var a in release.GetProperty("assets").EnumerateArray())
        {
            var name = a.GetProperty("name").GetString() ?? "";
            var url = a.GetProperty("browser_download_url").GetString();
            if (IsManagerApkName(name)) managerApk = url;
            else if (IsWidgetsApkName(name))
            {
                if (name.Equals("PhoneBoxWidgets.apk", StringComparison.OrdinalIgnoreCase)) plainWidgets = url;
                else widgetsApk = url;
            }
            else if (name.Equals("PhoneBox.apk", StringComparison.OrdinalIgnoreCase))
                plainApk = url;
            else if (name.Equals("TRY1-KNOWN-INSTALLS-gtech19.apk", StringComparison.OrdinalIgnoreCase)
                     || name.Equals("PhoneBox-gtech.19-known-good.apk", StringComparison.OrdinalIgnoreCase)
                     || name.Equals("PhoneBox-INSTALL-gtech19-c6af5b66.apk", StringComparison.OrdinalIgnoreCase))
                plainApk ??= url; // same known-good bytes; PhoneBox.apk name wins when present
            else if (IsDeskPanelApkName(name)) apk = url;
            if (name.Equals("PhoneBoxAgent.exe", StringComparison.OrdinalIgnoreCase)) plainExe = url;
            else if (name.StartsWith("PhoneBoxAgent-", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith($"-{rid}.exe", StringComparison.OrdinalIgnoreCase))
                exe = url;
            if (name.Equals("PhoneBoxPanel.exe", StringComparison.OrdinalIgnoreCase)) plainPanel = url;
            else if (name.StartsWith("PhoneBoxPanel-", StringComparison.OrdinalIgnoreCase)
                && name.EndsWith($"-{rid}.exe", StringComparison.OrdinalIgnoreCase))
                panelExe = url;
            if (IsLhmZipName(name))
            {
                if (name.Equals("LibreHardwareMonitor.zip", StringComparison.OrdinalIgnoreCase)) plainLhm = url;
                else lhmZip = url;
            }
            if (name.StartsWith("PhoneBoxAgent-", StringComparison.OrdinalIgnoreCase) && name.EndsWith($"-{rid}.zip", StringComparison.OrdinalIgnoreCase)) zip = url;
            if (name.StartsWith("PhoneBox-", StringComparison.OrdinalIgnoreCase) && name.EndsWith($"-{rid}.dmg", StringComparison.OrdinalIgnoreCase)) dmg = url;
            if (name.StartsWith("SHA256SUMS-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) sums = url;
        }
        var tag = release.GetProperty("tag_name").GetString() ?? "";
        var version = TryParseManagerAppVersion(tag, out var managerVer)
            ? managerVer
            : TryParsePanelAppVersion(tag, out var panelVer)
                ? panelVer
                : tag.TrimStart('v', 'V');
        return new Release(version, release.GetProperty("html_url").GetString(), apk ?? plainApk, zip, sums, dmg,
            managerApk, exe ?? plainExe, panelExe ?? plainPanel, widgetsApk ?? plainWidgets, lhmZip ?? plainLhm);
    }

    /// <summary>
    /// Prefer a versioned widgets APK release; fall back to the stable <c>downloads</c> channel asset.
    /// </summary>
    public static JsonElement? PickWidgetsApkRelease(JsonElement releases, string? branch = null)
    {
        JsonElement? best = null;
        string? bestVer = null;
        JsonElement? bestAny = null;
        string? bestAnyVer = null;
        JsonElement? downloads = null;
        foreach (var item in releases.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            var selected = SelectAssets(item, "win-x64");
            if (selected.WidgetsApk is null) continue;
            var tag = item.TryGetProperty("tag_name", out var tn) ? tn.GetString() ?? "" : "";
            if (tag.Equals("downloads", StringComparison.OrdinalIgnoreCase))
            {
                downloads ??= item.Clone();
                continue;
            }
            var target = item.TryGetProperty("target_commitish", out var tc) ? tc.GetString() : null;
            var branchMatch = branch is null
                || string.Equals(target, branch, StringComparison.OrdinalIgnoreCase);
            if (!TryParsePhoneBoxVersion(selected.Version, out _)) continue;
            if (branchMatch && (bestVer is null || Newer(selected.Version, bestVer)))
            {
                best = item.Clone();
                bestVer = selected.Version;
            }
            if (bestAnyVer is null || Newer(selected.Version, bestAnyVer))
            {
                bestAny = item.Clone();
                bestAnyVer = selected.Version;
            }
        }
        return best ?? bestAny ?? downloads;
    }

    /// <summary>Prefer a versioned LibreHardwareMonitor zip; fall back to <c>downloads</c>.</summary>
    public static JsonElement? PickLhmZipRelease(JsonElement releases, string? branch = null)
    {
        JsonElement? best = null;
        string? bestVer = null;
        JsonElement? downloads = null;
        JsonElement? any = null;
        foreach (var item in releases.EnumerateArray())
        {
            if (item.TryGetProperty("draft", out var draft) && draft.GetBoolean()) continue;
            var selected = SelectAssets(item, "win-x64");
            if (selected.LhmZip is null) continue;
            var tag = item.TryGetProperty("tag_name", out var tn) ? tn.GetString() ?? "" : "";
            if (tag.Equals("downloads", StringComparison.OrdinalIgnoreCase))
            {
                downloads ??= item.Clone();
                continue;
            }
            any ??= item.Clone();
            var target = item.TryGetProperty("target_commitish", out var tc) ? tc.GetString() : null;
            var branchMatch = branch is null
                || string.Equals(target, branch, StringComparison.OrdinalIgnoreCase);
            if (!branchMatch) continue;
            if (bestVer is null || string.CompareOrdinal(selected.Version, bestVer) > 0)
            {
                best = item.Clone();
                bestVer = selected.Version;
            }
        }
        return best ?? downloads ?? any;
    }

    /// <summary>
    /// When the agent EXE pick is <c>downloads</c>, read <c>PhoneBoxAgent.version</c> (e.g. <c>5.0.0</c>).
    /// </summary>
    private async Task<Release> ResolveAgentExeReleaseVersionAsync(Release selected, JsonElement release, CancellationToken ct)
    {
        if (selected.AgentExe is null) return selected;
        if (TryParsePhoneBoxVersion(selected.Version, out var parsed)
            && parsed.Core.Major >= 5
            && !selected.Version.Contains("gtech", StringComparison.OrdinalIgnoreCase))
            return selected;

        string? versionUrl = null;
        if (release.TryGetProperty("assets", out var assets))
        {
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                if (!name.Equals("PhoneBoxAgent.version", StringComparison.OrdinalIgnoreCase)) continue;
                versionUrl = a.GetProperty("browser_download_url").GetString();
                break;
            }
        }
        if (versionUrl is null) return selected;
        try
        {
            var body = (await _http.GetStringAsync(versionUrl, ct)).Trim();
            foreach (var part in body.Split('\n', '\r'))
            {
                var line = part.Trim();
                if (line.Length == 0) continue;
                return selected with { Version = line.TrimStart('v', 'V') };
            }
        }
        catch { /* keep tag */ }
        return selected;
    }

    /// <summary>
    /// When the Panel EXE pick is <c>downloads</c> (or an agent tag that still ships Panel),
    /// read <c>PhoneBoxPanel.version</c> so Settings shows <c>2.1.0</c> instead of the release tag
    /// (e.g. <c>v5.0.0</c>). Dedicated <c>panel-v*</c> tags already normalize via <see cref="SelectAssets"/>.
    /// </summary>
    private async Task<Release> ResolvePanelExeReleaseVersionAsync(Release selected, JsonElement release, CancellationToken ct)
    {
        if (selected.PanelExe is null) return selected;
        // panel-v* tags already normalize to 2.x.y via SelectAssets.
        if (TryParsePanelAppVersion("panel-v" + selected.Version, out _)) return selected;

        string? versionUrl = null;
        if (release.TryGetProperty("assets", out var assets))
        {
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                if (!name.Equals("PhoneBoxPanel.version", StringComparison.OrdinalIgnoreCase)) continue;
                versionUrl = a.GetProperty("browser_download_url").GetString();
                break;
            }
        }
        if (versionUrl is not null)
        {
            try
            {
                var body = (await _http.GetStringAsync(versionUrl, ct)).Trim();
                foreach (var part in body.Split('\n', '\r'))
                {
                    var line = part.Trim();
                    if (line.Length == 0) continue;
                    return selected with { Version = line.TrimStart('v', 'V') };
                }
            }
            catch { /* keep tag / fall through */ }
        }

        // Do not treat agent tags (v5.0.x) as Panel versions — only accept 2.x Panel line without gtech.
        if (TryParsePhoneBoxVersion(selected.Version, out var parsed)
            && parsed.Core.Major == 2
            && !selected.Version.Contains("gtech", StringComparison.OrdinalIgnoreCase))
            return selected;

        return selected;
    }

    private async Task<Release> ResolveWidgetsReleaseVersionAsync(Release selected, JsonElement release, CancellationToken ct)
    {
        if (selected.WidgetsApk is null) return selected;
        if (TryParsePhoneBoxVersion(selected.Version, out _)) return selected;
        string? versionUrl = null;
        if (release.TryGetProperty("assets", out var assets))
        {
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                if (!name.Equals("PhoneBoxWidgets.version", StringComparison.OrdinalIgnoreCase)) continue;
                versionUrl = a.GetProperty("browser_download_url").GetString();
                break;
            }
        }
        if (versionUrl is null) return selected;
        try
        {
            var body = (await _http.GetStringAsync(versionUrl, ct)).Trim();
            foreach (var part in body.Split('\n', '\r'))
            {
                var t = part.Trim();
                if (t.Length == 0) continue;
                return selected with { Version = t.TrimStart('v', 'V') };
            }
        }
        catch { /* keep tag */ }
        return selected;
    }

    private async Task<Release> ResolveLhmReleaseVersionAsync(Release selected, JsonElement release, CancellationToken ct)
    {
        if (selected.LhmZip is null) return selected;
        if (!selected.Version.Equals("downloads", StringComparison.OrdinalIgnoreCase)
            && selected.Version.Length > 0
            && !selected.Version.Contains("gtech", StringComparison.OrdinalIgnoreCase))
            return selected;
        string? versionUrl = null;
        if (release.TryGetProperty("assets", out var assets))
        {
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                if (!name.Equals("LibreHardwareMonitor.version", StringComparison.OrdinalIgnoreCase)) continue;
                versionUrl = a.GetProperty("browser_download_url").GetString();
                break;
            }
        }
        if (versionUrl is null) return selected;
        try
        {
            var body = (await _http.GetStringAsync(versionUrl, ct)).Trim();
            foreach (var part in body.Split('\n', '\r'))
            {
                var t = part.Trim();
                if (t.Length == 0) continue;
                return selected with { Version = t.TrimStart('v', 'V') };
            }
        }
        catch { /* keep tag */ }
        return selected;
    }

    /// <summary>
    /// The phones to update: all connected ones, or, when the app the phones report is already current, only those whose
    /// update failed before (AppVersion comes from whichever phone spoke last, so it cannot speak for the others).
    /// </summary>
    /// <summary>
    /// "adb install", and once more with --no-streaming when the streamed install failed on its way to the phone. A
    /// phone whose kernel cannot splice() the streamed APK (a new Android on an old kernel) answers "failed to write;
    /// splice failed: EINVAL" every time, but installs a pushed APK (#353). A refusal by the package manager
    /// (INSTALL_FAILED_..., INSTALL_PARSE_FAILED_...) is not a transfer problem and is not tried again.
    /// </summary>
    private async Task<string> InstallAsync(string adbExe, string serial, string apk, bool replace, CancellationToken ct)
    {
        string[] args = replace ? ["-s", serial, "install", "-r"] : ["-s", serial, "install"];
        using var installing = adb.Installing(); // the USB loop doesn't restart the adb server meanwhile (it would end this)
        var output = await Run(adbExe, [.. args, apk], ct);
        if (!RetryWithoutStreaming(output)) return output;
        log.LogInformation("{Serial}: the streamed install failed ({Why}); trying again without streaming", serial,
            output.Trim().Split('\n').LastOrDefault());
        return await Run(adbExe, [.. args, "--no-streaming", apk], ct);
    }

    /// <summary>"dumpsys package" for the app; empty when the phone does not answer (the install then goes ahead).</summary>
    private static async Task<string> InstalledDumpAsync(string adbExe, string serial, CancellationToken ct)
    {
        try
        {
            foreach (var pkg in UsbLink.Packages)
            {
                var dump = await Run(adbExe, ["-s", serial, "shell", "dumpsys", "package", pkg], ct, TimeSpan.FromSeconds(20));
                if (!string.IsNullOrWhiteSpace(dump) && !dump.Contains("Unable to find package", StringComparison.Ordinal))
                    return dump;
            }
            return "";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { return ""; }
    }

    internal static bool RetryWithoutStreaming(string output) =>
        !output.Contains("Success", StringComparison.Ordinal)
        && !output.Contains("INSTALL_FAILED_", StringComparison.Ordinal)
        && !output.Contains("INSTALL_PARSE_FAILED_", StringComparison.Ordinal);

    /// <summary>The app's version in "dumpsys package" output is the latest release or newer.</summary>
    internal static bool AppCurrentOn(string dumpsys, string latest) =>
        // the whole versionName field; fork builds (0.9.29-gtech.15) compare via Newer, not System.Version alone
        System.Text.RegularExpressions.Regex.Match(dumpsys, @"versionName=(\S+)") is { Success: true } m
        && TryParsePhoneBoxVersion(latest, out _) && TryParsePhoneBoxVersion(m.Groups[1].Value, out _)
        && !Newer(latest, m.Groups[1].Value);

    internal static string[] PhoneTargets(string[] connected, bool appCurrent, string[] retry) =>
        appCurrent ? connected.Where(retry.Contains).ToArray() : connected;

    /// <summary>The phones still waiting for the update: earlier failures not tried now, plus the ones that failed now.</summary>
    internal static string[] NextPhoneRetry(string[] retry, string[] attempted, string[] failed) =>
        retry.Except(attempted).Union(failed).ToArray();

    /// <summary>The asset's file name: the last segment of its download link.</summary>
    internal static string AssetName(string url) => Uri.UnescapeDataString(new Uri(url).Segments[^1]);

    /// <summary>
    /// The SHA-256 that a "sha256sum" listing gives for a file ("&lt;hex&gt;  name" or "&lt;hex&gt; *name"), lower case,
    /// or null when the file is not listed or the text is not such a listing (an error page saved instead).
    /// </summary>
    internal static string? ExpectedSha256(string sums, string fileName)
    {
        foreach (var raw in sums.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length < 66 || line[64] != ' ') continue;
            var hex = line[..64];
            if (!hex.All(char.IsAsciiHexDigit)) continue;
            var name = line[65..].TrimStart('*', ' ');
            if (name == fileName) return hex.ToLowerInvariant();
        }
        return null;
    }

    /// <summary>True when the file's SHA-256 is the expected one (hex, any case).</summary>
    internal static bool HashMatches(string file, string expectedHex)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream)) == expectedHex.ToLowerInvariant();
    }

    /// <summary>
    /// Downloads a release asset and checks it against the release's SHA256SUMS. A copy that does not match (a damaged
    /// download, or an old partial file kept in the updates folder) is deleted and fetched once more, then refused. A
    /// release without a checksum file (none so far) is installed as before, with a warning.
    /// </summary>
    /// <param name="requireSums">Refuse an asset of a release without a checksum file instead of installing it unchecked (an app update replaces a signed app, so it never goes unchecked).</param>
    /// <param name="release">Release that owns the asset (and its SHA256SUMS). Defaults to the agent update release.</param>
    private async Task<string> VerifiedDownloadAsync(string url, string localName, CancellationToken ct, bool requireSums = false, Release? release = null)
    {
        release ??= _latest!;
        if (release.Sums is null && requireSums)
            throw new InvalidOperationException($"release {release.Version} has no SHA256SUMS file, so {localName} cannot be checked and the update was not installed");
        if (release.Sums is null)
        {
            log.LogWarning("release {Version} has no SHA256SUMS file; {Name} is installed without a checksum check", release.Version, localName);
            return await DownloadAsync(url, localName, ct);
        }
        var asset = AssetName(url);
        var sumsName = AssetName(release.Sums);
        string? expected = null;
        for (var attempt = 0; attempt < 2 && expected is null; attempt++)
        {
            var sumsPath = await DownloadAsync(release.Sums, sumsName, ct);
            // Sums may list PhoneBox.apk or PhoneBox-<v>.apk; try the asset name, then the local name.
            var text = await File.ReadAllTextAsync(sumsPath, ct);
            expected = ExpectedSha256(text, asset) ?? ExpectedSha256(text, localName);
            if (expected is null) File.Delete(sumsPath); // not a listing, or an older copy: fetch it again
        }
        if (expected is null) throw new InvalidOperationException($"{asset} is not listed in {sumsName}; the update was not installed");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var path = await DownloadAsync(url, localName, ct);
            if (HashMatches(path, expected)) return path;
            File.Delete(path); // never reuse a copy that does not match
            log.LogWarning("{Name} does not match the release checksum; downloading it again", asset);
        }
        throw new InvalidOperationException($"{asset} does not match the release checksum; the update was not installed");
    }
}

/// <summary>Set before stopping the host to make Program start a fresh instance afterwards.</summary>
public static class AppRestart
{
    public static volatile bool Requested;

    /// <summary>
    /// Where to start the new instance, when it has to be read before the running one moves (an app update renames its
    /// bundle); null means <see cref="Environment.ProcessPath"/> as usual.
    /// </summary>
    public static volatile string? Executable;

    /// <summary>Exit code for a restart under a service manager: not 0, so launchd and systemd start the agent again.</summary>
    public const int ServiceRestartCode = 75;

    /// <summary>
    /// True when launchd (the setup.sh login item, label net.oxog.phonebox.agent), systemd, or the Windows
    /// <c>phone-box-agent</c> service started the agent. A copy started by the agent itself doesn't survive there:
    /// launchd ends the job's whole process group when the agent exits, and a clean exit counts as "stopped"
    /// (KeepAlive SuccessfulExit=false, Restart=on-failure), so the agent stayed down after Restart or a self-update
    /// (#182). It exits with <see cref="ServiceRestartCode"/> instead (Windows schedules <c>sc start</c>).
    /// </summary>
    /// <remarks>
    /// INVOCATION_ID alone isn't proof: every process of a unit inherits it, a shell or terminal started from one too.
    /// The agent counts as the service only when systemd started it itself: SYSTEMD_EXEC_PID (systemd 248+) is its own
    /// pid, or on an older systemd its parent process is systemd.
    /// </remarks>
    internal static bool ServiceManaged(Func<string, string?> env, int pid, Func<string?> parentName) =>
        AgentWindowsService.IsServiceMode
        || env("XPC_SERVICE_NAME") == "net.oxog.phonebox.agent"
        || (!string.IsNullOrEmpty(env("INVOCATION_ID")) && (env("SYSTEMD_EXEC_PID") is { Length: > 0 } exec
            ? exec == pid.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : parentName() == "systemd"));

    /// <summary>Linux: the parent process's name from /proc; null elsewhere or when it can't be read.</summary>
    internal static string? ParentName()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            // /proc/self/stat: "pid (comm) state ppid ..."; comm may hold spaces and parentheses, so read after the last ')'
            var stat = File.ReadAllText("/proc/self/stat");
            var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return File.ReadAllText($"/proc/{int.Parse(fields[1], System.Globalization.CultureInfo.InvariantCulture)}/comm").Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException) { return null; }
    }

    internal static ProcessStartInfo StartInfo(string executable, string[] args)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            // only a framework-dependent agent runs under dotnet; Assembly.Location is empty in a single-file app
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, typeof(AppRestart).Assembly.GetName().Name + ".dll"));
        foreach (var arg in args.Where(a => a != "--restart")) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("--restart");
        return start;
    }
}
