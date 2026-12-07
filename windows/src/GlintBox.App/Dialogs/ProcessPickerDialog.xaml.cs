using System.Windows;
using System.Windows.Input;
using GlintBox.Core.Models;
using GlintBox.Core.Windows;
using Wpf.Ui.Controls;

namespace GlintBox.App.Dialogs;

public partial class ProcessPickerDialog : FluentWindow
{
    private List<ProcessEntry> _all = new();
    public ProcessEntry? SelectedProcess { get; private set; }

    public ProcessPickerDialog()
    {
        InitializeComponent();
        GlintBox.App.Helpers.ThemeCoordinator.AttachGlassBackdrop(this);
        LoadProcesses();
    }

    private void LoadProcesses()
    {
        _all = ProcessInspector.GetRunningApplications();
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var q = SearchBox.Text?.Trim() ?? string.Empty;
        var filtered = string.IsNullOrEmpty(q)
            ? _all
            : _all.Where(p =>
                p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                (p.ExecutablePath?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        ProcessGrid.ItemsSource = filtered;
    }

    private void OnSearchChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => ApplyFilter();
    private void OnRefresh(object sender, RoutedEventArgs e) => LoadProcesses();

    private void OnGridDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ProcessGrid.SelectedItem is ProcessEntry entry)
        {
            SelectedProcess = entry;
            DialogResult = true;
            Close();
        }
    }

    private void OnSelect(object sender, RoutedEventArgs e)
    {
        if (ProcessGrid.SelectedItem is ProcessEntry entry)
        {
            SelectedProcess = entry;
            DialogResult = true;
            Close();
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
