using System.Runtime.InteropServices;
using System.Text;
using GlintBox.Remote.Core.Models;
using GlintBox.Remote.Core.Protocol;

namespace GlintBox.RemoteHost.Input;

public sealed class WindowsInputInjector
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseEventFMove = 0x0001;
    private const uint MouseEventFLeftDown = 0x0002;
    private const uint MouseEventFLeftUp = 0x0004;
    private const uint MouseEventFRightDown = 0x0008;
    private const uint MouseEventFRightUp = 0x0010;
    private const uint MouseEventFMiddleDown = 0x0020;
    private const uint MouseEventFMiddleUp = 0x0040;
    private const uint MouseEventFWheel = 0x0800;
    private const uint MouseEventFAbsolute = 0x8000;
    private const uint MouseEventFVirtualDesk = 0x4000;

    private const uint KeyEventFExtendedKey = 0x0001;
    private const uint KeyEventFKeyUp = 0x0002;
    private const uint KeyEventFUnicode = 0x0004;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;
    private const uint DesktopReadObjects = 0x0001;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public int mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr hObj, int nIndex, IntPtr pvInfo, int nLength, out int lpnLengthNeeded);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public uint cbSize;
        public uint flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public uint cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    private static readonly IntPtr IBeamCursorHandle = LoadCursor(IntPtr.Zero, (IntPtr)32513);

    public static bool IsTextInputFocused()
    {
        try
        {
            var ci = new CURSORINFO { cbSize = (uint)Marshal.SizeOf<CURSORINFO>() };
            if (GetCursorInfo(ref ci) && (ci.flags & 0x0001) != 0 && IBeamCursorHandle != IntPtr.Zero && ci.hCursor == IBeamCursorHandle)
            {
                return true;
            }

            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                var tid = GetWindowThreadProcessId(fg, out _);
                if (tid != 0)
                {
                    var gui = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
                    if (GetGUIThreadInfo(tid, ref gui))
                    {
                        if (gui.hwndCaret != IntPtr.Zero || (gui.flags & 0x0001 /* GUI_CARETBLINKING */) != 0)
                        {
                            return true;
                        }

                        var targetWnd = gui.hwndFocus != IntPtr.Zero ? gui.hwndFocus : fg;
                        var sb = new StringBuilder(128);
                        if (GetClassName(targetWnd, sb, sb.Capacity) > 0)
                        {
                            var cls = sb.ToString();
                            if (cls.Contains("Edit", StringComparison.OrdinalIgnoreCase) ||
                                cls.Contains("TextBox", StringComparison.OrdinalIgnoreCase) ||
                                cls.Contains("RichEdit", StringComparison.OrdinalIgnoreCase) ||
                                cls.Contains("Scintilla", StringComparison.OrdinalIgnoreCase) ||
                                cls.Contains("ConsoleWindowClass", StringComparison.OrdinalIgnoreCase))
                            {
                                return true;
                            }
                        }
                    }
                }
            }
        }
        catch
        {
        }
        return false;
    }

    private readonly object _lock = new();
    private readonly HashSet<ushort> _pressedKeys = new();
    private readonly HashSet<int> _pressedMouseButtons = new();
    private readonly Queue<long> _recentTextSeqQueue = new();
    private readonly HashSet<long> _recentTextSeqSet = new();
    private double _fracX;
    private double _fracY;

    public static bool IsDesktopLockedOrSecure()
    {
        var hDesktop = OpenInputDesktop(0, false, DesktopReadObjects);
        if (hDesktop == IntPtr.Zero) return true;
        try
        {
            var buf = Marshal.AllocHGlobal(256);
            try
            {
                if (!GetUserObjectInformation(hDesktop, 2 /* UOI_NAME */, buf, 256, out _))
                {
                    return true;
                }
                var name = Marshal.PtrToStringUni(buf) ?? string.Empty;
                return !string.Equals(name, "Default", StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            CloseDesktop(hDesktop);
        }
    }

    public void HandleMouse(InputMouseMessage msg, DisplayTargetInfo? target)
    {
        if (IsDesktopLockedOrSecure()) return;
        if (target is not null && string.Equals(target.Kind, "window", StringComparison.OrdinalIgnoreCase))
        {
            // Window capture is read-only unless user switches to full display
            return;
        }

        switch (msg.Action)
        {
            case "move_rel":
                MoveRelativeClamped(msg.X, msg.Y, target);
                break;

            case "move_abs":
                MoveAbsoluteNormalized(msg.X, msg.Y, target);
                break;

            case "click_abs":
                MoveAbsoluteNormalized(msg.X, msg.Y, target);
                SetMouseButton(msg.Button, isDown: true);
                SetMouseButton(msg.Button, isDown: false);
                break;

            case "down":
                SetMouseButton(msg.Button, isDown: true);
                break;

            case "up":
                SetMouseButton(msg.Button, isDown: false);
                break;

            case "wheel":
                SendMouseInput(new MOUSEINPUT
                {
                    dwFlags = MouseEventFWheel,
                    mouseData = msg.WheelDelta
                });
                break;
        }
    }

    private void MoveRelativeClamped(double dx, double dy, DisplayTargetInfo? target)
    {
        lock (_lock)
        {
            _fracX += dx;
            _fracY += dy;
            var ix = (int)Math.Truncate(_fracX);
            var iy = (int)Math.Truncate(_fracY);
            _fracX -= ix;
            _fracY -= iy;
            if (ix == 0 && iy == 0) return;

            if (target is not null && target.Width > 0 && target.Height > 0 && GetCursorPos(out var cur))
            {
                var nextX = Math.Clamp(cur.X + ix, target.Left, target.Left + target.Width - 1);
                var nextY = Math.Clamp(cur.Y + iy, target.Top, target.Top + target.Height - 1);
                MoveToScreenPoint(nextX, nextY);
            }
            else
            {
                SendMouseInput(new MOUSEINPUT
                {
                    dx = ix,
                    dy = iy,
                    dwFlags = MouseEventFMove
                });
            }
        }
    }

    private void MoveAbsoluteNormalized(double normX, double normY, DisplayTargetInfo? target)
    {
        var nx = Math.Clamp(normX, 0.0, 1.0);
        var ny = Math.Clamp(normY, 0.0, 1.0);

        int px, py;
        if (target is not null && target.Width > 0 && target.Height > 0)
        {
            px = target.Left + (int)Math.Round(nx * Math.Max(1, target.Width - 1));
            py = target.Top + (int)Math.Round(ny * Math.Max(1, target.Height - 1));
        }
        else
        {
            var vx = GetSystemMetrics(SmXVirtualScreen);
            var vy = GetSystemMetrics(SmYVirtualScreen);
            var vw = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
            var vh = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));
            px = vx + (int)Math.Round(nx * (vw - 1));
            py = vy + (int)Math.Round(ny * (vh - 1));
        }
        MoveToScreenPoint(px, py);
    }

    private static void MoveToScreenPoint(int px, int py)
    {
        var vx = GetSystemMetrics(SmXVirtualScreen);
        var vy = GetSystemMetrics(SmYVirtualScreen);
        var vw = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var vh = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        var absX = (int)Math.Round((px - vx) * 65535.0 / Math.Max(1, vw - 1));
        var absY = (int)Math.Round((py - vy) * 65535.0 / Math.Max(1, vh - 1));

        SendMouseInput(new MOUSEINPUT
        {
            dx = Math.Clamp(absX, 0, 65535),
            dy = Math.Clamp(absY, 0, 65535),
            dwFlags = MouseEventFMove | MouseEventFAbsolute | MouseEventFVirtualDesk
        });
    }

    private void SetMouseButton(int button, bool isDown)
    {
        var flag = (button, isDown) switch
        {
            (0, true) => MouseEventFLeftDown,
            (0, false) => MouseEventFLeftUp,
            (1, true) => MouseEventFRightDown,
            (1, false) => MouseEventFRightUp,
            (2, true) => MouseEventFMiddleDown,
            (2, false) => MouseEventFMiddleUp,
            _ => 0u
        };
        if (flag == 0) return;

        lock (_lock)
        {
            if (isDown) _pressedMouseButtons.Add(button);
            else _pressedMouseButtons.Remove(button);
        }
        SendMouseInput(new MOUSEINPUT { dwFlags = flag });
    }

    public void HandleKey(InputKeyMessage msg, DisplayTargetInfo? target)
    {
        if (IsDesktopLockedOrSecure()) return;
        if (target is not null && string.Equals(target.Kind, "window", StringComparison.OrdinalIgnoreCase)) return;

        var vk = (ushort)Math.Clamp(msg.VirtualKey, 1, 254);
        switch (msg.Action)
        {
            case "down":
                SendKey(vk, isDown: true);
                break;

            case "up":
                SendKey(vk, isDown: false);
                break;

            case "tap":
                SendKey(vk, isDown: true);
                SendKey(vk, isDown: false);
                break;

            case "combo":
                var mods = msg.Modifiers?.Select(m => (ushort)Math.Clamp(m, 1, 254)).ToList() ?? new List<ushort>();
                foreach (var mod in mods) SendKey(mod, isDown: true);
                SendKey(vk, isDown: true);
                SendKey(vk, isDown: false);
                for (var i = mods.Count - 1; i >= 0; i--) SendKey(mods[i], isDown: false);
                break;
        }
    }

    public void HandleText(InputTextMessage msg, DisplayTargetInfo? target)
    {
        if (IsDesktopLockedOrSecure()) return;
        if (target is not null && string.Equals(target.Kind, "window", StringComparison.OrdinalIgnoreCase)) return;
        if (string.IsNullOrEmpty(msg.Text)) return;

        lock (_lock)
        {
            if (msg.Seq > 0)
            {
                if (_recentTextSeqSet.Contains(msg.Seq)) return;
                _recentTextSeqSet.Add(msg.Seq);
                _recentTextSeqQueue.Enqueue(msg.Seq);
                while (_recentTextSeqQueue.Count > 256)
                {
                    var old = _recentTextSeqQueue.Dequeue();
                    _recentTextSeqSet.Remove(old);
                }
            }
        }

        // Send UTF-16 code units cleanly via KEYEVENTF_UNICODE (handles CJK & surrogate pairs atomically)
        var inputs = new List<INPUT>(msg.Text.Length * 2);
        foreach (var ch in msg.Text)
        {
            inputs.Add(new INPUT
            {
                type = InputKeyboard,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KeyEventFUnicode }
                }
            });
            inputs.Add(new INPUT
            {
                type = InputKeyboard,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT { wVk = 0, wScan = ch, dwFlags = KeyEventFUnicode | KeyEventFKeyUp }
                }
            });
        }

        if (inputs.Count > 0)
        {
            var arr = inputs.ToArray();
            _ = SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        }
    }

    public void ReleaseAllInputs()
    {
        List<ushort> keysToRelease;
        List<int> buttonsToRelease;

        lock (_lock)
        {
            keysToRelease = _pressedKeys.ToList();
            buttonsToRelease = _pressedMouseButtons.ToList();
            _pressedKeys.Clear();
            _pressedMouseButtons.Clear();
            _fracX = 0;
            _fracY = 0;
        }

        foreach (var vk in keysToRelease)
        {
            SendKeyRaw(vk, isDown: false);
        }

        foreach (var btn in buttonsToRelease)
        {
            var flag = btn switch
            {
                0 => MouseEventFLeftUp,
                1 => MouseEventFRightUp,
                2 => MouseEventFMiddleUp,
                _ => 0u
            };
            if (flag != 0) SendMouseInput(new MOUSEINPUT { dwFlags = flag });
        }
    }

    private void SendKey(ushort vk, bool isDown)
    {
        lock (_lock)
        {
            if (isDown) _pressedKeys.Add(vk);
            else _pressedKeys.Remove(vk);
        }
        SendKeyRaw(vk, isDown);
    }

    private static void SendKeyRaw(ushort vk, bool isDown)
    {
        var flags = isDown ? 0u : KeyEventFKeyUp;
        if (IsExtendedKey(vk)) flags |= KeyEventFExtendedKey;

        var input = new INPUT
        {
            type = InputKeyboard,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = 0,
                    dwFlags = flags
                }
            }
        };
        _ = SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static bool IsExtendedKey(ushort vk) => vk is
        0x21 or 0x22 or 0x23 or 0x24 or // PageUp, PageDown, End, Home
        0x25 or 0x26 or 0x27 or 0x28 or // Arrows
        0x2D or 0x2E or                 // Insert, Delete
        0x5B or 0x5C or                 // LWin, RWin
        0xA3 or 0xA5;                   // RCtrl, RAlt

    private static void SendMouseInput(MOUSEINPUT mi)
    {
        var input = new INPUT
        {
            type = InputMouse,
            U = new InputUnion { mi = mi }
        };
        _ = SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }
}
