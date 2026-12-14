using System.Runtime.InteropServices;

namespace GlintBox.RemoteHost.SystemSupport;

public sealed class KeepAwakeGuard : IDisposable
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    private bool _active;

    public bool IsActive => _active;

    public void SetEnabled(bool enabled)
    {
        _active = enabled;
        if (enabled)
        {
            _ = SetThreadExecutionState(EsContinuous | EsSystemRequired | EsDisplayRequired);
        }
        else
        {
            _ = SetThreadExecutionState(EsContinuous);
        }
    }

    public void Dispose()
    {
        SetEnabled(false);
    }
}
