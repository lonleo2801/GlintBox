using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GlintBox.App.Helpers;
using GlintBox.Core.Models;
using GlintBox.Core.Runtime;

namespace GlintBox.App.ViewModels;

public partial class ConnectionsViewModel : ObservableObject
{
    private readonly GlintBoxController _controller;
    private IReadOnlyList<ActiveConnectionItem> _latestSnapshot = Array.Empty<ActiveConnectionItem>();
    private bool _isViewActive;

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private int _totalCount;
    [ObservableProperty] private string _totalTrafficText = "↑ 0 B  |  ↓ 0 B";
    [ObservableProperty] private string _statusMessage = string.Empty;

    public ObservableCollection<ActiveConnectionItem> FilteredConnections { get; } = new();

    public ConnectionsViewModel(GlintBoxController controller)
    {
        _controller = controller;
        _controller.ConnectionsUpdated += (list, up, down) =>
        {
            _latestSnapshot = list;
            if (!_isViewActive || IsPaused) return;
            Dispatch(() =>
            {
                TotalTrafficText = $"↑ {ByteFormatHelper.FormatBytes(up)}  |  ↓ {ByteFormatHelper.FormatBytes(down)}";
                ApplyFilter();
            });
        };
    }

    public void SetViewActive(bool active)
    {
        _isViewActive = active;
        if (active)
        {
            _latestSnapshot = _controller.GetConnectionsSnapshot();
            TotalTrafficText = $"↑ {ByteFormatHelper.FormatBytes(_controller.TotalUploadBytes)}  |  ↓ {ByteFormatHelper.FormatBytes(_controller.TotalDownloadBytes)}";
            ApplyFilter();
        }
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var q = SearchText?.Trim() ?? string.Empty;
        var items = string.IsNullOrEmpty(q)
            ? _latestSnapshot
            : _latestSnapshot.Where(c =>
                c.Host.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.DestinationIp.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Rule.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Outbound.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        FilteredConnections.Clear();
        foreach (var item in items) FilteredConnections.Add(item);
        TotalCount = items.Count;
    }

    [RelayCommand]
    private async Task CloseConnectionAsync(ActiveConnectionItem? item)
    {
        if (item is null) return;
        await _controller.ClashApi.CloseConnectionAsync(item.Id);
    }

    [RelayCommand]
    private async Task CloseAllConnectionsAsync()
    {
        await _controller.ClashApi.CloseAllConnectionsAsync();
        StatusMessage = "已请求断开所有活跃连接";
    }

    public async Task AddDomainRuleAsync(ActiveConnectionItem? item, RuleActionType action)
    {
        if (item is null) return;
        var target = !string.IsNullOrWhiteSpace(item.Host) ? item.Host : item.DestinationIp;
        if (string.IsNullOrWhiteSpace(target)) return;
        await _controller.AddRuleFromConnectionAsync(target, null, action, addToKillSwitchInstead: false);
        StatusMessage = $"已将 {target} 加入「{action}」规则并热生效";
    }

    public async Task AddProcessRuleAsync(ActiveConnectionItem? item, RuleActionType action)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.ProcessPath))
        {
            StatusMessage = "该连接未报告完整进程路径，无法按进程加规则";
            return;
        }
        await _controller.AddRuleFromConnectionAsync(null, item.ProcessPath, action, addToKillSwitchInstead: false);
        StatusMessage = $"已将 {item.ProcessName} 加入「{action}」规则并热生效";
    }

    public async Task AddToKillSwitchAsync(ActiveConnectionItem? item, bool byProcess)
    {
        if (item is null) return;
        if (byProcess && !string.IsNullOrWhiteSpace(item.ProcessPath))
        {
            await _controller.AddRuleFromConnectionAsync(null, item.ProcessPath, RuleActionType.Proxy, addToKillSwitchInstead: true);
            StatusMessage = $"已将进程 {item.ProcessName} 加入 WFP 断网保护";
        }
        else
        {
            var target = !string.IsNullOrWhiteSpace(item.Host) ? item.Host : item.DestinationIp;
            if (!string.IsNullOrWhiteSpace(target))
            {
                await _controller.AddRuleFromConnectionAsync(target, null, RuleActionType.Proxy, addToKillSwitchInstead: true);
                StatusMessage = $"已将 {target} 加入 WFP 断网保护";
            }
        }
    }

    private static void Dispatch(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess()) action();
        else disp.BeginInvoke(action);
    }
}
