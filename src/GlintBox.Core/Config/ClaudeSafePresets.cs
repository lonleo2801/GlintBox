using GlintBox.Core.Models;

namespace GlintBox.Core.Config;

/// <summary>
/// Provides authoritative, anti-ban DNS and routing presets for Claude / Anthropic.
/// Combines ARIN AS399358 official IP blocks, community anti-leak domains (statsig/sentry/intercom/fathom),
/// verification/payment co-egress (Cloudflare Turnstile / hCaptcha / Stripe), and sing-box 1.14 DoH best practices.
/// </summary>
public static class ClaudeSafePresets
{
    public const string RoutingRulePrefix = "Claude预设 · ";

    public static readonly string[] DefaultFakeIpExcludeDomains =
    {
        "localhost",
        "lan",
        "local",
        "home.arpa",
        "time.windows.com",
        "time.apple.com",
        "ntp.aliyun.com",
        "pool.ntp.org",
        "msftncsi.com",
        "msftconnecttest.com",
        "localhost.ptlogin2.qq.com",
        "market.xiaomi.com"
    };

    public static readonly string[] RecommendedForceRemoteDnsDomains =
    {
        "anthropic.com",
        "claude.ai",
        "claude.com",
        "clau.de",
        "claudeusercontent.com",
        "claudemcpclient.com",
        "statsig.com",
        "statsigapi.net",
        "sentry.io",
        "intercom.io",
        "intercomcdn.com",
        "usefathom.com",
        "datadoghq.com",
        "browser-intake-us5-datadoghq.com",
        "browser-intake-datadoghq.com",
        "datadoghq-browser-agent.com",
        "stripe.com",
        "hcaptcha.com",
        "challenges.cloudflare.com"
    };

    private static readonly string[] LegacyNonClaudeRemoteDnsDomains =
    {
        "iplense.cc",
        "ipleak.net",
        "browserleaks.com",
        "dnsleaktest.com"
    };

    /// <summary>
    /// Full target set for WFP / routing Kill Switch protection when Claude safe preset is applied:
    /// official ARIN AS399358 IP CIDRs + core domains + telemetry/anti-dual-IP domains + payment/captcha domains.
    /// </summary>
    public static readonly string[] RecommendedKillSwitchProtectedTargets =
    {
        "160.79.104.0/21",
        "2607:6bc0::/32",
        "claude.ai",
        "claude.com",
        "anthropic.com",
        "api.anthropic.com",
        "console.anthropic.com",
        "docs.anthropic.com",
        "clau.de",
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
        "datadoghq-browser-agent.com",
        "stripe.com",
        "m.stripe.network",
        "hcaptcha.com",
        "challenges.cloudflare.com"
    };

    private static readonly (string SuffixTitle, RuleMatchType MatchType, string Pattern)[] PresetRoutingDefinitions =
    {
        (
            "Anthropic 官方 IP 段 (AS399358)",
            RuleMatchType.IpCidr,
            "160.79.104.0/21, 2607:6bc0::/32"
        ),
        (
            "核心与 MCP/静态资源域",
            RuleMatchType.DomainSuffix,
            "anthropic.com, claude.ai, claude.com, clau.de, claudeusercontent.com, claudemcpclient.com, servd-anthropic-website.b-cdn.net"
        ),
        (
            "遥测与风控关联域 (防双 IP)",
            RuleMatchType.DomainSuffix,
            "statsig.com, statsigapi.net, sentry.io, intercom.io, intercomcdn.com, cdn.usefathom.com, datadoghq.com, browser-intake-us5-datadoghq.com, browser-intake-datadoghq.com, datadoghq-browser-agent.com"
        ),
        (
            "支付与人机验证同出口",
            RuleMatchType.DomainSuffix,
            "stripe.com, m.stripe.network, hcaptcha.com, challenges.cloudflare.com"
        ),
        (
            "桌面客户端与 CLI 进程锁定",
            RuleMatchType.ProcessName,
            "Claude.exe, claude.exe, cowork-svc.exe"
        )
    };

    public static void ApplySafeDnsPreset(DnsOverrideConfig dns, bool enableFakeIp = true)
    {
        ArgumentNullException.ThrowIfNull(dns);

        dns.Enabled = true;
        dns.BootstrapDns = "https://223.5.5.5/dns-query";
        dns.DomesticDnsType = "https";
        dns.DomesticDns = "https://223.5.5.5/dns-query";
        dns.RemoteDns = "https://1.1.1.1/dns-query";
        dns.FinalDnsTarget = "remote";
        dns.Ipv6Strategy = "ipv4_only";
        dns.ClientSubnet = null; // Never leak Chinese ECS to remote/Cloudflare/Anthropic resolvers
        dns.QueryTimeoutSeconds = 6;
        dns.EnableSniff = true;
        dns.SniffTimeoutMs = 300;
        dns.ReverseMapping = true;
        dns.DisableCache = false;
        dns.DisableExpire = false;
        dns.EnableOptimisticCache = true;
        dns.EnableFakeIpInTun = enableFakeIp;
        dns.TunStrictRoute = true;

        if (enableFakeIp || dns.FakeIpExcludeDomains is null || dns.FakeIpExcludeDomains.Count == 0)
        {
            dns.FakeIpExcludeDomains = MergeDistinctDomains(dns.FakeIpExcludeDomains, DefaultFakeIpExcludeDomains);
        }

        var legacySet = new HashSet<string>(LegacyNonClaudeRemoteDnsDomains, StringComparer.OrdinalIgnoreCase);
        var filteredExisting = (dns.ForceRemoteDnsDomains ?? Enumerable.Empty<string>())
            .Where(d => !string.IsNullOrWhiteSpace(d) && !legacySet.Contains(d.Trim()));
        dns.ForceRemoteDnsDomains = MergeDistinctDomains(filteredExisting, RecommendedForceRemoteDnsDomains);
    }

    public static bool IsSafeDnsPresetActive(DnsOverrideConfig dns)
    {
        ArgumentNullException.ThrowIfNull(dns);

        return dns.Enabled
               && dns.EnableFakeIpInTun
               && dns.TunStrictRoute
               && string.Equals(dns.Ipv6Strategy, "ipv4_only", StringComparison.OrdinalIgnoreCase)
               && string.Equals(dns.FinalDnsTarget, "remote", StringComparison.OrdinalIgnoreCase)
               && string.IsNullOrWhiteSpace(dns.ClientSubnet)
               && dns.ForceRemoteDnsDomains.Contains("claude.ai", StringComparer.OrdinalIgnoreCase)
               && dns.ForceRemoteDnsDomains.Contains("browser-intake-us5-datadoghq.com", StringComparer.OrdinalIgnoreCase);
    }

    public static void ResetSafeDnsPreset(DnsOverrideConfig dns)
    {
        ArgumentNullException.ThrowIfNull(dns);

        dns.BootstrapDns = "223.5.5.5";
        dns.DomesticDnsType = "udp";
        dns.DomesticDns = "223.5.5.5";
        dns.RemoteDns = "https://1.1.1.1/dns-query";
        dns.FinalDnsTarget = "remote";
        dns.Ipv6Strategy = "prefer_ipv4";
        dns.QueryTimeoutSeconds = 5;
        dns.EnableOptimisticCache = false;
        dns.EnableFakeIpInTun = false;

        var presetSet = new HashSet<string>(
            RecommendedForceRemoteDnsDomains.Concat(LegacyNonClaudeRemoteDnsDomains),
            StringComparer.OrdinalIgnoreCase);
        dns.ForceRemoteDnsDomains = (dns.ForceRemoteDnsDomains ?? Enumerable.Empty<string>())
            .Where(d => !string.IsNullOrWhiteSpace(d) && !presetSet.Contains(d.Trim()))
            .ToList();
    }

    public static bool IsSafeKillSwitchPresetActive(KillSwitchConfig ks)
    {
        ArgumentNullException.ThrowIfNull(ks);

        return ks.Enabled
               && ks.Scope == KillSwitchScope.SpecificDomainsOrClaude
               && ks.ProtectedDomains.Contains("160.79.104.0/21", StringComparer.OrdinalIgnoreCase)
               && ks.ProtectedDomains.Contains("claude.ai", StringComparer.OrdinalIgnoreCase)
               && ks.ProtectedDomains.Contains("browser-intake-us5-datadoghq.com", StringComparer.OrdinalIgnoreCase);
    }

    public static int ApplySafeKillSwitchPreset(
        KillSwitchConfig ks,
        IEnumerable<string>? detectedClaudeAppPaths = null,
        IEnumerable<string>? extraClaudeDomains = null)
    {
        ArgumentNullException.ThrowIfNull(ks);

        ks.Enabled = true;
        ks.Scope = KillSwitchScope.SpecificDomainsOrClaude;
        ks.AllowLan = true;
        ks.AllowDhcp = true;

        var additions = RecommendedKillSwitchProtectedTargets
            .Concat(extraClaudeDomains ?? Enumerable.Empty<string>());
        ks.ProtectedDomains = MergeDistinctDomains(ks.ProtectedDomains, additions);

        if (detectedClaudeAppPaths is not null)
        {
            var validPaths = detectedClaudeAppPaths.Where(p => !string.IsNullOrWhiteSpace(p));
            ks.ProtectedAppPaths = MergeDistinctDomains(ks.ProtectedAppPaths, validPaths);
        }

        return ks.ProtectedDomains.Count;
    }

    private static List<string> MergeDistinctDomains(IEnumerable<string>? existing, IEnumerable<string> additions)
    {
        return (existing ?? Enumerable.Empty<string>())
            .Concat(additions)
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static int ApplySafeRoutingPreset(AppState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        state.RoutingMode = RoutingMode.Rule;

        state.ClaudePreset.Enabled = true;
        state.ClaudePreset.ForceRemoteDns = true;
        state.ClaudePreset.ForceIpv4 = true;
        state.ClaudePreset.BlockQuic = true;
        state.ClaudePreset.IncludeAuxiliaryDomains = true;
        state.ClaudePreset.BlockWebRtcStun = true;
        state.ClaudePreset.LinkKillSwitch = true;
        state.ClaudePreset.WarnRestrictedRegion = true;

        var preserved = state.CustomRules
            .Where(r => !IsPresetRule(r))
            .OrderBy(r => r.Order)
            .ToList();

        var built = PresetRoutingDefinitions
            .Select(def => new CustomRule
            {
                Enabled = true,
                Name = $"{RoutingRulePrefix}{def.SuffixTitle}",
                MatchType = def.MatchType,
                Pattern = def.Pattern,
                Action = RuleActionType.Claude
            })
            .ToList();

        var merged = built.Concat(preserved).ToList();
        for (var i = 0; i < merged.Count; i++)
        {
            merged[i].Order = i + 1;
        }

        state.CustomRules = merged;
        return built.Count;
    }

    public static int RemoveSafeRoutingPresetRules(AppState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        var removed = state.CustomRules.RemoveAll(IsPresetRule);
        var ordered = state.CustomRules.OrderBy(r => r.Order).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            ordered[i].Order = i + 1;
        }

        state.CustomRules = ordered;
        return removed;
    }

    public static int CountSafeRoutingPresetRules(AppState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return state.CustomRules.Count(IsPresetRule);
    }

    public static bool IsPresetRule(CustomRule rule) =>
        rule.Name.StartsWith(RoutingRulePrefix, StringComparison.Ordinal);
}
