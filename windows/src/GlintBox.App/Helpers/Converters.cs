using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using GlintBox.Core.Models;

namespace GlintBox.App.Helpers;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility v && (Invert ? v != Visibility.Visible : v == Visibility.Visible);
}

public sealed class ZeroCountToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        var count = value is int i ? i : 0;
        return count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        var has = value is string s ? !string.IsNullOrWhiteSpace(s) : value is not null;
        if (Invert) has = !has;
        return has ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b && !b;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b && !b;
}

public sealed class RoutingModeMatchConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is RoutingMode mode && parameter is string target &&
            Enum.TryParse<RoutingMode>(target, true, out var targetMode))
        {
            return mode == targetMode;
        }
        return false;
    }

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is true && parameter is string target &&
            Enum.TryParse<RoutingMode>(target, true, out var targetMode))
        {
            return targetMode;
        }
        return Binding.DoNothing;
    }
}

public sealed class EnumDisplayConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        RoutingMode.Rule => "规则分流",
        RoutingMode.Global => "全局代理",
        RoutingMode.Direct => "全局直连",

        KillSwitchScope.Global => "全局断网保护",
        KillSwitchScope.SpecificApps => "指定应用与域名 / IP 断网保护",
        KillSwitchScope.SpecificDomainsOrClaude => "指定应用与域名 / IP 断网保护",

        RuleMatchType.Domain => "完整域名",
        RuleMatchType.DomainSuffix => "域名后缀",
        RuleMatchType.DomainKeyword => "域名关键词",
        RuleMatchType.DomainRegex => "域名正则",
        RuleMatchType.IpCidr => "IP / CIDR",
        RuleMatchType.ProcessName => "进程名",
        RuleMatchType.ProcessPath => "进程路径",
        RuleMatchType.GeoIp => "目标地区 (GeoIP)",
        RuleMatchType.RuleSet => "规则集 Tag",

        RuleActionType.Proxy => "主代理",
        RuleActionType.Claude => "Claude 专属",
        RuleActionType.Direct => "直连",
        RuleActionType.Reject => "拦截",
        RuleActionType.SpecificNode => "指定节点",

        AppThemePreference.System => "跟随系统",
        AppThemePreference.Light => "浅色主题 (Porcelain)",
        AppThemePreference.Dark => "深色主题 (Midnight)",

        _ => value?.ToString() ?? string.Empty
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BoolToStatusTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? "通过" : "异常";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BoolToStatusBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush PassBrush = new(Color.FromRgb(16, 185, 129));
    private static readonly SolidColorBrush FailBrush = new(Color.FromRgb(244, 63, 94));

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? PassBrush : FailBrush;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BoolToStatusBgConverter : IValueConverter
{
    private static readonly SolidColorBrush PassBg = new(Color.FromArgb(32, 16, 185, 129));
    private static readonly SolidColorBrush FailBg = new(Color.FromArgb(32, 244, 63, 94));

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? PassBg : FailBg;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class LatencyBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush UnsetBrush = new(Color.FromRgb(148, 163, 184));
    private static readonly SolidColorBrush FastBrush = new(Color.FromRgb(16, 185, 129));
    private static readonly SolidColorBrush MedBrush = new(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush BadBrush = new(Color.FromRgb(244, 63, 94));

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not int ms) return UnsetBrush;
        if (ms < 0) return BadBrush;
        if (ms <= 150) return FastBrush;
        if (ms <= 350) return MedBrush;
        return BadBrush;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class LatencyTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
        ByteFormatHelper.FormatLatency(value as int?);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class SpeedMbpsTextConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
        value is double d ? $"{d:F1} MB/s" : "-";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class BytesToHumanConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) =>
        value is long b ? ByteFormatHelper.FormatBytes(b) : "0 B";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class LogLevelBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush ErrorBrush = new(Color.FromRgb(244, 63, 94));
    private static readonly SolidColorBrush WarnBrush = new(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush DebugBrush = new(Color.FromRgb(148, 163, 184));
    private static readonly SolidColorBrush InfoBrush = new(Color.FromRgb(56, 189, 248));

    public object Convert(object? value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        GlintLogLevel.Error => ErrorBrush,
        GlintLogLevel.Warn => WarnBrush,
        GlintLogLevel.Debug => DebugBrush,
        _ => InfoBrush
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
