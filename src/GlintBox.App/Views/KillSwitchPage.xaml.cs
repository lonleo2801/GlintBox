using System.Windows;
using System.Windows.Controls;
using GlintBox.App.Dialogs;
using GlintBox.App.ViewModels;

namespace GlintBox.App.Views;

public partial class KillSwitchPage : Page
{
    public KillSwitchViewModel ViewModel { get; }

    public KillSwitchPage(KillSwitchViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnPickProtectedProcess(object sender, RoutedEventArgs e)
    {
        var dlg = new ProcessPickerDialog { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && dlg.SelectedProcess is { } proc)
        {
            if (!string.IsNullOrWhiteSpace(proc.ExecutablePath))
            {
                ViewModel.AddProtectedAppPathCommand.Execute(proc.ExecutablePath);
            }
            else
            {
                ViewModel.StatusMessage = $"进程 {proc.Name} 无完整可执行路径，无法注册 WFP AppId";
            }
        }
    }
}
