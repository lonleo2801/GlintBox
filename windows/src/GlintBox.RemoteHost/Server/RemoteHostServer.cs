using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using GlintBox.Remote.Core.Discovery;
using GlintBox.Remote.Core.Ipc;
using GlintBox.Remote.Core.Models;
using GlintBox.Remote.Core.Protocol;
using GlintBox.Remote.Core.Relay;
using GlintBox.Remote.Core.Security;
using GlintBox.RemoteHost.Capture;
using GlintBox.RemoteHost.Clipboard;
using GlintBox.RemoteHost.Input;
using GlintBox.RemoteHost.Media;
using GlintBox.RemoteHost.Overlay;
using GlintBox.RemoteHost.Privacy;
using GlintBox.RemoteHost.Relay;
using GlintBox.RemoteHost.SystemSupport;

namespace GlintBox.RemoteHost.Server;

public sealed class RemoteHostServer : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly RemoteIdentityStore _identity;
    private readonly DwmPrivacyCurtainProvider _curtain;
    private readonly ClipboardSyncMonitor _clipboard;
    private readonly WindowsInputInjector _input = new();
    private readonly KeepAwakeGuard _keepAwake = new();
    private readonly RelayHostAgent _relayAgent;
    private readonly object _ipcWriteLock = new();
    private readonly object _sessionLock = new();

    private TcpListener? _listener;
    private LanDiscoveryResponder? _discovery;
    private RemoteSessionBarWindow? _sessionBar;
    private IntPtr _sessionBarHwnd;
    private CancellationTokenSource? _serverCts;
    private CancellationTokenSource? _activeSessionCts;
    private ActiveClientSession? _activeSession;

    private RemoteDesktopSettings _settings;
    private readonly ActiveSessionStatus _status = new();
    private bool _disposed;

    public RemoteHostServer(Dispatcher dispatcher, string? customDataDir = null)
    {
        _dispatcher = dispatcher;
        _identity = new RemoteIdentityStore(customDataDir);
        _settings = _identity.GetSettings();
        _curtain = new DwmPrivacyCurtainProvider(_dispatcher);
        _clipboard = new ClipboardSyncMonitor(_dispatcher) { Enabled = _settings.ClipboardSyncEnabled };
        _relayAgent = new RelayHostAgent(_identity);
        _relayAgent.LogMessage += EmitLog;
        _relayAgent.StateChanged += (connected, statusText, observedIp) =>
        {
            _status.RelayConnected = connected;
            _status.RelayStatusText = statusText;
            _status.ObservedPublicIp = observedIp;
            EmitEvent(new RemoteHostIpcEvent
            {
                Event = "state_changed",
                Status = CloneStatus(),
                LanIps = LanDiscoveryResponder.GetLanIpv4Addresses()
            });
        };
        _relayAgent.IncomingRelayTunnelBound += OnIncomingRelayTunnelBound;
        _relayAgent.IncomingP2pTunnelReady += OnIncomingP2pTunnelReady;

        _curtain.StateChanged += active =>
        {
            _status.PrivacyCurtainActive = active;
            UpdateSessionBarUi();
            BroadcastStateToClientAndParent();
        };

        _clipboard.LocalClipboardChanged += (text, sha) =>
        {
            ActiveClientSession? session;
            lock (_sessionLock) session = _activeSession;
            session?.SendClipboard(text, sha);
        };
    }

    public void Start()
    {
        if (_serverCts is not null) return;
        _serverCts = new CancellationTokenSource();

        _keepAwake.SetEnabled(_settings.PreventSleepWhenEnabled);
        _status.KeepAwakeActive = _keepAwake.IsActive;
        _status.IsHostRunning = true;

        try
        {
            _listener = TcpListener.Create(_settings.ListenPort);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
        }
        catch
        {
            _listener = new TcpListener(IPAddress.Any, _settings.ListenPort);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
        }

        _discovery = new LanDiscoveryResponder(
            _identity.HostId,
            _identity.HostName,
            _identity.CertFingerprintSha256,
            _settings.ListenPort,
            _settings.DiscoveryPort);
        _discovery.Start();

        _ = Task.Run(() => EnsureWindowsFirewallRules(_settings.ListenPort, _settings.DiscoveryPort, _settings.AllowWanDirectIpv6));
        _relayAgent.Configure(_settings);

        EmitEvent(new RemoteHostIpcEvent
        {
            Event = "ready",
            HostId = _identity.HostId,
            HostName = _identity.HostName,
            CertFingerprintSha256 = _identity.CertFingerprintSha256,
            LanIps = LanDiscoveryResponder.GetLanIpv4Addresses(),
            TrustedDevices = _identity.GetTrustedDevices().ToList(),
            PairedHosts = _identity.GetPairedHosts().ToList(),
            Targets = GetAvailableTargets().Select(t => t.Info).ToList(),
            Status = CloneStatus()
        });

        _ = Task.Run(() => AcceptLoopAsync(_serverCts.Token), _serverCts.Token);
    }

    public void HandleIpcCommand(RemoteHostIpcCommand cmd)
    {
        switch (cmd.Action)
        {
            case "update_settings":
                if (cmd.Settings is not null)
                {
                    var oldPort = _settings.ListenPort;
                    var oldWanIpv6 = _settings.AllowWanDirectIpv6;
                    _settings = cmd.Settings;
                    _identity.SaveSettings(_settings);
                    _clipboard.Enabled = _settings.ClipboardSyncEnabled;
                    _keepAwake.SetEnabled(_settings.PreventSleepWhenEnabled);
                    _status.KeepAwakeActive = _keepAwake.IsActive;
                    _relayAgent.Configure(_settings);

                    if (oldWanIpv6 != _settings.AllowWanDirectIpv6)
                    {
                        _ = Task.Run(() => EnsureWindowsFirewallRules(_settings.ListenPort, _settings.DiscoveryPort, _settings.AllowWanDirectIpv6));
                    }

                    ActiveClientSession? sess;
                    lock (_sessionLock) sess = _activeSession;
                    sess?.UpdateSettings(_settings);

                    if (oldPort != _settings.ListenPort)
                    {
                        EmitLog($"监听端口变更为 {_settings.ListenPort}，将在下次启动时生效");
                    }
                    BroadcastStateToClientAndParent();
                }
                break;

            case "generate_pairing":
                var ips = LanDiscoveryResponder.GetLanIpv4Addresses();
                var includeRelay = _settings.RelayEnabled &&
                                   !string.IsNullOrWhiteSpace(_settings.RelayServerAddress) &&
                                   !string.IsNullOrWhiteSpace(_settings.RelayAccessToken);
                var offer = _identity.CreatePairingOffer(
                    _settings.ListenPort,
                    ips,
                    TimeSpan.FromMinutes(2),
                    relayServer: includeRelay ? _settings.RelayServerAddress : null,
                    relayToken: includeRelay ? _settings.RelayAccessToken : null);
                EmitEvent(new RemoteHostIpcEvent
                {
                    Event = "pairing_offer",
                    PairingOffer = offer
                });
                break;

            case "disconnect_client":
                DisconnectActiveSession("电脑端已停止远程控制");
                break;

            case "revoke_device":
                if (!string.IsNullOrWhiteSpace(cmd.DeviceId))
                {
                    _identity.RevokeTrustedDevice(cmd.DeviceId);
                    if (string.Equals(_status.ClientDeviceId, cmd.DeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        DisconnectActiveSession("设备已被电脑端解绑撤销信任");
                    }
                    EmitTrustedDevices();
                }
                break;

            case "add_trusted_device":
                if (cmd.TrustedDevice is not null && !string.IsNullOrWhiteSpace(cmd.TrustedDevice.DeviceId))
                {
                    _identity.AddOrUpdateTrustedDevice(
                        cmd.TrustedDevice.DeviceId,
                        cmd.TrustedDevice.DeviceName,
                        cmd.TrustedDevice.PublicKeySpkiBase64,
                        cmd.TrustedDevice.AllowControl);
                    EmitTrustedDevices();
                }
                break;

            case "set_privacy_curtain":
                _curtain.SetEnabled(cmd.Flag == true);
                break;

            case "select_target":
                if (!string.IsNullOrWhiteSpace(cmd.TargetId))
                {
                    ActiveClientSession? s;
                    lock (_sessionLock) s = _activeSession;
                    s?.SwitchTarget(cmd.TargetId);
                }
                break;

            case "request_state":
                EmitEvent(new RemoteHostIpcEvent
                {
                    Event = "state_changed",
                    HostId = _identity.HostId,
                    HostName = _identity.HostName,
                    CertFingerprintSha256 = _identity.CertFingerprintSha256,
                    LanIps = LanDiscoveryResponder.GetLanIpv4Addresses(),
                    TrustedDevices = _identity.GetTrustedDevices().ToList(),
                    PairedHosts = _identity.GetPairedHosts().ToList(),
                    Targets = GetAvailableTargets().Select(t => t.Info).ToList(),
                    Status = CloneStatus()
                });
                break;

            case "shutdown":
                ShutdownNow();
                break;
        }
    }

    public void ShutdownNow()
    {
        DisconnectActiveSession("GlintBox 远程宿主正在退出");
        _curtain.SetEnabled(false);
        _keepAwake.SetEnabled(false);
        _dispatcher.BeginInvoke(() => Application.Current?.Shutdown(0));
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        if (_listener is null) return;
        while (!ct.IsCancellationRequested)
        {
            TcpClient? tcp = null;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                tcp.NoDelay = true;
                tcp.SendBufferSize = 256 * 1024;
                tcp.ReceiveBufferSize = 256 * 1024;
                _ = Task.Run(() => HandleIncomingClientAsync(tcp, preboundStream: null, transportPathOverride: null, peerEndPointOverride: null, isRelayed: false, isWanP2p: false, ct), ct);
            }
            catch (OperationCanceledException)
            {
                tcp?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                tcp?.Dispose();
                EmitError($"Accept loop error: {ex.Message}");
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
    }

    private void OnIncomingRelayTunnelBound(RelayBoundTunnel tunnel, string clientDeviceId, string clientDeviceName, string clientObservedIp)
    {
        var serverCt = _serverCts?.Token ?? CancellationToken.None;
        if (_disposed || serverCt.IsCancellationRequested)
        {
            tunnel.Dispose();
            return;
        }

        tunnel.Tcp.NoDelay = true;
        tunnel.Tcp.SendBufferSize = 256 * 1024;
        tunnel.Tcp.ReceiveBufferSize = 256 * 1024;
        _ = Task.Run(() => HandleIncomingClientAsync(
            tunnel.Tcp,
            tunnel.Stream,
            $"VPS 加密中继 ({clientObservedIp})",
            peerEndPointOverride: null,
            isRelayed: true,
            isWanP2p: false,
            serverCt), serverCt);
    }

    private void OnIncomingP2pTunnelReady(
        GlintUdpStream stream,
        IPEndPoint remoteEp,
        string clientDeviceId,
        string clientDeviceName,
        string clientObservedIp)
    {
        var serverCt = _serverCts?.Token ?? CancellationToken.None;
        if (_disposed || serverCt.IsCancellationRequested)
        {
            stream.Dispose();
            return;
        }

        _ = Task.Run(() => HandleIncomingClientAsync(
            tcp: null,
            preboundStream: stream,
            transportPathOverride: $"公网 P2P 直连 ({remoteEp})",
            peerEndPointOverride: remoteEp,
            isRelayed: false,
            isWanP2p: true,
            serverCt), serverCt);
    }

    private async Task HandleIncomingClientAsync(
        TcpClient? tcp,
        Stream? preboundStream,
        string? transportPathOverride,
        IPEndPoint? peerEndPointOverride,
        bool isRelayed,
        bool isWanP2p,
        CancellationToken serverCt)
    {
        SslStream? ssl = null;
        try
        {
            var innerStream = preboundStream ?? tcp!.GetStream();
            ssl = new SslStream(innerStream, leaveInnerStreamOpen: false);
            var authOpts = new SslServerAuthenticationOptions
            {
                ServerCertificate = _identity.HostCertificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            };
            using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            hsCts.CancelAfter(TimeSpan.FromSeconds(10));
            await ssl.AuthenticateAsServerAsync(authOpts, hsCts.Token).ConfigureAwait(false);

            var nonce = RandomNumberGenerator.GetBytes(32);
            var hostSig = _identity.SignWithHostKeyDer(nonce);
            var challenge = new AuthChallengeMessage
            {
                ProtocolVersion = 1,
                HostId = _identity.HostId,
                HostName = _identity.HostName,
                NonceBase64 = Convert.ToBase64String(nonce),
                HostSignatureBase64 = Convert.ToBase64String(hostSig)
            };
            await RemoteFrameProtocol.WriteFrameAsync(
                ssl,
                RemoteFrameType.AuthChallenge,
                0,
                RemoteFrameProtocol.EncodeJson(RemoteFrameType.AuthChallenge, challenge),
                hsCts.Token).ConfigureAwait(false);

            var respFrame = await RemoteFrameProtocol.ReadFrameAsync(ssl, hsCts.Token).ConfigureAwait(false);
            if (respFrame is null || respFrame.Value.Type != RemoteFrameType.AuthResponse)
            {
                await SendAuthFailureAndCloseAsync(ssl, "无效的认证请求帧");
                return;
            }

            var resp = RemoteFrameProtocol.DecodeJson<AuthResponseMessage>(respFrame.Value.Payload);
            if (resp is null || string.IsNullOrWhiteSpace(resp.DeviceId) || string.IsNullOrWhiteSpace(resp.ClientSignatureBase64))
            {
                await SendAuthFailureAndCloseAsync(ssl, "认证参数不完整");
                return;
            }

            byte[] clientSig;
            try { clientSig = Convert.FromBase64String(resp.ClientSignatureBase64); }
            catch
            {
                await SendAuthFailureAndCloseAsync(ssl, "客户端签名格式无效");
                return;
            }

            PairedRemoteDevice? pairedDevice = null;
            var isNewPairing = false;
            if (!string.IsNullOrWhiteSpace(resp.PairingToken))
            {
                if (!_identity.TryConsumePairingToken(resp.PairingToken))
                {
                    await SendAuthFailureAndCloseAsync(ssl, "配对码已过期或已被使用，请在电脑端重新生成二维码");
                    return;
                }

                if (string.IsNullOrWhiteSpace(resp.PublicKeySpkiBase64) ||
                    !RemoteIdentityStore.VerifyDer(resp.PublicKeySpkiBase64, nonce, clientSig))
                {
                    await SendAuthFailureAndCloseAsync(ssl, "设备公钥验签失败");
                    return;
                }

                pairedDevice = _identity.AddOrUpdateTrustedDevice(
                    resp.DeviceId,
                    resp.DeviceName,
                    resp.PublicKeySpkiBase64,
                    allowControl: true);
                isNewPairing = true;
                EmitTrustedDevices();
                EmitLog($"新设备配对成功：{pairedDevice.DeviceName} ({pairedDevice.DeviceId})");

                if (!string.IsNullOrWhiteSpace(resp.PeerCertificateDerBase64) &&
                    !string.IsNullOrWhiteSpace(resp.PeerHostId) &&
                    !string.Equals(resp.PeerHostId, _identity.HostId, StringComparison.OrdinalIgnoreCase) &&
                    RemoteIdentityStore.TryParseAndVerifyPeerCertificate(
                        resp.PeerCertificateDerBase64,
                        resp.PublicKeySpkiBase64,
                        out var peerFp))
                {
                    var remoteIp = isRelayed
                        ? null
                        : (peerEndPointOverride ?? (tcp?.Client.RemoteEndPoint as IPEndPoint))?.Address;
                    if (remoteIp is not null && remoteIp.IsIPv4MappedToIPv6) remoteIp = remoteIp.MapToIPv4();
                    var peerIps = new List<string>();
                    var peerIpv6s = new List<string>();
                    if (remoteIp is not null && remoteIp.AddressFamily == AddressFamily.InterNetwork)
                    {
                        peerIps.Add(remoteIp.ToString());
                    }
                    else if (remoteIp is not null && remoteIp.AddressFamily == AddressFamily.InterNetworkV6 && !remoteIp.IsIPv6LinkLocal)
                    {
                        peerIpv6s.Add(new IPAddress(remoteIp.GetAddressBytes()).ToString());
                    }
                    if (resp.PeerLanIps is not null)
                    {
                        peerIps.AddRange(resp.PeerLanIps);
                    }

                    var effectiveRelayServer = !string.IsNullOrWhiteSpace(resp.PeerRelayServer)
                        ? resp.PeerRelayServer.Trim()
                        : (_settings.RelayEnabled && !string.IsNullOrWhiteSpace(_settings.RelayServerAddress) ? _settings.RelayServerAddress.Trim() : null);
                    var effectiveRelayToken = !string.IsNullOrWhiteSpace(resp.PeerRelayToken)
                        ? resp.PeerRelayToken.Trim()
                        : (_settings.RelayEnabled && !string.IsNullOrWhiteSpace(_settings.RelayAccessToken) ? _settings.RelayAccessToken.Trim() : null);

                    _identity.UpsertPairedHost(new PairedRemoteHost
                    {
                        HostId = resp.PeerHostId.Trim(),
                        HostName = string.IsNullOrWhiteSpace(resp.PeerHostName) ? pairedDevice.DeviceName : resp.PeerHostName.Trim(),
                        CertFingerprintSha256 = peerFp,
                        Port = resp.PeerListenPort is >= 1 and <= 65535 ? resp.PeerListenPort.Value : 19789,
                        LanIps = peerIps.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList(),
                        PublicIpv6s = peerIpv6s,
                        RelayServer = effectiveRelayServer,
                        RelayToken = effectiveRelayToken,
                        PairedAtUtc = DateTimeOffset.UtcNow,
                        LastConnectedUtc = DateTimeOffset.UtcNow
                    });
                    EmitPairedHosts();
                    EmitLog($"已自动双向互信对方电脑：{resp.PeerHostName} ({resp.PeerHostId})");
                }
            }
            else
            {
                pairedDevice = _identity.FindTrustedDevice(resp.DeviceId);
                if (pairedDevice is null)
                {
                    await SendAuthFailureAndCloseAsync(ssl, "该手机尚未与当前电脑配对，请重新扫码配对");
                    return;
                }
                if (!RemoteIdentityStore.VerifyDer(pairedDevice.PublicKeySpkiBase64, nonce, clientSig))
                {
                    await SendAuthFailureAndCloseAsync(ssl, "已配对设备身份签名验证失败，可能已更换密钥，请重新配对");
                    return;
                }
                _identity.TouchDeviceLastSeen(pairedDevice.DeviceId);
                EmitTrustedDevices();
            }

            // Replace any prior active session cleanly
            DisconnectActiveSession("已有新设备接管远程连接");

            var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
            var targets = GetAvailableTargets();
            var p2pTunnel = (preboundStream as GlintUdpStream)?.Tunnel;
            var session = new ActiveClientSession(
                this,
                tcp,
                ssl,
                pairedDevice,
                isNewPairing,
                transportPathOverride,
                peerEndPointOverride,
                isRelayed,
                isWanP2p,
                p2pTunnel,
                targets,
                sessionCts);

            lock (_sessionLock)
            {
                _activeSession = session;
                _activeSessionCts = sessionCts;
            }

            await session.RunAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            EmitLog($"客户端会话异常结束: {ex.Message}");
            if (ssl is null)
            {
                try { preboundStream?.Dispose(); } catch { }
            }
            try { ssl?.Dispose(); } catch { }
            try { tcp?.Dispose(); } catch { }
        }
    }

    private static async Task SendAuthFailureAndCloseAsync(Stream ssl, string reason)
    {
        try
        {
            var res = new AuthResultMessage { Success = false, Message = reason };
            await RemoteFrameProtocol.WriteFrameAsync(
                ssl,
                RemoteFrameType.AuthResult,
                0,
                RemoteFrameProtocol.EncodeJson(RemoteFrameType.AuthResult, res),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            try { ssl.Dispose(); } catch { }
        }
    }

    private void DisconnectActiveSession(string reason, ActiveClientSession? onlyIfCurrent = null)
    {
        ActiveClientSession? existing;
        CancellationTokenSource? cts;
        lock (_sessionLock)
        {
            if (onlyIfCurrent is not null && !ReferenceEquals(_activeSession, onlyIfCurrent))
            {
                return;
            }
            existing = _activeSession;
            cts = _activeSessionCts;
            _activeSession = null;
            _activeSessionCts = null;
        }

        _input.ReleaseAllInputs();
        try { cts?.Cancel(); } catch { }
        try { existing?.Dispose(); } catch { }

        HideSessionBarUi();
        _curtain.SetEnabled(false);

        if (existing is not null)
        {
            EmitLog(reason);
        }
        UpdateDisconnectedStatus();
    }

    private List<DisplayTargetEnumerator.ResolvedTarget> GetAvailableTargets()
    {
        var excluded = new List<IntPtr>();
        var barHwnd = Volatile.Read(ref _sessionBarHwnd);
        if (barHwnd != IntPtr.Zero) excluded.Add(barHwnd);
        return DisplayTargetEnumerator.EnumerateAll(excluded);
    }

    private void ShowSessionBarUi(string deviceName, bool privacyActive)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            if (_sessionBar is null)
            {
                _sessionBar = new RemoteSessionBarWindow();
                _sessionBar.DisconnectRequested += () => DisconnectActiveSession("已在电脑悬浮条点击断开");
                _sessionBar.TogglePrivacyRequested += () => _curtain.SetEnabled(!_curtain.IsActive);
            }
            _sessionBar.UpdateInfo(deviceName, privacyActive);
            if (!_sessionBar.IsVisible) _sessionBar.Show();
            Volatile.Write(ref _sessionBarHwnd, new System.Windows.Interop.WindowInteropHelper(_sessionBar).Handle);
        });
    }

    private void UpdateSessionBarUi()
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (_sessionBar is not null && _sessionBar.IsVisible)
            {
                _sessionBar.UpdateInfo(_status.ClientDeviceName ?? "已连接设备", _curtain.IsActive);
            }
        });
    }

    private void HideSessionBarUi()
    {
        _dispatcher.BeginInvoke(() =>
        {
            Volatile.Write(ref _sessionBarHwnd, IntPtr.Zero);
            if (_sessionBar is not null)
            {
                try { _sessionBar.Close(); } catch { }
                _sessionBar = null;
            }
        });
    }

    private void EnsureWindowsFirewallRules(int tcpPort, int udpPort, bool allowPublicTcp)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;

            var tcpProfiles = allowPublicTcp ? "private,domain,public" : "private,domain";
            RunNetsh($@"advfirewall firewall delete rule name=""GlintBox Remote Desktop TCP""");
            RunNetsh($@"advfirewall firewall add rule name=""GlintBox Remote Desktop TCP"" dir=in action=allow enable=yes profile={tcpProfiles} protocol=TCP localport={tcpPort} program=""{exePath}""");

            RunNetsh($@"advfirewall firewall delete rule name=""GlintBox Remote Desktop Discovery UDP""");
            RunNetsh($@"advfirewall firewall add rule name=""GlintBox Remote Desktop Discovery UDP"" dir=in action=allow enable=yes profile=private,domain,public protocol=UDP localport={udpPort} program=""{exePath}""");

            RunNetsh($@"advfirewall firewall delete rule name=""GlintBox Remote Desktop P2P UDP""");
            RunNetsh($@"advfirewall firewall add rule name=""GlintBox Remote Desktop P2P UDP"" dir=in action=allow enable=yes profile=private,domain,public protocol=UDP program=""{exePath}""");
        }
        catch (Exception ex)
        {
            EmitLog($"防火墙规则自动配置跳过: {ex.Message}");
        }
    }

    private static void RunNetsh(string arguments)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "netsh.exe",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
        proc?.WaitForExit(3000);
    }

    private void BroadcastStateToClientAndParent()
    {
        ActiveClientSession? sess;
        lock (_sessionLock) sess = _activeSession;
        sess?.SendHostState();

        EmitEvent(new RemoteHostIpcEvent
        {
            Event = "state_changed",
            Status = CloneStatus(),
            LanIps = LanDiscoveryResponder.GetLanIpv4Addresses()
        });
    }

    private void UpdateDisconnectedStatus()
    {
        _status.HasActiveClient = false;
        _status.ClientDeviceId = null;
        _status.ClientDeviceName = null;
        _status.TransportPath = "未连接";
        _status.IsRelayed = false;
        _status.CurrentFps = 0;
        _status.CurrentBitrateKbps = 0;
        _status.RttMs = 0;
        _status.PrivacyCurtainActive = false;
        BroadcastStateToClientAndParent();
    }

    private void EmitTrustedDevices()
    {
        EmitEvent(new RemoteHostIpcEvent
        {
            Event = "trusted_devices_changed",
            TrustedDevices = _identity.GetTrustedDevices().ToList()
        });
    }

    private void EmitPairedHosts()
    {
        EmitEvent(new RemoteHostIpcEvent
        {
            Event = "paired_hosts_changed",
            PairedHosts = _identity.GetPairedHosts().ToList()
        });
    }

    private void EmitLog(string msg) => EmitEvent(new RemoteHostIpcEvent { Event = "log", Message = msg });
    private void EmitError(string msg) => EmitEvent(new RemoteHostIpcEvent { Event = "error", Message = msg });

    private void EmitEvent(RemoteHostIpcEvent ev)
    {
        try
        {
            var line = RemoteHostIpcEvent.SerializeEvent(ev);
            lock (_ipcWriteLock)
            {
                Console.Out.WriteLine(line);
                Console.Out.Flush();
            }
        }
        catch
        {
        }
    }

    private ActiveSessionStatus CloneStatus() => new()
    {
        IsHostRunning = _status.IsHostRunning,
        HasActiveClient = _status.HasActiveClient,
        ClientDeviceId = _status.ClientDeviceId,
        ClientDeviceName = _status.ClientDeviceName,
        TransportPath = _status.TransportPath,
        PrivacyCurtainActive = _status.PrivacyCurtainActive,
        AudioMuted = _status.AudioMuted,
        KeepAwakeActive = _status.KeepAwakeActive,
        CurrentTargetId = _status.CurrentTargetId,
        CurrentTargetTitle = _status.CurrentTargetTitle,
        FrameWidth = _status.FrameWidth,
        FrameHeight = _status.FrameHeight,
        CurrentFps = _status.CurrentFps,
        CurrentBitrateKbps = _status.CurrentBitrateKbps,
        RttMs = _status.RttMs,
        DesktopLockedOrSecure = _status.DesktopLockedOrSecure,
        CodecName = _status.CodecName,
        IsRelayed = _status.IsRelayed,
        RelayConnected = _status.RelayConnected,
        RelayStatusText = _status.RelayStatusText,
        ObservedPublicIp = _status.ObservedPublicIp
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DisconnectActiveSession("RemoteHost 退出清理");
        try { _serverCts?.Cancel(); } catch { }
        try { _relayAgent.Dispose(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _discovery?.Dispose(); } catch { }
        try { _clipboard.Dispose(); } catch { }
        try { _curtain.Dispose(); } catch { }
        try { _keepAwake.Dispose(); } catch { }
        try { _identity.Dispose(); } catch { }
    }

    private sealed class ActiveClientSession : IDisposable
    {
        private readonly RemoteHostServer _owner;
        private readonly TcpClient? _tcp;
        private readonly SslStream _ssl;
        private readonly PairedRemoteDevice _device;
        private readonly bool _isNewPairing;
        private readonly string? _transportPathOverride;
        private readonly IPEndPoint? _peerEndPointOverride;
        private readonly bool _isRelayed;
        private readonly bool _isWanP2p;
        private readonly GlintUdpTunnel? _p2pTunnel;
        private readonly CancellationTokenSource _cts;
        private readonly PrioritizedFrameWriter _writer = new();
        private readonly WgcCaptureSource _capture = new();
        private readonly MfH264Encoder _videoEncoder = new();
        private readonly WasapiAacAudioSource _audio = new();
        private readonly object _encodeLock = new();

        private List<DisplayTargetEnumerator.ResolvedTarget> _targets;
        private DisplayTargetEnumerator.ResolvedTarget? _currentTarget;
        private int _sessionMaxWidth;
        private int _sessionMaxFps;
        private int _sessionBitrateKbps;
        private int _sessionMaxRelayBitrateKbps = 3000;
        private bool _userOverrodeQuality;
        private int _congestedSeconds;
        private int _healthySeconds;
        private long _lastP2pRetransmits;
        private long _skippedFramesInWindow;
        private int _frameSkippedForBackpressure;
        private long _textInputFocusSeq;
        private bool _forceKeyframe;
        private long _framesSentInWindow;
        private long _bytesSentInWindow;
        private long _lastActivityTicks;
        private bool _disposed;

        public ActiveClientSession(
            RemoteHostServer owner,
            TcpClient? tcp,
            SslStream ssl,
            PairedRemoteDevice device,
            bool isNewPairing,
            string? transportPathOverride,
            IPEndPoint? peerEndPointOverride,
            bool isRelayed,
            bool isWanP2p,
            GlintUdpTunnel? p2pTunnel,
            List<DisplayTargetEnumerator.ResolvedTarget> initialTargets,
            CancellationTokenSource cts)
        {
            _owner = owner;
            _tcp = tcp;
            _ssl = ssl;
            _device = device;
            _isNewPairing = isNewPairing;
            _transportPathOverride = transportPathOverride;
            _peerEndPointOverride = peerEndPointOverride;
            _isRelayed = isRelayed;
            _isWanP2p = isWanP2p;
            _p2pTunnel = p2pTunnel;
            _lastP2pRetransmits = p2pTunnel?.Retransmits ?? 0;
            _targets = initialTargets;
            _cts = cts;
            _lastActivityTicks = Environment.TickCount64;
        }

        private (int MaxWidth, int MaxFps, int BitrateKbps) ComputeInitialSessionEncodeParams(RemoteDesktopSettings s)
        {
            if (!_isRelayed)
            {
                if (_isWanP2p)
                {
                    var p2pBitrate = Math.Clamp(Math.Min(s.TargetBitrateKbps, 3500), 1200, 3500);
                    return (s.PreferredMaxWidth, s.PreferredMaxFps, p2pBitrate);
                }
                return (s.PreferredMaxWidth, s.PreferredMaxFps, s.TargetBitrateKbps);
            }

            if (!s.RelayAutoCapBitrate)
            {
                return (s.PreferredMaxWidth, s.PreferredMaxFps, s.TargetBitrateKbps);
            }

            var cappedWidth = s.PreferredMaxWidth == 0 ? 1280 : Math.Min(s.PreferredMaxWidth, 1280);
            var cappedFps = Math.Min(s.PreferredMaxFps, 30);
            var cappedBitrate = Math.Clamp(Math.Min(s.TargetBitrateKbps, s.RelayMaxBitrateKbps), 1000, 20000);
            return (cappedWidth, cappedFps, cappedBitrate);
        }

        public async Task RunAsync()
        {
            try
            {
                _currentTarget = _targets.FirstOrDefault(t => t.Info.IsPrimary) ?? _targets.FirstOrDefault();
                if (_currentTarget is null)
                {
                    await SendAuthFailureAndCloseAsync(_ssl, "未检测到可采集的显示器或窗口").ConfigureAwait(false);
                    return;
                }

                var settings = _owner._settings;
                (_sessionMaxWidth, _sessionMaxFps, _sessionBitrateKbps) = ComputeInitialSessionEncodeParams(settings);
                _sessionMaxRelayBitrateKbps = _sessionBitrateKbps;
                _capture.MaxFps = _sessionMaxFps;
                var (outW, outH) = _videoEncoder.Configure(
                    _currentTarget.Info.Width,
                    _currentTarget.Info.Height,
                    _sessionMaxWidth,
                    _sessionMaxFps,
                    _sessionBitrateKbps);

                var audioReady = false;
                if (settings.AudioEnabled)
                {
                    audioReady = _audio.TryStart(out var audioErr);
                    if (!audioReady && !string.IsNullOrWhiteSpace(audioErr))
                    {
                        _owner.EmitLog($"音频采集初始化跳过（回落静音）: {audioErr}");
                    }
                }

                var resolvedTransportPath = ResolveTransportPath(
                    _transportPathOverride,
                    _peerEndPointOverride ?? (_tcp?.Client.RemoteEndPoint as IPEndPoint));
                var authOk = new AuthResultMessage
                {
                    Success = true,
                    Message = "已安全连接",
                    Paired = _isNewPairing,
                    ControlGranted = _device.AllowControl,
                    AudioEnabled = audioReady,
                    ClipboardEnabled = settings.ClipboardSyncEnabled,
                    PrivacyCurtainActive = settings.DefaultPrivacyCurtain,
                    TransportPath = _isRelayed ? "VPS 加密中继" : resolvedTransportPath,
                    IsRelayed = _isRelayed,
                    Targets = _targets.Select(t => t.Info).ToList(),
                    ActiveTargetId = _currentTarget.Info.Id
                };

                _writer.Enqueue(RemoteFrameType.AuthResult, 0, RemoteFrameProtocol.EncodeJson(RemoteFrameType.AuthResult, authOk));
                SendVideoConfig(outW, outH, _currentTarget.Info.Id, _sessionMaxFps);
                if (audioReady)
                {
                    SendAudioConfig();
                }

                _capture.FrameCaptured += OnFrameCaptured;
                _capture.TargetClosed += () => SwitchToPrimaryFallback();
                _audio.AacFrameReady += OnAacAudioReady;
                _writer.VideoQueueDrained += OnVideoQueueDrained;
                if (_p2pTunnel is not null)
                {
                    _p2pTunnel.InFlightDrained += OnVideoQueueDrained;
                }

                _owner._status.HasActiveClient = true;
                _owner._status.ClientDeviceId = _device.DeviceId;
                _owner._status.ClientDeviceName = _device.DeviceName;
                _owner._status.TransportPath = resolvedTransportPath;
                _owner._status.IsRelayed = _isRelayed;
                _owner._status.CurrentTargetId = _currentTarget.Info.Id;
                _owner._status.CurrentTargetTitle = _currentTarget.Info.Title;
                _owner._status.FrameWidth = outW;
                _owner._status.FrameHeight = outH;
                _owner._status.AudioMuted = !audioReady;
                _owner._status.PrivacyCurtainActive = settings.DefaultPrivacyCurtain;

                if (_isRelayed && settings.RelayAutoCapBitrate)
                {
                    _owner.EmitLog($"已通过 VPS 加密中继建立会话，自动启用省流量画质上限 ({_sessionBitrateKbps} kbps / {_sessionMaxFps} FPS)");
                }
                else if (_isWanP2p)
                {
                    _owner.EmitLog($"已通过 UDP P2P 建立直连会话，启用低延迟自适应码率 ({_sessionBitrateKbps} kbps / {_sessionMaxFps} FPS)");
                }

                if (settings.DefaultPrivacyCurtain)
                {
                    _owner._curtain.SetEnabled(true);
                }

                _owner.ShowSessionBarUi(_device.DeviceName, _owner._curtain.IsActive);
                _owner.BroadcastStateToClientAndParent();

                _forceKeyframe = true;
                _capture.Start(_currentTarget);

                var writeTask = Task.Run(() => _writer.WriteLoopAsync(_ssl, _cts.Token), _cts.Token);
                var readTask = Task.Run(() => ReadLoopAsync(_cts.Token), _cts.Token);
                var statsTask = Task.Run(() => StatsAndSafetyLoopAsync(_cts.Token), _cts.Token);

                await Task.WhenAny(writeTask, readTask, statsTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _owner.EmitLog($"远程桌面会话结束: {ex.Message}");
            }
            finally
            {
                _owner.DisconnectActiveSession("远程桌面连接已关闭", onlyIfCurrent: this);
            }
        }

        private static string ResolveTransportPath(string? overridePath, IPEndPoint? ep)
        {
            if (!string.IsNullOrWhiteSpace(overridePath)) return overridePath;
            if (ep is null) return "局域网直连";
            var ip = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
            if (ip.AddressFamily == AddressFamily.InterNetworkV6 && !ip.IsIPv6LinkLocal)
            {
                var bytes = ip.GetAddressBytes();
                if ((bytes[0] & 0xE0) == 0x20 && (bytes[0] & 0xFE) != 0xFC)
                {
                    return $"公网 IPv6 直连 ({new IPAddress(bytes)})";
                }
            }
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                if (b[0] == 100 && b[1] is >= 64 and <= 127)
                {
                    return $"虚拟组网 ({ip})";
                }
            }
            return $"局域网直连 ({ip})";
        }

        private void OnVideoQueueDrained()
        {
            if (Interlocked.Exchange(ref _frameSkippedForBackpressure, 0) == 1)
            {
                _capture.RequestImmediateFrame();
            }
        }

        private void OnFrameCaptured(byte[] bgra, int w, int h, long tsMs)
        {
            if (_disposed || _cts.IsCancellationRequested) return;
            lock (_encodeLock)
            {
                try
                {
                    var maxQueuedFrames = (_isRelayed || _isWanP2p) ? 1 : 2;
                    var maxQueuedBytes = _isRelayed ? 96L * 1024 : (_isWanP2p ? 128L * 1024 : 512L * 1024);
                    var p2pCongested = _isWanP2p && _p2pTunnel is not null && _p2pTunnel.InFlightPackets >= 48;
                    if (!_forceKeyframe &&
                        (_writer.QueuedVideoCount >= maxQueuedFrames || _writer.QueuedVideoBytes > maxQueuedBytes || p2pCongested))
                    {
                        Volatile.Write(ref _frameSkippedForBackpressure, 1);
                        Interlocked.Increment(ref _skippedFramesInWindow);
                        return;
                    }

                    var (targetW, targetH) = MfH264Encoder.ComputeTargetDimensions(w, h, _sessionMaxWidth);
                    if (targetW != _videoEncoder.OutputWidth || targetH != _videoEncoder.OutputHeight)
                    {
                        var (nw, nh) = _videoEncoder.Configure(w, h, _sessionMaxWidth, _sessionMaxFps, _sessionBitrateKbps);
                        _owner._status.FrameWidth = nw;
                        _owner._status.FrameHeight = nh;
                        SendVideoConfig(nw, nh, _currentTarget?.Info.Id ?? "display:0", _sessionMaxFps);
                        _forceKeyframe = true;
                    }

                    var encoded = _videoEncoder.EncodeBgraFrame(bgra, w, h, tsMs * 1000L, _forceKeyframe);
                    _forceKeyframe = false;

                    foreach (var frame in encoded)
                    {
                        var payload = RemoteFrameProtocol.EncodeVideoPayload(frame.PtsUs, frame.IsKeyframe, frame.AnnexBData);
                        byte flags = frame.IsKeyframe ? RemoteFrameProtocol.VideoFlagKeyframe : (byte)0;
                        _writer.Enqueue(RemoteFrameType.VideoFrame, flags, payload);
                        Interlocked.Increment(ref _framesSentInWindow);
                        Interlocked.Add(ref _bytesSentInWindow, payload.Length);
                    }
                }
                catch (Exception ex)
                {
                    _owner.EmitError($"视频编码错误: {ex.Message}");
                }
            }
        }

        private void OnAacAudioReady(byte[] aacAu, long ptsUs)
        {
            if (_disposed || _cts.IsCancellationRequested) return;
            var payload = RemoteFrameProtocol.EncodeAudioPayload(ptsUs, aacAu);
            _writer.Enqueue(RemoteFrameType.AudioFrame, 0, payload);
            Interlocked.Add(ref _bytesSentInWindow, payload.Length);
        }

        public void SendClipboard(string text, string sha256)
        {
            if (_disposed) return;
            var msg = new ClipboardMessage { Text = text, Sha256 = sha256 };
            _writer.Enqueue(RemoteFrameType.ClipboardText, 0, RemoteFrameProtocol.EncodeJson(RemoteFrameType.ClipboardText, msg));
        }

        public void SendHostState(bool textInputFocused = false, long? overrideTextInputFocusSeq = null)
        {
            if (_disposed) return;
            var st = new HostStateMessage
            {
                PrivacyCurtainActive = _owner._curtain.IsActive,
                DesktopLockedOrSecure = _owner._status.DesktopLockedOrSecure,
                AudioEnabled = !_audio.Muted && _owner._settings.AudioEnabled,
                ActiveTargetId = _currentTarget?.Info.Id,
                ActiveTargetTitle = _currentTarget?.Info.Title,
                Targets = _targets.Select(t => t.Info).ToList(),
                Notice = _owner._status.DesktopLockedOrSecure ? "电脑当前处于锁屏或系统安全桌面，请先在电脑解锁" : null,
                TextInputFocused = textInputFocused,
                TextInputFocusSeq = overrideTextInputFocusSeq ?? Volatile.Read(ref _textInputFocusSeq)
            };
            _writer.Enqueue(RemoteFrameType.HostStateUpdate, 0, RemoteFrameProtocol.EncodeJson(RemoteFrameType.HostStateUpdate, st));
        }

        public void UpdateSettings(RemoteDesktopSettings s)
        {
            (_sessionMaxWidth, _sessionMaxFps, _sessionBitrateKbps) = ComputeInitialSessionEncodeParams(s);
            _sessionMaxRelayBitrateKbps = _sessionBitrateKbps;
            ApplyEncoderProfile(s.AudioEnabled);
        }

        public void ApplyExplicitQuality(int maxWidth, int fps, int bitrateKbps)
        {
            _userOverrodeQuality = true;
            _sessionMaxWidth = maxWidth;
            _sessionMaxFps = fps;
            _sessionBitrateKbps = bitrateKbps;
            if (!_isRelayed)
            {
                _owner._settings.PreferredMaxWidth = maxWidth;
                _owner._settings.PreferredMaxFps = fps;
                _owner._settings.TargetBitrateKbps = bitrateKbps;
            }
            ApplyEncoderProfile(_owner._settings.AudioEnabled);
        }

        private void ApplyEncoderProfile(bool audioEnabled, bool requestKeyframe = true)
        {
            _capture.MaxFps = _sessionMaxFps;
            _audio.Muted = !audioEnabled;
            _owner._status.AudioMuted = _audio.Muted;
            lock (_encodeLock)
            {
                if (_currentTarget is not null)
                {
                    var (targetW, targetH) = MfH264Encoder.ComputeTargetDimensions(
                        _currentTarget.Info.Width,
                        _currentTarget.Info.Height,
                        _sessionMaxWidth);
                    if (!requestKeyframe &&
                        targetW == _videoEncoder.OutputWidth &&
                        targetH == _videoEncoder.OutputHeight &&
                        _sessionMaxFps == _videoEncoder.TargetFps &&
                        _videoEncoder.TrySetBitrateDynamic(_sessionBitrateKbps))
                    {
                        // Avoid destroying MFT encoder and triggering a large IDR burst during adaptive bitrate steps
                    }
                    else
                    {
                        var (nw, nh) = _videoEncoder.Configure(
                            _currentTarget.Info.Width,
                            _currentTarget.Info.Height,
                            _sessionMaxWidth,
                            _sessionMaxFps,
                            _sessionBitrateKbps);
                        _owner._status.FrameWidth = nw;
                        _owner._status.FrameHeight = nh;
                        SendVideoConfig(nw, nh, _currentTarget.Info.Id, _sessionMaxFps);
                        if (requestKeyframe)
                        {
                            _forceKeyframe = true;
                        }
                    }
                }
            }
            if (requestKeyframe)
            {
                _capture.RequestImmediateFrame();
            }
        }

        public void SwitchTarget(string targetId)
        {
            _targets = _owner.GetAvailableTargets();
            var match = _targets.FirstOrDefault(t => string.Equals(t.Info.Id, targetId, StringComparison.OrdinalIgnoreCase));
            if (match is null) return;

            _currentTarget = match;
            _owner._status.CurrentTargetId = match.Info.Id;
            _owner._status.CurrentTargetTitle = match.Info.Title;
            _forceKeyframe = true;
            _capture.Start(match);
            SendHostState();
            _owner.BroadcastStateToClientAndParent();
        }

        private void SwitchToPrimaryFallback()
        {
            _targets = _owner.GetAvailableTargets();
            var primary = _targets.FirstOrDefault(t => t.Info.IsPrimary) ?? _targets.FirstOrDefault();
            if (primary is not null)
            {
                _currentTarget = primary;
                _owner._status.CurrentTargetId = primary.Info.Id;
                _owner._status.CurrentTargetTitle = primary.Info.Title;
                _forceKeyframe = true;
                _capture.Start(primary);
                SendHostState();
            }
        }

        private async Task ReadLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await RemoteFrameProtocol.ReadFrameAsync(_ssl, ct).ConfigureAwait(false);
                if (frame is null) break;

                Interlocked.Exchange(ref _lastActivityTicks, Environment.TickCount64);
                var f = frame.Value;

                switch (f.Type)
                {
                    case RemoteFrameType.VideoRequestKeyframe:
                        _forceKeyframe = true;
                        _capture.RequestImmediateFrame();
                        break;

                    case RemoteFrameType.InputMouse:
                        if (_device.AllowControl)
                        {
                            var mouse = RemoteFrameProtocol.DecodeJson<InputMouseMessage>(f.Payload);
                            if (mouse is not null)
                            {
                                _owner._input.HandleMouse(mouse, _currentTarget?.Info);
                                _capture.NotifyUserInput();
                                if (string.Equals(mouse.Action, "click_abs", StringComparison.Ordinal) ||
                                    (string.Equals(mouse.Action, "up", StringComparison.Ordinal) && mouse.Button == 0))
                                {
                                    _ = Task.Run(() => DetectTextInputFocusAfterClickAsync(_cts.Token), _cts.Token);
                                }
                            }
                        }
                        break;

                    case RemoteFrameType.InputKey:
                        if (_device.AllowControl)
                        {
                            var key = RemoteFrameProtocol.DecodeJson<InputKeyMessage>(f.Payload);
                            if (key is not null)
                            {
                                _owner._input.HandleKey(key, _currentTarget?.Info);
                                _capture.NotifyUserInput();
                            }
                        }
                        break;

                    case RemoteFrameType.InputText:
                        if (_device.AllowControl)
                        {
                            var txt = RemoteFrameProtocol.DecodeJson<InputTextMessage>(f.Payload);
                            if (txt is not null)
                            {
                                _owner._input.HandleText(txt, _currentTarget?.Info);
                                _capture.NotifyUserInput();
                            }
                        }
                        break;

                    case RemoteFrameType.InputReleaseAll:
                        _owner._input.ReleaseAllInputs();
                        break;

                    case RemoteFrameType.ClipboardText:
                        var clip = RemoteFrameProtocol.DecodeJson<ClipboardMessage>(f.Payload);
                        if (clip is not null) _owner._clipboard.ApplyRemoteClipboardText(clip.Text);
                        break;

                    case RemoteFrameType.ControlCommand:
                        var cmd = RemoteFrameProtocol.DecodeJson<ControlCommandMessage>(f.Payload);
                        if (cmd is not null) HandleRemoteControlCommand(cmd);
                        break;

                    case RemoteFrameType.Ping:
                        var ping = RemoteFrameProtocol.DecodeJson<PingPongMessage>(f.Payload) ?? new PingPongMessage();
                        ping.HostTimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        _writer.Enqueue(RemoteFrameType.Pong, 0, RemoteFrameProtocol.EncodeJson(RemoteFrameType.Pong, ping));
                        break;

                    case RemoteFrameType.Pong:
                        var pong = RemoteFrameProtocol.DecodeJson<PingPongMessage>(f.Payload);
                        if (pong is not null && pong.HostTimestampMs > 0)
                        {
                            var rtt = Math.Max(1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - pong.HostTimestampMs);
                            _owner._status.RttMs = rtt;
                        }
                        break;
                }
            }
        }

        private void HandleRemoteControlCommand(ControlCommandMessage cmd)
        {
            switch (cmd.Command)
            {
                case "set_privacy_curtain":
                    _owner._curtain.SetEnabled(cmd.Flag == true);
                    break;

                case "set_audio_muted":
                    _audio.Muted = cmd.Flag == true;
                    _owner._status.AudioMuted = _audio.Muted;
                    SendHostState();
                    _owner.BroadcastStateToClientAndParent();
                    break;

                case "select_target":
                    if (!string.IsNullOrWhiteSpace(cmd.TargetId)) SwitchTarget(cmd.TargetId);
                    break;

                case "request_keyframe":
                    _forceKeyframe = true;
                    _capture.RequestImmediateFrame();
                    break;

                case "set_quality":
                    var qChanged = false;
                    var nextW = _sessionMaxWidth;
                    var nextFps = _sessionMaxFps;
                    var nextKbps = _sessionBitrateKbps;
                    if (cmd.IntValue is 0 or 1280 or 1920)
                    {
                        nextW = cmd.IntValue.Value;
                        qChanged = true;
                    }
                    else if (cmd.IntValue is > 0)
                    {
                        nextW = cmd.IntValue.Value >= 1600 ? 1920 : 1280;
                        qChanged = true;
                    }
                    if (cmd.Fps is >= 15 and <= 60)
                    {
                        nextFps = cmd.Fps.Value;
                        qChanged = true;
                    }
                    if (cmd.BitrateKbps is >= 1000 and <= 20000)
                    {
                        nextKbps = cmd.BitrateKbps.Value;
                        qChanged = true;
                    }
                    if (qChanged)
                    {
                        ApplyExplicitQuality(nextW, nextFps, nextKbps);
                    }
                    break;

                case "disconnect":
                    _owner._input.ReleaseAllInputs();
                    _cts.Cancel();
                    break;
            }
        }

        private async Task DetectTextInputFocusAfterClickAsync(CancellationToken ct)
        {
            try
            {
                await Task.Delay(95, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || _disposed) return;
                if (WindowsInputInjector.IsTextInputFocused())
                {
                    var nextSeq = Interlocked.Increment(ref _textInputFocusSeq);
                    SendHostState(textInputFocused: true, overrideTextInputFocusSeq: nextSeq);
                }
            }
            catch
            {
            }
        }

        private async Task StatsAndSafetyLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct).ConfigureAwait(false);
                var frames = Interlocked.Exchange(ref _framesSentInWindow, 0);
                var bytes = Interlocked.Exchange(ref _bytesSentInWindow, 0);
                var skipped = Interlocked.Exchange(ref _skippedFramesInWindow, 0);
                _owner._status.CurrentFps = frames;
                _owner._status.CurrentBitrateKbps = (int)(bytes * 8 / 1000);

                long rtxDelta = 0;
                var p2pSrtt = 0;
                if (_p2pTunnel is not null)
                {
                    var curRtx = _p2pTunnel.Retransmits;
                    rtxDelta = Math.Max(0, curRtx - _lastP2pRetransmits);
                    _lastP2pRetransmits = curRtx;
                    p2pSrtt = _p2pTunnel.SmoothedRttMs;
                }

                if (_isWanP2p && !_userOverrodeQuality)
                {
                    var maxAutoBitrate = Math.Clamp(Math.Min(_owner._settings.TargetBitrateKbps, 10000), 1500, 10000);
                    var maxAutoFps = _owner._settings.PreferredMaxFps;
                    var effectiveRtt = p2pSrtt > 0 ? p2pSrtt : (int)_owner._status.RttMs;
                    var severe = rtxDelta >= 20 || skipped >= 6 || effectiveRtt > 180;
                    var moderate = rtxDelta >= 8 || skipped >= 3 || effectiveRtt > 125;

                    if (severe || moderate)
                    {
                        _congestedSeconds = severe ? Math.Max(_congestedSeconds + 1, 2) : (_congestedSeconds + 1);
                        _healthySeconds = 0;
                        if (_congestedSeconds >= 2)
                        {
                            _congestedSeconds = 0;
                            var factorNum = severe ? 75 : 80;
                            var nextBitrate = Math.Max(800, _sessionBitrateKbps * factorNum / 100);
                            var nextFps = nextBitrate <= 1200
                                ? Math.Min(_sessionMaxFps, 20)
                                : (nextBitrate <= 2000 ? Math.Min(_sessionMaxFps, 30) : _sessionMaxFps);
                            if (nextBitrate < _sessionBitrateKbps || nextFps < _sessionMaxFps)
                            {
                                _sessionBitrateKbps = nextBitrate;
                                _sessionMaxFps = nextFps;
                                ApplyEncoderProfile(_owner._settings.AudioEnabled, requestKeyframe: false);
                                _owner.EmitLog($"检测到 UDP P2P 链路拥堵 (RTT {effectiveRtt}ms / 重传 {rtxDelta} / 跳过 {skipped} 帧)，已自适应降至 {_sessionBitrateKbps} kbps / {_sessionMaxFps} FPS");
                            }
                        }
                    }
                    else if (rtxDelta <= 1 && skipped == 0 && effectiveRtt is > 0 and < 95 &&
                             (_sessionBitrateKbps < maxAutoBitrate || _sessionMaxFps < maxAutoFps))
                    {
                        _healthySeconds++;
                        _congestedSeconds = 0;
                        if (_healthySeconds >= 3)
                        {
                            _healthySeconds = 0;
                            var nextBitrate = Math.Min(maxAutoBitrate, _sessionBitrateKbps + 700);
                            var nextFps = nextBitrate >= 2400
                                ? maxAutoFps
                                : (nextBitrate >= 1500 ? Math.Min(maxAutoFps, 30) : _sessionMaxFps);
                            if (nextBitrate > _sessionBitrateKbps || nextFps > _sessionMaxFps)
                            {
                                _sessionBitrateKbps = nextBitrate;
                                _sessionMaxFps = nextFps;
                                ApplyEncoderProfile(_owner._settings.AudioEnabled, requestKeyframe: false);
                            }
                        }
                    }
                    else
                    {
                        _congestedSeconds = 0;
                        _healthySeconds = 0;
                    }
                }
                else if (_isRelayed && _owner._settings.RelayAutoCapBitrate && !_userOverrodeQuality)
                {
                    var maxAutoBitrate = _sessionMaxRelayBitrateKbps;
                    var maxAutoFps = Math.Min(30, _owner._settings.PreferredMaxFps);
                    var rtt = _owner._status.RttMs;
                    if (skipped >= 4 || rtt > 180)
                    {
                        _congestedSeconds++;
                        _healthySeconds = 0;
                        if (_congestedSeconds >= 2)
                        {
                            _congestedSeconds = 0;
                            var nextBitrate = Math.Max(900, _sessionBitrateKbps * 70 / 100);
                            var nextFps = nextBitrate <= 1400 ? Math.Min(_sessionMaxFps, 20) : _sessionMaxFps;
                            if (nextBitrate < _sessionBitrateKbps || nextFps < _sessionMaxFps)
                            {
                                _sessionBitrateKbps = nextBitrate;
                                _sessionMaxFps = nextFps;
                                ApplyEncoderProfile(_owner._settings.AudioEnabled, requestKeyframe: false);
                                _owner.EmitLog($"检测到中继链路拥堵 (RTT {rtt}ms / 跳过 {skipped} 帧)，已自适应降至 {_sessionBitrateKbps} kbps / {_sessionMaxFps} FPS");
                            }
                        }
                    }
                    else if (skipped == 0 && rtt is > 0 and < 120 && _sessionBitrateKbps < maxAutoBitrate)
                    {
                        _healthySeconds++;
                        _congestedSeconds = 0;
                        if (_healthySeconds >= 5)
                        {
                            _healthySeconds = 0;
                            var nextBitrate = Math.Min(maxAutoBitrate, _sessionBitrateKbps + 400);
                            var nextFps = nextBitrate >= 1800 ? maxAutoFps : _sessionMaxFps;
                            if (nextBitrate > _sessionBitrateKbps || nextFps > _sessionMaxFps)
                            {
                                _sessionBitrateKbps = nextBitrate;
                                _sessionMaxFps = nextFps;
                                ApplyEncoderProfile(_owner._settings.AudioEnabled, requestKeyframe: false);
                            }
                        }
                    }
                    else
                    {
                        _congestedSeconds = 0;
                        _healthySeconds = 0;
                    }
                }

                var locked = WindowsInputInjector.IsDesktopLockedOrSecure();
                if (locked != _owner._status.DesktopLockedOrSecure)
                {
                    _owner._status.DesktopLockedOrSecure = locked;
                    if (locked) _owner._input.ReleaseAllInputs();
                    SendHostState();
                }

                // Refresh active windows & send ping every loop
                _targets = _owner.GetAvailableTargets();
                var ping = new PingPongMessage { HostTimestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                _writer.Enqueue(RemoteFrameType.Ping, 0, RemoteFrameProtocol.EncodeJson(RemoteFrameType.Ping, ping));

                _owner.EmitEvent(new RemoteHostIpcEvent
                {
                    Event = "state_changed",
                    Status = _owner.CloneStatus(),
                    Targets = _targets.Select(t => t.Info).ToList()
                });

                if (Environment.TickCount64 - Interlocked.Read(ref _lastActivityTicks) > 35_000L)
                {
                    _owner.EmitLog("客户端心跳超时（35s 无响应），主动关闭会话");
                    _cts.Cancel();
                    break;
                }
            }
        }

        private void SendVideoConfig(int w, int h, string targetId, int maxFps)
        {
            var cfg = new VideoConfigMessage
            {
                Codec = "video/avc",
                Width = w,
                Height = h,
                MaxFps = maxFps,
                TargetId = targetId
            };
            _writer.Enqueue(RemoteFrameType.VideoConfig, 0, RemoteFrameProtocol.EncodeJson(RemoteFrameType.VideoConfig, cfg));
        }

        private void SendAudioConfig()
        {
            var cfg = new AudioConfigMessage
            {
                Codec = "audio/mp4a-latm",
                SampleRate = 48000,
                Channels = 2,
                AudioSpecificConfigBase64 = Convert.ToBase64String(_audio.AudioSpecificConfig)
            };
            _writer.Enqueue(RemoteFrameType.AudioConfig, 0, RemoteFrameProtocol.EncodeJson(RemoteFrameType.AudioConfig, cfg));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _owner._input.ReleaseAllInputs();
            if (_p2pTunnel is not null)
            {
                _p2pTunnel.InFlightDrained -= OnVideoQueueDrained;
            }
            _writer.VideoQueueDrained -= OnVideoQueueDrained;
            try { _capture.Dispose(); } catch { }
            try { _audio.Dispose(); } catch { }
            try { _videoEncoder.Dispose(); } catch { }
            try { _writer.Dispose(); } catch { }
            try { _ssl.Dispose(); } catch { }
            try { _tcp?.Dispose(); } catch { }
        }
    }
}
