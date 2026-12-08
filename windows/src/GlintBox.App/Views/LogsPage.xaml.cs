using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using GlintBox.App.ViewModels;

namespace GlintBox.App.Views;

public partial class LogsPage : Page
{
    private int _layoutMode = -1;

    public LogsViewModel ViewModel { get; }

    public LogsPage(LogsViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        Loaded += (_, _) => UpdateToolbarLayout(ToolbarGrid.ActualWidth);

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

    private void OnToolbarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateToolbarLayout(e.NewSize.Width);
    }

    private void UpdateToolbarLayout(double width)
    {
        if (width <= 0) return;

        var mode = width >= 1040 ? 0 : (width >= 520 ? 1 : 2);
        if (mode == _layoutMode) return;
        _layoutMode = mode;

        if (mode == 0)
        {
            Grid.SetRow(FilterPanel, 0);
            Grid.SetColumn(FilterPanel, 0);
            Grid.SetColumnSpan(FilterPanel, 1);
            FilterPanel.Margin = new Thickness(0);

            Grid.SetRow(SearchBox, 0);
            Grid.SetColumn(SearchBox, 1);
            Grid.SetColumnSpan(SearchBox, 1);
            SearchBox.Margin = new Thickness(12, 0, 12, 0);

            Grid.SetRow(ActionsPanel, 0);
            Grid.SetColumn(ActionsPanel, 2);
            Grid.SetColumnSpan(ActionsPanel, 1);
            ActionsPanel.Margin = new Thickness(0);
        }
        else if (mode == 1)
        {
            Grid.SetRow(FilterPanel, 0);
            Grid.SetColumn(FilterPanel, 0);
            Grid.SetColumnSpan(FilterPanel, 3);
            FilterPanel.Margin = new Thickness(0, 0, 0, 6);

            Grid.SetRow(SearchBox, 1);
            Grid.SetColumn(SearchBox, 0);
            Grid.SetColumnSpan(SearchBox, 2);
            SearchBox.Margin = new Thickness(0, 0, 10, 0);

            Grid.SetRow(ActionsPanel, 1);
            Grid.SetColumn(ActionsPanel, 2);
            Grid.SetColumnSpan(ActionsPanel, 1);
            ActionsPanel.Margin = new Thickness(0);
        }
        else
        {
            Grid.SetRow(FilterPanel, 0);
            Grid.SetColumn(FilterPanel, 0);
            Grid.SetColumnSpan(FilterPanel, 3);
            FilterPanel.Margin = new Thickness(0, 0, 0, 6);

            Grid.SetRow(SearchBox, 1);
            Grid.SetColumn(SearchBox, 0);
            Grid.SetColumnSpan(SearchBox, 3);
            SearchBox.Margin = new Thickness(0, 0, 0, 6);

            Grid.SetRow(ActionsPanel, 2);
            Grid.SetColumn(ActionsPanel, 0);
            Grid.SetColumnSpan(ActionsPanel, 3);
            ActionsPanel.Margin = new Thickness(0);
        }
    }
}
