using System.Windows;
using System.Windows.Controls;
using GlintBox.App.Dialogs;
using GlintBox.App.ViewModels;
using GlintBox.Core.Models;

namespace GlintBox.App.Views;

public partial class RoutingPage : Page
{
    public RoutingViewModel ViewModel { get; }

    public RoutingPage(RoutingViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private void OnPickProcessForRule(object sender, RoutedEventArgs e)
    {
        var dlg = new ProcessPickerDialog { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && dlg.SelectedProcess is { } proc)
        {
            if (!string.IsNullOrWhiteSpace(proc.ExecutablePath))
            {
                ViewModel.NewMatchType = RuleMatchType.ProcessPath;
                ViewModel.NewPattern = proc.ExecutablePath;
            }
            else
            {
                ViewModel.NewMatchType = RuleMatchType.ProcessName;
                ViewModel.NewPattern = proc.Name;
            }

            if (string.IsNullOrWhiteSpace(ViewModel.NewRuleName))
            {
                ViewModel.NewRuleName = $"应用 {proc.Name}";
            }
        }
    }
}
