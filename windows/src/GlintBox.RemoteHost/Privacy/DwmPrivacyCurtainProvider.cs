using System.Windows.Threading;

namespace GlintBox.RemoteHost.Privacy;

public sealed class DwmPrivacyCurtainProvider : IPrivacyCurtainProvider
{
    private readonly Dispatcher _dispatcher;
    private PrivacyCurtainWindow? _window;
    private bool _isActive;

    public bool IsActive => _isActive;
    public event Action<bool>? StateChanged;

    public DwmPrivacyCurtainProvider(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public void SetEnabled(bool enabled)
    {
        if (_dispatcher.CheckAccess())
        {
            ApplyOnUiThread(enabled);
        }
        else
        {
            _dispatcher.Invoke(() => ApplyOnUiThread(enabled));
        }
    }

    private void ApplyOnUiThread(bool enabled)
    {
        if (enabled)
        {
            if (_window is null)
            {
                _window = new PrivacyCurtainWindow();
                _window.EmergencyExitTriggered += () => ApplyOnUiThread(false);
            }
            _window.UpdateBoundsToVirtualScreen();
            if (!_window.IsVisible)
            {
                _window.Show();
            }
            if (!_isActive)
            {
                _isActive = true;
                StateChanged?.Invoke(true);
            }
        }
        else
        {
            if (_window is not null)
            {
                try { _window.Close(); } catch { }
                _window = null;
            }
            if (_isActive)
            {
                _isActive = false;
                StateChanged?.Invoke(false);
            }
        }
    }

    public void Dispose()
    {
        try
        {
            if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
            SetEnabled(false);
        }
        catch
        {
        }
    }
}
