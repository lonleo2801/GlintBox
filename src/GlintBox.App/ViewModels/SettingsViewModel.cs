using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GlintBox.Core.Config;
using GlintBox.Core.Models;
using GlintBox.Core.Runtime;
using GlintBox.Core.Windows;

namespace GlintBox.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly GlintBoxController _controller;
    private bool _isLoadingState;
    private bool _startupTaskStateLoaded;

    [ObservableProperty] private int _mixedPort;
    [ObservableProperty] private int _clashApiPort;
    [ObservableProperty] private bool _allowLan;
    [ObservableProperty] private bool _bypassLanAndCn;
    [ObservableProperty] private string _portConflictMessage = string.Empty;

    [ObservableProperty] private bool _autoReconnectEnabled;
    [ObservableProperty] private int _probeIntervalSeconds;
    [ObservableProperty] private string _probeUrl = string.Empty;
    [ObservableProperty] private bool _enableTemporaryFailover;
    [ObservableProperty] private int _failoverThreshold;

    [ObservableProperty] private string _latencyTestUrl = string.Empty;
    [ObservableProperty] private string _speedTestUrl = string.Empty;

    [ObservableProperty] private bool _autoTestEnabled;
    [ObservableProperty] private bool _autoTestOnConnect;
    [ObservableProperty] private bool _autoTestAfterImport;
    [ObservableProperty] private bool _autoDetectUnknownRegions;
    [ObservableProperty] private int _autoTestIntervalMinutes;
    [ObservableProperty] private bool _autoSwitchOnUnreachable;
    [ObservableProperty] private bool _isRunningAutoTest;

    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _startMinimized;
    [ObservableProperty] private bool _autoConnectOnStart;
    [ObservableProperty] private bool _showFloatingOverlay;
    [ObservableProperty] private bool _enableAnimations;
    [ObservableProperty] private bool _enableGlassEffect;
    [ObservableProperty] private AppThemePreference _selectedTheme;

    [ObservableProperty] private string _corePath = string.Empty;
    [ObservableProperty] private string _coreVersion = "检测中...";
    [ObservableProperty] private string _statusMessage = string.Empty;
    [ObservableProperty] private bool _isUpdatingCore;

    [ObservableProperty] private bool _autoCheckAppUpdates = true;
    [ObservableProperty] private string _appUpdateRepo = "lonleo2801/GlintBox";
    [ObservableProperty] private bool _isCheckingAppUpdate;
    [ObservableProperty] private bool _hasAvailableAppUpdate;
    [ObservableProperty] private string _availableAppVersionText = string.Empty;
    [ObservableProperty] private string _appUpdateStatusMessage = "首次连通外网后将自动检测 GitHub Release 更新";

    public string CurrentAppVersion => $"v{AppUpdaterService.GetCurrentAppVersion()}";

    public Array ThemeOptions => Enum.GetValues(typeof(AppThemePreference));

    public event Action<AppThemePreference>? ThemeChangedRequested;
    public event Action<bool>? FloatingOverlayRequested;
    public event Action<bool>? AnimationsToggledRequested;
    public event Action<bool>? GlassEffectToggledRequested;
    public event Action<AppReleaseInfo?>? OpenAppUpdateRequested;

    public SettingsViewModel(GlintBoxController controller)
    {
        _controller = controller;
        _controller.StateChanged += () => Dispatch(LoadFromState);
        _controller.AppUpdateAvailableChanged += rel => Dispatch(() => SyncAvailableAppUpdate(rel));
        LoadFromState();
        SyncAvailableAppUpdate(_controller.AvailableAppUpdate);
        _ = LoadStartupTaskStateAsync();
        _ = RefreshCoreVersionAsync();
    }

    private async Task LoadStartupTaskStateAsync()
    {
        var enabled = await Task.Run(StartupTaskManager.IsEnabled);
        Dispatch(() =>
        {
            _startupTaskStateLoaded = true;
            StartWithWindows = enabled;
        });
    }

    partial void OnSelectedThemeChanged(AppThemePreference value)
    {
        if (_isLoadingState || _controller.State.ThemePreference == value) return;
        _controller.State.ThemePreference = value;
        _controller.SaveState();
        ThemeChangedRequested?.Invoke(value);
    }

    partial void OnEnableAnimationsChanged(bool value)
    {
        if (_isLoadingState || (_controller.State.EnableAnimations == value && Helpers.MotionHelper.IsEnabled == value)) return;
        _controller.State.EnableAnimations = value;
        Helpers.MotionHelper.IsEnabled = value;
        _controller.SaveState();
        AnimationsToggledRequested?.Invoke(value);
    }

    partial void OnEnableGlassEffectChanged(bool value)
    {
        if (_isLoadingState || _controller.State.EnableGlassEffect == value) return;
        _controller.State.EnableGlassEffect = value;
        _controller.SaveState();
        GlassEffectToggledRequested?.Invoke(value);
    }

    partial void OnAutoCheckAppUpdatesChanged(bool value)
    {
        if (_isLoadingState || _controller.State.AutoCheckAppUpdates == value) return;
        _controller.State.AutoCheckAppUpdates = value;
        _controller.SaveState();
    }

    public void LoadFromState()
    {
        _isLoadingState = true;
        try
        {
            var s = _controller.State;
            MixedPort = s.MixedPort;
            ClashApiPort = s.ClashApiPort;
            AllowLan = s.AllowLan;
            BypassLanAndCn = s.BypassLanAndCnInSystemProxy;

            AutoReconnectEnabled = s.Reconnect.AutoReconnectEnabled;
            ProbeIntervalSeconds = s.Reconnect.ProbeIntervalSeconds;
            ProbeUrl = s.Reconnect.ProbeUrl;
            EnableTemporaryFailover = s.Reconnect.EnableTemporaryFailover;
            FailoverThreshold = s.Reconnect.FailoverThreshold;

            LatencyTestUrl = s.LatencyTestUrl;
            SpeedTestUrl = s.SpeedTestUrl;

            AutoTestEnabled = s.AutoTest.Enabled;
            AutoTestOnConnect = s.AutoTest.TestOnConnect;
            AutoTestAfterImport = s.AutoTest.TestAfterImport;
            AutoDetectUnknownRegions = s.AutoTest.AutoDetectUnknownRegions;
            AutoTestIntervalMinutes = Math.Clamp(s.AutoTest.PeriodicIntervalMinutes, 0, 720);
            AutoSwitchOnUnreachable = s.AutoTest.AutoSwitchOnUnreachable;

            StartWithWindows = _startupTaskStateLoaded ? StartWithWindows : s.StartWithWindows;
            StartMinimized = s.StartMinimized;
            AutoConnectOnStart = s.AutoConnectOnStart;
            ShowFloatingOverlay = s.ShowFloatingOverlay;
            EnableAnimations = s.EnableAnimations;
            EnableGlassEffect = s.EnableGlassEffect;
            SelectedTheme = s.ThemePreference;
            CorePath = _controller.ProcessManager.ResolveCoreExecutablePath(s);
            AutoCheckAppUpdates = s.AutoCheckAppUpdates;
            AppUpdateRepo = string.IsNullOrWhiteSpace(s.AppUpdateRepo) ? "lonleo2801/GlintBox" : s.AppUpdateRepo;
        }
        finally
        {
            _isLoadingState = false;
        }
    }

    public async Task RefreshCoreVersionAsync()
    {
        CoreVersion = await _controller.ProcessManager.GetCoreVersionAsync(_controller.State) ?? "未找到 sing-box 内核";
    }

    [RelayCommand]
    private void CheckPorts()
    {
        var ownPid = _controller.ProcessManager.CurrentProcessId;
        var m = PortConflictChecker.CheckTcpPort(MixedPort, ownPid);
        var a = PortConflictChecker.CheckTcpPort(ClashApiPort, ownPid);

        var msgs = new List<string>();
        msgs.Add(m.IsInUse
            ? $"Mixed 端口 {MixedPort} 已被 {m.OwningProcessName} (PID {m.OwningPid}) 占用，建议 {m.SuggestedPort}"
            : $"Mixed 端口 {MixedPort} 可用");
        msgs.Add(a.IsInUse
            ? $"Clash API 端口 {ClashApiPort} 已被 {a.OwningProcessName} (PID {a.OwningPid}) 占用，建议 {a.SuggestedPort}"
            : $"Clash API 端口 {ClashApiPort} 可用");

        PortConflictMessage = string.Join("  |  ", msgs);
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        var s = _controller.State;
        s.MixedPort = MixedPort;
        s.ClashApiPort = ClashApiPort;
        s.AllowLan = AllowLan;
        s.BypassLanAndCnInSystemProxy = BypassLanAndCn;

        s.Reconnect.AutoReconnectEnabled = AutoReconnectEnabled;
        s.Reconnect.ProbeIntervalSeconds = Math.Clamp(ProbeIntervalSeconds, 5, 300);
        s.Reconnect.ProbeUrl = ProbeUrl;
        s.Reconnect.EnableTemporaryFailover = EnableTemporaryFailover;
        s.Reconnect.FailoverThreshold = Math.Clamp(FailoverThreshold, 2, 10);

        s.LatencyTestUrl = LatencyTestUrl;
        s.SpeedTestUrl = SpeedTestUrl;

        s.AutoTest.Enabled = AutoTestEnabled;
        s.AutoTest.TestOnConnect = AutoTestOnConnect;
        s.AutoTest.TestAfterImport = AutoTestAfterImport;
        s.AutoTest.AutoDetectUnknownRegions = AutoDetectUnknownRegions;
        s.AutoTest.PeriodicIntervalMinutes = Math.Clamp(AutoTestIntervalMinutes, 0, 720);
        s.AutoTest.AutoSwitchOnUnreachable = AutoSwitchOnUnreachable;

        s.StartWithWindows = StartWithWindows;
        s.StartMinimized = StartMinimized;
        s.AutoConnectOnStart = AutoConnectOnStart;
        s.ShowFloatingOverlay = ShowFloatingOverlay;
        s.EnableAnimations = EnableAnimations;
        s.EnableGlassEffect = EnableGlassEffect;
        s.ThemePreference = SelectedTheme;
        s.CoreExecutablePath = string.IsNullOrWhiteSpace(CorePath) ? null : CorePath.Trim();
        s.AutoCheckAppUpdates = AutoCheckAppUpdates;
        s.AppUpdateRepo = string.IsNullOrWhiteSpace(AppUpdateRepo) ? "lonleo2801/GlintBox" : AppUpdateRepo.Trim();

        Helpers.MotionHelper.IsEnabled = EnableAnimations;
        var swEnabled = StartWithWindows;
        var swMin = StartMinimized;
        var (taskOk, taskErr) = await Task.Run(() => StartupTaskManager.SetEnabled(swEnabled, startMinimized: swMin));
        _startupTaskStateLoaded = true;
        ThemeChangedRequested?.Invoke(SelectedTheme);
        FloatingOverlayRequested?.Invoke(ShowFloatingOverlay);
        AnimationsToggledRequested?.Invoke(EnableAnimations);
        GlassEffectToggledRequested?.Invoke(EnableGlassEffect);

        var res = await _controller.ReloadIfConnectedAsync();
        await RefreshCoreVersionAsync();

        if (!taskOk)
        {
            StatusMessage = $"设置已保存，但计划任务配置失败: {taskErr}";
        }
        else if (!res.Success)
        {
            StatusMessage = $"设置已保存，但内核重载失败: {res.ErrorMessage}";
        }
        else
        {
            StatusMessage = "全部设置已保存并应用";
        }
    }

    [RelayCommand]
    private async Task CheckAndUpdateCoreAsync()
    {
        if (IsUpdatingCore) return;
        IsUpdatingCore = true;
        StatusMessage = "正在检查 GitHub 最新 sing-box 内核版本...";
        try
        {
            var rel = await _controller.CoreUpdater.CheckLatestReleaseAsync(
                _controller.IsConnected,
                _controller.State.MixedPort);

            if (rel is null || string.IsNullOrEmpty(rel.DownloadUrl))
            {
                StatusMessage = "未获取到最新内核下载信息";
                return;
            }

            if (CoreVersion.Contains(rel.TagName.TrimStart('v'), StringComparison.OrdinalIgnoreCase))
            {
                StatusMessage = $"当前已是最新版本 ({rel.TagName})";
                return;
            }

            StatusMessage = $"发现新版本 {rel.TagName}，正在下载并安全替换...";
            var installedPath = await _controller.CoreUpdater.DownloadAndInstallAsync(
                rel,
                _controller.State,
                _controller.IsConnected,
                _controller.State.MixedPort);

            CorePath = installedPath;
            await RefreshCoreVersionAsync();
            StatusMessage = $"内核已更新至 {rel.TagName} ({CoreVersion})";
        }
        catch (Exception ex)
        {
            StatusMessage = $"更新内核失败: {ex.Message}";
        }
        finally
        {
            IsUpdatingCore = false;
        }
    }

    private void SyncAvailableAppUpdate(AppReleaseInfo? release)
    {
        if (release is null)
        {
            HasAvailableAppUpdate = false;
            AvailableAppVersionText = string.Empty;
            return;
        }

        HasAvailableAppUpdate = true;
        AvailableAppVersionText = release.TagName;
        AppUpdateStatusMessage = $"发现新版本 {release.TagName}（可点击右侧「立即更新」或顶部 Update 胶囊一键覆盖安装）";
    }

    [RelayCommand]
    private async Task CheckAppUpdateAsync()
    {
        if (IsCheckingAppUpdate) return;
        IsCheckingAppUpdate = true;
        AppUpdateStatusMessage = "正在从 GitHub Release 检查最新软件版本...";
        try
        {
            var repo = string.IsNullOrWhiteSpace(AppUpdateRepo) ? "lonleo2801/GlintBox" : AppUpdateRepo.Trim();
            if (!string.Equals(_controller.State.AppUpdateRepo, repo, StringComparison.Ordinal))
            {
                _controller.State.AppUpdateRepo = repo;
                _controller.SaveState();
            }

            var result = await _controller.CheckForAppUpdateManuallyAsync();
            if (!result.Success)
            {
                AppUpdateStatusMessage = result.Message;
                return;
            }

            if (result.HasUpdate && result.Release is not null)
            {
                SyncAvailableAppUpdate(result.Release);
                AppUpdateStatusMessage = $"发现新版本 {result.Release.TagName}（当前 {CurrentAppVersion}），点击「立即更新」自动下载并覆盖安装";
            }
            else
            {
                HasAvailableAppUpdate = false;
                AvailableAppVersionText = string.Empty;
                AppUpdateStatusMessage = result.Message;
            }
        }
        finally
        {
            IsCheckingAppUpdate = false;
        }
    }

    [RelayCommand]
    private void OpenAppUpdate()
    {
        if (_controller.AvailableAppUpdate is not null)
        {
            OpenAppUpdateRequested?.Invoke(_controller.AvailableAppUpdate);
        }
    }

    [RelayCommand]
    private async Task RunAutoTestNowAsync()
    {
        if (IsRunningAutoTest) return;
        IsRunningAutoTest = true;
        StatusMessage = "正在执行手动触发的自动节点延迟与未知地区探测...";
        try
        {
            await _controller.RunAutoNodeTestAsync("手动触发");
            StatusMessage = "自动节点检测已完成（结果已同步至节点列表）";
        }
        finally
        {
            IsRunningAutoTest = false;
        }
    }

    public string ExportBackupJson(string? password) => BackupService.ExportBackup(_controller.State, password);

    public string ExportStandardSingBoxJson() => _controller.ConfigGenerator.Generate(_controller.State, new ConfigGenerationOptions
    {
        RuleSetsDirectory = _controller.Store.RuleSetsDirectory,
        CacheDbPath = _controller.Store.CacheDbPath,
        LogLevel = "info"
    });

    public async Task ImportBackupJsonAsync(string json, BackupImportMode mode, string? password)
    {
        var next = BackupService.ImportBackup(json, _controller.State, mode, password);
        _controller.ReplaceState(next);
        await _controller.ReloadIfConnectedAsync();
        LoadFromState();
        StatusMessage = $"已成功{(mode == BackupImportMode.Overwrite ? "覆盖" : "合并")}导入配置备份";
    }

    private static void Dispatch(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess()) action();
        else disp.BeginInvoke(action);
    }
}
