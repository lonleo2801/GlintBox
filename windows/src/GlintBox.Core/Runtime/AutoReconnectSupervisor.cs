using System.Net.NetworkInformation;
using Microsoft.Win32;
using GlintBox.Core.Models;
using GlintBox.Core.Windows;

namespace GlintBox.Core.Runtime;

public enum ReconnectStatus
{
    Disconnected,
    Connected,
    Reconnecting,
    TemporaryFailover,
    Faulted
}

public sealed class AutoReconnectSupervisor : IDisposable
{
    private readonly SingBoxProcessManager _processManager;
    private readonly ClashApiClient _clashApi;
    private readonly Func<AppState> _getState;
    private readonly Func<Task<bool>> _reconnectAction;
    private readonly Func<DateTimeOffset> _getLastActiveTrafficAt;

    private CancellationTokenSource? _monitorCts;
    private volatile bool _isArmed;
    private int _reconnectingFlag;
    private int _consecutiveFailures;
    private string? _failoverTempNodeId;
    private DateTimeOffset _lastNetworkRestartAt = DateTimeOffset.MinValue;
    private DateTimeOffset _suppressNetworkEventsUntilUtc = DateTimeOffset.MinValue;
    private string _lastPhysicalFingerprint = string.Empty;

    public ReconnectStatus Status { get; private set; } = ReconnectStatus.Disconnected;
    public string StatusDetail { get; private set; } = "未连接";

    public event Action<ReconnectStatus, string>? StatusChanged;
    public event Action<LogEntryItem>? LogMessage;

    public AutoReconnectSupervisor(
        SingBoxProcessManager processManager,
        ClashApiClient clashApi,
        Func<AppState> getState,
        Func<Task<bool>> reconnectAction,
        Func<DateTimeOffset>? getLastActiveTrafficAt = null)
    {
        _processManager = processManager;
        _clashApi = clashApi;
        _getState = getState;
        _reconnectAction = reconnectAction;
        _getLastActiveTrafficAt = getLastActiveTrafficAt ?? (() => DateTimeOffset.MinValue);

        _processManager.ProcessExitedUnexpectedly += OnKernelExitedUnexpectedly;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    public void NotifyExpectedNetworkTransition(int suppressSeconds = 12)
    {
        _suppressNetworkEventsUntilUtc = DateTimeOffset.UtcNow.AddSeconds(suppressSeconds);
        _lastPhysicalFingerprint = NetworkInterfaceGuard.CapturePhysicalNetworkFingerprint();
    }

    public void Arm()
    {
        StopMonitorLoop();
        _isArmed = true;
        _consecutiveFailures = 0;
        _failoverTempNodeId = null;
        NotifyExpectedNetworkTransition(12);
        SetStatus(ReconnectStatus.Connected, "已连接并守护原节点");

        _monitorCts = new CancellationTokenSource();
        var token = _monitorCts.Token;
        _ = Task.Run(() => HealthMonitorLoopAsync(token), token);
    }

    public void Disarm()
    {
        _isArmed = false;
        StopMonitorLoop();
        _failoverTempNodeId = null;
        _consecutiveFailures = 0;
        SetStatus(ReconnectStatus.Disconnected, "未连接");
    }

    private void StopMonitorLoop()
    {
        try
        {
            _monitorCts?.Cancel();
            _monitorCts?.Dispose();
        }
        catch { }
        _monitorCts = null;
    }

    private void OnKernelExitedUnexpectedly(int? exitCode)
    {
        if (!_isArmed || !_getState().Reconnect.AutoReconnectEnabled) return;
        Log(GlintLogLevel.Error, $"检测到内核意外退出 (ExitCode={exitCode})，触发自动重连原节点 [{GetOriginalNodeName()}]");
        _ = Task.Run(() => TriggerReconnectWithBackoffAsync("内核异常退出"));
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!_isArmed || !_getState().Reconnect.AutoReconnectEnabled) return;
        if (!e.IsAvailable)
        {
            SetStatus(ReconnectStatus.Reconnecting, "本机网络断开，等待恢复...");
            Log(GlintLogLevel.Warn, "触发重连检测：本机网络已断开，等待网络恢复后自动重连原节点...");
            return;
        }

        if (DateTimeOffset.UtcNow < _suppressNetworkEventsUntilUtc) return;
        if ((DateTimeOffset.UtcNow - _lastNetworkRestartAt).TotalSeconds < 5) return;

        _lastNetworkRestartAt = DateTimeOffset.UtcNow;
        _lastPhysicalFingerprint = NetworkInterfaceGuard.CapturePhysicalNetworkFingerprint();
        Log(GlintLogLevel.Info, "触发重连检测：系统通知网络已恢复，正在校验原节点隧道连通性...");
        _ = Task.Run(() => HandleNetworkChangeProbeAsync("网络可用性变化"));
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (!_isArmed || !_getState().Reconnect.AutoReconnectEnabled) return;
        if (DateTimeOffset.UtcNow < _suppressNetworkEventsUntilUtc) return;

        var currentFp = NetworkInterfaceGuard.CapturePhysicalNetworkFingerprint();
        if (string.Equals(currentFp, _lastPhysicalFingerprint, StringComparison.Ordinal))
        {
            // Ignore virtual/TUN interface churn such as GlintBoxTun coming up or shutting down
            return;
        }

        if ((DateTimeOffset.UtcNow - _lastNetworkRestartAt).TotalSeconds < 8)
        {
            _lastPhysicalFingerprint = currentFp;
            return;
        }

        _lastPhysicalFingerprint = currentFp;
        _lastNetworkRestartAt = DateTimeOffset.UtcNow;
        var summary = NetworkInterfaceGuard.DescribeActivePhysicalAdapters();
        Log(GlintLogLevel.Info, $"触发重连检测：物理网络接口或 IP 发生变化（当前活跃网卡: {summary}），正在校验隧道连通性...");
        _ = Task.Run(() => HandleNetworkChangeProbeAsync("物理网络切换"));
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (!_isArmed || !_getState().Reconnect.AutoReconnectEnabled) return;
        if (e.Mode == PowerModes.Resume)
        {
            NotifyExpectedNetworkTransition(8);
            Log(GlintLogLevel.Info, "触发重连检测：系统从休眠/睡眠唤醒，正在校验并在必要时恢复原节点连接...");
            _ = Task.Run(() => HandleNetworkChangeProbeAsync("休眠唤醒恢复"));
        }
    }

    private async Task HandleNetworkChangeProbeAsync(string reason)
    {
        try
        {
            await Task.Delay(2500).ConfigureAwait(false);
            if (!_isArmed || Volatile.Read(ref _reconnectingFlag) != 0) return;
            if (DateTimeOffset.UtcNow < _suppressNetworkEventsUntilUtc) return;

            var origName = GetOriginalNodeName();
            if (_processManager.IsRunning)
            {
                var state = _getState();
                if (state.RoutingMode == RoutingMode.Direct || state.Nodes.Count == 0) return;

                var activeNode = state.Nodes.FirstOrDefault(n => n.Id == state.ActiveNodeId);
                if (activeNode is not null)
                {
                    var delay = await _clashApi.TestDelayAsync(activeNode.Tag, state.Reconnect.ProbeUrl, 5000).ConfigureAwait(false);
                    if (delay > 0)
                    {
                        _consecutiveFailures = 0;
                        Log(GlintLogLevel.Info, $"校验通过（触发原因: {reason}）：原节点 [{activeNode.Name}] 仍连通 ({delay}ms)，无需重建内核。");
                        return;
                    }
                    Log(GlintLogLevel.Warn, $"触发自动重连（触发原因: {reason}）：原节点 [{activeNode.Name}] 连通性校验超时，开始重建连接...");
                }
            }
            else
            {
                Log(GlintLogLevel.Warn, $"触发自动重连（触发原因: {reason}）：内核进程未运行，开始重启原节点 [{origName}]...");
            }

            await TriggerReconnectWithBackoffAsync(reason).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task HealthMonitorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _isArmed)
        {
            var cfg = _getState().Reconnect;
            var interval = Math.Clamp(cfg.ProbeIntervalSeconds, 5, 300);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!_isArmed || !cfg.AutoReconnectEnabled || Volatile.Read(ref _reconnectingFlag) != 0) continue;

            var state = _getState();
            if (!_processManager.IsRunning)
            {
                Log(GlintLogLevel.Warn, $"触发自动重连（触发原因: 内核进程未运行）：原节点 [{GetOriginalNodeName()}]");
                await TriggerReconnectWithBackoffAsync("内核未运行").ConfigureAwait(false);
                continue;
            }

            if (state.RoutingMode == RoutingMode.Direct || state.Nodes.Count == 0)
            {
                continue;
            }

            var activeNode = state.Nodes.FirstOrDefault(n => n.Id == state.ActiveNodeId);
            if (activeNode is null) continue;

            // Never interrupt an active traffic stream or large download unless failing over back to original
            if (_failoverTempNodeId is null && (DateTimeOffset.UtcNow - _getLastActiveTrafficAt()).TotalSeconds < 15)
            {
                _consecutiveFailures = 0;
                continue;
            }

            // If temporarily on failover backup, probe original node to restore ASAP!
            if (_failoverTempNodeId is not null)
            {
                var origDelay = await _clashApi.TestDelayAsync(activeNode.Tag, cfg.ProbeUrl, 5000, ct).ConfigureAwait(false);
                if (origDelay > 0)
                {
                    await _clashApi.SwitchProxyAsync("proxy", activeNode.Tag, ct).ConfigureAwait(false);
                    _failoverTempNodeId = null;
                    _consecutiveFailures = 0;
                    SetStatus(ReconnectStatus.Connected, $"原节点已恢复 ({origDelay}ms)，已自动切回 {activeNode.Name}");
                    Log(GlintLogLevel.Error, $"原节点 [{activeNode.Name}] 已恢复可用 ({origDelay}ms)，自动重连切回原节点。");
                }
                continue;
            }

            // Probe current original node with generous timeout under load
            var delay = await _clashApi.TestDelayAsync(activeNode.Tag, cfg.ProbeUrl, 7000, ct).ConfigureAwait(false);
            if (delay > 0)
            {
                _consecutiveFailures = 0;
                if (Status != ReconnectStatus.Connected)
                {
                    SetStatus(ReconnectStatus.Connected, $"已连接 ({activeNode.Name}, {delay}ms)");
                }
                continue;
            }

            _consecutiveFailures++;
            Log(GlintLogLevel.Warn, $"原节点 [{activeNode.Name}] 健康检查超时（连续第 {_consecutiveFailures} 次），持续超时将触发自动重连");

            var failoverThreshold = Math.Max(3, cfg.FailoverThreshold);
            if (cfg.EnableTemporaryFailover && _consecutiveFailures >= failoverThreshold)
            {
                await TryTemporaryFailoverAsync(state, activeNode, cfg.ProbeUrl, ct).ConfigureAwait(false);
            }
            else if (_consecutiveFailures >= 3 && (!cfg.EnableTemporaryFailover || _consecutiveFailures < failoverThreshold))
            {
                await TriggerReconnectWithBackoffAsync($"健康探针连续超时 ({_consecutiveFailures} 次)").ConfigureAwait(false);
            }
        }
    }

    private async Task TryTemporaryFailoverAsync(AppState state, NodeProfile originalNode, string probeUrl, CancellationToken ct)
    {
        // Note: NEVER failover the dedicated Claude outbound — only general proxy group
        var candidates = state.Nodes
            .Where(n => n.Id != originalNode.Id)
            .OrderBy(n => string.Equals(n.RegionCode, originalNode.RegionCode, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(n => n.LastLatencyMs is > 0 ? n.LastLatencyMs.Value : 9999)
            .Take(8)
            .ToList();

        foreach (var cand in candidates)
        {
            var delay = await _clashApi.TestDelayAsync(cand.Tag, probeUrl, 5000, ct).ConfigureAwait(false);
            if (delay > 0)
            {
                await _clashApi.SwitchProxyAsync("proxy", cand.Tag, ct).ConfigureAwait(false);
                _failoverTempNodeId = cand.Id;
                SetStatus(ReconnectStatus.TemporaryFailover, $"临时备选: {cand.Name}（持续探测原节点 {originalNode.Name}）");
                Log(GlintLogLevel.Warn, $"原节点连续失败，已临时切往备选节点 [{cand.Name}] ({delay}ms)；Claude 专用节点保持锁定不变，后台将继续探测原节点以便自动切回。");
                return;
            }
        }

        await TriggerReconnectWithBackoffAsync("主节点与备选节点均不可达").ConfigureAwait(false);
    }

    private async Task TriggerReconnectWithBackoffAsync(string reason)
    {
        if (!_isArmed || Interlocked.CompareExchange(ref _reconnectingFlag, 1, 0) != 0) return;

        int[] delaysSec = { 1, 2, 5, 10, 20, 30 };
        var origName = GetOriginalNodeName();
        try
        {
            for (var attempt = 0; attempt < delaysSec.Length && _isArmed; attempt++)
            {
                SetStatus(ReconnectStatus.Reconnecting, $"正在重连原节点（原因: {reason}，第 {attempt + 1} 次尝试）...");
                Log(GlintLogLevel.Error, $"触发自动重连原节点 [{origName}]（原因: {reason}，第 {attempt + 1}/{delaysSec.Length} 次尝试）");
                await Task.Delay(TimeSpan.FromSeconds(delaysSec[attempt])).ConfigureAwait(false);
                if (!_isArmed) return;

                try
                {
                    if (await _reconnectAction().ConfigureAwait(false))
                    {
                        _consecutiveFailures = 0;
                        _failoverTempNodeId = null;
                        NotifyExpectedNetworkTransition(12);
                        SetStatus(ReconnectStatus.Connected, "已自动重连原节点");
                        Log(GlintLogLevel.Error, $"自动重连原节点 [{origName}] 已恢复连接（原因: {reason}，第 {attempt + 1} 次尝试）");
                        return;
                    }
                    Log(GlintLogLevel.Error, $"自动重连原节点 [{origName}] 第 {attempt + 1} 次尝试未成功（原因: {reason}）");
                }
                catch (Exception ex)
                {
                    Log(GlintLogLevel.Error, $"自动重连原节点 [{origName}] 第 {attempt + 1} 次尝试异常: {ex.Message}");
                }
            }

            if (_isArmed)
            {
                SetStatus(ReconnectStatus.Faulted, "多次重连原节点失败，将在下个周期继续重试");
                Log(GlintLogLevel.Error, $"自动重连原节点 [{origName}] 连续 {delaysSec.Length} 次失败（原因: {reason}），将在下个巡检周期继续重试");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _reconnectingFlag, 0);
        }
    }

    private string GetOriginalNodeName()
    {
        try
        {
            var s = _getState();
            return s.Nodes.FirstOrDefault(n => n.Id == s.ActiveNodeId)?.Name ?? "原节点";
        }
        catch
        {
            return "原节点";
        }
    }

    private void SetStatus(ReconnectStatus status, string detail)
    {
        Status = status;
        StatusDetail = detail;
        StatusChanged?.Invoke(status, detail);
    }

    private void Log(GlintLogLevel level, string msg)
    {
        LogMessage?.Invoke(new LogEntryItem
        {
            Timestamp = DateTimeOffset.Now,
            Level = level,
            Source = "AutoReconnect",
            Message = msg
        });
    }

    public void Dispose()
    {
        Disarm();
        _processManager.ProcessExitedUnexpectedly -= OnKernelExitedUnexpectedly;
        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
    }
}
