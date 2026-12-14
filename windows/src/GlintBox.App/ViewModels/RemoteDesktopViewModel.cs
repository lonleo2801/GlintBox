using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GlintBox.App.Dialogs;
using GlintBox.App.Services;
using GlintBox.Remote.Client.Views;
using GlintBox.Remote.Core.Discovery;
using GlintBox.Remote.Core.Ipc;
using GlintBox.Remote.Core.Models;
using GlintBox.Remote.Core.Relay;
using GlintBox.Remote.Core.Security;
using QRCoder;

namespace GlintBox.App.ViewModels;

public sealed record RemoteChoiceItem<T>(T Value, string Label);

public sealed record PairedHostCardItem(
    PairedRemoteHost Host,
    bool IsLanOnline,
    bool IsWanOnline,
    bool HasPublicIpv6,
    IReadOnlyList<string> LiveLanIps,
    string OnlineBadgeText,
    string DetailText)
{
    public string HostId => Host.HostId;
    public string HostName => Host.HostName;
    public int Port => Host.Port;
    public string CertFingerprintSha256 => Host.CertFingerprintSha256;
    public bool IsAnyOnline => IsLanOnline || IsWanOnline;
}

public partial class RemoteDesktopViewModel : ObservableObject, IDisposable
{
    private readonly RemoteHostProcessManager _hostManager;
    private readonly string? _customRemoteDataDir;
    private readonly bool _isSmokeTest;
    private readonly DispatcherTimer _pairingTimer;

    private RemoteIdentityStore _identityStore;
    private RemotePairingOffer? _currentOffer;
    private bool _isLoadingState;
    private bool _isUpdatingTargets;
    private bool _disposed;

    public IReadOnlyList<RemoteChoiceItem<int>> ResolutionChoices { get; } =
    [
        new(0, "原画 (不缩放 · 最清晰)"),
        new(1920, "1080p 高清 (1920px)"),
        new(1280, "720p 流畅 (1280px)")
    ];

    public IReadOnlyList<RemoteChoiceItem<int>> FpsChoices { get; } =
    [
        new(20, "20 FPS (省流量)"),
        new(30, "30 FPS (流畅)"),
        new(60, "60 FPS (超丝滑)")
    ];

    public IReadOnlyList<RemoteChoiceItem<int>> BitrateChoices { get; } =
    [
        new(2500, "2.5 Mbps"),
        new(4000, "4.0 Mbps (推荐)"),
        new(8000, "8.0 Mbps"),
        new(12000, "12 Mbps"),
        new(20000, "20 Mbps (局域网原画)")
    ];

    public IReadOnlyList<RemoteChoiceItem<int>> RelayBitrateChoices { get; } =
    [
        new(2000, "2.0 Mbps (超省流量)"),
        new(3000, "3.0 Mbps (中继推荐)"),
        new(5000, "5.0 Mbps (高清)"),
        new(8000, "8.0 Mbps (高速)")
    ];

    [ObservableProperty] private bool _isHostEnabled;
    [ObservableProperty] private bool _isHostRunning;
    [ObservableProperty] private bool _hasActiveClient;
    [ObservableProperty] private string _statusHeadline = "远程桌面服务未开启";
    [ObservableProperty] private string _hostName = Environment.MachineName;
    [ObservableProperty] private string _hostId = string.Empty;
    [ObservableProperty] private string _certFingerprintShort = "--";
    [ObservableProperty] private string _lanAddressSummary = "正在检测局域网地址...";
    [ObservableProperty] private string _clientDeviceName = "暂无设备连接";
    [ObservableProperty] private string _transportPath = "未连接";
    [ObservableProperty] private string _metricsSummary = "等待连接";
    [ObservableProperty] private bool _privacyCurtainActive;
    [ObservableProperty] private string _desktopLockedNotice = string.Empty;

    [ObservableProperty] private string _pairingCode6 = "------";
    [ObservableProperty] private string _pairingUri = string.Empty;
    [ObservableProperty] private BitmapImage? _pairingQrImage;
    [ObservableProperty] private string _pairingExpiresText = "点击「生成/刷新配对二维码」创建 2 分钟一次性配对码";

    [ObservableProperty] private int _listenPort = 19789;
    [ObservableProperty] private int _discoveryPort = 19788;
    [ObservableProperty] private RemoteChoiceItem<int>? _selectedResolutionChoice;
    [ObservableProperty] private RemoteChoiceItem<int>? _selectedFpsChoice;
    [ObservableProperty] private RemoteChoiceItem<int>? _selectedBitrateChoice;
    [ObservableProperty] private bool _audioEnabled = true;
    [ObservableProperty] private bool _clipboardSyncEnabled = true;
    [ObservableProperty] private bool _defaultPrivacyCurtain;
    [ObservableProperty] private bool _preventSleepWhenEnabled = true;

    [ObservableProperty] private DisplayTargetInfo? _selectedTarget;
    [ObservableProperty] private string _feedbackBanner = string.Empty;

    [ObservableProperty] private string _manualPairingUri = string.Empty;
    [ObservableProperty] private bool _isScanningLan;
    [ObservableProperty] private string _clientFeedbackBanner = string.Empty;

    [ObservableProperty] private bool _relayEnabled;
    [ObservableProperty] private string _relayServerAddress = string.Empty;
    [ObservableProperty] private string _relayAccessToken = string.Empty;
    [ObservableProperty] private bool _allowWanDirectIpv6 = true;
    [ObservableProperty] private bool _allowWanUdpP2p = true;
    [ObservableProperty] private bool _relayAutoCapBitrate = true;
    [ObservableProperty] private RemoteChoiceItem<int>? _selectedRelayBitrateChoice;
    [ObservableProperty] private bool _relayConnected;
    [ObservableProperty] private string _relayStatusText = "未启用中继";
    [ObservableProperty] private string _observedPublicIp = string.Empty;
    [ObservableProperty] private string _relayTestResultText = string.Empty;
    [ObservableProperty] private bool _isTestingRelay;
    [ObservableProperty] private bool _isRefreshingOnlineHosts;

    private readonly Dictionary<string, RelayHostPresence> _wanPresences = new(StringComparer.OrdinalIgnoreCase);

    public ObservableCollection<PairedRemoteDevice> TrustedDevices { get; } = new();
    public ObservableCollection<PairedRemoteHost> PairedHosts { get; } = new();
    public ObservableCollection<PairedHostCardItem> PairedHostCards { get; } = new();
    public ObservableCollection<LanHostAnnouncement> DiscoveredLanHosts { get; } = new();
    public ObservableCollection<DisplayTargetInfo> AvailableTargets { get; } = new();
    public ObservableCollection<string> RecentLogs { get; } = new();

    public RemoteDesktopViewModel(
        RemoteHostProcessManager hostManager,
        string? customRemoteDataDir = null,
        bool isSmokeTest = false)
    {
        _hostManager = hostManager;
        _customRemoteDataDir = customRemoteDataDir;
        _isSmokeTest = isSmokeTest;
        _identityStore = new RemoteIdentityStore(_customRemoteDataDir);

        _pairingTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _pairingTimer.Tick += (_, _) => UpdatePairingCountdownText();

        _hostManager.EventReceived += OnHostEventReceived;
        _hostManager.LogMessage += OnHostLogMessage;
        _hostManager.RunningStateChanged += OnHostRunningChanged;

        LoadInitialFromStore();
    }

    public void InitializeRuntime()
    {
        if (_disposed || _isSmokeTest) return;
        if (IsHostEnabled)
        {
            EnsureHostStartedAndSync();
        }
    }

    private void LoadInitialFromStore()
    {
        _isLoadingState = true;
        try
        {
            var s = _identityStore.GetSettings();
            IsHostEnabled = s.Enabled;
            ListenPort = s.ListenPort;
            DiscoveryPort = s.DiscoveryPort;
            AudioEnabled = s.AudioEnabled;
            ClipboardSyncEnabled = s.ClipboardSyncEnabled;
            DefaultPrivacyCurtain = s.DefaultPrivacyCurtain;
            PreventSleepWhenEnabled = s.PreventSleepWhenEnabled;

            SelectedResolutionChoice = ResolutionChoices.FirstOrDefault(x => x.Value == s.PreferredMaxWidth) ?? ResolutionChoices[2];
            SelectedFpsChoice = FpsChoices.FirstOrDefault(x => x.Value == s.PreferredMaxFps) ?? FpsChoices[1];
            SelectedBitrateChoice = BitrateChoices.FirstOrDefault(x => x.Value == s.TargetBitrateKbps) ?? BitrateChoices[1];

            RelayEnabled = s.RelayEnabled;
            RelayServerAddress = s.RelayServerAddress;
            RelayAccessToken = s.RelayAccessToken;
            AllowWanDirectIpv6 = s.AllowWanDirectIpv6;
            AllowWanUdpP2p = s.AllowWanUdpP2p;
            RelayAutoCapBitrate = s.RelayAutoCapBitrate;
            SelectedRelayBitrateChoice = RelayBitrateChoices.FirstOrDefault(x => x.Value == s.RelayMaxBitrateKbps) ?? RelayBitrateChoices[1];
            RelayStatusText = s.RelayEnabled && !string.IsNullOrWhiteSpace(s.RelayServerAddress)
                ? "等待连接到中继服务器..."
                : "未启用中继";

            HostId = _identityStore.HostId;
            HostName = _identityStore.HostName;
            CertFingerprintShort = FormatShortFingerprint(_identityStore.CertFingerprintSha256);
            RefreshLanAddressText(LanDiscoveryResponder.GetLanIpv4Addresses());

            TrustedDevices.Clear();
            foreach (var d in _identityStore.GetTrustedDevices())
            {
                TrustedDevices.Add(d);
            }

            PairedHosts.Clear();
            foreach (var h in _identityStore.GetPairedHosts())
            {
                PairedHosts.Add(h);
            }
            RebuildPairedHostCards();

            StatusHeadline = IsHostEnabled ? "正在等待启动远程宿主..." : "远程桌面服务未开启";
        }
        finally
        {
            _isLoadingState = false;
        }
    }

    partial void OnIsHostEnabledChanged(bool value)
    {
        if (_isLoadingState) return;

        var settings = SaveCurrentSettingsToStore();
        if (_isSmokeTest) return;

        if (value)
        {
            EnsureHostStartedAndSync(settings);
        }
        else
        {
            ClearPairingOfferUi("远程桌面服务已关闭");
            HasActiveClient = false;
            PrivacyCurtainActive = false;
            DesktopLockedNotice = string.Empty;
            StatusHeadline = "远程桌面服务已关闭";
            _ = Task.Run(() => _hostManager.StopSync());
        }
    }

    partial void OnSelectedResolutionChoiceChanged(RemoteChoiceItem<int>? value) => PersistAndPushLiveSettings();
    partial void OnSelectedFpsChoiceChanged(RemoteChoiceItem<int>? value) => PersistAndPushLiveSettings();
    partial void OnSelectedBitrateChoiceChanged(RemoteChoiceItem<int>? value) => PersistAndPushLiveSettings();
    partial void OnAudioEnabledChanged(bool value) => PersistAndPushLiveSettings();
    partial void OnClipboardSyncEnabledChanged(bool value) => PersistAndPushLiveSettings();
    partial void OnDefaultPrivacyCurtainChanged(bool value) => PersistAndPushLiveSettings();
    partial void OnPreventSleepWhenEnabledChanged(bool value) => PersistAndPushLiveSettings();
    partial void OnRelayEnabledChanged(bool value) => PersistAndPushLiveSettings();
    partial void OnAllowWanDirectIpv6Changed(bool value) => PersistAndPushLiveSettings();
    partial void OnAllowWanUdpP2pChanged(bool value) => PersistAndPushLiveSettings();
    partial void OnRelayAutoCapBitrateChanged(bool value) => PersistAndPushLiveSettings();
    partial void OnSelectedRelayBitrateChoiceChanged(RemoteChoiceItem<int>? value) => PersistAndPushLiveSettings();

    partial void OnSelectedTargetChanged(DisplayTargetInfo? value)
    {
        if (_isUpdatingTargets || value is null || _isSmokeTest) return;
        if (_hostManager.IsRunning && HasActiveClient)
        {
            _ = _hostManager.SelectTarget(value.Id);
        }
    }

    private void PersistAndPushLiveSettings()
    {
        if (_isLoadingState) return;
        var s = SaveCurrentSettingsToStore();
        if (!_isSmokeTest && _hostManager.IsRunning)
        {
            _ = _hostManager.UpdateSettings(s);
        }
    }

    private RemoteDesktopSettings BuildSettingsFromVm() => new()
    {
        Enabled = IsHostEnabled,
        ListenPort = Math.Clamp(ListenPort, 1024, 65535),
        DiscoveryPort = Math.Clamp(DiscoveryPort, 1024, 65535),
        AudioEnabled = AudioEnabled,
        ClipboardSyncEnabled = ClipboardSyncEnabled,
        PreventSleepWhenEnabled = PreventSleepWhenEnabled,
        DefaultPrivacyCurtain = DefaultPrivacyCurtain,
        PreferredMaxWidth = SelectedResolutionChoice?.Value ?? 1280,
        PreferredMaxFps = SelectedFpsChoice?.Value ?? 30,
        TargetBitrateKbps = SelectedBitrateChoice?.Value ?? 4000,
        RelayEnabled = RelayEnabled,
        RelayServerAddress = RelayServerAddress?.Trim() ?? string.Empty,
        RelayAccessToken = RelayAccessToken?.Trim() ?? string.Empty,
        AllowWanDirectIpv6 = AllowWanDirectIpv6,
        AllowWanUdpP2p = AllowWanUdpP2p,
        RelayAutoCapBitrate = RelayAutoCapBitrate,
        RelayMaxBitrateKbps = SelectedRelayBitrateChoice?.Value ?? 3000
    };

    private RemoteDesktopSettings SaveCurrentSettingsToStore()
    {
        var s = BuildSettingsFromVm();
        _identityStore.SaveSettings(s);
        return s;
    }

    private void EnsureHostStartedAndSync(RemoteDesktopSettings? settings = null)
    {
        if (_isSmokeTest) return;
        var started = _hostManager.Start(_customRemoteDataDir);
        IsHostRunning = _hostManager.IsRunning;
        if (!started)
        {
            StatusHeadline = "远程宿主启动失败（未找到 GlintBox.RemoteHost.exe）";
            return;
        }

        StatusHeadline = HasActiveClient ? $"已连接：{ClientDeviceName}" : "远程宿主运行中 · 等待手机连接";
        var s = settings ?? BuildSettingsFromVm();
        _ = _hostManager.UpdateSettings(s);
        _ = _hostManager.RequestState();
    }

    [RelayCommand]
    private void RefreshPairingQr()
    {
        if (_isSmokeTest) return;

        if (!IsHostEnabled)
        {
            IsHostEnabled = true;
        }
        else if (!_hostManager.IsRunning)
        {
            EnsureHostStartedAndSync();
        }

        if (_hostManager.RequestPairingOffer())
        {
            FeedbackBanner = "已生成新的一次性配对二维码（2 分钟有效）";
        }
        else
        {
            FeedbackBanner = "远程宿主尚未就绪，请稍候重试";
        }
    }

    [RelayCommand]
    private void CopyPairingUri()
    {
        if (string.IsNullOrWhiteSpace(PairingUri))
        {
            FeedbackBanner = "请先生成配对二维码";
            return;
        }

        try
        {
            Clipboard.SetText(PairingUri);
            FeedbackBanner = "已复制一次性配对链接到剪贴板";
            AppendLog("已复制远程配对链接到剪贴板");
        }
        catch (Exception ex)
        {
            FeedbackBanner = $"复制失败: {ex.Message}";
        }
    }

    [RelayCommand]
    private void DisconnectClient()
    {
        if (_hostManager.IsRunning)
        {
            _ = _hostManager.DisconnectClient();
        }
    }

    [RelayCommand]
    private void TogglePrivacyCurtain()
    {
        if (!_hostManager.IsRunning || !HasActiveClient) return;
        _ = _hostManager.SetPrivacyCurtain(!PrivacyCurtainActive);
    }

    [RelayCommand]
    private void RevokeDevice(PairedRemoteDevice? device)
    {
        if (device is null) return;
        if (_hostManager.IsRunning)
        {
            _ = _hostManager.RevokeDevice(device.DeviceId);
        }
        else
        {
            _identityStore.RevokeTrustedDevice(device.DeviceId);
            ReloadTrustedDevicesFromStore();
        }
        FeedbackBanner = $"已解绑设备：{device.DeviceName}";
        AppendLog($"已撤销设备信任：{device.DeviceName} ({device.DeviceId})");
    }

    [RelayCommand]
    private void SelectTarget(DisplayTargetInfo? target)
    {
        if (target is null) return;
        if (_hostManager.IsRunning)
        {
            _ = _hostManager.SelectTarget(target.Id);
        }
    }

    [RelayCommand]
    private void ApplyPortAndRestart()
    {
        var port = Math.Clamp(ListenPort, 1024, 65535);
        ListenPort = port;
        var s = SaveCurrentSettingsToStore();

        if (_isSmokeTest) return;

        if (_hostManager.IsRunning || IsHostEnabled)
        {
            _ = Task.Run(() =>
            {
                _hostManager.StopSync();
                Dispatch(() =>
                {
                    if (!_disposed && IsHostEnabled)
                    {
                        EnsureHostStartedAndSync(s);
                        FeedbackBanner = $"已应用端口 {port} 并重启远程宿主";
                    }
                });
            });
        }
        else
        {
            FeedbackBanner = $"已保存端口 {port}";
        }
    }

    private void ReloadTrustedDevicesFromStore()
    {
        var devices = _identityStore.GetTrustedDevices();
        TrustedDevices.Clear();
        foreach (var d in devices)
        {
            TrustedDevices.Add(d);
        }
    }

    private void ReloadPairedHostsFromStore()
    {
        var hosts = _identityStore.GetPairedHosts();
        PairedHosts.Clear();
        foreach (var h in hosts)
        {
            PairedHosts.Add(h);
        }
        RebuildPairedHostCards();
    }

    private void RebuildPairedHostCards()
    {
        PairedHostCards.Clear();
        foreach (var host in PairedHosts)
        {
            var lan = DiscoveredLanHosts.FirstOrDefault(x => string.Equals(x.HostId, host.HostId, StringComparison.OrdinalIgnoreCase));
            _wanPresences.TryGetValue(host.HostId, out var wan);

            var isLanOnline = lan is not null;
            var isWanOnline = wan?.Online == true;
            var liveLanIps = (lan?.LanIps ?? wan?.LanIps ?? (IReadOnlyList<string>)Array.Empty<string>());
            var ipv6s = wan?.PublicIpv6s?.Count > 0 ? wan.PublicIpv6s : (host.PublicIpv6s ?? new List<string>());
            var hasIpv6 = ipv6s.Count > 0;

            string badge;
            if (isLanOnline)
            {
                badge = "局域网在线";
            }
            else if (isWanOnline && hasIpv6)
            {
                badge = "公网在线 · IPv6";
            }
            else if (isWanOnline)
            {
                badge = "公网在线 · 中继";
            }
            else
            {
                badge = !string.IsNullOrWhiteSpace(host.RelayServer) || RelayEnabled ? "离线 / 点击连接重试" : "局域网直连";
            }

            var effectivePort = wan?.Online == true && wan.ListenPort is >= 1 and <= 65535 ? wan.ListenPort : host.Port;
            var fpShort = FormatShortFingerprint(host.CertFingerprintSha256);
            var relayLabel = !string.IsNullOrWhiteSpace(host.RelayServer) ? $"  ·  中继 {host.RelayServer}" : string.Empty;
            var detail = $"端口: {effectivePort}  ·  指纹: {fpShort}{relayLabel}";

            PairedHostCards.Add(new PairedHostCardItem(host, isLanOnline, isWanOnline, hasIpv6, liveLanIps, badge, detail));
        }
    }

    [RelayCommand]
    private void ApplyRelaySettings()
    {
        RelayServerAddress = RelayServerAddress?.Trim() ?? string.Empty;
        RelayAccessToken = RelayAccessToken?.Trim() ?? string.Empty;

        if (RelayEnabled && (string.IsNullOrWhiteSpace(RelayServerAddress) || string.IsNullOrWhiteSpace(RelayAccessToken)))
        {
            RelayTestResultText = "已开启中继时，请填写 VPS 服务器地址 (IP:端口) 与访问密钥";
            return;
        }

        if (!string.IsNullOrWhiteSpace(RelayServerAddress) &&
            !RelayEndpointHelper.TryParseHostPort(RelayServerAddress, out _, out _, out _))
        {
            RelayTestResultText = "服务器地址格式无效，请使用 公网IP:19790 或 域名:19790";
            return;
        }

        var settings = SaveCurrentSettingsToStore();
        if (!_isSmokeTest && _hostManager.IsRunning)
        {
            _ = _hostManager.UpdateSettings(settings);
            _ = _hostManager.RequestPairingOffer();
        }
        RelayTestResultText = RelayEnabled
            ? "已保存并应用跨网中继配置（新配对二维码/链接将自动携带该中继）"
            : "已保存中继配置（当前仅使用局域网/直连）";
    }

    [RelayCommand]
    private async Task TestRelayConnectionAsync()
    {
        if (_isSmokeTest || IsTestingRelay) return;
        var addr = RelayServerAddress?.Trim() ?? string.Empty;
        var tok = RelayAccessToken?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(addr) || string.IsNullOrWhiteSpace(tok))
        {
            RelayTestResultText = "请先填写中继服务器地址和访问密钥";
            return;
        }

        IsTestingRelay = true;
        RelayTestResultText = $"正在探测 {addr} ...";
        try
        {
            var res = await RelayWireClient.QueryHostsAsync(
                addr,
                tok,
                _identityStore.HostId,
                new[] { _identityStore.HostId }).ConfigureAwait(false);

            string? udpMapped = null;
            if (RelayEndpointHelper.TryParseHostPort(addr, out _, out _, out _))
            {
                udpMapped = await RelayWireClient.ProbeUdpEndpointAsync(addr).ConfigureAwait(false);
            }

            Dispatch(() =>
            {
                if (!res.Ok)
                {
                    RelayTestResultText = $"中继服务器返回失败: {res.Message}";
                    return;
                }

                var selfOnline = res.Hosts.FirstOrDefault()?.Online == true;
                var udpText = string.IsNullOrWhiteSpace(udpMapped) ? "UDP未响应(将仅用TCP)" : $"UDP映射 {udpMapped}";
                var hostState = selfOnline ? "本机已在信令中登记在线" : "信令认证通过(未开启本机中继可忽略离线)";
                RelayTestResultText = $"连接成功 ({res.ServerVersion}) · 观测公网 {res.ObservedIp} · {udpText} · {hostState}";
            });
        }
        catch (Exception ex)
        {
            Dispatch(() => RelayTestResultText = $"中继连接测试失败: {ex.Message}");
        }
        finally
        {
            Dispatch(() => IsTestingRelay = false);
        }
    }

    [RelayCommand]
    private async Task ScanLanHostsAsync()
    {
        if (_isSmokeTest || IsScanningLan) return;
        IsScanningLan = true;
        ClientFeedbackBanner = string.Empty;
        try
        {
            var lanTask = LanDiscoveryClient.ScanAsync(
                discoveryPort: DiscoveryPort,
                excludeHostId: HostId);
            var wanTask = QueryPairedHostsRelayStatusAsync();
            await Task.WhenAll(lanTask, wanTask).ConfigureAwait(false);
            var found = await lanTask.ConfigureAwait(false);

            Dispatch(() =>
            {
                DiscoveredLanHosts.Clear();
                foreach (var item in found)
                {
                    DiscoveredLanHosts.Add(item);
                }
                RebuildPairedHostCards();
                var wanOnlineCount = PairedHostCards.Count(c => c.IsWanOnline);
                ClientFeedbackBanner = found.Count > 0 || wanOnlineCount > 0
                    ? $"发现 {found.Count} 台局域网电脑 · {wanOnlineCount} 台已配对电脑公网在线"
                    : "暂未发现同一局域网下的其他电脑（若已配置 VPS 中继，也可直接点已配对电脑尝试跨网连接）";
            });
        }
        catch (Exception ex)
        {
            Dispatch(() => ClientFeedbackBanner = $"在线探测失败: {ex.Message}");
        }
        finally
        {
            Dispatch(() => IsScanningLan = false);
        }
    }

    private async Task QueryPairedHostsRelayStatusAsync()
    {
        var s = _identityStore.GetSettings();
        var pairedSnapshot = _identityStore.GetPairedHosts();
        if (pairedSnapshot.Count == 0) return;

        var grouped = new Dictionary<(string Server, string Token), List<string>>();
        foreach (var h in pairedSnapshot)
        {
            var srv = !string.IsNullOrWhiteSpace(h.RelayServer)
                ? h.RelayServer.Trim()
                : (s.RelayEnabled && !string.IsNullOrWhiteSpace(s.RelayServerAddress) ? s.RelayServerAddress.Trim() : string.Empty);
            var tok = !string.IsNullOrWhiteSpace(h.RelayToken)
                ? h.RelayToken.Trim()
                : (s.RelayEnabled && !string.IsNullOrWhiteSpace(s.RelayAccessToken) ? s.RelayAccessToken.Trim() : string.Empty);
            if (string.IsNullOrWhiteSpace(srv) || string.IsNullOrWhiteSpace(tok)) continue;

            var key = (srv, tok);
            if (!grouped.TryGetValue(key, out var list))
            {
                list = new List<string>();
                grouped[key] = list;
            }
            list.Add(h.HostId);
        }

        foreach (var kv in grouped)
        {
            try
            {
                var res = await RelayWireClient.QueryHostsAsync(kv.Key.Server, kv.Key.Token, _identityStore.HostId, kv.Value).ConfigureAwait(false);
                if (!res.Ok) continue;
                Dispatch(() =>
                {
                    foreach (var p in res.Hosts)
                    {
                        _wanPresences[p.HostId] = p;
                    }
                });
            }
            catch
            {
            }
        }
    }

    [RelayCommand]
    private void ConnectPairingUri()
    {
        if (_isSmokeTest) return;
        var raw = ManualPairingUri?.Trim();
        var offer = RemotePairingOffer.TryParsePairingUri(raw, out var err);
        if (offer is null || err is not null)
        {
            ClientFeedbackBanner = err ?? "请先粘贴对方电脑复制的 glintbox-rd://pair?... 链接";
            return;
        }

        if (string.Equals(offer.HostId, _identityStore.HostId, StringComparison.OrdinalIgnoreCase))
        {
            ClientFeedbackBanner = "不能配对并控制本机自身";
            return;
        }

        ManualPairingUri = string.Empty;
        ClientFeedbackBanner = $"正在连接 {offer.HostName}（配对成功后双方将自动互信）";
        OpenViewerForOffer(offer);
    }

    [RelayCommand]
    private void ConnectPairedHost(PairedHostCardItem? card)
    {
        if (_isSmokeTest || card is null) return;
        OpenViewerForHost(card.Host, card.LiveLanIps);
    }

    [RelayCommand]
    private void ConnectDiscoveredHost(LanHostAnnouncement? host)
    {
        if (_isSmokeTest || host is null) return;
        var paired = PairedHosts.FirstOrDefault(p =>
            string.Equals(p.HostId, host.HostId, StringComparison.OrdinalIgnoreCase));
        if (paired is null)
        {
            ClientFeedbackBanner = $"「{host.HostName}」尚未配对，请在对方电脑「本机被控」点击「复制链接」后粘贴到上方连接";
            return;
        }
        OpenViewerForHost(paired, host.LanIps);
    }

    [RelayCommand]
    private void EditPairedHostEndpoint(PairedHostCardItem? card)
    {
        if (card is null) return;
        var host = card.Host;
        var initial = $"{host.LanIps.FirstOrDefault() ?? ""}:{host.Port}";
        var dlg = new InputPromptDialog(
            "修改直连地址",
            $"请输入电脑「{host.HostName}」的局域网 IP（支持 IP 或 IP:端口）：",
            initial,
            isPassword: false);
        if (Application.Current?.MainWindow is { IsVisible: true } mainWin)
        {
            dlg.Owner = mainWin;
        }
        if (dlg.ShowDialog() != true) return;

        var text = dlg.ResultText.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        var parts = text.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var ip = parts[0];
        var port = parts.Length >= 2 && int.TryParse(parts[1], out var parsedPort) && parsedPort is >= 1 and <= 65535
            ? parsedPort
            : host.Port;
        _identityStore.UpdatePairedHostEndpoint(host.HostId, ip, port);
        ReloadPairedHostsFromStore();
        ClientFeedbackBanner = $"已更新「{host.HostName}」直连地址为 {ip}:{port}";
    }

    [RelayCommand]
    private void RemovePairedHost(PairedHostCardItem? card)
    {
        if (card is null) return;
        _identityStore.RemovePairedHost(card.HostId);
        ReloadPairedHostsFromStore();
        ClientFeedbackBanner = $"已解绑电脑：{card.HostName}";
    }

    private void ReloadRelaySettingsFromStore()
    {
        var s = _identityStore.GetSettings();
        _isLoadingState = true;
        try
        {
            RelayEnabled = s.RelayEnabled;
            RelayServerAddress = s.RelayServerAddress;
            RelayAccessToken = s.RelayAccessToken;
            AllowWanDirectIpv6 = s.AllowWanDirectIpv6;
            AllowWanUdpP2p = s.AllowWanUdpP2p;
            RelayAutoCapBitrate = s.RelayAutoCapBitrate;
            SelectedRelayBitrateChoice = RelayBitrateChoices.FirstOrDefault(x => x.Value == s.RelayMaxBitrateKbps) ?? RelayBitrateChoices[1];
        }
        finally
        {
            _isLoadingState = false;
        }

        if (_hostManager.IsRunning)
        {
            _ = _hostManager.UpdateSettings(BuildSettingsFromVm());
        }
    }

    private void OpenViewerForOffer(RemotePairingOffer offer)
    {
        var win = CreateTrackedViewerWindow();
        win.Show();
        win.ConnectWithPairingOffer(offer);
    }

    private void OpenViewerForHost(PairedRemoteHost host, IReadOnlyList<string>? preferredIps)
    {
        var win = CreateTrackedViewerWindow();
        win.Show();
        win.ConnectToPairedHost(host, preferredIps);
    }

    private RemoteViewerWindow CreateTrackedViewerWindow()
    {
        var win = new RemoteViewerWindow(_identityStore);
        win.Session.MutualPeerTrusted += dev => Dispatch(() =>
        {
            if (_hostManager.IsRunning)
            {
                _ = _hostManager.SendCommand(new RemoteHostIpcCommand
                {
                    Action = "add_trusted_device",
                    TrustedDevice = dev
                });
            }
            ReloadRelaySettingsFromStore();
            ReloadTrustedDevicesFromStore();
            ReloadPairedHostsFromStore();
        });
        win.Closed += (_, _) => Dispatch(() =>
        {
            ReloadRelaySettingsFromStore();
            ReloadTrustedDevicesFromStore();
            ReloadPairedHostsFromStore();
        });
        return win;
    }

    private void OnHostRunningChanged(bool running)
    {
        Dispatch(() =>
        {
            IsHostRunning = running;
            if (!running)
            {
                HasActiveClient = false;
                PrivacyCurtainActive = false;
                ClientDeviceName = "暂无设备连接";
                TransportPath = "未连接";
                MetricsSummary = "等待连接";
                DesktopLockedNotice = string.Empty;
                StatusHeadline = IsHostEnabled ? "远程宿主正在恢复启动..." : "远程桌面服务未开启";
            }
            else if (!HasActiveClient)
            {
                StatusHeadline = "远程宿主运行中 · 等待手机连接";
            }
        });
    }

    private void OnHostLogMessage(string msg)
    {
        Dispatch(() => AppendLog(msg));
    }

    private void OnHostEventReceived(RemoteHostIpcEvent ev)
    {
        Dispatch(() =>
        {
            if (_disposed) return;

            if (!string.IsNullOrWhiteSpace(ev.HostId)) HostId = ev.HostId;
            if (!string.IsNullOrWhiteSpace(ev.HostName)) HostName = ev.HostName;
            if (!string.IsNullOrWhiteSpace(ev.CertFingerprintSha256))
            {
                CertFingerprintShort = FormatShortFingerprint(ev.CertFingerprintSha256);
            }
            if (ev.LanIps is not null)
            {
                RefreshLanAddressText(ev.LanIps);
            }

            if (ev.TrustedDevices is not null)
            {
                TrustedDevices.Clear();
                foreach (var dev in ev.TrustedDevices)
                {
                    TrustedDevices.Add(dev);
                }
            }

            if (ev.PairedHosts is not null)
            {
                PairedHosts.Clear();
                foreach (var ph in ev.PairedHosts)
                {
                    PairedHosts.Add(ph);
                }
                RebuildPairedHostCards();
            }

            if (ev.Targets is not null)
            {
                ApplyTargets(ev.Targets, ev.Status?.CurrentTargetId);
            }

            if (ev.Status is not null)
            {
                ApplySessionStatus(ev.Status);
            }

            if (ev.PairingOffer is not null)
            {
                ApplyPairingOffer(ev.PairingOffer);
            }

            if (string.Equals(ev.Event, "ready", StringComparison.OrdinalIgnoreCase))
            {
                _ = _hostManager.UpdateSettings(BuildSettingsFromVm());
                if (_currentOffer is null)
                {
                    _ = _hostManager.RequestPairingOffer();
                }
            }
        });
    }

    private void ApplySessionStatus(ActiveSessionStatus st)
    {
        IsHostRunning = st.IsHostRunning || _hostManager.IsRunning;
        HasActiveClient = st.HasActiveClient;
        PrivacyCurtainActive = st.PrivacyCurtainActive;
        TransportPath = string.IsNullOrWhiteSpace(st.TransportPath) ? "未连接" : st.TransportPath;
        RelayConnected = st.RelayConnected;
        RelayStatusText = string.IsNullOrWhiteSpace(st.RelayStatusText)
            ? (RelayEnabled ? "等待连接到中继服务器..." : "未启用中继")
            : st.RelayStatusText;
        ObservedPublicIp = st.ObservedPublicIp ?? string.Empty;
        DesktopLockedNotice = st.DesktopLockedOrSecure
            ? "检测到电脑处于锁屏 / UAC 安全桌面，请在电脑端解锁或确认后再操作"
            : string.Empty;

        if (st.HasActiveClient)
        {
            ClientDeviceName = string.IsNullOrWhiteSpace(st.ClientDeviceName) ? "已连接手机" : st.ClientDeviceName;
            StatusHeadline = st.PrivacyCurtainActive
                ? $"远程控制中 · {ClientDeviceName}（隐私黑屏已开启）"
                : $"远程控制中 · {ClientDeviceName}";
            var resText = st.FrameWidth > 0 && st.FrameHeight > 0 ? $"{st.FrameWidth}×{st.FrameHeight}" : "--";
            var audioText = st.AudioMuted ? "静音" : "音频开";
            MetricsSummary = $"{resText} · {st.CurrentFps:F0} FPS · {st.CurrentBitrateKbps} kbps · RTT {st.RttMs} ms · {audioText}";
        }
        else
        {
            ClientDeviceName = "暂无设备连接";
            MetricsSummary = "等待连接";
            StatusHeadline = IsHostRunning
                ? "远程宿主运行中 · 等待手机连接"
                : (IsHostEnabled ? "正在启动远程宿主..." : "远程桌面服务未开启");
        }
    }

    private void ApplyTargets(List<DisplayTargetInfo> targets, string? activeTargetId)
    {
        _isUpdatingTargets = true;
        try
        {
            AvailableTargets.Clear();
            foreach (var t in targets)
            {
                AvailableTargets.Add(t);
            }

            var match = !string.IsNullOrWhiteSpace(activeTargetId)
                ? AvailableTargets.FirstOrDefault(t => string.Equals(t.Id, activeTargetId, StringComparison.OrdinalIgnoreCase))
                : AvailableTargets.FirstOrDefault(t => t.IsPrimary) ?? AvailableTargets.FirstOrDefault();
            SelectedTarget = match;
        }
        finally
        {
            _isUpdatingTargets = false;
        }
    }

    private void ApplyPairingOffer(RemotePairingOffer offer)
    {
        _currentOffer = offer;
        PairingCode6 = string.IsNullOrWhiteSpace(offer.ShortCode) ? "------" : offer.ShortCode;
        PairingUri = offer.ToPairingUri();
        PairingQrImage = RenderQrBitmap(PairingUri);
        UpdatePairingCountdownText();
        _pairingTimer.Start();
    }

    private void ClearPairingOfferUi(string message)
    {
        _pairingTimer.Stop();
        _currentOffer = null;
        PairingQrImage = null;
        PairingUri = string.Empty;
        PairingCode6 = "------";
        PairingExpiresText = message;
    }

    private void UpdatePairingCountdownText()
    {
        if (_currentOffer is null)
        {
            _pairingTimer.Stop();
            return;
        }

        var remaining = _currentOffer.ExpiresAtUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            _pairingTimer.Stop();
            PairingExpiresText = "配对二维码已过期，请点击「生成/刷新配对二维码」";
            return;
        }

        PairingExpiresText = $"有效期剩余 {(int)remaining.TotalMinutes:D2}:{remaining.Seconds:D2}（仅可配对 1 次）";
    }

    private void RefreshLanAddressText(IReadOnlyList<string> ips)
    {
        LanAddressSummary = ips.Count > 0
            ? string.Join(" / ", ips.Select(ip => $"{ip}:{ListenPort}"))
            : $"127.0.0.1:{ListenPort}";
    }

    private void AppendLog(string message)
    {
        var stamp = DateTime.Now.ToString("HH:mm:ss");
        RecentLogs.Insert(0, $"[{stamp}] {message}");
        while (RecentLogs.Count > 100)
        {
            RecentLogs.RemoveAt(RecentLogs.Count - 1);
        }
    }

    private static BitmapImage RenderQrBitmap(string content)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(content, QRCodeGenerator.ECCLevel.M);
        var qr = new PngByteQRCode(data);
        var pngBytes = qr.GetGraphic(8);
        using var ms = new MemoryStream(pngBytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static string FormatShortFingerprint(string fp)
    {
        if (string.IsNullOrWhiteSpace(fp)) return "--";
        var trimmed = fp.Trim().ToUpperInvariant();
        return trimmed.Length <= 16 ? trimmed : $"{trimmed[..8]}-{trimmed[8..16]}";
    }

    private void Dispatch(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }
        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _ = dispatcher.BeginInvoke(action);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pairingTimer.Stop();
        _hostManager.EventReceived -= OnHostEventReceived;
        _hostManager.LogMessage -= OnHostLogMessage;
        _hostManager.RunningStateChanged -= OnHostRunningChanged;
        try { _identityStore.Dispose(); } catch { }
    }
}
