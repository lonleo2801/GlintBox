using System.Windows.Controls;
using GlintBox.App.ViewModels;

namespace GlintBox.App.Views;

public partial class DnsPage : Page
{
    public DnsViewModel ViewModel { get; }

    public DnsPage(DnsViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        InitializeComponent();
    }
}
