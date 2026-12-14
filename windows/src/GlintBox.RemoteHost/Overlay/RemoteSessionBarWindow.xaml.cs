using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace GlintBox.RemoteHost.Overlay;

public partial class RemoteSessionBarWindow : Window
{
    private const uint WdaExcludeFromCapture = 0x00000011;
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    public event Action? DisconnectRequested;
    public event Action? TogglePrivacyRequested;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    public RemoteSessionBarWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) => RepositionTopCenter();
    }

    public void UpdateInfo(string deviceName, bool privacyActive)
    {
        StatusText.Text = $"正在被「{deviceName}」连接" + (privacyActive ? " · 黑屏隐私中" : "");
        PrivacyBtn.Content = privacyActive ? "恢复屏幕 (Ctrl+Alt+Shift+P)" : "黑屏隐私";
        RepositionTopCenter();
    }

    private void RepositionTopCenter()
    {
        UpdateLayout();
        var work = SystemParameters.WorkArea;
        Left = work.Left + Math.Max(0, (work.Width - ActualWidth) / 2);
        Top = work.Top + 10;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var exStyle = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, exStyle | WsExToolWindow | WsExNoActivate);
        _ = SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
    }

    private void OnDisconnectClick(object sender, RoutedEventArgs e) => DisconnectRequested?.Invoke();
    private void OnTogglePrivacy(object sender, RoutedEventArgs e) => TogglePrivacyRequested?.Invoke();
}
