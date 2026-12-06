namespace GlintBox.Core.Models;

public sealed class SubscriptionUserInfo
{
    public long? UploadBytes { get; set; }
    public long? DownloadBytes { get; set; }
    public long? TotalBytes { get; set; }
    public DateTimeOffset? ExpireAt { get; set; }

    public long UsedBytes => (UploadBytes ?? 0) + (DownloadBytes ?? 0);
    public long? RemainingBytes => TotalBytes.HasValue ? Math.Max(0, TotalBytes.Value - UsedBytes) : null;
    public double UsagePercentage => TotalBytes is > 0 ? Math.Clamp((double)UsedBytes / TotalBytes.Value * 100.0, 0, 100) : 0;
}

public sealed class SubscriptionProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "新订阅";
    public string Url { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public int AutoUpdateHours { get; set; } = 24;
    public bool UseProxyToUpdate { get; set; }
    public bool AllowInsecureTls { get; set; }
    public DateTimeOffset? LastUpdatedAt { get; set; }
    public string? LastError { get; set; }
    public string? FormatDetected { get; set; }
    public SubscriptionUserInfo? UserInfo { get; set; }
}
