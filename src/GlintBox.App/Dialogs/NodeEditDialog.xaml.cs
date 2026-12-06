using System.Windows;
using GlintBox.Core.Models;
using GlintBox.Core.Parsers;
using Wpf.Ui.Controls;

namespace GlintBox.App.Dialogs;

public partial class NodeEditDialog : FluentWindow
{
    private readonly NodeProfile _node;

    public NodeEditDialog(NodeProfile node)
    {
        _node = node;
        InitializeComponent();
        GlintBox.App.Helpers.ThemeCoordinator.AttachGlassBackdrop(this);

        ProtocolHeadline.Text = $"节点协议: {node.Protocol.ToString().ToUpperInvariant()}";
        NameBox.Text = node.Name;
        ServerBox.Text = node.Server;
        PortBox.Text = node.Port.ToString();
        SniBox.Text = node.Tls.ServerName ?? string.Empty;
        FpBox.Text = node.Tls.Fingerprint ?? string.Empty;
        FlowBox.Text = node.Flow ?? string.Empty;
        HostBox.Text = node.Transport.Host ?? string.Empty;
        PathBox.Text = node.Transport.Network == "grpc"
            ? (node.Transport.ServiceName ?? string.Empty)
            : (node.Transport.Path ?? string.Empty);
        TlsEnabledCheck.IsChecked = node.Tls.Enabled;
        InsecureCheck.IsChecked = node.Tls.Insecure;

        var isHysteria2 = node.Protocol == NodeProtocol.Hysteria2;
        HysteriaBandwidthRow.Visibility = isHysteria2 ? Visibility.Visible : Visibility.Collapsed;
        UtlsFlowRow.Visibility = isHysteria2 ? Visibility.Collapsed : Visibility.Visible;
        TransportRow.Visibility = isHysteria2 ? Visibility.Collapsed : Visibility.Visible;
        UpMbpsBox.Text = node.UpMbps is > 0 ? node.UpMbps.Value.ToString() : string.Empty;
        DownMbpsBox.Text = node.DownMbps is > 0 ? node.DownMbps.Value.ToString() : string.Empty;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PortBox.Text?.Trim(), out var port) || port <= 0 || port > 65535)
        {
            System.Windows.MessageBox.Show(this, "端口号必须在 1 到 65535 之间", "输入无效",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return;
        }

        if (_node.Protocol == NodeProtocol.Hysteria2)
        {
            if (!TryParseOptionalMbps(UpMbpsBox.Text, "上传带宽 (Mbps)", out var upMbps) ||
                !TryParseOptionalMbps(DownMbpsBox.Text, "下载带宽 (Mbps)", out var downMbps))
            {
                return;
            }
            _node.UpMbps = upMbps;
            _node.DownMbps = downMbps;
        }

        _node.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? _node.Name : NameBox.Text.Trim();
        _node.Server = ServerBox.Text?.Trim() ?? _node.Server;
        _node.Port = port;
        _node.Tls.Enabled = TlsEnabledCheck.IsChecked == true;
        _node.Tls.Insecure = InsecureCheck.IsChecked == true;
        _node.Tls.ServerName = string.IsNullOrWhiteSpace(SniBox.Text) ? null : SniBox.Text.Trim();
        _node.Tls.Fingerprint = string.IsNullOrWhiteSpace(FpBox.Text) ? null : FpBox.Text.Trim();
        _node.Flow = string.IsNullOrWhiteSpace(FlowBox.Text) ? null : FlowBox.Text.Trim();
        _node.Transport.Host = string.IsNullOrWhiteSpace(HostBox.Text) ? null : HostBox.Text.Trim();

        if (_node.Transport.Network == "grpc")
            _node.Transport.ServiceName = string.IsNullOrWhiteSpace(PathBox.Text) ? null : PathBox.Text.Trim();
        else
            _node.Transport.Path = string.IsNullOrWhiteSpace(PathBox.Text) ? null : PathBox.Text.Trim();

        var (code, display) = RegionDetector.Detect(_node.Name, _node.Server);
        _node.RegionCode = code;
        _node.RegionDisplay = display;

        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private bool TryParseOptionalMbps(string? raw, string label, out int? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!int.TryParse(raw.Trim(), out var parsed) || parsed < 0 || parsed > 100000)
        {
            System.Windows.MessageBox.Show(this, $"{label} 必须为 1 到 100000 之间的整数（留空或填 0 表示自动 BBR）", "输入无效",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            return false;
        }

        value = parsed == 0 ? null : parsed;
        return true;
    }
}
