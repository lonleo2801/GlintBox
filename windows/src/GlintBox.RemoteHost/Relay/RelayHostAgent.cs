using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text.Json;
using GlintBox.Remote.Core.Discovery;
using GlintBox.Remote.Core.Models;
using GlintBox.Remote.Core.Relay;
using GlintBox.Remote.Core.Security;

namespace GlintBox.RemoteHost.Relay;

public sealed class RelayHostAgent : IDisposable
{
    private sealed class PendingP2pMeta : IDisposable
    {
        public required CancellationTokenSource PunchCts { get; init; }
        public required string ClientDeviceId { get; init; }
        public required string ClientDeviceName { get; init; }
        public required string ClientObservedIp { get; init; }

        public void Dispose()
        {
            try { PunchCts.Cancel(); } catch { }
            try { PunchCts.Dispose(); } catch { }
        }
    }

    private readonly RemoteIdentityStore _identity;
    private readonly object _configLock = new();
    private readonly ConcurrentDictionary<string, PendingP2pMeta> _pendingP2p = new(StringComparer.Ordinal);

    private CancellationTokenSource? _agentCts;
    private CancellationTokenSource? _cycleCts;
    private Task? _loopTask;
    private RelayHostUdpMux? _udpMux;

    private bool _enabled;
    private string _serverAddress = string.Empty;
    private string _accessToken = string.Empty;
    private int _listenPort = 19789;
    private bool _allowWanUdpP2p = true;
    private bool _disposed;

    public event Action<bool, string, string?>? StateChanged;
    public event Action<RelayBoundTunnel, string, string, string>? IncomingRelayTunnelBound;
    public event Action<GlintUdpStream, IPEndPoint, string, string, string>? IncomingP2pTunnelReady;
    public event Action<string>? LogMessage;

    public RelayHostAgent(RemoteIdentityStore identity)
    {
        _identity = identity;
    }

    public void Configure(RemoteDesktopSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Configure(settings.RelayEnabled, settings.RelayServerAddress, settings.RelayAccessToken, settings.ListenPort, settings.AllowWanUdpP2p);
    }

    public void Configure(bool enabled, string? serverAddress, string? accessToken, int listenPort, bool allowWanUdpP2p = true)
    {
        var nextAddr = serverAddress?.Trim() ?? string.Empty;
        var nextToken = accessToken?.Trim() ?? string.Empty;
        var nextPort = Math.Clamp(listenPort, 1024, 65535);
        var nextEnabled = enabled && !string.IsNullOrWhiteSpace(nextAddr) && !string.IsNullOrWhiteSpace(nextToken);

        CancellationTokenSource? cycleToCancel = null;
        lock (_configLock)
        {
            if (_disposed) return;

            var changed = _enabled != nextEnabled ||
                          !string.Equals(_serverAddress, nextAddr, StringComparison.Ordinal) ||
                          !string.Equals(_accessToken, nextToken, StringComparison.Ordinal) ||
                          _listenPort != nextPort ||
                          _allowWanUdpP2p != allowWanUdpP2p;

            _enabled = nextEnabled;
            _serverAddress = nextAddr;
            _accessToken = nextToken;
            _listenPort = nextPort;
            _allowWanUdpP2p = allowWanUdpP2p;

            if (!changed && _loopTask is not null)
            {
                return;
            }

            if (_agentCts is null)
            {
                _agentCts = new CancellationTokenSource();
                _loopTask = Task.Run(() => RunSupervisorLoopAsync(_agentCts.Token));
            }
            else
            {
                cycleToCancel = _cycleCts;
            }
        }

        try { cycleToCancel?.Cancel(); } catch { }

        if (!nextEnabled)
        {
            var reason = enabled && (string.IsNullOrWhiteSpace(nextAddr) || string.IsNullOrWhiteSpace(nextToken))
                ? "已开启中继但缺少服务器地址或密钥"
                : "未启用中继";
            StateChanged?.Invoke(false, reason, null);
        }
    }

    private async Task RunSupervisorLoopAsync(CancellationToken agentCt)
    {
        var backoffMs = 2000;
        while (!agentCt.IsCancellationRequested)
        {
            bool enabled;
            string addr;
            string token;
            int port;
            bool allowUdpP2p;
            CancellationTokenSource cycleCts;

            lock (_configLock)
            {
                enabled = _enabled;
                addr = _serverAddress;
                token = _accessToken;
                port = _listenPort;
                allowUdpP2p = _allowWanUdpP2p;
                _cycleCts?.Dispose();
                _cycleCts = CancellationTokenSource.CreateLinkedTokenSource(agentCt);
                cycleCts = _cycleCts;
            }

            if (!enabled)
            {
                try
                {
                    await Task.Delay(Timeout.Infinite, cycleCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                backoffMs = 2000;
                continue;
            }

            var registeredOk = false;
            try
            {
                StateChanged?.Invoke(false, $"正在连接中继 {addr} ...", null);
                registeredOk = await RunSingleControlSessionAsync(addr, token, port, allowUdpP2p, cycleCts.Token).ConfigureAwait(false);
                if (registeredOk)
                {
                    backoffMs = 2000;
                }
            }
            catch (OperationCanceledException) when (agentCt.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Config changed; restart immediately
                backoffMs = 500;
            }
            catch (Exception ex)
            {
                StateChanged?.Invoke(false, $"中继重连中: {ex.Message}", null);
                LogMessage?.Invoke($"中继信令连接断开: {ex.Message}");
            }

            if (!agentCt.IsCancellationRequested && !cycleCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(backoffMs, cycleCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                backoffMs = Math.Min(30_000, registeredOk ? 2000 : backoffMs * 2);
            }
        }
    }

    private async Task<bool> RunSingleControlSessionAsync(string serverAddress, string accessToken, int listenPort, bool allowUdpP2p, CancellationToken ct)
    {
        using var conn = await RelayWireClient.ConnectAndReadHelloAsync(serverAddress, TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);

        RelayHostUdpMux? udpMux = null;
        string? udpEndpoint = null;
        if (allowUdpP2p && conn.Hello.UdpPort > 0)
        {
            udpMux = await RelayHostUdpMux.TryCreateAsync(serverAddress, conn.Hello.UdpPort, ct).ConfigureAwait(false);
            if (udpMux is not null)
            {
                udpMux.LogMessage += msg => LogMessage?.Invoke(msg);
                udpMux.IncomingP2pTunnelReady += (stream, ep, devId, devName, obsIp) =>
                    IncomingP2pTunnelReady?.Invoke(stream, ep, devId, devName, obsIp);
                udpEndpoint = udpMux.LastObservedEndpoint;
            }
        }
        Volatile.Write(ref _udpMux, udpMux);

        try
        {
            var sigPayload = RelayWireClient.BuildHostRegistrationPayloadBytes(conn.Hello.Nonce, _identity.HostId);
            var hostSig = _identity.SignWithHostKeyDer(sigPayload);

            var regMsg = new
            {
                type = "register_host",
                hostId = _identity.HostId,
                hostName = _identity.HostName,
                certFingerprintSha256 = _identity.CertFingerprintSha256,
                publicKeySpkiBase64 = _identity.GetHostPublicKeySpkiBase64(),
                listenPort,
                lanIps = LanDiscoveryResponder.GetLanIpv4Addresses(),
                publicIpv6s = LanDiscoveryResponder.GetGlobalIpv6Addresses(),
                udpEndpoint,
                lanUdpEndpoints = udpMux?.LocalUdpEndpoints ?? new List<string>(),
                hostSignatureBase64 = Convert.ToBase64String(hostSig),
                authMac = RelayWireClient.ComputeAuthMacBase64(accessToken, conn.Hello.Nonce, "register_host", _identity.HostId)
            };

            await conn.WriteJsonAsync(regMsg, ct).ConfigureAwait(false);

            using var regTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            regTimeoutCts.CancelAfter(TimeSpan.FromSeconds(8));
            using var regDoc = await conn.ReadJsonAsync(regTimeoutCts.Token).ConfigureAwait(false)
                ?? throw new EndOfStreamException("中继服务器关闭了注册连接");

            var regType = GetStringProp(regDoc.RootElement, "type");
            var ok = regDoc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            var message = GetStringProp(regDoc.RootElement, "message") ?? string.Empty;
            var observedIp = GetStringProp(regDoc.RootElement, "observedIp") ?? conn.Hello.ObservedIp;

            if (!string.Equals(regType, "registered", StringComparison.Ordinal) || !ok)
            {
                var reason = string.IsNullOrWhiteSpace(message) ? "中继服务器拒绝注册" : message;
                StateChanged?.Invoke(false, $"中继注册失败: {reason}", null);
                LogMessage?.Invoke($"中继服务器拒绝注册: {reason}");
                return false;
            }

            StateChanged?.Invoke(true, $"中继在线 · 公网 {observedIp}", observedIp);
            var udpInfo = string.IsNullOrWhiteSpace(udpEndpoint) ? "UDP P2P 探测未通" : $"UDP {udpEndpoint}";
            LogMessage?.Invoke($"已上线到中继服务器 ({serverAddress})，观测公网 IP: {observedIp}，{udpInfo}");

            using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var heartbeatTask = Task.Run(() => HeartbeatLoopAsync(conn, udpMux, sessionCts.Token), sessionCts.Token);
            var readTask = Task.Run(() => ControlReadLoopAsync(conn, udpMux, allowUdpP2p, serverAddress, accessToken, sessionCts.Token), sessionCts.Token);

            await Task.WhenAny(heartbeatTask, readTask).ConfigureAwait(false);
            sessionCts.Cancel();
            try { await Task.WhenAll(heartbeatTask, readTask).ConfigureAwait(false); } catch { }
            return true;
        }
        finally
        {
            Volatile.Write(ref _udpMux, null);
            foreach (var kv in _pendingP2p)
            {
                if (_pendingP2p.TryRemove(kv.Key, out var meta)) meta.Dispose();
            }
            try { udpMux?.Dispose(); } catch { }
        }
    }

    private static async Task HeartbeatLoopAsync(RelayControlSocket conn, RelayHostUdpMux? udpMux, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            string? refreshedUdp = null;
            if (udpMux is not null)
            {
                refreshedUdp = await udpMux.ProbeEndpointAsync(ct).ConfigureAwait(false);
            }
            var hb = new
            {
                type = "heartbeat",
                lanIps = LanDiscoveryResponder.GetLanIpv4Addresses(),
                publicIpv6s = LanDiscoveryResponder.GetGlobalIpv6Addresses(),
                udpEndpoint = refreshedUdp,
                lanUdpEndpoints = udpMux?.LocalUdpEndpoints
            };
            await conn.WriteJsonAsync(hb, ct).ConfigureAwait(false);
        }
    }

    private async Task ControlReadLoopAsync(
        RelayControlSocket conn,
        RelayHostUdpMux? udpMux,
        bool allowUdpP2p,
        string serverAddress,
        string accessToken,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using var readDeadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readDeadlineCts.CancelAfter(TimeSpan.FromSeconds(45));
            using var doc = await conn.ReadJsonAsync(readDeadlineCts.Token).ConfigureAwait(false);
            if (doc is null)
            {
                break;
            }

            var type = GetStringProp(doc.RootElement, "type");
            if (string.Equals(type, "incoming_connect", StringComparison.Ordinal))
            {
                var sessionId = GetStringProp(doc.RootElement, "sessionId");
                var bindToken = GetStringProp(doc.RootElement, "bindToken");
                var clientDeviceId = GetStringProp(doc.RootElement, "clientDeviceId") ?? string.Empty;
                var clientDeviceName = GetStringProp(doc.RootElement, "clientDeviceName") ?? "远程设备";
                var clientObservedIp = GetStringProp(doc.RootElement, "clientObservedIp") ?? string.Empty;
                var clientUdpEndpoint = GetStringProp(doc.RootElement, "clientUdpEndpoint");
                var clientLanUdpEndpoints = GetStringArrayProp(doc.RootElement, "clientLanUdpEndpoints");
                var punchCookie = GetStringProp(doc.RootElement, "punchCookie");
                var p2pEnabled = doc.RootElement.TryGetProperty("p2pEnabled", out var p2pEl) && p2pEl.ValueKind == JsonValueKind.True;

                if (!string.IsNullOrWhiteSpace(sessionId) && !string.IsNullOrWhiteSpace(bindToken))
                {
                    if (allowUdpP2p &&
                        p2pEnabled &&
                        udpMux is not null &&
                        (!string.IsNullOrWhiteSpace(clientUdpEndpoint) || clientLanUdpEndpoints.Count > 0) &&
                        !string.IsNullOrWhiteSpace(punchCookie))
                    {
                        var meta = new PendingP2pMeta
                        {
                            PunchCts = CancellationTokenSource.CreateLinkedTokenSource(ct),
                            ClientDeviceId = clientDeviceId,
                            ClientDeviceName = clientDeviceName,
                            ClientObservedIp = clientObservedIp
                        };
                        if (_pendingP2p.TryAdd(sessionId, meta))
                        {
                            udpMux.StartPunch(
                                sessionId,
                                clientUdpEndpoint,
                                punchCookie,
                                clientDeviceId,
                                clientDeviceName,
                                clientObservedIp,
                                TimeSpan.FromMilliseconds(2800),
                                clientLanUdpEndpoints);
                            _ = Task.Run(async () =>
                            {
                                try { await Task.Delay(TimeSpan.FromSeconds(15), meta.PunchCts.Token).ConfigureAwait(false); } catch { }
                                if (_pendingP2p.TryRemove(sessionId, out var expired))
                                {
                                    expired.Dispose();
                                }
                            }, CancellationToken.None);
                        }
                        else
                        {
                            meta.Dispose();
                        }
                    }
                    else
                    {
                        _ = Task.Run(() => BindAndDispatchTunnelAsync(
                            serverAddress,
                            accessToken,
                            sessionId,
                            bindToken,
                            clientDeviceId,
                            clientDeviceName,
                            clientObservedIp,
                            ct), ct);
                    }
                }
            }
            else if (string.Equals(type, "bind_relay_now", StringComparison.Ordinal))
            {
                var sessionId = GetStringProp(doc.RootElement, "sessionId");
                var bindToken = GetStringProp(doc.RootElement, "bindToken");
                if (!string.IsNullOrWhiteSpace(sessionId) && !string.IsNullOrWhiteSpace(bindToken))
                {
                    udpMux?.CancelPunch(sessionId);
                    var devId = string.Empty;
                    var devName = "远程设备";
                    var obsIp = string.Empty;
                    if (_pendingP2p.TryRemove(sessionId, out var meta))
                    {
                        devId = meta.ClientDeviceId;
                        devName = meta.ClientDeviceName;
                        obsIp = meta.ClientObservedIp;
                        meta.Dispose();
                    }

                    _ = Task.Run(() => BindAndDispatchTunnelAsync(
                        serverAddress,
                        accessToken,
                        sessionId,
                        bindToken,
                        devId,
                        devName,
                        obsIp,
                        ct), ct);
                }
            }
        }
    }

    private async Task BindAndDispatchTunnelAsync(
        string serverAddress,
        string accessToken,
        string sessionId,
        string bindToken,
        string clientDeviceId,
        string clientDeviceName,
        string clientObservedIp,
        CancellationToken ct)
    {
        try
        {
            LogMessage?.Invoke($"收到中继建链请求：{clientDeviceName} ({clientObservedIp})");
            var tunnel = await RelayWireClient.BindDataTunnelAsync(
                serverAddress,
                accessToken,
                sessionId,
                "host",
                bindToken,
                TimeSpan.FromSeconds(15),
                ct).ConfigureAwait(false);

            IncomingRelayTunnelBound?.Invoke(tunnel, clientDeviceId, clientDeviceName, clientObservedIp);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            LogMessage?.Invoke($"绑定中继隧道失败 ({clientDeviceName}): {ex.Message}");
        }
    }

    private static string? GetStringProp(JsonElement obj, string propName) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(propName, out var el) &&
        el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static List<string> GetStringArrayProp(JsonElement obj, string propName)
    {
        var list = new List<string>();
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propName, out var el) &&
            el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
                }
            }
        }
        return list;
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        CancellationTokenSource? cycle;
        lock (_configLock)
        {
            if (_disposed) return;
            _disposed = true;
            cts = _agentCts;
            cycle = _cycleCts;
            _agentCts = null;
            _cycleCts = null;
        }

        try { cycle?.Cancel(); } catch { }
        try { cts?.Cancel(); } catch { }
        try { cycle?.Dispose(); } catch { }
        try { cts?.Dispose(); } catch { }
    }
}
