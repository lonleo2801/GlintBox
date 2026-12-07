using System.Windows;
using Wpf.Ui.Controls;

namespace GlintBox.App.Dialogs;

public partial class InputPromptDialog : FluentWindow
{
    private readonly bool _isPassword;
    public string ResultText { get; private set; } = string.Empty;

    public InputPromptDialog(string title, string message, string initialValue = "", bool isPassword = false)
    {
        InitializeComponent();
        GlintBox.App.Helpers.ThemeCoordinator.AttachGlassBackdrop(this);
        _isPassword = isPassword;
        Title = title;
        PromptTitle.Text = title;
        PromptMessage.Text = message;

        if (isPassword)
        {
            PlainInputBox.Visibility = Visibility.Collapsed;
            PasswordInputBox.Visibility = Visibility.Visible;
            PasswordInputBox.Password = initialValue;
            PasswordInputBox.Focus();
        }
        else
        {
            PlainInputBox.Text = initialValue;
            PlainInputBox.Focus();
            PlainInputBox.SelectAll();
        }
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        ResultText = _isPassword ? PasswordInputBox.Password : PlainInputBox.Text;
        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
