using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using GlintBox.App.Helpers;
using GlintBox.Core.Runtime;

namespace GlintBox.App.Windows;

public partial class SpeedOverlayWindow : Window
{
    private readonly GlintBoxController _controller;
    private volatile bool _isOverlayVisible;

    public event Action? OpenMainRequested;
    public event Action? HideOverlayRequested;

    public SpeedOverlayWindow(GlintBoxController controller)
    {
        _controller = controller;
        InitializeComponent();

        Left = _controller.State.OverlayLeft;
        Top = _controller.State.OverlayTop;

        IsVisibleChanged += (_, _) =>
        {
            _isOverlayVisible = IsVisible;
            UpdateDot(_controller.IsConnected);
        };

        _controller.TrafficReceived += sample =>
        {
            if (!_isOverlayVisible) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (!IsVisible) return;
                DownloadSpeedText.Text = ByteFormatHelper.FormatSpeed(sample.DownloadBytesPerSec);
                UploadSpeedText.Text = ByteFormatHelper.FormatSpeed(sample.UploadBytesPerSec);
            });
        };

        _controller.ConnectionStateChanged += connected =>
        {
            Dispatcher.BeginInvoke(() => UpdateDot(connected));
        };

        _controller.StateChanged += () =>
        {
            Dispatcher.BeginInvoke(() => UpdateDot(_controller.IsConnected));
        };

        MotionHelper.EnabledChanged += _ => Dispatcher.BeginInvoke(() => UpdateDot(_controller.IsConnected));
        _isOverlayVisible = IsVisible;
        UpdateDot(_controller.IsConnected);
    }

    private void UpdateDot(bool connected)
    {
        var color = connected
            ? (_controller.State.EnableTun ? Color.FromRgb(239, 68, 68) : Color.FromRgb(16, 185, 129))
            : Color.FromRgb(148, 163, 184);

        var brush = new SolidColorBrush(color);
        StatusDot.Fill = brush;
        OverlayPulseHalo.Fill = brush;
        MotionHelper.SetPulse(OverlayPulseHalo, connected && IsVisible);
        if (!connected)
        {
            DownloadSpeedText.Text = "0 B/s";
            UploadSpeedText.Text = "0 B/s";
        }
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
            _controller.State.OverlayLeft = Left;
            _controller.State.OverlayTop = Top;
            _controller.SaveState();
        }
    }

    private void OnOpenMain(object sender, RoutedEventArgs e) => OpenMainRequested?.Invoke();
    private void OnHideOverlay(object sender, RoutedEventArgs e) => HideOverlayRequested?.Invoke();
}
