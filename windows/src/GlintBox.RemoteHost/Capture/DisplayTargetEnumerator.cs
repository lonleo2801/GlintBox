using System.Runtime.InteropServices;
using System.Text;
using GlintBox.Remote.Core.Models;

namespace GlintBox.RemoteHost.Capture;

public static class DisplayTargetEnumerator
{
    private const uint MonitorInfoFPrimary = 0x00000001;
    private const int DwmwaCloaked = 14;
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoEx lpmi);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    public sealed record ResolvedTarget(DisplayTargetInfo Info, IntPtr MonitorHandle, IntPtr WindowHandle);

    public static List<ResolvedTarget> EnumerateAll(IEnumerable<IntPtr>? excludedHwnds = null)
    {
        var excluded = new HashSet<IntPtr>(excludedHwnds ?? Array.Empty<IntPtr>());
        var results = new List<ResolvedTarget>();
        var monitors = EnumerateMonitors();
        results.AddRange(monitors);
        results.AddRange(EnumerateWindows(excluded));
        return results;
    }

    public static List<ResolvedTarget> EnumerateMonitors()
    {
        var list = new List<ResolvedTarget>();
        var idx = 0;

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref Rect _, IntPtr _) =>
        {
            var mi = new MonitorInfoEx { cbSize = Marshal.SizeOf<MonitorInfoEx>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                uint dpiX = 96, dpiY = 96;
                try { _ = GetDpiForMonitor(hMon, 0, out dpiX, out dpiY); } catch { }
                var isPrimary = (mi.dwFlags & MonitorInfoFPrimary) != 0;
                var w = mi.rcMonitor.Right - mi.rcMonitor.Left;
                var h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                if (w > 0 && h > 0)
                {
                    var label = isPrimary ? $"显示器 {idx + 1}（主屏 {w}×{h}）" : $"显示器 {idx + 1}（{w}×{h}）";
                    list.Add(new ResolvedTarget(
                        new DisplayTargetInfo
                        {
                            Id = $"display:{idx}",
                            Kind = "display",
                            Title = label,
                            Left = mi.rcMonitor.Left,
                            Top = mi.rcMonitor.Top,
                            Width = w,
                            Height = h,
                            DpiX = (int)dpiX,
                            DpiY = (int)dpiY,
                            IsPrimary = isPrimary
                        },
                        hMon,
                        IntPtr.Zero));
                    idx++;
                }
            }
            return true;
        }, IntPtr.Zero);

        return list.OrderByDescending(m => m.Info.IsPrimary).ThenBy(m => m.Info.Id).ToList();
    }

    public static List<ResolvedTarget> EnumerateWindows(HashSet<IntPtr> excludedHwnds)
    {
        var shell = GetShellWindow();
        var selfPid = Environment.ProcessId;
        var list = new List<ResolvedTarget>();

        EnumWindows((hWnd, lParam) =>
        {
            if (hWnd == IntPtr.Zero || hWnd == shell || excludedHwnds.Contains(hWnd)) return true;
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;

            var exStyle = GetWindowLong(hWnd, GwlExStyle);
            if ((exStyle & WsExToolWindow) != 0) return true;

            if (DwmGetWindowAttribute(hWnd, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                return true;
            }

            _ = GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == selfPid) return true;

            var len = GetWindowTextLength(hWnd);
            if (len <= 0) return true;

            var sb = new StringBuilder(len + 1);
            if (GetWindowText(hWnd, sb, sb.Capacity) <= 0) return true;
            var title = sb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title)) return true;

            if (!GetWindowRect(hWnd, out var rc)) return true;
            var w = rc.Right - rc.Left;
            var h = rc.Bottom - rc.Top;
            if (w < 120 || h < 80) return true;

            uint dpi = 96;
            try { dpi = GetDpiForWindow(hWnd); } catch { }
            if (dpi == 0) dpi = 96;

            list.Add(new ResolvedTarget(
                new DisplayTargetInfo
                {
                    Id = $"window:{hWnd.ToInt64()}",
                    Kind = "window",
                    Title = title.Length > 48 ? title[..48] + "..." : title,
                    Left = rc.Left,
                    Top = rc.Top,
                    Width = w,
                    Height = h,
                    DpiX = (int)dpi,
                    DpiY = (int)dpi,
                    IsPrimary = false
                },
                IntPtr.Zero,
                hWnd));

            return true;
        }, IntPtr.Zero);

        return list.Take(24).ToList();
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);
}
