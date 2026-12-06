using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace GlintBox.App.Helpers;

public static class MotionHelper
{
    private static bool _isEnabled = true;

    public static bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value) return;
            _isEnabled = value;
            EnabledChanged?.Invoke(value);
        }
    }

    public static event Action<bool>? EnabledChanged;

    private static readonly DependencyProperty IsPulsingProperty =
        DependencyProperty.RegisterAttached("IsPulsing", typeof(bool), typeof(MotionHelper), new PropertyMetadata(false));

    private static readonly DependencyProperty IsFlowingProperty =
        DependencyProperty.RegisterAttached("IsFlowing", typeof(bool), typeof(MotionHelper), new PropertyMetadata(false));

    public static readonly DependencyProperty EnableHoverLiftProperty =
        DependencyProperty.RegisterAttached(
            "EnableHoverLift",
            typeof(bool),
            typeof(MotionHelper),
            new PropertyMetadata(false, OnEnableHoverLiftChanged));

    public static bool GetEnableHoverLift(DependencyObject obj) => (bool)obj.GetValue(EnableHoverLiftProperty);
    public static void SetEnableHoverLift(DependencyObject obj, bool value) => obj.SetValue(EnableHoverLiftProperty, value);

    private static void OnEnableHoverLiftChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement el) return;
        el.MouseEnter -= OnHoverEnter;
        el.MouseLeave -= OnHoverLeave;

        if (e.NewValue is true)
        {
            el.MouseEnter += OnHoverEnter;
            el.MouseLeave += OnHoverLeave;
        }
    }

    private static void OnHoverEnter(object sender, MouseEventArgs e)
    {
        if (!IsEnabled || sender is not FrameworkElement el) return;
        var tt = EnsureTranslateTransform(el);
        var anim = new DoubleAnimation(-2.5, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        tt.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    private static void OnHoverLeave(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement el) return;
        if (el.RenderTransform is TranslateTransform tt)
        {
            if (!IsEnabled)
            {
                tt.BeginAnimation(TranslateTransform.YProperty, null);
                tt.Y = 0;
                return;
            }
            var anim = new DoubleAnimation(0, TimeSpan.FromMilliseconds(160))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            tt.BeginAnimation(TranslateTransform.YProperty, anim);
        }
    }

    public static void AnimateEntrance(UIElement element, double slideOffsetY = 10, int durationMs = 200)
    {
        if (!IsEnabled)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
            if (element.RenderTransform is TranslateTransform existing)
            {
                existing.BeginAnimation(TranslateTransform.YProperty, null);
                existing.Y = 0;
            }
            return;
        }

        var tt = EnsureTranslateTransform(element);
        element.Opacity = 0;
        tt.Y = slideOffsetY;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease };
        var slide = new DoubleAnimation(slideOffsetY, 0, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease };

        element.BeginAnimation(UIElement.OpacityProperty, fade);
        tt.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    public static void SetPulse(UIElement haloElement, bool active)
    {
        var shouldRun = IsEnabled && active;
        var wasRunning = (bool)haloElement.GetValue(IsPulsingProperty);

        if (!shouldRun)
        {
            if (!wasRunning && haloElement.Visibility == Visibility.Collapsed) return;
            haloElement.SetValue(IsPulsingProperty, false);
            haloElement.BeginAnimation(UIElement.OpacityProperty, null);
            if (haloElement.RenderTransform is ScaleTransform existingScale)
            {
                existingScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                existingScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                existingScale.ScaleX = 1;
                existingScale.ScaleY = 1;
            }
            haloElement.Visibility = Visibility.Collapsed;
            return;
        }

        if (wasRunning && haloElement.Visibility == Visibility.Visible) return;
        haloElement.SetValue(IsPulsingProperty, true);

        haloElement.Visibility = Visibility.Visible;
        haloElement.RenderTransformOrigin = new Point(0.5, 0.5);
        if (haloElement.RenderTransform is not ScaleTransform st || st.IsFrozen)
        {
            st = new ScaleTransform(1, 1);
            haloElement.RenderTransform = st;
        }

        var dur = TimeSpan.FromMilliseconds(1800);
        var ease = new CubicEase { EasingMode = DomainEaseOut };

        var scaleAnim = new DoubleAnimation(1.0, 1.95, dur)
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease
        };
        var opacityAnim = new DoubleAnimation(0.65, 0.0, dur)
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease
        };
        Timeline.SetDesiredFrameRate(scaleAnim, 24);
        Timeline.SetDesiredFrameRate(opacityAnim, 24);

        st.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        st.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
        haloElement.BeginAnimation(UIElement.OpacityProperty, opacityAnim);
    }

    private static EasingMode DomainEaseOut => EasingMode.EaseOut;

    public static void SetFlowingDash(Shape shape, bool active)
    {
        var shouldRun = IsEnabled && active;
        var wasRunning = (bool)shape.GetValue(IsFlowingProperty);

        if (!shouldRun)
        {
            if (!wasRunning && Math.Abs(shape.StrokeDashOffset) < 0.001) return;
            shape.SetValue(IsFlowingProperty, false);
            shape.BeginAnimation(Shape.StrokeDashOffsetProperty, null);
            shape.StrokeDashOffset = 0;
            return;
        }

        if (wasRunning) return;
        shape.SetValue(IsFlowingProperty, true);

        var anim = new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(1100))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Timeline.SetDesiredFrameRate(anim, 24);
        shape.BeginAnimation(Shape.StrokeDashOffsetProperty, anim);
    }

    private static TranslateTransform EnsureTranslateTransform(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform tt && !tt.IsFrozen)
        {
            return tt;
        }
        tt = new TranslateTransform();
        element.RenderTransform = tt;
        return tt;
    }
}
