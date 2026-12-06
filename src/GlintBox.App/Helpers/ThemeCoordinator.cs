using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using GlintBox.Core.Models;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace GlintBox.App.Helpers;

public static class ThemeCoordinator
{
    private const string DarkDictUri = "pack://application:,,,/Themes/GlintDarkTheme.xaml";
    private const string LightDictUri = "pack://application:,,,/Themes/GlintLightTheme.xaml";
    private const string GlassDarkDictUri = "pack://application:,,,/Themes/GlintGlassDark.xaml";
    private const string GlassLightDictUri = "pack://application:,,,/Themes/GlintGlassLight.xaml";
    private const string SolidOverlayDictUri = "pack://application:,,,/Themes/GlintSolidOverlay.xaml";

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_NONE = 1;
    private const int DWMSBT_MAINWINDOW = 2;
    private const int DWMSBT_TRANSIENTWINDOW = 3;
    private const int DWMSBT_TABBEDWINDOW = 4;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static bool IsDarkActive { get; private set; }
    public static bool IsGlassActive { get; private set; } = true;
    public static WindowBackdropType ActiveBackdrop { get; private set; } = WindowBackdropType.Acrylic;

    public static void Apply(AppThemePreference preference, bool enableGlass = true, Window? watchWindow = null)
    {
        var isDark = preference switch
        {
            AppThemePreference.Dark => true,
            AppThemePreference.Light => false,
            _ => ApplicationThemeManager.GetSystemTheme() == SystemTheme.Dark
        };

        IsDarkActive = isDark;
        IsGlassActive = enableGlass;
        ActiveBackdrop = ResolveEffectiveBackdrop(enableGlass);

        var wpfUiTheme = isDark ? ApplicationTheme.Dark : ApplicationTheme.Light;

        if (watchWindow is not null)
        {
            try { SystemThemeWatcher.UnWatch(watchWindow); } catch { }
            if (preference == AppThemePreference.System)
            {
                SystemThemeWatcher.Watch(watchWindow, WindowBackdropType.None, false);
            }
        }

        // Apply Wpf.Ui base theme with Backdrop=None so AllowsTransparency overlays (SpeedOverlayWindow) are untouched.
        ApplicationThemeManager.Apply(wpfUiTheme, WindowBackdropType.None, false);

        // Use explicit 4-color overload so Dark mode does NOT bleach accent colors into pale lavender-white.
        var (accentPrimary, accentHover, accentPressed) = isDark
            ? (Color.FromRgb(91, 98, 244), Color.FromRgb(112, 119, 255), Color.FromRgb(72, 78, 216))
            : (Color.FromRgb(79, 70, 229), Color.FromRgb(67, 56, 202), Color.FromRgb(55, 48, 163));

        ApplicationAccentColorManager.Apply(accentPrimary, accentPrimary, accentHover, accentPressed);

        SwapResourceDictionary(
            isDark ? DarkDictUri : LightDictUri,
            src => src.Contains("GlintDarkTheme", StringComparison.OrdinalIgnoreCase) ||
                   src.Contains("GlintLightTheme", StringComparison.OrdinalIgnoreCase));

        var glassUri = !enableGlass
            ? SolidOverlayDictUri
            : (isDark ? GlassDarkDictUri : GlassLightDictUri);

        SwapResourceDictionary(
            glassUri,
            src => src.Contains("GlintGlassDark", StringComparison.OrdinalIgnoreCase) ||
                   src.Contains("GlintGlassLight", StringComparison.OrdinalIgnoreCase) ||
                   src.Contains("GlintSolidOverlay", StringComparison.OrdinalIgnoreCase));

        SyncWpfUiControlBrushes(isDark, enableGlass);

        var appliedWindows = new HashSet<Window>();
        if (watchWindow is not null)
        {
            ApplyBackdropToWindow(watchWindow);
            appliedWindows.Add(watchWindow);
        }

        if (Application.Current is { Windows: { } openWindows })
        {
            foreach (Window win in openWindows)
            {
                if (appliedWindows.Contains(win) || win.AllowsTransparency) continue;
                if (win is FluentWindow)
                {
                    ApplyBackdropToWindow(win);
                }
            }
        }
    }

    public static void ApplyBackdropToWindow(Window window)
    {
        if (window is FluentWindow fw)
        {
            fw.WindowBackdropType = ActiveBackdrop;
        }

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            var useDark = IsDarkActive ? 1 : 0;
            var hwndSource = HwndSource.FromHwnd(hwnd);
            try
            {
                var noneBackdrop = DWMSBT_NONE;
                if (ActiveBackdrop == WindowBackdropType.None)
                {
                    WindowBackdrop.RemoveBackdrop(window);
                    _ = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref noneBackdrop, sizeof(int));
                    SetImmersiveDarkMode(hwnd, useDark);

                    if (hwndSource?.CompositionTarget is not null)
                    {
                        hwndSource.CompositionTarget.BackgroundColor = IsDarkActive
                            ? Color.FromRgb(0x07, 0x0A, 0x13)
                            : Color.FromRgb(0xE2, 0xEA, 0xF5);
                    }
                }
                else
                {
                    // Reset backdrop first so Win11 DWM flushes stale Light/Dark Acrylic tint cache immediately.
                    _ = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref noneBackdrop, sizeof(int));
                    SetImmersiveDarkMode(hwnd, useDark);

                    // Clear any opaque SystemColors.WindowColor (#FFFFFFFF) written by Wpf.Ui RestoreContentBackground()
                    WindowBackdrop.RemoveBackground(window);
                    if (hwndSource?.CompositionTarget is not null)
                    {
                        hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;
                    }

                    WindowBackdrop.ApplyBackdrop(window, ActiveBackdrop);

                    var targetBackdrop = MapDwmBackdropType(ActiveBackdrop);
                    SetImmersiveDarkMode(hwnd, useDark);
                    _ = DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref targetBackdrop, sizeof(int));
                    WindowBackdrop.RemoveTitlebarBackground(window);
                }
            }
            catch
            {
            }
        }

        window.SetResourceReference(Control.BackgroundProperty, "WindowHostBackgroundBrush");
    }

    public static void AttachGlassBackdrop(Window window)
    {
        ApplyBackdropToWindow(window);
        window.SourceInitialized += (_, _) => ApplyBackdropToWindow(window);
    }

    private static void SetImmersiveDarkMode(IntPtr hwnd, int useDark)
    {
        if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDark, sizeof(int)) != 0)
        {
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref useDark, sizeof(int));
        }
    }

    private static int MapDwmBackdropType(WindowBackdropType backdropType) => backdropType switch
    {
        WindowBackdropType.Mica => DWMSBT_MAINWINDOW,
        WindowBackdropType.Acrylic => DWMSBT_TRANSIENTWINDOW,
        WindowBackdropType.Tabbed => DWMSBT_TABBEDWINDOW,
        _ => DWMSBT_NONE
    };

    private static WindowBackdropType ResolveEffectiveBackdrop(bool enableGlass)
    {
        if (!enableGlass) return WindowBackdropType.None;
        try
        {
            if (WindowBackdrop.IsSupported(WindowBackdropType.Acrylic)) return WindowBackdropType.Acrylic;
            if (WindowBackdrop.IsSupported(WindowBackdropType.Mica)) return WindowBackdropType.Mica;
        }
        catch
        {
        }
        return WindowBackdropType.None;
    }

    private static void SwapResourceDictionary(string packUri, Func<string, bool> matcher)
    {
        var app = Application.Current;
        if (app is null) return;

        var merged = app.Resources.MergedDictionaries;
        var nextDict = new ResourceDictionary { Source = new Uri(packUri, UriKind.Absolute) };

        for (var i = 0; i < merged.Count; i++)
        {
            var src = merged[i].Source?.OriginalString;
            if (src is not null && matcher(src))
            {
                merged.RemoveAt(i);
                merged.Insert(i, nextDict);
                return;
            }
        }

        merged.Add(nextDict);
    }

    private static void SyncWpfUiControlBrushes(bool isDark, bool enableGlass)
    {
        var app = Application.Current;
        if (app is null) return;
        var res = app.Resources;

        var textPrimary = FreezeBrush(isDark ? Color.FromRgb(238, 242, 255) : Color.FromRgb(15, 23, 42));
        var textSecondary = FreezeBrush(isDark ? Color.FromRgb(142, 163, 204) : Color.FromRgb(71, 85, 105));

        var accentDefaultColor = isDark ? Color.FromRgb(91, 98, 244) : Color.FromRgb(79, 70, 229);
        var accentHoverColor = isDark ? Color.FromRgb(112, 119, 255) : Color.FromRgb(67, 56, 202);
        var accentPressedColor = isDark ? Color.FromRgb(72, 78, 216) : Color.FromRgb(55, 48, 163);

        var accentDefault = FreezeBrush(accentDefaultColor);
        var accentHover = FreezeBrush(accentHoverColor);
        var accentPressed = FreezeBrush(accentPressedColor);

        var toggleOffFill = FreezeBrush(isDark ? Color.FromRgb(16, 23, 43) : Color.FromRgb(220, 230, 243));
        var toggleOffFillHover = FreezeBrush(isDark ? Color.FromRgb(24, 35, 66) : Color.FromRgb(204, 217, 235));
        var toggleOffStroke = FreezeBrush(isDark ? Color.FromRgb(52, 70, 115) : Color.FromRgb(136, 158, 188));
        var toggleOffStrokeHover = FreezeBrush(isDark ? Color.FromRgb(79, 104, 166) : Color.FromRgb(100, 126, 163));
        var toggleOffKnob = FreezeBrush(isDark ? Color.FromRgb(118, 140, 194) : Color.FromRgb(255, 255, 255));
        var toggleOffKnobHover = FreezeBrush(isDark ? Color.FromRgb(161, 182, 232) : Color.FromRgb(255, 255, 255));

        var controlFillDefault = FreezeBrush(isDark
            ? (enableGlass ? Color.FromArgb(0xBA, 0x0B, 0x11, 0x22) : Color.FromRgb(12, 18, 36))
            : (enableGlass ? Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF) : Color.FromRgb(255, 255, 255)));
        var controlFillSecondary = FreezeBrush(isDark ? Color.FromRgb(19, 28, 56) : Color.FromRgb(245, 249, 255));
        var controlFillInputActive = FreezeBrush(isDark ? Color.FromRgb(8, 13, 27) : Color.FromRgb(255, 255, 255));
        var controlStrokeDefault = FreezeBrush(isDark ? Color.FromRgb(45, 62, 107) : Color.FromRgb(155, 176, 204));
        var controlStrokeSecondary = FreezeBrush(isDark ? Color.FromRgb(68, 92, 153) : Color.FromRgb(120, 145, 181));

        // Typography
        res["TextFillColorPrimaryBrush"] = textPrimary;
        res["TextFillColorSecondaryBrush"] = textSecondary;
        res["AccentTextFillColorPrimaryBrush"] = Brushes.White;
        res["TextOnAccentFillColorPrimaryBrush"] = Brushes.White;

        // System accent Colors + Brushes (prevents Dark pastel bleaching and keeps Light/Dark switches identical)
        res["SystemAccentColor"] = accentDefaultColor;
        res["SystemAccentColorPrimary"] = accentDefaultColor;
        res["SystemAccentColorSecondary"] = accentHoverColor;
        res["SystemAccentColorTertiary"] = accentPressedColor;
        res["AccentFillColorDefaultBrush"] = accentDefault;
        res["AccentFillColorSecondaryBrush"] = accentHover;
        res["AccentFillColorTertiaryBrush"] = accentPressed;
        res["SystemAccentColorBrush"] = accentDefault;
        res["SystemAccentColorPrimaryBrush"] = accentDefault;
        res["SystemAccentColorSecondaryBrush"] = accentHover;
        res["SystemAccentColorTertiaryBrush"] = accentPressed;

        // Primary/Accent Button resources
        res["AccentButtonBackground"] = accentDefault;
        res["AccentButtonBackgroundPointerOver"] = accentHover;
        res["AccentButtonBackgroundPressed"] = accentPressed;
        res["AccentButtonForeground"] = Brushes.White;
        res["AccentButtonForegroundPointerOver"] = Brushes.White;
        res["AccentButtonForegroundPressed"] = Brushes.White;

        // ToggleSwitch ON state
        res["ToggleSwitchFillOn"] = accentDefault;
        res["ToggleSwitchFillOnPointerOver"] = accentHover;
        res["ToggleSwitchFillOnPressed"] = accentPressed;
        res["ToggleSwitchStrokeOn"] = accentDefault;
        res["ToggleSwitchStrokeOnPointerOver"] = accentHover;
        res["ToggleSwitchStrokeOnPressed"] = accentPressed;
        res["ToggleSwitchKnobFillOn"] = Brushes.White;
        res["ToggleSwitchKnobFillOnPointerOver"] = Brushes.White;
        res["ToggleSwitchKnobFillOnPressed"] = Brushes.White;

        // ToggleSwitch OFF state (Obsidian Navy for Dark / High-contrast Glacier border for Light)
        res["ToggleSwitchFillOff"] = toggleOffFill;
        res["ToggleSwitchFillOffPointerOver"] = toggleOffFillHover;
        res["ToggleSwitchFillOffPressed"] = toggleOffFillHover;
        res["ToggleSwitchStrokeOff"] = toggleOffStroke;
        res["ToggleSwitchStrokeOffPointerOver"] = toggleOffStrokeHover;
        res["ToggleSwitchStrokeOffPressed"] = toggleOffStrokeHover;
        res["ToggleSwitchKnobFillOff"] = toggleOffKnob;
        res["ToggleSwitchKnobFillOffPointerOver"] = toggleOffKnobHover;
        res["ToggleSwitchKnobFillOffPressed"] = toggleOffKnobHover;

        // Input / ComboBox / Control chrome surfaces and borders
        res["ControlFillColorDefaultBrush"] = controlFillDefault;
        res["ControlFillColorSecondaryBrush"] = controlFillSecondary;
        res["ControlFillColorInputActiveBrush"] = controlFillInputActive;
        res["ControlStrokeColorDefaultBrush"] = controlStrokeDefault;
        res["ControlStrokeColorSecondaryBrush"] = controlStrokeSecondary;
        res["ControlElevationBorderBrush"] = controlStrokeDefault;
    }

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
