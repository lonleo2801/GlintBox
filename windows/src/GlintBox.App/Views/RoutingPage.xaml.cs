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
        if (dlg.ShowDialog() != true || dlg.SelectedProcesses.Count == 0)
        {
            return;
        }

        var selected = dlg.SelectedProcesses;
        if (selected.Count == 1)
        {
            var proc = selected[0];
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
            return;
        }

        if (selected.All(p => !string.IsNullOrWhiteSpace(p.ExecutablePath)))
        {
            ViewModel.NewMatchType = RuleMatchType.ProcessPath;
            ViewModel.NewPattern = string.Join(
                ", ",
                selected.Select(p => p.ExecutablePath).Distinct(StringComparer.OrdinalIgnoreCase));
        }
        else
        {
            ViewModel.NewMatchType = RuleMatchType.ProcessName;
            ViewModel.NewPattern = string.Join(
                ", ",
                selected.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase));
        }

        if (string.IsNullOrWhiteSpace(ViewModel.NewRuleName))
        {
            ViewModel.NewRuleName = $"应用 ({selected.Count} 个: {selected[0].Name} 等)";
        }
    }
}
