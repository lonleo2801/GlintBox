namespace GlintBox.RelayServer;

public sealed class RelayServerOptions
{
    public string ListenIp { get; set; } = "::";
    public int TcpPort { get; set; } = 19790;
    public bool EnableUdpReflector { get; set; } = true;
    public int UdpPort { get; set; } = 19790;
    public string AccessToken { get; set; } = string.Empty;
    public int MaxPendingTunnels { get; set; } = 256;
    public int MaxActiveTunnels { get; set; } = 64;
    public TimeSpan HandshakeTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan PendingTunnelTtl { get; set; } = TimeSpan.FromSeconds(25);
    public TimeSpan TunnelIdleTimeout { get; set; } = TimeSpan.FromSeconds(90);
    public TimeSpan HostHeartbeatTimeout { get; set; } = TimeSpan.FromSeconds(65);
    public string? TlsCertPemPath { get; set; }
    public string? TlsKeyPemPath { get; set; }
    public bool Quiet { get; set; }
}
