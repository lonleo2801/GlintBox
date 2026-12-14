using System.ComponentModel;
using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GlintBox.App.Dialogs;
using GlintBox.App.Helpers;
using GlintBox.App.ViewModels;
using GlintBox.App.Views;
using GlintBox.App.Windows;
using GlintBox.Core.Models;
using GlintBox.Core.Runtime;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Controls;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace GlintBox.App;

public partial class MainWindow : FluentWindow
{
    private readonly GlintBoxController _controller;
    private readonly INavigationViewPageProvider _pageProvider;
    private readonly SettingsViewModel _settingsVm;
    private readonly SpeedOverlayWindow _overlayWindow;
    private Icon? _currentTrayIcon;
    private TrayBadgeState? _lastTrayBadge;
    private bool _allowExit;
    private volatile bool _isWindowActivelyVisible = true;
    private DateTimeOffset _lastTrayTooltipUpdateUtc = DateTimeOffset.MinValue;

    private bool IsWindowActivelyVisible => !_allowExit && IsVisible && WindowState != WindowState.Minimized;

    public MainWindow(
        GlintBoxController controller,
        INavigationViewPageProvider pageProvider,
        DashboardViewModel dashboardVm,
        SettingsViewModel settingsVm,
        SpeedOverlayWindow overlayWindow)
    {
        _controller = controller;
        _pageProvider = pageProvider;
        _settingsVm = settingsVm;
        _overlayWindow = overlayWindow;

        InitializeComponent();

        MotionHelper.IsEnabled = _controller.State.EnableAnimations;
        MotionHelper.EnabledChanged += _ => Dispatcher.BeginInvoke(RefreshShellVisuals);

        dashboardVm.FloatingOverlayToggled += SetOverlayVisibility;
        settingsVm.FloatingOverlayRequested += SetOverlayVisibility;
        settingsVm.ThemeChangedRequested += ApplyThemePreference;
        settingsVm.AnimationsToggledRequested += _ => RefreshShellVisuals();
        settingsVm.GlassEffectToggledRequested += _ => ApplyThemePreference(_controller.State.ThemePreference);
        settingsVm.OpenAppUpdateRequested += OpenAppUpdateDialog;

        _overlayWindow.OpenMainRequested += ShowFromTray;
        _overlayWindow.HideOverlayRequested += () =>
        {
            _controller.State.ShowFloatingOverlay = false;
            _controller.SaveState();
            SetOverlayVisibility(false);
        };

        _controller.StateChanged += () => Dispatcher.BeginInvoke(RefreshShellVisuals);
        _controller.ConnectionStateChanged += _ => Dispatcher.BeginInvoke(RefreshShellVisuals);
        _controller.ReconnectStatusChanged += (_, _) => Dispatcher.BeginInvoke(RefreshShellVisuals);
        _controller.AppUpdateAvailableChanged += rel => Dispatcher.BeginInvoke(() => RefreshUpdatePill(rel));
        _controller.TrafficReceived += sample =>
        {
            if (_allowExit) return;
            var active = _isWindowActivelyVisible;
            var now = DateTimeOffset.UtcNow;
            var needTooltip = active || (now - _lastTrayTooltipUpdateUtc).TotalSeconds >= 2;
            if (!active && !needTooltip) return;

            Dispatcher.BeginInvoke(() =>
            {
                if (_allowExit || TrayIcon.IsDisposed) return;
                var speedLine = $"↓ {ByteFormatHelper.FormatSpeed(sample.DownloadBytesPerSec)}  ↑ {ByteFormatHelper.FormatSpeed(sample.UploadBytesPerSec)}";
                if (IsWindowActivelyVisible)
                {
                    SidebarSpeedText.Text = speedLine;
                }
                _lastTrayTooltipUpdateUtc = DateTimeOffset.UtcNow;
                TrayIcon.ToolTipText = _controller.IsConnected
                    ? $"GlintBox (已连接)\n{speedLine}"
                    : "GlintBox - 未连接";
            });
        };

        SourceInitialized += (_, _) => ThemeCoordinator.ApplyBackdropToWindow(this);
        IsVisibleChanged += (_, _) => RefreshSidebarDotVisual();
        base.StateChanged += (_, _) => RefreshSidebarDotVisual();

        Loaded += (_, _) =>
        {
            EnsureTrayCreated();
            ThemeCoordinator.ApplyBackdropToWindow(this);
            RefreshShellVisuals();
        };

        ApplyThemePreference(_controller.State.ThemePreference);
        NavigateToTag("Dashboard", animate: false);
        RefreshShellVisuals();
        RefreshUpdatePill(_controller.AvailableAppUpdate);

        if (_controller.State.ShowFloatingOverlay)
        {
            SetOverlayVisibility(true);
        }
    }

    public void ApplyThemePreference(AppThemePreference pref)
    {
        ThemeCoordinator.Apply(pref, _controller.State.EnableGlassEffect, this);
        UpdateQuickTogglePills();
        RefreshSidebarDotVisual();
    }

    public void NavigateToTag(string tag, bool animate = true)
    {
        UpdateSidebarSelection(tag);
        var pageType = tag switch
        {
            "Nodes" => typeof(NodesPage),
            "Claude" => typeof(ClaudePresetPage),
            "Routing" => typeof(RoutingPage),
            "Dns" => typeof(DnsPage),
            "KillSwitch" => typeof(KillSwitchPage),
            "RemoteDesktop" => typeof(RemoteDesktopPage),
            "Connections" => typeof(ConnectionsPage),
            "Logs" => typeof(LogsPage),
            "Settings" => typeof(SettingsPage),
            _ => typeof(DashboardPage)
        };

        var page = _pageProvider.GetPage(pageType);
        if (page is not null)
        {
            ContentFrame.Navigate(page);
            if (animate && page is UIElement el)
            {
                MotionHelper.AnimateEntrance(el, slideOffsetY: 10, durationMs: 190);
            }
        }
    }

    private void UpdateSidebarSelection(string tag)
    {
        var target = tag switch
        {
            "Nodes" => NavNodes,
            "Claude" => NavClaude,
            "Routing" => NavRouting,
            "Dns" => NavDns,
            "KillSwitch" => NavKillSwitch,
            "RemoteDesktop" => NavRemoteDesktop,
            "Connections" => NavConnections,
            "Logs" => NavLogs,
            "Settings" => NavSettings,
            _ => NavDashboard
        };
        if (target.IsChecked != true)
        {
            target.IsChecked = true;
        }
    }

    private void OnSidebarCardClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        NavigateToTag("Nodes");
    }

    private void OnNavItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string tag })
        {
            NavigateToTag(tag, animate: true);
        }
    }

    private async void OnSidebarQuickConnect(object sender, RoutedEventArgs e)
    {
        SidebarToggleBtn.IsEnabled = false;
        try
        {
            if (_controller.IsConnected)
                await _controller.DisconnectAsync();
            else
                await _controller.ConnectAsync();
        }
        finally
        {
            SidebarToggleBtn.IsEnabled = true;
            RefreshShellVisuals();
        }
    }

    private void OnQuickToggleGlass(object sender, RoutedEventArgs e)
    {
        var next = !_controller.State.EnableGlassEffect;
        _controller.State.EnableGlassEffect = next;
        _settingsVm.EnableGlassEffect = next;
        _controller.SaveState();
        ApplyThemePreference(_controller.State.ThemePreference);
    }

    private void OnQuickToggleMotion(object sender, RoutedEventArgs e)
    {
        var next = !MotionHelper.IsEnabled;
        _controller.State.EnableAnimations = next;
        _settingsVm.EnableAnimations = next;
        MotionHelper.IsEnabled = next;
        _controller.SaveState();
        RefreshShellVisuals();
    }

    private void OnQuickToggleTheme(object sender, RoutedEventArgs e)
    {
        var next = ThemeCoordinator.IsDarkActive ? AppThemePreference.Light : AppThemePreference.Dark;
        _controller.State.ThemePreference = next;
        _settingsVm.SelectedTheme = next;
        _controller.SaveState();
        ApplyThemePreference(next);
    }

    private void RefreshShellVisuals()
    {
        if (_allowExit) return;
        UpdateTrayVisual();
        UpdateQuickTogglePills();
        RefreshSidebarDotVisual();
    }

    private void UpdateQuickTogglePills()
    {
        GlassToggleLabel.Text = _controller.State.EnableGlassEffect ? "玻璃: 开" : "纯色";

        MotionToggleIcon.Symbol = MotionHelper.IsEnabled
            ? Wpf.Ui.Controls.SymbolRegular.Sparkle20
            : Wpf.Ui.Controls.SymbolRegular.Pause20;
        MotionToggleLabel.Text = MotionHelper.IsEnabled ? "动效: 开" : "动效: 关";

        ThemeToggleIcon.Symbol = ThemeCoordinator.IsDarkActive
            ? Wpf.Ui.Controls.SymbolRegular.WeatherMoon20
            : Wpf.Ui.Controls.SymbolRegular.WeatherSunny20;
        ThemeToggleLabel.Text = ThemeCoordinator.IsDarkActive ? "深色" : "浅色";
    }

    private void RefreshSidebarDotVisual()
    {
        var activeVis = IsWindowActivelyVisible;
        _isWindowActivelyVisible = activeVis;

        var s = _controller.State;
        var connected = _controller.IsConnected;

        if (connected)
        {
            SidebarStatusLabel.Text = s.EnableTun ? "TUN 运行中" : "代理运行中";
            SidebarToggleBtn.Content = "断开";
            SidebarToggleBtn.Style = TryFindResource("GlintSecondaryButtonStyle") as Style;

            var color = s.EnableTun ? Color.FromRgb(239, 68, 68) : Color.FromRgb(16, 185, 129);
            var brush = new SolidColorBrush(color);
            SidebarStatusDot.Fill = brush;
            SidebarPulseHalo.Fill = brush;
            MotionHelper.SetPulse(SidebarPulseHalo, activeVis);
        }
        else
        {
            SidebarStatusLabel.Text = _controller.KillSwitch.IsActive ? "断网保护中" : "未连接";
            SidebarToggleBtn.Content = "连接";
            SidebarToggleBtn.Style = TryFindResource("GlintPrimaryButtonStyle") as Style;
            SidebarSpeedText.Text = "↓ 0 B/s   ↑ 0 B/s";

            var color = _controller.KillSwitch.IsActive
                ? Color.FromRgb(244, 63, 94)
                : Color.FromRgb(148, 163, 184);
            SidebarStatusDot.Fill = new SolidColorBrush(color);
            MotionHelper.SetPulse(SidebarPulseHalo, false);
        }

        if (s.ProfileMode == ConfigProfileMode.RawJson)
        {
            SidebarNodeName.Text = s.RawProfiles.FirstOrDefault(r => r.Id == s.ActiveRawProfileId)?.Name ?? "原始 JSON 档案";
        }
        else
        {
            SidebarNodeName.Text = s.Nodes.FirstOrDefault(n => n.Id == s.ActiveNodeId)?.Name ?? "尚未选择节点";
        }
    }

    public void EnsureTrayCreated()
    {
        if (TrayIcon.IsCreated) return;
        try
        {
            TrayIcon.ForceCreate(false);
        }
        catch (Exception ex)
        {
            _controller.AddLog(new LogEntryItem
            {
                Level = GlintLogLevel.Warn,
                Source = "Tray",
                Message = $"托盘图标初始化延迟或跳过: {ex.Message}"
            });
        }
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    public void PrepareForExit()
    {
        if (_allowExit) return;
        _allowExit = true;
        _isWindowActivelyVisible = false;
        MotionHelper.SetPulse(SidebarPulseHalo, false);
        try { _overlayWindow.Close(); } catch { }
        try
        {
            TrayIcon.Dispose();
            _currentTrayIcon?.Dispose();
        }
        catch { }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowExit)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void SetOverlayVisibility(bool visible)
    {
        if (visible)
        {
            if (!_overlayWindow.IsVisible) _overlayWindow.Show();
        }
        else
        {
            if (_overlayWindow.IsVisible) _overlayWindow.Hide();
        }
    }

    private void UpdateTrayVisual()
    {
        if (_allowExit) return;

        var badge = TrayBadgeState.Disconnected;
        if (_controller.KillSwitch.IsActive && !_controller.IsConnected)
        {
            badge = TrayBadgeState.KillSwitchBlocked;
        }
        else if (_controller.ReconnectStatus == ReconnectStatus.Reconnecting)
        {
            badge = TrayBadgeState.Reconnecting;
        }
        else if (_controller.IsConnected)
        {
            badge = _controller.State.EnableTun ? TrayBadgeState.TunConnected : TrayBadgeState.Connected;
        }

        if (_lastTrayBadge == badge && _currentTrayIcon is not null)
        {
            return;
        }
        _lastTrayBadge = badge;

        var windowLogo = TrayIconGenerator.CreateWindowIcon(badge);
        Icon = windowLogo;
        SidebarBrandLogo.Source = windowLogo;

        var nextIcon = TrayIconGenerator.CreateTrayIcon(badge);
        var prev = _currentTrayIcon;
        _currentTrayIcon = nextIcon;
        if (!TrayIcon.IsDisposed)
        {
            try
            {
                TrayIcon.Icon = nextIcon;
                if (!_controller.IsConnected)
                {
                    TrayIcon.ToolTipText = _controller.KillSwitch.IsActive
                        ? "GlintBox - 未连接 (断网保护阻断中)"
                        : "GlintBox - 未连接";
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }
        prev?.Dispose();
    }

    private void OnTrayDoubleClick(object sender, RoutedEventArgs e) => ShowFromTray();
    private void OnTrayShowWindow(object sender, RoutedEventArgs e) => ShowFromTray();

    private void OnTrayMenuOpened(object sender, RoutedEventArgs e)
    {
        var s = _controller.State;
        TrayConnectItem.Header = _controller.IsConnected ? "断开连接" : "立即连接";
        TraySysProxyItem.IsChecked = s.EnableSystemProxy;
        TrayTunItem.IsChecked = s.EnableTun;
        TrayModeRuleItem.IsChecked = s.RoutingMode == RoutingMode.Rule;
        TrayModeGlobalItem.IsChecked = s.RoutingMode == RoutingMode.Global;
        TrayModeDirectItem.IsChecked = s.RoutingMode == RoutingMode.Direct;
        TrayClaudeItem.IsChecked = s.ClaudePreset.Enabled;
        TrayKillSwitchItem.IsChecked = s.KillSwitch.Enabled;
        TrayOverlayItem.IsChecked = s.ShowFloatingOverlay;

        TrayNodesMenu.Items.Clear();
        var topNodes = s.Nodes
            .OrderByDescending(n => n.Id == s.ActiveNodeId)
            .ThenByDescending(n => n.IsStarred)
            .Take(15)
            .ToList();

        if (topNodes.Count == 0)
        {
            TrayNodesMenu.Items.Add(new System.Windows.Controls.MenuItem { Header = "(暂无节点)", IsEnabled = false });
        }
        else
        {
            foreach (var node in topNodes)
            {
                var mi = new System.Windows.Controls.MenuItem
                {
                    Header = $"{(node.IsStarred ? "★ " : "")}{node.Name}",
                    IsCheckable = true,
                    IsChecked = node.Id == s.ActiveNodeId
                };
                mi.Click += async (_, _) => await _controller.SwitchActiveNodeAsync(node.Id);
                TrayNodesMenu.Items.Add(mi);
            }
        }
    }

    private async void OnTrayToggleConnect(object sender, RoutedEventArgs e)
    {
        if (_controller.IsConnected)
            await _controller.DisconnectAsync();
        else
            await _controller.ConnectAsync();
    }

    private async void OnTrayToggleSysProxy(object sender, RoutedEventArgs e) =>
        await _controller.ToggleSystemProxyAsync(!_controller.State.EnableSystemProxy);

    private async void OnTrayToggleTun(object sender, RoutedEventArgs e) =>
        await _controller.ToggleTunAsync(!_controller.State.EnableTun);

    private async void OnTrayModeRule(object sender, RoutedEventArgs e) =>
        await _controller.SwitchRoutingModeAsync(RoutingMode.Rule);

    private async void OnTrayModeGlobal(object sender, RoutedEventArgs e) =>
        await _controller.SwitchRoutingModeAsync(RoutingMode.Global);

    private async void OnTrayModeDirect(object sender, RoutedEventArgs e) =>
        await _controller.SwitchRoutingModeAsync(RoutingMode.Direct);

    private async void OnTrayToggleClaude(object sender, RoutedEventArgs e)
    {
        _controller.State.ClaudePreset.Enabled = !_controller.State.ClaudePreset.Enabled;
        await _controller.ReloadIfConnectedAsync();
    }

    private async void OnTrayToggleKillSwitch(object sender, RoutedEventArgs e)
    {
        _controller.State.KillSwitch.Enabled = !_controller.State.KillSwitch.Enabled;
        _controller.SaveState();
        await _controller.ApplyKillSwitchPolicyAsync();
    }

    private void OnTrayToggleOverlay(object sender, RoutedEventArgs e)
    {
        _controller.State.ShowFloatingOverlay = !_controller.State.ShowFloatingOverlay;
        _controller.SaveState();
        SetOverlayVisibility(_controller.State.ShowFloatingOverlay);
    }

    private void RefreshUpdatePill(AppReleaseInfo? release)
    {
        if (_allowExit) return;
        if (release is null)
        {
            UpdateAvailablePill.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateAvailableLabel.Text = $"Update {release.TagName}";
        UpdateAvailablePill.ToolTip = $"发现 GlintBox 新版本 {release.TagName}（当前 v{AppUpdaterService.GetCurrentAppVersion()}），点击查看详情并自动更新";
        UpdateAvailablePill.Visibility = Visibility.Visible;
    }

    private void OnOpenUpdatePill(object sender, RoutedEventArgs e)
    {
        OpenAppUpdateDialog(_controller.AvailableAppUpdate);
    }

    private async void OpenAppUpdateDialog(AppReleaseInfo? release)
    {
        release ??= _controller.AvailableAppUpdate;
        if (release is null) return;

        ShowFromTray();

        var dialog = new AppUpdateDialog(_controller, release)
        {
            Owner = this
        };

        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.DownloadedInstallerPath))
        {
            return;
        }

        try
        {
            AppUpdaterService.LaunchInstallerForAutoUpdate(dialog.DownloadedInstallerPath);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                this,
                $"启动自动更新安装程序失败：{ex.Message}",
                "GlintBox 自动更新",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
            return;
        }

        PrepareForExit();
        await Task.Run(() => _controller.ShutdownAsync());
        Application.Current.Shutdown();
    }

    private async void OnTrayQuit(object sender, RoutedEventArgs e)
    {
        PrepareForExit();
        await Task.Run(() => _controller.ShutdownAsync());
        Application.Current.Shutdown();
    }
}
