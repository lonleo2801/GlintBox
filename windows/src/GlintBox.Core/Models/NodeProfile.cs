using System.Text.Json;

namespace GlintBox.Core.Models;

public enum NodeProtocol
{
    Vless,
    Vmess,
    Trojan,
    Shadowsocks,
    Hysteria2,
    Tuic,
    AnyTls,
    WireGuard,
    Socks5,
    Http
}

public sealed class TransportOptions
{
    public string Network { get; set; } = "tcp"; // tcp, ws, grpc, httpupgrade, http
    public string? Host { get; set; }
    public string? Path { get; set; }
    public string? ServiceName { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
}

public sealed class TlsOptions
{
    public bool Enabled { get; set; }
    public string? ServerName { get; set; }
    public bool Insecure { get; set; }
    public List<string>? Alpn { get; set; }
    public string? Fingerprint { get; set; }
    public bool RealityEnabled { get; set; }
    public string? RealityPublicKey { get; set; }
    public string? RealityShortId { get; set; }
}

public sealed class WireGuardOptions
{
    public string? PrivateKey { get; set; }
    public string? PeerPublicKey { get; set; }
    public string? PreSharedKey { get; set; }
    public List<string> LocalAddresses { get; set; } = new() { "10.0.0.2/32" };
    public List<int>? Reserved { get; set; }
    public int Mtu { get; set; } = 1408;
}

public sealed class NodeProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "未命名节点";
    public NodeProtocol Protocol { get; set; }
    public string Server { get; set; } = string.Empty;
    public int Port { get; set; }
    public string? SubscriptionId { get; set; }
    public string? RegionCode { get; set; }
    public string? RegionDisplay { get; set; }
    public bool IsStarred { get; set; }
    public int? LastLatencyMs { get; set; }
    public double? LastSpeedMbps { get; set; }
    public DateTimeOffset? LastTestedAt { get; set; }
    public string? LastVerifiedExitIp { get; set; }
    public string? LastIpPurityLabel { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    // Credentials & protocol options
    public string? Uuid { get; set; }
    public string? Password { get; set; }
    public string? Username { get; set; }
    public string? Method { get; set; }
    public string? Flow { get; set; }
    public int AlterId { get; set; }
    public string? PacketEncoding { get; set; }

    // Hysteria2 / TUIC
    public int? UpMbps { get; set; }
    public int? DownMbps { get; set; }
    public string? ObfsType { get; set; }
    public string? ObfsPassword { get; set; }
    public string? CongestionControl { get; set; }
    public string? UdpRelayMode { get; set; }

    public TransportOptions Transport { get; set; } = new();
    public TlsOptions Tls { get; set; } = new();
    public WireGuardOptions? WireGuard { get; set; }

    /// <summary>
    /// Preserves extra fields when imported from a raw sing-box JSON outbound.
    /// </summary>
    public Dictionary<string, JsonElement>? ExtraFields { get; set; }

    public string Tag => $"node_{Id}";
}
