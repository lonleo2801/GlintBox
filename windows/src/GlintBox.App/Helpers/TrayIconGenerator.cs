using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DrawingColor = System.Drawing.Color;

namespace GlintBox.App.Helpers;

public enum TrayBadgeState
{
    Disconnected,
    Connected,
    TunConnected,
    KillSwitchBlocked,
    Reconnecting
}

public static class TrayIconGenerator
{
    private static readonly ConcurrentDictionary<TrayBadgeState, ImageSource> WindowIconCache = new();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static string GetAssetRelativePath(TrayBadgeState state) => state switch
    {
        TrayBadgeState.TunConnected => "Assets/Icons/glintbox-tun-red.png",
        TrayBadgeState.Connected => "Assets/Icons/glintbox-proxy-green.png",
        TrayBadgeState.Reconnecting => "Assets/Icons/glintbox-reconnecting.png",
        TrayBadgeState.KillSwitchBlocked => "Assets/Icons/glintbox-blocked.png",
        _ => "Assets/Icons/glintbox-default.png"
    };

    private static Uri GetPackUri(TrayBadgeState state) =>
        new($"pack://application:,,,/GlintBox;component/{GetAssetRelativePath(state)}", UriKind.Absolute);

    public static ImageSource CreateWindowIcon(TrayBadgeState state)
    {
        return WindowIconCache.GetOrAdd(state, s =>
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = GetPackUri(s);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        });
    }

    public static Icon CreateTrayIcon(TrayBadgeState state)
    {
        Bitmap? canvas = null;
        try
        {
            canvas = TryRenderFromPngResource(state, 32) ?? RenderFallbackIconBitmap(state);
            var hIcon = canvas.GetHicon();
            try
            {
                return (Icon)Icon.FromHandle(hIcon).Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }
        finally
        {
            canvas?.Dispose();
        }
    }

    private static Bitmap? TryRenderFromPngResource(TrayBadgeState state, int size)
    {
        if (Application.Current is null) return null;

        try
        {
            var resourceInfo = Application.GetResourceStream(GetPackUri(state));
            if (resourceInfo?.Stream is null) return null;

            using var stream = resourceInfo.Stream;
            using var source = new Bitmap(stream);
            var scaled = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(scaled);
            g.Clear(DrawingColor.Transparent);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawImage(source, 0, 0, size, size);
            return scaled;
        }
        catch
        {
            return null;
        }
    }

    private static Bitmap RenderFallbackIconBitmap(TrayBadgeState state)
    {
        var bmp = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(DrawingColor.Transparent);

        var (bg, accent) = state switch
        {
            TrayBadgeState.Connected => (DrawingColor.FromArgb(5, 122, 65), DrawingColor.FromArgb(16, 185, 129)),
            TrayBadgeState.TunConnected => (DrawingColor.FromArgb(185, 28, 28), DrawingColor.FromArgb(248, 113, 113)),
            TrayBadgeState.KillSwitchBlocked => (DrawingColor.FromArgb(153, 27, 27), DrawingColor.FromArgb(254, 202, 202)),
            TrayBadgeState.Reconnecting => (DrawingColor.FromArgb(180, 83, 9), DrawingColor.FromArgb(251, 191, 36)),
            _ => (DrawingColor.FromArgb(25, 0, 141), DrawingColor.FromArgb(117, 125, 251))
        };

        using (var bgBrush = new SolidBrush(bg))
        {
            g.FillEllipse(bgBrush, 2, 2, 28, 28);
        }
        using (var borderPen = new System.Drawing.Pen(accent, 2.2f))
        {
            g.DrawEllipse(borderPen, 3, 3, 26, 26);
        }

        var bolt = new[]
        {
            new PointF(17.5f, 7f),
            new PointF(10.5f, 17f),
            new PointF(15.5f, 17f),
            new PointF(14.5f, 25f),
            new PointF(21.5f, 15f),
            new PointF(16.5f, 15f)
        };
        using (var boltBrush = new SolidBrush(DrawingColor.White))
        {
            g.FillPolygon(boltBrush, bolt);
        }

        return bmp;
    }
}
