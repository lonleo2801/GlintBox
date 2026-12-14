using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GlintBox.Remote.Core.Discovery;
using GlintBox.Remote.Core.Models;

namespace GlintBox.Remote.Core.Relay;

public sealed class RelayHelloInfo
{
    public string Type { get; set; } = string.Empty;
    public int Version { get; set; } = 1;
    public string Nonce { get; set; } = string.Empty;
    public string ObservedIp { get; set; } = string.Empty;
    public int UdpPort { get; set; }
}

public sealed class RelayHostPresence
{
    public string HostId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public bool Online { get; set; }
    public int ListenPort { get; set; } = 19789;
    public List<string> LanIps { get; set; } = new();
    public List<string> PublicIpv6s { get; set; } = new();
    public string? ObservedIp { get; set; }
    public string? UdpEndpoint { get; set; }
    public long LastSeenMs { get; set; }
}

public sealed class RelayHostsQueryResult
{
    public bool Ok { get; set; }
    public string ServerVersion { get; set; } = string.Empty;
    public string ObservedIp { get; set; } = string.Empty;
    public string? Message { get; set; }
    public int UdpPort { get; set; }
    public List<RelayHostPresence> Hosts { get; set; } = new();
}

public sealed class RelayRequestConnectResult
{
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

public sealed class RelayBoundTunnel : IDisposable
{
    public TcpClient Tcp { get; }
    public Stream Stream { get; }
    public string SessionId { get; }

    public RelayBoundTunnel(TcpClient tcp, Stream stream, string sessionId)
    {
        Tcp = tcp;
        Stream = stream;
        SessionId = sessionId;
    }

    public void Dispose()
    {
        try { Stream.Dispose(); } catch { }
        try { Tcp.Dispose(); } catch { }
    }
}

public sealed class RelayControlSocket : IDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private bool _detached;
    private bool _disposed;

    public TcpClient Tcp { get; }
    public Stream Stream { get; }
    public RelayHelloInfo Hello { get; }

    internal RelayControlSocket(TcpClient tcp, Stream stream, RelayHelloInfo hello)
    {
        Tcp = tcp;
        Stream = stream;
        Hello = hello;
    }

    public async Task WriteJsonAsync<T>(T message, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RelayWireClient.WriteJsonAsync(Stream, message, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task<JsonDocument?> ReadJsonAsync(CancellationToken ct = default) =>
        RelayWireClient.ReadJsonDocumentAsync(Stream, ct);

    public RelayBoundTunnel DetachAsBoundTunnel(string sessionId)
    {
        _detached = true;
        return new RelayBoundTunnel(Tcp, Stream, sessionId);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _writeLock.Dispose(); } catch { }
        if (!_detached)
        {
            try { Stream.Dispose(); } catch { }
            try { Tcp.Dispose(); } catch { }
        }
    }
}

public static class RelayWireClient
{
    public const int MaxControlFrameBytes = 65_536;
    private const string UdpProbePrefix = "GLINTBOX_UDP_PROBE_V1|";

    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string ComputeAuthMacBase64(string accessToken, string nonce, string msgType, string subjectId)
    {
        var key = Encoding.UTF8.GetBytes(accessToken);
        var payload = Encoding.UTF8.GetBytes($"glintbox-relay-v1|{nonce}|{msgType}|{subjectId}");
        return Convert.ToBase64String(HMACSHA256.HashData(key, payload));
    }

    public static byte[] BuildHostRegistrationPayloadBytes(string nonce, string hostId) =>
        Encoding.UTF8.GetBytes($"glintbox-relay-host|{nonce}|{hostId}");

    public static async Task<RelayControlSocket> ConnectAndReadHelloAsync(
        string serverAddress,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        if (!RelayEndpointHelper.TryParseHostPort(serverAddress, out var host, out var port, out var useTls))
        {
            throw new ArgumentException("中继服务器地址格式无效（请使用 IP:端口 或 域名:端口）");
        }

        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connCts.CancelAfter(timeout);

        var tcp = new TcpClient { NoDelay = true };
        Stream stream = Stream.Null;
        try
        {
            await tcp.ConnectAsync(host, port, connCts.Token).ConfigureAwait(false);
            stream = tcp.GetStream();

            if (useTls)
            {
                var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
                stream = ssl;
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, connCts.Token).ConfigureAwait(false);
            }

            using var doc = await ReadJsonDocumentAsync(stream, connCts.Token).ConfigureAwait(false)
                ?? throw new EndOfStreamException("中继服务器在发送欢迎握手前断开了连接");
            var hello = doc.RootElement.Deserialize<RelayHelloInfo>(JsonOpts);
            if (hello is null || !string.Equals(hello.Type, "hello", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(hello.Nonce))
            {
                throw new InvalidDataException("中继服务器返回了无效的 hello 握手包");
            }

            return new RelayControlSocket(tcp, stream, hello);
        }
        catch
        {
            try { stream.Dispose(); } catch { }
            try { tcp.Dispose(); } catch { }
            throw;
        }
    }

    public static async Task<RelayHostsQueryResult> QueryHostsAsync(
        string serverAddress,
        string accessToken,
        string clientId,
        IReadOnlyList<string> hostIds,
        CancellationToken ct = default)
    {
        using var conn = await ConnectAndReadHelloAsync(serverAddress, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        using var rpcCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        rpcCts.CancelAfter(TimeSpan.FromSeconds(5));

        var req = new
        {
            type = "query_hosts",
            clientId,
            hostIds,
            authMac = ComputeAuthMacBase64(accessToken, conn.Hello.Nonce, "query_hosts", clientId)
        };
        await conn.WriteJsonAsync(req, rpcCts.Token).ConfigureAwait(false);

        using var doc = await conn.ReadJsonAsync(rpcCts.Token).ConfigureAwait(false)
            ?? throw new EndOfStreamException("中继服务器未返回主机状态");
        var type = GetStringProp(doc.RootElement, "type");
        if (string.Equals(type, "error", StringComparison.Ordinal))
        {
            return new RelayHostsQueryResult
            {
                Ok = false,
                Message = GetStringProp(doc.RootElement, "message") ?? "中继查询失败"
            };
        }

        var res = doc.RootElement.Deserialize<RelayHostsQueryResult>(JsonOpts)
            ?? new RelayHostsQueryResult { Ok = false, Message = "无效的中继响应" };
        if (res.UdpPort <= 0)
        {
            res.UdpPort = conn.Hello.UdpPort;
        }
        return res;
    }

    public static async Task<RelayRequestConnectResult> RequestConnectAsync(
        string serverAddress,
        string accessToken,
        string clientId,
        string clientName,
        string targetHostId,
        string? clientUdpEndpoint = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? clientLanUdpEndpoints = null)
    {
        using var conn = await ConnectAndReadHelloAsync(serverAddress, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        using var rpcCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        rpcCts.CancelAfter(TimeSpan.FromSeconds(8));

        var req = new
        {
            type = "request_connect",
            clientId,
            clientName,
            targetHostId,
            clientUdpEndpoint = string.IsNullOrWhiteSpace(clientUdpEndpoint) ? null : clientUdpEndpoint.Trim(),
            clientLanUdpEndpoints = clientLanUdpEndpoints is { Count: > 0 } ? clientLanUdpEndpoints : null,
            authMac = ComputeAuthMacBase64(accessToken, conn.Hello.Nonce, "request_connect", targetHostId)
        };
        await conn.WriteJsonAsync(req, rpcCts.Token).ConfigureAwait(false);

        using var doc = await conn.ReadJsonAsync(rpcCts.Token).ConfigureAwait(false)
            ?? throw new EndOfStreamException("中继服务器未返回建链响应");
        var type = GetStringProp(doc.RootElement, "type");
        if (string.Equals(type, "error", StringComparison.Ordinal))
        {
            return new RelayRequestConnectResult
            {
                Ok = false,
                Message = GetStringProp(doc.RootElement, "message") ?? "中继建链请求被拒绝"
            };
        }

        return doc.RootElement.Deserialize<RelayRequestConnectResult>(JsonOpts)
            ?? new RelayRequestConnectResult { Ok = false, Message = "无效的中继建链响应" };
    }

    public static async Task<RelayBoundTunnel> BindDataTunnelAsync(
        string serverAddress,
        string accessToken,
        string sessionId,
        string role,
        string bindToken,
        TimeSpan? bindTimeout = null,
        CancellationToken ct = default)
    {
        var timeout = bindTimeout ?? TimeSpan.FromSeconds(12);
        var conn = await ConnectAndReadHelloAsync(serverAddress, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
        try
        {
            using var bindCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bindCts.CancelAfter(timeout);

            var req = new
            {
                type = "bind_tunnel",
                sessionId,
                role,
                bindToken,
                authMac = ComputeAuthMacBase64(accessToken, conn.Hello.Nonce, "bind_tunnel", sessionId)
            };
            await conn.WriteJsonAsync(req, bindCts.Token).ConfigureAwait(false);

            using var doc = await conn.ReadJsonAsync(bindCts.Token).ConfigureAwait(false)
                ?? throw new EndOfStreamException("等待对端加入中继隧道时连接关闭");

            var type = GetStringProp(doc.RootElement, "type");
            var ok = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            var message = GetStringProp(doc.RootElement, "message");

            if (!string.Equals(type, "bound", StringComparison.Ordinal) || !ok)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(message) ? "中继隧道绑定失败" : message);
            }

            // ZERO OVER-READ: do not touch conn.Stream again before returning it!
            return conn.DetachAsBoundTunnel(sessionId);
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    private static readonly string[] IgnoredTunAdapterKeywords =
    {
        "glintboxtun", "wintun", "sing-tun", "utun", "wireguard", "tailscale",
        "zerotier", "bluetooth", "personal area network", "vethernet", "vmware", "virtualbox"
    };

    public static void DisableWindowsUdpConnReset(UdpClient udp)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            const int SioUdpConnreset = -1744830452;
            udp.Client.IOControl(SioUdpConnreset, new byte[] { 0, 0, 0, 0 }, null);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Creates an IPv4 UdpClient pinned directly to the active physical NIC via IP_UNICAST_IF
    /// and local interface IP binding so UDP STUN probes and P2P packets bypass GlintBoxTun.
    /// </summary>
    public static UdpClient CreateDirectUdpClient(IPEndPoint targetEndPoint)
    {
        if (OperatingSystem.IsWindows() &&
            targetEndPoint.AddressFamily == AddressFamily.InterNetwork &&
            !IPAddress.IsLoopback(targetEndPoint.Address))
        {
            try
            {
                IPAddress? bestIp = null;
                var bestIfIdx = -1;
                var bestHasGateway = false;

                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                    var desc = $"{ni.Name} {ni.Description}";
                    if (IgnoredTunAdapterKeywords.Any(kw => desc.Contains(kw, StringComparison.OrdinalIgnoreCase))) continue;

                    var props = ni.GetIPProperties();
                    var hasGateway = props.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(g.Address));
                    var ipv4Props = props.GetIPv4Properties();
                    if (ipv4Props is null) continue;

                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        var b = ua.Address.GetAddressBytes();
                        if (b[0] == 127 || (b[0] == 169 && b[1] == 254)) continue;
                        if (b[0] == 100 && b[1] is >= 64 and <= 127) continue;

                        if (bestIp is null || (!bestHasGateway && hasGateway))
                        {
                            bestIp = ua.Address;
                            bestIfIdx = ipv4Props.Index;
                            bestHasGateway = hasGateway;
                        }
                        break;
                    }
                }

                if (bestIp is not null && bestIfIdx > 0)
                {
                    var directUdp = new UdpClient(AddressFamily.InterNetwork);
                    DisableWindowsUdpConnReset(directUdp);
                    try
                    {
                        const SocketOptionName IpUnicastIf = (SocketOptionName)31;
                        directUdp.Client.SetSocketOption(
                            SocketOptionLevel.IP,
                            IpUnicastIf,
                            IPAddress.HostToNetworkOrder(bestIfIdx));
                        directUdp.Client.Bind(new IPEndPoint(bestIp, 0));
                        return directUdp;
                    }
                    catch
                    {
                        directUdp.Dispose();
                    }
                }
            }
            catch
            {
            }
        }

        var fallback = new UdpClient(targetEndPoint.AddressFamily);
        DisableWindowsUdpConnReset(fallback);
        return fallback;
    }

    public static List<string> GetLocalUdpEndpoints(UdpClient udp)
    {
        try
        {
            if (udp.Client.LocalEndPoint is not IPEndPoint lep || lep.Port <= 0)
            {
                return new List<string>();
            }

            if (lep.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.Any.Equals(lep.Address) &&
                !IPAddress.IsLoopback(lep.Address))
            {
                return new List<string> { $"{lep.Address}:{lep.Port}" };
            }

            return LanDiscoveryResponder.GetLanIpv4Addresses()
                .Take(6)
                .Select(ip => $"{ip}:{lep.Port}")
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    public static async Task<IPEndPoint?> ResolveUdpEndPointAsync(
        string serverAddress,
        int udpPortOverride = 0,
        AddressFamily preferredFamily = AddressFamily.InterNetwork,
        CancellationToken ct = default)
    {
        if (!RelayEndpointHelper.TryParseHostPort(serverAddress, out var host, out var tcpPort, out _))
        {
            return null;
        }

        var port = udpPortOverride > 0 ? udpPortOverride : tcpPort;
        if (port is <= 0 or > 65535) return null;

        if (IPAddress.TryParse(host, out var literalIp))
        {
            return new IPEndPoint(literalIp, port);
        }

        var addrs = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        var chosen = addrs.FirstOrDefault(a => a.AddressFamily == preferredFamily)
                     ?? addrs.FirstOrDefault();
        return chosen is not null ? new IPEndPoint(chosen, port) : null;
    }

    public static async Task<string?> ProbeUdpEndpointAsync(string serverAddress, int udpPortOverride = 0, CancellationToken ct = default)
    {
        if (!RelayEndpointHelper.TryParseHostPort(serverAddress, out var host, out var tcpPort, out _))
        {
            return null;
        }

        var port = udpPortOverride > 0 ? udpPortOverride : tcpPort;
        if (port is <= 0 or > 65535) return null;

        try
        {
            using var udp = IPAddress.TryParse(host, out var literalIp)
                ? new UdpClient(literalIp.AddressFamily)
                : new UdpClient(AddressFamily.InterNetwork);
            DisableWindowsUdpConnReset(udp);
            return await ProbeUdpOnSocketAsync(udp, serverAddress, port, ct).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<string?> ProbeUdpOnSocketAsync(
        UdpClient udp,
        string serverAddress,
        int udpPortOverride = 0,
        CancellationToken ct = default)
    {
        try
        {
            DisableWindowsUdpConnReset(udp);
            var targetEp = await ResolveUdpEndPointAsync(
                serverAddress,
                udpPortOverride,
                udp.Client.AddressFamily,
                ct).ConfigureAwait(false);
            if (targetEp is null) return null;

            var nonce = Guid.NewGuid().ToString("N")[..12];
            var probe = Encoding.UTF8.GetBytes($"{UdpProbePrefix}{nonce}");
            await udp.SendAsync(probe, probe.Length, targetEp).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1800));
            while (!timeoutCts.IsCancellationRequested)
            {
                var recv = await udp.ReceiveAsync(timeoutCts.Token).ConfigureAwait(false);
                try
                {
                    using var doc = JsonDocument.Parse(recv.Buffer);
                    var respNonce = GetStringProp(doc.RootElement, "nonce");
                    if (!string.Equals(respNonce, nonce, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    var ip = GetStringProp(doc.RootElement, "ip");
                    var mappedPort = doc.RootElement.TryGetProperty("port", out var pEl) && pEl.TryGetInt32(out var p) ? p : 0;
                    return !string.IsNullOrWhiteSpace(ip) && mappedPort > 0 ? $"{ip}:{mappedPort}" : null;
                }
                catch
                {
                }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    public static async Task WriteJsonAsync<T>(Stream stream, T message, CancellationToken ct = default)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, JsonOpts);
        if (payload.Length == 0 || payload.Length > MaxControlFrameBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(message));
        }
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), (uint)payload.Length);
        Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<JsonDocument?> ReadJsonDocumentAsync(Stream stream, CancellationToken ct = default)
    {
        var lenBuf = new byte[4];
        if (!await ReadExactOrEofAsync(stream, lenBuf, ct).ConfigureAwait(false))
        {
            return null;
        }

        var len = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
        if (len == 0 || len > MaxControlFrameBytes)
        {
            throw new InvalidDataException($"Invalid relay frame length: {len}");
        }

        var payload = new byte[(int)len];
        if (!await ReadExactOrEofAsync(stream, payload, ct).ConfigureAwait(false))
        {
            throw new EndOfStreamException("Unexpected EOF while reading relay frame payload");
        }

        return JsonDocument.Parse(payload);
    }

    private static async Task<bool> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (offset == 0) return false;
                throw new EndOfStreamException("Unexpected EOF during relay frame read");
            }
            offset += n;
        }
        return true;
    }

    private static string? GetStringProp(JsonElement obj, string propName) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(propName, out var el) &&
        el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
}
