using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace GlintBox.RelayServer;

public sealed class RelayServerEngine : IAsyncDisposable
{
    private readonly RelayServerOptions _options;
    private readonly Action<string> _log;
    private readonly ConcurrentDictionary<string, OnlineHostSession> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PendingTunnelSession> _pendingTunnels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActiveTunnelSession> _activeTunnels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RateLimitEntry> _authFailures = new(StringComparer.OrdinalIgnoreCase);

    private TcpListener? _tcpListener;
    private UdpClient? _udpReflector;
    private X509Certificate2? _tlsCert;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _udpTask;
    private Task? _reapTask;
    private long _totalBytesRelayed;
    private int _disposed;

    public int BoundTcpPort { get; private set; }
    public int BoundUdpPort { get; private set; }
    public int OnlineHostCount => _hosts.Count;
    public int PendingTunnelCount => _pendingTunnels.Count;
    public int ActiveTunnelCount => _activeTunnels.Count;
    public long TotalBytesRelayed => Interlocked.Read(ref _totalBytesRelayed);

    public RelayServerEngine(RelayServerOptions options, Action<string>? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (string.IsNullOrWhiteSpace(_options.AccessToken))
        {
            throw new ArgumentException("Relay AccessToken must be non-empty", nameof(options));
        }

        _log = logger ?? (msg =>
        {
            if (!_options.Quiet)
            {
                Console.WriteLine($"[{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z] {msg}");
            }
        });
    }

    public void Start()
    {
        if (_cts is not null)
        {
            throw new InvalidOperationException("RelayServerEngine is already started");
        }

        if (!string.IsNullOrWhiteSpace(_options.TlsCertPemPath) && !string.IsNullOrWhiteSpace(_options.TlsKeyPemPath))
        {
            using var ephemeral = X509Certificate2.CreateFromPemFile(_options.TlsCertPemPath, _options.TlsKeyPemPath);
            // Export and reload as PKCS12 so SslStream works consistently across Linux and Windows.
            _tlsCert = X509CertificateLoader.LoadPkcs12(
                ephemeral.Export(X509ContentType.Pfx, string.Empty),
                string.Empty);
        }

        _tcpListener = CreateTcpListener(_options.ListenIp, _options.TcpPort);
        _tcpListener.Start();
        BoundTcpPort = ((IPEndPoint)_tcpListener.LocalEndpoint).Port;

        if (_options.EnableUdpReflector && _options.UdpPort >= 0)
        {
            TryStartUdpReflector();
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _acceptTask = Task.Run(() => AcceptLoopAsync(ct), ct);
        if (_udpReflector is not null)
        {
            _udpTask = Task.Run(() => UdpReflectorLoopAsync(ct), ct);
        }
        _reapTask = Task.Run(() => ReaperLoopAsync(ct), ct);

        _log($"GlintBox Relay listening on TCP :{BoundTcpPort}, UDP :{BoundUdpPort}, TLS={_tlsCert is not null}");
    }

    private static TcpListener CreateTcpListener(string listenIp, int port)
    {
        if (string.IsNullOrWhiteSpace(listenIp) || listenIp == "::")
        {
            try
            {
                var v6 = new TcpListener(IPAddress.IPv6Any, port);
                v6.Server.DualMode = true;
                v6.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                return v6;
            }
            catch
            {
                var v4 = new TcpListener(IPAddress.Any, port);
                v4.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                return v4;
            }
        }

        var addr = IPAddress.Parse(listenIp);
        var listener = new TcpListener(addr, port);
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        return listener;
    }

    private void TryStartUdpReflector()
    {
        try
        {
            UdpClient udp;
            if (string.IsNullOrWhiteSpace(_options.ListenIp) || _options.ListenIp == "::")
            {
                try
                {
                    udp = new UdpClient(AddressFamily.InterNetworkV6);
                    udp.Client.DualMode = true;
                    udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    udp.Client.Bind(new IPEndPoint(IPAddress.IPv6Any, _options.UdpPort));
                }
                catch
                {
                    udp = new UdpClient(AddressFamily.InterNetwork);
                    udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    udp.Client.Bind(new IPEndPoint(IPAddress.Any, _options.UdpPort));
                }
            }
            else
            {
                var addr = IPAddress.Parse(_options.ListenIp);
                udp = new UdpClient(addr.AddressFamily);
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(addr, _options.UdpPort));
            }

            _udpReflector = udp;
            BoundUdpPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        }
        catch (Exception ex)
        {
            _log($"UDP reflector bind skipped: {ex.Message}");
            BoundUdpPort = 0;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        if (_tcpListener is null) return;
        while (!ct.IsCancellationRequested)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = await _tcpListener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                tcp.NoDelay = true;
                tcp.SendBufferSize = 256 * 1024;
                tcp.ReceiveBufferSize = 256 * 1024;
                _ = Task.Run(() => HandleAcceptedConnectionAsync(tcp, ct), ct);
            }
            catch (OperationCanceledException)
            {
                tcp?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                tcp?.Dispose();
                _log($"TCP accept error: {ex.Message}");
                try { await Task.Delay(250, ct).ConfigureAwait(false); } catch { }
            }
        }
    }

    private async Task UdpReflectorLoopAsync(CancellationToken ct)
    {
        if (_udpReflector is null) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var pkt = await _udpReflector.ReceiveAsync(ct).ConfigureAwait(false);
                if (pkt.Buffer.Length == 0 || pkt.Buffer.Length > 128) continue;

                var text = Encoding.UTF8.GetString(pkt.Buffer).Trim();
                if (!text.StartsWith(RelayProtocol.UdpProbePrefix, StringComparison.Ordinal)) continue;

                var nonce = text[RelayProtocol.UdpProbePrefix.Length..].Trim();
                if (nonce.Length == 0 || nonce.Length > 64) continue;

                var remoteIp = NormalizeIp(pkt.RemoteEndPoint.Address);
                var resp = new RelayUdpProbeResponse
                {
                    Nonce = nonce,
                    Ip = remoteIp,
                    Port = pkt.RemoteEndPoint.Port
                };
                var respBytes = JsonSerializer.SerializeToUtf8Bytes(resp, RelayProtocol.JsonOpts);
                await _udpReflector.SendAsync(respBytes, pkt.RemoteEndPoint, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    private async Task HandleAcceptedConnectionAsync(TcpClient tcp, CancellationToken serverCt)
    {
        var remoteIp = NormalizeIp((tcp.Client.RemoteEndPoint as IPEndPoint)?.Address);
        if (IsRateLimited(remoteIp))
        {
            try { await Task.Delay(150, serverCt).ConfigureAwait(false); } catch { }
            tcp.Dispose();
            return;
        }

        Stream transport = tcp.GetStream();
        var takeOwnershipOfTcp = true;

        try
        {
            if (_tlsCert is not null)
            {
                var ssl = new SslStream(transport, leaveInnerStreamOpen: false);
                using var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                tlsCts.CancelAfter(_options.HandshakeTimeout);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _tlsCert,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, tlsCts.Token).ConfigureAwait(false);
                transport = ssl;
            }

            var nonce = ToBase64Url(RandomNumberGenerator.GetBytes(32));
            await RelayProtocol.WriteJsonAsync(transport, new RelayHelloMessage
            {
                Version = RelayProtocol.ProtocolVersion,
                Nonce = nonce,
                ObservedIp = remoteIp,
                UdpPort = BoundUdpPort
            }, serverCt).ConfigureAwait(false);

            using var firstCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            firstCts.CancelAfter(_options.HandshakeTimeout);
            using var firstDoc = await RelayProtocol.ReadJsonDocumentAsync(transport, RelayProtocol.MaxControlFrameBytes, firstCts.Token).ConfigureAwait(false);
            if (firstDoc is null)
            {
                return;
            }

            var msgType = GetStringProp(firstDoc.RootElement, "type");
            switch (msgType)
            {
                case "register_host":
                    await HandleHostControlSessionAsync(tcp, transport, remoteIp, nonce, firstDoc.RootElement, serverCt).ConfigureAwait(false);
                    break;

                case "query_hosts":
                    await HandleQueryHostsAsync(transport, remoteIp, nonce, firstDoc.RootElement, firstCts.Token).ConfigureAwait(false);
                    break;

                case "request_connect":
                    await HandleRequestConnectAsync(transport, remoteIp, nonce, firstDoc.RootElement, firstCts.Token).ConfigureAwait(false);
                    break;

                case "bind_tunnel":
                    takeOwnershipOfTcp = false; // Handed off to bind handler / splice engine
                    await HandleBindTunnelAsync(tcp, transport, remoteIp, nonce, firstDoc.RootElement, serverCt).ConfigureAwait(false);
                    break;

                default:
                    RecordAuthFailure(remoteIp);
                    await TryWriteErrorAsync(transport, "Unsupported relay command type").ConfigureAwait(false);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!_options.Quiet && ex is not IOException)
            {
                _log($"Connection error from {remoteIp}: {ex.Message}");
            }
        }
        finally
        {
            if (takeOwnershipOfTcp)
            {
                try { transport.Dispose(); } catch { }
                try { tcp.Dispose(); } catch { }
            }
        }
    }

    private async Task HandleHostControlSessionAsync(
        TcpClient tcp,
        Stream stream,
        string remoteIp,
        string nonce,
        JsonElement firstMsg,
        CancellationToken serverCt)
    {
        var req = firstMsg.Deserialize<RelayRegisterHostMessage>(RelayProtocol.JsonOpts);
        if (req is null ||
            string.IsNullOrWhiteSpace(req.HostId) ||
            req.HostId.Trim().Length > 64)
        {
            RecordAuthFailure(remoteIp);
            await RelayProtocol.WriteJsonAsync(stream, new RelayRegisteredMessage { Ok = false, Message = "Invalid register_host parameters" }, serverCt).ConfigureAwait(false);
            return;
        }

        var hostId = req.HostId.Trim();
        if (!RelayAuth.VerifyAuthMac(_options.AccessToken, nonce, "register_host", hostId, req.AuthMac))
        {
            RecordAuthFailure(remoteIp);
            await RelayProtocol.WriteJsonAsync(stream, new RelayRegisteredMessage { Ok = false, Message = "Relay access token authentication failed" }, serverCt).ConfigureAwait(false);
            return;
        }

        if (!RelayAuth.VerifyHostEcdsaSignature(req.PublicKeySpkiBase64, req.CertFingerprintSha256, nonce, hostId, req.HostSignatureBase64))
        {
            RecordAuthFailure(remoteIp);
            await RelayProtocol.WriteJsonAsync(stream, new RelayRegisteredMessage { Ok = false, Message = "Host ECDSA identity signature verification failed" }, serverCt).ConfigureAwait(false);
            return;
        }

        var fpUpper = req.CertFingerprintSha256.Trim().ToUpperInvariant();
        if (_hosts.TryGetValue(hostId, out var existing) &&
            !existing.IsExpired(_options.HostHeartbeatTimeout) &&
            !string.Equals(existing.CertFingerprintSha256, fpUpper, StringComparison.OrdinalIgnoreCase))
        {
            RecordAuthFailure(remoteIp);
            await RelayProtocol.WriteJsonAsync(stream, new RelayRegisteredMessage
            {
                Ok = false,
                Message = "HostId is already online with a different identity fingerprint"
            }, serverCt).ConfigureAwait(false);
            return;
        }

        var session = new OnlineHostSession(
            hostId: hostId,
            hostName: string.IsNullOrWhiteSpace(req.HostName) ? "Windows 主机" : req.HostName.Trim(),
            certFingerprintSha256: fpUpper,
            listenPort: req.ListenPort is >= 1 and <= 65535 ? req.ListenPort : 19789,
            observedIp: remoteIp,
            lanIps: SanitizeAddressList(req.LanIps, 8),
            publicIpv6s: SanitizeAddressList(req.PublicIpv6s, 8),
            udpEndpoint: SanitizeUdpEndpoint(req.UdpEndpoint),
            lanUdpEndpoints: SanitizeUdpEndpointList(req.LanUdpEndpoints, 8),
            stream: stream,
            tcp: tcp);

        if (_hosts.TryGetValue(hostId, out var prevSession))
        {
            _hosts.TryUpdate(hostId, session, prevSession);
            prevSession.Dispose();
        }
        else
        {
            _hosts[hostId] = session;
        }

        try
        {
            await session.SendJsonAsync(new RelayRegisteredMessage
            {
                Ok = true,
                ObservedIp = remoteIp,
                Message = "Host registered"
            }, serverCt).ConfigureAwait(false);

            _log($"Host registered online: {session.HostName} ({session.HostId}) from {remoteIp} udp={SanitizeUdpEndpoint(req.UdpEndpoint) ?? "none"}");

            while (!serverCt.IsCancellationRequested)
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                readCts.CancelAfter(_options.HostHeartbeatTimeout);
                using var doc = await RelayProtocol.ReadJsonDocumentAsync(stream, RelayProtocol.MaxControlFrameBytes, readCts.Token).ConfigureAwait(false);
                if (doc is null) break;

                var type = GetStringProp(doc.RootElement, "type");
                if (string.Equals(type, "heartbeat", StringComparison.Ordinal))
                {
                    var hb = doc.RootElement.Deserialize<RelayHeartbeatMessage>(RelayProtocol.JsonOpts);
                    if (hb is not null)
                    {
                        session.UpdateEndpoints(
                            hb.LanIps is not null ? SanitizeAddressList(hb.LanIps, 8) : null,
                            hb.PublicIpv6s is not null ? SanitizeAddressList(hb.PublicIpv6s, 8) : null,
                            hb.UdpEndpoint is not null ? SanitizeUdpEndpoint(hb.UdpEndpoint) : null,
                            hb.LanUdpEndpoints is not null ? SanitizeUdpEndpointList(hb.LanUdpEndpoints, 8) : null);
                    }
                    await session.SendJsonAsync(new RelayHeartbeatAckMessage { Ok = true }, serverCt).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            if (_hosts.TryGetValue(hostId, out var current) && ReferenceEquals(current, session))
            {
                _hosts.TryRemove(new KeyValuePair<string, OnlineHostSession>(hostId, session));
                _log($"Host disconnected: {session.HostName} ({session.HostId})");
            }
            session.Dispose();
        }
    }

    private async Task HandleQueryHostsAsync(
        Stream stream,
        string remoteIp,
        string nonce,
        JsonElement firstMsg,
        CancellationToken ct)
    {
        var req = firstMsg.Deserialize<RelayQueryHostsMessage>(RelayProtocol.JsonOpts);
        if (req is null || string.IsNullOrWhiteSpace(req.ClientId))
        {
            RecordAuthFailure(remoteIp);
            await RelayProtocol.WriteJsonAsync(stream, new RelayHostsStatusMessage { Ok = false, Message = "Invalid query_hosts request" }, ct).ConfigureAwait(false);
            return;
        }

        if (!RelayAuth.VerifyAuthMac(_options.AccessToken, nonce, "query_hosts", req.ClientId.Trim(), req.AuthMac))
        {
            RecordAuthFailure(remoteIp);
            await RelayProtocol.WriteJsonAsync(stream, new RelayHostsStatusMessage { Ok = false, Message = "Relay access token authentication failed" }, ct).ConfigureAwait(false);
            return;
        }

        var result = new List<RelayHostPresenceInfo>();
        var queried = (req.HostIds ?? new List<string>()).Where(id => !string.IsNullOrWhiteSpace(id)).Take(32);
        foreach (var rawId in queried)
        {
            var id = rawId.Trim();
            if (_hosts.TryGetValue(id, out var sess) && !sess.IsExpired(_options.HostHeartbeatTimeout))
            {
                result.Add(sess.ToPresenceInfo());
            }
            else
            {
                result.Add(new RelayHostPresenceInfo { HostId = id, Online = false });
            }
        }

        await RelayProtocol.WriteJsonAsync(stream, new RelayHostsStatusMessage
        {
            Ok = true,
            ServerVersion = RelayProtocol.ServerVersion,
            ObservedIp = remoteIp,
            Hosts = result
        }, ct).ConfigureAwait(false);
    }

    private async Task HandleRequestConnectAsync(
        Stream stream,
        string remoteIp,
        string nonce,
        JsonElement firstMsg,
        CancellationToken ct)
    {
        var req = firstMsg.Deserialize<RelayRequestConnectMessage>(RelayProtocol.JsonOpts);
        if (req is null || string.IsNullOrWhiteSpace(req.TargetHostId) || string.IsNullOrWhiteSpace(req.ClientId))
        {
            RecordAuthFailure(remoteIp);
            await RelayProtocol.WriteJsonAsync(stream, new RelayConnectReadyMessage { Ok = false, Message = "Invalid request_connect parameters" }, ct).ConfigureAwait(false);
            return;
        }

        var targetHostId = req.TargetHostId.Trim();
        if (!RelayAuth.VerifyAuthMac(_options.AccessToken, nonce, "request_connect", targetHostId, req.AuthMac))
        {
            RecordAuthFailure(remoteIp);
            await RelayProtocol.WriteJsonAsync(stream, new RelayConnectReadyMessage { Ok = false, Message = "Relay access token authentication failed" }, ct).ConfigureAwait(false);
            return;
        }

        if (!_hosts.TryGetValue(targetHostId, out var hostSession) || hostSession.IsExpired(_options.HostHeartbeatTimeout))
        {
            await RelayProtocol.WriteJsonAsync(stream, new RelayConnectReadyMessage
            {
                Ok = false,
                Message = "Target host is currently offline on the relay server"
            }, ct).ConfigureAwait(false);
            return;
        }

        if (_pendingTunnels.Count >= _options.MaxPendingTunnels || _activeTunnels.Count >= _options.MaxActiveTunnels)
        {
            await RelayProtocol.WriteJsonAsync(stream, new RelayConnectReadyMessage
            {
                Ok = false,
                Message = "Relay server tunnel capacity reached, please retry shortly"
            }, ct).ConfigureAwait(false);
            return;
        }

        var hostPresence = hostSession.ToPresenceInfo();
        var clientUdpEp = SanitizeUdpEndpoint(req.ClientUdpEndpoint);
        var hostUdpEp = SanitizeUdpEndpoint(hostPresence.UdpEndpoint);
        var clientLanUdpEps = SanitizeUdpEndpointList(req.ClientLanUdpEndpoints, 8);
        var hostLanUdpEps = SanitizeUdpEndpointList(hostPresence.LanUdpEndpoints, 8);
        var p2pEnabled = (!string.IsNullOrWhiteSpace(clientUdpEp) && !string.IsNullOrWhiteSpace(hostUdpEp)) ||
                         (clientLanUdpEps.Count > 0 && hostLanUdpEps.Count > 0);
        var punchCookie = p2pEnabled ? ToBase64Url(RandomNumberGenerator.GetBytes(16)) : null;
        _log($"Connect request: {req.ClientId.Trim()} -> {targetHostId}, p2p={p2pEnabled}, hostUdp={hostUdpEp ?? "none"}, clientUdp={clientUdpEp ?? "none"}, hostLanUdp={hostLanUdpEps.Count}, clientLanUdp={clientLanUdpEps.Count}");

        var sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var hostToken = ToBase64Url(RandomNumberGenerator.GetBytes(24));
        var clientToken = ToBase64Url(RandomNumberGenerator.GetBytes(24));

        var pending = new PendingTunnelSession(
            sessionId: sessionId,
            hostBindToken: hostToken,
            clientBindToken: clientToken,
            hostSession: hostSession,
            expiresAtUtc: DateTimeOffset.UtcNow.Add(_options.PendingTunnelTtl),
            hostRelayAlreadyNotified: !p2pEnabled);

        if (!_pendingTunnels.TryAdd(sessionId, pending))
        {
            await RelayProtocol.WriteJsonAsync(stream, new RelayConnectReadyMessage { Ok = false, Message = "Session allocation conflict" }, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await hostSession.SendJsonAsync(new RelayIncomingConnectMessage
            {
                SessionId = sessionId,
                BindToken = hostToken,
                ClientDeviceId = req.ClientId.Trim(),
                ClientDeviceName = string.IsNullOrWhiteSpace(req.ClientName) ? "远程设备" : req.ClientName.Trim(),
                ClientObservedIp = remoteIp,
                ClientUdpEndpoint = clientUdpEp,
                ClientLanUdpEndpoints = clientLanUdpEps,
                PunchCookie = punchCookie,
                P2pEnabled = p2pEnabled
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _pendingTunnels.TryRemove(sessionId, out _);
            pending.Dispose();
            await RelayProtocol.WriteJsonAsync(stream, new RelayConnectReadyMessage
            {
                Ok = false,
                Message = $"Target host signaling channel unavailable: {ex.Message}"
            }, ct).ConfigureAwait(false);
            return;
        }

        await RelayProtocol.WriteJsonAsync(stream, new RelayConnectReadyMessage
        {
            Ok = true,
            Message = "Relay session ready",
            SessionId = sessionId,
            BindToken = clientToken,
            HostListenPort = hostPresence.ListenPort,
            HostLanIps = hostPresence.LanIps,
            HostPublicIpv6s = hostPresence.PublicIpv6s,
            HostObservedIp = hostPresence.ObservedIp,
            HostUdpEndpoint = hostUdpEp,
            HostLanUdpEndpoints = hostLanUdpEps,
            PunchCookie = punchCookie,
            P2pEnabled = p2pEnabled
        }, ct).ConfigureAwait(false);
    }

    private async Task HandleBindTunnelAsync(
        TcpClient tcp,
        Stream stream,
        string remoteIp,
        string nonce,
        JsonElement firstMsg,
        CancellationToken serverCt)
    {
        var req = firstMsg.Deserialize<RelayBindTunnelMessage>(RelayProtocol.JsonOpts);
        if (req is null ||
            string.IsNullOrWhiteSpace(req.SessionId) ||
            string.IsNullOrWhiteSpace(req.Role) ||
            string.IsNullOrWhiteSpace(req.BindToken))
        {
            RecordAuthFailure(remoteIp);
            await TryWriteErrorAsync(stream, "Invalid bind_tunnel request").ConfigureAwait(false);
            CleanupSocket();
            return;
        }

        var sessionId = req.SessionId.Trim();
        var role = req.Role.Trim().ToLowerInvariant();
        if (role is not ("host" or "client"))
        {
            RecordAuthFailure(remoteIp);
            await TryWriteErrorAsync(stream, "Invalid tunnel role").ConfigureAwait(false);
            CleanupSocket();
            return;
        }

        if (!RelayAuth.VerifyAuthMac(_options.AccessToken, nonce, "bind_tunnel", sessionId, req.AuthMac))
        {
            RecordAuthFailure(remoteIp);
            await TryWriteErrorAsync(stream, "Relay access token authentication failed").ConfigureAwait(false);
            CleanupSocket();
            return;
        }

        if (!_pendingTunnels.TryGetValue(sessionId, out var pending))
        {
            RecordAuthFailure(remoteIp);
            await TryWriteErrorAsync(stream, "Tunnel session unknown or expired").ConfigureAwait(false);
            CleanupSocket();
            return;
        }

        var expectedToken = role == "host" ? pending.HostBindToken : pending.ClientBindToken;
        if (!RelayAuth.FixedTimeEqualsUtf8(expectedToken, req.BindToken.Trim()))
        {
            RecordAuthFailure(remoteIp);
            await TryWriteErrorAsync(stream, "Invalid tunnel bind token").ConfigureAwait(false);
            CleanupSocket();
            return;
        }

        var peer = new BoundPeer(role, tcp, stream);
        var (accepted, reason, pairedPeers) = pending.TryAttach(peer);
        if (!accepted)
        {
            await TryWriteErrorAsync(stream, reason).ConfigureAwait(false);
            CleanupSocket();
            return;
        }

        if (pairedPeers is not null)
        {
            // Second peer arrived: remove pending session and splice both sockets!
            _pendingTunnels.TryRemove(sessionId, out _);
            _ = Task.Run(() => RunSplicedTunnelAsync(sessionId, pairedPeers.Value.Host, pairedPeers.Value.Client, serverCt), CancellationToken.None);
        }
        else
        {
            // If Client fell back to Relay before Host bound TCP (because Host was trying UDP P2P),
            // nudge Host immediately via its persistent control channel to bind TCP relay now.
            if (role == "client" && pending.TryClaimHostRelayNotification(out var hostSess) && hostSess is not null)
            {
                _log($"Client fell back to relay, pushing bind_relay_now for {sessionId}");
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await hostSess.SendJsonAsync(new RelayBindRelayNowMessage
                        {
                            SessionId = sessionId,
                            BindToken = pending.HostBindToken
                        }, serverCt).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }, CancellationToken.None);
            }

            // First peer arrived: wait until pending expires OR cancels if disconnected/paired.
            // No read must happen on 'stream' while parked so 0 TLS bytes can be lost!
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(_options.PendingTunnelTtl, pending.PairedOrDisposedToken).ConfigureAwait(false);
                    if (_pendingTunnels.TryRemove(sessionId, out var timedOut))
                    {
                        timedOut.Dispose();
                    }
                }
                catch
                {
                }
            }, CancellationToken.None);
        }

        void CleanupSocket()
        {
            try { stream.Dispose(); } catch { }
            try { tcp.Dispose(); } catch { }
        }
    }

    private async Task RunSplicedTunnelAsync(string sessionId, BoundPeer host, BoundPeer client, CancellationToken serverCt)
    {
        var active = new ActiveTunnelSession(sessionId, host, client);
        _activeTunnels[sessionId] = active;
        _log($"Relay tunnel paired and splicing: {sessionId}");

        try
        {
            // Send "bound" confirmation to BOTH peers and flush BEFORE pumping any data from either side.
            // This guarantees zero race and zero over-read before both sides start TLS 1.3 handshake.
            var boundPayload = JsonSerializer.SerializeToUtf8Bytes(new RelayBoundMessage
            {
                Ok = true,
                SessionId = sessionId,
                Message = "Tunnel bound"
            }, RelayProtocol.JsonOpts);

            await Task.WhenAll(
                RelayProtocol.WriteFrameBytesAsync(host.Stream, boundPayload, serverCt),
                RelayProtocol.WriteFrameBytesAsync(client.Stream, boundPayload, serverCt)).ConfigureAwait(false);

            using var tunnelCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            var lastActivityTicks = Environment.TickCount64;

            var hostToClient = Task.Run(() => PumpAsync(host.Stream, client.Stream, () =>
            {
                Interlocked.Exchange(ref lastActivityTicks, Environment.TickCount64);
            }, tunnelCts.Token), tunnelCts.Token);

            var clientToHost = Task.Run(() => PumpAsync(client.Stream, host.Stream, () =>
            {
                Interlocked.Exchange(ref lastActivityTicks, Environment.TickCount64);
            }, tunnelCts.Token), tunnelCts.Token);

            var idleWatch = Task.Run(async () =>
            {
                var timeoutMs = (long)_options.TunnelIdleTimeout.TotalMilliseconds;
                while (!tunnelCts.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), tunnelCts.Token).ConfigureAwait(false);
                    var elapsed = Environment.TickCount64 - Interlocked.Read(ref lastActivityTicks);
                    if (elapsed >= timeoutMs)
                    {
                        _log($"Relay tunnel {sessionId} idle timeout after {elapsed}ms");
                        tunnelCts.Cancel();
                        break;
                    }
                }
            }, tunnelCts.Token);

            await Task.WhenAny(hostToClient, clientToHost, idleWatch).ConfigureAwait(false);
            tunnelCts.Cancel();
            try { await Task.WhenAll(hostToClient, clientToHost).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        catch (Exception ex)
        {
            if (!_options.Quiet)
            {
                _log($"Relay tunnel {sessionId} ended: {ex.Message}");
            }
        }
        finally
        {
            _activeTunnels.TryRemove(sessionId, out _);
            active.Dispose();
            _log($"Relay tunnel closed: {sessionId}");
        }
    }

    private async Task PumpAsync(Stream source, Stream destination, Action onActivity, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                await destination.FlushAsync(ct).ConfigureAwait(false);
                Interlocked.Add(ref _totalBytesRelayed, read);
                onActivity();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task ReaperLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow;

                foreach (var kv in _pendingTunnels)
                {
                    if (now >= kv.Value.ExpiresAtUtc && _pendingTunnels.TryRemove(kv.Key, out var expired))
                    {
                        expired.Dispose();
                    }
                }

                foreach (var kv in _hosts)
                {
                    if (kv.Value.IsExpired(_options.HostHeartbeatTimeout) &&
                        _hosts.TryRemove(new KeyValuePair<string, OnlineHostSession>(kv.Key, kv.Value)))
                    {
                        kv.Value.Dispose();
                    }
                }

                foreach (var kv in _authFailures)
                {
                    if ((now - kv.Value.WindowStartUtc) > TimeSpan.FromMinutes(2))
                    {
                        _authFailures.TryRemove(kv.Key, out _);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    private bool IsRateLimited(string remoteIp)
    {
        if (_authFailures.TryGetValue(remoteIp, out var entry))
        {
            if ((DateTimeOffset.UtcNow - entry.WindowStartUtc) <= TimeSpan.FromSeconds(60) && entry.Count >= 20)
            {
                return true;
            }
        }
        return false;
    }

    private void RecordAuthFailure(string remoteIp)
    {
        var now = DateTimeOffset.UtcNow;
        _authFailures.AddOrUpdate(
            remoteIp,
            _ => new RateLimitEntry(now, 1),
            (_, prev) => (now - prev.WindowStartUtc) > TimeSpan.FromSeconds(60)
                ? new RateLimitEntry(now, 1)
                : prev with { Count = prev.Count + 1 });
    }

    private static async Task TryWriteErrorAsync(Stream stream, string message)
    {
        try
        {
            await RelayProtocol.WriteJsonAsync(stream, new RelayErrorMessage { Ok = false, Message = message }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static string? GetStringProp(JsonElement obj, string propName)
    {
        return obj.ValueKind == JsonValueKind.Object &&
               obj.TryGetProperty(propName, out var el) &&
               el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
    }

    private static List<string> SanitizeAddressList(IEnumerable<string>? raw, int maxCount)
    {
        if (raw is null) return new List<string>();
        var list = new List<string>();
        foreach (var item in raw)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var s = item.Trim();
            if (IPAddress.TryParse(s, out _))
            {
                list.Add(s);
                if (list.Count >= maxCount) break;
            }
        }
        return list.Distinct(StringComparer.Ordinal).ToList();
    }

    private static string? SanitizeUdpEndpoint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        return s.Length <= 80 ? s : null;
    }

    private static List<string> SanitizeUdpEndpointList(IEnumerable<string>? raw, int maxCount)
    {
        if (raw is null) return new List<string>();
        var list = new List<string>();
        foreach (var item in raw)
        {
            var cleaned = SanitizeUdpEndpoint(item);
            if (cleaned is null) continue;
            var colon = cleaned.LastIndexOf(':');
            if (colon <= 0 || colon >= cleaned.Length - 1) continue;
            if (!int.TryParse(cleaned[(colon + 1)..], out var port) || port is <= 0 or > 65535) continue;
            var host = cleaned[..colon].Trim('[', ']');
            if (!IPAddress.TryParse(host, out _)) continue;
            list.Add(cleaned);
            if (list.Count >= maxCount) break;
        }
        return list.Distinct(StringComparer.Ordinal).ToList();
    }

    private static string NormalizeIp(IPAddress? addr)
    {
        if (addr is null) return "0.0.0.0";
        if (addr.IsIPv4MappedToIPv6) return addr.MapToIPv4().ToString();
        return addr.ToString();
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try { _cts?.Cancel(); } catch { }
        try { _tcpListener?.Stop(); } catch { }
        try { _udpReflector?.Dispose(); } catch { }

        foreach (var kv in _pendingTunnels)
        {
            if (_pendingTunnels.TryRemove(kv.Key, out var p)) p.Dispose();
        }
        foreach (var kv in _activeTunnels)
        {
            if (_activeTunnels.TryRemove(kv.Key, out var a)) a.Dispose();
        }
        foreach (var kv in _hosts)
        {
            if (_hosts.TryRemove(kv.Key, out var h)) h.Dispose();
        }

        try
        {
            var tasks = new[] { _acceptTask, _udpTask, _reapTask }.Where(t => t is not null).Cast<Task>();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }

        _cts?.Dispose();
        _tlsCert?.Dispose();
    }

    private sealed record RateLimitEntry(DateTimeOffset WindowStartUtc, int Count);

    private sealed class OnlineHostSession : IDisposable
    {
        private readonly Stream _stream;
        private readonly TcpClient _tcp;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly object _metaLock = new();
        private DateTimeOffset _lastSeenUtc = DateTimeOffset.UtcNow;
        private List<string> _lanIps;
        private List<string> _publicIpv6s;
        private string? _udpEndpoint;
        private List<string> _lanUdpEndpoints;
        private int _disposed;

        public string HostId { get; }
        public string HostName { get; }
        public string CertFingerprintSha256 { get; }
        public int ListenPort { get; }
        public string ObservedIp { get; }

        public OnlineHostSession(
            string hostId,
            string hostName,
            string certFingerprintSha256,
            int listenPort,
            string observedIp,
            List<string> lanIps,
            List<string> publicIpv6s,
            string? udpEndpoint,
            List<string> lanUdpEndpoints,
            Stream stream,
            TcpClient tcp)
        {
            HostId = hostId;
            HostName = hostName;
            CertFingerprintSha256 = certFingerprintSha256;
            ListenPort = listenPort;
            ObservedIp = observedIp;
            _lanIps = lanIps;
            _publicIpv6s = publicIpv6s;
            _udpEndpoint = udpEndpoint;
            _lanUdpEndpoints = lanUdpEndpoints;
            _stream = stream;
            _tcp = tcp;
        }

        public bool IsExpired(TimeSpan timeout)
        {
            lock (_metaLock)
            {
                return (DateTimeOffset.UtcNow - _lastSeenUtc) > timeout;
            }
        }

        public void UpdateEndpoints(List<string>? lanIps, List<string>? ipv6s, string? udpEndpoint, List<string>? lanUdpEndpoints)
        {
            lock (_metaLock)
            {
                _lastSeenUtc = DateTimeOffset.UtcNow;
                if (lanIps is not null) _lanIps = lanIps;
                if (ipv6s is not null) _publicIpv6s = ipv6s;
                if (udpEndpoint is not null) _udpEndpoint = udpEndpoint;
                if (lanUdpEndpoints is not null) _lanUdpEndpoints = lanUdpEndpoints;
            }
        }

        public RelayHostPresenceInfo ToPresenceInfo()
        {
            lock (_metaLock)
            {
                return new RelayHostPresenceInfo
                {
                    HostId = HostId,
                    HostName = HostName,
                    Online = true,
                    ListenPort = ListenPort,
                    LanIps = _lanIps.ToList(),
                    PublicIpv6s = _publicIpv6s.ToList(),
                    ObservedIp = ObservedIp,
                    UdpEndpoint = _udpEndpoint,
                    LanUdpEndpoints = _lanUdpEndpoints.ToList(),
                    LastSeenMs = _lastSeenUtc.ToUnixTimeMilliseconds()
                };
            }
        }

        public async Task SendJsonAsync<T>(T message, CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await RelayProtocol.WriteJsonAsync(_stream, message, ct).ConfigureAwait(false);
                lock (_metaLock)
                {
                    _lastSeenUtc = DateTimeOffset.UtcNow;
                }
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { _stream.Dispose(); } catch { }
            try { _tcp.Dispose(); } catch { }
            try { _writeLock.Dispose(); } catch { }
        }
    }

    private readonly record struct BoundPeer(string Role, TcpClient Tcp, Stream Stream) : IDisposable
    {
        public void Dispose()
        {
            try { Stream.Dispose(); } catch { }
            try { Tcp.Dispose(); } catch { }
        }
    }

    private sealed class PendingTunnelSession : IDisposable
    {
        private readonly object _lock = new();
        private readonly CancellationTokenSource _pairedOrDisposedCts = new();
        private readonly OnlineHostSession _hostSession;
        private BoundPeer? _host;
        private BoundPeer? _client;
        private bool _hostRelayNotified;
        private bool _disposed;

        public string SessionId { get; }
        public string HostBindToken { get; }
        public string ClientBindToken { get; }
        public DateTimeOffset ExpiresAtUtc { get; }
        public CancellationToken PairedOrDisposedToken => _pairedOrDisposedCts.Token;

        public PendingTunnelSession(
            string sessionId,
            string hostBindToken,
            string clientBindToken,
            OnlineHostSession hostSession,
            DateTimeOffset expiresAtUtc,
            bool hostRelayAlreadyNotified)
        {
            SessionId = sessionId;
            HostBindToken = hostBindToken;
            ClientBindToken = clientBindToken;
            _hostSession = hostSession;
            ExpiresAtUtc = expiresAtUtc;
            _hostRelayNotified = hostRelayAlreadyNotified;
        }

        public bool TryClaimHostRelayNotification(out OnlineHostSession? hostSession)
        {
            lock (_lock)
            {
                if (_disposed || _hostRelayNotified || _host is not null || DateTimeOffset.UtcNow > ExpiresAtUtc)
                {
                    hostSession = null;
                    return false;
                }

                _hostRelayNotified = true;
                hostSession = _hostSession;
                return true;
            }
        }

        public (bool Accepted, string Reason, (BoundPeer Host, BoundPeer Client)? Paired) TryAttach(BoundPeer peer)
        {
            lock (_lock)
            {
                if (_disposed || DateTimeOffset.UtcNow > ExpiresAtUtc)
                {
                    return (false, "Tunnel session expired", null);
                }

                if (peer.Role == "host")
                {
                    if (_host is not null) return (false, "Host role already bound", null);
                    _host = peer;
                }
                else
                {
                    if (_client is not null) return (false, "Client role already bound", null);
                    _client = peer;
                }

                if (_host is { } h && _client is { } c)
                {
                    _host = null;
                    _client = null;
                    try { _pairedOrDisposedCts.Cancel(); } catch { }
                    return (true, string.Empty, (h, c));
                }

                return (true, string.Empty, null);
            }
        }

        public void Dispose()
        {
            BoundPeer? h;
            BoundPeer? c;
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                h = _host;
                c = _client;
                _host = null;
                _client = null;
            }

            try { _pairedOrDisposedCts.Cancel(); } catch { }
            h?.Dispose();
            c?.Dispose();
            _pairedOrDisposedCts.Dispose();
        }
    }

    private sealed class ActiveTunnelSession : IDisposable
    {
        private readonly string _sessionId;
        private readonly BoundPeer _host;
        private readonly BoundPeer _client;
        private int _disposed;

        public ActiveTunnelSession(string sessionId, BoundPeer host, BoundPeer client)
        {
            _sessionId = sessionId;
            _host = host;
            _client = client;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _host.Dispose();
            _client.Dispose();
        }
    }
}
