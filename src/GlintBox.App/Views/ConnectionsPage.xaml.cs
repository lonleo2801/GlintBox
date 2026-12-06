using System.Windows;
using System.Windows.Controls;
using GlintBox.App.ViewModels;
using GlintBox.Core.Models;

namespace GlintBox.App.Views;

public partial class ConnectionsPage : Page
{
    public ConnectionsViewModel ViewModel { get; }

    public ConnectionsPage(ConnectionsViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
        IsVisibleChanged += (_, _) => ViewModel.SetViewActive(IsVisible);
    }

    private ActiveConnectionItem? Current => ConnectionsGrid.SelectedItem as ActiveConnectionItem;

    private async void OnAddDomainDirect(object sender, RoutedEventArgs e) => await ViewModel.AddDomainRuleAsync(Current, RuleActionType.Direct);
    private async void OnAddDomainProxy(object sender, RoutedEventArgs e) => await ViewModel.AddDomainRuleAsync(Current, RuleActionType.Proxy);
    private async void OnAddDomainClaude(object sender, RoutedEventArgs e) => await ViewModel.AddDomainRuleAsync(Current, RuleActionType.Claude);
    private async void OnAddDomainReject(object sender, RoutedEventArgs e) => await ViewModel.AddDomainRuleAsync(Current, RuleActionType.Reject);

    private async void OnAddProcessDirect(object sender, RoutedEventArgs e) => await ViewModel.AddProcessRuleAsync(Current, RuleActionType.Direct);
    private async void OnAddProcessProxy(object sender, RoutedEventArgs e) => await ViewModel.AddProcessRuleAsync(Current, RuleActionType.Proxy);
    private async void OnAddProcessClaude(object sender, RoutedEventArgs e) => await ViewModel.AddProcessRuleAsync(Current, RuleActionType.Claude);
    private async void OnAddProcessKillSwitch(object sender, RoutedEventArgs e) => await ViewModel.AddToKillSwitchAsync(Current, byProcess: true);
    private async void OnCloseSelectedConnection(object sender, RoutedEventArgs e) => await ViewModel.CloseConnectionCommand.ExecuteAsync(Current);
}
