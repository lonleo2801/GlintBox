using System.Windows.Controls;
using System.Windows.Threading;
using GlintBox.App.ViewModels;

namespace GlintBox.App.Views;

public partial class LogsPage : Page
{
    public LogsViewModel ViewModel { get; }

    public LogsPage(LogsViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        viewModel.BatchAppended += () =>
        {
            if (ViewModel.AutoScroll && IsVisible && LogsListBox.Items.Count > 0)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (LogsListBox.Items.Count > 0)
                    {
                        LogsListBox.ScrollIntoView(LogsListBox.Items[^1]);
                    }
                });
            }
        };
    }
}
