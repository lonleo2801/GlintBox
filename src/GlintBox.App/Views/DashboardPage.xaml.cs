using System.Windows;
using System.Windows.Controls;
using GlintBox.App.Dialogs;
using GlintBox.App.Helpers;
using GlintBox.App.ViewModels;
using GlintBox.Core.Models;
using GlintBox.Core.Parsers;

namespace GlintBox.App.Views;

public partial class DashboardPage : Page
{
    private readonly NodesViewModel _nodesViewModel;
    private Window? _hookedMainWindow;
    private IReadOnlyList<TrafficSample>? _lastSamples;
    private TrafficSample? _lastSample;

    public DashboardViewModel ViewModel { get; }

    private bool IsActivelyVisible =>
        IsVisible &&
        Application.Current?.MainWindow is { IsVisible: true, WindowState: not WindowState.Minimized };

    public DashboardPage(DashboardViewModel viewModel, NodesViewModel nodesViewModel)
    {
        ViewModel = viewModel;
        _nodesViewModel = nodesViewModel;
        DataContext = viewModel;
        InitializeComponent();

        viewModel.TrafficUpdated += (samples, latest) =>
        {
            _lastSamples = samples;
            _lastSample = latest;
            if (!IsActivelyVisible) return;
            SpeedChart.UpdateSamples(samples, latest);
        };

        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(DashboardViewModel.IsConnected) or nameof(DashboardViewModel.IsTunConnected))
            {
                RefreshMotionState();
            }
        };

        MotionHelper.EnabledChanged += _ => Dispatcher.BeginInvoke(RefreshMotionState);
        Loaded += OnPageLoaded;
        Unloaded += (_, _) => RefreshMotionState();
        IsVisibleChanged += (_, _) => OnActivityChanged();
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        var win = Window.GetWindow(this) ?? Application.Current?.MainWindow;
        if (win is not null && !ReferenceEquals(_hookedMainWindow, win))
        {
            _hookedMainWindow = win;
            win.IsVisibleChanged += (_, _) => Dispatcher.BeginInvoke(OnActivityChanged);
            win.StateChanged += (_, _) => Dispatcher.BeginInvoke(OnActivityChanged);
        }
        OnActivityChanged();
    }

    private void OnActivityChanged()
    {
        RefreshMotionState();
        if (IsActivelyVisible && _lastSamples is not null && _lastSample is not null)
        {
            SpeedChart.UpdateSamples(_lastSamples, _lastSample);
        }
    }

    private void RefreshMotionState()
    {
        MotionHelper.SetPulse(HeroPulseHalo, ViewModel.IsConnected && IsActivelyVisible);
    }

    private MainWindow? ResolveMainWindow() =>
        (Window.GetWindow(this) as MainWindow) ?? (Application.Current?.MainWindow as MainWindow);

    private void OnNavigateToNodes(object sender, RoutedEventArgs e) => ResolveMainWindow()?.NavigateToTag("Nodes");
    private void OnNavigateToClaude(object sender, RoutedEventArgs e) => ResolveMainWindow()?.NavigateToTag("Claude");
    private void OnNavigateToSettings(object sender, RoutedEventArgs e) => ResolveMainWindow()?.NavigateToTag("Settings");
    private void OnNavigateToKillSwitch(object sender, RoutedEventArgs e) => ResolveMainWindow()?.NavigateToTag("KillSwitch");

    private async void OnOpenImportFromDashboard(object sender, RoutedEventArgs e)
    {
        await OpenImportDialogAsync();
    }

    private async void OnQuickClipboardImport(object sender, RoutedEventArgs e)
    {
        var clip = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : string.Empty;
        if (string.IsNullOrWhiteSpace(clip))
        {
            await OpenImportDialogAsync();
            return;
        }

        if ((clip.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
             clip.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
            !clip.Contains('\n'))
        {
            ViewModel.ErrorBanner = string.Empty;
            await _nodesViewModel.ImportAsync(string.Empty, clip, string.Empty, keepRawJson: false, useProxyForSub: false);
            if (!ViewModel.HasNodes && !string.IsNullOrWhiteSpace(_nodesViewModel.StatusMessage))
            {
                ViewModel.ErrorBanner = _nodesViewModel.StatusMessage;
            }
            return;
        }

        var probe = new SubscriptionFetchResult();
        SubscriptionFetcher.ParsePayload(clip, null, probe);
        if (probe.Nodes.Count > 0 || ((clip.StartsWith('{') || clip.StartsWith('[')) && SingBoxJsonImporter.LooksLikeFullConfig(clip)))
        {
            ViewModel.ErrorBanner = string.Empty;
            await _nodesViewModel.ImportAsync(clip, string.Empty, string.Empty, keepRawJson: true, useProxyForSub: false);
            return;
        }

        await OpenImportDialogAsync(prefillText: clip);
    }

    private async Task OpenImportDialogAsync(string? prefillText = null)
    {
        var dlg = new ImportDialog { Owner = Window.GetWindow(this) };
        if (!string.IsNullOrWhiteSpace(prefillText))
        {
            dlg.ContentBox.Text = prefillText;
        }

        if (dlg.ShowDialog() == true)
        {
            ViewModel.ErrorBanner = string.Empty;
            await _nodesViewModel.ImportAsync(
                dlg.ContentText,
                dlg.SubscriptionUrl,
                dlg.SubscriptionName,
                dlg.KeepAsRawJsonProfile,
                dlg.UseProxyForSubscription);

            if (!ViewModel.HasNodes && !string.IsNullOrWhiteSpace(_nodesViewModel.StatusMessage))
            {
                ViewModel.ErrorBanner = _nodesViewModel.StatusMessage;
            }
        }
    }
}
