using GlintBox.Core.Config;
using GlintBox.Core.Models;
using GlintBox.Core.Runtime;
using GlintBox.Core.Windows;

namespace GlintBox.Core.Tests;

public class RuleSimulatorBackupRedactorTests
{
    [Fact]
    public void RuleSimulator_ClaudePresetAndRestrictedWarning_Work()
    {
        var hkNode = new NodeProfile { Id = "hk1", Name = "香港节点", RegionCode = "HK", Server = "hk.example.com", Port = 443 };
        var state = new AppState
        {
            ActiveNodeId = hkNode.Id,
            Nodes = new List<NodeProfile> { hkNode },
            ClaudePreset = new ClaudePresetConfig
            {
                Enabled = true,
                DedicatedNodeId = hkNode.Id,
                ForceRemoteDns = true,
                ForceIpv4 = true,
                WarnRestrictedRegion = true
            }
        };

        var claudeRes = RuleSimulator.Evaluate(state, new RuleTestInput { DomainOrIp = "claude.ai" });
        Assert.Contains("Claude", claudeRes.MatchedRule);
        Assert.NotEmpty(claudeRes.Warnings);
        Assert.Contains("受限地区", claudeRes.Warnings[0]);

        var cnRes = RuleSimulator.Evaluate(state, new RuleTestInput { DomainOrIp = "www.baidu.com" });
        Assert.Equal("直连", cnRes.Action);
    }

    [Fact]
    public void BackupService_PlainAndEncrypted_OverwriteAndMerge_Work()
    {
        var state1 = new AppState
        {
            MixedPort = 7891,
            Nodes = new List<NodeProfile>
            {
                new() { Id = "n1", Name = "US 1", Server = "1.1.1.1", Port = 443, Protocol = NodeProtocol.Vless, Uuid = "abc" }
            }
        };

        // Encrypted roundtrip
        var encrypted = BackupService.ExportBackup(state1, "MyStrongPass!2026");
        Assert.True(BackupService.IsEncryptedBackup(encrypted));
        Assert.Throws<UnauthorizedAccessException>(() =>
            BackupService.ImportBackup(encrypted, new AppState(), BackupImportMode.Overwrite, "WrongPass"));

        var restored = BackupService.ImportBackup(encrypted, new AppState(), BackupImportMode.Overwrite, "MyStrongPass!2026");
        Assert.Equal(7891, restored.MixedPort);
        Assert.Single(restored.Nodes);

        // Merge into existing state
        var existing = new AppState
        {
            MixedPort = 7890,
            Nodes = new List<NodeProfile>
            {
                new() { Id = "n2", Name = "JP 1", Server = "2.2.2.2", Port = 443, Protocol = NodeProtocol.Trojan, Password = "xyz" }
            }
        };
        var merged = BackupService.ImportBackup(encrypted, existing, BackupImportMode.Merge, "MyStrongPass!2026");
        Assert.Equal(7890, merged.MixedPort); // Preserves current settings
        Assert.Equal(2, merged.Nodes.Count); // Merged both nodes
    }

    [Fact]
    public void LogRedactor_ScrubsSecretsAndServers()
    {
        var state = new AppState
        {
            ClashApiSecret = "super_secret_token_999",
            Nodes = new List<NodeProfile>
            {
                new() { Name = "Node1", Server = "secret-edge.example.org", Port = 443, Password = "my-secret-password", Uuid = "11111111-2222-3333-4444-555555555555" }
            },
            Subscriptions = new List<SubscriptionProfile>
            {
                new() { Name = "Sub", Url = "https://sub.example.com/api/v1/client/subscribe?token=abc" }
            }
        };

        var raw = "Connecting to secret-edge.example.org with uuid 11111111-2222-3333-4444-555555555555 password my-secret-password token super_secret_token_999 sub https://sub.example.com/api/v1/client/subscribe?token=abc";
        var redacted = LogRedactor.Redact(raw, state);

        Assert.DoesNotContain("secret-edge.example.org", redacted);
        Assert.DoesNotContain("11111111-2222-3333-4444-555555555555", redacted);
        Assert.DoesNotContain("my-secret-password", redacted);
        Assert.DoesNotContain("super_secret_token_999", redacted);
        Assert.DoesNotContain("token=abc", redacted);
    }

    [Fact]
    public void WfpKillSwitchManager_DynamicSession_LifecycleWorks()
    {
        using var wfp = new WfpKillSwitchManager();
        // Test SpecificApps with a benign dummy path that exists (e.g. notepad.exe) so WFP adds/commits filters cleanly and tears down immediately
        var notepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");
        var cfg = new KillSwitchConfig
        {
            Enabled = true,
            Scope = KillSwitchScope.SpecificApps,
            ProtectedAppPaths = new List<string> { notepad }
        };

        var ok = wfp.ApplyPolicy(cfg, singBoxExePath: null);
        Assert.True(ok, $"WFP 应用失败: {wfp.LastError}");
        Assert.True(wfp.IsActive);
        Assert.True(wfp.InstalledFilterCount >= 4);

        wfp.Disable();
        Assert.False(wfp.IsActive);
    }

    [Fact]
    public void FreshAppState_HasNoProxyLinks_And_ClaudeDefaultsDisabled()
    {
        var state = new AppState();

        Assert.Empty(state.Nodes);
        Assert.Empty(state.Subscriptions);
        Assert.Empty(state.RawProfiles);
        Assert.False(state.ClaudePreset.Enabled);
        Assert.False(state.ClaudePreset.LinkKillSwitch);
        Assert.False(state.KillSwitch.Enabled);
        Assert.Empty(state.KillSwitch.ProtectedDomains);
        Assert.True(state.DnsOverride.Enabled);
        Assert.True(state.EnableGlassEffect);
    }
}
