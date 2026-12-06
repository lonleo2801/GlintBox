using System.Net;
using System.Text.RegularExpressions;
using GlintBox.Core.Models;
using GlintBox.Core.Parsers;

namespace GlintBox.Core.Config;

public static class RuleSimulator
{
    public static RuleTestResult Evaluate(AppState state, RuleTestInput input)
    {
        var result = new RuleTestResult();
        var target = (input.DomainOrIp ?? string.Empty).Trim();
        var proc = (input.ProcessNameOrPath ?? string.Empty).Trim();
        var isIp = IPAddress.TryParse(target, out var ipAddress);

        if (state.RoutingMode == RoutingMode.Direct)
        {
            result.MatchedRule = "分流模式 = 全局直连 (Direct)";
            result.Action = "直连";
            result.TargetOutbound = "direct";
            result.DnsServer = state.DnsOverride.DomesticDns;
            return result;
        }

        if (isIp && ipAddress is not null && IsPrivateOrLoopback(ipAddress))
        {
            result.MatchedRule = "内置私有/局域网 IP 段";
            result.Action = "直连";
            result.TargetOutbound = "direct";
            result.DnsServer = "local";
            return result;
        }

        // 1. Custom Rules
        foreach (var rule in state.CustomRules.Where(r => r.Enabled).OrderBy(r => r.Order))
        {
            if (MatchesCustomRule(rule, target, isIp, ipAddress, proc))
            {
                if (rule.Action == RuleActionType.Claude)
                {
                    return EvaluateClaudeMatch(state, result, $"自定义规则: {rule.Name}");
                }

                var targetOutbound = ResolveActionLabel(rule.Action, rule.TargetNodeId, state);
                result.MatchedRule = $"自定义规则: {rule.Name}";
                result.Action = rule.Action.ToString();
                result.TargetOutbound = targetOutbound;
                result.DnsServer = rule.Action == RuleActionType.Direct ? state.DnsOverride.DomesticDns : state.DnsOverride.RemoteDns;
                return result;
            }
        }

        // 2. Claude Preset
        if (state.ClaudePreset.Enabled && MatchesClaude(state.ClaudePreset, target, isIp, ipAddress, proc))
        {
            return EvaluateClaudeMatch(state, result, "中国大陆连接 Claude 预设");
        }

        if (state.RoutingMode == RoutingMode.Global)
        {
            var mainNode = state.Nodes.FirstOrDefault(n => n.Id == state.ActiveNodeId);
            result.MatchedRule = "分流模式 = 全局代理 (Global)";
            result.Action = "代理";
            result.TargetOutbound = mainNode?.Name ?? "proxy";
            result.DnsServer = state.DnsOverride.RemoteDns;
            return result;
        }

        // 3. Heuristic CN check for Rule mode
        if (!isIp && (target.EndsWith(".cn", StringComparison.OrdinalIgnoreCase) || IsKnownDomesticDomain(target)))
        {
            result.MatchedRule = "geosite-cn (中国大陆域名规则集)";
            result.Action = "直连";
            result.TargetOutbound = "direct";
            result.DnsServer = state.DnsOverride.DomesticDns;
            return result;
        }

        var activeNode = state.Nodes.FirstOrDefault(n => n.Id == state.ActiveNodeId);
        result.MatchedRule = "默认兜底规则 (Final -> 代理)";
        result.Action = "代理";
        result.TargetOutbound = activeNode?.Name ?? "proxy";
        result.DnsServer = state.DnsOverride.Enabled ? state.DnsOverride.RemoteDns : state.DnsOverride.DomesticDns;
        return result;
    }

    private static bool MatchesCustomRule(CustomRule rule, string target, bool isIp, IPAddress? ip, string proc)
    {
        var items = rule.Pattern.Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var item in items)
        {
            switch (rule.MatchType)
            {
                case RuleMatchType.Domain:
                    if (!string.IsNullOrEmpty(target) && target.Equals(item, StringComparison.OrdinalIgnoreCase)) return true;
                    break;
                case RuleMatchType.DomainSuffix:
                    if (!string.IsNullOrEmpty(target) &&
                        (target.Equals(item.TrimStart('.'), StringComparison.OrdinalIgnoreCase) ||
                         target.EndsWith("." + item.TrimStart('.'), StringComparison.OrdinalIgnoreCase)))
                        return true;
                    break;
                case RuleMatchType.DomainKeyword:
                    if (!string.IsNullOrEmpty(target) && target.Contains(item, StringComparison.OrdinalIgnoreCase)) return true;
                    break;
                case RuleMatchType.DomainRegex:
                    if (!string.IsNullOrEmpty(target) && Regex.IsMatch(target, item, RegexOptions.IgnoreCase)) return true;
                    break;
                case RuleMatchType.ProcessName:
                    var procName = Path.GetFileName(proc);
                    if (!string.IsNullOrEmpty(procName) && procName.Equals(item, StringComparison.OrdinalIgnoreCase)) return true;
                    break;
                case RuleMatchType.ProcessPath:
                    if (!string.IsNullOrEmpty(proc) && proc.Equals(item, StringComparison.OrdinalIgnoreCase)) return true;
                    break;
                case RuleMatchType.IpCidr:
                    if (isIp && ip is not null && IpInCidr(ip, item)) return true;
                    break;
            }
        }
        return false;
    }

    private static RuleTestResult EvaluateClaudeMatch(AppState state, RuleTestResult result, string matchedRuleLabel)
    {
        var landing = state.Nodes.FirstOrDefault(n => n.Id == state.ClaudePreset.DedicatedNodeId)
                      ?? state.Nodes.FirstOrDefault(n => n.Id == state.ActiveNodeId);
        var transit = state.Nodes.FirstOrDefault(n => n.Id == state.ClaudePreset.ChainTransitNodeId);
        var useClaudeChannel = state.ClaudePreset.Enabled;
        var useFakeIp = state.EnableTun &&
                        state.DnsOverride.Enabled &&
                        state.DnsOverride.EnableFakeIpInTun &&
                        state.RoutingMode != RoutingMode.Direct;
        var aaaaBlocked = state.ClaudePreset.ForceIpv4 ||
                          string.Equals(state.DnsOverride.Ipv6Strategy, "ipv4_only", StringComparison.OrdinalIgnoreCase);

        result.MatchedRule = matchedRuleLabel;
        result.Action = useClaudeChannel ? "Claude 专属通道" : "代理 (Claude 预设未启用)";
        result.TargetOutbound = useClaudeChannel && transit is not null && landing is not null && transit.Id != landing.Id
            ? $"{transit.Name} → {landing.Name} (链式代理)"
            : (landing?.Name ?? (useClaudeChannel ? "claude (Claude 通道)" : "proxy (默认代理)"));
        result.DnsServer = useClaudeChannel && state.ClaudePreset.ForceRemoteDns
            ? (useFakeIp
                ? $"dns-fakeip (TUN 假 IP → 由 Claude 落地节点远端解析{(aaaaBlocked ? ", AAAA 屏蔽" : "")})"
                : $"{state.DnsOverride.RemoteDns} (dns-claude 经 Claude 节点{(state.ClaudePreset.ForceIpv4 ? ", AAAA 屏蔽" : "")})")
            : state.DnsOverride.RemoteDns;

        if (landing is not null && state.ClaudePreset.WarnRestrictedRegion)
        {
            var warn = RegionDetector.GetClaudeRegionWarning(landing.RegionCode, landing.Name);
            if (!string.IsNullOrEmpty(warn))
            {
                result.Warnings.Add(warn);
            }
        }
        if (state.ClaudePreset.LinkKillSwitch && !state.KillSwitch.Enabled)
        {
            result.Warnings.Add("提示：当前全局断网保护未打开，建议在「断网保护」中开启以确保 Claude 零直连泄露。");
        }
        return result;
    }

    private static bool MatchesClaude(ClaudePresetConfig cfg, string target, bool isIp, IPAddress? ip, string proc)
    {
        if (isIp && ip is not null)
        {
            foreach (var cidr in ClaudePresetConfig.OfficialAnthropicIpCidrs)
            {
                if (IpInCidr(ip, cidr)) return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(target))
        {
            var domains = cfg.IncludeAuxiliaryDomains
                ? cfg.CustomDomains.Concat(ClaudePresetConfig.AuxiliaryAntiLeakDomains)
                : cfg.CustomDomains;

            foreach (var d in domains)
            {
                var clean = d.Trim().TrimStart('.');
                if (!string.IsNullOrEmpty(clean) &&
                    (target.Equals(clean, StringComparison.OrdinalIgnoreCase) ||
                     target.EndsWith("." + clean, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(proc))
        {
            var procName = Path.GetFileName(proc);
            if (cfg.CustomProcessNames.Any(p => p.Equals(procName, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static string ResolveActionLabel(RuleActionType action, string? targetNodeId, AppState state) => action switch
    {
        RuleActionType.Direct => "direct (直连)",
        RuleActionType.Reject => "reject (拦截)",
        RuleActionType.Claude => "claude (Claude 专属通道)",
        RuleActionType.SpecificNode => state.Nodes.FirstOrDefault(n => n.Id == targetNodeId)?.Name ?? "指定节点",
        _ => state.Nodes.FirstOrDefault(n => n.Id == state.ActiveNodeId)?.Name ?? "proxy (主代理)"
    };

    private static bool IsPrivateOrLoopback(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10 ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 169 && b[1] == 254);
        }
        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal;
    }

    private static bool IpInCidr(IPAddress ip, string cidr)
    {
        var parts = cidr.Split('/');
        if (!IPAddress.TryParse(parts[0], out var network)) return false;
        var prefixLen = parts.Length == 2 && int.TryParse(parts[1], out var p) ? p : (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128);
        var ipBytes = ip.GetAddressBytes();
        var netBytes = network.GetAddressBytes();
        if (ipBytes.Length != netBytes.Length) return false;

        var fullBytes = prefixLen / 8;
        var remBits = prefixLen % 8;
        for (var i = 0; i < fullBytes; i++)
        {
            if (ipBytes[i] != netBytes[i]) return false;
        }
        if (remBits > 0)
        {
            var mask = (byte)(0xFF << (8 - remBits));
            if ((ipBytes[fullBytes] & mask) != (netBytes[fullBytes] & mask)) return false;
        }
        return true;
    }

    private static bool IsKnownDomesticDomain(string host)
    {
        string[] cnDomains = { "baidu.com", "qq.com", "taobao.com", "tmall.com", "jd.com", "bilibili.com", "zhihu.com", "163.com", "126.com", "aliyun.com", "aliyuncs.com", "weibo.com", "douyin.com", "feishu.cn" };
        return cnDomains.Any(d => host.Equals(d, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase));
    }
}
