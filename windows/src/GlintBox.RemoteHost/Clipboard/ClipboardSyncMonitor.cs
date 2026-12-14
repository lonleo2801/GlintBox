using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using GlintBox.Remote.Core.Protocol;

namespace GlintBox.RemoteHost.Clipboard;

public sealed class ClipboardSyncMonitor : IDisposable
{
    private const int WmClipboardUpdate = 0x031D;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    private readonly Dispatcher _dispatcher;
    private HwndSource? _hwndSource;
    private string? _lastAppliedHash;
    private DateTimeOffset _lastAppliedUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public bool Enabled { get; set; } = true;
    public event Action<string, string>? LocalClipboardChanged;

    public ClipboardSyncMonitor(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        if (_dispatcher.CheckAccess()) InitWindow();
        else _dispatcher.Invoke(InitWindow);
    }

    private void InitWindow()
    {
        var p = new HwndSourceParameters("GlintBoxRemoteClipboard")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _hwndSource = new HwndSource(p);
        _hwndSource.AddHook(WndProc);
        _ = AddClipboardFormatListener(_hwndSource.Handle);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmClipboardUpdate && Enabled && !_disposed)
        {
            try
            {
                if (System.Windows.Clipboard.ContainsText())
                {
                    var text = System.Windows.Clipboard.GetText();
                    if (!string.IsNullOrEmpty(text))
                    {
                        var bytes = Encoding.UTF8.GetBytes(text);
                        if (bytes.Length <= RemoteFrameProtocol.MaxClipboardBytes)
                        {
                            var hash = Convert.ToHexString(SHA256.HashData(bytes));
                            if (string.Equals(hash, _lastAppliedHash, StringComparison.OrdinalIgnoreCase) &&
                                (DateTimeOffset.UtcNow - _lastAppliedUtc).TotalMilliseconds < 1500)
                            {
                                return IntPtr.Zero;
                            }
                            _lastAppliedHash = hash;
                            _lastAppliedUtc = DateTimeOffset.UtcNow;
                            LocalClipboardChanged?.Invoke(text, hash);
                        }
                    }
                }
            }
            catch
            {
            }
        }
        return IntPtr.Zero;
    }

    public void ApplyRemoteClipboardText(string text)
    {
        if (!Enabled || _disposed || string.IsNullOrEmpty(text)) return;
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > RemoteFrameProtocol.MaxClipboardBytes) return;

        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        _dispatcher.BeginInvoke(() =>
        {
            try
            {
                _lastAppliedHash = hash;
                _lastAppliedUtc = DateTimeOffset.UtcNow;
                System.Windows.Clipboard.SetText(text);
            }
            catch
            {
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            {
                _dispatcher.Invoke(() =>
                {
                    if (_hwndSource is not null)
                    {
                        _ = RemoveClipboardFormatListener(_hwndSource.Handle);
                        _hwndSource.RemoveHook(WndProc);
                        _hwndSource.Dispose();
                        _hwndSource = null;
                    }
                });
            }
        }
        catch
        {
        }
    }
}
