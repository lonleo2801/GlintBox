using System.IO;
using System.Windows;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace GlintBox.App.Dialogs;

public partial class ImportDialog : FluentWindow
{
    public string ContentText => ContentBox.Text ?? string.Empty;
    public string SubscriptionUrl => SubUrlBox.Text?.Trim() ?? string.Empty;
    public string SubscriptionName => SubNameBox.Text?.Trim() ?? string.Empty;
    public bool KeepAsRawJsonProfile => RawJsonModeCheck.IsChecked == true;
    public bool UseProxyForSubscription => UseProxyForSubCheck.IsChecked == true;

    public ImportDialog()
    {
        InitializeComponent();
        GlintBox.App.Helpers.ThemeCoordinator.AttachGlassBackdrop(this);
    }

    private void OnPasteClipboard(object sender, RoutedEventArgs e)
    {
        if (!Clipboard.ContainsText()) return;
        var txt = Clipboard.GetText().Trim();
        if ((txt.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             txt.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
            !txt.Contains('\n'))
        {
            SubUrlBox.Text = txt;
        }
        else
        {
            ContentBox.Text = txt;
        }
    }

    private void OnOpenFile(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "配置文件|*.json;*.yaml;*.yml;*.txt|所有文件|*.*",
            Title = "选择配置或节点文件"
        };
        if (dlg.ShowDialog(this) == true)
        {
            ContentBox.Text = File.ReadAllText(dlg.FileName);
            if (string.IsNullOrWhiteSpace(SubNameBox.Text))
            {
                SubNameBox.Text = Path.GetFileNameWithoutExtension(dlg.FileName);
            }
        }
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
