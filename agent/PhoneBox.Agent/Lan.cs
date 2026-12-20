using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PhoneBox.Agent;

/// <summary>
/// Wi-Fi / Tailscale access. The phone pairs over USB: it receives the PC's addresses, a shared token and
/// the SHA-256 fingerprint of a self-signed TLS certificate. Afterwards it talks HTTPS to the LAN port and
/// trusts only that exact certificate (pinning), so nobody on the network can read or impersonate the agent.
/// </summary>
public static class Lan
{
    /// <summary>Loads the agent's TLS certificate, creating it on first use.</summary>
    public static X509Certificate2 Certificate(string? configDir = null)
    {
        var dir = string.IsNullOrEmpty(configDir) ? AppPaths.ConfigDir : configDir;
        var certPath = Path.Combine(dir, "lan-cert.pfx");
        if (File.Exists(certPath))
        {
            AppPaths.RestrictToOwner(certPath);
            try { return X509CertificateLoader.LoadPkcs12FromFile(certPath, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable); }
            catch { /* corrupt: recreate below */ }
        }
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN=PhoneBox agent ({Environment.MachineName})", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // server auth
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));
        Directory.CreateDirectory(dir);
        using (var dst = AppPaths.CreatePrivate(certPath)) dst.Write(cert.Export(X509ContentType.Pfx));
        // Re-import so Windows TLS (SChannel) gets a persisted key.
        return X509CertificateLoader.LoadPkcs12FromFile(certPath, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
    }

    public static string Fingerprint(X509Certificate2 cert) => Convert.ToHexString(SHA256.HashData(cert.RawData)).ToLowerInvariant();

    /// <summary>Addresses the phone can try: private LAN IPv4 addresses first, then Tailscale (100.64.0.0/10).</summary>
    public static IReadOnlyList<string> Addresses()
    {
        var lan = new List<string>();
        var tailscale = new List<string>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var desc = ni.Description + " " + ni.Name;
            var isTailscale = desc.Contains("Tailscale", StringComparison.OrdinalIgnoreCase);
            var props = ni.GetIPProperties();
            var hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
            if (!isTailscale && ShouldSkipAdapter(desc, hasGateway)) continue;
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = ua.Address.GetAddressBytes();
                if (b[0] == 100 && b[1] is >= 64 and <= 127) tailscale.Add(ua.Address.ToString());
                else if (b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)) lan.Add(ua.Address.ToString());
            }
        }
        return lan.Concat(tailscale).Distinct().ToList();
    }

    /// <summary>
    /// IPv4 addresses (non-loopback, non-link-local) to bind the Wi-Fi HTTPS listener on when Settings HTTP already
    /// owns <c>127.0.0.1:&lt;port&gt;</c> on the same port. Includes LAN, Tailscale, VPN, and public NIC addresses so
    /// port-forward / VPN paths still reach the agent without binding <c>0.0.0.0</c> (which would conflict with loopback HTTP).
    /// </summary>
    public static IReadOnlyList<IPAddress> WifiBindAddresses()
    {
        var list = new List<IPAddress>();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var desc = ni.Description + " " + ni.Name;
            var isTailscale = desc.Contains("Tailscale", StringComparison.OrdinalIgnoreCase);
            var props = ni.GetIPProperties();
            var hasGateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork);
            if (!isTailscale && ShouldSkipAdapter(desc, hasGateway)) continue;
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = ua.Address.GetAddressBytes();
                if (b[0] == 127 || (b[0] == 169 && b[1] == 254)) continue;
                list.Add(ua.Address);
            }
        }
        return list.Distinct().ToList();
    }

    /// <summary>True when a TCP bind to <paramref name="ip"/>:<paramref name="port"/> succeeds (then released).</summary>
    public static bool TryProbeBind(IPAddress ip, int port)
    {
        try
        {
            using var s = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            s.ExclusiveAddressUse = true;
            s.Bind(new IPEndPoint(ip, port));
            return true;
        }
        catch { return false; }
    }

    /// <summary>Addresses from <see cref="WifiBindAddresses"/> that currently accept a TCP bind on <paramref name="port"/>.</summary>
    public static IReadOnlyList<IPAddress> WifiBindAddressesThatBind(int port) =>
        WifiBindAddresses().Where(ip => TryProbeBind(ip, port)).ToList();

    /// <summary>
    /// Fork default public hostname offered alongside LAN when <see cref="LanConfig.AdvertiseHosts"/> is empty
    /// and the name looks reachable on <see cref="LanConfig.FixedPort"/> (VPN / port-forward to this PC).
    /// </summary>
    public const string DefaultPublicHost = "vpn.g-tech.tech";

    /// <summary>
    /// Optional test hook: when set, used instead of DNS + TCP for <see cref="IsPublicHostReachable"/>.
    /// </summary>
    internal static Func<string, int, bool>? ProbePublicHostReachable { get; set; }

    private static readonly Lock PublicHostCacheLock = new();
    private static string? _publicHostCacheKey;
    private static bool _publicHostCacheValue;
    private static long _publicHostCacheUntilMs;

    /// <summary>
    /// Hosts put in the pairing payload. User-typed <see cref="LanConfig.AdvertiseHosts"/> (public IP, DDNS,
    /// MagicDNS, VPN hostname) come first so they are never truncated by many LAN adapters and so a phone on VPN
    /// tries the remote name before private IPs it cannot reach. When that list is empty, a working
    /// <see cref="DefaultPublicHost"/> is appended after LAN/Tailscale so offline same-LAN pairing stays fast
    /// while phones on VPN still get the public name in the same <c>h=</c> list.
    /// </summary>
    public static IReadOnlyList<string> AdvertisedHosts(LanConfig lan)
    {
        var auto = Addresses();
        var extras = NormalizeAdvertiseHosts(lan.AdvertiseHosts);
        if (extras.Count > 0)
        {
            // User-configured remotes first (dedupe case-insensitively), then auto LAN/Tailscale, capped at eight.
            return extras
                .Concat(auto.Where(h => !extras.Contains(h, StringComparer.OrdinalIgnoreCase)))
                .Take(8)
                .ToList();
        }

        // No advertiseHosts: keep LAN first (short timeouts on the phone), then a verified public default.
        var pub = WorkingPublicHost(lan.Port);
        if (pub is null || auto.Contains(pub, StringComparer.OrdinalIgnoreCase))
            return auto.Take(8).ToList();
        return auto.Concat([pub]).Take(8).ToList();
    }

    /// <summary>
    /// Prefer a DNS / public advertise host for the agent <c>/pair/</c> landing URL; else the first advertised host.
    /// </summary>
    public static string? PreferredPageHost(IReadOnlyList<string> hosts, LanConfig lan)
    {
        var configured = NormalizeAdvertiseHosts(lan.AdvertiseHosts).FirstOrDefault();
        if (configured is not null) return configured;
        foreach (var h in hosts)
        {
            if (string.IsNullOrEmpty(h)) continue;
            if (IPAddress.TryParse(h, out var ip) && IsPrivateOrTailscale(ip)) continue;
            if (IsAdvertiseHost(h)) return h;
        }
        return hosts.FirstOrDefault();
    }

    /// <summary>
    /// <see cref="DefaultPublicHost"/> when it resolves and reaches <paramref name="port"/> on this PC
    /// (local NIC match or TCP connect). Cached briefly so USB pair refresh does not DNS-probe every call.
    /// Null when unreachable so LAN-only pairing is unchanged.
    /// </summary>
    public static string? WorkingPublicHost(int port = LanConfig.FixedPort)
    {
        var host = DefaultPublicHost;
        if (!IsAdvertiseHost(host)) return null;
        return IsPublicHostReachable(host, port) ? host : null;
    }

    /// <summary>
    /// True when <paramref name="host"/> DNS-resolves to a local interface address or accepts TCP on
    /// <paramref name="port"/> (short timeout). Tests may override via <see cref="ProbePublicHostReachable"/>.
    /// </summary>
    public static bool IsPublicHostReachable(string host, int port)
    {
        if (ProbePublicHostReachable is { } probe) return probe(host, port);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var key = host.Trim().ToLowerInvariant() + ":" + port;
        lock (PublicHostCacheLock)
        {
            if (_publicHostCacheKey == key && now < _publicHostCacheUntilMs)
                return _publicHostCacheValue;
        }

        var ok = ProbePublicHost(host, port);
        lock (PublicHostCacheLock)
        {
            _publicHostCacheKey = key;
            _publicHostCacheValue = ok;
            _publicHostCacheUntilMs = now + 30_000;
        }
        return ok;
    }

    /// <summary>Clears the reachability cache (unit tests).</summary>
    internal static void ClearPublicHostCache()
    {
        lock (PublicHostCacheLock)
        {
            _publicHostCacheKey = null;
            _publicHostCacheValue = false;
            _publicHostCacheUntilMs = 0;
        }
    }

    private static bool ProbePublicHost(string host, int port)
    {
        try
        {
            var addrs = Dns.GetHostAddresses(host);
            var local = new HashSet<string>(
                NetworkInterface.GetAllNetworkInterfaces()
                    .Where(ni => ni.OperationalStatus == OperationalStatus.Up)
                    .SelectMany(ni => ni.GetIPProperties().UnicastAddresses)
                    .Where(ua => ua.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(ua => ua.Address.ToString()),
                StringComparer.OrdinalIgnoreCase);
            foreach (var ip in addrs)
            {
                if (ip.AddressFamily != AddressFamily.InterNetwork) continue;
                if (local.Contains(ip.ToString())) return true;
                try
                {
                    using var s = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    var ar = s.BeginConnect(new IPEndPoint(ip, port), null, null);
                    if (ar.AsyncWaitHandle.WaitOne(500) && s.Connected) return true;
                }
                catch { /* try next address */ }
            }
        }
        catch { /* DNS failure = not reachable */ }
        return false;
    }

    private static bool IsPrivateOrTailscale(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
            || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    /// <summary>Whether a user-typed host may be advertised or used for remote pairing (IPv4 or DNS name).</summary>
    public static bool IsAdvertiseHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim();
        if (h.Length > 253 || h.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return false;
        if (IPAddress.TryParse(h, out var ip))
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
            var b = ip.GetAddressBytes();
            // loopback and link-local are never useful for a phone elsewhere
            if (b[0] == 127 || (b[0] == 169 && b[1] == 254)) return false;
            return true;
        }
        // DNS / Tailscale MagicDNS / DDNS — same shape the Android client accepts
        if (h.Contains(' ') || h.StartsWith('-') || h.EndsWith('-') || h.EndsWith('.')) return false;
        var labels = h.Split('.');
        if (labels.Length < 1 || labels.Length > 127) return false;
        foreach (var label in labels)
        {
            if (label.Length is < 1 or > 63) return false;
            if (label[0] == '-' || label[^1] == '-') return false;
            foreach (var ch in label)
                if (!(char.IsAsciiLetterOrDigit(ch) || ch == '-')) return false;
        }
        return true;
    }

    /// <summary>Dedupes and keeps at most eight valid advertise hosts from settings / JSON.</summary>
    public static List<string> NormalizeAdvertiseHosts(IEnumerable<string>? hosts) =>
        (hosts ?? [])
            .SelectMany(line => (line ?? "").Split(['\n', '\r', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(IsAdvertiseHost)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

    /// <summary>
    /// Virtual adapters (Hyper-V, WSL, VMware, Bluetooth PAN) are skipped unless one owns an IPv4 default
    /// gateway: a Hyper-V external switch takes over the physical NIC's address and route, so dropping it
    /// would leave the pairing link with no usable host. Host-only and NAT virtual adapters have no
    /// gateway, so they are skipped as before.
    /// </summary>
    internal static bool ShouldSkipAdapter(string desc, bool hasIpv4Gateway) =>
        !hasIpv4Gateway && (desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || desc.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) || desc.Contains("WSL", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("VMware", StringComparison.OrdinalIgnoreCase) || desc.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase));

    public static bool Matches(string? header, string token)
    {
        if (header is null || !header.StartsWith("Bearer ", StringComparison.Ordinal)) return false;
        var given = System.Text.Encoding.UTF8.GetBytes(header[7..]);
        var expected = System.Text.Encoding.UTF8.GetBytes(token);
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }

    public static bool MatchesQuery(string? given, string token) =>
        !string.IsNullOrEmpty(given) && CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(given), System.Text.Encoding.UTF8.GetBytes(token));

    /// <summary>Endpoints the phone may use over Wi-Fi. Settings, tests and pairing stay local-only.</summary>
    public static bool AllowedOverLan(PathString path) =>
        path == "/api/controls/spotify/state" || path.StartsWithSegments("/api/controls/spotify/action")
        || path == "/api/controls/plex/state" || path.StartsWithSegments("/api/controls/plex/action")
        || path == "/api/controls/state" || path == "/api/controls/listen" || path.StartsWithSegments("/api/controls/radio-logo") || path.StartsWithSegments("/api/controls/command") || path.StartsWithSegments("/api/controls/obs")
        || path.StartsWithSegments("/api/state") || path.StartsWithSegments("/api/config") || path.StartsWithSegments("/api/art")
        || path.StartsWithSegments("/api/media") || path.StartsWithSegments("/api/volume") || path.StartsWithSegments("/api/quotas")
        // the Synced lyrics widget: the playing track's lyrics (LRCLIB is asked only for a widget with its lookup on)
        || path == "/api/lyrics" || path == "/api/wallpaper"
        || path.StartsWithSegments("/api/work") || path.StartsWithSegments("/api/procs") || path.StartsWithSegments("/api/run")
        || path.StartsWithSegments("/api/apps") || path.StartsWithSegments("/api/shortcuts/icon") || path.StartsWithSegments("/api/console") || path == "/api/dictate"
        // the Steam library widget: the list of installed games, an installed game's cover (the tiles' <img>), and starting a
        // game (off unless the asking widget, on an enabled page, allows it). /api/steam/games, the settings page's picker, stays local.
        || path == "/api/steam/library" || path == "/api/steam/cover" || path == "/api/steam/launch"
        || path.StartsWithSegments("/api/widget") || path.StartsWithSegments("/api/calendar") || path.StartsWithSegments("/api/feeds") || path.StartsWithSegments("/api/photos") || path == "/api/camera" || path == "/api/spectrum" || path.StartsWithSegments("/api/docker") || path.StartsWithSegments("/api/hyperv") || path == "/api/bmc" || path.StartsWithSegments("/api/obs") || path.StartsWithSegments("/api/discord") || path == "/api/steam" || path == "/api/steam/avatar" || path.StartsWithSegments("/api/batteries") || path.StartsWithSegments("/api/ha/states") || path.StartsWithSegments("/api/ha/toggle") || path.StartsWithSegments("/api/approvals") || path.StartsWithSegments("/api/rules/pause") || path.StartsWithSegments("/api/phone/battery") || path.StartsWithSegments("/api/stream") || path.StartsWithSegments("/api/trackpad") || IsPluginState(path) || path == "/api/pair/claim" || path == "/api/wake/macs"
        // Desk Panel pulls widget JS/CSS from the agent after Settings › Updates (same embedded www as /panel/).
        || path.StartsWithSegments("/api/panel-www")
        || IsWebhook(path);

    /// <summary>Panel may read plugin widget state over LAN; install/toggle stay local-only.</summary>
    private static bool IsPluginState(PathString path) =>
        path.StartsWithSegments("/api/plugin", out var rest)
        && rest.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) is [var id, "state"]
        && PluginManifestValidator.IsValidId(id);

    /// <summary>
    /// The one Wi-Fi path that needs no key: a phone pairing without USB trades a one-time code for it (see
    /// <see cref="PairingCodes"/>). The endpoint checks the code; everything else still needs the paired key.
    /// </summary>
    public static bool IsPairingClaim(string method, PathString path) => method == "POST" && path == "/api/pair/claim";

    /// <summary>
    /// Static pairing landing page on this agent (secrets stay in the URL fragment and never reach the server).
    /// Served without the phone key so a camera can open <c>https://&lt;pc&gt;:&lt;port&gt;/pair/#…</c> before pairing.
    /// </summary>
    public static bool IsPairPage(string method, PathString path) =>
        HttpMethods.IsGet(method) && (path == "/pair" || path == "/pair/" || path == "/pair/index.html");

    /// <summary>The webhook API: other machines on the network (or Tailscale) may push data with the same token.</summary>
    public static bool IsWebhook(PathString path) =>
        path.StartsWithSegments("/api/push") || path.StartsWithSegments("/api/notify")
        || path.StartsWithSegments("/api/goto") || path.StartsWithSegments("/api/refresh");

    internal enum LanAccess { Denied, Phone, Webhook, PairingClaim, PairPage }

    internal static LanAccess AuthorizeRequest(LanConfig lan, string method, PathString path, string origin, string? authorization, string? queryToken)
    {
        if (!lan.Enabled || origin != "") return LanAccess.Denied;
        if (IsPairPage(method, path)) return LanAccess.PairPage;
        if (!AllowedOverLan(path)) return LanAccess.Denied;
        // A hand-edited config can give both keys the same value. Every webhook sender then holds the phone key too,
        // and the agent cannot tell them apart, so that value is not trusted as a phone key until one of them changes.
        var sharedKey = string.Equals(lan.Token, lan.WebhookToken, StringComparison.Ordinal);
        if (!sharedKey && !string.IsNullOrEmpty(lan.Token) && Matches(authorization, lan.Token)) return LanAccess.Phone;
        if (IsWebhook(path) && !string.IsNullOrEmpty(lan.WebhookToken)
            && (Matches(authorization, lan.WebhookToken) || MatchesQuery(queryToken, lan.WebhookToken)))
            return LanAccess.Webhook;
        if (IsPairingClaim(method, path)) return LanAccess.PairingClaim;
        return LanAccess.Denied;
    }

    /// <summary>
    /// Host header allowed for the Settings UI when listening on all interfaces (loopback, LAN IP, VPN hostname).
    /// </summary>
    public static bool IsAllowedSettingsHost(string? host, LanConfig lan)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim().TrimEnd('.');
        if (h.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) || h.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        if (IPAddress.TryParse(h, out var ip))
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
            var b = ip.GetAddressBytes();
            if (b[0] == 127) return true;
            if (b[0] == 169 && b[1] == 254) return false; // link-local
            // Any other IPv4: LAN / VPN / public NIC — Settings is intentionally reachable off-loopback on this fork.
            return true;
        }
        if (AdvertisedHosts(lan).Any(a => a.Equals(h, StringComparison.OrdinalIgnoreCase))) return true;
        return IsAdvertiseHost(h);
    }

    public static IPAddress Any => IPAddress.Any;
}
