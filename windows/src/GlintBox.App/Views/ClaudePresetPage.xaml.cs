using System.Windows;
using System.Windows.Controls;
using GlintBox.App.Helpers;
using GlintBox.App.ViewModels;

namespace GlintBox.App.Views;

public partial class ClaudePresetPage : Page
{
    private Window? _hookedMainWindow;

    public ClaudePresetViewModel ViewModel { get; }

    private bool IsActivelyVisible =>
        IsVisible &&
        Application.Current?.MainWindow is { IsVisible: true, WindowState: not WindowState.Minimized };

    public ClaudePresetPage(ClaudePresetViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ClaudePresetViewModel.Enabled))
            {
                RefreshPipelineMotion();
            }
        };

        MotionHelper.EnabledChanged += _ => Dispatcher.BeginInvoke(RefreshPipelineMotion);
        Loaded += OnPageLoaded;
        Unloaded += (_, _) => RefreshPipelineMotion();
        IsVisibleChanged += (_, _) => RefreshPipelineMotion();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        var win = Window.GetWindow(this) ?? Application.Current?.MainWindow;
        if (win is not null && !ReferenceEquals(_hookedMainWindow, win))
        {
            _hookedMainWindow = win;
            win.IsVisibleChanged += (_, _) => Dispatcher.BeginInvoke(RefreshPipelineMotion);
            win.StateChanged += (_, _) => Dispatcher.BeginInvoke(RefreshPipelineMotion);
        }
        RefreshPipelineMotion();
    }

    private void RefreshPipelineMotion()
    {
        var active = ViewModel.Enabled && IsActivelyVisible;
        MotionHelper.SetFlowingDash(FlowLine1, active);
        MotionHelper.SetFlowingDash(FlowLine2, active);
        MotionHelper.SetFlowingDash(FlowLine3, active);
    }
}
