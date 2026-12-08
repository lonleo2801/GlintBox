using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using GlintBox.Core.Config;
using GlintBox.Core.Models;
using GlintBox.Core.Parsers;
using GlintBox.Core.Runtime;
using GlintBox.Core.Windows;

namespace GlintBox.Core.Tests;

public class RuntimeStabilityTests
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

    [Fact]
    public async Task SingBoxProcessManager_StartAndStop_NoOrphanProcess()
    {
        var root = FindRepoRoot();
        var coreExe = Path.Combine(root, "assets", "core", "sing-box.exe");
        Assert.True(File.Exists(coreExe), $"缺少 sing-box.exe: {coreExe}");

        var tempDir = Path.Combine(Path.GetTempPath(), $"sb_proc_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        int? startedPid = null;
        try
        {
            var store = new ConfigStore(tempDir);
            var gen = new SingBoxConfigGenerator();
            using var pm = new SingBoxProcessManager(store, gen);

            var state = new AppState
            {
                CoreExecutablePath = coreExe,
                EnableSystemProxy = false,
                EnableTun = false,
                RoutingMode = RoutingMode.Direct,
                MixedPort = PortConflictChecker.FindFreePort(26100),
                ClashApiPort = PortConflictChecker.FindFreePort(26200)
            };

            var res = await pm.StartOrReloadAsync(state);
            Assert.True(res.Success, res.ErrorMessage);
            Assert.True(pm.IsRunning);
            startedPid = pm.CurrentProcessId;
            Assert.NotNull(startedPid);

            await pm.StopAsync();
            Assert.False(pm.IsRunning);
            Assert.Null(pm.CurrentProcessId);

            // Confirm OS process is truly terminated (no orphaned sing-box left)
            await Task.Delay(150);
            var stillAlive = false;
            try
            {
                using var p = Process.GetProcessById(startedPid.Value);
                stillAlive = !p.HasExited;
            }
            catch (ArgumentException)
            {
                stillAlive = false;
            }
            Assert.False(stillAlive, $"sing-box PID {startedPid} remained running after StopAsync()");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ConfigStore_WriteAtomic_ConcurrentWrites_DoNotThrow()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sb_cfg_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var targetFile = Path.Combine(tempDir, "concurrent-state.json");
            var tasks = Enumerable.Range(0, 20).Select(i => Task.Run(() =>
            {
                ConfigStore.WriteAtomic(targetFile, $"{{\"iteration\": {i}, \"ok\": true}}");
            }));

            await Task.WhenAll(tasks);

            Assert.True(File.Exists(targetFile));
            var content = await File.ReadAllTextAsync(targetFile);
            Assert.Contains("\"ok\": true", content);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task GlintBoxController_ShutdownAsync_IsIdempotentAndDoesNotDeadlock()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sb_ctrl_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new ConfigStore(tempDir);
            using var controller = new GlintBoxController(store);

            var t1 = Task.Run(() => controller.ShutdownAsync());
            var t2 = Task.Run(() => controller.ShutdownAsync());

            var completedInTime = await Task.Run(() => Task.WaitAll(new Task[] { t1, t2 }, TimeSpan.FromSeconds(5)));
            Assert.True(completedInTime, "Concurrent ShutdownAsync deadlocked or exceeded timeout");
            Assert.False(controller.IsConnected);
            Assert.False(controller.KillSwitch.IsActive);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void NetworkInterfaceGuard_Fingerprint_IsDeterministic()
    {
        var fp1 = NetworkInterfaceGuard.CapturePhysicalNetworkFingerprint();
        var fp2 = NetworkInterfaceGuard.CapturePhysicalNetworkFingerprint();
        Assert.NotNull(fp1);
        Assert.Equal(fp1, fp2);
    }

    [Fact]
    public void DiagnosticsService_ParseCloudflareTrace_And_ClassifyIpPurity_Work()
    {
        const string traceSample = """
            fl=1403f93
            h=claude.ai
            ip=203.0.113.10
            colo=SEA
            loc=US
            tls=TLSv1.3
            """;

        var parsed = DiagnosticsService.ParseCloudflareTrace(traceSample);
        Assert.Equal("203.0.113.10", parsed["ip"]);
        Assert.Equal("US", parsed["loc"]);
        Assert.Equal("SEA", parsed["colo"]);

        var residential = DiagnosticsService.ClassifyIpPurity(false, false, "Comcast Cable", "Comcast", "AS7922");
        Assert.False(residential.IsDatacenter);
        Assert.False(residential.IsProxy);
        Assert.Contains("住宅", residential.Label);

        var datacenter = DiagnosticsService.ClassifyIpPurity(true, false, "Google Cloud", "Google LLC", "AS396982");
        Assert.True(datacenter.IsDatacenter);
        Assert.False(datacenter.IsProxy);
        Assert.Contains("机房", datacenter.Label);

        var keywordDc = DiagnosticsService.ClassifyIpPurity(null, null, "Amazon AWS", null, null);
        Assert.True(keywordDc.IsDatacenter);
        Assert.False(keywordDc.IsProxy);
        Assert.Contains("机房", keywordDc.Label);

        var proxy = DiagnosticsService.ClassifyIpPurity(false, true, "Anonymous VPN", "Hosting", "AS12345");
        Assert.True(proxy.IsProxy);
        Assert.Contains("代理", proxy.Label);
    }

    [Fact]
    public void DiagnosticsService_ApplyDetectedRegion_ClearsClaudeUnknownWarning()
    {
        var node = new NodeProfile
        {
            Name = "HYSTERIA-i2za9gibuw",
            RegionCode = "UNKNOWN",
            RegionDisplay = "未识别地区"
        };

        var unknownWarning = RegionDetector.GetClaudeRegionWarning(node.RegionCode, node.Name);
        Assert.False(string.IsNullOrEmpty(unknownWarning));

        var updated = DiagnosticsService.ApplyDetectedRegion(node, "us", "136.87.210.119", "云机房 / 数据中心 IP");
        Assert.True(updated);
        Assert.Equal("US", node.RegionCode);
        Assert.Equal("US · 美国", node.RegionDisplay);
        Assert.Equal("136.87.210.119", node.LastVerifiedExitIp);
        Assert.Null(RegionDetector.GetClaudeRegionWarning(node.RegionCode, node.Name));
    }

    [Fact]
    public void ClaudeSafePresets_ApplyAndRemove_AreIdempotentAndSimulatorMatches()
    {
        var state = new AppState
        {
            ActiveNodeId = "n1",
            RoutingMode = RoutingMode.Global,
            Nodes = new List<NodeProfile>
            {
                new() { Id = "n1", Name = "US Clean", RegionCode = "US", Server = "us.example.com", Port = 443 }
            },
            CustomRules = new List<CustomRule>
            {
                new()
                {
                    Order = 1,
                    Name = "My Custom Rule",
                    MatchType = RuleMatchType.DomainSuffix,
                    Pattern = "example.org",
                    Action = RuleActionType.Proxy
                }
            }
        };

        var count1 = ClaudeSafePresets.ApplySafeRoutingPreset(state);
        var count2 = ClaudeSafePresets.ApplySafeRoutingPreset(state);

        Assert.Equal(5, count1);
        Assert.Equal(5, count2);
        Assert.Equal(RoutingMode.Rule, state.RoutingMode);
        Assert.Equal(6, state.CustomRules.Count);
        Assert.Equal(5, ClaudeSafePresets.CountSafeRoutingPresetRules(state));
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, state.CustomRules.Select(r => r.Order).ToArray());
        Assert.Equal("My Custom Rule", state.CustomRules[5].Name);

        foreach (var domainOrIp in new[]
        {
            "160.79.104.10",
            "claudemcpclient.com",
            "challenges.cloudflare.com",
            "stripe.com",
            "statsig.com",
            "http-intake.logs.us5.datadoghq.com",
            "browser-intake-us5-datadoghq.com"
        })
        {
            var res = RuleSimulator.Evaluate(state, new RuleTestInput { DomainOrIp = domainOrIp });
            Assert.Contains("Claude", res.Action);
            Assert.Contains("dns-claude", res.DnsServer);
        }

        var procRes = RuleSimulator.Evaluate(state, new RuleTestInput { DomainOrIp = "api.other.test", ProcessNameOrPath = "Claude.exe" });
        Assert.Contains("Claude", procRes.Action);
        Assert.Contains("dns-claude", procRes.DnsServer);

        // When TUN + FakeIP preset is active, RuleSimulator reports dns-fakeip
        state.EnableTun = true;
        ClaudeSafePresets.ApplySafeDnsPreset(state.DnsOverride);
        Assert.True(state.DnsOverride.EnableFakeIpInTun);
        foreach (var fakeIpDomain in new[]
        {
            "claude.ai",
            "stripe.com",
            "http-intake.logs.us5.datadoghq.com",
            "browser-intake-us5-datadoghq.com"
        })
        {
            var fakeRes = RuleSimulator.Evaluate(state, new RuleTestInput { DomainOrIp = fakeIpDomain });
            Assert.Contains("dns-fakeip", fakeRes.DnsServer);
        }

        // Disabling TUN falls back cleanly to dns-claude RealIP
        state.EnableTun = false;
        var noTunRes = RuleSimulator.Evaluate(state, new RuleTestInput { DomainOrIp = "claude.ai" });
        Assert.Contains("dns-claude", noTunRes.DnsServer);

        var removed = ClaudeSafePresets.RemoveSafeRoutingPresetRules(state);
        Assert.Equal(5, removed);
        Assert.Single(state.CustomRules);
        Assert.Equal("My Custom Rule", state.CustomRules[0].Name);
        Assert.Equal(1, state.CustomRules[0].Order);
        Assert.Equal(0, ClaudeSafePresets.CountSafeRoutingPresetRules(state));
    }

    [Fact]
    public void ClaudeSafePresets_ApplySafeKillSwitchPreset_And_TryParseIpOrCidr_Work()
    {
        var ks = new KillSwitchConfig
        {
            Enabled = false,
            Scope = KillSwitchScope.Global,
            AllowLan = false,
            AllowDhcp = false,
            ProtectedDomains = new List<string> { "custom-keep.example.com" },
            ProtectedAppPaths = new List<string> { @"C:\Custom\App.exe" }
        };

        var c1 = ClaudeSafePresets.ApplySafeKillSwitchPreset(
            ks,
            detectedClaudeAppPaths: new[] { @"C:\Users\Test\AppData\Local\AnthropicClaude\claude.exe" },
            extraClaudeDomains: new[] { "extra-claude.example.com" });
        var c2 = ClaudeSafePresets.ApplySafeKillSwitchPreset(
            ks,
            detectedClaudeAppPaths: new[] { @"C:\Users\Test\AppData\Local\AnthropicClaude\claude.exe" },
            extraClaudeDomains: new[] { "extra-claude.example.com" });

        Assert.Equal(c1, c2);
        Assert.True(ks.Enabled);
        Assert.Equal(KillSwitchScope.SpecificDomainsOrClaude, ks.Scope);
        Assert.True(ks.AllowLan);
        Assert.True(ks.AllowDhcp);

        foreach (var expected in new[]
        {
            "custom-keep.example.com",
            "extra-claude.example.com",
            "160.79.104.0/21",
            "2607:6bc0::/32",
            "claude.ai",
            "anthropic.com",
            "claudemcpclient.com",
            "browser-intake-us5-datadoghq.com",
            "datadoghq.com",
            "statsig.com",
            "stripe.com",
            "challenges.cloudflare.com"
        })
        {
            Assert.Contains(expected, ks.ProtectedDomains, StringComparer.OrdinalIgnoreCase);
        }

        Assert.Equal(2, ks.ProtectedAppPaths.Count);
        Assert.Contains(@"C:\Custom\App.exe", ks.ProtectedAppPaths);
        Assert.Contains(@"C:\Users\Test\AppData\Local\AnthropicClaude\claude.exe", ks.ProtectedAppPaths);

        Assert.True(GlintBoxController.TryParseIpOrCidr("160.79.104.0/21", out var v4Ip, out var v4Prefix));
        Assert.Equal(IPAddress.Parse("160.79.104.0"), v4Ip);
        Assert.Equal((byte)21, v4Prefix);

        Assert.True(GlintBoxController.TryParseIpOrCidr("2607:6bc0::/32", out var v6Ip, out var v6Prefix));
        Assert.Equal(IPAddress.Parse("2607:6bc0::"), v6Ip);
        Assert.Equal((byte)32, v6Prefix);

        Assert.True(GlintBoxController.TryParseIpOrCidr("1.1.1.1", out var bareIp, out var barePrefix));
        Assert.Equal(IPAddress.Parse("1.1.1.1"), bareIp);
        Assert.Equal((byte)32, barePrefix);

        Assert.False(GlintBoxController.TryParseIpOrCidr("claude.ai", out _, out _));
        Assert.False(GlintBoxController.TryParseIpOrCidr("160.79.104.0/33", out _, out _));
    }

    [Fact]
    public void ClaudeSafePresets_StatusChecksAndDnsReset_WorkCorrectly()
    {
        var dns = new DnsOverrideConfig
        {
            ForceRemoteDnsDomains = new List<string>
            {
                "my-custom-remote.example.com",
                "iplense.cc",
                "ipleak.net",
                "browserleaks.com",
                "dnsleaktest.com"
            },
            StaticHosts = new Dictionary<string, string> { ["dev.internal"] = "127.0.0.1" }
        };

        Assert.False(ClaudeSafePresets.IsSafeDnsPresetActive(dns));

        ClaudeSafePresets.ApplySafeDnsPreset(dns, enableFakeIp: true);
        Assert.True(ClaudeSafePresets.IsSafeDnsPresetActive(dns));
        Assert.Contains("my-custom-remote.example.com", dns.ForceRemoteDnsDomains, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("iplense.cc", dns.ForceRemoteDnsDomains, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("ipleak.net", dns.ForceRemoteDnsDomains, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("browserleaks.com", dns.ForceRemoteDnsDomains, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("dnsleaktest.com", dns.ForceRemoteDnsDomains, StringComparer.OrdinalIgnoreCase);

        ClaudeSafePresets.ResetSafeDnsPreset(dns);
        Assert.False(ClaudeSafePresets.IsSafeDnsPresetActive(dns));
        Assert.Equal("223.5.5.5", dns.BootstrapDns);
        Assert.Equal("udp", dns.DomesticDnsType);
        Assert.Equal("223.5.5.5", dns.DomesticDns);
        Assert.Equal("https://1.1.1.1/dns-query", dns.RemoteDns);
        Assert.Equal("remote", dns.FinalDnsTarget);
        Assert.Equal("prefer_ipv4", dns.Ipv6Strategy);
        Assert.Equal(5, dns.QueryTimeoutSeconds);
        Assert.False(dns.EnableOptimisticCache);
        Assert.False(dns.EnableFakeIpInTun);
        Assert.Contains("my-custom-remote.example.com", dns.ForceRemoteDnsDomains, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("claude.ai", dns.ForceRemoteDnsDomains, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("browser-intake-us5-datadoghq.com", dns.ForceRemoteDnsDomains, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("127.0.0.1", dns.StaticHosts["dev.internal"]);

        var ks = new KillSwitchConfig();
        Assert.False(ClaudeSafePresets.IsSafeKillSwitchPresetActive(ks));

        ClaudeSafePresets.ApplySafeKillSwitchPreset(ks);
        Assert.True(ClaudeSafePresets.IsSafeKillSwitchPresetActive(ks));

        ks.Enabled = false;
        Assert.False(ClaudeSafePresets.IsSafeKillSwitchPresetActive(ks));
    }

    [Fact]
    public void DiagnosticsService_SpeedTestHelpersAndConfigMigration_WorkCorrectly()
    {
        // Steady-state throughput excludes warm-up bytes cleanly
        var steadyBytes = 50L * 1024 * 1024;
        var steadyMbps = DiagnosticsService.ComputeThroughputMBps(
            totalBytes: 55L * 1024 * 1024,
            totalElapsedSec: 6.5,
            steadyBytes: steadyBytes,
            steadyStartSec: 1.5);
        Assert.Equal(10.0, steadyMbps);

        // Fallback when total run ends before steady window
        var fallbackMbps = DiagnosticsService.ComputeThroughputMBps(
            totalBytes: 10L * 1024 * 1024,
            totalElapsedSec: 1.0,
            steadyBytes: 0,
            steadyStartSec: -1.0);
        Assert.Equal(10.0, fallbackMbps);

        Assert.Equal(0.0, DiagnosticsService.ComputeThroughputMBps(0, 2.0, 0, -1.0));

        // fast.com HTML / JS / API JSON extraction
        const string sampleHtml = """<html><head></head><body><script src="/app-1234abcd.js"></script></body></html>""";
        var scriptPath = DiagnosticsService.TryExtractFastComScriptPath(sampleHtml);
        Assert.Equal("/app-1234abcd.js", scriptPath);

        const string sampleJs = """var e={endpoint:"https://api.fast.com",token:"YXNkZmFzZGxmbnNkYWZoYXNkZmhrYWxm"};""";
        var token = DiagnosticsService.TryExtractFastComToken(sampleJs);
        Assert.Equal("YXNkZmFzZGxmbnNkYWZoYXNkZmhrYWxm", token);

        const string sampleJson = """
        {
          "targets": [
            { "url": "https://ipv4-c001-lax001-ix.1.oca.nflxvideo.net/speedtest/range/0-26214400" },
            { "url": "https://ipv4-c002-lax001-ix.1.oca.nflxvideo.net/speedtest/range/0-26214400" },
            { "url": "not-a-valid-url" }
          ]
        }
        """;
        var targets = DiagnosticsService.ParseFastComTargetUrls(sampleJson);
        Assert.Equal(2, targets.Count);
        Assert.Contains("ipv4-c001-lax001-ix", targets[0]);

        // Legacy 10MB Cloudflare default migrates to fast.com; custom URL stays intact
        var tempDir = Path.Combine(Path.GetTempPath(), $"sb_cfg_test_{Guid.NewGuid():N}");
        try
        {
            var store = new ConfigStore(tempDir);
            var legacy = new AppState { SpeedTestUrl = "https://speed.cloudflare.com/__down?bytes=10485760" };
            store.SaveState(legacy);
            var migrated = store.LoadState();
            Assert.Equal("https://fast.com/", migrated.SpeedTestUrl);

            var custom = new AppState { SpeedTestUrl = "https://custom.example.com/100mb.bin" };
            store.SaveState(custom);
            var kept = store.LoadState();
            Assert.Equal("https://custom.example.com/100mb.bin", kept.SpeedTestUrl);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ProcessInspector_FindClaudeExecutablesInDirectory_FindsMsixAndIgnoresHelpers()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sb_msix_test_{Guid.NewGuid():N}");
        try
        {
            var appDir = Path.Combine(tempRoot, "app");
            var resDir = Path.Combine(appDir, "resources");
            Directory.CreateDirectory(resDir);

            var mainExe = Path.Combine(appDir, "claude.exe");
            var coworkExe = Path.Combine(resDir, "cowork-svc.exe");
            File.WriteAllText(mainExe, string.Empty);
            File.WriteAllText(coworkExe, string.Empty);
            File.WriteAllText(Path.Combine(resDir, "claude-make-data-folder.exe"), string.Empty);
            File.WriteAllText(Path.Combine(resDir, "claude-ssh-proxy.exe"), string.Empty);

            var detected = ProcessInspector.FindClaudeExecutablesInDirectory(tempRoot).ToList();
            Assert.Equal(2, detected.Count);
            Assert.Contains(mainExe, detected, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(coworkExe, detected, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ProcessInspector_FindClaudeCliExecutablesRecursive_FindsNestedCliAndExtensionBinaries()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"sb_cli_test_{Guid.NewGuid():N}");
        try
        {
            var claudeDataCliDir = Path.Combine(tempRoot, "Claude-Data", "claude_pzs8sxrjxfjjc", "claude-code", "2.1.335", "abc123");
            var ideExtNativeDir = Path.Combine(tempRoot, "extensions", "anthropic.claude-code-1.0.0", "resources", "native-binary");
            var cacheDir = Path.Combine(tempRoot, "Claude-Data", "Cache");
            Directory.CreateDirectory(claudeDataCliDir);
            Directory.CreateDirectory(ideExtNativeDir);
            Directory.CreateDirectory(cacheDir);

            var cliExe = Path.Combine(claudeDataCliDir, "claude.exe");
            var extExe = Path.Combine(ideExtNativeDir, "claude.exe");
            File.WriteAllText(cliExe, string.Empty);
            File.WriteAllText(extExe, string.Empty);
            File.WriteAllText(Path.Combine(claudeDataCliDir, "claude-make-data-folder.exe"), string.Empty);
            File.WriteAllText(Path.Combine(cacheDir, "claude.exe"), string.Empty);

            var claudeDataFound = ProcessInspector.FindClaudeCliExecutablesRecursive(
                Path.Combine(tempRoot, "Claude-Data"), maxDepth: 5).ToList();
            Assert.Single(claudeDataFound);
            Assert.Equal(cliExe, claudeDataFound[0], StringComparer.OrdinalIgnoreCase);

            var extFound = ProcessInspector.FindClaudeCliExecutablesRecursive(
                Path.Combine(tempRoot, "extensions", "anthropic.claude-code-1.0.0"), maxDepth: 4).ToList();
            Assert.Single(extFound);
            Assert.Equal(extExe, extFound[0], StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task KillSwitch_ActivatesBeforeConnect_SurvivesManualDisconnect_And_DisablesOnShutdown()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sb_ks_lifecycle_{Guid.NewGuid():N}");
        var notepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");
        try
        {
            var store = new ConfigStore(tempDir);
            using var controller = new GlintBoxController(store);
            controller.State.KillSwitch = new KillSwitchConfig
            {
                Enabled = true,
                Scope = KillSwitchScope.SpecificApps,
                ProtectedAppPaths = new List<string> { notepad }
            };
            controller.SaveState();

            // 1. Before VPN is connected (fresh app launch with KillSwitch enabled)
            await controller.ApplyKillSwitchPolicyAsync();
            Assert.True(controller.KillSwitch.IsActive, $"WFP 启动激活失败: {controller.KillSwitch.LastError}");

            // 2. Manual disconnect while KillSwitch switch remains ON -> must stay active
            await controller.DisconnectAsync();
            Assert.True(controller.State.KillSwitch.Enabled);
            Assert.True(controller.KillSwitch.IsActive);

            // 3. Full application shutdown -> must unlock cleanly
            await controller.ShutdownAsync();
            Assert.False(controller.KillSwitch.IsActive);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SubscriptionProfile_RenamePersistsAcrossReload()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sb_sub_rename_{Guid.NewGuid():N}");
        try
        {
            var store = new ConfigStore(tempDir);
            var sub = new SubscriptionProfile
            {
                Name = "初始机场名称",
                Url = "https://sub.example.com/test"
            };
            var state = new AppState
            {
                Subscriptions = new List<SubscriptionProfile> { sub }
            };
            store.SaveState(state);

            var loaded = store.LoadState();
            Assert.Single(loaded.Subscriptions);
            loaded.Subscriptions[0].Name = "新自定义订阅名";
            store.SaveState(loaded);

            var reloaded = store.LoadState();
            Assert.Single(reloaded.Subscriptions);
            Assert.Equal("新自定义订阅名", reloaded.Subscriptions[0].Name);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AppUpdaterService_VersionComparison_And_ReleaseParsing_Work()
    {
        Assert.Equal("1.0.1", AppUpdaterService.NormalizeVersion("v1.0.1+abc123"));
        Assert.Equal("2.0.0", AppUpdaterService.NormalizeVersion("V2.0.0"));

        Assert.True(AppUpdaterService.IsNewerVersion("1.0.0", "v1.0.1"));
        Assert.False(AppUpdaterService.IsNewerVersion("1.0.0", "v1.0.0"));
        Assert.False(AppUpdaterService.IsNewerVersion("1.2.0", "v1.1.9"));
        Assert.True(AppUpdaterService.IsNewerVersion("1.0.0-beta.1", "v1.0.0"));
        Assert.False(AppUpdaterService.IsNewerVersion("1.0.0", "v1.0.0-rc.1"));

        const string draftJson = """
            {
              "tag_name": "v9.9.9",
              "draft": true,
              "assets": []
            }
            """;
        Assert.Null(AppUpdaterService.ParseReleaseJson(draftJson, "1.0.0"));

        const string releaseJson = """
            {
              "tag_name": "v1.0.1",
              "name": "GlintBox v1.0.1",
              "body": "## What's New\n- Auto update support",
              "html_url": "https://github.com/lonleo2801/GlintBox/releases/tag/v1.0.1",
              "published_at": "2026-12-06T12:00:00Z",
              "draft": false,
              "assets": [
                {
                  "name": "OtherTool.exe",
                  "browser_download_url": "https://example.com/OtherTool.exe",
                  "size": 12345
                },
                {
                  "name": "GlintBox-Setup-1.0.1-win-x64.exe",
                  "browser_download_url": "https://example.com/GlintBox-Setup-1.0.1-win-x64.exe",
                  "size": 52428800,
                  "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
                },
                {
                  "name": "SHA256SUMS.txt",
                  "browser_download_url": "https://example.com/SHA256SUMS.txt",
                  "size": 256
                }
              ]
            }
            """;

        var info = AppUpdaterService.ParseReleaseJson(releaseJson, "1.0.0");
        Assert.NotNull(info);
        Assert.Equal("v1.0.1", info!.TagName);
        Assert.Equal("1.0.1", info.Version);
        Assert.Equal("GlintBox-Setup-1.0.1-win-x64.exe", info.AssetName);
        Assert.Equal("https://example.com/GlintBox-Setup-1.0.1-win-x64.exe", info.DownloadUrl);
        Assert.Equal("https://example.com/SHA256SUMS.txt", info.Sha256SumsUrl);
        Assert.Equal("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF", info.ExpectedSha256);
    }

    [Fact]
    public void AppUpdaterService_ParseSha256FromChecksums_Works()
    {
        const string checksums = """
            aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa *OtherFile.exe
            0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  output\GlintBox-Setup-1.0.1-win-x64.exe
            """;

        var matched = AppUpdaterService.ParseSha256FromChecksums(checksums, "GlintBox-Setup-1.0.1-win-x64.exe");
        Assert.Equal("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF", matched);

        Assert.Null(AppUpdaterService.ParseSha256FromChecksums(checksums, "MissingFile.exe"));
    }

    [Fact]
    public void AppUpdaterService_ExtractPlatformReleaseNotes_FiltersByPlatform()
    {
        const string multiPlatformNotes = """
            # GlintBox v1.1.1 (Windows + Android)

            ## Windows
            ### 交互优化
            - 仅展示 Windows 端更新内容

            ## Android
            - 修复免 Root 国产手机连接问题
            - 优化系统返回键逻辑
            """;

        var winNotes = AppUpdaterService.ExtractPlatformReleaseNotes(multiPlatformNotes, "windows");
        Assert.Contains("仅展示 Windows 端更新内容", winNotes);
        Assert.Contains("### 交互优化", winNotes);
        Assert.DoesNotContain("国产手机", winNotes);
        Assert.DoesNotContain("返回键", winNotes);

        var androidNotes = AppUpdaterService.ExtractPlatformReleaseNotes(multiPlatformNotes, "android");
        Assert.Contains("修复免 Root 国产手机连接问题", androidNotes);
        Assert.DoesNotContain("Windows 端更新内容", androidNotes);

        const string androidOnlyNotes = """
            ## Android
            - 仅安卓端更新
            """;
        Assert.Equal(string.Empty, AppUpdaterService.ExtractPlatformReleaseNotes(androidOnlyNotes, "windows"));

        const string legacyNotes = """
            ## 更新内容
            - 旧版通用格式说明
            """;
        Assert.Equal(legacyNotes.Trim(), AppUpdaterService.ExtractPlatformReleaseNotes(legacyNotes, "windows"));
    }

    [Fact]
    public void SubscriptionNodeMerger_NoChanges_ReusesIds_PreservesCache_AndSkipsReload()
    {
        var old1 = new NodeProfile
        {
            Id = "old_us_1",
            SubscriptionId = "sub_1",
            Name = "US-01",
            Protocol = NodeProtocol.Vless,
            Server = "us1.example.com",
            Port = 443,
            Uuid = "11111111-1111-1111-1111-111111111111",
            IsStarred = true,
            RegionCode = "US",
            RegionDisplay = "美国",
            LastLatencyMs = 88,
            LastSpeedMbps = 42.5,
            Tls = new TlsOptions { Enabled = true, ServerName = "us1.example.com", Alpn = new List<string> { "h2" } }
        };
        var old2 = new NodeProfile
        {
            Id = "old_jp_2",
            SubscriptionId = "sub_1",
            Name = "JP-01",
            Protocol = NodeProtocol.Trojan,
            Server = "jp1.example.com",
            Port = 443,
            Password = "secret",
            RegionCode = "JP",
            RegionDisplay = "日本",
            LastLatencyMs = 54
        };

        var state = new AppState
        {
            ActiveNodeId = "old_jp_2",
            Nodes = new List<NodeProfile> { old1, old2 }
        };

        var fetched = new List<NodeProfile>
        {
            new()
            {
                Id = "fresh_rand_1",
                Name = "US-01",
                Protocol = NodeProtocol.Vless,
                Server = "US1.EXAMPLE.COM",
                Port = 443,
                Uuid = "11111111-1111-1111-1111-111111111111",
                Tls = new TlsOptions { Enabled = true, ServerName = "us1.example.com", Alpn = new List<string> { "h2" } }
            },
            new()
            {
                Id = "fresh_rand_2",
                Name = "JP-01",
                Protocol = NodeProtocol.Trojan,
                Server = "jp1.example.com",
                Port = 443,
                Password = "secret"
            }
        };

        var merge = SubscriptionNodeMerger.MergeSubscriptionNodes(state, "sub_1", fetched);

        Assert.False(merge.HasSubstantiveChanges);
        Assert.Equal(0, merge.AddedCount);
        Assert.Equal(0, merge.RemovedCount);
        Assert.Equal(0, merge.UpdatedCount);
        Assert.False(merge.ActiveNodeReplaced);
        Assert.Equal("old_jp_2", state.ActiveNodeId);
        Assert.Equal(2, state.Nodes.Count);
        Assert.Equal("old_us_1", state.Nodes[0].Id);
        Assert.True(state.Nodes[0].IsStarred);
        Assert.Equal("US", state.Nodes[0].RegionCode);
        Assert.Equal("美国", state.Nodes[0].RegionDisplay);
        Assert.Equal(88, state.Nodes[0].LastLatencyMs);
        Assert.Equal(42.5, state.Nodes[0].LastSpeedMbps);
        Assert.Equal("old_jp_2", state.Nodes[1].Id);
    }

    [Fact]
    public void SubscriptionNodeMerger_WithChanges_PreservesActiveAndClaudeAndRuleBindings()
    {
        var manualNode = new NodeProfile
        {
            Id = "manual_1",
            Name = "Manual HK",
            Protocol = NodeProtocol.Socks5,
            Server = "127.0.0.1",
            Port = 1080
        };
        var n1 = new NodeProfile
        {
            Id = "sub_n1",
            SubscriptionId = "sub_1",
            Name = "US-1",
            Protocol = NodeProtocol.Vless,
            Server = "us1.example.com",
            Port = 443,
            Uuid = "aaa",
            RegionCode = "US",
            LastLatencyMs = 120
        };
        var n2 = new NodeProfile
        {
            Id = "sub_n2",
            SubscriptionId = "sub_1",
            Name = "US-2",
            Protocol = NodeProtocol.Hysteria2,
            Server = "us2.example.com",
            Port = 8443,
            Password = "old_pw",
            RegionCode = "US",
            LastLatencyMs = 75
        };
        var n3Removed = new NodeProfile
        {
            Id = "sub_n3",
            SubscriptionId = "sub_1",
            Name = "SG-Old",
            Protocol = NodeProtocol.Trojan,
            Server = "sg-old.example.com",
            Port = 443,
            Password = "pw3",
            RegionCode = "SG"
        };

        var state = new AppState
        {
            ActiveNodeId = "sub_n2",
            ClaudePreset = new ClaudePresetConfig
            {
                Enabled = true,
                DedicatedNodeId = "sub_n1",
                ChainTransitNodeId = "manual_1"
            },
            CustomRules = new List<CustomRule>
            {
                new() { Name = "Pin US2", Action = RuleActionType.SpecificNode, TargetNodeId = "sub_n2" }
            },
            Nodes = new List<NodeProfile> { manualNode, n1, n2, n3Removed }
        };

        var fetched = new List<NodeProfile>
        {
            new()
            {
                Id = "tmp_1",
                Name = "US-1",
                Protocol = NodeProtocol.Vless,
                Server = "us1.example.com",
                Port = 443,
                Uuid = "aaa"
            },
            new()
            {
                Id = "tmp_2",
                Name = "US-2",
                Protocol = NodeProtocol.Hysteria2,
                Server = "us2.example.com",
                Port = 8443,
                Password = "new_pw"
            },
            new()
            {
                Id = "tmp_added",
                Name = "JP-New",
                Protocol = NodeProtocol.Trojan,
                Server = "jp-new.example.com",
                Port = 443,
                Password = "pw4",
                RegionCode = "JP"
            }
        };

        var merge = SubscriptionNodeMerger.MergeSubscriptionNodes(state, "sub_1", fetched);

        Assert.True(merge.HasSubstantiveChanges);
        Assert.Equal(1, merge.AddedCount);
        Assert.Equal(1, merge.RemovedCount);
        Assert.Equal(1, merge.UpdatedCount);
        Assert.False(merge.ActiveNodeReplaced);
        Assert.Equal("sub_n2", state.ActiveNodeId);
        Assert.Equal("sub_n1", state.ClaudePreset.DedicatedNodeId);
        Assert.Equal("manual_1", state.ClaudePreset.ChainTransitNodeId);
        Assert.Equal("sub_n2", state.CustomRules[0].TargetNodeId);

        // Now test fallback when the active node itself is removed from the subscription
        var fetchedWithoutActive = new List<NodeProfile>
        {
            new()
            {
                Id = "tmp_us1",
                Name = "US-1",
                Protocol = NodeProtocol.Vless,
                Server = "us1.example.com",
                Port = 443,
                Uuid = "aaa"
            },
            new()
            {
                Id = "tmp_jp_new",
                Name = "JP-New",
                Protocol = NodeProtocol.Trojan,
                Server = "jp-new.example.com",
                Port = 443,
                Password = "pw4",
                RegionCode = "JP"
            }
        };

        var removeActiveMerge = SubscriptionNodeMerger.MergeSubscriptionNodes(state, "sub_1", fetchedWithoutActive);
        Assert.True(removeActiveMerge.ActiveNodeReplaced);
        Assert.Equal("sub_n1", state.ActiveNodeId);
    }

    [Fact]
    public void SingBoxProcessManager_StripAnsiEscapeCodes_RemovesColorSequences()
    {
        const string colored = "\x1B[31mERROR\x1B[0m [\x1B[38;5;108m123456\x1B[0m] connection failed";
        Assert.Equal("ERROR [123456] connection failed", SingBoxProcessManager.StripAnsiEscapeCodes(colored));
        Assert.Equal("plain log message", SingBoxProcessManager.StripAnsiEscapeCodes("plain log message"));
        Assert.Equal(string.Empty, SingBoxProcessManager.StripAnsiEscapeCodes(null));
    }

    [Fact]
    public void NetworkInterfaceGuard_IsVirtualOrTunAdapter_FiltersBluetoothPan()
    {
        Assert.True(NetworkInterfaceGuard.IsVirtualOrTunAdapter(
            "蓝牙网络连接",
            "Bluetooth Device (Personal Area Network)",
            NetworkInterfaceType.Ethernet));

        Assert.True(NetworkInterfaceGuard.IsVirtualOrTunAdapter(
            "Bluetooth Network Connection",
            "Bluetooth Personal Area Network",
            NetworkInterfaceType.Ethernet));

        Assert.False(NetworkInterfaceGuard.IsVirtualOrTunAdapter(
            "WLAN",
            "Intel(R) Wi-Fi 6E AX211 160MHz",
            NetworkInterfaceType.Wireless80211));
    }

    [Fact]
    public void GlintBoxController_ShouldSyncClaudeGroupWithMainNode_RespectsDedicatedNode()
    {
        var n1 = new NodeProfile { Id = "n1", Name = "Main" };
        var n2 = new NodeProfile { Id = "n2", Name = "Claude" };

        var followState = new AppState
        {
            Nodes = new List<NodeProfile> { n1, n2 },
            ActiveNodeId = "n1",
            ClaudePreset = new ClaudePresetConfig { Enabled = true, DedicatedNodeId = null }
        };
        Assert.True(GlintBoxController.ShouldSyncClaudeGroupWithMainNode(followState));

        var missingDedicatedState = new AppState
        {
            Nodes = new List<NodeProfile> { n1 },
            ActiveNodeId = "n1",
            ClaudePreset = new ClaudePresetConfig { Enabled = true, DedicatedNodeId = "deleted_id" }
        };
        Assert.True(GlintBoxController.ShouldSyncClaudeGroupWithMainNode(missingDedicatedState));

        var dedicatedState = new AppState
        {
            Nodes = new List<NodeProfile> { n1, n2 },
            ActiveNodeId = "n1",
            ClaudePreset = new ClaudePresetConfig { Enabled = true, DedicatedNodeId = "n2" }
        };
        Assert.False(GlintBoxController.ShouldSyncClaudeGroupWithMainNode(dedicatedState));

        var disabledState = new AppState
        {
            Nodes = new List<NodeProfile> { n1 },
            ActiveNodeId = "n1",
            ClaudePreset = new ClaudePresetConfig { Enabled = false, DedicatedNodeId = null }
        };
        Assert.False(GlintBoxController.ShouldSyncClaudeGroupWithMainNode(disabledState));
    }

    [Fact]
    public void WfpKillSwitchManager_ConcurrentDynamicSessions_DoNotCollide()
    {
        var notepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");
        var cfg = new KillSwitchConfig
        {
            Enabled = true,
            Scope = KillSwitchScope.SpecificApps,
            ProtectedAppPaths = new List<string> { notepad }
        };

        using var wfp1 = new WfpKillSwitchManager();
        using var wfp2 = new WfpKillSwitchManager();

        Assert.True(wfp1.ApplyPolicy(cfg, singBoxExePath: null), $"WFP1 失败: {wfp1.LastError}");
        Assert.True(wfp2.ApplyPolicy(cfg, singBoxExePath: null), $"WFP2 失败: {wfp2.LastError}");
        Assert.True(wfp1.IsActive);
        Assert.True(wfp2.IsActive);

        wfp1.Disable();
        Assert.False(wfp1.IsActive);
        Assert.True(wfp2.IsActive);

        wfp2.Disable();
        Assert.False(wfp2.IsActive);
    }

    [Fact]
    public void GlintBoxController_ReconnectLogs_PersistAcrossLogFloodAndClear()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"sb_reconn_log_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new ConfigStore(tempDir);
            using var controller = new GlintBoxController(store);

            controller.AddLog(new LogEntryItem
            {
                Level = GlintLogLevel.Warn,
                Source = "AutoReconnect",
                Message = "触发自动重连（触发原因: 物理网络切换）"
            });

            for (var i = 0; i < 2500; i++)
            {
                controller.AddLog(new LogEntryItem
                {
                    Level = GlintLogLevel.Info,
                    Source = "sing-box",
                    Message = $"regular line #{i}"
                });
            }

            Assert.Single(controller.GetReconnectLogsSnapshot());
            Assert.Contains("物理网络切换", controller.GetReconnectLogsSnapshot()[0].Message);

            controller.ClearLogs();
            Assert.Empty(controller.GetLogsSnapshot());
            Assert.Single(controller.GetReconnectLogsSnapshot());
            Assert.Contains("物理网络切换", controller.GetReconnectLogsSnapshot()[0].Message);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
