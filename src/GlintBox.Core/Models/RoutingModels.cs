namespace GlintBox.Core.Models;

public enum RoutingMode
{
    Rule,
    Global,
    Direct
}

public enum RuleMatchType
{
    Domain,
    DomainSuffix,
    DomainKeyword,
    DomainRegex,
    IpCidr,
    ProcessName,
    ProcessPath,
    GeoIp,
    RuleSet
}

public enum RuleActionType
{
    Proxy,
    Claude,
    Direct,
    Reject,
    SpecificNode
}

public sealed class CustomRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public bool Enabled { get; set; } = true;
    public int Order { get; set; }
    public string Name { get; set; } = string.Empty;
    public RuleMatchType MatchType { get; set; } = RuleMatchType.DomainSuffix;
    public string Pattern { get; set; } = string.Empty;
    public RuleActionType Action { get; set; } = RuleActionType.Proxy;
    public string? TargetNodeId { get; set; }
    public string? Note { get; set; }
}

public sealed class RuleSetDefinition
{
    public string Tag { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Category { get; set; } = "geosite";
    public string LocalFileName { get; set; } = string.Empty;
    public string RemoteUrl { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public DateTimeOffset? LastUpdatedAt { get; set; }
    public long FileSizeBytes { get; set; }
}

public sealed class RuleTestInput
{
    public string? DomainOrIp { get; set; }
    public string? ProcessNameOrPath { get; set; }
}

public sealed class RuleTestResult
{
    public string MatchedRule { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string TargetOutbound { get; set; } = string.Empty;
    public string DnsServer { get; set; } = string.Empty;
    public List<string> Warnings { get; set; } = new();
}
