namespace GlintBox.Core.Models;

public sealed class ClaudePresetConfig
{
    public static readonly string[] AuxiliaryAntiLeakDomains =
    {
        "claudeusercontent.com",
        "claudemcpclient.com",
        "servd-anthropic-website.b-cdn.net",
        "statsig.com",
        "statsigapi.net",
        "sentry.io",
        "intercom.io",
        "intercomcdn.com",
        "cdn.usefathom.com",
        "datadoghq.com",
        "browser-intake-us5-datadoghq.com",
        "browser-intake-datadoghq.com",
        "datadoghq-browser-agent.com"
    };

    /// <summary>
    /// Official Anthropic PBC IP ranges registered under ARIN AS399358.
    /// Prevents hardcoded IP connections from bypassing domain-based Claude routing.
    /// </summary>
    public static readonly string[] OfficialAnthropicIpCidrs =
    {
        "160.79.104.0/21",
        "2607:6bc0::/32"
    };

    public bool Enabled { get; set; } = false;
    public string? DedicatedNodeId { get; set; }
    public string? ChainTransitNodeId { get; set; }
    public bool ForceRemoteDns { get; set; } = true;
    public bool ForceIpv4 { get; set; } = true;
    public bool BlockQuic { get; set; } = true;
    public bool IncludeAuxiliaryDomains { get; set; } = true;
    public bool BlockWebRtcStun { get; set; } = true;
    public bool LinkKillSwitch { get; set; } = false;
    public bool WarnRestrictedRegion { get; set; } = true;

    public string? LastVerifiedExitIp { get; set; }
    public string? LastVerifiedCountryCode { get; set; }
    public string? LastVerifiedAsn { get; set; }

    public List<string> CustomDomains { get; set; } = new()
    {
        "claude.ai",
        "anthropic.com",
        "claude.com",
        "clau.de",
        "api.anthropic.com",
        "console.anthropic.com",
        "docs.anthropic.com",
        "statsig.anthropic.com",
        "a-cdn.claude.ai",
        "claudeusercontent.com",
        "claudemcpclient.com"
    };

    public List<string> CustomProcessNames { get; set; } = new()
    {
        "Claude.exe",
        "claude.exe",
        "cowork-svc.exe"
    };
}

public sealed class DnsOverrideConfig
{
    public bool Enabled { get; set; } = true;
    public string BootstrapDns { get; set; } = "223.5.5.5";
    public string DomesticDns { get; set; } = "223.5.5.5";
    public string DomesticDnsType { get; set; } = "udp"; // udp, tcp, https, tls
    public string RemoteDns { get; set; } = "https://1.1.1.1/dns-query";
    public string FinalDnsTarget { get; set; } = "remote"; // remote, domestic
    public int QueryTimeoutSeconds { get; set; } = 5;
    public string? ClientSubnet { get; set; }
    public int SniffTimeoutMs { get; set; } = 300;
    public bool ReverseMapping { get; set; } = true;
    public bool DisableCache { get; set; } = false;
    public bool DisableExpire { get; set; } = false;
    public bool EnableOptimisticCache { get; set; } = false;
    public bool EnableFakeIpInTun { get; set; } = false;
    public bool TunStrictRoute { get; set; } = true;
    public string FakeIpInet4Range { get; set; } = "198.18.0.0/15";
    public string FakeIpInet6Range { get; set; } = "fc00::/18";
    public List<string> FakeIpExcludeDomains { get; set; } = new()
    {
        "lan",
        "local",
        "localhost.ptlogin2.qq.com",
        "dns.msftncsi.com",
        "msftconnecttest.com"
    };
    public List<string> ForceDomesticDnsDomains { get; set; } = new();
    public List<string> ForceRemoteDnsDomains { get; set; } = new();
    public string Ipv6Strategy { get; set; } = "prefer_ipv4"; // prefer_ipv4, ipv4_only, prefer_ipv6, ipv6_only, as_is
    public bool EnableSniff { get; set; } = true;
    public bool BlockProxyQuic { get; set; } = true;
    public Dictionary<string, string> StaticHosts { get; set; } = new();
}

public sealed class AutoNodeTestConfig
{
    public bool Enabled { get; set; } = true;
    public bool TestOnConnect { get; set; } = true;
    public bool TestAfterImport { get; set; } = true;
    public bool AutoDetectUnknownRegions { get; set; } = true;
    public int PeriodicIntervalMinutes { get; set; } = 30;
    public bool AutoSwitchOnUnreachable { get; set; } = false;
}

public enum KillSwitchScope
{
    Global,
    SpecificApps,
    SpecificDomainsOrClaude
}

public sealed class KillSwitchConfig
{
    public bool Enabled { get; set; } = false;
    public KillSwitchScope Scope { get; set; } = KillSwitchScope.SpecificDomainsOrClaude;
    public List<string> ProtectedAppPaths { get; set; } = new();
    public List<string> ProtectedDomains { get; set; } = new();
    public bool AllowLan { get; set; } = true;
    public bool AllowDhcp { get; set; } = true;
}

public sealed class ReconnectConfig
{
    public bool AutoReconnectEnabled { get; set; } = true;
    public int ProbeIntervalSeconds { get; set; } = 20;
    public string ProbeUrl { get; set; } = "https://www.gstatic.com/generate_204";
    public bool EnableTemporaryFailover { get; set; } = false;
    public int FailoverThreshold { get; set; } = 3;
    public int RestoreOriginalIntervalSeconds { get; set; } = 30;
}

public sealed class RawProfileConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "原始 JSON 配置";
    public string RawJson { get; set; } = "{}";
    public bool InjectClashApi { get; set; } = true;
    public bool OverlayInbounds { get; set; } = true;
    public bool OverlayDns { get; set; } = false;
    public bool OverlayClaudePreset { get; set; } = false;
    public DateTimeOffset ImportedAt { get; set; } = DateTimeOffset.UtcNow;
}
