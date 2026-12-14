using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using GlintBox.Remote.Client.Media;
using GlintBox.Remote.Core.Discovery;
using GlintBox.Remote.Core.Models;
using GlintBox.Remote.Core.Protocol;
using GlintBox.Remote.Core.Relay;
using GlintBox.Remote.Core.Security;

namespace GlintBox.Remote.Client.Session;

public enum RemoteClientConnectionState
{
    Idle,
    Connecting,
    Connected,
    Error
}

public sealed class RemoteViewerSnapshot
{
    public RemoteClientConnectionState State { get; init; } = RemoteClientConnectionState.Idle;
    public string HostId { get; init; } = string.Empty;
    public string HostName { get; init; } = string.Empty;
    public string ConnectedIp { get; init; } = string.Empty;
    public string TransportPath { get; init; } = string.Empty;
    public bool IsRelayed { get; init; }
    public int Port { get; init; } = 19789;
    public int VideoWidth { get; init; } = 1280;
    public int VideoHeight { get; init; } = 720;
    public int Fps { get; init; }
    public long RttMs { get; init; }
    public bool PrivacyCurtainActive { get; init; }
    public bool AudioMuted { get; init; }
    public bool ClipboardEnabled { get; init; } = true;
    public bool DesktopLockedOrSecure { get; init; }
    public string? ActiveTargetId { get; init; }
    public string? ActiveTargetTitle { get; init; }
    public List<DisplayTargetInfo> Targets { get; init; } = new();
    public string? Notice { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed class WindowsRemoteClientSession : IDisposable
{
    private const int WmClipboardUpdate = 0x031D;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private readonly Dispatcher _dispatcher;
    private readonly RemoteIdentityStore _localIdentity;
    private readonly MfH264Decoder _videoDecoder = new();
    private readonly MfAacDecoderPlayer _audioPlayer = new();

    private CancellationTokenSource? _cts;
    private PrioritizedFrameWriter? _writer;
    private SslStream? _ssl;
    private TcpClient? _tcp;
    private IDisposable? _extraTransport;
    private HwndSource? _clipboardHwnd;
    private string? _lastRemoteClipSha;
    private string? _lastSentClipSha;
    private DateTimeOffset _lastClipApplyUtc = DateTimeOffset.MinValue;
    private long _textSeq = 1;
    private int _framesInWindow;
    private long _lastAutoLanUpgradeTicks;
    private bool _disposed;

    private RemoteViewerSnapshot _snapshot = new();
    private readonly object _stateLock = new();

    public RemoteViewerSnapshot CurrentSnapshot
    {
        get { lock (_stateLock) return _snapshot; }
    }

    public event Action<RemoteViewerSnapshot>? SnapshotChanged;
    public event Action<byte[], int, int>? VideoFrameReady;
    public event Action<PairedRemoteDevice>? MutualPeerTrusted;

    public WindowsRemoteClientSession(Dispatcher dispatcher, RemoteIdentityStore localIdentity)
    {
        _dispatcher = dispatcher;
        _localIdentity = localIdentity;
    }

    public void ConnectWithPairingOffer(RemotePairingOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        StartConnection(
            targetHostId: offer.HostId,
            targetHostName: offer.HostName,
            expectedFingerprint: offer.CertFingerprintSha256,
            candidateIps: offer.LanIps,
            candidateIpv6s: new List<string>(),
            port: offer.Port,
            pairingToken: offer.Token,
            overrideRelayServer: offer.RelayServer,
            overrideRelayToken: offer.RelayToken);
    }

    public void ConnectToPairedHost(PairedRemoteHost host, IReadOnlyList<string>? preferredIps = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        var ips = (preferredIps ?? Enumerable.Empty<string>())
            .Concat(host.LanIps)
            .Where(ip => !string.IsNullOrWhiteSpace(ip))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        StartConnection(
            targetHostId: host.HostId,
            targetHostName: host.HostName,
            expectedFingerprint: host.CertFingerprintSha256,
            candidateIps: ips,
            candidateIpv6s: (host.PublicIpv6s ?? new List<string>()).ToList(),
            port: host.Port,
            pairingToken: null,
            overrideRelayServer: host.RelayServer,
            overrideRelayToken: host.RelayToken);
    }

    private void StartConnection(
        string targetHostId,
        string targetHostName,
        string expectedFingerprint,
        List<string> candidateIps,
        List<string> candidateIpv6s,
        int port,
        string? pairingToken,
        string? overrideRelayServer,
        string? overrideRelayToken)
    {
        Disconnect();

        if (string.Equals(targetHostId, _localIdentity.HostId, StringComparison.OrdinalIgnoreCase))
        {
            UpdateSnapshot(s => new RemoteViewerSnapshot
            {
                State = RemoteClientConnectionState.Error,
                HostId = targetHostId,
                HostName = targetHostName,
                ErrorMessage = "不能连接并控制本机自身"
            });
            return;
        }

        var localSettings = _localIdentity.GetSettings();
        var effectiveRelayServer = !string.IsNullOrWhiteSpace(overrideRelayServer)
            ? overrideRelayServer.Trim()
            : (localSettings.RelayEnabled && !string.IsNullOrWhiteSpace(localSettings.RelayServerAddress)
                ? localSettings.RelayServerAddress.Trim()
                : null);
        var effectiveRelayToken = !string.IsNullOrWhiteSpace(overrideRelayToken)
            ? overrideRelayToken.Trim()
            : (localSettings.RelayEnabled && !string.IsNullOrWhiteSpace(localSettings.RelayAccessToken)
                ? localSettings.RelayAccessToken.Trim()
                : null);
        var hasRelay = !string.IsNullOrWhiteSpace(effectiveRelayServer) && !string.IsNullOrWhiteSpace(effectiveRelayToken);

        if (candidateIps.Count == 0 && candidateIpv6s.Count == 0 && !hasRelay)
        {
            UpdateSnapshot(_ => new RemoteViewerSnapshot
            {
                State = RemoteClientConnectionState.Error,
                HostId = targetHostId,
                HostName = targetHostName,
                ErrorMessage = "未找到目标电脑的局域网 IP，也未配置中继服务器；请刷新列表、修改直连 IP 或启用 VPS 中继"
            });
            return;
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        var initialTargetLabel = candidateIps.Count > 0 ? $"{candidateIps[0]}:{port}" : (effectiveRelayServer ?? "中继网络");
        UpdateSnapshot(_ => new RemoteViewerSnapshot
        {
            State = RemoteClientConnectionState.Connecting,
            HostId = targetHostId,
            HostName = targetHostName,
            Port = port,
            Notice = $"正在连接 {initialTargetLabel} ..."
        });

        _ = Task.Run(() => RunSessionAsync(
            targetHostId,
            targetHostName,
            expectedFingerprint,
            candidateIps,
            candidateIpv6s,
            port,
            pairingToken,
            effectiveRelayServer,
            effectiveRelayToken,
            localSettings,
            ct), ct);
    }

    private sealed record TlsTransportResult(
        TcpClient? Tcp,
        SslStream Ssl,
        X509Certificate2 PeerServerCert,
        string ConnectedIp,
        string TransportPath,
        bool IsRelayed,
        bool IsWanP2p,
        int EffectivePort,
        List<string> DiscoveredLanIps,
        List<string> DiscoveredIpv6s,
        IDisposable? ExtraTransport = null);

    private async Task<TlsTransportResult?> TryRaceDirectTlsAsync(
        IReadOnlyList<string> candidateAddresses,
        int port,
        string expectedFingerprint,
        string targetHostId,
        string pathLabelPrefix,
        TimeSpan perAttemptTimeout,
        CancellationToken ct)
    {
        var validIps = candidateAddresses
            .Where(s => IPAddress.TryParse(s, out _))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (validIps.Count == 0) return null;

        using var raceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = validIps.Select(ip => TryConnectSingleDirectTlsAsync(
            ip,
            port,
            expectedFingerprint,
            targetHostId,
            perAttemptTimeout,
            raceCts.Token)).ToList();

        TlsTransportResult? winner = null;
        var remaining = new List<Task<TlsTransportResult?>>(tasks);
        while (remaining.Count > 0)
        {
            var completed = await Task.WhenAny(remaining).ConfigureAwait(false);
            remaining.Remove(completed);
            TlsTransportResult? res = null;
            try { res = await completed.ConfigureAwait(false); } catch { }
            if (res is not null)
            {
                winner = res with { TransportPath = $"{pathLabelPrefix} ({res.ConnectedIp})" };
                raceCts.Cancel();
                break;
            }
        }

        // Clean up any slower/losing sockets cleanly
        foreach (var rem in remaining)
        {
            _ = rem.ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && t.Result is { } loser)
                {
                    try { loser.Ssl.Dispose(); } catch { }
                    try { loser.Tcp?.Dispose(); } catch { }
                    try { loser.ExtraTransport?.Dispose(); } catch { }
                    loser.PeerServerCert.Dispose();
                }
            }, TaskScheduler.Default);
        }

        return winner;
    }

    private static async Task<TlsTransportResult?> TryConnectSingleDirectTlsAsync(
        string ipStr,
        int port,
        string expectedFingerprint,
        string targetHostId,
        TimeSpan timeout,
        CancellationToken ct)
    {
        X509Certificate2? candidateCert = null;
        TcpClient? tcp = null;
        SslStream? ssl = null;
        try
        {
            if (!IPAddress.TryParse(ipStr, out var addr)) return null;
            tcp = new TcpClient(addr.AddressFamily) { NoDelay = true };
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connCts.CancelAfter(timeout);
            await tcp.ConnectAsync(addr, port, connCts.Token).ConfigureAwait(false);

            ssl = new SslStream(
                tcp.GetStream(),
                leaveInnerStreamOpen: false,
                (_, cert, _, _) =>
                {
                    if (cert is null) return false;
                    using var copy = new X509Certificate2(cert);
                    var fp = RemoteIdentityStore.ComputeFingerprintSha256(copy.RawData);
                    if (!string.Equals(fp, expectedFingerprint, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                    candidateCert = X509CertificateLoader.LoadCertificate(copy.RawData);
                    return true;
                });

            var authOpts = new SslClientAuthenticationOptions
            {
                TargetHost = $"glintbox-{targetHostId}",
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            };
            await ssl.AuthenticateAsClientAsync(authOpts, connCts.Token).ConfigureAwait(false);
            if (candidateCert is null)
            {
                ssl.Dispose();
                tcp.Dispose();
                return null;
            }

            return new TlsTransportResult(
                tcp,
                ssl,
                candidateCert,
                ipStr,
                ipStr,
                IsRelayed: false,
                IsWanP2p: false,
                port,
                new List<string>(),
                new List<string>());
        }
        catch
        {
            candidateCert?.Dispose();
            try { ssl?.Dispose(); } catch { }
            try { tcp?.Dispose(); } catch { }
            return null;
        }
    }

    private async Task<TlsTransportResult> EstablishTlsTransportAsync(
        string targetHostId,
        List<string> candidateIps,
        List<string> candidateIpv6s,
        int port,
        string expectedFingerprint,
        string? relayServer,
        string? relayToken,
        RemoteDesktopSettings localSettings,
        CancellationToken ct)
    {
        var hasRelay = !string.IsNullOrWhiteSpace(relayServer) && !string.IsNullOrWhiteSpace(relayToken);
        var discoveredLanIps = new List<string>(candidateIps);
        var discoveredIpv6s = new List<string>(candidateIpv6s);
        var effectivePort = port;
        var discoveredServerUdpPort = 0;

        // Tier 1: Fast parallel LAN IPv4 direct race
        if (candidateIps.Count > 0)
        {
            UpdateSnapshot(s => CloneWith(s, notice: $"正在尝试局域网直连 ({string.Join(", ", candidateIps.Take(2))})..."));
            var lanWinner = await TryRaceDirectTlsAsync(
                candidateIps,
                effectivePort,
                expectedFingerprint,
                targetHostId,
                "局域网直连",
                hasRelay ? TimeSpan.FromMilliseconds(2200) : TimeSpan.FromMilliseconds(3500),
                ct).ConfigureAwait(false);
            if (lanWinner is not null)
            {
                return lanWinner;
            }
        }

        // Tier 2: Signaling lookup -> fresh LAN / Public IPv6 direct
        if (hasRelay)
        {
            UpdateSnapshot(s => CloneWith(s, notice: "局域网未通，正在通过中继信令查询目标主机在线状态..."));
            var queryRes = await RelayWireClient.QueryHostsAsync(
                relayServer!,
                relayToken!,
                _localIdentity.HostId,
                new[] { targetHostId },
                ct).ConfigureAwait(false);
            if (!queryRes.Ok)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(queryRes.Message) ? "中继信令认证失败" : queryRes.Message);
            }

            var presence = queryRes.Hosts.FirstOrDefault(h => string.Equals(h.HostId, targetHostId, StringComparison.OrdinalIgnoreCase));
            if (presence is null || !presence.Online)
            {
                throw new InvalidOperationException("目标电脑局域网不可达，且当前未在线连接到中继服务器");
            }

            if (presence.ListenPort is >= 1 and <= 65535)
            {
                effectivePort = presence.ListenPort;
            }
            if (queryRes.UdpPort > 0)
            {
                discoveredServerUdpPort = queryRes.UdpPort;
            }

            var freshLan = (presence.LanIps ?? new List<string>())
                .Where(ip => !candidateIps.Contains(ip, StringComparer.OrdinalIgnoreCase))
                .ToList();
            if (presence.LanIps is not null)
            {
                discoveredLanIps = presence.LanIps.Concat(discoveredLanIps).Distinct(StringComparer.Ordinal).ToList();
            }
            if (presence.PublicIpv6s is not null)
            {
                discoveredIpv6s = presence.PublicIpv6s.Concat(discoveredIpv6s).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }

            if (freshLan.Count > 0)
            {
                UpdateSnapshot(s => CloneWith(s, notice: $"探测到主机新内网地址，正在尝试直连 ({freshLan[0]})..."));
                var freshLanWinner = await TryRaceDirectTlsAsync(
                    freshLan,
                    effectivePort,
                    expectedFingerprint,
                    targetHostId,
                    "局域网直连",
                    TimeSpan.FromMilliseconds(1200),
                    ct).ConfigureAwait(false);
                if (freshLanWinner is not null)
                {
                    return freshLanWinner with { DiscoveredLanIps = discoveredLanIps, DiscoveredIpv6s = discoveredIpv6s };
                }
            }
        }

        // Public IPv6 Direct attempt (via signaling-discovered or cached IPv6)
        if (localSettings.AllowWanDirectIpv6 && discoveredIpv6s.Count > 0)
        {
            UpdateSnapshot(s => CloneWith(s, notice: "正在尝试公网 IPv6 直连（免中继流量）..."));
            var v6Winner = await TryRaceDirectTlsAsync(
                discoveredIpv6s,
                effectivePort,
                expectedFingerprint,
                targetHostId,
                "公网 IPv6 直连",
                TimeSpan.FromMilliseconds(2200),
                ct).ConfigureAwait(false);
            if (v6Winner is not null)
            {
                return v6Winner with { DiscoveredLanIps = discoveredLanIps, DiscoveredIpv6s = discoveredIpv6s };
            }
        }

        // Tier 3 & Tier 4: Signaling request -> IPv4 UDP Hole Punching P2P -> Zero-Trust VPS E2E Encrypted Relay Fallback
        if (!hasRelay)
        {
            throw new InvalidOperationException($"无法直连目标电脑端口 {effectivePort}，且未启用 VPS 中继");
        }

        UdpClient? p2pUdp = null;
        string? clientUdpEndpoint = null;
        var clientLanUdpEps = new List<string>();
        if (localSettings.AllowWanUdpP2p)
        {
            var relayUdpEp = await RelayWireClient.ResolveUdpEndPointAsync(
                relayServer!,
                discoveredServerUdpPort,
                AddressFamily.InterNetwork,
                ct).ConfigureAwait(false);
            if (relayUdpEp is not null)
            {
                p2pUdp = RelayWireClient.CreateDirectUdpClient(relayUdpEp);
                clientUdpEndpoint = await RelayWireClient.ProbeUdpOnSocketAsync(
                    p2pUdp,
                    relayServer!,
                    discoveredServerUdpPort,
                    ct).ConfigureAwait(false);
                clientLanUdpEps = RelayWireClient.GetLocalUdpEndpoints(p2pUdp);
                if (string.IsNullOrWhiteSpace(clientUdpEndpoint) && clientLanUdpEps.Count == 0)
                {
                    p2pUdp.Dispose();
                    p2pUdp = null;
                }
            }
        }

        UpdateSnapshot(s => CloneWith(s, notice: "公网 IPv6 直连未通，正在协商跨网 P2P / 中继建链..."));
        RelayRequestConnectResult connectRes;
        try
        {
            connectRes = await RelayWireClient.RequestConnectAsync(
                relayServer!,
                relayToken!,
                _localIdentity.HostId,
                _localIdentity.HostName,
                targetHostId,
                clientUdpEndpoint,
                ct,
                clientLanUdpEps).ConfigureAwait(false);
        }
        catch
        {
            p2pUdp?.Dispose();
            throw;
        }

        if (!connectRes.Ok || string.IsNullOrWhiteSpace(connectRes.SessionId) || string.IsNullOrWhiteSpace(connectRes.BindToken))
        {
            p2pUdp?.Dispose();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(connectRes.Message) ? "中继建链请求失败" : connectRes.Message);
        }

        // Tier 3: IPv4 UDP Hole Punching Direct P2P (Zero VPS media traffic)
        if (p2pUdp is not null &&
            localSettings.AllowWanUdpP2p &&
            connectRes.P2pEnabled &&
            (!string.IsNullOrWhiteSpace(connectRes.HostUdpEndpoint) || connectRes.HostLanUdpEndpoints.Count > 0) &&
            !string.IsNullOrWhiteSpace(connectRes.PunchCookie))
        {
            UdpHolePunchResult? p2pResult = null;
            X509Certificate2? p2pCert = null;
            SslStream? p2pSsl = null;
            try
            {
                var peerLabel = connectRes.HostUdpEndpoint ?? connectRes.HostLanUdpEndpoints.FirstOrDefault() ?? "P2P";
                UpdateSnapshot(s => CloneWith(s, notice: $"正在尝试 IPv4 UDP 打洞直连 ({peerLabel})..."));
                p2pResult = await UdpHolePunchClient.TryConnectAsync(
                    p2pUdp,
                    connectRes.SessionId,
                    connectRes.HostUdpEndpoint,
                    connectRes.PunchCookie,
                    TimeSpan.FromMilliseconds(2200),
                    ct,
                    connectRes.HostLanUdpEndpoints).ConfigureAwait(false);
                if (p2pResult is not null)
                {
                    p2pUdp = null; // Ownership transferred to p2pResult
                    UpdateSnapshot(s => CloneWith(s, notice: "UDP 打洞成功，正在执行 TLS 1.3 端到端加密握手..."));
                    p2pSsl = new SslStream(
                        p2pResult.Stream,
                        leaveInnerStreamOpen: false,
                        (_, cert, _, _) =>
                        {
                            if (cert is null) return false;
                            using var copy = new X509Certificate2(cert);
                            var fp = RemoteIdentityStore.ComputeFingerprintSha256(copy.RawData);
                            if (!string.Equals(fp, expectedFingerprint, StringComparison.OrdinalIgnoreCase))
                            {
                                return false;
                            }
                            p2pCert = X509CertificateLoader.LoadCertificate(copy.RawData);
                            return true;
                        });

                    var authOpts = new SslClientAuthenticationOptions
                    {
                        TargetHost = $"glintbox-{targetHostId}",
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                    };
                    using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    hsCts.CancelAfter(TimeSpan.FromSeconds(10));
                    await p2pSsl.AuthenticateAsClientAsync(authOpts, hsCts.Token).ConfigureAwait(false);

                    if (p2pCert is null)
                    {
                        throw new InvalidOperationException("远程主机证书指纹验证失败");
                    }

                    return new TlsTransportResult(
                        Tcp: null,
                        Ssl: p2pSsl,
                        PeerServerCert: p2pCert,
                        ConnectedIp: p2pResult.RemoteEndPoint.Address.ToString(),
                        TransportPath: $"公网 P2P 直连 ({p2pResult.RemoteEndPoint})",
                        IsRelayed: false,
                        IsWanP2p: true,
                        EffectivePort: effectivePort,
                        DiscoveredLanIps: discoveredLanIps,
                        DiscoveredIpv6s: discoveredIpv6s,
                        ExtraTransport: p2pResult);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                p2pCert?.Dispose();
                try { p2pSsl?.Dispose(); } catch { }
                try { p2pResult?.Dispose(); } catch { }
                try { p2pUdp?.Dispose(); } catch { }
                throw;
            }
            catch
            {
                p2pCert?.Dispose();
                try { p2pSsl?.Dispose(); } catch { }
                try { p2pResult?.Dispose(); } catch { }
            }
        }
        try { p2pUdp?.Dispose(); } catch { }

        // Tier 4: Zero-Trust VPS E2E Encrypted Relay Fallback
        UpdateSnapshot(s => CloneWith(s, notice: "P2P 直连未通，正在建立 VPS 端到端加密中继隧道..."));

        RelayBoundTunnel? boundTunnel = null;
        X509Certificate2? peerCert = null;
        SslStream? ssl = null;
        try
        {
            boundTunnel = await RelayWireClient.BindDataTunnelAsync(
                relayServer!,
                relayToken!,
                connectRes.SessionId,
                "client",
                connectRes.BindToken,
                TimeSpan.FromSeconds(12),
                ct).ConfigureAwait(false);

            UpdateSnapshot(s => CloneWith(s, notice: "中继隧道已就绪，正在执行 TLS 1.3 端到端加密握手..."));
            ssl = new SslStream(
                boundTunnel.Stream,
                leaveInnerStreamOpen: false,
                (_, cert, _, _) =>
                {
                    if (cert is null) return false;
                    using var copy = new X509Certificate2(cert);
                    var fp = RemoteIdentityStore.ComputeFingerprintSha256(copy.RawData);
                    if (!string.Equals(fp, expectedFingerprint, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                    peerCert = X509CertificateLoader.LoadCertificate(copy.RawData);
                    return true;
                });

            var authOpts = new SslClientAuthenticationOptions
            {
                TargetHost = $"glintbox-{targetHostId}",
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            };
            using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hsCts.CancelAfter(TimeSpan.FromSeconds(12));
            await ssl.AuthenticateAsClientAsync(authOpts, hsCts.Token).ConfigureAwait(false);

            if (peerCert is null)
            {
                throw new InvalidOperationException("远程主机证书指纹验证失败");
            }

            return new TlsTransportResult(
                boundTunnel.Tcp,
                ssl,
                peerCert,
                "VPS 中继",
                "VPS 加密中继",
                IsRelayed: true,
                IsWanP2p: false,
                effectivePort,
                discoveredLanIps,
                discoveredIpv6s);
        }
        catch
        {
            peerCert?.Dispose();
            try { ssl?.Dispose(); } catch { }
            try { boundTunnel?.Dispose(); } catch { }
            throw;
        }
    }

    private async Task RunSessionAsync(
        string targetHostId,
        string targetHostName,
        string expectedFingerprint,
        List<string> candidateIps,
        List<string> candidateIpv6s,
        int port,
        string? pairingToken,
        string? relayServer,
        string? relayToken,
        RemoteDesktopSettings localSettings,
        CancellationToken ct)
    {
        TcpClient? tcp = null;
        SslStream? ssl = null;
        IDisposable? extraTransport = null;
        X509Certificate2? peerServerCert = null;

        try
        {
            var transport = await EstablishTlsTransportAsync(
                targetHostId,
                candidateIps,
                candidateIpv6s,
                port,
                expectedFingerprint,
                relayServer,
                relayToken,
                localSettings,
                ct).ConfigureAwait(false);

            tcp = transport.Tcp;
            ssl = transport.Ssl;
            extraTransport = transport.ExtraTransport;
            peerServerCert = transport.PeerServerCert;
            var connectedIp = transport.ConnectedIp;
            var transportPath = transport.TransportPath;
            var isRelayed = transport.IsRelayed;
            var isWanP2p = transport.IsWanP2p;
            var effectivePort = transport.EffectivePort;

            _tcp = tcp;
            _ssl = ssl;
            _extraTransport = extraTransport;

            var challengeFrame = await RemoteFrameProtocol.ReadFrameAsync(ssl, ct).ConfigureAwait(false)
                ?? throw new EndOfStreamException("握手阶段连接中断");
            if (challengeFrame.Type != RemoteFrameType.AuthChallenge)
            {
                throw new InvalidDataException("无效的身份握手帧");
            }

            var challenge = RemoteFrameProtocol.DecodeJson<AuthChallengeMessage>(challengeFrame.Payload)
                ?? throw new InvalidDataException("握手参数无效");
            var nonce = Convert.FromBase64String(challenge.NonceBase64);
            var hostSig = Convert.FromBase64String(challenge.HostSignatureBase64);

            if (!RemoteIdentityStore.VerifyCertPublicKeyDer(peerServerCert, nonce, hostSig))
            {
                throw new InvalidOperationException("对方电脑身份签名校验失败");
            }

            var clientSig = _localIdentity.SignWithHostKeyDer(nonce);
            var resp = new AuthResponseMessage
            {
                DeviceId = _localIdentity.HostId,
                DeviceName = _localIdentity.HostName,
                PublicKeySpkiBase64 = _localIdentity.GetHostPublicKeySpkiBase64(),
                PairingToken = pairingToken,
                ClientSignatureBase64 = Convert.ToBase64String(clientSig),
                RequestControl = true,
                PeerCertificateDerBase64 = _localIdentity.GetHostCertificateDerBase64(),
                PeerHostId = _localIdentity.HostId,
                PeerHostName = _localIdentity.HostName,
                PeerListenPort = localSettings.ListenPort,
                PeerLanIps = LanDiscoveryResponder.GetLanIpv4Addresses(),
                PeerRelayServer = relayServer,
                PeerRelayToken = relayToken
            };

            await RemoteFrameProtocol.WriteFrameAsync(
                ssl,
                RemoteFrameType.AuthResponse,
                0,
                RemoteFrameProtocol.EncodeJson(RemoteFrameType.AuthResponse, resp),
                ct).ConfigureAwait(false);

            var resultFrame = await RemoteFrameProtocol.ReadFrameAsync(ssl, ct).ConfigureAwait(false)
                ?? throw new EndOfStreamException("等待认证结果时连接断开");
            if (resultFrame.Type != RemoteFrameType.AuthResult)
            {
                throw new InvalidDataException("未知的认证结果帧");
            }

            var authRes = RemoteFrameProtocol.DecodeJson<AuthResultMessage>(resultFrame.Payload)
                ?? throw new InvalidDataException("认证响应无效");
            if (!authRes.Success)
            {
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(authRes.Message) ? "对方主机拒绝连接" : authRes.Message);
            }

            var actualHostName = string.IsNullOrWhiteSpace(challenge.HostName) ? targetHostName : challenge.HostName;
            // NEVER put Relay or WAN P2P IP into LanIps!
            var ipsToPersist = (isRelayed || isWanP2p
                    ? transport.DiscoveredLanIps
                    : new[] { connectedIp }.Concat(transport.DiscoveredLanIps))
                .Where(x => !string.IsNullOrWhiteSpace(x) && IPAddress.TryParse(x, out var a) && a.AddressFamily == AddressFamily.InterNetwork)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            _localIdentity.UpsertPairedHost(new PairedRemoteHost
            {
                HostId = targetHostId,
                HostName = actualHostName,
                CertFingerprintSha256 = expectedFingerprint.ToUpperInvariant(),
                Port = effectivePort,
                LanIps = ipsToPersist,
                PublicIpv6s = transport.DiscoveredIpv6s,
                RelayServer = relayServer,
                RelayToken = relayToken,
                PairedAtUtc = DateTimeOffset.UtcNow,
                LastConnectedUtc = DateTimeOffset.UtcNow
            });

            if (!string.IsNullOrWhiteSpace(relayServer) &&
                !string.IsNullOrWhiteSpace(relayToken) &&
                (!localSettings.RelayEnabled || string.IsNullOrWhiteSpace(localSettings.RelayServerAddress)))
            {
                var updatedSettings = _localIdentity.GetSettings();
                updatedSettings.RelayEnabled = true;
                updatedSettings.RelayServerAddress = relayServer;
                updatedSettings.RelayAccessToken = relayToken;
                _localIdentity.SaveSettings(updatedSettings);
            }

            var peerSpki = RemoteIdentityStore.ExtractSpkiBase64FromCertificate(peerServerCert);
            if (!string.IsNullOrWhiteSpace(peerSpki) &&
                (authRes.Paired || _localIdentity.FindTrustedDevice(targetHostId) is null))
            {
                var dev = _localIdentity.AddOrUpdateTrustedDevice(
                    targetHostId,
                    actualHostName,
                    peerSpki,
                    allowControl: true);
                MutualPeerTrusted?.Invoke(dev);
            }

            _audioPlayer.Muted = !authRes.AudioEnabled;
            var initialTargetTitle = authRes.Targets.FirstOrDefault(t => t.Id == authRes.ActiveTargetId)?.Title;

            UpdateSnapshot(_ => new RemoteViewerSnapshot
            {
                State = RemoteClientConnectionState.Connected,
                HostId = targetHostId,
                HostName = actualHostName,
                ConnectedIp = connectedIp,
                TransportPath = string.IsNullOrWhiteSpace(authRes.TransportPath) ? transportPath : authRes.TransportPath,
                IsRelayed = isRelayed || authRes.IsRelayed,
                Port = effectivePort,
                AudioMuted = !authRes.AudioEnabled,
                ClipboardEnabled = authRes.ClipboardEnabled,
                PrivacyCurtainActive = authRes.PrivacyCurtainActive,
                Targets = authRes.Targets,
                ActiveTargetId = authRes.ActiveTargetId,
                ActiveTargetTitle = initialTargetTitle
            });

            var writer = new PrioritizedFrameWriter();
            _writer = writer;
            if (authRes.ClipboardEnabled)
            {
                StartClipboardMonitor();
            }

            writer.Enqueue(RemoteFrameType.VideoRequestKeyframe, 0, Array.Empty<byte>());

            using var sessionLoopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var lanProbeIps = transport.DiscoveredLanIps.Concat(candidateIps)
                .Where(ip => !string.IsNullOrWhiteSpace(ip))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            Task? autoLanTask = null;
            if ((isRelayed || isWanP2p) && pairingToken is null && lanProbeIps.Count > 0)
            {
                autoLanTask = Task.Run(async () =>
                {
                    var upgradeFired = 0;
                    while (!sessionLoopCts.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10), sessionLoopCts.Token).ConfigureAwait(false);
                        var nowTicks = Environment.TickCount64;
                        var prevUpgradeTicks = Volatile.Read(ref _lastAutoLanUpgradeTicks);
                        if (prevUpgradeTicks > 0 && nowTicks - prevUpgradeTicks < 25_000L)
                        {
                            continue;
                        }

                        var reachableIp = await ProbeFirstReachableLanIpAsync(lanProbeIps, effectivePort, sessionLoopCts.Token).ConfigureAwait(false);
                        if (reachableIp is null || Interlocked.Exchange(ref upgradeFired, 1) != 0)
                        {
                            continue;
                        }

                        Volatile.Write(ref _lastAutoLanUpgradeTicks, Environment.TickCount64);
                        UpdateSnapshot(s => CloneWith(s, notice: $"检测到局域网已恢复 ({reachableIp})，正在自动切回局域网直连（免流量）..."));
                        await Task.Delay(250, CancellationToken.None).ConfigureAwait(false);
                        var nextLanIps = new[] { reachableIp }.Concat(lanProbeIps).Distinct(StringComparer.Ordinal).ToList();
                        _ = _dispatcher.BeginInvoke(() => StartConnection(
                            targetHostId: targetHostId,
                            targetHostName: actualHostName,
                            expectedFingerprint: expectedFingerprint,
                            candidateIps: nextLanIps,
                            candidateIpv6s: transport.DiscoveredIpv6s,
                            port: effectivePort,
                            pairingToken: null,
                            overrideRelayServer: relayServer,
                            overrideRelayToken: relayToken));
                        break;
                    }
                }, sessionLoopCts.Token);
            }

            var writeTask = Task.Run(() => writer.WriteLoopAsync(ssl, sessionLoopCts.Token), sessionLoopCts.Token);
            var pingTask = Task.Run(() => PingLoopAsync(sessionLoopCts.Token), sessionLoopCts.Token);
            var readTask = Task.Run(() => ReadLoopAsync(ssl, sessionLoopCts.Token), sessionLoopCts.Token);

            await Task.WhenAny(writeTask, readTask, pingTask).ConfigureAwait(false);
            sessionLoopCts.Cancel();
            if (autoLanTask is not null)
            {
                try { await autoLanTask.ConfigureAwait(false); } catch { }
            }
            if (!ct.IsCancellationRequested && CurrentSnapshot.State == RemoteClientConnectionState.Connected)
            {
                UpdateSnapshot(s => CloneWith(s, state: RemoteClientConnectionState.Error, errorMessage: "远程连接已关闭"));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                UpdateSnapshot(s => CloneWith(s, state: RemoteClientConnectionState.Error, errorMessage: ex.Message));
            }
        }
        finally
        {
            StopClipboardMonitor();
            peerServerCert?.Dispose();
            try { _writer?.Dispose(); } catch { }
            _writer = null;
            try { ssl?.Dispose(); } catch { }
            try { tcp?.Dispose(); } catch { }
            try { extraTransport?.Dispose(); } catch { }
            _ssl = null;
            _tcp = null;
            _extraTransport = null;
        }
    }

    private static async Task<string?> ProbeFirstReachableLanIpAsync(
        IReadOnlyList<string> candidateIps,
        int port,
        CancellationToken ct)
    {
        foreach (var rawIp in candidateIps)
        {
            if (ct.IsCancellationRequested) break;
            if (!IPAddress.TryParse(rawIp, out var addr) || addr.AddressFamily != AddressFamily.InterNetwork) continue;
            try
            {
                using var probe = new TcpClient(AddressFamily.InterNetwork);
                using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                probeCts.CancelAfter(TimeSpan.FromMilliseconds(700));
                await probe.ConnectAsync(addr, port, probeCts.Token).ConfigureAwait(false);
                return rawIp;
            }
            catch
            {
            }
        }
        return null;
    }

    private async Task ReadLoopAsync(SslStream ssl, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var frame = await RemoteFrameProtocol.ReadFrameAsync(ssl, ct).ConfigureAwait(false);
            if (frame is null) break;
            HandleIncomingFrame(frame.Value);
        }
    }

    private void HandleIncomingFrame(RemoteFrame frame)
    {
        switch (frame.Type)
        {
            case RemoteFrameType.VideoConfig:
                var vcfg = RemoteFrameProtocol.DecodeJson<VideoConfigMessage>(frame.Payload);
                if (vcfg is not null)
                {
                    _videoDecoder.Configure(vcfg.Width, vcfg.Height);
                    UpdateSnapshot(s => CloneWith(
                        s,
                        videoWidth: vcfg.Width,
                        videoHeight: vcfg.Height,
                        activeTargetId: string.IsNullOrWhiteSpace(vcfg.TargetId) ? s.ActiveTargetId : vcfg.TargetId));
                }
                break;

            case RemoteFrameType.VideoFrame:
                var (vPts, isKey, annexB) = RemoteFrameProtocol.DecodeVideoPayload(frame.Payload);
                var decodedFrames = _videoDecoder.DecodeAnnexB(annexB.ToArray(), vPts, isKey);
                foreach (var df in decodedFrames)
                {
                    Interlocked.Increment(ref _framesInWindow);
                    VideoFrameReady?.Invoke(df.Bgra, df.Width, df.Height);
                }
                break;

            case RemoteFrameType.AudioConfig:
                var acfg = RemoteFrameProtocol.DecodeJson<AudioConfigMessage>(frame.Payload);
                if (acfg is not null)
                {
                    var asc = string.IsNullOrWhiteSpace(acfg.AudioSpecificConfigBase64)
                        ? new byte[] { 0x11, 0x90 }
                        : Convert.FromBase64String(acfg.AudioSpecificConfigBase64);
                    _audioPlayer.Configure(acfg.SampleRate, acfg.Channels, asc, enablePlayback: true);
                }
                break;

            case RemoteFrameType.AudioFrame:
                var (aPts, rawAac) = RemoteFrameProtocol.DecodeAudioPayload(frame.Payload);
                _ = _audioPlayer.DecodeToPcm16(rawAac.ToArray(), aPts, playToDevice: true);
                break;

            case RemoteFrameType.HostStateUpdate:
                var hst = RemoteFrameProtocol.DecodeJson<HostStateMessage>(frame.Payload);
                if (hst is not null)
                {
                    _audioPlayer.Muted = !hst.AudioEnabled;
                    UpdateSnapshot(s => CloneWith(
                        s,
                        privacyCurtainActive: hst.PrivacyCurtainActive,
                        desktopLockedOrSecure: hst.DesktopLockedOrSecure,
                        audioMuted: !hst.AudioEnabled,
                        activeTargetId: hst.ActiveTargetId ?? s.ActiveTargetId,
                        activeTargetTitle: hst.ActiveTargetTitle ?? s.ActiveTargetTitle,
                        targets: hst.Targets.Count > 0 ? hst.Targets : s.Targets,
                        notice: hst.Notice));
                }
                break;

            case RemoteFrameType.ClipboardText:
                if (!CurrentSnapshot.ClipboardEnabled) break;
                var clip = RemoteFrameProtocol.DecodeJson<ClipboardMessage>(frame.Payload);
                if (clip is not null && !string.IsNullOrEmpty(clip.Text))
                {
                    ApplyRemoteClipboard(clip.Text);
                }
                break;

            case RemoteFrameType.Ping:
                var ping = RemoteFrameProtocol.DecodeJson<PingPongMessage>(frame.Payload);
                if (ping is not null)
                {
                    EnqueueJson(RemoteFrameType.Pong, ping);
                }
                break;

            case RemoteFrameType.Pong:
                var pong = RemoteFrameProtocol.DecodeJson<PingPongMessage>(frame.Payload);
                if (pong is not null && pong.ClientTimestampMs > 0)
                {
                    var rtt = Math.Max(1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - pong.ClientTimestampMs);
                    UpdateSnapshot(s => CloneWith(s, rttMs: rtt));
                }
                break;
        }
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(1000, ct).ConfigureAwait(false);
            var fps = Interlocked.Exchange(ref _framesInWindow, 0);
            UpdateSnapshot(s => CloneWith(s, fps: fps));
            EnqueueJson(RemoteFrameType.Ping, new PingPongMessage
            {
                ClientTimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
        }
    }

    public void SendMouseAbs(double normX, double normY) =>
        EnqueueJson(RemoteFrameType.InputMouse, new InputMouseMessage { Action = "move_abs", X = normX, Y = normY });

    public void SendMouseButton(string action, int button) =>
        EnqueueJson(RemoteFrameType.InputMouse, new InputMouseMessage { Action = action, Button = button });

    public void SendMouseWheel(int wheelDelta)
    {
        if (wheelDelta == 0) return;
        EnqueueJson(RemoteFrameType.InputMouse, new InputMouseMessage { Action = "wheel", WheelDelta = wheelDelta });
    }

    public void SendKey(int virtualKey, bool isDown) =>
        EnqueueJson(RemoteFrameType.InputKey, new InputKeyMessage { Action = isDown ? "down" : "up", VirtualKey = virtualKey });

    public void SendKeyCombo(int virtualKey, params int[] modifiers) =>
        EnqueueJson(RemoteFrameType.InputKey, new InputKeyMessage
        {
            Action = modifiers.Length == 0 ? "tap" : "combo",
            VirtualKey = virtualKey,
            Modifiers = modifiers.Length == 0 ? null : modifiers.ToList()
        });

    public void SendText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var seq = Interlocked.Increment(ref _textSeq);
        EnqueueJson(RemoteFrameType.InputText, new InputTextMessage { Seq = seq, Text = text });
    }

    public void SendReleaseAll() =>
        _writer?.Enqueue(RemoteFrameType.InputReleaseAll, 0, Array.Empty<byte>());

    public void SetPrivacyCurtain(bool enabled) =>
        EnqueueJson(RemoteFrameType.ControlCommand, new ControlCommandMessage { Command = "set_privacy_curtain", Flag = enabled });

    public void SetAudioMuted(bool muted)
    {
        _audioPlayer.Muted = muted;
        UpdateSnapshot(s => CloneWith(s, audioMuted: muted));
        EnqueueJson(RemoteFrameType.ControlCommand, new ControlCommandMessage { Command = "set_audio_muted", Flag = muted });
    }

    public void SelectTarget(string targetId) =>
        EnqueueJson(RemoteFrameType.ControlCommand, new ControlCommandMessage { Command = "select_target", TargetId = targetId });

    public void SetQuality(int maxWidth, int fps, int bitrateKbps) =>
        EnqueueJson(RemoteFrameType.ControlCommand, new ControlCommandMessage
        {
            Command = "set_quality",
            IntValue = maxWidth,
            Fps = fps,
            BitrateKbps = bitrateKbps
        });

    public void RequestKeyframe() =>
        _writer?.Enqueue(RemoteFrameType.VideoRequestKeyframe, 0, Array.Empty<byte>());

    public void Disconnect()
    {
        try
        {
            if (_writer is not null && _ssl is not null)
            {
                _writer.Enqueue(RemoteFrameType.InputReleaseAll, 0, Array.Empty<byte>());
                EnqueueJson(RemoteFrameType.ControlCommand, new ControlCommandMessage { Command = "disconnect" });
            }
        }
        catch
        {
        }

        StopClipboardMonitor();
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _cts = null;

        try { _writer?.Dispose(); } catch { }
        _writer = null;
        try { _ssl?.Dispose(); } catch { }
        try { _tcp?.Dispose(); } catch { }
        try { _extraTransport?.Dispose(); } catch { }
        _ssl = null;
        _tcp = null;
        _extraTransport = null;

        UpdateSnapshot(_ => new RemoteViewerSnapshot());
    }

    private void EnqueueJson<T>(RemoteFrameType type, T message)
    {
        var w = _writer;
        if (w is null) return;
        w.Enqueue(type, 0, RemoteFrameProtocol.EncodeJson(type, message));
    }

    private void StartClipboardMonitor()
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || _clipboardHwnd is not null) return;
            var p = new HwndSourceParameters("GlintBoxRemoteClientClipboard")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0
            };
            _clipboardHwnd = new HwndSource(p);
            _clipboardHwnd.AddHook(ClipboardWndProc);
            _ = AddClipboardFormatListener(_clipboardHwnd.Handle);
        });
    }

    private void StopClipboardMonitor()
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_clipboardHwnd is null) return;
            try
            {
                _ = RemoveClipboardFormatListener(_clipboardHwnd.Handle);
                _clipboardHwnd.RemoveHook(ClipboardWndProc);
                _clipboardHwnd.Dispose();
            }
            catch
            {
            }
            _clipboardHwnd = null;
        });
    }

    private IntPtr ClipboardWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate && CurrentSnapshot.ClipboardEnabled && CurrentSnapshot.State == RemoteClientConnectionState.Connected)
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    var text = Clipboard.GetText();
                    if (!string.IsNullOrEmpty(text))
                    {
                        var bytes = Encoding.UTF8.GetBytes(text);
                        if (bytes.Length <= RemoteFrameProtocol.MaxClipboardBytes)
                        {
                            var sha = Convert.ToHexString(SHA256.HashData(bytes));
                            if ((string.Equals(sha, _lastRemoteClipSha, StringComparison.OrdinalIgnoreCase) &&
                                 (DateTimeOffset.UtcNow - _lastClipApplyUtc).TotalMilliseconds < 1500) ||
                                string.Equals(sha, _lastSentClipSha, StringComparison.OrdinalIgnoreCase))
                            {
                                return IntPtr.Zero;
                            }
                            _lastSentClipSha = sha;
                            EnqueueJson(RemoteFrameType.ClipboardText, new ClipboardMessage { Text = text, Sha256 = sha });
                        }
                    }
                }
            }
            catch
            {
            }
        }
        return IntPtr.Zero;
    }

    private void ApplyRemoteClipboard(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > RemoteFrameProtocol.MaxClipboardBytes) return;
        var sha = Convert.ToHexString(SHA256.HashData(bytes));
        _lastRemoteClipSha = sha;
        _lastClipApplyUtc = DateTimeOffset.UtcNow;

        _dispatcher.BeginInvoke(() =>
        {
            try
            {
                _lastRemoteClipSha = sha;
                _lastClipApplyUtc = DateTimeOffset.UtcNow;
                Clipboard.SetText(text);
            }
            catch
            {
            }
        });
    }

    private void UpdateSnapshot(Func<RemoteViewerSnapshot, RemoteViewerSnapshot> transform)
    {
        RemoteViewerSnapshot next;
        lock (_stateLock)
        {
            next = transform(_snapshot);
            _snapshot = next;
        }
        SnapshotChanged?.Invoke(next);
    }

    private static RemoteViewerSnapshot CloneWith(
        RemoteViewerSnapshot s,
        RemoteClientConnectionState? state = null,
        int? videoWidth = null,
        int? videoHeight = null,
        int? fps = null,
        long? rttMs = null,
        bool? privacyCurtainActive = null,
        bool? audioMuted = null,
        bool? desktopLockedOrSecure = null,
        string? activeTargetId = null,
        string? activeTargetTitle = null,
        List<DisplayTargetInfo>? targets = null,
        string? notice = null,
        string? errorMessage = null) => new()
    {
        State = state ?? s.State,
        HostId = s.HostId,
        HostName = s.HostName,
        ConnectedIp = s.ConnectedIp,
        TransportPath = s.TransportPath,
        IsRelayed = s.IsRelayed,
        Port = s.Port,
        VideoWidth = videoWidth ?? s.VideoWidth,
        VideoHeight = videoHeight ?? s.VideoHeight,
        Fps = fps ?? s.Fps,
        RttMs = rttMs ?? s.RttMs,
        PrivacyCurtainActive = privacyCurtainActive ?? s.PrivacyCurtainActive,
        AudioMuted = audioMuted ?? s.AudioMuted,
        ClipboardEnabled = s.ClipboardEnabled,
        DesktopLockedOrSecure = desktopLockedOrSecure ?? s.DesktopLockedOrSecure,
        ActiveTargetId = activeTargetId ?? s.ActiveTargetId,
        ActiveTargetTitle = activeTargetTitle ?? s.ActiveTargetTitle,
        Targets = targets ?? s.Targets,
        Notice = notice,
        ErrorMessage = errorMessage
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disconnect();
        try { _audioPlayer.Dispose(); } catch { }
        try { _videoDecoder.Dispose(); } catch { }
    }
}
