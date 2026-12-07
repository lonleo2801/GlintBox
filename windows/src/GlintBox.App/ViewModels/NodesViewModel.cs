using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GlintBox.App.Helpers;
using GlintBox.Core.Models;
using GlintBox.Core.Parsers;
using GlintBox.Core.Runtime;

namespace GlintBox.App.ViewModels;

public partial class NodeItemViewModel : ObservableObject
{
    public NodeProfile Model { get; }

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isClaudeDedicated;
    [ObservableProperty] private bool _isStarred;
    [ObservableProperty] private int? _latencyMs;
    [ObservableProperty] private double? _speedMbps;

    public string Id => Model.Id;
    public string Name => Model.Name;
    public string ServerSummary => $"{Model.Server}:{Model.Port}";
    public string ProtocolText => Model.Protocol.ToString().ToUpperInvariant();
    public string RegionDisplay => Model.RegionDisplay ?? "未识别地区";
    public string LatencyText => ByteFormatHelper.FormatLatency(LatencyMs);
    public string SpeedText => SpeedMbps.HasValue ? $"{SpeedMbps.Value:F1} MB/s" : "-";

    public NodeItemViewModel(NodeProfile model, bool isActive, bool isClaude)
    {
        Model = model;
        _isActive = isActive;
        _isClaudeDedicated = isClaude;
        _isStarred = model.IsStarred;
        _latencyMs = model.LastLatencyMs;
        _speedMbps = model.LastSpeedMbps;
    }

    public void SyncFromModel(bool isActive, bool isClaude)
    {
        IsActive = isActive;
        IsClaudeDedicated = isClaude;
        IsStarred = Model.IsStarred;
        LatencyMs = Model.LastLatencyMs;
        SpeedMbps = Model.LastSpeedMbps;
        OnPropertyChanged(nameof(LatencyText));
        OnPropertyChanged(nameof(SpeedText));
        OnPropertyChanged(nameof(RegionDisplay));
    }
}

public partial class SubscriptionItemViewModel : ObservableObject
{
    public SubscriptionProfile Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public string Url => Model.Url;
    public string? FormatText => string.IsNullOrWhiteSpace(Model.FormatDetected) ? null : Model.FormatDetected;
    public string UpdatedText => Model.LastUpdatedAt.HasValue ? Model.LastUpdatedAt.Value.LocalDateTime.ToString("MM-dd HH:mm") : "从未";
    public string? ErrorText => Model.LastError;

    public string UsageSummary
    {
        get
        {
            if (Model.UserInfo is null) return "无流量统计信息";
            var u = Model.UserInfo;
            var used = ByteFormatHelper.FormatBytes(u.UsedBytes);
            var exp = u.ExpireAt.HasValue ? $" · 到期 {u.ExpireAt.Value.LocalDateTime:yyyy-MM-dd}" : "";
            if (u.TotalBytes is null or <= 0)
            {
                return $"已用 {used} · 不限总量{exp}";
            }
            var total = ByteFormatHelper.FormatBytes(u.TotalBytes.Value);
            return $"已用 {used} / 总计 {total}{exp}";
        }
    }

    public double UsagePercent => Model.UserInfo?.UsagePercentage ?? 0;

    public SubscriptionItemViewModel(SubscriptionProfile model)
    {
        Model = model;
    }
}

public sealed partial class RegionChipItem : ObservableObject
{
    public string Label { get; }
    [ObservableProperty] private bool _isSelected;
    public RegionChipItem(string label, bool isSelected)
    {
        Label = label;
        _isSelected = isSelected;
    }
}

public partial class NodesViewModel : ObservableObject
{
    private readonly GlintBoxController _controller;

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _selectedRegionFilter = "全部";
    [ObservableProperty] private bool _starredFirst = true;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isRawMode;
    [ObservableProperty] private string _statusMessage = string.Empty;

    public ObservableCollection<NodeItemViewModel> FilteredNodes { get; } = new();
    public ObservableCollection<RegionChipItem> RegionFilters { get; } = new();
    public ObservableCollection<SubscriptionItemViewModel> Subscriptions { get; } = new();
    public ObservableCollection<RawProfileConfig> RawProfiles { get; } = new();

    public NodesViewModel(GlintBoxController controller)
    {
        _controller = controller;
        _controller.StateChanged += () => Dispatch(Refresh);
        _controller.AutoTestStatusChanged += msg => Dispatch(() => StatusMessage = msg);
        Refresh();
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();
    partial void OnSelectedRegionFilterChanged(string value)
    {
        foreach (var chip in RegionFilters)
        {
            chip.IsSelected = chip.Label == value;
        }
        ApplyFilter();
    }
    partial void OnStarredFirstChanged(bool value) => ApplyFilter();

    public void Refresh()
    {
        var s = _controller.State;
        IsRawMode = s.ProfileMode == ConfigProfileMode.RawJson;

        var regions = new List<string> { "全部", "已标星" };
        regions.AddRange(s.Nodes
            .Select(n => n.RegionDisplay ?? "未识别地区")
            .Distinct()
            .OrderBy(r => r));

        if (!regions.Contains(SelectedRegionFilter)) SelectedRegionFilter = "全部";
        RegionFilters.Clear();
        foreach (var r in regions)
        {
            RegionFilters.Add(new RegionChipItem(r, r == SelectedRegionFilter));
        }

        Subscriptions.Clear();
        foreach (var sub in s.Subscriptions)
        {
            Subscriptions.Add(new SubscriptionItemViewModel(sub));
        }

        RawProfiles.Clear();
        foreach (var rp in s.RawProfiles)
        {
            RawProfiles.Add(rp);
        }

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var s = _controller.State;
        var q = SearchText?.Trim() ?? string.Empty;

        var query = s.Nodes.AsEnumerable();
        if (SelectedRegionFilter == "已标星")
        {
            query = query.Where(n => n.IsStarred);
        }
        else if (SelectedRegionFilter != "全部")
        {
            query = query.Where(n => (n.RegionDisplay ?? "未识别地区") == SelectedRegionFilter);
        }

        if (!string.IsNullOrEmpty(q))
        {
            query = query.Where(n =>
                n.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                n.Server.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                n.Protocol.ToString().Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        if (StarredFirst)
        {
            query = query.OrderByDescending(n => n.IsStarred).ThenBy(n => n.Name);
        }

        FilteredNodes.Clear();
        foreach (var n in query)
        {
            FilteredNodes.Add(new NodeItemViewModel(
                n,
                s.ProfileMode == ConfigProfileMode.Managed && n.Id == s.ActiveNodeId,
                n.Id == s.ClaudePreset.DedicatedNodeId));
        }
    }

    public async Task ImportAsync(string rawText, string subUrl, string subName, bool keepRawJson, bool useProxyForSub)
    {
        if (IsBusy) return;
        IsBusy = true;
        StatusMessage = "正在导入...";
        try
        {
            var s = _controller.State;
            var addedCount = 0;
            var newlyAddedNodes = new List<NodeProfile>();
            var warnings = new List<string>();

            if (!string.IsNullOrWhiteSpace(subUrl))
            {
                var sub = new SubscriptionProfile
                {
                    Name = string.IsNullOrWhiteSpace(subName) ? "远程订阅" : subName,
                    Url = subUrl,
                    UseProxyToUpdate = useProxyForSub
                };
                var res = await _controller.SubscriptionFetcher.FetchAsync(
                    sub,
                    _controller.IsConnected ? s.MixedPort : null);

                sub.LastUpdatedAt = DateTimeOffset.Now;
                sub.FormatDetected = res.FormatDetected;
                sub.UserInfo = res.UserInfo;
                sub.LastError = res.Error;
                s.Subscriptions.Add(sub);

                if (res.Nodes.Count > 0)
                {
                    s.Nodes.AddRange(res.Nodes);
                    newlyAddedNodes.AddRange(res.Nodes);
                    addedCount += res.Nodes.Count;
                }
                if (!string.IsNullOrEmpty(res.Error)) warnings.Add(res.Error);
                warnings.AddRange(res.Warnings);
            }

            if (!string.IsNullOrWhiteSpace(rawText))
            {
                var trimmed = rawText.Trim();
                if ((trimmed.StartsWith('{') || trimmed.StartsWith('[')) && SingBoxJsonImporter.LooksLikeFullConfig(trimmed) && keepRawJson)
                {
                    var rp = new RawProfileConfig
                    {
                        Name = string.IsNullOrWhiteSpace(subName) ? $"原始配置 {s.RawProfiles.Count + 1}" : subName,
                        RawJson = trimmed
                    };
                    s.RawProfiles.Add(rp);
                    s.ActiveRawProfileId = rp.Id;
                    s.ProfileMode = ConfigProfileMode.RawJson;
                    StatusMessage = $"已导入原始 JSON 直通档案「{rp.Name}」";
                    _controller.SaveState();
                    Refresh();
                    return;
                }

                var fetchRes = new SubscriptionFetchResult();
                SubscriptionFetcher.ParsePayload(trimmed, null, fetchRes);
                if (fetchRes.Nodes.Count > 0)
                {
                    s.Nodes.AddRange(fetchRes.Nodes);
                    newlyAddedNodes.AddRange(fetchRes.Nodes);
                    addedCount += fetchRes.Nodes.Count;
                }
                if (!string.IsNullOrEmpty(fetchRes.Error)) warnings.Add(fetchRes.Error);
                warnings.AddRange(fetchRes.Warnings);
            }

            if (string.IsNullOrEmpty(s.ActiveNodeId) && s.Nodes.Count > 0)
            {
                s.ActiveNodeId = s.Nodes[0].Id;
            }
            if (addedCount > 0)
            {
                s.ProfileMode = ConfigProfileMode.Managed;
            }

            _controller.SaveState();
            Refresh();

            StatusMessage = warnings.Count > 0
                ? $"导入 {addedCount} 个节点，另有提示: {string.Join("; ", warnings.Take(3))}"
                : $"成功导入 {addedCount} 个节点";

            if (newlyAddedNodes.Count > 0 && s.AutoTest.Enabled && s.AutoTest.TestAfterImport)
            {
                _ = Task.Run(() => _controller.RunAutoNodeTestAsync("导入后自动检测", newlyAddedNodes));
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void SetRegionFilter(RegionChipItem? chip)
    {
        if (chip is not null)
        {
            SelectedRegionFilter = chip.Label;
        }
    }

    [RelayCommand]
    private async Task RefreshSubscriptionAsync(SubscriptionItemViewModel? subVm)
    {
        if (subVm is null || IsBusy) return;
        IsBusy = true;
        StatusMessage = $"正在更新订阅 {subVm.Name}...";
        try
        {
            var sub = subVm.Model;
            var res = await _controller.SubscriptionFetcher.FetchAsync(
                sub,
                _controller.IsConnected ? _controller.State.MixedPort : null);

            sub.LastUpdatedAt = DateTimeOffset.Now;
            sub.FormatDetected = res.FormatDetected;
            if (res.UserInfo is not null) sub.UserInfo = res.UserInfo;
            sub.LastError = res.Error;

            if (res.Nodes.Count > 0)
            {
                var merge = SubscriptionNodeMerger.MergeSubscriptionNodes(_controller.State, sub.Id, res.Nodes);
                if (merge.HasSubstantiveChanges)
                {
                    await _controller.ReloadIfConnectedAsync();
                    Refresh();
                    StatusMessage = string.IsNullOrEmpty(res.Error)
                        ? $"订阅「{sub.Name}」更新成功 ({merge.MergedSubscriptionNodes.Count} 个节点：+{merge.AddedCount} / -{merge.RemovedCount} / ~{merge.UpdatedCount})" +
                          (merge.ActiveNodeReplaced ? "，原节点已下架并自动切换替代节点" : "")
                        : $"订阅更新失败: {res.Error}";

                    if (_controller.State.AutoTest.Enabled && _controller.State.AutoTest.TestAfterImport)
                    {
                        _ = Task.Run(() => _controller.RunAutoNodeTestAsync("订阅更新后自动检测", merge.MergedSubscriptionNodes));
                    }
                }
                else
                {
                    _controller.SaveState();
                    Refresh();
                    StatusMessage = string.IsNullOrEmpty(res.Error)
                        ? $"订阅「{sub.Name}」节点无变化，保持当前连接"
                        : $"订阅更新失败: {res.Error}";
                }
            }
            else
            {
                _controller.SaveState();
                Refresh();
                StatusMessage = string.IsNullOrEmpty(res.Error)
                    ? $"订阅「{sub.Name}」未解析到可用节点，已保留现有节点与连接"
                    : $"订阅更新失败: {res.Error}";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void DeleteSubscription(SubscriptionItemViewModel? subVm)
    {
        if (subVm is null) return;
        _controller.State.Subscriptions.RemoveAll(s => s.Id == subVm.Id);
        _controller.State.Nodes.RemoveAll(n => n.SubscriptionId == subVm.Id);
        _controller.SaveState();
        Refresh();
    }

    public void RenameSubscription(SubscriptionItemViewModel? subVm, string? newName)
    {
        if (subVm is null || string.IsNullOrWhiteSpace(newName)) return;
        var trimmed = newName.Trim();
        if (string.Equals(subVm.Model.Name, trimmed, StringComparison.Ordinal)) return;
        subVm.Model.Name = trimmed;
        _controller.SaveState();
        Refresh();
        StatusMessage = $"订阅已重命名为「{trimmed}」";
    }

    public void RenameRawProfile(RawProfileConfig? profile, string? newName)
    {
        if (profile is null || string.IsNullOrWhiteSpace(newName)) return;
        var trimmed = newName.Trim();
        if (string.Equals(profile.Name, trimmed, StringComparison.Ordinal)) return;
        profile.Name = trimmed;
        _controller.SaveState();
        Refresh();
        StatusMessage = $"原始配置档案已重命名为「{trimmed}」";
    }

    [RelayCommand]
    private async Task SelectAsMainAsync(NodeItemViewModel? nodeVm)
    {
        if (nodeVm is null) return;
        await _controller.SwitchActiveNodeAsync(nodeVm.Id);
        Refresh();
        StatusMessage = $"已切换主代理节点: {nodeVm.Name}";
    }

    [RelayCommand]
    private async Task SelectAsClaudeAsync(NodeItemViewModel? nodeVm)
    {
        if (nodeVm is null) return;
        _controller.State.ClaudePreset.Enabled = true;
        _controller.State.ClaudePreset.DedicatedNodeId = nodeVm.Id;
        await _controller.ReloadIfConnectedAsync();
        Refresh();
        var warn = RegionDetector.GetClaudeRegionWarning(nodeVm.Model.RegionCode, nodeVm.Name);
        StatusMessage = warn ?? $"已将「{nodeVm.Name}」设为 Claude 专用节点";
    }

    [RelayCommand]
    private void ToggleStar(NodeItemViewModel? nodeVm)
    {
        if (nodeVm is null) return;
        nodeVm.Model.IsStarred = !nodeVm.Model.IsStarred;
        _controller.SaveState();
        ApplyFilter();
    }

    [RelayCommand]
    private async Task TestLatencyAllAsync()
    {
        if (IsBusy || FilteredNodes.Count == 0) return;
        IsBusy = true;
        StatusMessage = $"正在并发检测 {FilteredNodes.Count} 个节点延迟...";
        try
        {
            var targets = FilteredNodes.Select(f => f.Model).ToList();
            await _controller.Diagnostics.TestNodesLatencyAsync(targets, _controller.State, node =>
            {
                Dispatch(() =>
                {
                    var vm = FilteredNodes.FirstOrDefault(x => x.Id == node.Id);
                    vm?.SyncFromModel(node.Id == _controller.State.ActiveNodeId, node.Id == _controller.State.ClaudePreset.DedicatedNodeId);
                });
            });
            _controller.SaveState();
            StatusMessage = "延迟检测完成";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DetectRegionsAllAsync()
    {
        if (IsBusy || FilteredNodes.Count == 0) return;
        IsBusy = true;
        StatusMessage = $"正在通过真实出口探测 {FilteredNodes.Count} 个节点的归属地区与纯净度...";
        try
        {
            var targets = FilteredNodes.Select(f => f.Model).ToList();
            var detectedCount = await _controller.Diagnostics.DetectNodesRealRegionAsync(targets, _controller.State, node =>
            {
                Dispatch(() =>
                {
                    var vm = FilteredNodes.FirstOrDefault(x => x.Id == node.Id);
                    vm?.SyncFromModel(node.Id == _controller.State.ActiveNodeId, node.Id == _controller.State.ClaudePreset.DedicatedNodeId);
                });
            });
            _controller.SaveState();
            Refresh();
            StatusMessage = $"真实出口地区探测完成：成功识别 {detectedCount}/{targets.Count} 个节点";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestSingleSpeedAsync(NodeItemViewModel? nodeVm)
    {
        if (nodeVm is null || IsBusy) return;
        IsBusy = true;
        StatusMessage = $"正在对「{nodeVm.Name}」进行真实下载测速...";
        try
        {
            var mbps = await _controller.Diagnostics.TestNodeSpeedSerialAsync(nodeVm.Model, _controller.State, cur =>
            {
                Dispatch(() => StatusMessage = $"测速中「{nodeVm.Name}」: {cur:F2} MB/s");
            });
            nodeVm.SyncFromModel(nodeVm.IsActive, nodeVm.IsClaudeDedicated);
            _controller.SaveState();
            StatusMessage = $"「{nodeVm.Name}」测速完成: {mbps:F2} MB/s";
        }
        catch (Exception ex)
        {
            StatusMessage = $"测速失败: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task TestAllSpeedSerialAsync()
    {
        if (IsBusy || FilteredNodes.Count == 0) return;
        IsBusy = true;
        try
        {
            var list = FilteredNodes.ToList();
            for (var i = 0; i < list.Count; i++)
            {
                var vm = list[i];
                StatusMessage = $"串行真网速检测 ({i + 1}/{list.Count}): {vm.Name}...";
                try
                {
                    await _controller.Diagnostics.TestNodeSpeedSerialAsync(vm.Model, _controller.State);
                    vm.SyncFromModel(vm.IsActive, vm.IsClaudeDedicated);
                }
                catch
                {
                }
            }
            _controller.SaveState();
            StatusMessage = "全部节点串行测速完成";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CopyShareLink(NodeItemViewModel? nodeVm)
    {
        if (nodeVm is null) return;
        var link = ShareLinkParser.ToShareLink(nodeVm.Model);
        if (!string.IsNullOrEmpty(link))
        {
            Clipboard.SetText(link);
            StatusMessage = $"已复制「{nodeVm.Name}」分享链接到剪贴板";
        }
    }

    [RelayCommand]
    private void ExportAllLinks()
    {
        var links = _controller.State.Nodes
            .Select(ShareLinkParser.ToShareLink)
            .Where(s => !string.IsNullOrEmpty(s))
            .ToList();
        if (links.Count == 0)
        {
            StatusMessage = "没有可导出的节点";
            return;
        }
        Clipboard.SetText(string.Join(Environment.NewLine, links!));
        StatusMessage = $"已复制全部 {links.Count} 条节点分享链接到剪贴板";
    }

    [RelayCommand]
    private void DeleteNode(NodeItemViewModel? nodeVm)
    {
        if (nodeVm is null) return;
        _controller.State.Nodes.RemoveAll(n => n.Id == nodeVm.Id);
        if (_controller.State.ActiveNodeId == nodeVm.Id)
        {
            _controller.State.ActiveNodeId = _controller.State.Nodes.FirstOrDefault()?.Id;
        }
        if (_controller.State.ClaudePreset.DedicatedNodeId == nodeVm.Id)
        {
            _controller.State.ClaudePreset.DedicatedNodeId = null;
        }
        _controller.SaveState();
        Refresh();
    }

    public async Task SaveEditedNodeAsync()
    {
        var res = await _controller.ReloadIfConnectedAsync();
        Refresh();
        StatusMessage = res.Success ? "节点参数已保存并生效" : $"保存成功，但重载失败: {res.ErrorMessage}";
    }

    [RelayCommand]
    private async Task ActivateRawProfileAsync(RawProfileConfig? raw)
    {
        if (raw is null) return;
        _controller.State.ActiveRawProfileId = raw.Id;
        _controller.State.ProfileMode = ConfigProfileMode.RawJson;
        await _controller.ReloadIfConnectedAsync();
        Refresh();
        StatusMessage = $"已切换为原始 JSON 档案: {raw.Name}";
    }

    [RelayCommand]
    private async Task SwitchToManagedModeAsync()
    {
        _controller.State.ProfileMode = ConfigProfileMode.Managed;
        await _controller.ReloadIfConnectedAsync();
        Refresh();
        StatusMessage = "已切换为 GlintBox 统一托管模式";
    }

    [RelayCommand]
    private void DeleteRawProfile(RawProfileConfig? raw)
    {
        if (raw is null) return;
        _controller.State.RawProfiles.RemoveAll(r => r.Id == raw.Id);
        if (_controller.State.ActiveRawProfileId == raw.Id)
        {
            _controller.State.ActiveRawProfileId = _controller.State.RawProfiles.FirstOrDefault()?.Id;
            if (_controller.State.ActiveRawProfileId is null)
            {
                _controller.State.ProfileMode = ConfigProfileMode.Managed;
            }
        }
        _controller.SaveState();
        Refresh();
    }

    private static void Dispatch(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess()) action();
        else disp.BeginInvoke(action);
    }
}
