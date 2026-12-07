namespace GlintBox.Core.Models;

public enum BackupImportMode
{
    Overwrite,
    Merge
}

public sealed class BackupEnvelope
{
    public int FormatVersion { get; set; } = 1;
    public string AppName { get; set; } = "GlintBox";
    public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool Encrypted { get; set; }
    public string? Kdf { get; set; }
    public int Iterations { get; set; }
    public string? SaltBase64 { get; set; }
    public string? NonceBase64 { get; set; }
    public string? TagBase64 { get; set; }
    public string? CiphertextBase64 { get; set; }
    public AppState? PlainState { get; set; }
}

public enum ConfigProfileMode
{
    Managed,
    RawJson
}

public enum AppThemePreference
{
    System,
    Light,
    Dark
}

public sealed class AppState
{
    public int SchemaVersion { get; set; } = 1;
    public ConfigProfileMode ProfileMode { get; set; } = ConfigProfileMode.Managed;
    public string? ActiveNodeId { get; set; }
    public string? ActiveRawProfileId { get; set; }

    public bool EnableSystemProxy { get; set; } = true;
    public bool EnableTun { get; set; } = false;
    public bool BypassLanAndCnInSystemProxy { get; set; } = true;
    public int MixedPort { get; set; } = 7890;
    public int ClashApiPort { get; set; } = 9090;
    public string ClashApiSecret { get; set; } = Guid.NewGuid().ToString("N");
    public bool AllowLan { get; set; } = false;

    public RoutingMode RoutingMode { get; set; } = RoutingMode.Rule;
    public List<NodeProfile> Nodes { get; set; } = new();
    public List<SubscriptionProfile> Subscriptions { get; set; } = new();
    public List<RawProfileConfig> RawProfiles { get; set; } = new();
    public List<CustomRule> CustomRules { get; set; } = new();
    public List<RuleSetDefinition> RuleSets { get; set; } = CreateDefaultRuleSets();

    public ClaudePresetConfig ClaudePreset { get; set; } = new();
    public DnsOverrideConfig DnsOverride { get; set; } = new();
    public KillSwitchConfig KillSwitch { get; set; } = new();
    public ReconnectConfig Reconnect { get; set; } = new();
    public AutoNodeTestConfig AutoTest { get; set; } = new();

    public string? CoreExecutablePath { get; set; }
    public bool AutoCheckAppUpdates { get; set; } = true;
    public string AppUpdateRepo { get; set; } = "lonleo2801/GlintBox";
    public string? RuleSetMirrorPrefix { get; set; }
    public string LatencyTestUrl { get; set; } = "https://www.gstatic.com/generate_204";
    public string SpeedTestUrl { get; set; } = "https://fast.com/";

    public bool StartWithWindows { get; set; } = false;
    public bool StartMinimized { get; set; } = false;
    public bool AutoConnectOnStart { get; set; } = false;
    public bool WasConnectedLastSession { get; set; } = false;
    public bool ShowFloatingOverlay { get; set; } = false;
    public bool EnableAnimations { get; set; } = true;
    public bool EnableGlassEffect { get; set; } = true;
    public double OverlayLeft { get; set; } = 100;
    public double OverlayTop { get; set; } = 100;
    public AppThemePreference ThemePreference { get; set; } = AppThemePreference.System;

    public List<string> SystemProxyBypassList { get; set; } = new()
    {
        "localhost",
        "127.*",
        "10.*",
        "172.16.*",
        "172.17.*",
        "172.18.*",
        "172.19.*",
        "172.20.*",
        "172.21.*",
        "172.22.*",
        "172.23.*",
        "172.24.*",
        "172.25.*",
        "172.26.*",
        "172.27.*",
        "172.28.*",
        "172.29.*",
        "172.30.*",
        "172.31.*",
        "192.168.*",
        "100.64.*",
        "*.local",
        "<local>"
    };

    public static List<RuleSetDefinition> CreateDefaultRuleSets() => new()
    {
        new RuleSetDefinition
        {
            Tag = "geosite-private",
            DisplayName = "私有局域网域名",
            Category = "geosite",
            LocalFileName = "geosite-private.srs",
            RemoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geosite/rule-set/geosite-private.srs"
        },
        new RuleSetDefinition
        {
            Tag = "geosite-cn",
            DisplayName = "中国大陆常见域名",
            Category = "geosite",
            LocalFileName = "geosite-cn.srs",
            RemoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geosite/rule-set/geosite-cn.srs"
        },
        new RuleSetDefinition
        {
            Tag = "geoip-cn",
            DisplayName = "中国大陆 IP 段",
            Category = "geoip",
            LocalFileName = "geoip-cn.srs",
            RemoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geoip/rule-set/geoip-cn.srs"
        },
        new RuleSetDefinition
        {
            Tag = "geosite-anthropic",
            DisplayName = "Anthropic / Claude 官方域名集",
            Category = "geosite",
            LocalFileName = "geosite-anthropic.srs",
            RemoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geosite/rule-set/geosite-anthropic.srs"
        },
        new RuleSetDefinition
        {
            Tag = "geosite-geolocation-!cn",
            DisplayName = "非中国大陆主流海外域名",
            Category = "geosite",
            LocalFileName = "geosite-geolocation-!cn.srs",
            RemoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geosite/rule-set/geosite-geolocation-!cn.srs"
        },
        new RuleSetDefinition
        {
            Tag = "geoip-us",
            DisplayName = "美国 IP 段",
            Category = "geoip",
            LocalFileName = "geoip-us.srs",
            RemoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geoip/rule-set/geoip-us.srs"
        },
        new RuleSetDefinition
        {
            Tag = "geoip-jp",
            DisplayName = "日本 IP 段",
            Category = "geoip",
            LocalFileName = "geoip-jp.srs",
            RemoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geoip/rule-set/geoip-jp.srs"
        },
        new RuleSetDefinition
        {
            Tag = "geoip-sg",
            DisplayName = "新加坡 IP 段",
            Category = "geoip",
            LocalFileName = "geoip-sg.srs",
            RemoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geoip/rule-set/geoip-sg.srs"
        },
        new RuleSetDefinition
        {
            Tag = "geoip-hk",
            DisplayName = "香港 IP 段",
            Category = "geoip",
            LocalFileName = "geoip-hk.srs",
            RemoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geoip/rule-set/geoip-hk.srs"
        }
    };
}
