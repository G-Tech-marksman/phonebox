using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// Lists and downloads widget plugin zips from the GitHub repo's <c>widget/</c> folder
/// (default <c>G-Tech-marksman/phonebox</c>). Only that fixed path is allowed — not an open marketplace.
/// </summary>
public sealed partial class PluginGitHubCatalog(IHttpClientFactory httpFactory, ILogger<PluginGitHubCatalog> log)
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public string Repo(UpdateConfig updates) =>
        string.IsNullOrWhiteSpace(updates.Repo) ? "G-Tech-marksman/phonebox" : updates.Repo.Trim();

    public async Task<(IReadOnlyList<PluginCatalogItem> Items, string? Error)> ListAsync(UpdateConfig updates, CancellationToken ct)
    {
        var repo = Repo(updates);
        if (!RepoRegex().IsMatch(repo)) return ([], "invalid GitHub repo (use owner/name)");
        var branch = string.IsNullOrWhiteSpace(updates.Branch) ? "main" : updates.Branch.Trim();
        var url = $"https://raw.githubusercontent.com/{repo}/{Uri.EscapeDataString(branch)}/widget/index.json";
        try
        {
            var client = CreateClient(updates.Token);
            using var res = await client.GetAsync(url, ct);
            if (!res.IsSuccessStatusCode)
            {
                // Fall back to default branch tip via the Contents API when branch tip raw 404s.
                var apiUrl = $"https://api.github.com/repos/{repo}/contents/widget/index.json";
                using var api = await client.GetAsync(apiUrl, ct);
                if (!api.IsSuccessStatusCode)
                    return ([], $"catalog not found at {repo}/widget/index.json ({(int)res.StatusCode})");
                await using var apiStream = await api.Content.ReadAsStreamAsync(ct);
                using var apiDoc = await JsonDocument.ParseAsync(apiStream, cancellationToken: ct);
                if (!apiDoc.RootElement.TryGetProperty("download_url", out var dl) || dl.GetString() is not { Length: > 0 } downloadUrl)
                    return ([], "catalog listing missing download_url");
                using var raw = await client.GetAsync(downloadUrl, ct);
                if (!raw.IsSuccessStatusCode) return ([], $"could not download catalog ({(int)raw.StatusCode})");
                return (ParseIndex(await raw.Content.ReadAsStringAsync(ct)), null);
            }
            return (ParseIndex(await res.Content.ReadAsStringAsync(ct)), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            log.LogWarning(ex, "plugin catalog fetch failed for {Repo}", repo);
            return ([], ex.Message);
        }
    }

    public async Task<(Stream? Zip, string? Error)> DownloadZipAsync(UpdateConfig updates, string id, CancellationToken ct)
    {
        if (!PluginManifestValidator.IsValidId(id)) return (null, "invalid plugin id");
        var (items, listErr) = await ListAsync(updates, ct);
        if (listErr is not null) return (null, listErr);
        var item = items.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (item is null) return (null, $"plugin '{id}' is not in the GitHub widget catalog");
        if (string.IsNullOrWhiteSpace(item.Zip)) return (null, "catalog entry has no zip path");

        var repo = Repo(updates);
        var branch = string.IsNullOrWhiteSpace(updates.Branch) ? "main" : updates.Branch.Trim();
        var zipRel = item.Zip.Trim().Replace('\\', '/').TrimStart('/');
        if (zipRel.Contains("..", StringComparison.Ordinal) || zipRel.Contains(':', StringComparison.Ordinal)
            || !zipRel.StartsWith("widget/", StringComparison.OrdinalIgnoreCase))
            return (null, "catalog zip path must stay under widget/");
        if (!zipRel.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return (null, "catalog zip must be a .zip file");

        var url = $"https://raw.githubusercontent.com/{repo}/{Uri.EscapeDataString(branch)}/{zipRel}";
        try
        {
            var client = CreateClient(updates.Token);
            using var res = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode)
            {
                // Contents API fallback (works when default branch != "main").
                var apiUrl = $"https://api.github.com/repos/{repo}/contents/{zipRel}";
                using var api = await client.GetAsync(apiUrl, ct);
                if (!api.IsSuccessStatusCode) return (null, $"could not download {zipRel} ({(int)res.StatusCode})");
                await using var apiStream = await api.Content.ReadAsStreamAsync(ct);
                using var apiDoc = await JsonDocument.ParseAsync(apiStream, cancellationToken: ct);
                if (!apiDoc.RootElement.TryGetProperty("download_url", out var dl) || dl.GetString() is not { Length: > 0 } downloadUrl)
                    return (null, "zip listing missing download_url");
                using var raw = await client.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!raw.IsSuccessStatusCode) return (null, $"could not download {zipRel} ({(int)raw.StatusCode})");
                return (await BufferZipAsync(raw, ct), null);
            }
            return (await BufferZipAsync(res, ct), null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException)
        {
            log.LogWarning(ex, "plugin zip download failed for {Id}", id);
            return (null, ex.Message);
        }
    }

    private static async Task<Stream> BufferZipAsync(HttpResponseMessage res, CancellationToken ct)
    {
        var len = res.Content.Headers.ContentLength;
        if (len > PluginService.MaxZipBytes) throw new InvalidDataException("plugin archive exceeds the 8 MB limit");
        var ms = new MemoryStream(len is > 0 and < int.MaxValue ? (int)len : 64 * 1024);
        await using var src = await res.Content.ReadAsStreamAsync(ct);
        var buf = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = await src.ReadAsync(buf, ct)) > 0)
        {
            if ((total += read) > PluginService.MaxZipBytes) throw new InvalidDataException("plugin archive exceeds the 8 MB limit");
            await ms.WriteAsync(buf.AsMemory(0, read), ct);
        }
        ms.Position = 0;
        return ms;
    }

    private static IReadOnlyList<PluginCatalogItem> ParseIndex(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var arr = root.ValueKind == JsonValueKind.Array ? root
            : root.TryGetProperty("widgets", out var w) ? w
            : root.TryGetProperty("plugins", out var p) ? p
            : default;
        if (arr.ValueKind != JsonValueKind.Array) return [];
        var list = new List<PluginCatalogItem>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = el.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            if (!PluginManifestValidator.IsValidId(id)) continue;
            list.Add(new PluginCatalogItem(
                id!,
                el.TryGetProperty("name", out var n) ? n.GetString() ?? id! : id!,
                el.TryGetProperty("version", out var v) ? v.GetString() : null,
                el.TryGetProperty("description", out var d) ? d.GetString() : null,
                el.TryGetProperty("author", out var a) ? a.GetString() : null,
                el.TryGetProperty("zip", out var z) ? z.GetString() ?? $"widget/{id}.zip" : $"widget/{id}.zip",
                el.TryGetProperty("icon", out var ic) ? ic.GetString() : null));
        }
        return list;
    }

    private HttpClient CreateClient(string? token)
    {
        var client = httpFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(45);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PhoneBox-Agent");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        if (!string.IsNullOrWhiteSpace(token))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        return client;
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoRegex();
}

public sealed record PluginCatalogItem(
    string Id,
    string Name,
    string? Version,
    string? Description,
    string? Author,
    string Zip,
    string? Icon);
