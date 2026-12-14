using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GlintBox.Remote.Client.Input;
using GlintBox.Remote.Client.Session;
using GlintBox.Remote.Core.Models;
using GlintBox.Remote.Core.Security;

namespace GlintBox.Remote.Client.Views;

public partial class RemoteViewerWindow : Window
{
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkEscape = 0x1B;

    private readonly WindowsRemoteClientSession _session;
    private readonly DispatcherTimer _hudHideTimer;

    private ScopedKeyboardHook? _keyboardHook;
    private WriteableBitmap? _bitmap;
    private byte[]? _latestBgra;
    private byte[]? _blitBgra;
    private int _latestWidth;
    private int _latestHeight;
    private readonly object _frameLock = new();
    private int _blitScheduled;

    private bool _isFullscreen;
    private WindowStyle _savedStyle;
    private ResizeMode _savedResize;
    private WindowState _savedState;
    private bool _dropdownOpen;
    private bool _updatingTargetCombo;
    private bool _hookEnabled;
    private double _lastSentNormX = -1;
    private double _lastSentNormY = -1;

    public WindowsRemoteClientSession Session => _session;

    public RemoteViewerWindow(RemoteIdentityStore localIdentity)
    {
        InitializeComponent();

        _session = new WindowsRemoteClientSession(Dispatcher, localIdentity);
        _session.SnapshotChanged += OnSnapshotChanged;
        _session.VideoFrameReady += OnVideoFrameReady;

        _hudHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2600) };
        _hudHideTimer.Tick += (_, _) =>
        {
            if (!_dropdownOpen && !HudBar.IsMouseOver)
            {
                HudBar.Visibility = Visibility.Collapsed;
                _hudHideTimer.Stop();
            }
        };

        Loaded += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            _keyboardHook = new ScopedKeyboardHook(hwnd)
            {
                SystemKeyIntercepted = (vk, isDown) =>
                {
                    if (_session.CurrentSnapshot.State != RemoteClientConnectionState.Connected) return false;
                    _session.SendKey(vk, isDown);
                    return true;
                }
            };
            _keyboardHook.EmergencyReleaseTriggered += () => Dispatcher.BeginInvoke(ReleaseHookAndFullscreen);
            QualityCombo.SelectedIndex = 2; // 1080p 30fps default selector display
            Keyboard.Focus(RootGrid);
            ShowHudTemporarily();
        };
    }

    public void ConnectWithPairingOffer(RemotePairingOffer offer)
    {
        Title = $"GlintBox 远控 - {offer.HostName}";
        _session.ConnectWithPairingOffer(offer);
    }

    public void ConnectToPairedHost(PairedRemoteHost host, IReadOnlyList<string>? preferredIps = null)
    {
        Title = $"GlintBox 远控 - {host.HostName}";
        _session.ConnectToPairedHost(host, preferredIps);
    }

    private void OnSnapshotChanged(RemoteViewerSnapshot s)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var hostTitle = string.IsNullOrWhiteSpace(s.HostName) ? "Windows 电脑" : s.HostName;
            var pathLabel = !string.IsNullOrWhiteSpace(s.TransportPath) ? s.TransportPath : s.ConnectedIp;
            HudHostTitle.Text = string.IsNullOrWhiteSpace(pathLabel) ? hostTitle : $"{hostTitle} · {pathLabel}";
            HudMetricsText.Text = s.State == RemoteClientConnectionState.Connected
                ? $"{s.VideoWidth}×{s.VideoHeight} · {s.Fps} FPS · RTT {s.RttMs} ms"
                : (s.Notice ?? "未连接");

            PrivacyBtn.Content = s.PrivacyCurtainActive ? "隐私黑屏: 开" : "隐私黑屏";
            MuteBtn.Content = s.AudioMuted ? "已静音" : "声音开";

            if (!string.IsNullOrWhiteSpace(s.Notice) && s.State == RemoteClientConnectionState.Connected)
            {
                NoticeBannerText.Text = s.Notice;
                NoticeBanner.Visibility = Visibility.Visible;
            }
            else if (s.DesktopLockedOrSecure)
            {
                NoticeBannerText.Text = "对方电脑当前处于锁屏或 UAC 安全桌面";
                NoticeBanner.Visibility = Visibility.Visible;
            }
            else
            {
                NoticeBanner.Visibility = Visibility.Collapsed;
            }

            if (s.Targets.Count > 0)
            {
                _updatingTargetCombo = true;
                try
                {
                    TargetCombo.ItemsSource = s.Targets;
                    TargetCombo.SelectedItem = s.Targets.FirstOrDefault(t => string.Equals(t.Id, s.ActiveTargetId, StringComparison.OrdinalIgnoreCase))
                        ?? s.Targets.FirstOrDefault();
                }
                finally
                {
                    _updatingTargetCombo = false;
                }
            }

            switch (s.State)
            {
                case RemoteClientConnectionState.Connecting:
                    OverlayTitle.Text = $"正在连接 {s.HostName}...";
                    OverlayDetail.Text = s.Notice ?? "正在建立加密远控隧道...";
                    StateOverlay.Visibility = Visibility.Visible;
                    break;

                case RemoteClientConnectionState.Connected:
                    StateOverlay.Visibility = Visibility.Collapsed;
                    ShowHudTemporarily();
                    break;

                case RemoteClientConnectionState.Error:
                    ReleaseHookAndFullscreen();
                    OverlayTitle.Text = "远程连接已断开";
                    OverlayDetail.Text = s.ErrorMessage ?? "与对方电脑的连接已中断";
                    StateOverlay.Visibility = Visibility.Visible;
                    break;

                case RemoteClientConnectionState.Idle:
                    ReleaseHookAndFullscreen();
                    break;
            }
        });
    }

    private void OnVideoFrameReady(byte[] bgra, int width, int height)
    {
        lock (_frameLock)
        {
            if (_latestBgra is null || _latestBgra.Length != bgra.Length)
            {
                _latestBgra = new byte[bgra.Length];
            }
            Buffer.BlockCopy(bgra, 0, _latestBgra, 0, bgra.Length);
            _latestWidth = width;
            _latestHeight = height;
        }

        if (Interlocked.CompareExchange(ref _blitScheduled, 1, 0) == 0)
        {
            _ = Dispatcher.BeginInvoke(BlitLatestFrame, DispatcherPriority.Render);
        }
    }

    private void BlitLatestFrame()
    {
        Interlocked.Exchange(ref _blitScheduled, 0);

        byte[]? bgra;
        int w, h;
        lock (_frameLock)
        {
            if (_latestBgra is null || _latestWidth <= 0 || _latestHeight <= 0) return;
            bgra = _latestBgra;
            _latestBgra = _blitBgra;
            _blitBgra = bgra;
            w = _latestWidth;
            h = _latestHeight;
        }

        if (bgra is null || bgra.Length < w * h * 4) return;

        if (_bitmap is null || _bitmap.PixelWidth != w || _bitmap.PixelHeight != h)
        {
            _bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
            VideoImage.Source = _bitmap;
        }

        _bitmap.Lock();
        try
        {
            var stride = w * 4;
            var rect = new Int32Rect(0, 0, w, h);
            _bitmap.WritePixels(rect, bgra, stride, 0);
        }
        finally
        {
            _bitmap.Unlock();
        }
    }

    private bool TryComputeNormalizedVideoPoint(MouseEventArgs e, out double normX, out double normY)
    {
        var w = VideoImage.ActualWidth;
        var h = VideoImage.ActualHeight;
        if (w <= 1 || h <= 1)
        {
            normX = 0.5;
            normY = 0.5;
            return false;
        }
        var pt = e.GetPosition(VideoImage);
        normX = Math.Clamp(pt.X / w, 0.0, 1.0);
        normY = Math.Clamp(pt.Y / h, 0.0, 1.0);
        return true;
    }

    private void OnVideoMouseMove(object sender, MouseEventArgs e)
    {
        if (_session.CurrentSnapshot.State != RemoteClientConnectionState.Connected) return;
        if (!TryComputeNormalizedVideoPoint(e, out var nx, out var ny)) return;
        if (Math.Abs(nx - _lastSentNormX) < 0.0002 && Math.Abs(ny - _lastSentNormY) < 0.0002) return;
        _lastSentNormX = nx;
        _lastSentNormY = ny;
        _session.SendMouseAbs(nx, ny);
    }

    private void OnVideoMouseDown(object sender, MouseButtonEventArgs e)
    {
        Keyboard.Focus(RootGrid);
        if (_session.CurrentSnapshot.State != RemoteClientConnectionState.Connected) return;

        if (TryComputeNormalizedVideoPoint(e, out var nx, out var ny))
        {
            _session.SendMouseAbs(nx, ny);
        }

        var btn = e.ChangedButton switch
        {
            MouseButton.Left => 0,
            MouseButton.Right => 1,
            MouseButton.Middle => 2,
            _ => -1
        };
        if (btn >= 0)
        {
            VideoStage.CaptureMouse();
            _session.SendMouseButton("down", btn);
            e.Handled = true;
        }
    }

    private void OnVideoMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (VideoStage.IsMouseCaptured) VideoStage.ReleaseMouseCapture();
        if (_session.CurrentSnapshot.State != RemoteClientConnectionState.Connected) return;

        if (TryComputeNormalizedVideoPoint(e, out var nx, out var ny))
        {
            _session.SendMouseAbs(nx, ny);
        }

        var btn = e.ChangedButton switch
        {
            MouseButton.Left => 0,
            MouseButton.Right => 1,
            MouseButton.Middle => 2,
            _ => -1
        };
        if (btn >= 0)
        {
            _session.SendMouseButton("up", btn);
            e.Handled = true;
        }
    }

    private void OnVideoMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_session.CurrentSnapshot.State != RemoteClientConnectionState.Connected) return;
        _session.SendMouseWheel(e.Delta);
        e.Handled = true;
    }

    private void OnVideoLostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_session.CurrentSnapshot.State == RemoteClientConnectionState.Connected)
        {
            _session.SendMouseButton("up", 0);
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_dropdownOpen) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.F11 && !_hookEnabled)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (_session.CurrentSnapshot.State != RemoteClientConnectionState.Connected) return;
        if (key == Key.ImeProcessed || key == Key.DeadCharProcessed) return;

        var vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk is >= 1 and <= 254)
        {
            _session.SendKey(vk, isDown: true);
            e.Handled = true;
        }
    }

    private void OnWindowPreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_dropdownOpen) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.F11 && !_hookEnabled)
        {
            e.Handled = true;
            return;
        }
        if (_session.CurrentSnapshot.State != RemoteClientConnectionState.Connected) return;
        if (key == Key.ImeProcessed || key == Key.DeadCharProcessed) return;

        var vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk is >= 1 and <= 254)
        {
            _session.SendKey(vk, isDown: false);
            e.Handled = true;
        }
    }

    private void OnTargetSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingTargetCombo) return;
        if (TargetCombo.SelectedItem is DisplayTargetInfo info)
        {
            _session.SelectTarget(info.Id);
        }
    }

    private void OnQualitySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_session.CurrentSnapshot.State != RemoteClientConnectionState.Connected) return;
        if (QualityCombo.SelectedItem is ComboBoxItem { Tag: string raw })
        {
            var parts = raw.Split('|');
            if (parts.Length == 3 &&
                int.TryParse(parts[0], out var w) &&
                int.TryParse(parts[1], out var fps) &&
                int.TryParse(parts[2], out var br))
            {
                _session.SetQuality(w, fps, br);
            }
        }
    }

    private void OnTogglePrivacyClick(object sender, RoutedEventArgs e) =>
        _session.SetPrivacyCurtain(!_session.CurrentSnapshot.PrivacyCurtainActive);

    private void OnToggleMuteClick(object sender, RoutedEventArgs e) =>
        _session.SetAudioMuted(!_session.CurrentSnapshot.AudioMuted);

    private void OnToggleSystemKeysClick(object sender, RoutedEventArgs e)
    {
        _hookEnabled = !_hookEnabled;
        _keyboardHook?.SetEnabled(_hookEnabled);
        SystemKeysBtn.Content = _hookEnabled ? "系统键透传: 开" : "系统键透传: 关";
    }

    private void OnSendCtrlShiftEscClick(object sender, RoutedEventArgs e)
    {
        _session.SendKeyCombo(VkEscape, VkControl, VkShift);
        Keyboard.Focus(RootGrid);
    }

    private void OnToggleFullscreenClick(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (!_isFullscreen)
        {
            _savedStyle = WindowStyle;
            _savedResize = ResizeMode;
            _savedState = WindowState;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
            FullscreenBtn.Content = "退出全屏";
        }
        else
        {
            WindowStyle = _savedStyle == WindowStyle.None ? WindowStyle.SingleBorderWindow : _savedStyle;
            ResizeMode = _savedResize == ResizeMode.NoResize ? ResizeMode.CanResize : _savedResize;
            WindowState = _savedState == WindowState.Minimized ? WindowState.Normal : _savedState;
            _isFullscreen = false;
            FullscreenBtn.Content = "全屏 (F11)";
        }
        ShowHudTemporarily();
    }

    private void ReleaseHookAndFullscreen()
    {
        if (_hookEnabled)
        {
            _hookEnabled = false;
            _keyboardHook?.SetEnabled(false);
            SystemKeysBtn.Content = "系统键透传: 关";
        }
        if (_isFullscreen)
        {
            ToggleFullscreen();
        }
    }

    private void OnHudHotzoneMouseEnter(object sender, MouseEventArgs e) => ShowHudTemporarily();
    private void OnHudBarMouseEnter(object sender, MouseEventArgs e) => _hudHideTimer.Stop();
    private void OnHudBarMouseLeave(object sender, MouseEventArgs e) => RestartHudHideTimer();
    private void OnHudDropdownOpened(object? sender, EventArgs e) { _dropdownOpen = true; _hudHideTimer.Stop(); }
    private void OnHudDropdownClosed(object? sender, EventArgs e) { _dropdownOpen = false; RestartHudHideTimer(); }

    private void ShowHudTemporarily()
    {
        HudBar.Visibility = Visibility.Visible;
        RestartHudHideTimer();
    }

    private void RestartHudHideTimer()
    {
        _hudHideTimer.Stop();
        if (_session.CurrentSnapshot.State == RemoteClientConnectionState.Connected && !_dropdownOpen)
        {
            _hudHideTimer.Start();
        }
    }

    private void OnWindowActivated(object? sender, EventArgs e) => Keyboard.Focus(RootGrid);

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_session.CurrentSnapshot.State == RemoteClientConnectionState.Connected)
        {
            _session.SendReleaseAll();
        }
    }

    private void OnDisconnectClick(object sender, RoutedEventArgs e)
    {
        _session.Disconnect();
        Close();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        _hudHideTimer.Stop();
        _keyboardHook?.Dispose();
        _session.Dispose();
    }
}
