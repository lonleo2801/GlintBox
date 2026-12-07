namespace GlintBox.App.Helpers;

public static class ByteFormatHelper
{
    public static string FormatSpeed(long bytesPerSec)
    {
        if (bytesPerSec < 1024) return $"{bytesPerSec} B/s";
        double kb = bytesPerSec / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB/s";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F2} MB/s";
        double gb = mb / 1024.0;
        return $"{gb:F2} GB/s";
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:F1} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:F1} MB";
        double gb = mb / 1024.0;
        if (gb < 1024) return $"{gb:F2} GB";
        double tb = gb / 1024.0;
        return $"{tb:F2} TB";
    }

    public static string FormatLatency(int? ms) => ms switch
    {
        null => "未测",
        < 0 => "超时",
        _ => $"{ms} ms"
    };
}
