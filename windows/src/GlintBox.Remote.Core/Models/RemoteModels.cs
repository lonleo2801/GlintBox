using System.Net;
using System.Web;

namespace GlintBox.Remote.Core.Models;

public sealed class RemoteDesktopSettings
{
    public bool Enabled { get; set; }
    public int ListenPort { get; set; } = 19789;
    public int DiscoveryPort { get; set; } = 19788;
    public bool AudioEnabled { get; set; } = true;
    public bool ClipboardSyncEnabled { get; set; } = true;
    public bool PreventSleepWhenEnabled { get; set; } = true;
    public bool DefaultPrivacyCurtain { get; set; }
    public int PreferredMaxWidth { get; set; } = 1280;
    public int PreferredMaxFps { get; set; } = 30;
    public int TargetBitrateKbps { get; set; } = 4000;

    // Stage 2: Self-hosted Signaling + Public IPv6 + E2E Encrypted Relay
    public bool RelayEnabled { get; set; }
    public string RelayServerAddress { get; set; } = string.Empty;
    public string RelayAccessToken { get; set; } = string.Empty;
    public bool AllowWanDirectIpv6 { get; set; } = true;
    public bool AllowWanUdpP2p { get; set; } = true;
    public bool RelayAutoCapBitrate { get; set; } = true;
    public int RelayMaxBitrateKbps { get; set; } = 3000;
}

public sealed class PairedRemoteDevice
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string PublicKeySpkiBase64 { get; set; } = string.Empty;
    public string PublicKeyFingerprintSha256 { get; set; } = string.Empty;
    public DateTimeOffset PairedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastSeenAtUtc { get; set; }
    public bool AllowControl { get; set; } = true;
}

public sealed class DisplayTargetInfo
{
    public string Id { get; set; } = string.Empty;
    public string Kind { get; set; } = "display";
    public string Title { get; set; } = string.Empty;
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int DpiX { get; set; } = 96;
    public int DpiY { get; set; } = 96;
    public bool IsPrimary { get; set; }
}

public sealed class ActiveSessionStatus
{
    public bool IsHostRunning { get; set; }
    public bool HasActiveClient { get; set; }
    public string? ClientDeviceId { get; set; }
    public string? ClientDeviceName { get; set; }
    public string TransportPath { get; set; } = "未连接";
    public bool PrivacyCurtainActive { get; set; }
    public bool AudioMuted { get; set; }
    public bool KeepAwakeActive { get; set; }
    public string? CurrentTargetId { get; set; }
    public string? CurrentTargetTitle { get; set; }
    public int FrameWidth { get; set; }
    public int FrameHeight { get; set; }
    public double CurrentFps { get; set; }
    public int CurrentBitrateKbps { get; set; }
    public long RttMs { get; set; }
    public bool DesktopLockedOrSecure { get; set; }
    public string CodecName { get; set; } = "H.264";
    public bool IsRelayed { get; set; }
    public bool RelayConnected { get; set; }
    public string RelayStatusText { get; set; } = "未启用中继";
    public string? ObservedPublicIp { get; set; }
}

public sealed class RemotePairingOffer
{
    public string HostId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public string CertFingerprintSha256 { get; set; } = string.Empty;
    public string Token { get; set; } = string.Empty;
    public string ShortCode { get; set; } = string.Empty;
    public int Port { get; set; } = 19789;
    public List<string> LanIps { get; set; } = new();
    public string? RelayServer { get; set; }
    public string? RelayToken { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }

    public string ToPairingUri()
    {
        var ipsCsv = string.Join(",", LanIps);
        var uri = $"glintbox-rd://pair?v=1" +
                  $"&hostId={Uri.EscapeDataString(HostId)}" +
                  $"&hostName={Uri.EscapeDataString(HostName)}" +
                  $"&fp={Uri.EscapeDataString(CertFingerprintSha256)}" +
                  $"&token={Uri.EscapeDataString(Token)}" +
                  $"&port={Port}" +
                  $"&ips={Uri.EscapeDataString(ipsCsv)}";
        if (!string.IsNullOrWhiteSpace(RelayServer))
        {
            uri += $"&relay={Uri.EscapeDataString(RelayServer.Trim())}";
        }
        if (!string.IsNullOrWhiteSpace(RelayToken))
        {
            uri += $"&rtok={Uri.EscapeDataString(RelayToken.Trim())}";
        }
        return uri;
    }

    public static RemotePairingOffer? TryParsePairingUri(string? rawUri, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawUri))
        {
            error = "配对内容为空";
            return null;
        }

        if (!Uri.TryCreate(rawUri.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, "glintbox-rd", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "pair", StringComparison.OrdinalIgnoreCase))
        {
            error = "不是有效的 GlintBox 远程桌面配对码";
            return null;
        }

        var query = HttpUtility.ParseQueryString(uri.Query);
        var hostId = query["hostId"]?.Trim() ?? string.Empty;
        var hostName = query["hostName"]?.Trim() ?? "Windows 主机";
        var fp = (query["fp"]?.Trim() ?? string.Empty).ToUpperInvariant();
        var token = query["token"]?.Trim() ?? string.Empty;
        var portStr = query["port"]?.Trim();
        var ipsStr = query["ips"]?.Trim() ?? string.Empty;
        var relayServer = query["relay"]?.Trim();
        var relayToken = query["rtok"]?.Trim();

        if (string.IsNullOrEmpty(hostId) || fp.Length != 64 || string.IsNullOrEmpty(token))
        {
            error = "配对二维码缺少必要字段或指纹格式无效";
            return null;
        }

        var port = int.TryParse(portStr, out var parsedPort) && parsedPort is >= 1 and <= 65535 ? parsedPort : 19789;
        var ips = ipsStr
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(ip => IPAddress.TryParse(ip, out _))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return new RemotePairingOffer
        {
            HostId = hostId,
            HostName = hostName,
            CertFingerprintSha256 = fp,
            Token = token,
            ShortCode = Security.RemoteIdentityStore.ComputeShortVerificationCode(fp, token),
            Port = port,
            LanIps = ips,
            RelayServer = string.IsNullOrWhiteSpace(relayServer) ? null : relayServer,
            RelayToken = string.IsNullOrWhiteSpace(relayToken) ? null : relayToken
        };
    }
}

public sealed class LanHostAnnouncement
{
    public int Version { get; set; } = 1;
    public string HostId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public int Port { get; set; } = 19789;
    public string FingerprintSha256 { get; set; } = string.Empty;
    public List<string> LanIps { get; set; } = new();
}

public sealed class PairedRemoteHost
{
    public string HostId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public string CertFingerprintSha256 { get; set; } = string.Empty;
    public int Port { get; set; } = 19789;
    public List<string> LanIps { get; set; } = new();
    public List<string> PublicIpv6s { get; set; } = new();
    public string? RelayServer { get; set; }
    public string? RelayToken { get; set; }
    public DateTimeOffset PairedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastConnectedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public static class RelayEndpointHelper
{
    public const int DefaultRelayPort = 19790;

    public static bool TryParseHostPort(string? raw, out string host, out int port, out bool useTls)
    {
        host = string.Empty;
        port = DefaultRelayPort;
        useTls = false;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith("tls://", StringComparison.OrdinalIgnoreCase))
        {
            useTls = true;
            trimmed = trimmed[6..].Trim();
        }
        else if (trimmed.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[6..].Trim();
        }

        var slashIdx = trimmed.IndexOf('/');
        if (slashIdx >= 0)
        {
            trimmed = trimmed[..slashIdx].Trim();
        }
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (!trimmed.StartsWith('[') && IPAddress.TryParse(trimmed, out _))
        {
            host = trimmed;
            port = useTls ? 443 : DefaultRelayPort;
            return true;
        }

        if (trimmed.StartsWith('['))
        {
            var closeBracket = trimmed.IndexOf(']');
            if (closeBracket <= 1)
            {
                return false;
            }
            var inner = trimmed[1..closeBracket].Trim();
            if (inner.Length == 0)
            {
                return false;
            }
            host = inner;
            if (closeBracket + 1 < trimmed.Length && trimmed[closeBracket + 1] == ':')
            {
                var portPart = trimmed[(closeBracket + 2)..];
                if (!int.TryParse(portPart, out var p) || p is < 1 or > 65535)
                {
                    return false;
                }
                port = p;
            }
            else if (useTls)
            {
                port = 443;
            }
            return true;
        }

        var firstColon = trimmed.IndexOf(':');
        var lastColon = trimmed.LastIndexOf(':');
        if (firstColon > 0 && firstColon == lastColon)
        {
            host = trimmed[..firstColon].Trim();
            var portPart = trimmed[(firstColon + 1)..].Trim();
            if (host.Length == 0 || !int.TryParse(portPart, out var p) || p is < 1 or > 65535)
            {
                return false;
            }
            port = p;
            return true;
        }

        if (firstColon >= 0)
        {
            return false;
        }

        host = trimmed;
        port = useTls ? 443 : DefaultRelayPort;
        return host.Length > 0;
    }
}
