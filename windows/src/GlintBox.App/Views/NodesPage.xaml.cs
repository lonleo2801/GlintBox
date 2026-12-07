using System.Windows;
using System.Windows.Controls;
using GlintBox.App.Dialogs;
using GlintBox.App.ViewModels;
using GlintBox.Core.Models;

namespace GlintBox.App.Views;

public partial class NodesPage : Page
{
    public NodesViewModel ViewModel { get; }

    public NodesPage(NodesViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }

    private async void OnOpenImportDialog(object sender, RoutedEventArgs e)
    {
        var dlg = new ImportDialog { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
        {
            await ViewModel.ImportAsync(
                dlg.ContentText,
                dlg.SubscriptionUrl,
                dlg.SubscriptionName,
                dlg.KeepAsRawJsonProfile,
                dlg.UseProxyForSubscription);
        }
    }

    private async void OnEditNodeClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: NodeItemViewModel vm })
        {
            var dlg = new NodeEditDialog(vm.Model) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() == true)
            {
                await ViewModel.SaveEditedNodeAsync();
            }
        }
    }

    private void OnRenameSubscriptionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SubscriptionItemViewModel subVm })
        {
            var dlg = new InputPromptDialog("重命名订阅", "请输入新的订阅名称：", subVm.Name)
            {
                Owner = Window.GetWindow(this)
            };
            if (dlg.ShowDialog() == true)
            {
                ViewModel.RenameSubscription(subVm, dlg.ResultText);
            }
        }
    }

    private void OnRenameRawProfileClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RawProfileConfig profile })
        {
            var dlg = new InputPromptDialog("重命名原始配置档案", "请输入新的配置名称：", profile.Name)
            {
                Owner = Window.GetWindow(this)
            };
            if (dlg.ShowDialog() == true)
            {
                ViewModel.RenameRawProfile(profile, dlg.ResultText);
            }
        }
    }
}
