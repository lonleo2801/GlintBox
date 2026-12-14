using System.IO;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using GlintBox.App.Dialogs;
using GlintBox.App.Helpers;
using GlintBox.App.Services;
using GlintBox.App.ViewModels;
using GlintBox.App.Views;
using GlintBox.App.Windows;
using GlintBox.Core.Config;
using GlintBox.Core.Models;
using GlintBox.Core.Runtime;
using GlintBox.Core.Windows;
using Wpf.Ui.Abstractions;

namespace GlintBox.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\GlintBox_SingleInstance_Mutex";
    private const string ShowWindowEventName = @"Local\GlintBox_ShowWindow_Event";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;
    private CancellationTokenSource? _ipcCts;
    private ServiceProvider? _serviceProvider;
    private GlintBoxController? _controller;
    private MainWindow? _mainWindow;
    private bool _isSmokeTest;
    private string? _smokeTempDir;
    private int _cleanedUp;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupSync();

        var autoStartArg = e.Args.FirstOrDefault(a => a.StartsWith("--set-autostart=", StringComparison.OrdinalIgnoreCase));
        if (autoStartArg is not null)
        {
            var enable = autoStartArg.EndsWith("true", StringComparison.OrdinalIgnoreCase);
            var (ok, _) = StartupTaskManager.SetEnabled(enable, exePath: Environment.ProcessPath, startMinimized: true);
            if (ok)
            {
                try
                {
                    var store = new ConfigStore();
                    if (File.Exists(store.StateFilePath))
                    {
                        var st = store.LoadState();
                        st.StartWithWindows = enable;
                        store.SaveState(st);
                    }
                }
                catch
                {
                }
            }
            Shutdown(ok ? 0 : 1);
            return;
        }

        var isSmokeTest = e.Args.Any(a => a.Equals("--smoke-test", StringComparison.OrdinalIgnoreCase));
        var isMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        _isSmokeTest = isSmokeTest;
        if (isSmokeTest)
        {
            _smokeTempDir = Path.Combine(Path.GetTempPath(), $"glintbox_smoke_{Guid.NewGuid():N}");
        }

        if (!isSmokeTest)
        {
            _instanceMutex = new Mutex(true, SingleInstanceMutexName, out var createdNew);
            if (!createdNew)
            {
                try
                {
                    using var evt = EventWaitHandle.OpenExisting(ShowWindowEventName);
                    evt.Set();
                }
                catch
                {
                }
                Shutdown(0);
                return;
            }

            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
            _ipcCts = new CancellationTokenSource();
            StartShowListener(_ipcCts.Token);
        }

        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        var services = new ServiceCollection();
        ConfigureServices(services, _smokeTempDir);
        _serviceProvider = services.BuildServiceProvider();

        _controller = _serviceProvider.GetRequiredService<GlintBoxController>();
        _controller.Initialize(skipHostRecovery: isSmokeTest);
        if (!isSmokeTest && _controller.State.KillSwitch.Enabled)
        {
            await _controller.ApplyKillSwitchPolicyAsync();
        }
        MotionHelper.IsEnabled = _controller.State.EnableAnimations;

        _mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        MainWindow = _mainWindow;

        if (isSmokeTest)
        {
            // Verify fresh AppState has zero preloaded proxies and Claude/KillSwitch defaults disabled
            var fresh = new AppState();
            if (fresh.Nodes.Count != 0 || fresh.Subscriptions.Count != 0 || fresh.RawProfiles.Count != 0)
                throw new InvalidOperationException("Fresh AppState unexpectedly contains proxy links");
            if (fresh.ClaudePreset.Enabled || fresh.ClaudePreset.LinkKillSwitch)
                throw new InvalidOperationException("Fresh AppState unexpectedly enables Claude preset");
            if (fresh.KillSwitch.Enabled || fresh.KillSwitch.ProtectedDomains.Count != 0)
                throw new InvalidOperationException("Fresh AppState unexpectedly enables KillSwitch or prefills domains");
            if (!fresh.DnsOverride.Enabled || !fresh.EnableGlassEffect)
                throw new InvalidOperationException("Fresh AppState expected DNS override and Glass effect enabled");

            static bool IsTranslucentOrTransparent(System.Windows.Media.Brush? brush) => brush switch
            {
                System.Windows.Media.SolidColorBrush sb => sb.Color.A < 255,
                System.Windows.Media.LinearGradientBrush lg => lg.GradientStops.Any(gs => gs.Color.A < 255),
                _ => false
            };

            static string BrushFingerprint(object? resource) => resource switch
            {
                System.Windows.Media.SolidColorBrush sb => sb.Color.ToString(),
                System.Windows.Media.LinearGradientBrush lg => string.Join("->", lg.GradientStops.Select(gs => $"{gs.Offset:F2}:{gs.Color}")),
                System.Windows.Media.Color c => c.ToString(),
                _ => resource?.GetType().Name ?? "NULL"
            };

            string CaptureThemeFingerprint() => string.Join("|", new[]
            {
                "AppCanvasBrush",
                "CardBorderBrush",
                "GlassPillBackgroundBrush",
                "ToggleSwitchFillOn",
                "ControlStrokeColorDefaultBrush",
                "AccentFillColorDefaultBrush"
            }.Select(k => $"{k}={BrushFingerprint(Current.TryFindResource(k))}"));

            static bool HasPureWhiteRgb(System.Windows.Media.Brush? brush) => brush switch
            {
                System.Windows.Media.SolidColorBrush sb => sb.Color.R == 255 && sb.Color.G == 255 && sb.Color.B == 255,
                System.Windows.Media.LinearGradientBrush lg => lg.GradientStops.Any(gs => gs.Color.R == 255 && gs.Color.G == 255 && gs.Color.B == 255),
                _ => false
            };

            // Ensure real Win32 HWND + HwndSource exist without showing UI so CompositionTarget.BackgroundColor is verified
            var smokeHwnd = new System.Windows.Interop.WindowInteropHelper(_mainWindow).EnsureHandle();

            string VerifyThemeAndGlass(AppThemePreference pref, bool expectDark, bool expectGlass)
            {
                ThemeCoordinator.Apply(pref, expectGlass, _mainWindow);
                if (ThemeCoordinator.IsDarkActive != expectDark)
                    throw new InvalidOperationException($"Theme IsDarkActive mismatch: expected {expectDark}");
                if (ThemeCoordinator.IsGlassActive != expectGlass)
                    throw new InvalidOperationException($"Theme IsGlassActive mismatch: expected {expectGlass}");

                var compBg = System.Windows.Interop.HwndSource.FromHwnd(smokeHwnd)?.CompositionTarget?.BackgroundColor;
                if (expectGlass)
                {
                    if (compBg != System.Windows.Media.Colors.Transparent)
                        throw new InvalidOperationException($"Expected Transparent CompositionTarget.BackgroundColor in glass mode, got {compBg}");
                }
                else
                {
                    var expectedCompBg = expectDark
                        ? System.Windows.Media.Color.FromRgb(0x07, 0x0A, 0x13)
                        : System.Windows.Media.Color.FromRgb(0xE2, 0xEA, 0xF5);
                    if (compBg != expectedCompBg)
                        throw new InvalidOperationException($"Expected solid CompositionTarget.BackgroundColor {expectedCompBg}, got {compBg}");
                }

                var canvas = Current.TryFindResource("AppCanvasBrush") as System.Windows.Media.Brush;
                var hostBg = Current.TryFindResource("WindowHostBackgroundBrush") as System.Windows.Media.SolidColorBrush;
                if (expectGlass)
                {
                    if (!IsTranslucentOrTransparent(canvas))
                        throw new InvalidOperationException("Expected translucent AppCanvasBrush in glass mode");
                    if (hostBg?.Color.A != 0)
                        throw new InvalidOperationException("Expected Transparent WindowHostBackgroundBrush in glass mode");
                }
                else
                {
                    var solidCanvas = canvas as System.Windows.Media.SolidColorBrush;
                    var expectedCanvas = expectDark
                        ? System.Windows.Media.Color.FromRgb(0x07, 0x0A, 0x13)
                        : System.Windows.Media.Color.FromRgb(0xE2, 0xEA, 0xF5);
                    if (solidCanvas?.Color != expectedCanvas || hostBg?.Color != expectedCanvas)
                        throw new InvalidOperationException($"Unexpected solid canvas color for Dark={expectDark}: {solidCanvas?.Color}");
                }

                var expectedAccent = expectDark
                    ? System.Windows.Media.Color.FromRgb(0x5B, 0x62, 0xF4)
                    : System.Windows.Media.Color.FromRgb(0x4F, 0x46, 0xE5);
                var toggleOn = Current.TryFindResource("ToggleSwitchFillOn") as System.Windows.Media.SolidColorBrush;
                var accentFill = Current.TryFindResource("AccentFillColorDefaultBrush") as System.Windows.Media.SolidColorBrush;
                if (toggleOn?.Color != expectedAccent || accentFill?.Color != expectedAccent)
                    throw new InvalidOperationException($"Unexpected accent color for Dark={expectDark}: Toggle={toggleOn?.Color}, Accent={accentFill?.Color}");

                if (expectDark)
                {
                    var cardBorder = Current.TryFindResource("CardBorderBrush") as System.Windows.Media.Brush;
                    var glassPillBg = Current.TryFindResource("GlassPillBackgroundBrush") as System.Windows.Media.Brush;
                    if (HasPureWhiteRgb(cardBorder) || HasPureWhiteRgb(glassPillBg))
                        throw new InvalidOperationException("Dark theme unexpectedly contains pure white RGB rim or pill background");
                }

                foreach (var key in new[] { "CardBorderBrush", "HeroConnectedTunGradient", "OverlaySurfaceBrush" })
                {
                    if (Current.TryFindResource(key) is not System.Windows.Media.Brush)
                        throw new InvalidOperationException($"Missing required theme resource brush: {key}");
                }

                return CaptureThemeFingerprint();
            }

            // Verify all 4 combinations and roundtrip switching consistency (Dark <-> Light <-> Dark)
            var fpDarkGlass1 = VerifyThemeAndGlass(AppThemePreference.Dark, expectDark: true, expectGlass: true);
            var fpLightGlass1 = VerifyThemeAndGlass(AppThemePreference.Light, expectDark: false, expectGlass: true);
            var fpDarkGlass2 = VerifyThemeAndGlass(AppThemePreference.Dark, expectDark: true, expectGlass: true);
            var fpLightGlass2 = VerifyThemeAndGlass(AppThemePreference.Light, expectDark: false, expectGlass: true);
            if (!string.Equals(fpDarkGlass1, fpDarkGlass2, StringComparison.Ordinal))
                throw new InvalidOperationException($"Dark+Glass roundtrip mismatch: {fpDarkGlass1} != {fpDarkGlass2}");
            if (!string.Equals(fpLightGlass1, fpLightGlass2, StringComparison.Ordinal))
                throw new InvalidOperationException($"Light+Glass roundtrip mismatch: {fpLightGlass1} != {fpLightGlass2}");

            var fpDarkSolid1 = VerifyThemeAndGlass(AppThemePreference.Dark, expectDark: true, expectGlass: false);
            _ = VerifyThemeAndGlass(AppThemePreference.Light, expectDark: false, expectGlass: false);
            var fpDarkSolid2 = VerifyThemeAndGlass(AppThemePreference.Dark, expectDark: true, expectGlass: false);
            if (!string.Equals(fpDarkSolid1, fpDarkSolid2, StringComparison.Ordinal))
                throw new InvalidOperationException($"Dark+Solid roundtrip mismatch: {fpDarkSolid1} != {fpDarkSolid2}");
            var fpDarkGlassAfterSolid = VerifyThemeAndGlass(AppThemePreference.Dark, expectDark: true, expectGlass: true);
            if (!string.Equals(fpDarkGlass1, fpDarkGlassAfterSolid, StringComparison.Ordinal))
                throw new InvalidOperationException($"Solid -> Glass roundtrip mismatch: {fpDarkGlass1} != {fpDarkGlassAfterSolid}");

            _mainWindow.ApplyThemePreference(_controller.State.ThemePreference);

            var tip = new Controls.HelpTip { TipTitle = "测试标题", TipText = "测试说明内容" };
            if (tip.RenderedTooltipTitle != "测试标题" || tip.RenderedTooltipBody != "测试说明内容")
                throw new InvalidOperationException("HelpTip tooltip content failed to populate");
            if (tip.ToolTip is not System.Windows.Controls.ToolTip tt || tt.Template is null)
                throw new InvalidOperationException("HelpTip ToolTip template failed to initialize");

            foreach (var badgeState in Enum.GetValues<TrayBadgeState>())
            {
                var winIcon = TrayIconGenerator.CreateWindowIcon(badgeState);
                if (winIcon is not System.Windows.Media.Imaging.BitmapSource bs || bs.PixelWidth <= 0)
                    throw new InvalidOperationException($"Window icon resource missing or invalid for {badgeState}");
                using var trayIco = TrayIconGenerator.CreateTrayIcon(badgeState);
                if (trayIco.Width <= 0)
                    throw new InvalidOperationException($"Tray icon failed to render for {badgeState}");
            }

            MotionHelper.IsEnabled = true;
            MotionHelper.IsEnabled = false;
            MotionHelper.IsEnabled = _controller.State.EnableAnimations;

            Type[] pageTypes =
            {
                typeof(DashboardPage),
                typeof(NodesPage),
                typeof(ClaudePresetPage),
                typeof(RoutingPage),
                typeof(DnsPage),
                typeof(KillSwitchPage),
                typeof(RemoteDesktopPage),
                typeof(ConnectionsPage),
                typeof(LogsPage),
                typeof(SettingsPage)
            };

            foreach (var pt in pageTypes)
            {
                var p = _serviceProvider.GetRequiredService(pt);
                if (p is UIElement el)
                {
                    el.Measure(new Size(960, 760));
                    el.Arrange(new Rect(0, 0, 960, 760));
                    el.UpdateLayout();
                    MotionHelper.AnimateEntrance(el);
                }
            }

            // Exercise both Dashboard 0-node onboarding layout and ready/connected layout without mutating saved state
            var dashVm = _serviceProvider.GetRequiredService<DashboardViewModel>();
            if (_serviceProvider.GetRequiredService<DashboardPage>() is DashboardPage dashPage)
            {
                dashVm.HasNodes = false;
                dashPage.UpdateLayout();
                dashVm.HasNodes = true;
                dashPage.UpdateLayout();
                dashVm.RefreshFromState();
            }

            _ = _serviceProvider.GetRequiredService<SpeedOverlayWindow>();

            if (Current.TryFindResource("GlintTrayContextMenuStyle") is not System.Windows.Style ||
                Current.TryFindResource("GlintDataGridEllipsisTextStyle") is not System.Windows.Style ||
                Current.TryFindResource("GlintNavIconBadge") is not System.Windows.Style ||
                Current.TryFindResource("GlintTitleBarGlassPillStyle") is not System.Windows.Style)
            {
                throw new InvalidOperationException("Required UI styles missing in application resources");
            }

            var d1 = new ImportDialog();
            var d2 = new ProcessPickerDialog();
            var d3 = new InputPromptDialog("Test", "Prompt", isPassword: true);
            var d4 = new NodeEditDialog(new NodeProfile { Name = "TestNode", Server = "1.2.3.4", Port = 443 });
            var d5 = new NodeEditDialog(new NodeProfile
            {
                Name = "TestHy2",
                Protocol = NodeProtocol.Hysteria2,
                Server = "1.2.3.4",
                Port = 443,
                UpMbps = 50,
                DownMbps = 200
            });
            d1.Close();
            d2.Close();
            d3.Close();
            d4.Close();
            d5.Close();

            if (_controller.AvailableAppUpdate is null &&
                _mainWindow.UpdateAvailablePill.Visibility != Visibility.Collapsed)
            {
                throw new InvalidOperationException("UpdateAvailablePill must remain Collapsed when no update is available");
            }

            var d6 = new AppUpdateDialog(_controller, new AppReleaseInfo
            {
                TagName = "v9.9.9",
                Version = "9.9.9",
                Name = "Test Release",
                ReleaseNotes = "Smoke test",
                DownloadUrl = "https://example.com/GlintBox-Setup-9.9.9-win-x64.exe"
            });
            d6.Close();

            _mainWindow.PrepareForExit();
            _mainWindow.Close();
            await _controller.ShutdownAsync(skipHostCleanup: true);
            Shutdown(0);
            return;
        }

        if (!isMinimized)
        {
            _mainWindow.Show();
        }
        else
        {
            _ = Dispatcher.BeginInvoke(() => _mainWindow.EnsureTrayCreated());
        }

        if (_controller.State.AutoConnectOnStart && _controller.State.WasConnectedLastSession)
        {
            _ = _controller.ConnectAsync();
        }
        _serviceProvider.GetRequiredService<RemoteDesktopViewModel>().InitializeRuntime();
    }

    private static void ConfigureServices(IServiceCollection services, string? customAppDataDir = null)
    {
        if (!string.IsNullOrWhiteSpace(customAppDataDir))
        {
            services.AddSingleton(_ => new GlintBoxController(new ConfigStore(customAppDataDir)));
        }
        else
        {
            services.AddSingleton<GlintBoxController>();
        }
        services.AddSingleton<INavigationViewPageProvider, ServiceProviderPageProvider>();
        services.AddSingleton<RemoteHostProcessManager>();

        // ViewModels
        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<NodesViewModel>();
        services.AddSingleton<ClaudePresetViewModel>();
        services.AddSingleton<RoutingViewModel>();
        services.AddSingleton<DnsViewModel>();
        services.AddSingleton<KillSwitchViewModel>();
        services.AddSingleton(sp =>
        {
            var hostMgr = sp.GetRequiredService<RemoteHostProcessManager>();
            var remoteDir = string.IsNullOrWhiteSpace(customAppDataDir)
                ? null
                : Path.Combine(customAppDataDir, "remote");
            return new RemoteDesktopViewModel(
                hostMgr,
                remoteDir,
                isSmokeTest: !string.IsNullOrWhiteSpace(customAppDataDir));
        });
        services.AddSingleton<ConnectionsViewModel>();
        services.AddSingleton<LogsViewModel>();
        services.AddSingleton<SettingsViewModel>();

        // Pages & Windows
        services.AddSingleton<DashboardPage>();
        services.AddSingleton<NodesPage>();
        services.AddSingleton<ClaudePresetPage>();
        services.AddSingleton<RoutingPage>();
        services.AddSingleton<DnsPage>();
        services.AddSingleton<KillSwitchPage>();
        services.AddSingleton<RemoteDesktopPage>();
        services.AddSingleton<ConnectionsPage>();
        services.AddSingleton<LogsPage>();
        services.AddSingleton<SettingsPage>();

        services.AddSingleton<SpeedOverlayWindow>();
        services.AddSingleton<MainWindow>();
    }

    private void StartShowListener(CancellationToken ct)
    {
        _ = Task.Run(() =>
        {
            while (!ct.IsCancellationRequested && _showEvent is not null)
            {
                try
                {
                    if (_showEvent.WaitOne(500))
                    {
                        Dispatcher.BeginInvoke(() => _mainWindow?.ShowFromTray());
                    }
                }
                catch
                {
                    break;
                }
            }
        }, ct);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        CleanupSync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupSync();
        base.OnExit(e);
    }

    private void CleanupSync()
    {
        if (Interlocked.Exchange(ref _cleanedUp, 1) == 1) return;

        try
        {
            _ipcCts?.Cancel();
            _showEvent?.Dispose();
            _instanceMutex?.Dispose();
        }
        catch { }

        if (_mainWindow is not null)
        {
            try { _mainWindow.PrepareForExit(); } catch { }
        }
        if (_controller is not null)
        {
            try
            {
                Task.Run(() => _controller.ShutdownAsync(skipHostCleanup: _isSmokeTest)).Wait(TimeSpan.FromSeconds(7));
                _controller.Dispose();
            }
            catch { }
        }
        try { _serviceProvider?.GetService<RemoteHostProcessManager>()?.StopSync(); } catch { }
        try { _serviceProvider?.Dispose(); } catch { }
        if (!string.IsNullOrWhiteSpace(_smokeTempDir) && Directory.Exists(_smokeTempDir))
        {
            try { Directory.Delete(_smokeTempDir, recursive: true); } catch { }
        }
    }
}
