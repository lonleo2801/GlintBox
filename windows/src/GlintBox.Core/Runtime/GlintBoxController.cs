using System.Diagnostics;
using System.Net;
using GlintBox.Core.Config;
using GlintBox.Core.Models;
using GlintBox.Core.Parsers;
using GlintBox.Core.Windows;

namespace GlintBox.Core.Runtime;

public sealed class GlintBoxController : IDisposable
{
    private readonly object _logLock = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _killSwitchGate = new(1, 1);
    private readonly List<LogEntryItem> _logs = new();
    private readonly List<LogEntryItem> _reconnectLogs = new();
    private readonly List<TrafficSample> _trafficHistory = new();
    private List<ActiveConnectionItem> _activeConnections = new();
    private volatile bool _isConnected;
    private int _shuttingDown;
    private int _autoTestRunning;
    private int _appUpdateCheckedThisSession;
    private int _appUpdateCheckInProgress;
    private DateTimeOffset _lastActiveTrafficAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastAutoTestAtUtc = DateTimeOffset.MinValue;
    private CancellationTokenSource? _autoTestLoopCts;

    public ConfigStore Store { get; }
    public SingBoxConfigGenerator ConfigGenerator { get; }
    public SingBoxProcessManager ProcessManager { get; }
    public SystemProxyManager SystemProxy { get; }
    public WfpKillSwitchManager KillSwitch { get; }
    public ClashApiClient ClashApi { get; }
    public AutoReconnectSupervisor ReconnectSupervisor { get; }
    public DiagnosticsService Diagnostics { get; }
    public RuleSetManager RuleSets { get; }
    public SubscriptionFetcher SubscriptionFetcher { get; }
    public CoreUpdaterService CoreUpdater { get; }
    public AppUpdaterService AppUpdater { get; }
    public AppReleaseInfo? AvailableAppUpdate { get; private set; }

    public AppState State { get; private set; }
    public bool IsConnected => _isConnected;
    public long TotalUploadBytes { get; private set; }
    public long TotalDownloadBytes { get; private set; }
    public TrafficSample LatestTraffic { get; private set; } = new();
    public ReconnectStatus ReconnectStatus => ReconnectSupervisor.Status;
    public string ReconnectDetail => ReconnectSupervisor.StatusDetail;

    public event Action? StateChanged;
    public event Action<bool>? ConnectionStateChanged;
    public event Action<TrafficSample>? TrafficReceived;
    public event Action<IReadOnlyList<ActiveConnectionItem>, long, long>? ConnectionsUpdated;
    public event Action<LogEntryItem>? LogAdded;
    public event Action<LogEntryItem>? ReconnectLogAdded;
    public event Action<ReconnectStatus, string>? ReconnectStatusChanged;
    public event Action<string>? AutoTestStatusChanged;
    public event Action<AppReleaseInfo?>? AppUpdateAvailableChanged;

    public GlintBoxController(ConfigStore? store = null)
    {
        Store = store ?? new ConfigStore();
        ConfigGenerator = new SingBoxConfigGenerator();
        ProcessManager = new SingBoxProcessManager(Store, ConfigGenerator);
        SystemProxy = new SystemProxyManager(Store);
        KillSwitch = new WfpKillSwitchManager();
        ClashApi = new ClashApiClient();
        RuleSets = new RuleSetManager(Store);
        SubscriptionFetcher = new SubscriptionFetcher();
        Diagnostics = new DiagnosticsService(Store, ConfigGenerator, ProcessManager, ClashApi);
        CoreUpdater = new CoreUpdaterService(Store, ProcessManager);
        AppUpdater = new AppUpdaterService();
        State = Store.LoadState();

        ReconnectSupervisor = new AutoReconnectSupervisor(
            ProcessManager,
            ClashApi,
            () => State,
            ReconnectInternalAsync,
            () => _lastActiveTrafficAt);

        WireEvents();
    }

    private void WireEvents()
    {
        ProcessManager.LogReceived += AddLog;
        ClashApi.LogReceived += AddLog;
        KillSwitch.LogMessage += msg => AddLog(new LogEntryItem { Level = GlintLogLevel.Info, Source = "WFP", Message = msg });
        ReconnectSupervisor.LogMessage += AddLog;
        ReconnectSupervisor.StatusChanged += (s, d) => ReconnectStatusChanged?.Invoke(s, d);

        ClashApi.TrafficReceived += sample =>
        {
            LatestTraffic = sample;
            if (sample.DownloadBytesPerSec + sample.UploadBytesPerSec >= 4096)
            {
                _lastActiveTrafficAt = DateTimeOffset.UtcNow;
            }

            lock (_logLock)
            {
                _trafficHistory.Add(sample);
                if (_trafficHistory.Count > 60)
                {
                    _trafficHistory.RemoveAt(0);
                }
            }
            TrafficReceived?.Invoke(sample);
        };

        ClashApi.ConnectionsUpdated += (list, up, down) =>
        {
            _activeConnections = list;
            TotalUploadBytes = up;
            TotalDownloadBytes = down;
            ConnectionsUpdated?.Invoke(list, up, down);
        };
    }

    public void Initialize(bool skipHostRecovery = false)
    {
        RuleSets.EnsureBundledRuleSetsCopied(State);

        if (!skipHostRecovery)
        {
            var cleaned = NetworkInterfaceGuard.CleanupOrphanedSingBoxProcesses(ProcessManager.ResolveCoreExecutablePath(State));
            if (cleaned > 0)
            {
                NetworkInterfaceGuard.FlushDnsCache();
                AddLog(new LogEntryItem
                {
                    Level = GlintLogLevel.Warn,
                    Source = "Recovery",
                    Message = $"检测到上次异常退出残留的 {cleaned} 个 GlintBox 内核进程，已自动清理。"
                });
            }

            if (SystemProxy.RepairCrashLeftoverIfNeeded())
            {
                NetworkInterfaceGuard.FlushDnsCache();
                AddLog(new LogEntryItem
                {
                    Level = GlintLogLevel.Warn,
                    Source = "Recovery",
                    Message = "检测到上次异常退出残留的系统代理配置，已自动清理恢复。"
                });
            }
        }

        ClashApi.Configure(State.ClashApiPort, State.ClashApiSecret);
        Store.SaveState(State);

        StopAutoTestLoop();
        if (!skipHostRecovery)
        {
            _autoTestLoopCts = new CancellationTokenSource();
            var loopToken = _autoTestLoopCts.Token;
            _ = Task.Run(() => PeriodicAutoTestLoopAsync(loopToken), loopToken);
        }
    }

    public IReadOnlyList<LogEntryItem> GetLogsSnapshot()
    {
        lock (_logLock) return _logs.ToList();
    }

    public IReadOnlyList<LogEntryItem> GetReconnectLogsSnapshot()
    {
        lock (_logLock) return _reconnectLogs.ToList();
    }

    public static bool IsReconnectLog(LogEntryItem item) =>
        string.Equals(item.Source, "AutoReconnect", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<TrafficSample> GetTrafficHistorySnapshot()
    {
        lock (_logLock) return _trafficHistory.ToList();
    }

    public IReadOnlyList<ActiveConnectionItem> GetConnectionsSnapshot() => _activeConnections;

    public void ClearLogs()
    {
        lock (_logLock) _logs.Clear();
    }

    public void SaveState()
    {
        Store.SaveState(State);
        StateChanged?.Invoke();
    }

    public void ReplaceState(AppState newState)
    {
        State = newState;
        RuleSets.EnsureBundledRuleSetsCopied(State);
        ClashApi.Configure(State.ClashApiPort, State.ClashApiSecret);
        SaveState();
    }

    public async Task<StartOrReloadResult> ConnectAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ConnectCoreAsync(isAutoReconnect: false, ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task<StartOrReloadResult> ConnectCoreAsync(bool isAutoReconnect, CancellationToken ct)
    {
        if (Volatile.Read(ref _shuttingDown) == 1)
        {
            return new StartOrReloadResult { Success = false, ErrorMessage = "软件正在退出" };
        }

        if (State.ProfileMode == ConfigProfileMode.Managed && State.Nodes.Count == 0 && State.RoutingMode != RoutingMode.Direct)
        {
            return new StartOrReloadResult
            {
                Success = false,
                ErrorMessage = "请先导入至少一个代理节点或订阅，或切换至「直连」模式。"
            };
        }

        if (State.EnableTun)
        {
            var competing = NetworkInterfaceGuard.DetectCompetingTunAdapters();
            if (competing.Count > 0)
            {
                var msg = $"检测到其他代理软件的 TUN 虚拟网卡 ({string.Join(", ", competing)}) 正在运行，同时开启两个 TUN 会导致路由冲突、网速极慢或断网。请先关闭该软件的 TUN 模式，或在 GlintBox 中关闭 TUN 仅使用系统代理。";
                AddLog(new LogEntryItem { Level = GlintLogLevel.Error, Source = "TUN", Message = msg });
                return new StartOrReloadResult { Success = false, ErrorMessage = msg };
            }
        }

        ClashApi.Configure(State.ClashApiPort, State.ClashApiSecret);
        ReconnectSupervisor.NotifyExpectedNetworkTransition(12);

        var res = await ProcessManager.StartOrReloadAsync(State, ct).ConfigureAwait(false);
        ReconnectSupervisor.NotifyExpectedNetworkTransition(12);

        if (!res.Success)
        {
            if (res.RolledBack)
            {
                await SyncRuntimeClashStateAsync(ct).ConfigureAwait(false);
                ClashApi.StartStreaming();
                _isConnected = true;
                ConnectionStateChanged?.Invoke(true);
            }
            return res;
        }

        await SyncRuntimeClashStateAsync(ct).ConfigureAwait(false);

        if (State.EnableTun)
        {
            NetworkInterfaceGuard.FlushDnsCache();
        }

        if (State.EnableSystemProxy)
        {
            var bypass = BuildEffectiveBypassList(State);
            SystemProxy.Enable(State.MixedPort, bypass);
        }
        else
        {
            SystemProxy.DisableAndRestore();
        }

        await ApplyKillSwitchPolicyCoreAsync().ConfigureAwait(false);

        ClashApi.StartStreaming();
        _isConnected = true;
        State.WasConnectedLastSession = true;
        Store.SaveState(State);

        if (!isAutoReconnect)
        {
            ReconnectSupervisor.Arm();
            SchedulePostConnectAutoChecks();
            ScheduleFirstConnectAppUpdateCheck();
        }

        ConnectionStateChanged?.Invoke(true);
        StateChanged?.Invoke();
        return res;
    }

    private void SchedulePostConnectAutoChecks()
    {
        if (State.ProfileMode != ConfigProfileMode.Managed || State.Nodes.Count == 0) return;

        if (State.AutoTest.Enabled && State.AutoTest.TestOnConnect)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500).ConfigureAwait(false);
                    if (_isConnected && Volatile.Read(ref _shuttingDown) == 0)
                    {
                        await RunAutoNodeTestAsync("连接后自动检测").ConfigureAwait(false);
                    }
                }
                catch
                {
                }
            });
            return;
        }

        if (State.AutoTest.AutoDetectUnknownRegions)
        {
            var activeNode = State.Nodes.FirstOrDefault(n => n.Id == State.ActiveNodeId);
            if (activeNode is not null && IsUnknownRegion(activeNode))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(1500).ConfigureAwait(false);
                        if (_isConnected && Volatile.Read(ref _shuttingDown) == 0 &&
                            await Diagnostics.DetectActiveProxyNodeRegionAsync(activeNode, State.MixedPort).ConfigureAwait(false))
                        {
                            SaveState();
                        }
                    }
                    catch
                    {
                    }
                });
            }
        }
    }

    private void ScheduleFirstConnectAppUpdateCheck()
    {
        if (!State.AutoCheckAppUpdates || Volatile.Read(ref _appUpdateCheckedThisSession) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            if (Interlocked.CompareExchange(ref _appUpdateCheckInProgress, 1, 0) != 0)
            {
                return;
            }

            try
            {
                await Task.Delay(1200).ConfigureAwait(false);
                if (!_isConnected ||
                    Volatile.Read(ref _shuttingDown) == 1 ||
                    !State.AutoCheckAppUpdates ||
                    Volatile.Read(ref _appUpdateCheckedThisSession) == 1)
                {
                    return;
                }

                var mixedPort = State.MixedPort;
                var latencyMs = await MeasureProxyLatencyAsync(mixedPort, State.LatencyTestUrl).ConfigureAwait(false);
                if (latencyMs <= 0)
                {
                    return;
                }

                if (Interlocked.Exchange(ref _appUpdateCheckedThisSession, 1) == 1)
                {
                    return;
                }

                var curVer = AppUpdaterService.GetCurrentAppVersion();
                var res = await AppUpdater.CheckLatestReleaseAsync(
                    State.AppUpdateRepo,
                    curVer,
                    useProxy: true,
                    mixedPort: mixedPort).ConfigureAwait(false);

                if (res.Success && res.HasUpdate && res.Release is not null)
                {
                    AvailableAppUpdate = res.Release;
                    AddLog(new LogEntryItem
                    {
                        Level = GlintLogLevel.Info,
                        Source = "Updater",
                        Message = $"检测到 GlintBox 新版本 v{res.Release.Version}（首次连通检测，代理延迟 {latencyMs} ms）"
                    });
                    AppUpdateAvailableChanged?.Invoke(AvailableAppUpdate);
                }
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _appUpdateCheckInProgress, 0);
            }
        });
    }

    private static async Task<int> MeasureProxyLatencyAsync(int mixedPort, string probeUrl)
    {
        if (mixedPort <= 0) return -1;

        var targetUrl = string.IsNullOrWhiteSpace(probeUrl)
            ? "https://www.gstatic.com/generate_204"
            : probeUrl.Trim();

        try
        {
            var handler = new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{mixedPort}"),
                UseProxy = true
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var sw = Stopwatch.StartNew();
            using var resp = await client.GetAsync(targetUrl, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            sw.Stop();
            return resp.IsSuccessStatusCode || (int)resp.StatusCode == 204
                ? Math.Max(1, (int)sw.ElapsedMilliseconds)
                : -1;
        }
        catch
        {
            return -1;
        }
    }

    public async Task<AppUpdateCheckResult> CheckForAppUpdateManuallyAsync(CancellationToken ct = default)
    {
        var curVer = AppUpdaterService.GetCurrentAppVersion();
        var res = await AppUpdater.CheckLatestReleaseAsync(
            State.AppUpdateRepo,
            curVer,
            useProxy: _isConnected,
            mixedPort: _isConnected ? State.MixedPort : null,
            ct).ConfigureAwait(false);

        if (res.Success)
        {
            Volatile.Write(ref _appUpdateCheckedThisSession, 1);
            AvailableAppUpdate = res.HasUpdate ? res.Release : null;
            AppUpdateAvailableChanged?.Invoke(AvailableAppUpdate);
        }

        return res;
    }

    private async Task PeriodicAutoTestLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && Volatile.Read(ref _shuttingDown) == 0)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (Volatile.Read(ref _shuttingDown) == 1) break;
            if (!_isConnected || State.ProfileMode != ConfigProfileMode.Managed) continue;
            if (!State.AutoTest.Enabled || State.AutoTest.PeriodicIntervalMinutes <= 0) continue;

            var mins = Math.Clamp(State.AutoTest.PeriodicIntervalMinutes, 1, 720);
            if ((DateTimeOffset.UtcNow - _lastAutoTestAtUtc).TotalMinutes < mins) continue;
            if ((DateTimeOffset.UtcNow - _lastActiveTrafficAt).TotalSeconds < 15) continue;

            await RunAutoNodeTestAsync("定时巡检", ct: ct).ConfigureAwait(false);
        }
    }

    public async Task RunAutoNodeTestAsync(
        string reason,
        IList<NodeProfile>? specificNodes = null,
        bool detectUnknownRegions = true,
        CancellationToken ct = default)
    {
        if (Volatile.Read(ref _shuttingDown) == 1 || State.ProfileMode != ConfigProfileMode.Managed) return;

        var targets = (specificNodes ?? State.Nodes).Where(n => n is not null).ToList();
        if (targets.Count == 0) return;

        if (Interlocked.CompareExchange(ref _autoTestRunning, 1, 0) != 0) return;

        try
        {
            _lastAutoTestAtUtc = DateTimeOffset.UtcNow;
            AutoTestStatusChanged?.Invoke($"正在自动测试 {targets.Count} 个节点 ({reason})...");

            await Diagnostics.TestNodesLatencyAsync(targets, State, null, ct).ConfigureAwait(false);

            var regCount = 0;
            if (detectUnknownRegions && State.AutoTest.AutoDetectUnknownRegions)
            {
                var unknownTargets = targets
                    .Where(n => IsUnknownRegion(n) && (n.LastLatencyMs is > 0 || n.Id == State.ActiveNodeId))
                    .Take(10)
                    .ToList();
                if (unknownTargets.Count > 0)
                {
                    AutoTestStatusChanged?.Invoke($"正在识别 {unknownTargets.Count} 个未知地区节点的真实出口...");
                    regCount = await Diagnostics.DetectNodesRealRegionAsync(unknownTargets, State, null, ct).ConfigureAwait(false);
                }
            }

            string? switchedTo = null;
            if (State.AutoTest.AutoSwitchOnUnreachable && _isConnected && specificNodes is null)
            {
                var active = State.Nodes.FirstOrDefault(n => n.Id == State.ActiveNodeId);
                if (active is not null && active.LastLatencyMs is <= 0)
                {
                    var fastest = State.Nodes
                        .Where(n => n.Id != active.Id && n.LastLatencyMs is > 0)
                        .OrderBy(n => n.LastLatencyMs!.Value)
                        .FirstOrDefault();
                    if (fastest is not null)
                    {
                        await SwitchActiveNodeAsync(fastest.Id).ConfigureAwait(false);
                        switchedTo = fastest.Name;
                    }
                }
            }

            SaveState();

            var okCount = targets.Count(n => n.LastLatencyMs is > 0);
            var summary = $"自动测试完成 ({reason}): {okCount}/{targets.Count} 可达" +
                          (regCount > 0 ? $" · 已识别 {regCount} 个节点真实地区" : "") +
                          (switchedTo is not null ? $" · 主节点已切换至 {switchedTo}" : "");
            AddLog(new LogEntryItem { Level = GlintLogLevel.Info, Source = "AutoTest", Message = summary });
            AutoTestStatusChanged?.Invoke(summary);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AddLog(new LogEntryItem { Level = GlintLogLevel.Warn, Source = "AutoTest", Message = $"自动测试异常 ({reason}): {ex.Message}" });
        }
        finally
        {
            Interlocked.Exchange(ref _autoTestRunning, 0);
        }
    }

    private static bool IsUnknownRegion(NodeProfile node) =>
        string.IsNullOrWhiteSpace(node.RegionCode) ||
        node.RegionCode.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase);

    private async Task SyncRuntimeClashStateAsync(CancellationToken ct)
    {
        if (State.ClashApiPort <= 0) return;

        var modeSynced = false;
        for (var i = 0; i < 8; i++)
        {
            if (ct.IsCancellationRequested) break;
            if (await ClashApi.SetModeAsync(State.RoutingMode, ct).ConfigureAwait(false))
            {
                modeSynced = true;
                break;
            }
            await Task.Delay(120, ct).ConfigureAwait(false);
        }

        if (!modeSynced)
        {
            AddLog(new LogEntryItem
            {
                Level = GlintLogLevel.Warn,
                Source = "ClashAPI",
                Message = $"同步运行分流模式 ({State.RoutingMode}) 到控制端口 {State.ClashApiPort} 超时，请检查 API 端口或冲突状态。"
            });
            return;
        }

        if (State.ProfileMode == ConfigProfileMode.Managed)
        {
            var activeNode = State.Nodes.FirstOrDefault(n => n.Id == State.ActiveNodeId) ?? State.Nodes.FirstOrDefault();
            if (activeNode is not null)
            {
                await ClashApi.SwitchProxyAsync("proxy", activeNode.Tag, ct).ConfigureAwait(false);
            }

            if (State.ClaudePreset.Enabled)
            {
                var dedicatedLanding = State.Nodes.FirstOrDefault(n => n.Id == State.ClaudePreset.DedicatedNodeId);
                var transit = State.Nodes.FirstOrDefault(n => n.Id == State.ClaudePreset.ChainTransitNodeId);
                string? claudeTarget;
                if (dedicatedLanding is not null && transit is not null && dedicatedLanding.Id != transit.Id)
                {
                    claudeTarget = "claude-chain";
                }
                else if (dedicatedLanding is not null)
                {
                    claudeTarget = dedicatedLanding.Tag;
                }
                else
                {
                    claudeTarget = activeNode?.Tag;
                }

                if (!string.IsNullOrEmpty(claudeTarget))
                {
                    await ClashApi.SwitchProxyAsync("claude", claudeTarget, ct).ConfigureAwait(false);
                }
            }
        }
    }

    public async Task DisconnectAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ReconnectSupervisor.Disarm();
            ReconnectSupervisor.NotifyExpectedNetworkTransition(8);
            ClashApi.StopStreaming();
            await ProcessManager.StopAsync().ConfigureAwait(false);
            SystemProxy.DisableAndRestore();
            if (State.KillSwitch.Enabled)
            {
                await ApplyKillSwitchPolicyCoreAsync().ConfigureAwait(false);
            }
            else
            {
                KillSwitch.Disable();
            }
            NetworkInterfaceGuard.FlushDnsCache();

            _isConnected = false;
            State.WasConnectedLastSession = false;
            Store.SaveState(State);

            _activeConnections = new List<ActiveConnectionItem>();
            LatestTraffic = new TrafficSample();
        }
        finally
        {
            _lifecycleGate.Release();
        }

        ConnectionsUpdated?.Invoke(_activeConnections, TotalUploadBytes, TotalDownloadBytes);
        TrafficReceived?.Invoke(LatestTraffic);
        ConnectionStateChanged?.Invoke(false);
        StateChanged?.Invoke();
    }

    public async Task<StartOrReloadResult> ReloadIfConnectedAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Store.SaveState(State);
            if (!_isConnected)
            {
                if (State.KillSwitch.Enabled)
                {
                    await ApplyKillSwitchPolicyCoreAsync().ConfigureAwait(false);
                }
                else if (KillSwitch.IsActive)
                {
                    KillSwitch.Disable();
                }
                StateChanged?.Invoke();
                return new StartOrReloadResult { Success = true };
            }

            return await ConnectCoreAsync(isAutoReconnect: false, ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public static bool ShouldSyncClaudeGroupWithMainNode(AppState state) =>
        state.ClaudePreset.Enabled && !state.Nodes.Any(n => n.Id == state.ClaudePreset.DedicatedNodeId);

    public async Task SwitchActiveNodeAsync(string nodeId)
    {
        var node = State.Nodes.FirstOrDefault(n => n.Id == nodeId);
        if (node is null) return;

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        var needRestart = false;
        try
        {
            State.ActiveNodeId = nodeId;
            State.ProfileMode = ConfigProfileMode.Managed;
            Store.SaveState(State);

            if (_isConnected)
            {
                var switched = await ClashApi.SwitchProxyAsync("proxy", node.Tag).ConfigureAwait(false);
                if (!switched)
                {
                    needRestart = true;
                }
                else
                {
                    if (ShouldSyncClaudeGroupWithMainNode(State))
                    {
                        await ClashApi.SwitchProxyAsync("claude", node.Tag).ConfigureAwait(false);
                    }
                    AddLog(new LogEntryItem { Level = GlintLogLevel.Info, Source = "Proxy", Message = $"已切换主代理节点: {node.Name}" });
                }

                if (needRestart)
                {
                    await ConnectCoreAsync(isAutoReconnect: false, CancellationToken.None).ConfigureAwait(false);
                    return;
                }
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task SwitchRoutingModeAsync(RoutingMode mode)
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (State.RoutingMode == mode) return;
            State.RoutingMode = mode;
            Store.SaveState(State);

            if (_isConnected)
            {
                await ConnectCoreAsync(isAutoReconnect: false, CancellationToken.None).ConfigureAwait(false);
                return;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task ToggleSystemProxyAsync(bool enabled)
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (State.EnableSystemProxy == enabled) return;
            State.EnableSystemProxy = enabled;
            Store.SaveState(State);

            if (_isConnected)
            {
                if (enabled)
                {
                    SystemProxy.Enable(State.MixedPort, BuildEffectiveBypassList(State));
                }
                else
                {
                    SystemProxy.DisableAndRestore();
                }
            }
            else if (!enabled)
            {
                SystemProxy.DisableAndRestore();
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task ToggleTunAsync(bool enabled)
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (State.EnableTun == enabled) return;
            State.EnableTun = enabled;
            Store.SaveState(State);

            if (_isConnected)
            {
                await ConnectCoreAsync(isAutoReconnect: false, CancellationToken.None).ConfigureAwait(false);
                return;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        StateChanged?.Invoke();
    }

    public async Task ApplyKillSwitchPolicyAsync()
    {
        await ApplyKillSwitchPolicyCoreAsync().ConfigureAwait(false);
        StateChanged?.Invoke();
    }

    private async Task ApplyKillSwitchPolicyCoreAsync()
    {
        await _killSwitchGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _shuttingDown) == 1 || !State.KillSwitch.Enabled)
            {
                KillSwitch.Disable();
                return;
            }

            var singBoxExe = ProcessManager.ResolveCoreExecutablePath(State);
            var explicitProtectedCidrs = new List<(IPAddress Address, byte PrefixLength)>();
            if (State.KillSwitch.Scope == KillSwitchScope.SpecificDomainsOrClaude)
            {
                foreach (var entry in State.KillSwitch.ProtectedDomains)
                {
                    if (TryParseIpOrCidr(entry, out var ip, out var prefixLength))
                    {
                        explicitProtectedCidrs.Add((ip, prefixLength));
                    }
                }
            }

            await Task.Run(() =>
            {
                var claudeApps = State.ClaudePreset.Enabled && State.ClaudePreset.LinkKillSwitch
                    ? (IEnumerable<string>)ProcessInspector.DetectInstalledClaudeAppPaths()
                    : Array.Empty<string>();
                KillSwitch.ApplyPolicy(State.KillSwitch, singBoxExe, claudeApps, protectedDomainCidrs: explicitProtectedCidrs);
            }).ConfigureAwait(false);
        }
        finally
        {
            _killSwitchGate.Release();
        }
    }

    public static bool TryParseIpOrCidr(string? entry, out IPAddress address, out byte prefixLength)
    {
        address = IPAddress.None;
        prefixLength = 0;

        if (string.IsNullOrWhiteSpace(entry)) return false;
        var trimmed = entry.Trim();
        var slash = trimmed.IndexOf('/');
        if (slash < 0)
        {
            if (!IPAddress.TryParse(trimmed, out var parsedIp)) return false;
            address = parsedIp;
            prefixLength = parsedIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? (byte)32 : (byte)128;
            return true;
        }

        var ipPart = trimmed[..slash].Trim();
        var prefixPart = trimmed[(slash + 1)..].Trim();
        if (!IPAddress.TryParse(ipPart, out var cidrIp)) return false;
        if (!int.TryParse(prefixPart, out var parsedPrefix)) return false;

        var maxPrefix = cidrIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
        if (parsedPrefix < 0 || parsedPrefix > maxPrefix) return false;

        address = cidrIp;
        prefixLength = (byte)parsedPrefix;
        return true;
    }

    public async Task AddRuleFromConnectionAsync(
        string? domainOrIp,
        string? processPath,
        RuleActionType action,
        bool addToKillSwitchInstead = false)
    {
        if (addToKillSwitchInstead)
        {
            if (!string.IsNullOrWhiteSpace(processPath) &&
                !State.KillSwitch.ProtectedAppPaths.Contains(processPath, StringComparer.OrdinalIgnoreCase))
            {
                State.KillSwitch.ProtectedAppPaths.Add(processPath);
            }
            else if (!string.IsNullOrWhiteSpace(domainOrIp) &&
                     !State.KillSwitch.ProtectedDomains.Contains(domainOrIp, StringComparer.OrdinalIgnoreCase))
            {
                State.KillSwitch.ProtectedDomains.Add(domainOrIp);
            }

            State.KillSwitch.Enabled = true;
            Store.SaveState(State);
            await ApplyKillSwitchPolicyAsync().ConfigureAwait(false);
            AddLog(new LogEntryItem { Level = GlintLogLevel.Info, Source = "KillSwitch", Message = $"已将 {processPath ?? domainOrIp} 加入断网保护并生效" });
            return;
        }

        var newOrder = State.CustomRules.Count > 0 ? State.CustomRules.Min(r => r.Order) - 1 : 0;
        CustomRule rule;
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            rule = new CustomRule
            {
                Order = newOrder,
                Name = $"应用: {Path.GetFileName(processPath)}",
                MatchType = RuleMatchType.ProcessPath,
                Pattern = processPath,
                Action = action
            };
        }
        else if (!string.IsNullOrWhiteSpace(domainOrIp))
        {
            var isIp = IPAddress.TryParse(domainOrIp, out _);
            rule = new CustomRule
            {
                Order = newOrder,
                Name = $"{(isIp ? "IP" : "域名")}: {domainOrIp}",
                MatchType = isIp ? RuleMatchType.IpCidr : RuleMatchType.DomainSuffix,
                Pattern = isIp && !domainOrIp.Contains('/') ? $"{domainOrIp}/32" : domainOrIp,
                Action = action
            };
        }
        else
        {
            return;
        }

        State.CustomRules.Insert(0, rule);
        await ReloadIfConnectedAsync().ConfigureAwait(false);
        AddLog(new LogEntryItem { Level = GlintLogLevel.Info, Source = "Rule", Message = $"已新增规则 [{rule.Name}] -> {action} 并热重载" });
    }

    private async Task<bool> ReconnectInternalAsync()
    {
        if (Volatile.Read(ref _shuttingDown) == 1) return false;

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _shuttingDown) == 1) return false;
            var res = await ConnectCoreAsync(isAutoReconnect: true, CancellationToken.None).ConfigureAwait(false);
            return res.Success;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private static IEnumerable<string> BuildEffectiveBypassList(AppState state)
    {
        if (!state.BypassLanAndCnInSystemProxy)
        {
            return new[] { "localhost", "127.*", "<local>" };
        }
        return state.SystemProxyBypassList;
    }

    public void AddLog(LogEntryItem item)
    {
        var isReconnect = IsReconnectLog(item);
        lock (_logLock)
        {
            _logs.Add(item);
            if (_logs.Count > 2000)
            {
                _logs.RemoveRange(0, 400);
            }

            if (isReconnect)
            {
                _reconnectLogs.Add(item);
                if (_reconnectLogs.Count > 10000)
                {
                    _reconnectLogs.RemoveAt(0);
                }
            }
        }
        LogAdded?.Invoke(item);
        if (isReconnect)
        {
            ReconnectLogAdded?.Invoke(item);
        }
    }

    public async Task ShutdownAsync(bool skipHostCleanup = false)
    {
        if (Interlocked.Exchange(ref _shuttingDown, 1) == 1) return;

        StopAutoTestLoop();
        ReconnectSupervisor.Disarm();

        var acquired = false;
        var ksAcquired = false;
        try
        {
            acquired = await _lifecycleGate.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            ksAcquired = await _killSwitchGate.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            ClashApi.StopStreaming();
            await ProcessManager.StopAsync().ConfigureAwait(false);
            if (!skipHostCleanup)
            {
                SystemProxy.DisableAndRestore();
            }
            KillSwitch.Disable();
            if (!skipHostCleanup)
            {
                NetworkInterfaceGuard.FlushDnsCache();
            }
            _isConnected = false;
        }
        finally
        {
            if (ksAcquired)
            {
                _killSwitchGate.Release();
            }
            if (acquired)
            {
                _lifecycleGate.Release();
            }
        }
    }

    private void StopAutoTestLoop()
    {
        try
        {
            _autoTestLoopCts?.Cancel();
            _autoTestLoopCts?.Dispose();
        }
        catch { }
        _autoTestLoopCts = null;
    }

    public void Dispose()
    {
        StopAutoTestLoop();
        ReconnectSupervisor.Dispose();
        ClashApi.Dispose();
        ProcessManager.Dispose();
        KillSwitch.Dispose();
        _killSwitchGate.Dispose();
    }
}
