using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GlintBox.Remote.Client.Input;

public sealed class ScopedKeyboardHook : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;

    private const int VkTab = 0x09;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12; // Alt
    private const int VkShift = 0x10;
    private const int VkEscape = 0x1B;
    private const int VkSnapshot = 0x2C;
    private const int VkQ = 0x51;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private readonly IntPtr _targetHwnd;
    private readonly LowLevelKeyboardProc _hookDelegate;
    private IntPtr _hookHandle;
    private bool _enabled;
    private bool _disposed;

    public bool IsEnabled => _enabled && _hookHandle != IntPtr.Zero;
    public Func<int, bool, bool>? SystemKeyIntercepted { get; set; }
    public event Action? EmergencyReleaseTriggered;

    public ScopedKeyboardHook(IntPtr targetHwnd)
    {
        _targetHwnd = targetHwnd;
        _hookDelegate = HookCallback;
    }

    public void SetEnabled(bool enabled)
    {
        if (_disposed) return;
        _enabled = enabled;
        if (enabled && _hookHandle == IntPtr.Zero)
        {
            using var proc = Process.GetCurrentProcess();
            var hMod = GetModuleHandle(proc.MainModule?.ModuleName);
            _hookHandle = SetWindowsHookEx(WhKeyboardLl, _hookDelegate, hMod, 0);
        }
        else if (!enabled && _hookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _enabled && _targetHwnd != IntPtr.Zero && GetForegroundWindow() == _targetHwnd)
        {
            var msg = wParam.ToInt32();
            var isDown = msg is WmKeyDown or WmSysKeyDown;
            var isUp = msg is WmKeyUp or WmSysKeyUp;
            if (isDown || isUp)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                var vk = (int)info.vkCode;
                var altHeld = (info.flags & 0x20) != 0 || IsKeyDown(VkMenu);
                var ctrlHeld = IsKeyDown(VkControl);
                var shiftHeld = IsKeyDown(VkShift);

                // Emergency release Ctrl+Alt+Shift+Q never blocked
                if (isDown && vk == VkQ && ctrlHeld && altHeld && shiftHeld)
                {
                    EmergencyReleaseTriggered?.Invoke();
                    return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
                }

                var shouldIntercept =
                    vk == VkLWin ||
                    vk == VkRWin ||
                    vk == VkSnapshot ||
                    (altHeld && (vk == VkTab || vk == VkEscape)) ||
                    (ctrlHeld && vk == VkEscape);

                if (shouldIntercept && (SystemKeyIntercepted?.Invoke(vk, isDown) ?? false))
                {
                    return (IntPtr)1;
                }
            }
        }

        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private static bool IsKeyDown(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _enabled = false;
        if (_hookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
    }
}
