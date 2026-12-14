using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GlintBox.RelayServer;

public static class RelayProtocol
{
    public const int ProtocolVersion = 1;
    public const string ServerVersion = "glintbox-relay/1.0";
    public const int MaxControlFrameBytes = 65_536;
    public const string UdpProbePrefix = "GLINTBOX_UDP_PROBE_V1|";

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static async Task<byte[]?> ReadFrameBytesAsync(Stream stream, int maxBytes = MaxControlFrameBytes, CancellationToken ct = default)
    {
        var lenBuf = new byte[4];
        var headerRead = await ReadExactOrEofAsync(stream, lenBuf, ct).ConfigureAwait(false);
        if (!headerRead)
        {
            return null;
        }

        var len = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
        if (len == 0 || len > maxBytes)
        {
            throw new InvalidDataException($"Invalid relay frame length: {len}");
        }

        var payload = new byte[(int)len];
        var bodyRead = await ReadExactOrEofAsync(stream, payload, ct).ConfigureAwait(false);
        if (!bodyRead)
        {
            throw new EndOfStreamException("Unexpected EOF while reading relay frame payload");
        }

        return payload;
    }

    public static async Task<JsonDocument?> ReadJsonDocumentAsync(Stream stream, int maxBytes = MaxControlFrameBytes, CancellationToken ct = default)
    {
        var bytes = await ReadFrameBytesAsync(stream, maxBytes, ct).ConfigureAwait(false);
        if (bytes is null)
        {
            return null;
        }

        return JsonDocument.Parse(bytes);
    }

    public static Task WriteJsonAsync<T>(Stream stream, T message, CancellationToken ct = default)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOpts);
        return WriteFrameBytesAsync(stream, payload, ct);
    }

    public static async Task WriteFrameBytesAsync(Stream stream, byte[] payload, CancellationToken ct = default)
    {
        if (payload.Length == 0 || payload.Length > MaxControlFrameBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), $"Frame payload length {payload.Length} out of range");
        }

        var packet = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(0, 4), (uint)payload.Length);
        Buffer.BlockCopy(payload, 0, packet, 4, payload.Length);
        await stream.WriteAsync(packet, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<bool> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (offset == 0)
                {
                    return false;
                }
                throw new EndOfStreamException("Unexpected EOF during relay frame read");
            }
            offset += n;
        }
        return true;
    }
}

public static class RelayAuth
{
    public static string BuildAuthMacPayload(string nonce, string msgType, string subjectId) =>
        $"glintbox-relay-v1|{nonce}|{msgType}|{subjectId}";

    public static string ComputeAuthMacBase64(string accessToken, string nonce, string msgType, string subjectId)
    {
        var key = Encoding.UTF8.GetBytes(accessToken);
        var data = Encoding.UTF8.GetBytes(BuildAuthMacPayload(nonce, msgType, subjectId));
        var mac = HMACSHA256.HashData(key, data);
        return Convert.ToBase64String(mac);
    }

    public static bool VerifyAuthMac(string accessToken, string nonce, string msgType, string subjectId, string? actualMacBase64)
    {
        if (string.IsNullOrEmpty(accessToken) ||
            string.IsNullOrWhiteSpace(nonce) ||
            string.IsNullOrWhiteSpace(actualMacBase64))
        {
            return false;
        }

        try
        {
            var expected = Convert.FromBase64String(ComputeAuthMacBase64(accessToken, nonce, msgType, subjectId));
            var actual = Convert.FromBase64String(actualMacBase64.Trim());
            return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch
        {
            return false;
        }
    }

    public static string BuildHostRegistrationPayload(string nonce, string hostId) =>
        $"glintbox-relay-host|{nonce}|{hostId}";

    public static bool VerifyHostEcdsaSignature(
        string? publicKeySpkiBase64,
        string expectedFingerprintSha256,
        string nonce,
        string hostId,
        string? signatureDerBase64)
    {
        if (string.IsNullOrWhiteSpace(publicKeySpkiBase64) ||
            string.IsNullOrWhiteSpace(expectedFingerprintSha256) ||
            expectedFingerprintSha256.Trim().Length != 64 ||
            string.IsNullOrWhiteSpace(signatureDerBase64))
        {
            return false;
        }

        try
        {
            var spki = Convert.FromBase64String(publicKeySpkiBase64.Trim());
            var sig = Convert.FromBase64String(signatureDerBase64.Trim());
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(spki, out _);
            var payload = Encoding.UTF8.GetBytes(BuildHostRegistrationPayload(nonce, hostId));
            return ecdsa.VerifyData(payload, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch
        {
            return false;
        }
    }

    public static bool FixedTimeEqualsUtf8(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
        {
            return false;
        }
        var ba = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }
}

public sealed class RelayHelloMessage
{
    public string Type { get; set; } = "hello";
    public int Version { get; set; } = RelayProtocol.ProtocolVersion;
    public string Nonce { get; set; } = string.Empty;
    public string ObservedIp { get; set; } = string.Empty;
    public int UdpPort { get; set; }
}

public sealed class RelayRegisterHostMessage
{
    public string Type { get; set; } = "register_host";
    public string HostId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public string CertFingerprintSha256 { get; set; } = string.Empty;
    public string PublicKeySpkiBase64 { get; set; } = string.Empty;
    public int ListenPort { get; set; } = 19789;
    public List<string> LanIps { get; set; } = new();
    public List<string> PublicIpv6s { get; set; } = new();
    public string? UdpEndpoint { get; set; }
    public List<string> LanUdpEndpoints { get; set; } = new();
    public string HostSignatureBase64 { get; set; } = string.Empty;
    public string AuthMac { get; set; } = string.Empty;
}

public sealed class RelayRegisteredMessage
{
    public string Type { get; set; } = "registered";
    public bool Ok { get; set; }
    public string ObservedIp { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
}

public sealed class RelayHeartbeatMessage
{
    public string Type { get; set; } = "heartbeat";
    public List<string>? LanIps { get; set; }
    public List<string>? PublicIpv6s { get; set; }
    public string? UdpEndpoint { get; set; }
    public List<string>? LanUdpEndpoints { get; set; }
}

public sealed class RelayHeartbeatAckMessage
{
    public string Type { get; set; } = "heartbeat_ack";
    public bool Ok { get; set; } = true;
}

public sealed class RelayIncomingConnectMessage
{
    public string Type { get; set; } = "incoming_connect";
    public string SessionId { get; set; } = string.Empty;
    public string BindToken { get; set; } = string.Empty;
    public string ClientDeviceId { get; set; } = string.Empty;
    public string ClientDeviceName { get; set; } = string.Empty;
    public string ClientObservedIp { get; set; } = string.Empty;
    public string? ClientUdpEndpoint { get; set; }
    public List<string> ClientLanUdpEndpoints { get; set; } = new();
    public string? PunchCookie { get; set; }
    public bool P2pEnabled { get; set; }
}

public sealed class RelayBindRelayNowMessage
{
    public string Type { get; set; } = "bind_relay_now";
    public string SessionId { get; set; } = string.Empty;
    public string BindToken { get; set; } = string.Empty;
}

public sealed class RelayQueryHostsMessage
{
    public string Type { get; set; } = "query_hosts";
    public string ClientId { get; set; } = string.Empty;
    public List<string> HostIds { get; set; } = new();
    public string AuthMac { get; set; } = string.Empty;
}

public sealed class RelayHostPresenceInfo
{
    public string HostId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public bool Online { get; set; }
    public int ListenPort { get; set; } = 19789;
    public List<string> LanIps { get; set; } = new();
    public List<string> PublicIpv6s { get; set; } = new();
    public string? ObservedIp { get; set; }
    public string? UdpEndpoint { get; set; }
    public List<string> LanUdpEndpoints { get; set; } = new();
    public long LastSeenMs { get; set; }
}

public sealed class RelayHostsStatusMessage
{
    public string Type { get; set; } = "hosts_status";
    public bool Ok { get; set; }
    public string ServerVersion { get; set; } = RelayProtocol.ServerVersion;
    public string ObservedIp { get; set; } = string.Empty;
    public string? Message { get; set; }
    public List<RelayHostPresenceInfo> Hosts { get; set; } = new();
}

public sealed class RelayRequestConnectMessage
{
    public string Type { get; set; } = "request_connect";
    public string ClientId { get; set; } = string.Empty;
    public string ClientName { get; set; } = string.Empty;
    public string TargetHostId { get; set; } = string.Empty;
    public string AuthMac { get; set; } = string.Empty;
    public string? ClientUdpEndpoint { get; set; }
    public List<string>? ClientLanUdpEndpoints { get; set; }
}

public sealed class RelayConnectReadyMessage
{
    public string Type { get; set; } = "connect_ready";
    public bool Ok { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? SessionId { get; set; }
    public string? BindToken { get; set; }
    public int HostListenPort { get; set; }
    public List<string> HostLanIps { get; set; } = new();
    public List<string> HostPublicIpv6s { get; set; } = new();
    public string? HostObservedIp { get; set; }
    public string? HostUdpEndpoint { get; set; }
    public List<string> HostLanUdpEndpoints { get; set; } = new();
    public string? PunchCookie { get; set; }
    public bool P2pEnabled { get; set; }
}

public sealed class RelayBindTunnelMessage
{
    public string Type { get; set; } = "bind_tunnel";
    public string SessionId { get; set; } = string.Empty;
    public string Role { get; set; } = string.Empty; // "host" | "client"
    public string BindToken { get; set; } = string.Empty;
    public string AuthMac { get; set; } = string.Empty;
}

public sealed class RelayBoundMessage
{
    public string Type { get; set; } = "bound";
    public bool Ok { get; set; }
    public string SessionId { get; set; } = string.Empty;
    public string? Message { get; set; }
}

public sealed class RelayErrorMessage
{
    public string Type { get; set; } = "error";
    public bool Ok { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class RelayUdpProbeResponse
{
    public string Nonce { get; set; } = string.Empty;
    public string Ip { get; set; } = string.Empty;
    public int Port { get; set; }
}
