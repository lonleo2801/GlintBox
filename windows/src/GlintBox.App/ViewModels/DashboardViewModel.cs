using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GlintBox.App.Helpers;
using GlintBox.Core.Models;
using GlintBox.Core.Parsers;
using GlintBox.Core.Runtime;

namespace GlintBox.App.ViewModels;

public partial class DashboardViewModel : ObservableObject
{
    private readonly GlintBoxController _controller;

    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isTunConnected;
    [ObservableProperty] private bool _isProxyOnlyConnected;
    [ObservableProperty] private bool _hasNodes;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _enableSystemProxy;
    [ObservableProperty] private bool _enableTun;
    [ObservableProperty] private RoutingMode _selectedRoutingMode;
    [ObservableProperty] private string _connectButtonText = "立即连接";
    [ObservableProperty] private string _statusHeadline = "未连接";
    [ObservableProperty] private string _activeNodeDisplay = "尚未选择节点";
    [ObservableProperty] private string _claudeStatusDisplay = "Claude 预设已关闭";
    [ObservableProperty] private string _claudeWarningText = string.Empty;
    [ObservableProperty] private string _uploadSpeedText = "0 B/s";
    [ObservableProperty] private string _downloadSpeedText = "0 B/s";
    [ObservableProperty] private string _totalTrafficText = "↑ 0 B  |  ↓ 0 B";
    [ObservableProperty] private string _reconnectBannerText = "自动重连原节点守护待命中";
    [ObservableProperty] private string _killSwitchBannerText = "断网保护未开启";
    [ObservableProperty] private bool _isKillSwitchActive;
    [ObservableProperty] private bool _isCheckingUp;
    [ObservableProperty] private string _checkupExitInfo = string.Empty;
    [ObservableProperty] private string _errorBanner = string.Empty;

    public ObservableCollection<DiagnosticCheckItem> DiagnosticItems { get; } = new();

    public event Action<IReadOnlyList<TrafficSample>, TrafficSample>? TrafficUpdated;
    public event Action<bool>? FloatingOverlayToggled;

    public DashboardViewModel(GlintBoxController controller)
    {
        _controller = controller;
        _controller.StateChanged += () => Dispatch(RefreshFromState);
        _controller.ConnectionStateChanged += _ => Dispatch(RefreshFromState);
        _controller.ReconnectStatusChanged += (_, detail) => Dispatch(() => ReconnectBannerText = detail);
        _controller.TrafficReceived += sample => Dispatch(() =>
        {
            UploadSpeedText = ByteFormatHelper.FormatSpeed(sample.UploadBytesPerSec);
            DownloadSpeedText = ByteFormatHelper.FormatSpeed(sample.DownloadBytesPerSec);
            TotalTrafficText = $"↑ {ByteFormatHelper.FormatBytes(_controller.TotalUploadBytes)}  |  ↓ {ByteFormatHelper.FormatBytes(_controller.TotalDownloadBytes)}";
            TrafficUpdated?.Invoke(_controller.GetTrafficHistorySnapshot(), sample);
        });

        RefreshFromState();
    }

    public void RefreshFromState()
    {
        var s = _controller.State;
        HasNodes = s.Nodes.Count > 0 || s.RawProfiles.Count > 0;
        IsConnected = _controller.IsConnected;
        IsTunConnected = IsConnected && s.EnableTun;
        IsProxyOnlyConnected = IsConnected && !s.EnableTun;
        ConnectButtonText = IsConnected ? "断开连接" : "立即连接";
        EnableSystemProxy = s.EnableSystemProxy;
        EnableTun = s.EnableTun;
        SelectedRoutingMode = s.RoutingMode;
        IsKillSwitchActive = _controller.KillSwitch.IsActive;

        var scopeText = _controller.KillSwitch.ActiveScope switch
        {
            KillSwitchScope.Global => "全局保护",
            KillSwitchScope.SpecificApps => "指定应用",
            _ => "指定域名与 Claude"
        };

        KillSwitchBannerText = _controller.KillSwitch.IsActive
            ? $"WFP 断网保护运行中 ({scopeText} · {_controller.KillSwitch.InstalledFilterCount} 条规则)"
            : (s.KillSwitch.Enabled
                ? (_controller.KillSwitch.LastError is not null
                    ? $"断网保护启动失败: {_controller.KillSwitch.LastError}"
                    : "断网保护配置为开启（待应用）")
                : "断网保护未开启");

        if (s.ProfileMode == ConfigProfileMode.RawJson)
        {
            var raw = s.RawProfiles.FirstOrDefault(r => r.Id == s.ActiveRawProfileId);
            ActiveNodeDisplay = raw is not null ? $"[原始 JSON] {raw.Name}" : "原始 JSON 模式";
        }
        else if (!HasNodes)
        {
            ActiveNodeDisplay = "尚无可用节点（点击导入）";
        }
        else
        {
            var node = s.Nodes.FirstOrDefault(n => n.Id == s.ActiveNodeId);
            ActiveNodeDisplay = node is not null
                ? $"{node.Name} ({node.Protocol} · {node.RegionDisplay ?? "未识别"})"
                : $"尚未选择节点 (节点总数: {s.Nodes.Count})";
        }

        var transportMode = (s.EnableTun, s.EnableSystemProxy) switch
        {
            (true, true) => "TUN + 系统代理",
            (true, false) => "TUN 虚拟网卡",
            (false, true) => "系统代理",
            _ => "仅本地端口"
        };
        StatusHeadline = IsConnected
            ? $"已连接 · {transportMode}"
            : (HasNodes ? "未连接" : "欢迎使用 GlintBox");

        if (!s.ClaudePreset.Enabled)
        {
            ClaudeStatusDisplay = "Claude 预设已关闭";
            ClaudeWarningText = string.Empty;
        }
        else
        {
            var landing = s.Nodes.FirstOrDefault(n => n.Id == s.ClaudePreset.DedicatedNodeId)
                          ?? s.Nodes.FirstOrDefault(n => n.Id == s.ActiveNodeId);
            var transit = s.Nodes.FirstOrDefault(n => n.Id == s.ClaudePreset.ChainTransitNodeId);

            if (landing is null)
            {
                ClaudeStatusDisplay = "Claude 预设已启用（暂无可用节点）";
                ClaudeWarningText = string.Empty;
            }
            else if (transit is not null && transit.Id != landing.Id)
            {
                ClaudeStatusDisplay = $"链式通道: {transit.Name} → {landing.Name}";
                ClaudeWarningText = s.ClaudePreset.WarnRestrictedRegion
                    ? RegionDetector.GetClaudeRegionWarning(landing.RegionCode, landing.Name) ?? string.Empty
                    : string.Empty;
            }
            else
            {
                ClaudeStatusDisplay = $"专用落地: {landing.Name} ({landing.RegionDisplay ?? "未知"})";
                ClaudeWarningText = s.ClaudePreset.WarnRestrictedRegion
                    ? RegionDetector.GetClaudeRegionWarning(landing.RegionCode, landing.Name) ?? string.Empty
                    : string.Empty;
            }
        }
    }

    [RelayCommand]
    private async Task ToggleConnectAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorBanner = string.Empty;
        try
        {
            if (_controller.IsConnected)
            {
                await _controller.DisconnectAsync();
            }
            else
            {
                var res = await _controller.ConnectAsync();
                if (!res.Success)
                {
                    ErrorBanner = res.ErrorMessage ?? "连接失败，请查看运行日志。";
                }
            }
        }
        finally
        {
            IsBusy = false;
            RefreshFromState();
        }
    }

    [RelayCommand]
    private async Task ToggleSystemProxyAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorBanner = string.Empty;
        try
        {
            await _controller.ToggleSystemProxyAsync(EnableSystemProxy);
        }
        finally
        {
            IsBusy = false;
            RefreshFromState();
        }
    }

    [RelayCommand]
    private async Task ToggleTunAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        ErrorBanner = string.Empty;
        try
        {
            await _controller.ToggleTunAsync(EnableTun);
        }
        finally
        {
            IsBusy = false;
            RefreshFromState();
        }
    }

    [RelayCommand]
    private async Task SwitchRoutingModeAsync(string modeName)
    {
        if (!Enum.TryParse<RoutingMode>(modeName, out var mode)) return;
        IsBusy = true;
        ErrorBanner = string.Empty;
        try
        {
            await _controller.SwitchRoutingModeAsync(mode);
        }
        finally
        {
            IsBusy = false;
            RefreshFromState();
        }
    }

    [RelayCommand]
    private async Task RunCheckupAsync()
    {
        if (IsCheckingUp) return;
        IsCheckingUp = true;
        DiagnosticItems.Clear();
        CheckupExitInfo = "正在执行网络与防泄露体检...";

        try
        {
            var report = await _controller.Diagnostics.RunFullCheckupAsync(
                _controller.State,
                _controller.SystemProxy,
                _controller.KillSwitch);

            foreach (var item in report.Items)
            {
                DiagnosticItems.Add(item);
            }

            if (!string.IsNullOrWhiteSpace(report.ExitCountryCode) &&
                _controller.State.ProfileMode == ConfigProfileMode.Managed)
            {
                var activeNode = _controller.State.Nodes.FirstOrDefault(n => n.Id == _controller.State.ActiveNodeId);
                if (activeNode is not null &&
                    DiagnosticsService.ApplyDetectedRegion(activeNode, report.ExitCountryCode, report.ExitIp))
                {
                    _controller.SaveState();
                }
            }

            CheckupExitInfo = !string.IsNullOrEmpty(report.ExitIp)
                ? $"体检完成 · 当前出口 IP: {report.ExitIp} ({report.ExitLocation}) · {report.GeneratedAt:HH:mm:ss}"
                : $"体检完成 · {report.GeneratedAt:HH:mm:ss}";
        }
        finally
        {
            IsCheckingUp = false;
        }
    }

    [RelayCommand]
    private void ToggleOverlay()
    {
        var next = !_controller.State.ShowFloatingOverlay;
        _controller.State.ShowFloatingOverlay = next;
        _controller.SaveState();
        FloatingOverlayToggled?.Invoke(next);
    }

    private static void Dispatch(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess()) action();
        else disp.BeginInvoke(action);
    }
}
