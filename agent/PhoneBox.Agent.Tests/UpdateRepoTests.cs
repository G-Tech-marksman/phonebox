using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

public sealed class UpdateRepoTests
{
    [Theory]
    [InlineData("G-Tech-marksman/phonebox", "G-Tech-marksman/phonebox")]
    [InlineData("https://github.com/G-Tech-marksman/phonebox", "G-Tech-marksman/phonebox")]
    [InlineData("https://github.com/G-Tech-marksman/phonebox/", "G-Tech-marksman/phonebox")]
    [InlineData("https://github.com/G-Tech-marksman/phonebox/tree/main", "G-Tech-marksman/phonebox")]
    [InlineData("github.com/foo/bar", "foo/bar")]
    [InlineData("  owner/name  ", "owner/name")]
    public void NormalizeRepoAcceptsOwnerNameAndUrls(string input, string expected) =>
        Assert.Equal(expected, UpdateService.NormalizeRepo(input));

    [Theory]
    [InlineData("")]
    [InlineData("noslash")]
    [InlineData("a/b/c")]
    [InlineData("https://gitlab.com/owner/name")]
    [InlineData("https://github.com/onlyowner")]
    public void NormalizeRepoRejectsJunk(string input) =>
        Assert.Null(UpdateService.NormalizeRepo(input));

    [Theory]
    [InlineData("0.9.29-gtech.15", "0.9.29-gtech.14", true)]
    [InlineData("0.9.29-gtech.14", "0.9.29-gtech.15", false)]
    [InlineData("0.9.29-gtech.15", "0.9.29-gtech.15", false)]
    [InlineData("0.9.29-gtech.1", "0.9.29", true)]
    [InlineData("0.9.29", "0.9.29-gtech.15", false)]
    [InlineData("0.9.30", "0.9.29-gtech.99", true)]
    [InlineData("0.9.29", "0.9.28", true)]
    [InlineData("v0.9.29-gtech.15", "0.9.29-gtech.10", true)]
    public void NewerUnderstandsGtechForkBuilds(string candidate, string current, bool newer) =>
        Assert.Equal(newer, UpdateService.Newer(candidate, current));

    [Fact]
    public void AppCurrentOnAcceptsMatchingGtechBuild()
    {
        Assert.True(UpdateService.AppCurrentOn("versionName=0.9.29-gtech.15", "0.9.29-gtech.15"));
        Assert.False(UpdateService.AppCurrentOn("versionName=0.9.29-gtech.14", "0.9.29-gtech.15"));
        Assert.True(UpdateService.AppCurrentOn("versionName=0.9.30", "0.9.29-gtech.15"));
    }

    [Fact]
    public void PickAgentReleaseSkipsApkOnlyLatest()
    {
        using var doc = JsonDocument.Parse("""
            [
              {
                "tag_name": "v0.9.29-gtech.26",
                "draft": false,
                "target_commitish": "main",
                "html_url": "https://example/r/26",
                "assets": [
                  { "name": "PhoneBox-0.9.29-gtech.26.apk", "browser_download_url": "https://example/26.apk" }
                ]
              },
              {
                "tag_name": "v0.9.29-gtech.19",
                "draft": false,
                "target_commitish": "main",
                "html_url": "https://example/r/19",
                "assets": [
                  { "name": "PhoneBoxAgent-0.9.29-gtech.19-win-x64.zip", "browser_download_url": "https://example/19.zip" },
                  { "name": "PhoneBox-0.9.29-gtech.19.apk", "browser_download_url": "https://example/19.apk" }
                ]
              }
            ]
            """);
        var picked = UpdateService.PickAgentRelease(doc.RootElement, "win-x64");
        Assert.NotNull(picked);
        Assert.Equal("v0.9.29-gtech.19", picked!.Value.GetProperty("tag_name").GetString());
        var assets = UpdateService.SelectAssets(picked.Value, "win-x64");
        Assert.NotNull(assets.AgentZip);
        Assert.Equal("0.9.29-gtech.19", assets.Version);
    }

    [Fact]
    public void PickAgentReleasePrefersNewerAgentCapableBuild()
    {
        using var doc = JsonDocument.Parse("""
            [
              {
                "tag_name": "v0.9.29-gtech.27",
                "draft": false,
                "target_commitish": "main",
                "html_url": "https://example/r/27",
                "assets": [
                  { "name": "PhoneBoxAgent-0.9.29-gtech.27-win-x64.zip", "browser_download_url": "https://example/27.zip" }
                ]
              },
              {
                "tag_name": "v0.9.29-gtech.19",
                "draft": false,
                "target_commitish": "main",
                "html_url": "https://example/r/19",
                "assets": [
                  { "name": "PhoneBoxAgent-0.9.29-gtech.19-win-x64.zip", "browser_download_url": "https://example/19.zip" }
                ]
              }
            ]
            """);
        var picked = UpdateService.PickAgentRelease(doc.RootElement, "win-x64");
        Assert.Equal("v0.9.29-gtech.27", picked!.Value.GetProperty("tag_name").GetString());
    }

    [Fact]
    public void SelectAssetsAcceptsPlainPhoneBoxApk()
    {
        using var doc = JsonDocument.Parse("""
            {
              "tag_name": "v0.9.29-gtech.26",
              "html_url": "https://example/r/26",
              "assets": [
                { "name": "PhoneBox.apk", "browser_download_url": "https://example/PhoneBox.apk" }
              ]
            }
            """);
        var r = UpdateService.SelectAssets(doc.RootElement, "win-x64");
        Assert.Equal("https://example/PhoneBox.apk", r.Apk);
        Assert.Equal("PhoneBox.apk", UpdateService.AssetName(r.Apk!));
        Assert.Equal("PhoneBox.apk", UpdateService.ApkLocalName(r));
    }

    [Fact]
    public void SelectAssetsKeepsDeskPanelAndManagerApkAndExeSeparate()
    {
        using var doc = JsonDocument.Parse("""
            {
              "tag_name": "v0.9.29-gtech.48",
              "html_url": "https://example/r/48",
              "assets": [
                { "name": "PhoneBox.apk", "browser_download_url": "https://example/PhoneBox.apk" },
                { "name": "PhoneBox-Server-Manager.apk", "browser_download_url": "https://example/mgr.apk" },
                { "name": "PhoneBoxAgent-0.9.29-gtech.48-win-x64.exe", "browser_download_url": "https://example/agent.exe" },
                { "name": "PhoneBoxAgent-0.9.29-gtech.48-win-x64.zip", "browser_download_url": "https://example/agent.zip" }
              ]
            }
            """);
        var r = UpdateService.SelectAssets(doc.RootElement, "win-x64");
        Assert.Equal("https://example/PhoneBox.apk", r.Apk);
        Assert.Equal("https://example/mgr.apk", r.ManagerApk);
        Assert.Equal("https://example/agent.exe", r.AgentExe);
        Assert.Equal("https://example/agent.zip", r.AgentZip);
        Assert.False(UpdateService.IsDeskPanelApkName("PhoneBox-Server-Manager.apk"));
        Assert.True(UpdateService.IsManagerApkName("PhoneBox-Server-Manager.apk"));
    }

    [Fact]
    public void ManagerApkLocalNameIncludesVersion()
    {
        var r = new UpdateService.Release("1.0.2", "https://example/r", null, null, null,
            ManagerApk: "https://example/PhoneBox-Server-Manager.apk");
        Assert.Equal("PhoneBox-Server-Manager-1.0.2.apk", UpdateService.ManagerApkLocalName(r));
        var plain = new UpdateService.Release("downloads", "https://example/r", null, null, null,
            ManagerApk: "https://example/PhoneBox-Server-Manager.apk");
        Assert.Equal("PhoneBox-Server-Manager.apk", UpdateService.ManagerApkLocalName(plain));
    }

    [Fact]
    public void PickManagerApkPrefersManagerTagThenDownloadsOverGtechBundle()
    {
        using var doc = JsonDocument.Parse("""
            [
              {
                "tag_name": "downloads",
                "draft": false,
                "html_url": "https://example/r/dl",
                "assets": [
                  { "name": "PhoneBox-Server-Manager.apk", "browser_download_url": "https://example/dl-mgr.apk" },
                  { "name": "PhoneBoxAgent.exe", "browser_download_url": "https://example/dl-agent.exe" }
                ]
              },
              {
                "tag_name": "v0.9.29-gtech.48",
                "draft": false,
                "html_url": "https://example/r/48",
                "assets": [
                  { "name": "PhoneBox-Server-Manager.apk", "browser_download_url": "https://example/48-mgr.apk" },
                  { "name": "PhoneBoxAgent-0.9.29-gtech.48-win-x64.exe", "browser_download_url": "https://example/48-agent.exe" }
                ]
              },
              {
                "tag_name": "manager-v1.0.1",
                "draft": false,
                "html_url": "https://example/r/mgr101",
                "assets": [
                  { "name": "PhoneBox-Server-Manager.apk", "browser_download_url": "https://example/101-mgr.apk" }
                ]
              },
              {
                "tag_name": "manager-v1.0.2",
                "draft": false,
                "html_url": "https://example/r/mgr102",
                "assets": [
                  { "name": "PhoneBox-Server-Manager.apk", "browser_download_url": "https://example/102-mgr.apk" }
                ]
              }
            ]
            """);
        // Manager app channel wins over agent gtech tags that still ship a Manager APK.
        Assert.Equal("manager-v1.0.2", UpdateService.PickManagerApkRelease(doc.RootElement)!.Value.GetProperty("tag_name").GetString());
        Assert.Equal("1.0.2", UpdateService.SelectAssets(UpdateService.PickManagerApkRelease(doc.RootElement)!.Value, "win-x64").Version);
        Assert.Equal("https://example/102-mgr.apk", UpdateService.SelectAssets(UpdateService.PickManagerApkRelease(doc.RootElement)!.Value, "win-x64").ManagerApk);
        // Agent EXE still prefers versioned PhoneBox releases.
        Assert.Equal("v0.9.29-gtech.48", UpdateService.PickAgentExeRelease(doc.RootElement)!.Value.GetProperty("tag_name").GetString());
        Assert.Equal("https://example/48-agent.exe", UpdateService.SelectAssets(UpdateService.PickAgentExeRelease(doc.RootElement)!.Value, "win-x64").AgentExe);
    }

    [Fact]
    public void PickPanelExePrefersPanelTagThenDownloadsOverAgentAndGtech()
    {
        using var mixed = JsonDocument.Parse("""
            [
              {
                "tag_name": "v5.0.0",
                "draft": false,
                "html_url": "https://example/r/500",
                "assets": [
                  { "name": "PhoneBoxPanel.exe", "browser_download_url": "https://example/500-panel.exe" },
                  { "name": "PhoneBoxPanel.version", "browser_download_url": "https://example/500-panel.version" }
                ]
              },
              {
                "tag_name": "downloads",
                "draft": false,
                "html_url": "https://example/r/dl",
                "assets": [
                  { "name": "PhoneBoxPanel.exe", "browser_download_url": "https://example/dl-panel.exe" },
                  { "name": "PhoneBoxPanel.version", "browser_download_url": "https://example/dl-panel.version" }
                ]
              },
              {
                "tag_name": "panel-v2.1.0",
                "draft": false,
                "html_url": "https://example/r/panel210",
                "assets": [
                  { "name": "PhoneBoxPanel.exe", "browser_download_url": "https://example/PhoneBoxPanel.exe" },
                  { "name": "PhoneBoxPanel-2.1.0.exe", "browser_download_url": "https://example/PhoneBoxPanel-2.1.0.exe" }
                ]
              },
              {
                "tag_name": "v0.9.29-gtech.46",
                "draft": false,
                "html_url": "https://example/r/46",
                "assets": [
                  { "name": "PhoneBoxPanel-0.9.29-gtech.46-win-x64.exe", "browser_download_url": "https://example/46-panel.exe" }
                ]
              }
            ]
            """);
        // Dedicated panel-v* wins over agent v5 / downloads / legacy gtech.
        Assert.Equal("panel-v2.1.0", UpdateService.PickPanelExeRelease(mixed.RootElement)!.Value.GetProperty("tag_name").GetString());
        var picked = UpdateService.SelectAssets(UpdateService.PickPanelExeRelease(mixed.RootElement)!.Value, "win-x64");
        Assert.Equal("2.1.0", picked.Version);
        Assert.Equal("https://example/PhoneBoxPanel.exe", picked.PanelExe);
        Assert.Equal("PhoneBoxPanel-2.1.0-win-x64.exe", UpdateService.PanelExeLocalName(picked));

        using var noPanelTag = JsonDocument.Parse("""
            [
              {
                "tag_name": "v5.0.0",
                "draft": false,
                "html_url": "https://example/r/500",
                "assets": [
                  { "name": "PhoneBoxPanel.exe", "browser_download_url": "https://example/500-panel.exe" }
                ]
              },
              {
                "tag_name": "downloads",
                "draft": false,
                "html_url": "https://example/r/dl",
                "assets": [
                  { "name": "PhoneBoxPanel.exe", "browser_download_url": "https://example/dl-panel.exe" }
                ]
              },
              {
                "tag_name": "v0.9.29-gtech.46",
                "draft": false,
                "html_url": "https://example/r/46",
                "assets": [
                  { "name": "PhoneBoxPanel-0.9.29-gtech.46-win-x64.exe", "browser_download_url": "https://example/46-panel.exe" }
                ]
              }
            ]
            """);
        Assert.Equal("downloads", UpdateService.PickPanelExeRelease(noPanelTag.RootElement)!.Value.GetProperty("tag_name").GetString());
        Assert.Equal("https://example/dl-panel.exe",
            UpdateService.SelectAssets(UpdateService.PickPanelExeRelease(noPanelTag.RootElement)!.Value, "win-x64").PanelExe);

        using var onlyGtech = JsonDocument.Parse("""
            [
              {
                "tag_name": "downloads",
                "draft": false,
                "html_url": "https://example/r/dl",
                "assets": [
                  { "name": "PhoneBoxPanel.exe", "browser_download_url": "https://example/dl-panel.exe" }
                ]
              },
              {
                "tag_name": "v0.9.29-gtech.46",
                "draft": false,
                "html_url": "https://example/r/46",
                "assets": [
                  { "name": "PhoneBoxPanel-0.9.29-gtech.46-win-x64.exe", "browser_download_url": "https://example/46-panel.exe" }
                ]
              }
            ]
            """);
        Assert.Equal("downloads", UpdateService.PickPanelExeRelease(onlyGtech.RootElement)!.Value.GetProperty("tag_name").GetString());

        Assert.True(UpdateService.TryParsePanelAppVersion("panel-v2.1.0", out var pv));
        Assert.Equal("2.1.0", pv);
        var plain = new UpdateService.Release("0.9.29-gtech.46", "https://example/r", null, null, null,
            PanelExe: "https://example/PhoneBoxPanel.exe");
        Assert.Equal("PhoneBoxPanel-0.9.29-gtech.46-win-x64.exe", UpdateService.PanelExeLocalName(plain));
    }

    [Fact]
    public void PickManagerApkFallsBackToDownloadsThenGtech()
    {
        using var onlyDl = JsonDocument.Parse("""
            [
              {
                "tag_name": "downloads",
                "draft": false,
                "html_url": "https://example/r/dl",
                "assets": [
                  { "name": "PhoneBox-Server-Manager.apk", "browser_download_url": "https://example/dl-mgr.apk" }
                ]
              },
              {
                "tag_name": "v0.9.29-gtech.48",
                "draft": false,
                "html_url": "https://example/r/48",
                "assets": [
                  { "name": "PhoneBox-Server-Manager.apk", "browser_download_url": "https://example/48-mgr.apk" }
                ]
              }
            ]
            """);
        Assert.Equal("downloads", UpdateService.PickManagerApkRelease(onlyDl.RootElement)!.Value.GetProperty("tag_name").GetString());

        using var onlyGtech = JsonDocument.Parse("""
            [
              {
                "tag_name": "v0.9.29-gtech.48",
                "draft": false,
                "html_url": "https://example/r/48",
                "assets": [
                  { "name": "PhoneBox-Server-Manager.apk", "browser_download_url": "https://example/48-mgr.apk" }
                ]
              }
            ]
            """);
        Assert.Equal("v0.9.29-gtech.48", UpdateService.PickManagerApkRelease(onlyGtech.RootElement)!.Value.GetProperty("tag_name").GetString());
    }

    [Fact]
    public void SelectAssetsPrefersVersionedApkOverPlain()
    {
        using var doc = JsonDocument.Parse("""
            {
              "tag_name": "v0.9.29-gtech.27",
              "html_url": "https://example/r/27",
              "assets": [
                { "name": "PhoneBox.apk", "browser_download_url": "https://example/PhoneBox.apk" },
                { "name": "PhoneBox-0.9.29-gtech.27.apk", "browser_download_url": "https://example/versioned.apk" }
              ]
            }
            """);
        var r = UpdateService.SelectAssets(doc.RootElement, "win-x64");
        Assert.Equal("https://example/versioned.apk", r.Apk);
        Assert.Equal("PhoneBox-0.9.29-gtech.27.apk", UpdateService.ApkLocalName(r));
    }

    [Fact]
    public void PickApkReleasePrefersDownloadsChannelOverTry1AndVersionedLean()
    {
        using var doc = JsonDocument.Parse("""
            [
              {
                "tag_name": "downloads",
                "draft": false,
                "target_commitish": "main",
                "html_url": "https://example/r/downloads",
                "assets": [
                  { "name": "PhoneBox.apk", "browser_download_url": "https://example/downloads.apk" },
                  { "name": "PhoneBox.version", "browser_download_url": "https://example/PhoneBox.version" }
                ]
              },
              {
                "tag_name": "apk-manual-pair-3124",
                "draft": false,
                "target_commitish": "main",
                "html_url": "https://example/r/mirror",
                "assets": [
                  { "name": "TRY1-KNOWN-INSTALLS-gtech19.apk", "browser_download_url": "https://example/try1.apk" },
                  { "name": "PhoneBox.apk", "browser_download_url": "https://example/mirror.apk" }
                ]
              },
              {
                "tag_name": "v0.9.29-gtech.60",
                "draft": false,
                "target_commitish": "main",
                "html_url": "https://example/r/60",
                "assets": [
                  { "name": "PhoneBox-0.9.29-gtech.60-lean.apk", "browser_download_url": "https://example/60-lean.apk" }
                ]
              }
            ]
            """);
        var picked = UpdateService.PickApkRelease(doc.RootElement);
        Assert.NotNull(picked);
        Assert.Equal("downloads", picked!.Value.GetProperty("tag_name").GetString());
        Assert.Equal("https://example/downloads.apk", UpdateService.SelectAssets(picked.Value, "win-x64").Apk);
    }

    [Fact]
    public void IsDeskPanelApkNameAcceptsTry1Aliases()
    {
        Assert.True(UpdateService.IsDeskPanelApkName("TRY1-KNOWN-INSTALLS-gtech19.apk"));
        Assert.True(UpdateService.IsDeskPanelApkName("PhoneBox-gtech.19-known-good.apk"));
        Assert.True(UpdateService.IsDeskPanelApkName("PhoneBox.apk"));
    }

    [Fact]
    public void PickApkReleaseCanDifferFromAgentRelease()
    {
        using var doc = JsonDocument.Parse("""
            [
              {
                "tag_name": "v0.9.29-gtech.28",
                "draft": false,
                "target_commitish": "main",
                "html_url": "https://example/r/28",
                "assets": [
                  { "name": "PhoneBox-0.9.29-gtech.28.apk", "browser_download_url": "https://example/28.apk" }
                ]
              },
              {
                "tag_name": "v0.9.29-gtech.27",
                "draft": false,
                "target_commitish": "main",
                "html_url": "https://example/r/27",
                "assets": [
                  { "name": "PhoneBoxAgent-0.9.29-gtech.27-win-x64.zip", "browser_download_url": "https://example/27.zip" }
                ]
              }
            ]
            """);
        Assert.Equal("v0.9.29-gtech.27", UpdateService.PickAgentRelease(doc.RootElement, "win-x64")!.Value.GetProperty("tag_name").GetString());
        Assert.Equal("v0.9.29-gtech.28", UpdateService.PickApkRelease(doc.RootElement)!.Value.GetProperty("tag_name").GetString());
    }
}

public sealed class LanAdvertiseTests
{
    [Fact]
    public void AdvertiseHostsAcceptPublicDnsAndRejectLoopback()
    {
        Assert.True(Lan.IsAdvertiseHost("203.0.113.10"));
        Assert.True(Lan.IsAdvertiseHost("home.example.com"));
        Assert.True(Lan.IsAdvertiseHost("desk.tail1234.ts.net"));
        Assert.True(Lan.IsAdvertiseHost("vpn2-g-tech.tech"));
        Assert.True(Lan.IsAdvertiseHost("192.168.1.10"));
        Assert.False(Lan.IsAdvertiseHost("127.0.0.1"));
        Assert.False(Lan.IsAdvertiseHost("localhost"));
        Assert.False(Lan.IsAdvertiseHost("169.254.1.1"));
        Assert.False(Lan.IsAdvertiseHost(""));
    }

    [Fact]
    public void IsAllowedSettingsHostAcceptsLoopbackLanAndAdvertiseDns()
    {
        var lan = new LanConfig { Enabled = true, AdvertiseHosts = ["vpn2-g-tech.tech"] };
        Assert.True(Lan.IsAllowedSettingsHost("127.0.0.1", lan));
        Assert.True(Lan.IsAllowedSettingsHost("localhost", lan));
        Assert.True(Lan.IsAllowedSettingsHost("192.168.1.101", lan));
        Assert.True(Lan.IsAllowedSettingsHost("10.0.0.5", lan));
        Assert.True(Lan.IsAllowedSettingsHost("vpn2-g-tech.tech", lan));
        Assert.True(Lan.IsAllowedSettingsHost("home.example.com", lan)); // valid advertise-shaped DNS
        Assert.False(Lan.IsAllowedSettingsHost("169.254.1.1", lan));
        Assert.False(Lan.IsAllowedSettingsHost("", lan));
        Assert.False(Lan.IsAllowedSettingsHost(null, lan));
    }

    [Fact]
    public void NormalizeAdvertiseHostsDedupesAndCaps()
    {
        var list = Lan.NormalizeAdvertiseHosts(["home.example.com", " home.example.com ", "203.0.113.10", "127.0.0.1", "a,b"]);
        Assert.Equal(["home.example.com", "203.0.113.10", "a", "b"], list);
    }

    [Fact]
    public void AdvertisedHostsPutsUserRemoteHostsFirst()
    {
        var lan = new LanConfig
        {
            Enabled = true,
            Port = 1766,
            AdvertiseHosts = ["vpn2-g-tech.tech", "192.168.1.10"],
        };
        var hosts = Lan.AdvertisedHosts(lan);
        Assert.Equal("vpn2-g-tech.tech", hosts[0]);
        Assert.Contains("vpn2-g-tech.tech", hosts);
        Assert.True(hosts.Count <= 8);
    }

    [Fact]
    public void AdvertisedHostsAppendsDefaultPublicWhenReachableAndAdvertiseEmpty()
    {
        Lan.ClearPublicHostCache();
        Lan.ProbePublicHostReachable = (_, _) => true;
        try
        {
            var lan = new LanConfig { Enabled = true, Port = 1766, AdvertiseHosts = [] };
            var hosts = Lan.AdvertisedHosts(lan);
            Assert.Contains(Lan.DefaultPublicHost, hosts);
            // LAN/Tailscale before the auto public host so same-LAN pairing is not delayed.
            var pubIdx = hosts.ToList().FindIndex(h => h.Equals(Lan.DefaultPublicHost, StringComparison.OrdinalIgnoreCase));
            Assert.True(pubIdx >= 0);
            Assert.True(pubIdx == hosts.Count - 1 || pubIdx > 0 || hosts.Count == 1);
            if (hosts.Count > 1)
                Assert.Equal(Lan.DefaultPublicHost, hosts[^1]);
        }
        finally
        {
            Lan.ProbePublicHostReachable = null;
            Lan.ClearPublicHostCache();
        }
    }

    [Fact]
    public void AdvertisedHostsSkipsDefaultPublicWhenUnreachable()
    {
        Lan.ClearPublicHostCache();
        Lan.ProbePublicHostReachable = (_, _) => false;
        try
        {
            var lan = new LanConfig { Enabled = true, Port = 1766, AdvertiseHosts = [] };
            var hosts = Lan.AdvertisedHosts(lan);
            Assert.DoesNotContain(Lan.DefaultPublicHost, hosts);
        }
        finally
        {
            Lan.ProbePublicHostReachable = null;
            Lan.ClearPublicHostCache();
        }
    }

    [Fact]
    public void AdvertisedHostsPrefersUserListOverDefaultPublic()
    {
        Lan.ClearPublicHostCache();
        Lan.ProbePublicHostReachable = (_, _) => true;
        try
        {
            var lan = new LanConfig
            {
                Enabled = true,
                Port = 1766,
                AdvertiseHosts = ["office-vpn.example.com"],
            };
            var hosts = Lan.AdvertisedHosts(lan);
            Assert.Equal("office-vpn.example.com", hosts[0]);
            // User list replaces the auto default; do not also force vpn.g-tech.tech.
            Assert.DoesNotContain(Lan.DefaultPublicHost, hosts);
        }
        finally
        {
            Lan.ProbePublicHostReachable = null;
            Lan.ClearPublicHostCache();
        }
    }

    [Fact]
    public void PreferredPageHostPrefersDnsOverPrivateLan()
    {
        var lan = new LanConfig { AdvertiseHosts = [] };
        var page = Lan.PreferredPageHost(["192.168.1.220", "vpn.g-tech.tech"], lan);
        Assert.Equal("vpn.g-tech.tech", page);
        lan.AdvertiseHosts = ["custom.example.com"];
        Assert.Equal("custom.example.com", Lan.PreferredPageHost(["192.168.1.1", "vpn.g-tech.tech"], lan));
    }

    [Fact]
    public void WifiBindAddressesOmitsLoopbackAndLinkLocal()
    {
        foreach (var ip in Lan.WifiBindAddresses())
        {
            Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, ip.AddressFamily);
            var b = ip.GetAddressBytes();
            Assert.NotEqual(127, b[0]);
            Assert.False(b[0] == 169 && b[1] == 254);
        }
    }

    [Fact]
    public void TryProbeBindAcceptsLoopbackOnEphemeralPort()
    {
        // Bind port 0 to learn a free port, release, then probe that port on loopback.
        int port;
        using (var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp))
        {
            s.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            port = ((System.Net.IPEndPoint)s.LocalEndPoint!).Port;
        }
        Assert.True(Lan.TryProbeBind(System.Net.IPAddress.Loopback, port));
        Assert.False(Lan.TryProbeBind(System.Net.IPAddress.Loopback, 1)); // typically privileged / refused
    }

    [Theory]
    [InlineData(0, 100, 0)]
    [InlineData(50, 100, 50)]
    [InlineData(100, 100, 100)]
    [InlineData(1, 3, 33)]
    public void ProgressPercentMapsBytesTo0Through100(long read, long total, int expected) =>
        Assert.Equal(expected, UpdateService.ProgressPercent(read, total));

    [Fact]
    public void ProgressPercentIsNullWithoutATotal() =>
        Assert.Null(UpdateService.ProgressPercent(10, null));

    [Fact]
    public void InstallAgentFromZipSwapsFilesInPlace()
    {
        var root = Directory.CreateTempSubdirectory("phonebox-zip-upd-").FullName;
        // Match UpdateService's platform exe name (PhoneBoxAgent.exe on Windows).
        var exe = OperatingSystem.IsWindows() ? "PhoneBoxAgent.exe" : "PhoneBoxAgent";
        try
        {
            var install = Path.Combine(root, "app");
            var downloads = Path.Combine(root, "updates");
            Directory.CreateDirectory(install);
            Directory.CreateDirectory(downloads);
            File.WriteAllText(Path.Combine(install, exe), "old");
            File.WriteAllText(Path.Combine(install, "keep.txt"), "stay");

            var staging = Path.Combine(root, "pack");
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(staging, exe), "new");
            File.WriteAllText(Path.Combine(staging, "extra.txt"), "added");
            var zip = Path.Combine(root, "agent.zip");
            System.IO.Compression.ZipFile.CreateFromDirectory(staging, zip);

            var cfgPath = Path.Combine(root, "config.json");
            File.WriteAllText(cfgPath, "{}");
            var cfg = new ConfigStore(cfgPath);
            var adb = new AdbReverse(cfg, NullLogger<AdbReverse>.Instance);
            var svc = new UpdateService(cfg, adb, new NoopLifetime(), NullLogger<UpdateService>.Instance)
            {
                DownloadsDir = downloads,
                InstallDir = install,
            };
            svc.InstallAgentFromZip(zip, "test");

            Assert.Equal("new", File.ReadAllText(Path.Combine(install, exe)));
            Assert.Equal("added", File.ReadAllText(Path.Combine(install, "extra.txt")));
            Assert.Equal("stay", File.ReadAllText(Path.Combine(install, "keep.txt")));
            Assert.True(File.Exists(Path.Combine(install, exe + ".old")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class NoopLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    [Fact]
    public void PersistGeneratedMigratesLegacyLanPortToFixed1766()
    {
        var dir = Directory.CreateTempSubdirectory("phonebox-lan-port-").FullName;
        try
        {
            var path = Path.Combine(dir, "config.json");
            File.WriteAllText(path, """{"lan":{"enabled":true,"port":8766,"token":"phone-tok","webhookToken":"hook-tok"},"updates":{"repo":"G-Tech-marksman/phonebox"}}""");
            var store = new ConfigStore(path);
            Assert.Equal(8766, JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(path), ConfigStore.ReadOpts)!.Lan.Port);
            Assert.Equal(LanConfig.FixedPort, store.Get().Lan.Port);
            store.PersistGenerated();
            var saved = JsonSerializer.Deserialize<AgentConfig>(File.ReadAllText(path), ConfigStore.ReadOpts)!;
            Assert.Equal(LanConfig.FixedPort, saved.Lan.Port);
            Assert.Equal("phone-tok", saved.Lan.Token);
            Assert.True(saved.Lan.Enabled);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
