using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GlintBox.Core.Config;
using GlintBox.Core.Models;
using GlintBox.Core.Parsers;
using GlintBox.Core.Runtime;
using GlintBox.Core.Windows;

namespace GlintBox.App.ViewModels;

public sealed record NodeOption(string? NodeId, string Label);

public partial class ClaudePresetViewModel : ObservableObject
{
    private readonly GlintBoxController _controller;
    private bool _isLoadingState;

    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string? _selectedLandingNodeId;
    [ObservableProperty] private string? _selectedTransitNodeId;
    [ObservableProperty] private bool _forceRemoteDns;
    [ObservableProperty] private bool _forceIpv4;
    [ObservableProperty] private bool _blockQuic;
    [ObservableProperty] private bool _includeAuxiliaryDomains;
    [ObservableProperty] private bool _blockWebRtcStun;
    [ObservableProperty] private bool _warnRestrictedRegion;
    [ObservableProperty] private bool _routingPresetEnabled;
    [ObservableProperty] private bool _dnsPresetEnabled;
    [ObservableProperty] private bool _killSwitchPresetEnabled;
    [ObservableProperty] private string _routingPresetStatusText = string.Empty;
    [ObservableProperty] private string _dnsPresetStatusText = string.Empty;
    [ObservableProperty] private string _killSwitchPresetStatusText = string.Empty;
    [ObservableProperty] private bool _isApplyingPresetToggle;
    [ObservableProperty] private string _domainsText = string.Empty;
    [ObservableProperty] private string _processesText = string.Empty;
    [ObservableProperty] private string _regionWarningText = string.Empty;
    [ObservableProperty] private string _chainVisualText = string.Empty;
    [ObservableProperty] private string _transitNodeLabel = "直连（无中转）";
    [ObservableProperty] private string _landingNodeLabel = "跟随主节点";
    [ObservableProperty] private bool _hasTransitNode;
    [ObservableProperty] private bool _isProbing;
    [ObservableProperty] private bool? _probeSuccess;
    [ObservableProperty] private bool _hasProbeResult;
    [ObservableProperty] private string _probeSummary = string.Empty;
    [ObservableProperty] private string _probeExitDisplay = "-";
    [ObservableProperty] private string _probeCloudflareDisplay = "-";
    [ObservableProperty] private string _probePurityDisplay = "-";
    [ObservableProperty] private string _probeApiDisplay = "-";
    [ObservableProperty] private bool _probePurityIsRisk;
    [ObservableProperty] private string _probeWarningsText = string.Empty;
    [ObservableProperty] private string _statusMessage = string.Empty;

    public ObservableCollection<NodeOption> LandingOptions { get; } = new();
    public ObservableCollection<NodeOption> TransitOptions { get; } = new();

    public ClaudePresetViewModel(GlintBoxController controller)
    {
        _controller = controller;
        _controller.StateChanged += () => Dispatch(LoadFromState);
        LoadFromState();
    }

    public void LoadFromState()
    {
        _isLoadingState = true;
        try
        {
            var s = _controller.State;
            var c = s.ClaudePreset;

            LandingOptions.Clear();
            LandingOptions.Add(new NodeOption(null, "跟随当前主代理节点"));
            foreach (var n in s.Nodes)
            {
                LandingOptions.Add(new NodeOption(n.Id, $"{n.Name} ({n.RegionDisplay ?? "未知"})"));
            }

            TransitOptions.Clear();
            TransitOptions.Add(new NodeOption(null, "不使用前置中转（直连落地节点）"));
            foreach (var n in s.Nodes)
            {
                TransitOptions.Add(new NodeOption(n.Id, $"{n.Name} ({n.RegionDisplay ?? "未知"})"));
            }

            Enabled = c.Enabled;
            SelectedLandingNodeId = c.DedicatedNodeId;
            SelectedTransitNodeId = c.ChainTransitNodeId;
            ForceRemoteDns = c.ForceRemoteDns;
            ForceIpv4 = c.ForceIpv4;
            BlockQuic = c.BlockQuic;
            IncludeAuxiliaryDomains = c.IncludeAuxiliaryDomains;
            BlockWebRtcStun = c.BlockWebRtcStun;
            WarnRestrictedRegion = c.WarnRestrictedRegion;
            DomainsText = string.Join(Environment.NewLine, c.CustomDomains);
            ProcessesText = string.Join(Environment.NewLine, c.CustomProcessNames);

            var routeCount = ClaudeSafePresets.CountSafeRoutingPresetRules(s);
            RoutingPresetEnabled = routeCount > 0;
            RoutingPresetStatusText = routeCount > 0
                ? $"已启用 · {routeCount} 组规则（AS399358 / 核心与 MCP / 遥测 / 支付验证 / 进程）"
                : "未启用 · 开启后自动切至规则分流并注入 5 组 Claude 专属规则";

            var dnsActive = ClaudeSafePresets.IsSafeDnsPresetActive(s.DnsOverride);
            DnsPresetEnabled = dnsActive;
            DnsPresetStatusText = dnsActive
                ? "已启用 · TUN FakeIP + strict_route + 双加密 DoH + ipv4_only"
                : "未启用 · 开启后自动配置 TUN FakeIP、strict_route、双 DoH 并清空 ECS";

            var ksActive = ClaudeSafePresets.IsSafeKillSwitchPresetActive(s.KillSwitch);
            KillSwitchPresetEnabled = ksActive;
            KillSwitchPresetStatusText = ksActive
                ? $"已启用 · WFP 防直连保护中（{s.KillSwitch.ProtectedDomains.Count} 个域名/CIDR，{s.KillSwitch.ProtectedAppPaths.Count} 个应用进程）"
                : "未启用 · 开启后启用 WFP 会话防护并自动填充全量 Claude 域名/CIDR 与客户端进程";

            UpdatePreviewTexts();
        }
        finally
        {
            _isLoadingState = false;
        }
    }

    partial void OnRoutingPresetEnabledChanged(bool value)
    {
        if (_isLoadingState || IsApplyingPresetToggle) return;
        _ = ToggleRoutingPresetAsync(value);
    }

    partial void OnDnsPresetEnabledChanged(bool value)
    {
        if (_isLoadingState || IsApplyingPresetToggle) return;
        _ = ToggleDnsPresetAsync(value);
    }

    partial void OnKillSwitchPresetEnabledChanged(bool value)
    {
        if (_isLoadingState || IsApplyingPresetToggle) return;
        _ = ToggleKillSwitchPresetAsync(value);
    }

    private Task ToggleRoutingPresetAsync(bool enabled) => RunPresetToggleAsync(() =>
    {
        if (enabled)
        {
            var prevLinkKs = _controller.State.ClaudePreset.LinkKillSwitch;
            var count = ClaudeSafePresets.ApplySafeRoutingPreset(_controller.State);
            _controller.State.ClaudePreset.LinkKillSwitch = prevLinkKs;
            return $"已开启 Claude 防封分流预设（已注入 {count} 组规则并切换至规则分流）";
        }
        else
        {
            var removed = ClaudeSafePresets.RemoveSafeRoutingPresetRules(_controller.State);
            return $"已关闭 Claude 防封分流预设（已移除 {removed} 组预设规则）";
        }
    }, "应用分流预设失败");

    private Task ToggleDnsPresetAsync(bool enabled) => RunPresetToggleAsync(() =>
    {
        if (enabled)
        {
            ClaudeSafePresets.ApplySafeDnsPreset(_controller.State.DnsOverride, enableFakeIp: true);
            _controller.State.ClaudePreset.ForceRemoteDns = true;
            _controller.State.ClaudePreset.ForceIpv4 = true;
            return "已开启 Claude 防封 DNS 预设（TUN FakeIP + strict_route + 双加密 DoH + ipv4_only）";
        }
        else
        {
            ClaudeSafePresets.ResetSafeDnsPreset(_controller.State.DnsOverride);
            return "已关闭 Claude 防封 DNS 预设（已还原常规均衡 DNS 设置）";
        }
    }, "应用 DNS 预设失败");

    private Task ToggleKillSwitchPresetAsync(bool enabled) => RunPresetToggleAsync(() =>
    {
        if (enabled)
        {
            var count = ClaudeSafePresets.ApplySafeKillSwitchPreset(
                _controller.State.KillSwitch,
                ProcessInspector.DetectInstalledClaudeAppPaths(),
                _controller.State.ClaudePreset.CustomDomains);
            _controller.State.ClaudePreset.LinkKillSwitch = true;
            return $"已开启 Claude WFP 断网保护预设（保护 {count} 个域名/CIDR）";
        }
        else
        {
            _controller.State.KillSwitch.Enabled = false;
            _controller.State.ClaudePreset.LinkKillSwitch = false;
            return "已关闭 Claude WFP 断网保护预设";
        }
    }, "应用断网保护失败");

    private async Task RunPresetToggleAsync(Func<string> applyMutation, string failPrefix)
    {
        if (IsApplyingPresetToggle) return;
        IsApplyingPresetToggle = true;
        try
        {
            SyncInputsToPresetModel();
            var successMessage = applyMutation();
            var res = await _controller.ReloadIfConnectedAsync();
            StatusMessage = res.Success ? successMessage : $"{failPrefix}: {res.ErrorMessage}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"{failPrefix}: {ex.Message}";
        }
        finally
        {
            IsApplyingPresetToggle = false;
            LoadFromState();
        }
    }

    partial void OnSelectedLandingNodeIdChanged(string? value) => UpdatePreviewTexts();
    partial void OnSelectedTransitNodeIdChanged(string? value) => UpdatePreviewTexts();
    partial void OnWarnRestrictedRegionChanged(bool value) => UpdatePreviewTexts();

    private void UpdatePreviewTexts()
    {
        var s = _controller.State;
        var landing = s.Nodes.FirstOrDefault(n => n.Id == SelectedLandingNodeId)
                      ?? s.Nodes.FirstOrDefault(n => n.Id == s.ActiveNodeId);
        var transit = s.Nodes.FirstOrDefault(n => n.Id == SelectedTransitNodeId);

        if (landing is null)
        {
            HasTransitNode = false;
            TransitNodeLabel = "直连";
            LandingNodeLabel = "暂无节点";
            ChainVisualText = "本机 → [暂无节点] → Claude";
            RegionWarningText = string.Empty;
            return;
        }

        HasTransitNode = transit is not null && transit.Id != landing.Id;
        TransitNodeLabel = HasTransitNode ? transit!.Name : "无前置中转";
        LandingNodeLabel = landing.Name;

        ChainVisualText = HasTransitNode
            ? $"本机 → 中转 [{transit!.Name}] → 干净落地 [{landing.Name}] → Claude"
            : $"本机 → 落地 [{landing.Name}] → Claude";

        RegionWarningText = WarnRestrictedRegion
            ? RegionDetector.GetClaudeRegionWarning(landing.RegionCode, landing.Name) ?? string.Empty
            : string.Empty;
    }

    [RelayCommand]
    private async Task SaveAndApplyAsync()
    {
        SyncInputsToPresetModel();
        var c = _controller.State.ClaudePreset;
        c.LinkKillSwitch = KillSwitchPresetEnabled;

        if (c.Enabled && KillSwitchPresetEnabled)
        {
            ClaudeSafePresets.ApplySafeKillSwitchPreset(
                _controller.State.KillSwitch,
                ProcessInspector.DetectInstalledClaudeAppPaths(),
                c.CustomDomains);
        }

        var res = await _controller.ReloadIfConnectedAsync();
        LoadFromState();
        StatusMessage = res.Success ? "Claude 预设已保存并应用生效" : $"应用失败: {res.ErrorMessage}";
    }

    [RelayCommand]
    private async Task ApplyFullClaudeSuiteAsync()
    {
        SyncInputsToPresetModel();
        var routeCount = ClaudeSafePresets.ApplySafeRoutingPreset(_controller.State);
        ClaudeSafePresets.ApplySafeDnsPreset(_controller.State.DnsOverride, enableFakeIp: true);
        var ksCount = ClaudeSafePresets.ApplySafeKillSwitchPreset(
            _controller.State.KillSwitch,
            ProcessInspector.DetectInstalledClaudeAppPaths(),
            _controller.State.ClaudePreset.CustomDomains);
        _controller.State.ClaudePreset.LinkKillSwitch = true;

        var res = await _controller.ReloadIfConnectedAsync();
        LoadFromState();
        StatusMessage = res.Success
            ? $"已一键配齐：分流 ({routeCount} 组) + TUN FakeIP/strict_route DNS + WFP 断网保护 ({ksCount} 项)"
            : $"配齐失败: {res.ErrorMessage}";
    }

    private void SyncInputsToPresetModel()
    {
        var c = _controller.State.ClaudePreset;
        c.Enabled = Enabled;
        c.DedicatedNodeId = SelectedLandingNodeId;
        c.ChainTransitNodeId = SelectedTransitNodeId;
        c.ForceRemoteDns = ForceRemoteDns;
        c.ForceIpv4 = ForceIpv4;
        c.BlockQuic = BlockQuic;
        c.IncludeAuxiliaryDomains = IncludeAuxiliaryDomains;
        c.BlockWebRtcStun = BlockWebRtcStun;
        c.WarnRestrictedRegion = WarnRestrictedRegion;

        c.CustomDomains = DomainsText
            .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        c.CustomProcessNames = ProcessesText
            .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    [RelayCommand]
    private async Task DetectClaudeAppsAsync()
    {
        SyncInputsToPresetModel();
        var found = ProcessInspector.DetectInstalledClaudeAppPaths();
        if (found.Count == 0)
        {
            StatusMessage = "未检测到已安装的 Claude 应用或 CLI（可手动添加路径或进程名）";
            return;
        }

        var c = _controller.State.ClaudePreset;
        foreach (var path in found)
        {
            if (!_controller.State.KillSwitch.ProtectedAppPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                _controller.State.KillSwitch.ProtectedAppPaths.Add(path);
            }

            var procName = System.IO.Path.GetFileName(path);
            if (!string.IsNullOrWhiteSpace(procName) &&
                !c.CustomProcessNames.Contains(procName, StringComparer.OrdinalIgnoreCase))
            {
                c.CustomProcessNames.Add(procName);
            }
        }

        ProcessesText = string.Join(Environment.NewLine, c.CustomProcessNames);
        if (_controller.State.KillSwitch.Enabled || _controller.IsConnected)
        {
            await _controller.ReloadIfConnectedAsync();
        }
        else
        {
            _controller.SaveState();
        }

        LoadFromState();
        StatusMessage = $"已检测到 {found.Count} 个 Claude 应用/CLI 路径并同步加入保护：{string.Join("；", found)}";
    }

    [RelayCommand]
    private async Task ProbeClaudeAsync()
    {
        if (IsProbing) return;
        IsProbing = true;
        HasProbeResult = false;
        ProbeWarningsText = string.Empty;
        ProbeSummary = "正在通过当前 Claude 通道多源核验 Cloudflare 边缘地区、IP 纯净度与 Anthropic API...";
        try
        {
            await SaveAndApplyAsync();
            var res = await _controller.Diagnostics.ProbeClaudeAsync(_controller.State);

            ProbeSuccess = res.Success;
            ProbeSummary = res.Message;

            var cityStr = !string.IsNullOrWhiteSpace(res.ExitCity) ? $" · {res.ExitCity}" : "";
            var ipv4Str = res.ExitedViaIpv4 ? "IPv4" : "IPv6";
            ProbeExitDisplay = !string.IsNullOrWhiteSpace(res.ExitIp)
                ? $"{res.ExitIp} ({res.ExitCountryName ?? res.ExitCountryCode ?? "未知"}{cityStr})"
                : "未能识别出口 IP";

            ProbeCloudflareDisplay = !string.IsNullOrWhiteSpace(res.CloudflareLoc)
                ? $"loc={res.CloudflareLoc} | 边缘 POP={res.CloudflareColo ?? "-"} | {ipv4Str}"
                : $"未读取到 Cloudflare Trace | {ipv4Str}";

            var orgPart = !string.IsNullOrWhiteSpace(res.ExitOrg) ? $" ({res.ExitOrg})" : "";
            var asnPart = !string.IsNullOrWhiteSpace(res.ExitAsn) ? $" · {res.ExitAsn}" : "";
            ProbePurityDisplay = $"{res.IpPurityLabel}{orgPart}{asnPart}";
            ProbePurityIsRisk = res.IsProxyOrVpn == true || res.IsDatacenter == true || res.IsRestrictedRegion;

            ProbeApiDisplay = res.HttpStatusCode > 0
                ? $"HTTP {res.HttpStatusCode} · {res.LatencyMs} ms"
                : "连接失败";

            ProbeWarningsText = res.Warnings.Count > 0
                ? string.Join(Environment.NewLine, res.Warnings.Select(w => $"• {w}"))
                : string.Empty;

            HasProbeResult = true;

            var updatedState = false;
            if (!string.IsNullOrWhiteSpace(res.ExitIp))
            {
                _controller.State.ClaudePreset.LastVerifiedExitIp = res.ExitIp;
                _controller.State.ClaudePreset.LastVerifiedCountryCode = res.ExitCountryCode;
                _controller.State.ClaudePreset.LastVerifiedAsn = res.ExitAsn;
                updatedState = true;
            }

            if (!string.IsNullOrWhiteSpace(res.ExitCountryCode))
            {
                var probedNode = _controller.State.Nodes.FirstOrDefault(n => n.Id == SelectedLandingNodeId)
                                 ?? _controller.State.Nodes.FirstOrDefault(n => n.Id == _controller.State.ActiveNodeId);
                if (probedNode is not null &&
                    DiagnosticsService.ApplyDetectedRegion(probedNode, res.ExitCountryCode, res.ExitIp, res.IpPurityLabel))
                {
                    updatedState = true;
                }
            }

            if (updatedState)
            {
                _controller.SaveState();
                UpdatePreviewTexts();
            }
        }
        finally
        {
            IsProbing = false;
        }
    }

    private static void Dispatch(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess()) action();
        else disp.BeginInvoke(action);
    }
}
