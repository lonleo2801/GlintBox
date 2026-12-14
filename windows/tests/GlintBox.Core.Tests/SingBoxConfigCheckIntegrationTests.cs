using System.Diagnostics;
using System.Text.Json.Nodes;
using GlintBox.Core.Config;
using GlintBox.Core.Models;

namespace GlintBox.Core.Tests;

public class SingBoxConfigCheckIntegrationTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "GlintBox.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未找到 GlintBox.sln 根目录");
    }

    private static string FindSharedRuleSetsDir()
    {
        var winRoot = FindRepoRoot();
        return Path.Combine(Directory.GetParent(winRoot)!.FullName, "shared", "rulesets");
    }

    private static AppState BuildRichSampleState()
    {
        var usNode = new NodeProfile
        {
            Id = "us_clean",
            Name = "US Clean Landing",
            Protocol = NodeProtocol.Vless,
            Server = "us.example.com",
            Port = 443,
            Uuid = "11111111-2222-3333-4444-555555555555",
            Flow = "xtls-rprx-vision",
            RegionCode = "US",
            Tls = new TlsOptions
            {
                Enabled = true,
                RealityEnabled = true,
                RealityPublicKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                RealityShortId = "abcd",
                ServerName = "www.microsoft.com",
                Fingerprint = "chrome"
            }
        };

        var hkTransit = new NodeProfile
        {
            Id = "hk_transit",
            Name = "HK Transit",
            Protocol = NodeProtocol.Trojan,
            Server = "hk.example.com",
            Port = 443,
            Password = "trojan_password",
            RegionCode = "HK",
            Tls = new TlsOptions { Enabled = true, ServerName = "hk.example.com" },
            Transport = new TransportOptions { Network = "ws", Path = "/ws", Host = "hk.example.com" }
        };

        var jpHy2 = new NodeProfile
        {
            Id = "jp_hy2",
            Name = "JP Hy2",
            Protocol = NodeProtocol.Hysteria2,
            Server = "jp.example.com",
            Port = 8443,
            Password = "hy2_password",
            UpMbps = 50,
            DownMbps = 200,
            ObfsType = "salamander",
            ObfsPassword = "obfs_password",
            Tls = new TlsOptions { Enabled = true, ServerName = "jp.example.com" }
        };

        var tuicNode = new NodeProfile
        {
            Id = "sg_tuic",
            Name = "SG TUIC",
            Protocol = NodeProtocol.Tuic,
            Server = "sg.example.com",
            Port = 443,
            Uuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            Password = "tuic_password",
            Tls = new TlsOptions { Enabled = true, ServerName = "sg.example.com", Alpn = new List<string> { "h3" } }
        };

        var anyTlsNode = new NodeProfile
        {
            Id = "de_anytls",
            Name = "DE AnyTLS",
            Protocol = NodeProtocol.AnyTls,
            Server = "de.example.com",
            Port = 443,
            Password = "anytls_password",
            Tls = new TlsOptions { Enabled = true, ServerName = "de.example.com" }
        };

        var wgNode = new NodeProfile
        {
            Id = "us_wg",
            Name = "US WireGuard",
            Protocol = NodeProtocol.WireGuard,
            Server = "198.51.100.10",
            Port = 51820,
            WireGuard = new WireGuardOptions
            {
                PrivateKey = "yAnz5TF+lXXJte14tji3zlMNq+hd2rYUIgJBgB3fBmk=",
                PeerPublicKey = "xTIBA5rboUvnH4htodjb6e697QjLERt1NAB4mZqp8Dg=",
                LocalAddresses = new List<string> { "10.0.0.2/32" },
                Mtu = 1408
            }
        };

        var ssNode = new NodeProfile
        {
            Id = "tw_ss",
            Name = "TW SS",
            Protocol = NodeProtocol.Shadowsocks,
            Server = "tw.example.com",
            Port = 8388,
            Method = "aes-256-gcm",
            Password = "ss_password"
        };

        var vmessNode = new NodeProfile
        {
            Id = "kr_vmess",
            Name = "KR VMess",
            Protocol = NodeProtocol.Vmess,
            Server = "kr.example.com",
            Port = 443,
            Uuid = "22222222-3333-4444-5555-666666666666",
            Method = "auto",
            Transport = new TransportOptions { Network = "grpc", ServiceName = "gun" },
            Tls = new TlsOptions { Enabled = true, ServerName = "kr.example.com" }
        };

        return new AppState
        {
            ActiveNodeId = hkTransit.Id,
            MixedPort = 17890,
            ClashApiPort = 19090,
            ClashApiSecret = "testsecret",
            Nodes = new List<NodeProfile> { usNode, hkTransit, jpHy2, tuicNode, anyTlsNode, wgNode, ssNode, vmessNode },
            ClaudePreset = new ClaudePresetConfig
            {
                Enabled = true,
                DedicatedNodeId = usNode.Id,
                ChainTransitNodeId = hkTransit.Id,
                ForceRemoteDns = true,
                ForceIpv4 = true,
                BlockQuic = true
            },
            DnsOverride = new DnsOverrideConfig
            {
                Enabled = true,
                DomesticDns = "223.5.5.5",
                RemoteDns = "https://1.1.1.1/dns-query",
                StaticHosts = new Dictionary<string, string> { ["dev.internal"] = "127.0.0.1" }
            },
            CustomRules = new List<CustomRule>
            {
                new() { Order = 1, Name = "App Direct", MatchType = RuleMatchType.ProcessName, Pattern = "WeChat.exe", Action = RuleActionType.Direct },
                new() { Order = 2, Name = "JP GeoIP", MatchType = RuleMatchType.GeoIp, Pattern = "jp", Action = RuleActionType.SpecificNode, TargetNodeId = jpHy2.Id },
                new() { Order = 3, Name = "Ads Reject", MatchType = RuleMatchType.DomainSuffix, Pattern = "doubleclick.net", Action = RuleActionType.Reject }
            }
        };
    }

    private static void AssertSingBoxCheckPasses(string configJson)
    {
        var root = FindRepoRoot();
        var exe = Path.Combine(root, "assets", "core", "sing-box.exe");
        Assert.True(File.Exists(exe), $"缺少 sing-box.exe: {exe}");

        var tmpFile = Path.Combine(Path.GetTempPath(), $"sb_test_{Guid.NewGuid():N}.json");
        File.WriteAllText(tmpFile, configJson);
        try
        {
            var psi = new ProcessStartInfo(exe, $"check -c \"{tmpFile}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(10000);

            var combined = $"{stdout}\n{stderr}".Trim();
            Assert.True(proc.ExitCode == 0, $"sing-box check 失败 (ExitCode={proc.ExitCode}):\n{combined}\n\nCONFIG:\n{configJson}");
            Assert.DoesNotContain("FATAL", combined, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("deprecated", combined, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { File.Delete(tmpFile); } catch { }
        }
    }

    [Fact]
    public void SingBoxCheck_ManagedRule_SystemProxy_WithClaudeChainAndAllProtocols_Passes()
    {
        var rsDir = FindSharedRuleSetsDir();
        var state = BuildRichSampleState();
        state.EnableSystemProxy = true;
        state.EnableTun = false;
        state.RoutingMode = RoutingMode.Rule;

        var gen = new SingBoxConfigGenerator();
        var json = gen.Generate(state, new ConfigGenerationOptions
        {
            RuleSetsDirectory = rsDir,
            CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_cache_{Guid.NewGuid():N}.db")
        });

        Assert.Contains("claudeusercontent.com", json);
        Assert.Contains("claudemcpclient.com", json);
        Assert.Contains("datadoghq.com", json);
        Assert.Contains("browser-intake-us5-datadoghq.com", json);
        Assert.Contains("160.79.104.0/21", json);
        Assert.Contains("statsig.com", json);
        Assert.Contains("sentry.io", json);

        var rootNode = JsonNode.Parse(json)!.AsObject();
        var claudeSel = rootNode["outbounds"]!.AsArray()
            .First(o => o?["tag"]?.GetValue<string>() == "claude")!.AsObject();
        var claudeMembers = claudeSel["outbounds"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Single(claudeMembers);
        Assert.Equal("claude-chain", claudeMembers[0]);

        var stunRule = rootNode["route"]!["rules"]!.AsArray().FirstOrDefault(r =>
            r?["action"]?.GetValue<string>() == "reject" &&
            r?["network"]?.GetValue<string>() == "udp" &&
            r?["port"] is JsonArray arr &&
            arr.Select(x => x!.GetValue<int>()).Contains(3478));
        Assert.NotNull(stunRule);
        Assert.Contains("Claude.exe", stunRule!["process_name"]!.AsArray().Select(x => x!.GetValue<string>()));

        AssertSingBoxCheckPasses(json);
    }

    [Fact]
    public void SingBoxCheck_ManagedRule_Tun_FakeIp_And_RealIp_Pass()
    {
        var rsDir = FindSharedRuleSetsDir();
        var gen = new SingBoxConfigGenerator();

        // TUN + RealIP (Pure TUN with SystemProxy disabled must STILL emit mixed-in for diagnostics!)
        var realIpState = BuildRichSampleState();
        realIpState.EnableSystemProxy = false;
        realIpState.EnableTun = true;
        realIpState.DnsOverride.EnableFakeIpInTun = false;
        realIpState.DnsOverride.Ipv6Strategy = "prefer_ipv4";
        realIpState.Nodes.First(n => n.Protocol == NodeProtocol.Hysteria2).Tls.Fingerprint = "firefox";
        var json1 = gen.Generate(realIpState, new ConfigGenerationOptions
        {
            RuleSetsDirectory = rsDir,
            CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_cache_{Guid.NewGuid():N}.db")
        });
        Assert.Contains("\"mixed-in\"", json1);
        Assert.Contains("\"tun-in\"", json1);
        var root1 = JsonNode.Parse(json1)!.AsObject();
        var tun1 = root1["inbounds"]!.AsArray().First(i => i?["tag"]?.GetValue<string>() == "tun-in")!.AsObject();
        Assert.True(tun1["strict_route"]!.GetValue<bool>());
        Assert.True(tun1["auto_route"]!.GetValue<bool>());
        Assert.Equal(1500, tun1["mtu"]!.GetValue<int>());
        var routeRules1 = root1["route"]!["rules"]!.AsArray();
        var port53Idx = -1;
        var privateIdx = -1;
        for (var i = 0; i < routeRules1.Count; i++)
        {
            var r = routeRules1[i]!.AsObject();
            if (port53Idx < 0 && r["port"]?.GetValue<int>() == 53 && r["action"]?.GetValue<string>() == "hijack-dns")
                port53Idx = i;
            if (privateIdx < 0 && r["ip_is_private"]?.GetValue<bool>() == true)
                privateIdx = i;
        }
        Assert.True(port53Idx >= 0 && privateIdx > port53Idx, $"port 53 hijack ({port53Idx}) must come before ip_is_private ({privateIdx})");
        var addrs1 = tun1["address"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
        Assert.Contains("172.19.0.1/30", addrs1);
        Assert.DoesNotContain("fdfe:dcba:9876::1/126", addrs1);
        var dnsServers1 = root1["dns"]!["servers"]!.AsArray().Select(s => s?["tag"]?.GetValue<string>()).ToList();
        Assert.DoesNotContain("dns-local", dnsServers1);
        var dnsRules1 = root1["dns"]!["rules"]!.AsArray();
        Assert.DoesNotContain(dnsRules1, r => r?["server"]?.GetValue<string>() == "dns-local");
        // Ensure QUIC Hysteria2 does not emit utls fingerprint block
        var hy2Idx = json1.IndexOf("\"type\": \"hysteria2\"", StringComparison.Ordinal);
        var nextOutboundIdx = json1.IndexOf("\"type\": \"tuic\"", hy2Idx, StringComparison.Ordinal);
        var hy2Section = json1[hy2Idx..nextOutboundIdx];
        Assert.DoesNotContain("\"utls\"", hy2Section);
        AssertSingBoxCheckPasses(json1);

        // TUN + ipv4_only + explicit TunStrictRoute=false toggle check
        var ipv4OnlyState = BuildRichSampleState();
        ipv4OnlyState.EnableTun = true;
        ipv4OnlyState.DnsOverride.Ipv6Strategy = "ipv4_only";
        ipv4OnlyState.DnsOverride.TunStrictRoute = false;
        var ipv4Json = gen.Generate(ipv4OnlyState, new ConfigGenerationOptions
        {
            RuleSetsDirectory = rsDir,
            CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_cache_{Guid.NewGuid():N}.db")
        });
        var ipv4Tun = JsonNode.Parse(ipv4Json)!["inbounds"]!.AsArray()
            .First(i => i?["tag"]?.GetValue<string>() == "tun-in")!.AsObject();
        Assert.False(ipv4Tun["strict_route"]!.GetValue<bool>());
        var ipv4TunAddrs = ipv4Tun["address"]!.AsArray()
            .Select(a => a!.GetValue<string>()).ToList();
        Assert.Contains("172.19.0.1/30", ipv4TunAddrs);
        Assert.DoesNotContain("fdfe:dcba:9876::1/126", ipv4TunAddrs);
        AssertSingBoxCheckPasses(ipv4Json);

        // TUN + prefer_ipv6 includes IPv6 TUN address
        var ipv6State = BuildRichSampleState();
        ipv6State.EnableTun = true;
        ipv6State.DnsOverride.Ipv6Strategy = "prefer_ipv6";
        var ipv6Json = gen.Generate(ipv6State, new ConfigGenerationOptions
        {
            RuleSetsDirectory = rsDir,
            CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_cache_{Guid.NewGuid():N}.db")
        });
        var ipv6TunAddrs = JsonNode.Parse(ipv6Json)!["inbounds"]!.AsArray()
            .First(i => i?["tag"]?.GetValue<string>() == "tun-in")!["address"]!.AsArray()
            .Select(a => a!.GetValue<string>()).ToList();
        Assert.Contains("172.19.0.1/30", ipv6TunAddrs);
        Assert.Contains("fdfe:dcba:9876::1/126", ipv6TunAddrs);
        AssertSingBoxCheckPasses(ipv6Json);

        // TUN + FakeIP
        var fakeIpState = BuildRichSampleState();
        fakeIpState.EnableSystemProxy = true;
        fakeIpState.EnableTun = true;
        fakeIpState.DnsOverride.EnableFakeIpInTun = true;
        var json2 = gen.Generate(fakeIpState, new ConfigGenerationOptions
        {
            RuleSetsDirectory = rsDir,
            CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_cache_{Guid.NewGuid():N}.db")
        });
        AssertSingBoxCheckPasses(json2);
    }

    [Fact]
    public void SingBoxCheck_Global_Direct_And_RawOverlay_Pass()
    {
        var rsDir = FindSharedRuleSetsDir();
        var gen = new SingBoxConfigGenerator();

        // Global (verify ip_is_private and Claude rules precede clash_mode=global)
        var gState = BuildRichSampleState();
        gState.RoutingMode = RoutingMode.Global;
        var gJson = gen.Generate(gState, new ConfigGenerationOptions { RuleSetsDirectory = rsDir, CacheDbPath = "c1.db" });
        var gRules = JsonNode.Parse(gJson)!["route"]!["rules"]!.AsArray();
        var privateIdx = -1;
        var claudeIdx = -1;
        var globalIdx = -1;
        for (var i = 0; i < gRules.Count; i++)
        {
            var r = gRules[i]!.AsObject();
            if (privateIdx < 0 && r["ip_is_private"]?.GetValue<bool>() == true) privateIdx = i;
            if (claudeIdx < 0 && r["outbound"]?.GetValue<string>() == "claude") claudeIdx = i;
            if (globalIdx < 0 && r["clash_mode"]?.GetValue<string>() == "global") globalIdx = i;
        }
        Assert.True(privateIdx >= 0 && globalIdx > privateIdx, $"ip_is_private ({privateIdx}) must come before clash_mode=global ({globalIdx})");
        Assert.True(claudeIdx > privateIdx && claudeIdx < globalIdx, $"claude rule ({claudeIdx}) must come after ip_is_private ({privateIdx}) and before clash_mode=global ({globalIdx})");
        AssertSingBoxCheckPasses(gJson);

        // Direct
        var dState = BuildRichSampleState();
        dState.RoutingMode = RoutingMode.Direct;
        AssertSingBoxCheckPasses(gen.Generate(dState, new ConfigGenerationOptions { RuleSetsDirectory = rsDir, CacheDbPath = "c2.db" }));

        // Single-node ephemeral test config
        AssertSingBoxCheckPasses(gen.GenerateSingleNodeTestConfig(gState.Nodes[0], 28001));
        AssertSingBoxCheckPasses(gen.GenerateSingleNodeTestConfig(gState.Nodes.First(n => n.Protocol == NodeProtocol.WireGuard), 28002));

        // Raw JSON overlay
        var rawState = new AppState
        {
            ProfileMode = ConfigProfileMode.RawJson,
            ActiveRawProfileId = "raw1",
            MixedPort = 17895,
            ClashApiPort = 19095,
            ClaudePreset = new ClaudePresetConfig { Enabled = true },
            RawProfiles = new List<RawProfileConfig>
            {
                new()
                {
                    Id = "raw1",
                    Name = "Test Raw",
                    InjectClashApi = true,
                    OverlayInbounds = true,
                    OverlayDns = true,
                    OverlayClaudePreset = true,
                    RawJson = """
                    {
                      "outbounds": [
                        { "type": "socks", "tag": "my-socks", "server": "127.0.0.1", "server_port": 1080 },
                        { "type": "direct", "tag": "direct" }
                      ],
                      "route": {
                        "rules": [ { "action": "sniff" } ],
                        "final": "my-socks"
                      }
                    }
                    """
                }
            }
        };
        AssertSingBoxCheckPasses(gen.Generate(rawState, new ConfigGenerationOptions { RuleSetsDirectory = rsDir, CacheDbPath = "c3.db" }));
    }

    [Fact]
    public void SingBoxCheck_AdvancedDns_And_DisableExpireMutualExclusion_Pass()
    {
        var rsDir = FindSharedRuleSetsDir();
        var gen = new SingBoxConfigGenerator();

        var advState = BuildRichSampleState();
        advState.EnableTun = true;
        advState.DnsOverride = new DnsOverrideConfig
        {
            Enabled = true,
            BootstrapDns = "119.29.29.29",
            DomesticDns = "https://dns.alidns.com/dns-query",
            DomesticDnsType = "https",
            RemoteDns = "https://dns.google/dns-query",
            FinalDnsTarget = "remote",
            QueryTimeoutSeconds = 6,
            ClientSubnet = "223.5.5.0/24",
            SniffTimeoutMs = 300,
            ReverseMapping = true,
            DisableCache = false,
            DisableExpire = false,
            EnableOptimisticCache = true,
            EnableFakeIpInTun = true,
            FakeIpInet4Range = "198.18.0.0/15",
            FakeIpInet6Range = "fc00::/18",
            FakeIpExcludeDomains = new List<string> { "msftconnecttest.com", "qq.com" },
            ForceDomesticDnsDomains = new List<string> { "corp.internal" },
            ForceRemoteDnsDomains = new List<string> { "openai.com" },
            Ipv6Strategy = "prefer_ipv4",
            EnableSniff = true,
            StaticHosts = new Dictionary<string, string> { ["dev.internal"] = "127.0.0.1" }
        };

        var advJson = gen.Generate(advState, new ConfigGenerationOptions
        {
            RuleSetsDirectory = rsDir,
            CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_adv_dns_{Guid.NewGuid():N}.db")
        });

        Assert.DoesNotContain("independent_cache", advJson);
        Assert.Contains("dns-bootstrap", advJson);
        Assert.Contains("\"optimistic\"", advJson);
        Assert.Contains("corp.internal", advJson);
        Assert.Contains("openai.com", advJson);
        Assert.Contains("223.5.5.0/24", advJson);

        // ECS must NEVER sit on root dns or on dns-remote / dns-claude rules; only on domestic dns-cn rules
        var advDns = JsonNode.Parse(advJson)!["dns"]!.AsObject();
        Assert.Null(advDns["client_subnet"]);
        var advDnsRules = advDns["rules"]!.AsArray();
        Assert.DoesNotContain(advDnsRules, r =>
            r?["client_subnet"] is not null &&
            r?["server"]?.GetValue<string>() is "dns-remote" or "dns-claude");
        Assert.Contains(advDnsRules, r =>
            r?["client_subnet"]?.GetValue<string>() == "223.5.5.0/24" &&
            r?["server"]?.GetValue<string>() == "dns-cn");

        AssertSingBoxCheckPasses(advJson);

        // DisableExpire=true must omit optimistic even if EnableOptimisticCache=true in raw state
        advState.DnsOverride.DisableExpire = true;
        advState.DnsOverride.EnableOptimisticCache = true;
        var expireJson = gen.Generate(advState, new ConfigGenerationOptions
        {
            RuleSetsDirectory = rsDir,
            CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_exp_dns_{Guid.NewGuid():N}.db")
        });
        Assert.Contains("\"disable_expire\": true", expireJson);
        Assert.DoesNotContain("\"optimistic\"", expireJson);
        AssertSingBoxCheckPasses(expireJson);
    }

    [Fact]
    public void SingBoxCheck_ClaudeSafeDnsAndRoutingPresets_PassWithZeroLeak()
    {
        var rsDir = FindSharedRuleSetsDir();
        var gen = new SingBoxConfigGenerator();

        var state = BuildRichSampleState();
        state.EnableTun = true;
        state.EnableSystemProxy = true;
        state.DnsOverride.ClientSubnet = "223.5.5.0/24"; // Should be wiped by ApplySafeDnsPreset

        var addedCount = ClaudeSafePresets.ApplySafeRoutingPreset(state);
        Assert.Equal(5, addedCount);
        ClaudeSafePresets.ApplySafeDnsPreset(state.DnsOverride); // Defaults to FakeIP = true

        Assert.True(state.DnsOverride.EnableFakeIpInTun);
        Assert.Null(state.DnsOverride.ClientSubnet);
        Assert.Equal("ipv4_only", state.DnsOverride.Ipv6Strategy);

        var json = gen.Generate(state, new ConfigGenerationOptions
        {
            RuleSetsDirectory = rsDir,
            CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_claude_safe_fakeip_{Guid.NewGuid():N}.db")
        });

        Assert.DoesNotContain("223.5.5.0/24", json);

        var rootObj = JsonNode.Parse(json)!.AsObject();
        var tunInbound = rootObj["inbounds"]!.AsArray().First(i => i?["tag"]?.GetValue<string>() == "tun-in")!.AsObject();
        Assert.True(tunInbound["strict_route"]!.GetValue<bool>());

        var dnsObj = rootObj["dns"]!.AsObject();
        Assert.Null(dnsObj["client_subnet"]);
        Assert.Equal("ipv4_only", dnsObj["strategy"]!.GetValue<string>());

        var bootServer = dnsObj["servers"]!.AsArray().First(s => s?["tag"]?.GetValue<string>() == "dns-bootstrap")!.AsObject();
        Assert.Equal("https", bootServer["type"]!.GetValue<string>());
        Assert.Equal("223.5.5.5", bootServer["server"]!.GetValue<string>());
        Assert.Null(bootServer["domain_resolver"]);

        Assert.DoesNotContain("iplense.cc", state.DnsOverride.ForceRemoteDnsDomains);
        Assert.DoesNotContain("ipleak.net", state.DnsOverride.ForceRemoteDnsDomains);
        Assert.DoesNotContain("browserleaks.com", state.DnsOverride.ForceRemoteDnsDomains);
        Assert.DoesNotContain("dnsleaktest.com", state.DnsOverride.ForceRemoteDnsDomains);
        Assert.Contains("datadoghq.com", state.DnsOverride.ForceRemoteDnsDomains);

        var dnsRules = dnsObj["rules"]!.AsArray();
        var claudeAaaaIdx = -1;
        var claudeFakeIpIdx = -1;
        var claudeDoHFallbackIdx = -1;
        var cnIdx = -1;
        JsonObject? catchAllFakeIpRule = null;

        for (var i = 0; i < dnsRules.Count; i++)
        {
            var r = dnsRules[i]!.AsObject();
            var server = r["server"]?.GetValue<string>();
            var action = r["action"]?.GetValue<string>();
            var hasStripeSuffix = r["domain_suffix"] is JsonArray ds && ds.Select(x => x!.GetValue<string>()).Contains("stripe.com");
            var qTypes = (r["query_type"] as JsonArray)?.Select(x => x!.GetValue<string>()).ToList() ?? new List<string>();

            if (claudeAaaaIdx < 0 && hasStripeSuffix && action == "predefined" && qTypes.Contains("AAAA"))
            {
                claudeAaaaIdx = i;
            }
            if (claudeFakeIpIdx < 0 && hasStripeSuffix && server == "dns-fakeip" && qTypes.SequenceEqual(new[] { "A" }))
            {
                claudeFakeIpIdx = i;
            }
            if (claudeDoHFallbackIdx < 0 && hasStripeSuffix && server == "dns-claude")
            {
                claudeDoHFallbackIdx = i;
            }
            if (cnIdx < 0 && r["rule_set"] is JsonArray rsArr && rsArr.Select(x => x!.GetValue<string>()).Contains("geosite-cn"))
            {
                cnIdx = i;
            }
            if (server == "dns-fakeip" && r["domain_suffix"] is null && r["domain"] is null && r["rule_set"] is null)
            {
                catchAllFakeIpRule = r;
            }
        }

        Assert.True(claudeAaaaIdx >= 0, "Claude AAAA block rule should exist");
        Assert.True(claudeFakeIpIdx > claudeAaaaIdx, $"Claude FakeIP rule ({claudeFakeIpIdx}) must follow Claude AAAA block ({claudeAaaaIdx})");
        Assert.True(claudeDoHFallbackIdx > claudeFakeIpIdx, $"Claude DoH fallback ({claudeDoHFallbackIdx}) must follow Claude FakeIP rule ({claudeFakeIpIdx})");
        Assert.True(cnIdx > claudeFakeIpIdx, $"geosite-cn ({cnIdx}) must follow Claude FakeIP rule ({claudeFakeIpIdx})");
        Assert.NotNull(catchAllFakeIpRule);
        Assert.Equal(new[] { "A" }, catchAllFakeIpRule!["query_type"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Contains(claudeFakeIpIdx >= 0
            ? dnsRules[claudeFakeIpIdx]!["domain_suffix"]!.AsArray().Select(x => x!.GetValue<string>())
            : Enumerable.Empty<string>(), d => d == "browser-intake-us5-datadoghq.com");
        Assert.Contains(dnsRules, r =>
            r?["server"]?.GetValue<string>() == "dns-fakeip" &&
            r?["domain_suffix"] is JsonArray ds &&
            ds.Select(x => x!.GetValue<string>()).Contains("datadoghq.com") &&
            !ds.Select(x => x!.GetValue<string>()).Contains("iplense.cc"));

        var routeRules = rootObj["route"]!["rules"]!.AsArray();
        Assert.Contains(routeRules, r =>
            r?["outbound"]?.GetValue<string>() == "claude" &&
            r?["ip_cidr"] is JsonArray cidrs &&
            cidrs.Select(x => x!.GetValue<string>()).Contains("160.79.104.0/21"));

        AssertSingBoxCheckPasses(json);

        // RealIP compatibility preset (enableFakeIp: false)
        ClaudeSafePresets.ApplySafeDnsPreset(state.DnsOverride, enableFakeIp: false);
        Assert.False(state.DnsOverride.EnableFakeIpInTun);
        var realIpJson = gen.Generate(state, new ConfigGenerationOptions
        {
            RuleSetsDirectory = rsDir,
            CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_claude_safe_realip_{Guid.NewGuid():N}.db")
        });

        Assert.DoesNotContain("dns-fakeip", realIpJson);
        var realDnsRules = JsonNode.Parse(realIpJson)!["dns"]!["rules"]!.AsArray();
        var realClaudeDnsIdx = -1;
        var realRemoteForceDnsIdx = -1;
        for (var i = 0; i < realDnsRules.Count; i++)
        {
            var r = realDnsRules[i]!.AsObject();
            var server = r["server"]?.GetValue<string>();
            if (server == "dns-claude" && r["domain_suffix"] is JsonArray arr && arr.Select(x => x!.GetValue<string>()).Contains("stripe.com"))
            {
                realClaudeDnsIdx = i;
            }
            if (server == "dns-remote" && r["domain_suffix"] is not null)
            {
                realRemoteForceDnsIdx = i;
            }
        }
        Assert.True(realClaudeDnsIdx >= 0);
        Assert.True(realRemoteForceDnsIdx > realClaudeDnsIdx);
        AssertSingBoxCheckPasses(realIpJson);
    }

    [Fact]
    public void SingBoxCheck_GoogleCdnAntiHijack_FakeIpHttpsSvcb_And_FastQuicReject_Pass()
    {
        var rsDir = FindSharedRuleSetsDir();
        var gen = new SingBoxConfigGenerator();

        var state = BuildRichSampleState();
        state.EnableTun = true;
        state.EnableSystemProxy = true;
        ClaudeSafePresets.ApplySafeRoutingPreset(state);
        ClaudeSafePresets.ApplySafeDnsPreset(state.DnsOverride, enableFakeIp: true);
        state.DnsOverride.BlockProxyQuic = true;

        var json = gen.Generate(state, new ConfigGenerationOptions
        {
            RuleSetsDirectory = rsDir,
            CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_google_fix_{Guid.NewGuid():N}.db")
        });

        var rootObj = JsonNode.Parse(json)!.AsObject();
        var dnsRules = rootObj["dns"]!["rules"]!.AsArray();

        static string? GetStr(JsonObject r, string key) =>
            r[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        static int? GetInt(JsonObject r, string key) =>
            r[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

        static bool HasQueryType(JsonObject r, string qt) =>
            r["query_type"] is JsonArray qArr && qArr.OfType<JsonValue>().Any(x => x.TryGetValue<string>(out var s) && s == qt);

        static bool HasDomainSuffix(JsonObject r, string suffix) =>
            r["domain_suffix"] is JsonArray dArr && dArr.OfType<JsonValue>().Any(x => x.TryGetValue<string>(out var s) && s == suffix);

        static bool HasRuleSet(JsonObject r, string tag) =>
            r["rule_set"] is JsonArray rArr && rArr.OfType<JsonValue>().Any(x => x.TryGetValue<string>(out var s) && s == tag);

        var googleFakeIpIdx = -1;
        var googleSuppressIdx = -1;
        var claudeSuppressIdx = -1;
        var catchAllSuppressIdx = -1;
        var catchAllFakeIpIdx = -1;
        var dnsCnIdx = -1;

        for (var i = 0; i < dnsRules.Count; i++)
        {
            var r = dnsRules[i]!.AsObject();
            var server = GetStr(r, "server");
            var action = GetStr(r, "action");

            if (claudeSuppressIdx < 0 && HasDomainSuffix(r, "stripe.com") && action == "predefined" && HasQueryType(r, "HTTPS") && HasQueryType(r, "SVCB"))
                claudeSuppressIdx = i;
            if (googleSuppressIdx < 0 && HasDomainSuffix(r, "gstatic.com") && action == "predefined" && HasQueryType(r, "HTTPS") && HasQueryType(r, "SVCB"))
                googleSuppressIdx = i;
            if (googleFakeIpIdx < 0 && HasDomainSuffix(r, "gstatic.com") && server == "dns-fakeip")
                googleFakeIpIdx = i;
            if (dnsCnIdx < 0 && HasRuleSet(r, "geosite-cn"))
                dnsCnIdx = i;
            if (catchAllSuppressIdx < 0 && action == "predefined" && r["domain_suffix"] is null && r["domain"] is null && r["rule_set"] is null && HasQueryType(r, "HTTPS") && HasQueryType(r, "SVCB"))
                catchAllSuppressIdx = i;
            if (catchAllFakeIpIdx < 0 && server == "dns-fakeip" && r["domain_suffix"] is null && r["domain"] is null && r["rule_set"] is null)
                catchAllFakeIpIdx = i;
        }

        Assert.True(claudeSuppressIdx >= 0, "Claude HTTPS/SVCB predefined NOERROR rule should exist");
        Assert.True(googleSuppressIdx >= 0 && googleFakeIpIdx > googleSuppressIdx, "Google HTTPS/SVCB suppression must precede Google FakeIP");
        Assert.True(dnsCnIdx > googleFakeIpIdx, $"Google CDN FakeIP ({googleFakeIpIdx}) must precede geosite-cn ({dnsCnIdx})");
        Assert.True(catchAllSuppressIdx > dnsCnIdx && catchAllFakeIpIdx > catchAllSuppressIdx, "Catch-all HTTPS/SVCB suppression must precede catch-all FakeIP");

        var routeRules = rootObj["route"]!["rules"]!.AsArray();
        var claudePresetQuicRejectIdx = -1;
        var globalProxyQuicIdx = -1;
        var googleUdp443Idx = -1;
        var globalOverseasUdp443Idx = -1;
        var claudeCustomRuleIdx = -1;
        var routeGoogleProxyIdx = -1;
        var routeCnIdx = -1;
        var routeNotCnIdx = -1;

        for (var i = 0; i < routeRules.Count; i++)
        {
            var r = routeRules[i]!.AsObject();
            var action = GetStr(r, "action");
            if (action == "reject")
            {
                Assert.NotEqual("drop", GetStr(r, "method"));
            }

            if (claudePresetQuicRejectIdx < 0 && action == "reject" && HasDomainSuffix(r, "claude.ai") && GetStr(r, "network") == "udp" && GetInt(r, "port") == 443)
                claudePresetQuicRejectIdx = i;
            if (globalProxyQuicIdx < 0 && action == "reject" && GetStr(r, "protocol") == "quic" && r["rule_set"] is null && r["domain_suffix"] is null)
                globalProxyQuicIdx = i;
            if (googleUdp443Idx < 0 && action == "reject" && HasDomainSuffix(r, "gstatic.com") && HasDomainSuffix(r, "ampproject.org") && GetStr(r, "network") == "udp" && GetInt(r, "port") == 443)
                googleUdp443Idx = i;
            if (globalOverseasUdp443Idx < 0 && action == "reject" && GetStr(r, "network") == "udp" && GetInt(r, "port") == 443 && r["domain_suffix"] is null && r["ip_cidr"] is null && r["clash_mode"] is null)
                globalOverseasUdp443Idx = i;
            if (claudeCustomRuleIdx < 0 && GetStr(r, "outbound") == "claude" && HasDomainSuffix(r, "claude.ai"))
                claudeCustomRuleIdx = i;
            if (routeGoogleProxyIdx < 0 && GetStr(r, "outbound") == "proxy" && HasDomainSuffix(r, "gstatic.com") && HasDomainSuffix(r, "ampproject.org"))
                routeGoogleProxyIdx = i;
            if (routeCnIdx < 0 && GetStr(r, "outbound") == "direct" && HasRuleSet(r, "geosite-cn"))
                routeCnIdx = i;
            if (routeNotCnIdx < 0 && GetStr(r, "outbound") == "proxy" && HasRuleSet(r, "geosite-geolocation-!cn"))
                routeNotCnIdx = i;
        }

        Assert.True(claudePresetQuicRejectIdx >= 0 && globalProxyQuicIdx >= 0 && googleUdp443Idx >= 0 && globalOverseasUdp443Idx >= 0);
        Assert.True(claudePresetQuicRejectIdx < claudeCustomRuleIdx, "Claude QUIC reject must precede Claude custom outbound rule");
        Assert.True(globalProxyQuicIdx < claudeCustomRuleIdx, "Sniffed QUIC protocol reject must precede custom outbound rules");
        Assert.True(googleUdp443Idx < routeGoogleProxyIdx && routeGoogleProxyIdx < routeCnIdx, $"Google UDP/443 reject ({googleUdp443Idx}) -> Google proxy route ({routeGoogleProxyIdx}) must precede geosite-cn ({routeCnIdx})");
        Assert.True(globalOverseasUdp443Idx > routeCnIdx && globalOverseasUdp443Idx < routeNotCnIdx, $"Overseas UDP/443 reject ({globalOverseasUdp443Idx}) must come after geosite-cn ({routeCnIdx}) and before geosite-geolocation-!cn ({routeNotCnIdx}) so direct/CN non-QUIC UDP/443 is preserved");

        AssertSingBoxCheckPasses(json);

        // prefer_ipv4 + TUN FakeIP (IPv4-only TUN) must NOT emit unroutable AAAA FakeIP
        state.DnsOverride.Ipv6Strategy = "prefer_ipv4";
        var preferIpv4Json = gen.Generate(state, new ConfigGenerationOptions
        {
            RuleSetsDirectory = rsDir,
            CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_google_p4_{Guid.NewGuid():N}.db")
        });
        var preferIpv4DnsRules = JsonNode.Parse(preferIpv4Json)!["dns"]!["rules"]!.AsArray();
        var p4CatchAllSuppress = preferIpv4DnsRules.Select(x => x!.AsObject()).FirstOrDefault(r =>
            GetStr(r, "action") == "predefined" && r["domain_suffix"] is null && r["domain"] is null && r["rule_set"] is null);
        var p4CatchAllFakeIp = preferIpv4DnsRules.Select(x => x!.AsObject()).FirstOrDefault(r =>
            GetStr(r, "server") == "dns-fakeip" && r["domain_suffix"] is null && r["domain"] is null && r["rule_set"] is null);
        Assert.NotNull(p4CatchAllSuppress);
        Assert.NotNull(p4CatchAllFakeIp);
        Assert.True(HasQueryType(p4CatchAllSuppress!, "AAAA") && HasQueryType(p4CatchAllSuppress!, "HTTPS") && HasQueryType(p4CatchAllSuppress!, "SVCB"));
        Assert.True(HasQueryType(p4CatchAllFakeIp!, "A"));
        Assert.False(HasQueryType(p4CatchAllFakeIp!, "AAAA"));
        AssertSingBoxCheckPasses(preferIpv4Json);

        // RealIP mode check
        ClaudeSafePresets.ApplySafeDnsPreset(state.DnsOverride, enableFakeIp: false);
        state.DnsOverride.BlockProxyQuic = true;
        var realIpJson = gen.Generate(state, new ConfigGenerationOptions
        {
            RuleSetsDirectory = rsDir,
            CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_google_realip_{Guid.NewGuid():N}.db")
        });
        var realDnsRules = JsonNode.Parse(realIpJson)!["dns"]!["rules"]!.AsArray();
        var realGoogleDnsIdx = -1;
        var realCnDnsIdx = -1;
        for (var i = 0; i < realDnsRules.Count; i++)
        {
            var r = realDnsRules[i]!.AsObject();
            if (realGoogleDnsIdx < 0 && GetStr(r, "server") == "dns-remote" && HasDomainSuffix(r, "gstatic.com"))
                realGoogleDnsIdx = i;
            if (realCnDnsIdx < 0 && GetStr(r, "server") == "dns-cn" && HasRuleSet(r, "geosite-cn"))
                realCnDnsIdx = i;
        }
        Assert.True(realGoogleDnsIdx >= 0 && realCnDnsIdx > realGoogleDnsIdx);
        AssertSingBoxCheckPasses(realIpJson);
    }

    [Fact]
    public void SingBoxCheck_RemoteHostExe_RoutesDirectBeforeProxyOrGlobal()
    {
        var state = BuildRichSampleState();
        state.RoutingMode = RoutingMode.Global;
        var rsDir = FindSharedRuleSetsDir();
        var gen = new SingBoxConfigGenerator();

        var json = gen.Generate(state, new ConfigGenerationOptions
        {
            RuleSetsDirectory = rsDir,
            CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_rh_direct_{Guid.NewGuid():N}.db")
        });

        var routeRules = JsonNode.Parse(json)!["route"]!["rules"]!.AsArray();
        var rhIdx = -1;
        var globalIdx = -1;
        for (var i = 0; i < routeRules.Count; i++)
        {
            var r = routeRules[i]!.AsObject();
            if (rhIdx < 0 &&
                r["outbound"]?.GetValue<string>() == "direct" &&
                r["process_name"] is JsonArray arr &&
                arr.Any(x => x?.GetValue<string>() == "GlintBox.RemoteHost.exe"))
            {
                rhIdx = i;
            }
            if (globalIdx < 0 &&
                r["clash_mode"]?.GetValue<string>() == "global" &&
                r["outbound"]?.GetValue<string>() == "proxy")
            {
                globalIdx = i;
            }
        }

        Assert.True(rhIdx >= 0, "Expected GlintBox.RemoteHost.exe direct rule");
        Assert.True(globalIdx > rhIdx, "Expected GlintBox.RemoteHost.exe direct rule to precede global proxy rule");
        AssertSingBoxCheckPasses(json);
    }
}
