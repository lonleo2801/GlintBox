using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace GlintBox.RemoteHost.Privacy;

public partial class PrivacyCurtainWindow : Window
{
    private const uint WdaExcludeFromCapture = 0x00000011;
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExTopMost = 0x00000008;

    private const int HotkeyIdEmergencyExit = 0x4742; // "GB"
    private const uint ModControl = 0x0002;
    private const uint ModAlt = 0x0001;
    private const uint ModShift = 0x0004;
    private const uint VkP = 0x50;
    private const int WmHotkey = 0x0312;

    private HwndSource? _hwndSource;
    private bool _hotkeyRegistered;

    public event Action? EmergencyExitTriggered;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public PrivacyCurtainWindow()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
    }

    public void UpdateBoundsToVirtualScreen()
    {
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = Math.Max(800, SystemParameters.VirtualScreenWidth);
        Height = Math.Max(600, SystemParameters.VirtualScreenHeight);
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var exStyle = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, exStyle | WsExTransparent | WsExToolWindow | WsExNoActivate | WsExTopMost);

        // Exclude black curtain from WGC screen capture so remote phone sees actual desktop
        _ = SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);
        _hotkeyRegistered = RegisterHotKey(hwnd, HotkeyIdEmergencyExit, ModControl | ModAlt | ModShift, VkP);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyIdEmergencyExit)
        {
            handled = true;
            EmergencyExitTriggered?.Invoke();
        }
        return IntPtr.Zero;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_hwndSource is not null)
        {
            if (_hotkeyRegistered)
            {
                _ = UnregisterHotKey(_hwndSource.Handle, HotkeyIdEmergencyExit);
                _hotkeyRegistered = false;
            }
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }
}
