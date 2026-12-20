using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PhoneBox.Panel;

/// <summary>Paired agents (same idea as the Android app's pairing prefs).</summary>
public sealed class PairingStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly object _gate = new();
    private StoreFile _file;

    /// <summary>AppData path for the sessions file (also cleared on Panel self-update).</summary>
    public static string StoreFilePath
    {
        get
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "PhoneBox");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "panel-client.json");
        }
    }

    public string PathOnDisk => _path;

    public PairingStore()
    {
        _path = StoreFilePath;
        _file = Load();
    }

    public IReadOnlyList<Pc> Pcs
    {
        get { lock (_gate) return _file.Pcs.ToList(); }
    }

    public Pc? Active
    {
        get
        {
            lock (_gate)
                return _file.Pcs.FirstOrDefault(p => p.Id == _file.ActiveId) ?? _file.Pcs.FirstOrDefault();
        }
    }

    public void Upsert(Pc pc, bool makeActive = true)
    {
        lock (_gate)
        {
            var existing = _file.Pcs.FirstOrDefault(p => p.Id.Equals(pc.Id, StringComparison.OrdinalIgnoreCase));
            // Re-pair keeps show/hide preference.
            if (existing is not null) pc.Shown = existing.Shown;
            _file.Pcs = _file.Pcs.Where(p => !p.Id.Equals(pc.Id, StringComparison.OrdinalIgnoreCase)).Append(pc).ToList();
            if (makeActive) _file.ActiveId = pc.Id;
            Persist();
        }
    }

    public bool Select(string id)
    {
        lock (_gate)
        {
            if (!_file.Pcs.Any(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase))) return false;
            _file.ActiveId = id;
            Persist();
            return true;
        }
    }

    /// <summary>Show or hide a session in the stacked multi-session view (pairing kept).</summary>
    public bool SetShown(string id, bool shown)
    {
        lock (_gate)
        {
            var pc = _file.Pcs.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (pc is null) return false;
            pc.Shown = shown;
            Persist();
            return true;
        }
    }

    public void Forget(string id)
    {
        lock (_gate)
        {
            _file.Pcs = _file.Pcs.Where(p => !p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList();
            if (_file.ActiveId?.Equals(id, StringComparison.OrdinalIgnoreCase) == true)
                _file.ActiveId = _file.Pcs.FirstOrDefault()?.Id;
            Persist();
        }
    }

    /// <summary>Forget every pairing (used after Panel self-update and before a restore overwrite).</summary>
    public void ClearAll()
    {
        lock (_gate)
        {
            _file = new StoreFile();
            try
            {
                if (File.Exists(_path)) File.Delete(_path);
            }
            catch
            {
                Persist();
            }
        }
    }

    /// <summary>Delete the on-disk sessions file even if no PairingStore instance is alive (update script / exit path).</summary>
    public static void DeleteStoreFile()
    {
        try
        {
            var path = StoreFilePath;
            if (File.Exists(path)) File.Delete(path);
        }
        catch { /* best-effort */ }
    }

    /// <summary>Write a local backup of all sessions (includes tokens — keep the file private).</summary>
    public void BackupTo(string destPath)
    {
        lock (_gate)
        {
            Persist();
            File.Copy(_path, destPath, overwrite: true);
        }
    }

    /// <summary>Replace sessions from a local backup file. Returns how many PCs were loaded.</summary>
    public int RestoreFrom(string srcPath)
    {
        if (!File.Exists(srcPath)) throw new FileNotFoundException("Backup file not found.", srcPath);
        var json = File.ReadAllText(srcPath);
        var parsed = JsonSerializer.Deserialize<StoreFile>(json, JsonOpts)
            ?? throw new InvalidOperationException("Backup file is empty or invalid.");
        lock (_gate)
        {
            _file = parsed;
            _file.Pcs ??= [];
            Persist();
            return _file.Pcs.Count;
        }
    }

    public void ReloadFromDisk()
    {
        lock (_gate) _file = Load();
    }

    public string PcsJson()
    {
        lock (_gate)
        {
            var rows = _file.Pcs.Select(p => new
            {
                id = p.Id,
                name = p.Name,
                active = p.Id.Equals(_file.ActiveId, StringComparison.OrdinalIgnoreCase),
                shown = p.Shown,
            });
            return JsonSerializer.Serialize(rows);
        }
    }

    /// <summary>Retarget host/port for an already-paired PC (same fingerprint / token).</summary>
    public bool UpdateEndpoint(string fingerprint, IReadOnlyList<string> hosts, int port)
    {
        var id = fingerprint.Trim().ToLowerInvariant();
        if (!PairLink.IsFingerprint(id) || port is < 1 or > 65535) return false;
        var clean = hosts.Where(PairLink.IsAllowedHost).Take(8).ToList();
        if (clean.Count == 0) return false;
        lock (_gate)
        {
            var pc = _file.Pcs.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (pc is null) return false;
            pc.Hosts = clean;
            pc.Port = port;
            Persist();
            return true;
        }
    }

    private StoreFile Load()
    {
        try
        {
            if (!File.Exists(_path)) return new StoreFile();
            return JsonSerializer.Deserialize<StoreFile>(File.ReadAllText(_path), JsonOpts) ?? new StoreFile();
        }
        catch { return new StoreFile(); }
    }

    private void Persist()
    {
        var json = JsonSerializer.Serialize(_file, JsonOpts);
        File.WriteAllText(_path, json);
    }

    public sealed class Pc
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public List<string> Hosts { get; set; } = [];
        public int Port { get; set; } = 1766;
        public string Token { get; set; } = "";
        /// <summary>When false, pairing stays but the session is hidden from the stacked view.</summary>
        public bool Shown { get; set; } = true;
    }

    private sealed class StoreFile
    {
        public string? ActiveId { get; set; }
        public List<Pc> Pcs { get; set; } = [];
    }
}

/// <summary>Parsing for phonebox://pair and host/port/fp/code (mirrors Android PairLink).</summary>
public static class PairLink
{
    private static readonly Regex Fingerprint = new("^[0-9a-f]{64}$", RegexOptions.Compiled);
    private static readonly Regex Code = new("^[A-Za-z0-9_-]{16,64}$", RegexOptions.Compiled);
    private static readonly Regex Hostname = new(
        @"^(?=.{1,253}$)(?!-)[A-Za-z0-9-]{1,63}(?<!-)(\.(?!-)[A-Za-z0-9-]{1,63}(?<!-))*$",
        RegexOptions.Compiled);

    public sealed record Link(string Pc, string Fingerprint, int Port, IReadOnlyList<string> Hosts, string Code)
    {
        /// <summary>First 8 hex chars as "AB12 CD34" — matches agent Settings pairing window.</summary>
        public string Check => Fingerprint.Length < 8
            ? Fingerprint.ToUpperInvariant()
            : $"{Fingerprint[..4]} {Fingerprint[4..8]}".ToUpperInvariant();

        /// <summary>Override hosts/port from the typed fields (LAN → VPN / public host), keeping fp+code.</summary>
        public Link WithEndpoint(IReadOnlyList<string>? hosts, int? port)
        {
            var nextHosts = hosts is { Count: > 0 } ? hosts : Hosts;
            var nextPort = port is > 0 and <= 65535 ? port.Value : Port;
            return nextHosts == Hosts && nextPort == Port ? this : this with { Hosts = nextHosts, Port = nextPort };
        }
    }

    public static bool IsFingerprint(string fp) => Fingerprint.IsMatch(fp.Trim().ToLowerInvariant());

    public static bool IsAllowedHost(string host)
    {
        var h = host.Trim();
        if (h.Length == 0 || h.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return false;
        var p = h.Split('.');
        if (p.Length == 4 && p.All(s => int.TryParse(s, out var n) && s.Length is >= 1 and <= 3 && n is >= 0 and <= 255))
        {
            var b = p.Select(int.Parse).ToArray();
            if (b[0] == 127 || (b[0] == 169 && b[1] == 254)) return false;
            return true;
        }
        return Hostname.IsMatch(h);
    }

    public static Link? FromFields(string host, int port, string fingerprint, string code, string pc = "")
    {
        if (!IsAllowedHost(host) || port is < 1 or > 65535) return null;
        var fp = fingerprint.Trim().ToLowerInvariant();
        if (!Fingerprint.IsMatch(fp)) return null;
        var c = code.Trim();
        if (!Code.IsMatch(c)) return null;
        var nm = new string(pc.Where(ch => ch >= ' ').Take(64).ToArray());
        if (string.IsNullOrWhiteSpace(nm)) nm = "your computer";
        return new Link(nm, fp, port, [host.Trim()], c);
    }

    public static Link? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        raw = raw.Trim();
        try
        {
            if (raw.StartsWith("phonebox://", StringComparison.OrdinalIgnoreCase))
            {
                var uri = new Uri(raw);
                if (!uri.Host.Equals("pair", StringComparison.OrdinalIgnoreCase)) return null;
                return ParseQuery(uri.Query.TrimStart('?'));
            }
            if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                var uri = new Uri(raw);
                var path = uri.AbsolutePath;
                var pairPath = path is "/pair" or "/pair/" || path.StartsWith("/pair/", StringComparison.Ordinal);
                if (!pairPath || !IsAllowedHost(uri.Host)) return null;
                return ParseQuery(uri.Fragment.TrimStart('#'));
            }
            return ParseQuery(raw.TrimStart('#'));
        }
        catch { return null; }
    }

    public static Link? ParseQuery(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var q = raw.Trim().TrimStart('#').Split('&')
            .Select(part =>
            {
                var i = part.IndexOf('=');
                if (i <= 0) return default((string, string)?);
                return (part[..i], Uri.UnescapeDataString(part[(i + 1)..].Replace("+", "%2B")));
            })
            .Where(x => x.HasValue)
            .ToDictionary(x => x!.Value.Item1, x => x!.Value.Item2, StringComparer.Ordinal);
        if (!q.TryGetValue("v", out var v) || v != "1") return null;
        if (!q.TryGetValue("fp", out var fp) || !Fingerprint.IsMatch(fp = fp.ToLowerInvariant())) return null;
        if (!q.TryGetValue("port", out var portS) || !int.TryParse(portS, out var port) || port is < 1 or > 65535) return null;
        if (!q.TryGetValue("c", out var code) || !Code.IsMatch(code)) return null;
        var hosts = (q.GetValueOrDefault("h") ?? "").Split(',')
            .Select(h => h.Trim()).Where(IsAllowedHost).Take(8).ToList();
        if (hosts.Count == 0) return null;
        var pc = q.GetValueOrDefault("pc") ?? "";
        pc = new string(pc.Where(ch => ch >= ' ').Take(64).ToArray());
        if (string.IsNullOrWhiteSpace(pc)) pc = "your computer";
        return new Link(pc, fp, port, hosts, code);
    }
}
