using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using GlintBox.App.ViewModels;

namespace GlintBox.App.Views;

public partial class RemoteDesktopPage : Page
{
    private readonly RemoteDesktopViewModel _viewModel;
    private bool _syncingToken;

    public RemoteDesktopPage(RemoteDesktopViewModel viewModel)
    {
        _viewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();

        SyncPasswordBoxFromVm();
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
    }

    private void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        SyncPasswordBoxFromVm();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RemoteDesktopViewModel.RelayAccessToken))
        {
            SyncPasswordBoxFromVm();
        }
    }

    private void OnRelayTokenPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingToken) return;
        _syncingToken = true;
        try
        {
            _viewModel.RelayAccessToken = RelayTokenPasswordBox.Password;
        }
        finally
        {
            _syncingToken = false;
        }
    }

    private void SyncPasswordBoxFromVm()
    {
        if (_syncingToken || RelayTokenPasswordBox is null) return;
        var target = _viewModel.RelayAccessToken ?? string.Empty;
        if (string.Equals(RelayTokenPasswordBox.Password, target, StringComparison.Ordinal)) return;

        _syncingToken = true;
        try
        {
            RelayTokenPasswordBox.Password = target;
        }
        finally
        {
            _syncingToken = false;
        }
    }
}
