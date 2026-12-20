using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;

namespace PhoneBox.Panel;

/// <summary>
/// Locates or materializes the panel <c>www</c> UI (same files as Android assets).
/// Portable single-file EXEs do not keep a sibling <c>www</c> folder — we embed a zip
/// and extract it under LocalAppData on first run / version change.
/// </summary>
internal static class WwwAssets
{
    private const string ResourceName = "PhoneBox.Panel.www.zip";

    /// <summary>Directory that contains index.html (…/www).</summary>
    public static string? Resolve()
    {
        // Drop an agent sync that is older than this Panel EXE so a Panel update is not stuck on
        // stale widget JS left under panel-assets from a previous agent.
        PanelWwwSync.InvalidateIfPanelNewer();

        // Prefer www synced from a paired agent (Settings › Updates) when that stamp is current.
        var synced = PanelWwwSync.AssetsWwwDir;
        if (PanelWwwSync.PreferSyncedAssets()
            && File.Exists(Path.Combine(synced, "index.html")))
            return synced;

        foreach (var dir in CandidateDirs())
        {
            if (File.Exists(Path.Combine(dir, "index.html")))
                return dir;
        }
        return ExtractEmbedded();
    }

    private static IEnumerable<string> CandidateDirs()
    {
        // Do not list AssetsWwwDir here: that folder is owned by ExtractEmbedded / PanelWwwSync.
        // Listing it unconditionally made a stale agent sync win over a newer embedded Panel build.
        var list = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "www"),
            Path.Combine(AppContext.BaseDirectory, "assets", "www"),
        };
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var dir = Path.GetDirectoryName(exe);
                if (!string.IsNullOrEmpty(dir))
                {
                    list.Add(Path.Combine(dir, "www"));
                    list.Add(Path.Combine(dir, "assets", "www"));
                }
            }
        }
        catch { /* ignore */ }

        return list;
    }

    private static string? ExtractEmbedded()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(ResourceName);
        if (stream is null) return null;

        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var bytes = ms.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhoneBox", "panel-assets");
        var dest = Path.Combine(root, "assets", "www");
        var stampPath = Path.Combine(root, "www.sha256");

        var needExtract = !File.Exists(Path.Combine(dest, "index.html"))
            || !File.Exists(stampPath)
            || !string.Equals(File.ReadAllText(stampPath).Trim(), hash, StringComparison.OrdinalIgnoreCase);

        if (needExtract)
        {
            if (Directory.Exists(dest))
                Directory.Delete(dest, recursive: true);
            Directory.CreateDirectory(dest);
            using (var zipStream = new MemoryStream(bytes))
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Read))
                zip.ExtractToDirectory(dest);
            Directory.CreateDirectory(root);
            File.WriteAllText(stampPath, hash);
        }

        return File.Exists(Path.Combine(dest, "index.html")) ? dest : null;
    }
}
