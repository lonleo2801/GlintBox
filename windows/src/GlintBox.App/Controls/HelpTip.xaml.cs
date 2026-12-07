using System.Windows;
using System.Windows.Controls;

namespace GlintBox.App.Controls;

public partial class HelpTip : UserControl
{
    public static readonly DependencyProperty TipTitleProperty =
        DependencyProperty.Register(
            nameof(TipTitle),
            typeof(string),
            typeof(HelpTip),
            new PropertyMetadata(string.Empty, OnTipTitleChanged));

    public static readonly DependencyProperty TipTextProperty =
        DependencyProperty.Register(
            nameof(TipText),
            typeof(string),
            typeof(HelpTip),
            new PropertyMetadata(string.Empty, OnTipTextChanged));

    public string TipTitle
    {
        get => (string)GetValue(TipTitleProperty);
        set => SetValue(TipTitleProperty, value);
    }

    public string TipText
    {
        get => (string)GetValue(TipTextProperty);
        set => SetValue(TipTextProperty, value);
    }

    internal string RenderedTooltipTitle => TooltipTitleText.Text;
    internal string RenderedTooltipBody => TooltipBodyText.Text;

    public HelpTip()
    {
        InitializeComponent();
        SyncTooltipContent();
    }

    private static void OnTipTitleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HelpTip control)
        {
            control.SyncTooltipContent();
        }
    }

    private static void OnTipTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is HelpTip control)
        {
            control.SyncTooltipContent();
        }
    }

    private void SyncTooltipContent()
    {
        TooltipTitleText.Text = TipTitle ?? string.Empty;
        TooltipTitleText.Visibility = string.IsNullOrWhiteSpace(TipTitle)
            ? Visibility.Collapsed
            : Visibility.Visible;

        TooltipBodyText.Text = TipText ?? string.Empty;
        TooltipBodyText.Visibility = string.IsNullOrWhiteSpace(TipText)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }
}
