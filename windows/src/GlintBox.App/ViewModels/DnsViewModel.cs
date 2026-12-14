using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GlintBox.Core.Config;
using GlintBox.Core.Models;
using GlintBox.Core.Runtime;

namespace GlintBox.App.ViewModels;

public partial class DnsViewModel : ObservableObject
{
    private readonly GlintBoxController _controller;
    private bool _isLoadingState;

    [ObservableProperty] private bool _dnsEnabled;
    [ObservableProperty] private string _bootstrapDns = "223.5.5.5";
    [ObservableProperty] private string _domesticDns = "223.5.5.5";
    [ObservableProperty] private string _domesticDnsType = "udp";
    [ObservableProperty] private string _remoteDns = "https://1.1.1.1/dns-query";
    [ObservableProperty] private string _finalDnsTarget = "remote";
    [ObservableProperty] private int _queryTimeoutSeconds = 5;
    [ObservableProperty] private string _clientSubnet = string.Empty;
    [ObservableProperty] private int _sniffTimeoutMs = 300;
    [ObservableProperty] private bool _reverseMapping = true;
    [ObservableProperty] private bool _disableCache;
    [ObservableProperty] private bool _disableExpire;
    [ObservableProperty] private bool _enableOptimisticCache;
    [ObservableProperty] private bool _enableFakeIpInTun;
    [ObservableProperty] private bool _tunStrictRoute = true;
    [ObservableProperty] private string _fakeIpInet4Range = "198.18.0.0/15";
    [ObservableProperty] private string _fakeIpInet6Range = "fc00::/18";
    [ObservableProperty] private string _fakeIpExcludeDomainsText = string.Empty;
    [ObservableProperty] private string _forceDomesticDnsDomainsText = string.Empty;
    [ObservableProperty] private string _forceRemoteDnsDomainsText = string.Empty;
    [ObservableProperty] private string _ipv6Strategy = "prefer_ipv4";
    [ObservableProperty] private bool _enableSniff;
    [ObservableProperty] private bool _blockProxyQuic = true;
    [ObservableProperty] private string _staticHostsText = string.Empty;
    [ObservableProperty] private string _statusMessage = string.Empty;

    public string[] Ipv6Strategies { get; } = { "prefer_ipv4", "ipv4_only", "prefer_ipv6", "ipv6_only", "as_is" };
    public string[] DomesticDnsTypes { get; } = { "udp", "tcp", "https", "tls" };
    public string[] FinalDnsTargets { get; } = { "remote", "domestic" };

    public DnsViewModel(GlintBoxController controller)
    {
        _controller = controller;
        _controller.StateChanged += () => Dispatch(LoadFromState);
        LoadFromState();
    }

    partial void OnDisableCacheChanged(bool value)
    {
        if (_isLoadingState || !value) return;
        EnableOptimisticCache = false;
    }

    partial void OnDisableExpireChanged(bool value)
    {
        if (_isLoadingState || !value) return;
        EnableOptimisticCache = false;
    }

    partial void OnEnableOptimisticCacheChanged(bool value)
    {
        if (_isLoadingState || !value) return;
        DisableCache = false;
        DisableExpire = false;
    }

    public void LoadFromState()
    {
        _isLoadingState = true;
        try
        {
            var dns = _controller.State.DnsOverride;
            DnsEnabled = dns.Enabled;
            BootstrapDns = dns.BootstrapDns;
            DomesticDns = dns.DomesticDns;
            DomesticDnsType = DomesticDnsTypes.Contains(dns.DomesticDnsType) ? dns.DomesticDnsType : "udp";
            RemoteDns = dns.RemoteDns;
            FinalDnsTarget = FinalDnsTargets.Contains(dns.FinalDnsTarget) ? dns.FinalDnsTarget : "remote";
            QueryTimeoutSeconds = Math.Clamp(dns.QueryTimeoutSeconds, 2, 30);
            ClientSubnet = dns.ClientSubnet ?? string.Empty;
            SniffTimeoutMs = Math.Clamp(dns.SniffTimeoutMs, 100, 3000);
            ReverseMapping = dns.ReverseMapping;
            DisableCache = dns.DisableCache;
            DisableExpire = dns.DisableExpire;
            EnableOptimisticCache = dns.EnableOptimisticCache;
            EnableFakeIpInTun = dns.EnableFakeIpInTun;
            TunStrictRoute = dns.TunStrictRoute;
            FakeIpInet4Range = dns.FakeIpInet4Range;
            FakeIpInet6Range = dns.FakeIpInet6Range;
            FakeIpExcludeDomainsText = string.Join(Environment.NewLine, dns.FakeIpExcludeDomains);
            ForceDomesticDnsDomainsText = string.Join(Environment.NewLine, dns.ForceDomesticDnsDomains);
            ForceRemoteDnsDomainsText = string.Join(Environment.NewLine, dns.ForceRemoteDnsDomains);
            Ipv6Strategy = dns.Ipv6Strategy;
            EnableSniff = dns.EnableSniff;
            BlockProxyQuic = dns.BlockProxyQuic;
            StaticHostsText = string.Join(Environment.NewLine, dns.StaticHosts.Select(kv => $"{kv.Key}={kv.Value}"));
        }
        finally
        {
            _isLoadingState = false;
        }
    }

    [RelayCommand]
    private void ApplyDnsPreset(string presetKey)
    {
        DnsEnabled = true;
        BlockProxyQuic = true;
        switch (presetKey)
        {
            case "privacy":
                DomesticDnsType = "https";
                DomesticDns = "https://dns.alidns.com/dns-query";
                BootstrapDns = "223.5.5.5";
                RemoteDns = "https://1.1.1.1/dns-query";
                FinalDnsTarget = "remote";
                Ipv6Strategy = "prefer_ipv4";
                EnableSniff = true;
                SniffTimeoutMs = 300;
                QueryTimeoutSeconds = 6;
                ReverseMapping = true;
                DisableCache = false;
                DisableExpire = false;
                EnableOptimisticCache = true;
                EnableFakeIpInTun = false;
                StatusMessage = "已填入「DoH 全加密防污染 + 乐观缓存」预设参数，请点击「保存并应用 DNS 覆写」生效";
                break;

            case "lowlatency":
                DomesticDnsType = "udp";
                DomesticDns = "223.5.5.5";
                BootstrapDns = "223.5.5.5";
                RemoteDns = "https://dns.google/dns-query";
                FinalDnsTarget = "remote";
                Ipv6Strategy = "prefer_ipv4";
                EnableSniff = true;
                SniffTimeoutMs = 250;
                QueryTimeoutSeconds = 4;
                ReverseMapping = true;
                DisableCache = false;
                DisableExpire = false;
                EnableOptimisticCache = true;
                EnableFakeIpInTun = true;
                TunStrictRoute = true;
                StatusMessage = "已填入「TUN FakeIP 低延迟极速」预设参数，请点击「保存并应用 DNS 覆写」生效";
                break;

            default:
                DomesticDnsType = "udp";
                DomesticDns = "223.5.5.5";
                BootstrapDns = "223.5.5.5";
                RemoteDns = "https://1.1.1.1/dns-query";
                FinalDnsTarget = "remote";
                Ipv6Strategy = "prefer_ipv4";
                EnableSniff = true;
                SniffTimeoutMs = 300;
                QueryTimeoutSeconds = 5;
                ReverseMapping = true;
                DisableCache = false;
                DisableExpire = false;
                EnableOptimisticCache = false;
                EnableFakeIpInTun = false;
                StatusMessage = "已填入「智能分流 · RealIP 均衡」推荐预设参数，请点击「保存并应用 DNS 覆写」生效";
                break;
        }
    }

    [RelayCommand]
    private async Task SaveDnsAndApplyAsync()
    {
        var dns = _controller.State.DnsOverride;
        dns.Enabled = DnsEnabled;
        dns.BootstrapDns = SingBoxConfigGenerator.NormalizeBootstrapDns(BootstrapDns);
        BootstrapDns = dns.BootstrapDns;

        dns.DomesticDns = string.IsNullOrWhiteSpace(DomesticDns) ? "223.5.5.5" : DomesticDns.Trim();
        dns.DomesticDnsType = DomesticDnsType;
        dns.RemoteDns = string.IsNullOrWhiteSpace(RemoteDns) ? "https://1.1.1.1/dns-query" : RemoteDns.Trim();
        dns.FinalDnsTarget = FinalDnsTarget;
        dns.QueryTimeoutSeconds = Math.Clamp(QueryTimeoutSeconds, 2, 30);
        dns.ClientSubnet = string.IsNullOrWhiteSpace(ClientSubnet) ? null : ClientSubnet.Trim();
        dns.SniffTimeoutMs = Math.Clamp(SniffTimeoutMs, 100, 3000);
        dns.ReverseMapping = ReverseMapping;
        dns.DisableCache = DisableCache;
        dns.DisableExpire = DisableExpire;
        dns.EnableOptimisticCache = !DisableCache && !DisableExpire && EnableOptimisticCache;

        dns.EnableFakeIpInTun = EnableFakeIpInTun;
        dns.TunStrictRoute = TunStrictRoute;
        dns.FakeIpInet4Range = string.IsNullOrWhiteSpace(FakeIpInet4Range) ? "198.18.0.0/15" : FakeIpInet4Range.Trim();
        dns.FakeIpInet6Range = string.IsNullOrWhiteSpace(FakeIpInet6Range) ? "fc00::/18" : FakeIpInet6Range.Trim();
        dns.FakeIpExcludeDomains = ParseLines(FakeIpExcludeDomainsText);
        dns.ForceDomesticDnsDomains = ParseLines(ForceDomesticDnsDomainsText);
        dns.ForceRemoteDnsDomains = ParseLines(ForceRemoteDnsDomainsText);

        dns.Ipv6Strategy = Ipv6Strategy;
        dns.EnableSniff = EnableSniff;
        dns.BlockProxyQuic = BlockProxyQuic;

        dns.StaticHosts.Clear();
        foreach (var line in StaticHostsText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = line.IndexOf('=');
            if (eq > 0 && eq < line.Length - 1)
            {
                dns.StaticHosts[line[..eq].Trim()] = line[(eq + 1)..].Trim();
            }
        }

        var res = await _controller.ReloadIfConnectedAsync();
        StatusMessage = res.Success ? "DNS 覆写细节配置已保存并应用" : $"应用失败: {res.ErrorMessage}";
    }

    private static List<string> ParseLines(string text)
    {
        return (text ?? string.Empty)
            .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void Dispatch(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess()) action();
        else disp.BeginInvoke(action);
    }
}
