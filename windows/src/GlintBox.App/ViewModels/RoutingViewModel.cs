using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using GlintBox.Core.Config;
using GlintBox.Core.Models;
using GlintBox.Core.Runtime;

namespace GlintBox.App.ViewModels;

public partial class RoutingViewModel : ObservableObject
{
    private readonly GlintBoxController _controller;

    [ObservableProperty] private RoutingMode _selectedRoutingMode;
    [ObservableProperty] private string _ruleSetMirrorPrefix = string.Empty;
    [ObservableProperty] private bool _isUpdatingRuleSets;
    [ObservableProperty] private string _ruleSetStatus = string.Empty;

    [ObservableProperty] private string _newRuleName = string.Empty;
    [ObservableProperty] private RuleMatchType _newMatchType = RuleMatchType.DomainSuffix;
    [ObservableProperty] private string _newPattern = string.Empty;
    [ObservableProperty] private RuleActionType _newAction = RuleActionType.Proxy;
    [ObservableProperty] private string? _newTargetNodeId;

    [ObservableProperty] private string _testDomainOrIp = "google.com";
    [ObservableProperty] private string _testProcess = string.Empty;
    [ObservableProperty] private string _testResultSummary = string.Empty;
    [ObservableProperty] private string _testResultWarnings = string.Empty;

    public ObservableCollection<RuleSetDefinition> RuleSets { get; } = new();
    public ObservableCollection<CustomRule> CustomRules { get; } = new();
    public ObservableCollection<NodeOption> NodeOptions { get; } = new();

    public Array MatchTypes => Enum.GetValues(typeof(RuleMatchType));
    public Array ActionTypes => Enum.GetValues(typeof(RuleActionType));
    public Array RoutingModes => Enum.GetValues(typeof(RoutingMode));

    public RoutingViewModel(GlintBoxController controller)
    {
        _controller = controller;
        _controller.StateChanged += () => Dispatch(Refresh);
        Refresh();
    }

    public void Refresh()
    {
        var s = _controller.State;
        SelectedRoutingMode = s.RoutingMode;
        RuleSetMirrorPrefix = s.RuleSetMirrorPrefix ?? string.Empty;

        RuleSets.Clear();
        foreach (var rs in s.RuleSets) RuleSets.Add(rs);

        CustomRules.Clear();
        foreach (var cr in s.CustomRules.OrderBy(r => r.Order)) CustomRules.Add(cr);

        NodeOptions.Clear();
        foreach (var n in s.Nodes) NodeOptions.Add(new NodeOption(n.Id, n.Name));
    }

    [RelayCommand]
    private async Task ApplyRoutingModeAsync()
    {
        await _controller.SwitchRoutingModeAsync(SelectedRoutingMode);
        RuleSetStatus = $"已切换分流模式: {SelectedRoutingMode}";
    }

    [RelayCommand]
    private async Task UpdateRuleSetsAsync()
    {
        if (IsUpdatingRuleSets) return;
        IsUpdatingRuleSets = true;
        RuleSetStatus = "正在更新 .srs 规则集...";
        try
        {
            _controller.State.RuleSetMirrorPrefix = string.IsNullOrWhiteSpace(RuleSetMirrorPrefix) ? null : RuleSetMirrorPrefix.Trim();
            _controller.SaveState();

            var (updated, errs) = await _controller.RuleSets.UpdateAllAsync(
                _controller.State,
                _controller.IsConnected,
                _controller.State.MixedPort);

            await _controller.ReloadIfConnectedAsync();
            Refresh();
            RuleSetStatus = errs.Count > 0
                ? $"已更新 {updated} 个规则集，部分失败: {string.Join("; ", errs.Take(2))}"
                : $"全部 {updated} 个 .srs 规则集更新完成";
        }
        finally
        {
            IsUpdatingRuleSets = false;
        }
    }

    [RelayCommand]
    private async Task AddRuleAsync()
    {
        if (string.IsNullOrWhiteSpace(NewPattern))
        {
            RuleSetStatus = "请填写匹配内容 (域名/IP/进程名/地区代码)";
            return;
        }

        var order = _controller.State.CustomRules.Count > 0
            ? _controller.State.CustomRules.Max(r => r.Order) + 1
            : 1;

        var rule = new CustomRule
        {
            Order = order,
            Name = string.IsNullOrWhiteSpace(NewRuleName) ? $"{NewMatchType}: {NewPattern}" : NewRuleName.Trim(),
            MatchType = NewMatchType,
            Pattern = NewPattern.Trim(),
            Action = NewAction,
            TargetNodeId = NewTargetNodeId
        };

        _controller.State.CustomRules.Add(rule);
        NewRuleName = string.Empty;
        NewPattern = string.Empty;
        await _controller.ReloadIfConnectedAsync();
        Refresh();
        RuleSetStatus = $"已添加规则「{rule.Name}」";
    }

    [RelayCommand]
    private async Task DeleteRuleAsync(CustomRule? rule)
    {
        if (rule is null) return;
        _controller.State.CustomRules.RemoveAll(r => r.Id == rule.Id);
        await _controller.ReloadIfConnectedAsync();
        Refresh();
    }

    [RelayCommand]
    private async Task MoveRuleUpAsync(CustomRule? rule)
    {
        if (rule is null) return;
        var ordered = _controller.State.CustomRules.OrderBy(r => r.Order).ToList();
        var idx = ordered.FindIndex(r => r.Id == rule.Id);
        if (idx <= 0) return;

        (ordered[idx - 1], ordered[idx]) = (ordered[idx], ordered[idx - 1]);
        for (var i = 0; i < ordered.Count; i++) ordered[i].Order = i + 1;
        _controller.State.CustomRules = ordered;
        await _controller.ReloadIfConnectedAsync();
        Refresh();
    }

    [RelayCommand]
    private async Task MoveRuleDownAsync(CustomRule? rule)
    {
        if (rule is null) return;
        var ordered = _controller.State.CustomRules.OrderBy(r => r.Order).ToList();
        var idx = ordered.FindIndex(r => r.Id == rule.Id);
        if (idx < 0 || idx >= ordered.Count - 1) return;

        (ordered[idx], ordered[idx + 1]) = (ordered[idx + 1], ordered[idx]);
        for (var i = 0; i < ordered.Count; i++) ordered[i].Order = i + 1;
        _controller.State.CustomRules = ordered;
        await _controller.ReloadIfConnectedAsync();
        Refresh();
    }

    [RelayCommand]
    private void SimulateHit()
    {
        var res = RuleSimulator.Evaluate(_controller.State, new RuleTestInput
        {
            DomainOrIp = TestDomainOrIp,
            ProcessNameOrPath = TestProcess
        });

        TestResultSummary = $"命中规则: {res.MatchedRule}\n执行动作: {res.Action}\n目标出站: {res.TargetOutbound}\nDNS 解析: {res.DnsServer}";
        TestResultWarnings = res.Warnings.Count > 0 ? string.Join(Environment.NewLine, res.Warnings) : string.Empty;
    }

    private static void Dispatch(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp is null || disp.CheckAccess()) action();
        else disp.BeginInvoke(action);
    }
}
