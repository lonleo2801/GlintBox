using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GlintBox.Remote.Core.Models;
using GlintBox.Remote.Core.Relay;

namespace GlintBox.RemoteHost.Relay;

/// <summary>
/// Persistent Host-side IPv4 UDP multiplexer that keeps NAT mappings warm via periodic
/// STUN probes to the relay server and executes simultaneous UDP hole punching on the
/// exact same bound UdpClient before escalating to GlintUdpTunnel.
/// </summary>
public sealed class RelayHostUdpMux : IDisposable
{
    private const string UdpProbePrefix = "GLINTBOX_UDP_PROBE_V1|";

    private sealed class PendingPunch : IDisposable
    {
        private readonly RelayHostUdpMux _owner;
        private readonly object _stateLock = new();
        private readonly byte[] _punchAckPacket;
        private CancellationTokenSource? _cts;
        private IPEndPoint _remoteEp;
        private bool _gotPunch;
        private bool _promoted;
        private bool _disposed;

        public uint ConnId { get; }
        public string SessionId { get; }
        public byte[] CookieBytes { get; }
        public IReadOnlyList<IPEndPoint> CandidateEndPoints { get; }
        public string ClientDeviceId { get; }
        public string ClientDeviceName { get; }
        public string ClientObservedIp { get; }
        public IPEndPoint RemoteEndPoint { get { lock (_stateLock) return _remoteEp; } }
        public bool GotPunch { get { lock (_stateLock) return _gotPunch; } }

        public PendingPunch(
            RelayHostUdpMux owner,
            uint connId,
            string sessionId,
            byte[] cookieBytes,
            IReadOnlyList<IPEndPoint> candidateEps,
            string clientDeviceId,
            string clientDeviceName,
            string clientObservedIp)
        {
            _owner = owner;
            ConnId = connId;
            SessionId = sessionId;
            CookieBytes = cookieBytes;
            CandidateEndPoints = candidateEps;
            _remoteEp = candidateEps[0];
            ClientDeviceId = clientDeviceId;
            ClientDeviceName = clientDeviceName;
            ClientObservedIp = clientObservedIp;
            _punchAckPacket = GlintUdpProtocol.BuildPacket(
                GlintUdpProtocol.TypePunchAck, connId, 0, 0, 0, 512, cookieBytes);
        }

        public void AttachCts(CancellationTokenSource cts)
        {
            lock (_stateLock)
            {
                _cts = cts;
            }
        }

        public void Cancel()
        {
            CancellationTokenSource? c;
            lock (_stateLock)
            {
                c = _cts;
            }
            try { c?.Cancel(); } catch { }
        }

        public void MarkPunchReceived(IPEndPoint remoteEp)
        {
            lock (_stateLock)
            {
                if (_disposed || _promoted) return;
                _gotPunch = true;
                _remoteEp = remoteEp;
            }
            _ = _owner.SendDatagramAsync(_punchAckPacket, _punchAckPacket.Length, remoteEp);
            _ = _owner.SendDatagramAsync(_punchAckPacket, _punchAckPacket.Length, remoteEp);
        }

        public bool TryPromote(IPEndPoint remoteEp, out IPEndPoint activeEp)
        {
            lock (_stateLock)
            {
                if (_disposed || _promoted)
                {
                    activeEp = _remoteEp;
                    return false;
                }
                _promoted = true;
                _remoteEp = remoteEp;
                activeEp = remoteEp;
            }
            _ = _owner.SendDatagramAsync(_punchAckPacket, _punchAckPacket.Length, activeEp);
            Cancel();
            return true;
        }

        public void Dispose()
        {
            CancellationTokenSource? c;
            lock (_stateLock)
            {
                if (_disposed) return;
                _disposed = true;
                c = _cts;
                _cts = null;
            }
            try { c?.Cancel(); } catch { }
            try { c?.Dispose(); } catch { }
        }
    }

    private sealed class ActiveMuxSession
    {
        public required uint ConnId { get; init; }
        public required byte[] CookieBytes { get; init; }
        public required byte[] PunchAckPacket { get; init; }
        public GlintUdpTunnel Tunnel { get; set; } = null!;
        public IPEndPoint RemoteEndPoint { get; set; } = new(IPAddress.Any, 0);
    }

    private readonly UdpClient _udp;
    private readonly IPEndPoint _relayUdpEp;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, uint> _sessionToConnId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<uint, PendingPunch> _pendingPunches = new();
    private readonly ConcurrentDictionary<uint, ActiveMuxSession> _activeSessions = new();
    private readonly object _stunLock = new();
    private string? _pendingStunNonce;
    private TaskCompletionSource<string?>? _pendingStunTcs;
    private int _disposed;
    private readonly Task _recvTask;

    public string? LastObservedEndpoint { get; private set; }
    public List<string> LocalUdpEndpoints => RelayWireClient.GetLocalUdpEndpoints(_udp);

    public event Action<GlintUdpStream, IPEndPoint, string, string, string>? IncomingP2pTunnelReady;
    public event Action<string>? LogMessage;

    private RelayHostUdpMux(UdpClient udp, IPEndPoint relayUdpEp)
    {
        _udp = udp;
        _relayUdpEp = relayUdpEp;
        _recvTask = Task.Run(() => ReceiveLoopAsync(_cts.Token));
    }

    public static async Task<RelayHostUdpMux?> TryCreateAsync(
        string serverAddress,
        int udpPort,
        CancellationToken ct = default)
    {
        if (udpPort <= 0) return null;
        var relayEp = await RelayWireClient.ResolveUdpEndPointAsync(
            serverAddress, udpPort, AddressFamily.InterNetwork, ct).ConfigureAwait(false);
        if (relayEp is null) return null;

        UdpClient? udp = null;
        try
        {
            udp = RelayWireClient.CreateDirectUdpClient(relayEp);
            try
            {
                udp.Client.SendBufferSize = 1024 * 1024;
                udp.Client.ReceiveBufferSize = 1024 * 1024;
            }
            catch
            {
            }

            var mux = new RelayHostUdpMux(udp, relayEp);
            var ep = await mux.ProbeEndpointAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(ep))
            {
                mux.Dispose();
                return null;
            }
            return mux;
        }
        catch
        {
            try { udp?.Dispose(); } catch { }
            return null;
        }
    }

    public async Task<string?> ProbeEndpointAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return null;

        var nonce = Guid.NewGuid().ToString("N")[..12];
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stunLock)
        {
            _pendingStunNonce = nonce;
            _pendingStunTcs?.TrySetResult(null);
            _pendingStunTcs = tcs;
        }

        try
        {
            var probe = Encoding.UTF8.GetBytes($"{UdpProbePrefix}{nonce}");
            await _udp.SendAsync(probe, _relayUdpEp, ct).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1800));
            using var reg = timeoutCts.Token.Register(() => tcs.TrySetResult(LastObservedEndpoint));
            var ep = await tcs.Task.ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(ep))
            {
                LastObservedEndpoint = ep;
            }
            return ep;
        }
        catch
        {
            return LastObservedEndpoint;
        }
        finally
        {
            lock (_stunLock)
            {
                if (string.Equals(_pendingStunNonce, nonce, StringComparison.Ordinal))
                {
                    _pendingStunNonce = null;
                    _pendingStunTcs = null;
                }
            }
        }
    }

    public void StartPunch(
        string sessionId,
        string? clientUdpEndpoint,
        string punchCookie,
        string clientDeviceId,
        string clientDeviceName,
        string clientObservedIp,
        TimeSpan duration,
        IReadOnlyList<string>? extraClientUdpEndpoints = null)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (string.IsNullOrWhiteSpace(punchCookie)) return;

        var rawList = new List<string>();
        if (!string.IsNullOrWhiteSpace(clientUdpEndpoint)) rawList.Add(clientUdpEndpoint);
        if (extraClientUdpEndpoints is not null) rawList.AddRange(extraClientUdpEndpoints);

        var candidateEps = new List<IPEndPoint>();
        var seenEps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawList)
        {
            if (!RelayEndpointHelper.TryParseHostPort(raw, out var host, out var port, out _)) continue;
            if (port is <= 0 or > 65535) continue;

            IPAddress? targetIp = null;
            if (IPAddress.TryParse(host, out var literal))
            {
                if (literal.AddressFamily == _udp.Client.AddressFamily)
                {
                    targetIp = literal;
                }
            }
            else
            {
                try
                {
                    var addrs = Dns.GetHostAddresses(host);
                    targetIp = addrs.FirstOrDefault(a => a.AddressFamily == _udp.Client.AddressFamily)
                               ?? addrs.FirstOrDefault();
                }
                catch
                {
                }
            }

            if (targetIp is not null)
            {
                var ep = new IPEndPoint(targetIp, port);
                if (seenEps.Add(ep.ToString()))
                {
                    candidateEps.Add(ep);
                }
            }
        }

        if (candidateEps.Count == 0) return;

        var connId = GlintUdpProtocol.ComputeConnId(sessionId);
        var cookieBytes = Encoding.UTF8.GetBytes(punchCookie.Trim());
        var punchPacket = GlintUdpProtocol.BuildPacket(
            GlintUdpProtocol.TypePunch, connId, 0, 0, 0, 512, cookieBytes);

        var pending = new PendingPunch(
            this,
            connId,
            sessionId,
            cookieBytes,
            candidateEps,
            clientDeviceId,
            clientDeviceName,
            clientObservedIp);

        var punchCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        punchCts.CancelAfter(duration);
        pending.AttachCts(punchCts);

        if (!_pendingPunches.TryAdd(connId, pending))
        {
            pending.Dispose();
            return;
        }
        _sessionToConnId[sessionId] = connId;

        var targetSummary = string.Join(", ", candidateEps.Take(3));
        LogMessage?.Invoke($"开始向 {clientDeviceName} ({targetSummary}) 发起 UDP P2P 打洞");

        _ = Task.Run(async () =>
        {
            try
            {
                while (!punchCts.IsCancellationRequested)
                {
                    if (pending.GotPunch)
                    {
                        await SendDatagramAsync(punchPacket, punchPacket.Length, pending.RemoteEndPoint).ConfigureAwait(false);
                    }
                    else
                    {
                        foreach (var ep in pending.CandidateEndPoints)
                        {
                            await SendDatagramAsync(punchPacket, punchPacket.Length, ep).ConfigureAwait(false);
                        }
                    }
                    await Task.Delay(80, punchCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                if (_pendingPunches.TryRemove(connId, out var removed))
                {
                    _sessionToConnId.TryRemove(sessionId, out _);
                    removed.Dispose();
                }
            }
        }, CancellationToken.None);
    }

    public void CancelPunch(string sessionId)
    {
        if (_sessionToConnId.TryRemove(sessionId, out var connId) &&
            _pendingPunches.TryRemove(connId, out var pending))
        {
            pending.Cancel();
            pending.Dispose();
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var recv = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                var buf = recv.Buffer;
                if (buf.Length == 0) continue;

                // 1. STUN reflection JSON from relay server
                if (buf[0] == (byte)'{')
                {
                    TryHandleStunResponse(buf);
                    continue;
                }

                // 2. GlintUdpProtocol datagram
                if (!GlintUdpProtocol.TryParseHeader(
                        buf,
                        out var type,
                        out var connId,
                        out _,
                        out _,
                        out _,
                        out _,
                        out var payloadLen))
                {
                    continue;
                }

                if (_activeSessions.TryGetValue(connId, out var active))
                {
                    if (type == GlintUdpProtocol.TypePunch &&
                        buf.AsSpan(GlintUdpProtocol.HeaderSize, payloadLen).SequenceEqual(active.CookieBytes))
                    {
                        active.RemoteEndPoint = recv.RemoteEndPoint;
                        _ = SendDatagramAsync(active.PunchAckPacket, active.PunchAckPacket.Length, recv.RemoteEndPoint);
                    }
                    active.Tunnel.OnDatagramReceived(buf);
                    continue;
                }

                if (_pendingPunches.TryGetValue(connId, out var pending))
                {
                    var payload = buf.AsSpan(GlintUdpProtocol.HeaderSize, payloadLen);
                    if (type == GlintUdpProtocol.TypePunch)
                    {
                        if (!payload.SequenceEqual(pending.CookieBytes)) continue;
                        pending.MarkPunchReceived(recv.RemoteEndPoint);
                    }
                    else if (type == GlintUdpProtocol.TypePunchAck)
                    {
                        if (!payload.SequenceEqual(pending.CookieBytes)) continue;
                        if (pending.TryPromote(recv.RemoteEndPoint, out var activeEp))
                        {
                            PromotePendingToTunnel(pending, activeEp, initialPacket: null);
                        }
                    }
                    else if (type == GlintUdpProtocol.TypeData && pending.GotPunch)
                    {
                        if (pending.TryPromote(recv.RemoteEndPoint, out var activeEp))
                        {
                            PromotePendingToTunnel(pending, activeEp, initialPacket: buf);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
            }
        }
    }

    private void PromotePendingToTunnel(PendingPunch pending, IPEndPoint activeEp, byte[]? initialPacket)
    {
        _pendingPunches.TryRemove(pending.ConnId, out _);
        _sessionToConnId.TryRemove(pending.SessionId, out _);

        var session = new ActiveMuxSession
        {
            ConnId = pending.ConnId,
            CookieBytes = pending.CookieBytes,
            PunchAckPacket = GlintUdpProtocol.BuildPacket(
                GlintUdpProtocol.TypePunchAck, pending.ConnId, 0, 0, 0, 512, pending.CookieBytes),
            RemoteEndPoint = activeEp
        };

        var tunnel = new GlintUdpTunnel(
            pending.ConnId,
            async (pkt, len) => await SendDatagramAsync(pkt, len, session.RemoteEndPoint).ConfigureAwait(false),
            onClosed: () => _activeSessions.TryRemove(pending.ConnId, out _));

        session.Tunnel = tunnel;
        _activeSessions[pending.ConnId] = session;

        if (initialPacket is not null)
        {
            tunnel.OnDatagramReceived(initialPacket);
        }

        LogMessage?.Invoke($"UDP P2P 打洞成功：{pending.ClientDeviceName} ({activeEp})");
        var stream = new GlintUdpStream(tunnel);
        IncomingP2pTunnelReady?.Invoke(
            stream,
            activeEp,
            pending.ClientDeviceId,
            pending.ClientDeviceName,
            pending.ClientObservedIp);
    }

    private void TryHandleStunResponse(byte[] buf)
    {
        try
        {
            using var doc = JsonDocument.Parse(buf);
            var nonce = doc.RootElement.TryGetProperty("nonce", out var nEl) && nEl.ValueKind == JsonValueKind.String
                ? nEl.GetString()
                : null;
            var ip = doc.RootElement.TryGetProperty("ip", out var ipEl) && ipEl.ValueKind == JsonValueKind.String
                ? ipEl.GetString()
                : null;
            var port = doc.RootElement.TryGetProperty("port", out var pEl) && pEl.TryGetInt32(out var p) ? p : 0;
            if (string.IsNullOrWhiteSpace(nonce) || string.IsNullOrWhiteSpace(ip) || port <= 0) return;

            TaskCompletionSource<string?>? tcs = null;
            lock (_stunLock)
            {
                if (string.Equals(_pendingStunNonce, nonce, StringComparison.Ordinal))
                {
                    tcs = _pendingStunTcs;
                }
            }
            tcs?.TrySetResult($"{ip}:{port}");
        }
        catch
        {
        }
    }

    private async ValueTask SendDatagramAsync(byte[] packet, int len, IPEndPoint ep)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try
        {
            await _udp.SendAsync(packet.AsMemory(0, len), ep).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _cts.Cancel(); } catch { }
        foreach (var kv in _pendingPunches)
        {
            if (_pendingPunches.TryRemove(kv.Key, out var p)) p.Dispose();
        }
        foreach (var kv in _activeSessions)
        {
            if (_activeSessions.TryRemove(kv.Key, out var s)) s.Tunnel.Dispose();
        }
        try { _udp.Dispose(); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
