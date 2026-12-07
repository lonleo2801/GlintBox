namespace GlintBox.Core.Models;

public sealed class TrafficSample
{
    public long UploadBytesPerSec { get; set; }
    public long DownloadBytesPerSec { get; set; }
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ActiveConnectionItem
{
    public string Id { get; set; } = string.Empty;
    public string ProcessName { get; set; } = string.Empty;
    public string ProcessPath { get; set; } = string.Empty;
    public string Host { get; set; } = string.Empty;
    public string DestinationIp { get; set; } = string.Empty;
    public string DestinationPort { get; set; } = string.Empty;
    public string Network { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Rule { get; set; } = string.Empty;
    public string Outbound { get; set; } = string.Empty;
    public long UploadBytes { get; set; }
    public long DownloadBytes { get; set; }
    public DateTimeOffset StartTime { get; set; }

    public string DisplayDestination =>
        !string.IsNullOrWhiteSpace(Host)
            ? $"{Host}:{DestinationPort}"
            : $"{DestinationIp}:{DestinationPort}";
}

public enum GlintLogLevel
{
    Debug,
    Info,
    Warn,
    Error
}

public sealed class LogEntryItem
{
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
    public GlintLogLevel Level { get; set; } = GlintLogLevel.Info;
    public string Source { get; set; } = "GlintBox";
    public string Message { get; set; } = string.Empty;
}

public sealed class DiagnosticCheckItem
{
    public string Name { get; set; } = string.Empty;
    public bool Passed { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string? Detail { get; set; }
}

public sealed class DiagnosticReport
{
    public DateTimeOffset GeneratedAt { get; set; } = DateTimeOffset.Now;
    public string? ExitIp { get; set; }
    public string? ExitCountryCode { get; set; }
    public string? ExitLocation { get; set; }
    public List<DiagnosticCheckItem> Items { get; set; } = new();
}

public sealed class ClaudeProbeResult
{
    public bool Success { get; set; }
    public int HttpStatusCode { get; set; }
    public long LatencyMs { get; set; }
    public string? ExitIp { get; set; }
    public string? ExitCountryCode { get; set; }
    public string? ExitCountryName { get; set; }
    public string? ExitCity { get; set; }
    public string? ExitAsn { get; set; }
    public string? ExitOrg { get; set; }
    public string? ExitTimezone { get; set; }
    public string? CloudflareIp { get; set; }
    public string? CloudflareLoc { get; set; }
    public string? CloudflareColo { get; set; }
    public bool? IsDatacenter { get; set; }
    public bool? IsProxyOrVpn { get; set; }
    public string IpPurityLabel { get; set; } = "未检测到 IP 类型";
    public bool ExitedViaIpv4 { get; set; }
    public bool RegionMismatch { get; set; }
    public bool IsRestrictedRegion { get; set; }
    public string Message { get; set; } = string.Empty;
    public List<string> Warnings { get; set; } = new();
}

public sealed class PortConflictResult
{
    public int Port { get; set; }
    public bool IsInUse { get; set; }
    public int? OwningPid { get; set; }
    public string? OwningProcessName { get; set; }
    public int SuggestedPort { get; set; }
}

public sealed class ProcessEntry
{
    public int Pid { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? ExecutablePath { get; set; }
}
