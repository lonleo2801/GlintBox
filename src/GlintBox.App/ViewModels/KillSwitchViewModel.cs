using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GlintBox.Core.Models;
using GlintBox.Core.Runtime;

namespace GlintBox.App.ViewModels;

public partial class KillSwitchViewModel : ObservableObject
{
    private readonly GlintBoxController _controller;
    private bool _isLoadingState;

    [ObservableProperty] private bool _killSwitchEnabled;
    [ObservableProperty] private bool _isGlobalScope;
    [ObservableProperty] private string _scopeModeLabel = "当前：仅保护下方指定应用进程与域名 / IP / CIDR";
    [ObservableProperty] private bool _allowLan;
    [ObservableProperty] private bool _allowDhcp;
    [ObservableProperty] private string _newAppPath = string.Empty;
    [ObservableProperty] private string _protectedDomainsText = string.Empty;
    [ObservableProperty] private string _wfpRuntimeStatus = string.Empty;
    [ObservableProperty] private string _statusMessage = string.Empty;

    public ObservableCollection<string> ProtectedAppPaths { get; } = new();

    public KillSwitchViewModel(GlintBoxController controller)
    {
        _controller = controller;
        _controller.StateChanged += () => Dispatch(LoadFromState);
        _controller.ConnectionStateChanged += _ => Dispatch(RefreshRuntimeStatus);
        LoadFromState();
    }

    partial void OnKillSwitchEnabledChanged(bool value)
    {
        if (_isLoadingState) return;
        _ = PersistAndApplyAsync(forceApply: true);
    }

    partial void OnIsGlobalScopeChanged(bool value)
    {
        UpdateScopeModeLabel();
        if (_isLoadingState) return;
        _ = PersistAndApplyAsync(forceApply: false);
    }

    partial void OnAllowLanChanged(bool value)
    {
        if (_isLoadingState) return;
        _ = PersistAndApplyAsync(forceApply: false);
    }

    partial void OnAllowDhcpChanged(bool value)
    {
        if (_isLoadingState) return;
        _ = PersistAndApplyAsync(forceApply: false);
    }

    private void UpdateScopeModeLabel()
    {
        ScopeModeLabel = IsGlobalScope
            ? "当前：全局断网保护（仅放行内核、TUN、回环及勾选的 LAN / DHCP）"
            : "当前：仅保护下方指定应用进程与域名 / IP / CIDR";
    }

    public void LoadFromState()
    {
        _isLoadingState = true;
        try
        {
            var ks = _controller.State.KillSwitch;
            KillSwitchEnabled = ks.Enabled;
            IsGlobalScope = ks.Scope == KillSwitchScope.Global;
            UpdateScopeModeLabel();
            AllowLan = ks.AllowLan;
            AllowDhcp = ks.AllowDhcp;

            if (!ParseLines(ProtectedDomainsText).SequenceEqual(ks.ProtectedDomains, StringComparer.OrdinalIgnoreCase))
            {
                ProtectedDomainsText = string.Join(Environment.NewLine, ks.ProtectedDomains);
            }

            if (!ProtectedAppPaths.SequenceEqual(ks.ProtectedAppPaths, StringComparer.OrdinalIgnoreCase))
            {
                ProtectedAppPaths.Clear();
                foreach (var p in ks.ProtectedAppPaths) ProtectedAppPaths.Add(p);
            }

            RefreshRuntimeStatus();
        }
        finally
        {
            _isLoadingState = false;
        }
    }

    public void RefreshRuntimeStatus()
    {
        var scopeLabel = _controller.KillSwitch.ActiveScope switch
        {
            KillSwitchScope.Global => "全局保护",
            _ => "指定应用与域名/IP"
        };

        WfpRuntimeStatus = _controller.KillSwitch.IsActive
            ? $"WFP 动态内核会话生效中 · 模式: {scopeLabel} · 活跃过滤规则: {_controller.KillSwitch.InstalledFilterCount} 条"
            : (_controller.KillSwitch.LastError is not null
                ? $"WFP 错误: {_controller.KillSwitch.LastError}"
                : "WFP 断网保护当前未拦截流量");
    }

    [RelayCommand]
    private async Task AddProtectedAppPathAsync(string? pathOverride)
    {
        var path = (pathOverride ?? NewAppPath).Trim();
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!ProtectedAppPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            ProtectedAppPaths.Add(path);
        }
        if (pathOverride is null) NewAppPath = string.Empty;
        await PersistAndApplyAsync(forceApply: false);
    }

    [RelayCommand]
    private async Task RemoveProtectedAppPathAsync(string? path)
    {
        if (path is null) return;
        if (ProtectedAppPaths.Remove(path))
        {
            await PersistAndApplyAsync(forceApply: false);
        }
    }

    [RelayCommand]
    private async Task SaveKillSwitchAndApplyAsync()
    {
        await PersistAndApplyAsync(forceApply: true);
    }

    private async Task PersistAndApplyAsync(bool forceApply)
    {
        var ks = _controller.State.KillSwitch;
        ks.Enabled = KillSwitchEnabled;
        ks.Scope = IsGlobalScope ? KillSwitchScope.Global : KillSwitchScope.SpecificDomainsOrClaude;
        ks.AllowLan = AllowLan;
        ks.AllowDhcp = AllowDhcp;
        ks.ProtectedAppPaths = ProtectedAppPaths.ToList();
        ks.ProtectedDomains = ParseLines(ProtectedDomainsText);

        _controller.SaveState();

        if (forceApply || ks.Enabled || _controller.KillSwitch.IsActive)
        {
            await _controller.ApplyKillSwitchPolicyAsync();
        }

        RefreshRuntimeStatus();
        if (ks.Enabled)
        {
            StatusMessage = _controller.KillSwitch.IsActive
                ? "WFP 断网保护已立即生效（断开连接期间保持防护，退出软件自动解锁）"
                : $"WFP 断网保护应用失败: {_controller.KillSwitch.LastError ?? "请确认以管理员权限运行"}";
        }
        else
        {
            StatusMessage = "WFP 断网保护已关闭";
        }
    }

    private static List<string> ParseLines(string text)
    {
        return (text ?? string.Empty)
            .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void Dispatch(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess()) action();
        else disp.BeginInvoke(action);
    }
}
