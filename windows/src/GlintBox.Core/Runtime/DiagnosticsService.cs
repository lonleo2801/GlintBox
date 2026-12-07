using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.RegularExpressions;
using GlintBox.Core.Config;
using GlintBox.Core.Models;
using GlintBox.Core.Parsers;
using GlintBox.Core.Windows;

namespace GlintBox.Core.Runtime;

public sealed class DiagnosticsService
{
    public const string DefaultSpeedTestUrl = "https://fast.com/";
    public const string FallbackLargePayloadSpeedTestUrl = "https://speed.cloudflare.com/__down?bytes=104857600";

    private const double WarmupSeconds = 1.5;
    private const double SteadyWindowSeconds = 6.5;
    private const double MinEarlyStopSteadySeconds = 3.0;
    private const long EarlyStopSteadyBytes = 80L * 1024 * 1024;
    private const long HardMaxDownloadBytes = 160L * 1024 * 1024;
    private const int ParallelSpeedStreams = 4;

    private readonly ConfigStore _store;
    private readonly SingBoxConfigGenerator _generator;
    private readonly SingBoxProcessManager _processManager;
    private readonly ClashApiClient _clashApi;

    public DiagnosticsService(
        ConfigStore store,
        SingBoxConfigGenerator generator,
        SingBoxProcessManager processManager,
        ClashApiClient clashApi)
    {
        _store = store;
        _generator = generator;
        _processManager = processManager;
        _clashApi = clashApi;
    }

    public async Task TestNodesLatencyAsync(
        IList<NodeProfile> nodes,
        AppState state,
        Action<NodeProfile>? onNodeUpdated = null,
        CancellationToken ct = default)
    {
        if (nodes.Count == 0) return;

        using var sem = new SemaphoreSlim(6);
        var useRunningClashApi = _processManager.IsRunning && state.ProfileMode == ConfigProfileMode.Managed;

        var tasks = nodes.Select(async node =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                int latency;
                if (useRunningClashApi && state.Nodes.Any(n => n.Id == node.Id))
                {
                    latency = await _clashApi.TestDelayAsync(node.Tag, state.LatencyTestUrl, 5000, ct).ConfigureAwait(false);
                }
                else
                {
                    latency = await TestSingleNodeEphemeralLatencyAsync(node, state, ct).ConfigureAwait(false);
                }

                node.LastLatencyMs = latency;
                node.LastTestedAt = DateTimeOffset.Now;
                onNodeUpdated?.Invoke(node);
            }
            catch
            {
                node.LastLatencyMs = -1;
                node.LastTestedAt = DateTimeOffset.Now;
                onNodeUpdated?.Invoke(node);
            }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public static bool ApplyDetectedRegion(
        NodeProfile node,
        string? countryCode,
        string? exitIp = null,
        string? purityLabel = null)
    {
        if (string.IsNullOrWhiteSpace(countryCode) ||
            countryCode.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var normalized = countryCode.Trim().ToUpperInvariant();
        if (normalized == "UK") normalized = "GB";

        node.RegionCode = normalized;
        node.RegionDisplay = RegionDetector.GetDisplayName(normalized);
        if (!string.IsNullOrWhiteSpace(exitIp))
        {
            node.LastVerifiedExitIp = exitIp.Trim();
        }
        if (!string.IsNullOrWhiteSpace(purityLabel))
        {
            node.LastIpPurityLabel = purityLabel;
        }
        return true;
    }

    public async Task<bool> DetectActiveProxyNodeRegionAsync(NodeProfile node, int mixedPort, CancellationToken ct = default)
    {
        try
        {
            var handler = new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{mixedPort}"),
                UseProxy = true
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.UserAgent.TryParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");

            var intel = await QueryExitIntelligenceAsync(client, ct).ConfigureAwait(false);
            var cc = intel.GeoCountryCode ?? intel.CloudflareLoc;
            return ApplyDetectedRegion(node, cc, intel.Ip, intel.IpPurityLabel);
        }
        catch
        {
            return false;
        }
    }

    public async Task<int> DetectNodesRealRegionAsync(
        IList<NodeProfile> nodes,
        AppState state,
        Action<NodeProfile>? onNodeUpdated = null,
        CancellationToken ct = default)
    {
        if (nodes.Count == 0) return 0;

        var exe = _processManager.ResolveCoreExecutablePath(state);
        using var sem = new SemaphoreSlim(3);
        var updatedCount = 0;

        var tasks = nodes.Select(async node =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                bool ok;
                if (_processManager.IsRunning &&
                    state.ProfileMode == ConfigProfileMode.Managed &&
                    node.Id == state.ActiveNodeId)
                {
                    ok = await DetectActiveProxyNodeRegionAsync(node, state.MixedPort, ct).ConfigureAwait(false);
                }
                else
                {
                    ok = await DetectSingleNodeEphemeralRegionAsync(node, exe, ct).ConfigureAwait(false);
                }

                if (ok)
                {
                    Interlocked.Increment(ref updatedCount);
                }
                onNodeUpdated?.Invoke(node);
            }
            catch
            {
                onNodeUpdated?.Invoke(node);
            }
            finally
            {
                sem.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return updatedCount;
    }

    private async Task<bool> DetectSingleNodeEphemeralRegionAsync(NodeProfile node, string exe, CancellationToken ct)
    {
        if (!File.Exists(exe)) return false;

        var port = PortConflictChecker.FindFreePort(27500 + Random.Shared.Next(0, 1000));
        var tmpCfg = Path.Combine(Path.GetTempPath(), $"sb_reg_{Guid.NewGuid():N}.json");
        var json = _generator.GenerateSingleNodeTestConfig(node, port);
        await File.WriteAllTextAsync(tmpCfg, json, ct).ConfigureAwait(false);

        Process? proc = null;
        try
        {
            proc = StartEphemeralSingBox(exe, tmpCfg);
            await WaitForLocalPortAsync(port, 3500, ct).ConfigureAwait(false);
            return await DetectActiveProxyNodeRegionAsync(node, port, ct).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
        finally
        {
            KillProcessSafe(proc);
            try { File.Delete(tmpCfg); } catch { }
        }
    }

    public async Task<double> TestNodeSpeedSerialAsync(
        NodeProfile node,
        AppState state,
        Action<double>? onProgressMbps = null,
        CancellationToken ct = default)
    {
        var exe = _processManager.ResolveCoreExecutablePath(state);
        if (!File.Exists(exe)) throw new FileNotFoundException("未找到 sing-box 内核", exe);

        var port = PortConflictChecker.FindFreePort(28000);
        var tmpCfg = Path.Combine(Path.GetTempPath(), $"sb_speed_{Guid.NewGuid():N}.json");
        var json = _generator.GenerateSingleNodeTestConfig(node, port);
        await File.WriteAllTextAsync(tmpCfg, json, ct).ConfigureAwait(false);

        Process? proc = null;
        try
        {
            proc = StartEphemeralSingBox(exe, tmpCfg);
            await WaitForLocalPortAsync(port, 4000, ct).ConfigureAwait(false);

            var handler = new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{port}"),
                UseProxy = true,
                AutomaticDecompression = DecompressionMethods.None,
                MaxConnectionsPerServer = 8
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(16) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");

            var targets = await ResolveSpeedTestTargetsAsync(client, state.SpeedTestUrl, ct).ConfigureAwait(false);
            var probe = await RunParallelSpeedProbeAsync(client, targets, onProgressMbps, ct).ConfigureAwait(false);

            if (probe.TotalBytes == 0 &&
                !ct.IsCancellationRequested &&
                !(targets.Count == 1 && targets[0] == FallbackLargePayloadSpeedTestUrl))
            {
                probe = await RunParallelSpeedProbeAsync(
                    client,
                    new[] { FallbackLargePayloadSpeedTestUrl },
                    onProgressMbps,
                    ct).ConfigureAwait(false);
            }

            if (ct.IsCancellationRequested && probe.TotalBytes == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var finalMBps = ComputeThroughputMBps(probe.TotalBytes, probe.TotalElapsedSec, probe.SteadyBytes, probe.SteadyStartSec);
            node.LastSpeedMbps = finalMBps;
            node.LastTestedAt = DateTimeOffset.Now;
            return finalMBps;
        }
        finally
        {
            KillProcessSafe(proc);
            try { File.Delete(tmpCfg); } catch { }
        }
    }

    public static string? TryExtractFastComScriptPath(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var m = Regex.Match(html, @"<script[^>]+src=[""'](/?app-[^""']+\.js)[""']", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    public static string? TryExtractFastComToken(string? js)
    {
        if (string.IsNullOrWhiteSpace(js)) return null;
        var m = Regex.Match(js, @"token\s*:\s*[""']([^""']+)[""']");
        return m.Success ? m.Groups[1].Value : null;
    }

    public static List<string> ParseFastComTargetUrls(string? json)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(json)) return list;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("targets", out var targetsEl) &&
                targetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in targetsEl.EnumerateArray())
                {
                    if (item.TryGetProperty("url", out var urlEl) &&
                        urlEl.ValueKind == JsonValueKind.String)
                    {
                        var url = urlEl.GetString();
                        if (!string.IsNullOrWhiteSpace(url) &&
                            Uri.TryCreate(url, UriKind.Absolute, out _) &&
                            !list.Contains(url, StringComparer.OrdinalIgnoreCase))
                        {
                            list.Add(url);
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        return list;
    }

    public static double ComputeThroughputMBps(long totalBytes, double totalElapsedSec, long steadyBytes, double steadyStartSec)
    {
        if (totalBytes <= 0) return 0;
        if (steadyStartSec >= 0 && steadyBytes > 0 && totalElapsedSec > steadyStartSec)
        {
            return Math.Round(steadyBytes / (1024.0 * 1024.0) / Math.Max(0.3, totalElapsedSec - steadyStartSec), 2);
        }

        return Math.Round(totalBytes / (1024.0 * 1024.0) / Math.Max(0.2, totalElapsedSec), 2);
    }

    public async Task<IReadOnlyList<string>> ResolveSpeedTestTargetsAsync(HttpClient client, string configuredUrl, CancellationToken ct)
    {
        var target = string.IsNullOrWhiteSpace(configuredUrl) ? DefaultSpeedTestUrl : configuredUrl.Trim();
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
            (uri.Host.Equals("fast.com", StringComparison.OrdinalIgnoreCase) ||
             uri.Host.Equals("www.fast.com", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                resolveCts.CancelAfter(TimeSpan.FromSeconds(8));

                var html = await client.GetStringAsync("https://fast.com/", resolveCts.Token).ConfigureAwait(false);
                var scriptPath = TryExtractFastComScriptPath(html);
                if (!string.IsNullOrWhiteSpace(scriptPath))
                {
                    var scriptUri = new Uri(new Uri("https://fast.com/"), scriptPath);
                    var js = await client.GetStringAsync(scriptUri, resolveCts.Token).ConfigureAwait(false);
                    var token = TryExtractFastComToken(js);
                    if (!string.IsNullOrWhiteSpace(token))
                    {
                        var apiUrl = $"https://api.fast.com/netflix/speedtest/v2?https=true&token={Uri.EscapeDataString(token)}&urlCount={ParallelSpeedStreams}";
                        var json = await client.GetStringAsync(apiUrl, resolveCts.Token).ConfigureAwait(false);
                        var urls = ParseFastComTargetUrls(json);
                        if (urls.Count > 0) return urls;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fall back silently to large payload Cloudflare endpoint when fast.com is unreachable
            }

            return new[] { FallbackLargePayloadSpeedTestUrl };
        }

        return new[] { target };
    }

    private static async Task<(long TotalBytes, double TotalElapsedSec, long SteadyBytes, double SteadyStartSec)> RunParallelSpeedProbeAsync(
        HttpClient client,
        IReadOnlyList<string> targets,
        Action<double>? onProgressMbps,
        CancellationToken ct)
    {
        using var windowCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        windowCts.CancelAfter(TimeSpan.FromSeconds(16));

        var sw = new Stopwatch();
        var stateLock = new object();
        var timerStarted = 0;
        long totalBytes = 0;
        long steadyBytes = 0;
        var steadyStartSec = -1.0;
        var lastProgressMs = 0L;

        var workers = Enumerable.Range(0, ParallelSpeedStreams).Select(async workerIdx =>
        {
            var url = targets[workerIdx % targets.Count];
            var buffer = new byte[128 * 1024];

            while (!windowCts.IsCancellationRequested)
            {
                try
                {
                    using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, windowCts.Token).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode) break;

                    await using var stream = await resp.Content.ReadAsStreamAsync(windowCts.Token).ConfigureAwait(false);
                    while (!windowCts.IsCancellationRequested)
                    {
                        var read = await stream.ReadAsync(buffer, windowCts.Token).ConfigureAwait(false);
                        if (read <= 0) break;

                        if (Interlocked.CompareExchange(ref timerStarted, 1, 0) == 0)
                        {
                            lock (stateLock)
                            {
                                if (!sw.IsRunning) sw.Start();
                            }
                        }

                        var newTotal = Interlocked.Add(ref totalBytes, read);
                        double nowSec;
                        double localSteadyStart;
                        bool shouldReportProgress = false;

                        lock (stateLock)
                        {
                            nowSec = sw.Elapsed.TotalSeconds;
                            if (nowSec >= WarmupSeconds && steadyStartSec < 0)
                            {
                                steadyStartSec = nowSec;
                            }
                            localSteadyStart = steadyStartSec;

                            var elapsedMs = sw.ElapsedMilliseconds;
                            if (nowSec > 0.25 && elapsedMs - lastProgressMs >= 200)
                            {
                                lastProgressMs = elapsedMs;
                                shouldReportProgress = true;
                            }
                        }

                        long curSteady;
                        if (localSteadyStart >= 0)
                        {
                            curSteady = Interlocked.Add(ref steadyBytes, read);
                            var steadyElapsed = nowSec - localSteadyStart;
                            if (steadyElapsed >= SteadyWindowSeconds ||
                                (steadyElapsed >= MinEarlyStopSteadySeconds && curSteady >= EarlyStopSteadyBytes))
                            {
                                windowCts.Cancel();
                            }
                        }
                        else
                        {
                            curSteady = Volatile.Read(ref steadyBytes);
                        }

                        if (newTotal >= HardMaxDownloadBytes)
                        {
                            windowCts.Cancel();
                        }

                        if (shouldReportProgress)
                        {
                            onProgressMbps?.Invoke(ComputeThroughputMBps(newTotal, nowSec, curSteady, localSteadyStart));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    break;
                }
            }
        });

        await Task.WhenAll(workers).ConfigureAwait(false);

        double finalElapsed;
        double finalSteadyStart;
        lock (stateLock)
        {
            finalElapsed = sw.Elapsed.TotalSeconds;
            finalSteadyStart = steadyStartSec;
        }

        return (
            Volatile.Read(ref totalBytes),
            finalElapsed,
            Volatile.Read(ref steadyBytes),
            finalSteadyStart);
    }

    public async Task<ClaudeProbeResult> ProbeClaudeAsync(AppState state, NodeProfile? targetNode = null, CancellationToken ct = default)
    {
        var result = new ClaudeProbeResult();
        var exe = _processManager.ResolveCoreExecutablePath(state);
        if (!File.Exists(exe))
        {
            result.Message = "未找到 sing-box 内核";
            return result;
        }

        // Determine node to probe
        var nodeToTest = targetNode
                         ?? state.Nodes.FirstOrDefault(n => n.Id == state.ClaudePreset.DedicatedNodeId)
                         ?? state.Nodes.FirstOrDefault(n => n.Id == state.ActiveNodeId);

        if (nodeToTest is null)
        {
            result.Message = "请先选择或导入至少一个节点";
            return result;
        }

        var port = PortConflictChecker.FindFreePort(29000);
        var tmpCfg = Path.Combine(Path.GetTempPath(), $"sb_claude_{Guid.NewGuid():N}.json");

        // Build config respecting chain transit node if testing the configured Claude setup
        string json;
        if (targetNode is null &&
            !string.IsNullOrEmpty(state.ClaudePreset.ChainTransitNodeId) &&
            state.Nodes.FirstOrDefault(n => n.Id == state.ClaudePreset.ChainTransitNodeId) is { } transit &&
            transit.Id != nodeToTest.Id)
        {
            var probeState = new AppState
            {
                ActiveNodeId = nodeToTest.Id,
                MixedPort = port,
                ClashApiPort = 0,
                EnableSystemProxy = true,
                EnableTun = false,
                RoutingMode = RoutingMode.Rule,
                Nodes = new List<NodeProfile> { transit, nodeToTest },
                ClaudePreset = new ClaudePresetConfig
                {
                    Enabled = true,
                    DedicatedNodeId = nodeToTest.Id,
                    ChainTransitNodeId = transit.Id,
                    ForceRemoteDns = true,
                    ForceIpv4 = state.ClaudePreset.ForceIpv4,
                    BlockQuic = state.ClaudePreset.BlockQuic
                },
                DnsOverride = state.DnsOverride
            };
            json = _generator.GenerateManaged(probeState, new ConfigGenerationOptions
            {
                RuleSetsDirectory = _store.RuleSetsDirectory,
                CacheDbPath = Path.Combine(Path.GetTempPath(), $"sb_cache_{Guid.NewGuid():N}.db"),
                LogLevel = "warn"
            });
        }
        else
        {
            json = _generator.GenerateSingleNodeTestConfig(nodeToTest, port);
        }

        await File.WriteAllTextAsync(tmpCfg, json, ct).ConfigureAwait(false);
        Process? proc = null;

        try
        {
            proc = StartEphemeralSingBox(exe, tmpCfg);
            await WaitForLocalPortAsync(port, 4000, ct).ConfigureAwait(false);

            var handler = new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{port}"),
                UseProxy = true
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");

            // 1. Query multi-source exit intelligence (Cloudflare trace + GeoIP/ASN/Purity)
            var intel = await QueryExitIntelligenceAsync(client, ct).ConfigureAwait(false);
            result.CloudflareIp = intel.CloudflareIp;
            result.CloudflareLoc = intel.CloudflareLoc;
            result.CloudflareColo = intel.CloudflareColo;
            result.ExitIp = intel.Ip;
            result.ExitCity = intel.City;
            result.ExitAsn = intel.Asn;
            result.ExitOrg = intel.Org;
            result.ExitTimezone = intel.Timezone;
            result.IsDatacenter = intel.IsDatacenter;
            result.IsProxyOrVpn = intel.IsProxy;
            result.IpPurityLabel = intel.IpPurityLabel;
            result.RegionMismatch = intel.RegionMismatch;

            var effectiveCc = !string.IsNullOrEmpty(intel.CloudflareLoc) ? intel.CloudflareLoc : intel.GeoCountryCode;
            result.ExitCountryCode = effectiveCc;
            result.ExitCountryName = RegionDetector.GetDisplayName(effectiveCc);
            result.IsRestrictedRegion =
                RegionDetector.IsClaudeRestrictedRegion(intel.CloudflareLoc) ||
                RegionDetector.IsClaudeRestrictedRegion(intel.GeoCountryCode);
            result.ExitedViaIpv4 = !string.IsNullOrEmpty(result.ExitIp) && !result.ExitIp.Contains(':');

            // 2. Populate anti-ban warnings
            if (intel.RegionMismatch)
            {
                result.Warnings.Add($"Cloudflare 边缘识别地区 ({intel.CloudflareLoc}) 与第三方 IP 库 ({intel.GeoCountryCode}) 不一致，存在广播 IP 漂移风险");
            }
            if (intel.IsProxy == true)
            {
                result.Warnings.Add("出口 IP 被标记为公共代理/VPN，触发风控概率高");
            }
            if (intel.IsDatacenter == true)
            {
                result.Warnings.Add("当前为云机房/数据中心 IP，高共享节点易风控，建议固定独享或通过前置中转连接住宅/ISP 落地");
            }
            if (!result.ExitedViaIpv4 && !string.IsNullOrEmpty(result.ExitIp) && state.ClaudePreset.ForceIpv4)
            {
                result.Warnings.Add("检测到实际经 IPv6 出口，请确认节点与 IPv4 强制策略");
            }

            if (targetNode is null && !string.IsNullOrWhiteSpace(state.ClaudePreset.LastVerifiedExitIp) && !string.IsNullOrWhiteSpace(result.ExitIp))
            {
                if (!string.IsNullOrWhiteSpace(state.ClaudePreset.LastVerifiedCountryCode) &&
                    !string.Equals(state.ClaudePreset.LastVerifiedCountryCode, result.ExitCountryCode, StringComparison.OrdinalIgnoreCase))
                {
                    result.Warnings.Add($"Claude 出口国家较上次核验 ({state.ClaudePreset.LastVerifiedCountryCode} -> {result.ExitCountryCode}) 发生变动，请避免频繁跨地区切换");
                }
                else if (!string.Equals(state.ClaudePreset.LastVerifiedExitIp, result.ExitIp, StringComparison.OrdinalIgnoreCase))
                {
                    result.Warnings.Add($"Claude 出口 IP 较上次核验发生变动（{state.ClaudePreset.LastVerifiedExitIp} -> {result.ExitIp}），建议固定独享出口");
                }
            }

            if (!string.IsNullOrWhiteSpace(intel.Timezone))
            {
                var localTz = TimeZoneInfo.Local;
                var localIana = TimeZoneInfo.TryConvertWindowsIdToIanaId(localTz.Id, out var iana) ? iana : localTz.Id;
                if (!string.Equals(localIana, intel.Timezone, StringComparison.OrdinalIgnoreCase))
                {
                    result.Warnings.Add($"时区差异提示：节点时区为 {intel.Timezone}，本机为 {localIana}，浏览器使用建议配合时区隔离或指纹浏览器");
                }
            }

            // 3. Probe api.anthropic.com
            var sw = Stopwatch.StartNew();
            using var claudeResp = await client.GetAsync("https://api.anthropic.com/", ct).ConfigureAwait(false);
            sw.Stop();
            result.LatencyMs = sw.ElapsedMilliseconds;
            result.HttpStatusCode = (int)claudeResp.StatusCode;

            // api.anthropic.com returns 404/401/200 when reachable; 403/451 means geo block or WAF block
            var apiReachable = result.HttpStatusCode is 200 or 401 or 404 or 405;
            result.Success = apiReachable && !result.IsRestrictedRegion;

            var cfSummary = !string.IsNullOrEmpty(result.CloudflareLoc)
                ? $"Cloudflare 实见: {result.CloudflareLoc}/{result.CloudflareColo}"
                : $"地区: {result.ExitCountryName ?? "未知"}";

            if (result.IsRestrictedRegion)
            {
                result.Message = $"出口 IP {result.ExitIp ?? "未知"} 位于受限地区 ({result.ExitCountryName}, {cfSummary})，强烈建议更换美/日/新等支持地区节点！";
            }
            else if (result.HttpStatusCode is 403 or 451)
            {
                result.Message = $"Anthropic 返回 HTTP {result.HttpStatusCode}（IP 或区域可能受风控拦截），出口 IP: {result.ExitIp ?? "未知"} ({cfSummary} · {result.IpPurityLabel})";
            }
            else if (apiReachable)
            {
                result.Message = $"Claude API 通道畅通（HTTP {result.HttpStatusCode}, {result.LatencyMs}ms）· {cfSummary} · {result.IpPurityLabel}";
            }
            else
            {
                result.Message = $"探测返回 HTTP {result.HttpStatusCode} ({result.LatencyMs}ms)";
            }
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Message = $"探测失败: {ex.Message}";
        }
        finally
        {
            KillProcessSafe(proc);
            try { File.Delete(tmpCfg); } catch { }
        }

        return result;
    }

    public async Task<DiagnosticReport> RunFullCheckupAsync(
        AppState state,
        SystemProxyManager sysProxy,
        WfpKillSwitchManager killSwitch,
        CancellationToken ct = default)
    {
        var report = new DiagnosticReport();

        // 1. Local NIC check
        var hasNic = NetworkInterface.GetIsNetworkAvailable();
        report.Items.Add(new DiagnosticCheckItem
        {
            Name = "本机物理网络接口",
            Passed = hasNic,
            Summary = hasNic ? "物理网络在线" : "未检测到可用网络连接"
        });

        // 2. Core & Proxy state
        var coreRunning = _processManager.IsRunning;
        report.Items.Add(new DiagnosticCheckItem
        {
            Name = "sing-box 内核状态",
            Passed = coreRunning,
            Summary = coreRunning ? $"运行中 (PID {_processManager.CurrentProcessId})" : "未运行"
        });

        // 3. System proxy & Kill switch
        var (proxyOn, proxyServer, _) = sysProxy.GetCurrentStatus();
        report.Items.Add(new DiagnosticCheckItem
        {
            Name = "系统代理与 TUN 配置",
            Passed = !state.EnableSystemProxy || proxyOn || state.EnableTun,
            Summary = $"系统代理: {(proxyOn ? proxyServer : "关闭")} | TUN: {(state.EnableTun ? "开启" : "关闭")}"
        });

        if (state.EnableTun)
        {
            var competing = NetworkInterfaceGuard.DetectCompetingTunAdapters();
            report.Items.Add(new DiagnosticCheckItem
            {
                Name = "TUN 虚拟网卡冲突检测",
                Passed = competing.Count == 0,
                Summary = competing.Count == 0
                    ? "未检测到其他代理 TUN 适配器冲突"
                    : $"检测到冲突 TUN 网卡: {string.Join(", ", competing)}（建议先关闭其他代理软件 TUN）"
            });
        }

        var scopeLabel = killSwitch.ActiveScope switch
        {
            KillSwitchScope.Global => "全局保护",
            KillSwitchScope.SpecificApps => "指定应用保护",
            _ => "指定域名与 Claude 保护"
        };

        report.Items.Add(new DiagnosticCheckItem
        {
            Name = "WFP 断网保护",
            Passed = !state.KillSwitch.Enabled || killSwitch.IsActive,
            Summary = killSwitch.IsActive
                ? $"已启用（模式: {scopeLabel}，规则数: {killSwitch.InstalledFilterCount}）"
                : (state.KillSwitch.Enabled ? $"启用异常: {killSwitch.LastError}" : "未开启")
        });

        // 4. Exit IP & Reachability via active proxy
        if (coreRunning)
        {
            var expectedMode = state.RoutingMode switch
            {
                RoutingMode.Global => "global",
                RoutingMode.Direct => "direct",
                _ => "rule"
            };
            var liveMode = await _clashApi.GetCurrentModeAsync(ct).ConfigureAwait(false);
            var modeOk = !string.IsNullOrEmpty(liveMode) && string.Equals(liveMode, expectedMode, StringComparison.OrdinalIgnoreCase);
            report.Items.Add(new DiagnosticCheckItem
            {
                Name = "分流模式同步校验",
                Passed = modeOk,
                Summary = liveMode is null
                    ? $"配置期望: {expectedMode} | 未能读取 Clash API 模式"
                    : (modeOk ? $"配置与内核同步一致 ({liveMode})" : $"不同步！配置期望 {expectedMode}，内核实际运行 {liveMode}")
            });

            var handler = new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{state.MixedPort}"),
                UseProxy = true
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };

            try
            {
                var intel = await QueryExitIntelligenceAsync(client, ct).ConfigureAwait(false);
                var cc = intel.GeoCountryCode ?? intel.CloudflareLoc;
                report.ExitIp = intel.Ip;
                report.ExitCountryCode = cc;
                report.ExitLocation = RegionDetector.GetDisplayName(cc);

                var cityPart = !string.IsNullOrWhiteSpace(intel.City) ? $" {intel.City}" : "";
                var cfPart = !string.IsNullOrWhiteSpace(intel.CloudflareLoc) ? $" | Cloudflare: {intel.CloudflareLoc}/{intel.CloudflareColo}" : "";
                var orgPart = !string.IsNullOrWhiteSpace(intel.Org) ? $" | {intel.Org}" : "";

                report.Items.Add(new DiagnosticCheckItem
                {
                    Name = "代理出口 IP 与地区",
                    Passed = !string.IsNullOrEmpty(report.ExitIp),
                    Summary = !string.IsNullOrEmpty(report.ExitIp)
                        ? $"{report.ExitIp} ({report.ExitLocation}{cityPart}{cfPart} · {intel.IpPurityLabel}{orgPart})"
                        : "未能解析代理出口 IP"
                });
            }
            catch (Exception ex)
            {
                report.Items.Add(new DiagnosticCheckItem
                {
                    Name = "代理出口 IP 与地区",
                    Passed = false,
                    Summary = $"获取出口 IP 失败: {ex.Message}"
                });
            }

            // Google / GitHub / Claude reachability
            await CheckEndpointAsync(client, "Google 连通性", "https://www.google.com/generate_204", report, ct).ConfigureAwait(false);
            await CheckEndpointAsync(client, "GitHub 连通性", "https://api.github.com", report, ct).ConfigureAwait(false);
            await CheckEndpointAsync(client, "Anthropic API 可达性", "https://api.anthropic.com", report, ct, accept4xx: true).ConfigureAwait(false);
        }
        else
        {
            report.Items.Add(new DiagnosticCheckItem
            {
                Name = "出口与站点连通性",
                Passed = false,
                Summary = "请先连接节点后再执行出口 IP、DNS 防泄露与 Claude 可达性体检"
            });
        }

        return report;
    }

    private static async Task CheckEndpointAsync(
        HttpClient client,
        string name,
        string url,
        DiagnosticReport report,
        CancellationToken ct,
        bool accept4xx = false)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            client.DefaultRequestHeaders.UserAgent.TryParseAdd("GlintBox-Diagnostics/1.0");
            using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
            sw.Stop();
            var code = (int)resp.StatusCode;
            var ok = resp.IsSuccessStatusCode || (accept4xx && code is 401 or 404 or 405);
            report.Items.Add(new DiagnosticCheckItem
            {
                Name = name,
                Passed = ok,
                Summary = ok ? $"可达 (HTTP {code}, {sw.ElapsedMilliseconds}ms)" : $"异常 (HTTP {code}, {sw.ElapsedMilliseconds}ms)"
            });
        }
        catch (Exception ex)
        {
            report.Items.Add(new DiagnosticCheckItem
            {
                Name = name,
                Passed = false,
                Summary = $"不可达: {ex.Message}"
            });
        }
    }

    private async Task<int> TestSingleNodeEphemeralLatencyAsync(NodeProfile node, AppState state, CancellationToken ct)
    {
        var exe = _processManager.ResolveCoreExecutablePath(state);
        if (!File.Exists(exe)) return -1;

        var port = PortConflictChecker.FindFreePort(27000 + Random.Shared.Next(0, 1000));
        var tmpCfg = Path.Combine(Path.GetTempPath(), $"sb_lat_{Guid.NewGuid():N}.json");
        var json = _generator.GenerateSingleNodeTestConfig(node, port);
        await File.WriteAllTextAsync(tmpCfg, json, ct).ConfigureAwait(false);

        Process? proc = null;
        try
        {
            proc = StartEphemeralSingBox(exe, tmpCfg);
            await WaitForLocalPortAsync(port, 3500, ct).ConfigureAwait(false);

            var handler = new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{port}"),
                UseProxy = true
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            var sw = Stopwatch.StartNew();
            using var resp = await client.GetAsync(state.LatencyTestUrl, ct).ConfigureAwait(false);
            sw.Stop();
            return (int)Math.Max(1, sw.ElapsedMilliseconds);
        }
        catch
        {
            return -1;
        }
        finally
        {
            KillProcessSafe(proc);
            try { File.Delete(tmpCfg); } catch { }
        }
    }

    private static Process StartEphemeralSingBox(string exe, string configPath)
    {
        var psi = new ProcessStartInfo(exe, $"run -c \"{configPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var p = Process.Start(psi) ?? throw new InvalidOperationException("启动临时 sing-box 失败");
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return p;
    }

    private static async Task WaitForLocalPortAsync(int port, int timeoutMs, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs && !ct.IsCancellationRequested)
        {
            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
                return;
            }
            catch
            {
                await Task.Delay(80, ct).ConfigureAwait(false);
            }
        }
    }

    private static void KillProcessSafe(Process? proc)
    {
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(true);
                proc.WaitForExit(1500);
            }
        }
        catch { }
        finally { proc.Dispose(); }
    }

    private sealed class ExitIntelligence
    {
        public string? Ip { get; set; }
        public string? GeoCountryCode { get; set; }
        public string? City { get; set; }
        public string? Timezone { get; set; }
        public string? Asn { get; set; }
        public string? Org { get; set; }
        public string? CloudflareIp { get; set; }
        public string? CloudflareLoc { get; set; }
        public string? CloudflareColo { get; set; }
        public bool? IsDatacenter { get; set; }
        public bool? IsProxy { get; set; }
        public string IpPurityLabel { get; set; } = "未检测到 IP 类型";
        public bool RegionMismatch { get; set; }
    }

    private static readonly string[] DatacenterKeywords =
    {
        "Google Cloud", "Google LLC", "Amazon", "AWS", "DigitalOcean", "Vultr", "Hetzner", "OVH",
        "Alibaba", "Tencent", "Oracle", "Linode", "Azure", "Microsoft", "Choopa", "M247",
        "Datacamp", "Cloudflare", "Akamai", "Leaseweb", "Scaleway", "Contabo"
    };

    public static Dictionary<string, string> ParseCloudflareTrace(string rawTrace)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawTrace)) return map;

        foreach (var rawLine in rawTrace.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = rawLine.IndexOf('=');
            if (eq > 0 && eq < rawLine.Length - 1)
            {
                var k = rawLine[..eq].Trim();
                var v = rawLine[(eq + 1)..].Trim();
                if (!string.IsNullOrEmpty(k))
                {
                    map[k] = v;
                }
            }
        }
        return map;
    }

    public static (bool IsDatacenter, bool IsProxy, string Label) ClassifyIpPurity(
        bool? apiHosting,
        bool? apiProxy,
        string? org,
        string? isp,
        string? asn)
    {
        var combined = $"{org} {isp} {asn}";
        var matchesDc = false;
        foreach (var kw in DatacenterKeywords)
        {
            if (combined.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                matchesDc = true;
                break;
            }
        }

        var isDc = apiHosting == true || matchesDc;
        var isProxy = apiProxy == true;

        if (isProxy)
        {
            return (isDc, true, "代理 / VPN 标记 IP");
        }
        if (isDc)
        {
            return (true, false, "云机房 / 数据中心 IP");
        }
        return (false, false, "住宅 / 原生 ISP IP (纯净度高)");
    }

    private static async Task<ExitIntelligence> QueryExitIntelligenceAsync(HttpClient client, CancellationToken ct)
    {
        var intel = new ExitIntelligence();

        // 1. Direct Cloudflare edge view as seen by claude.ai
        try
        {
            var traceRaw = await client.GetStringAsync("https://claude.ai/cdn-cgi/trace", ct).ConfigureAwait(false);
            var trace = ParseCloudflareTrace(traceRaw);
            if (trace.TryGetValue("ip", out var cfIp)) intel.CloudflareIp = cfIp;
            if (trace.TryGetValue("loc", out var cfLoc)) intel.CloudflareLoc = cfLoc.ToUpperInvariant();
            if (trace.TryGetValue("colo", out var cfColo)) intel.CloudflareColo = cfColo.ToUpperInvariant();
        }
        catch
        {
        }

        // 2. GeoIP + Hosting/Proxy reputation (ip-api -> ipwho.is -> ip.sb)
        bool? apiHosting = null;
        bool? apiProxy = null;
        string? isp = null;
        var gotGeo = false;

        try
        {
            var raw = await client.GetStringAsync(
                "http://ip-api.com/json/?fields=status,country,countryCode,regionName,city,timezone,isp,org,as,mobile,proxy,hosting,query",
                ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.TryGetProperty("status", out var st) && string.Equals(st.GetString(), "success", StringComparison.OrdinalIgnoreCase))
            {
                gotGeo = true;
                intel.Ip = root.TryGetProperty("query", out var q) ? q.GetString() : null;
                intel.GeoCountryCode = root.TryGetProperty("countryCode", out var cc) ? cc.GetString() : null;
                intel.City = root.TryGetProperty("city", out var city) ? city.GetString() : null;
                intel.Timezone = root.TryGetProperty("timezone", out var tz) ? tz.GetString() : null;
                intel.Org = root.TryGetProperty("org", out var org) ? org.GetString() : null;
                intel.Asn = root.TryGetProperty("as", out var asEl) ? asEl.GetString() : null;
                isp = root.TryGetProperty("isp", out var ispEl) ? ispEl.GetString() : null;
                if (root.TryGetProperty("hosting", out var h) && h.ValueKind is JsonValueKind.True or JsonValueKind.False) apiHosting = h.GetBoolean();
                if (root.TryGetProperty("proxy", out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False) apiProxy = p.GetBoolean();
                if (string.IsNullOrWhiteSpace(intel.Org)) intel.Org = isp;
            }
        }
        catch
        {
        }

        if (!gotGeo)
        {
            try
            {
                var raw = await client.GetStringAsync("https://ipwho.is/", ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                if (root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True)
                {
                    gotGeo = true;
                    intel.Ip = root.TryGetProperty("ip", out var ipEl) ? ipEl.GetString() : null;
                    intel.GeoCountryCode = root.TryGetProperty("country_code", out var cc) ? cc.GetString() : null;
                    intel.City = root.TryGetProperty("city", out var city) ? city.GetString() : null;
                    if (root.TryGetProperty("connection", out var conn) && conn.ValueKind == JsonValueKind.Object)
                    {
                        if (conn.TryGetProperty("asn", out var asnEl)) intel.Asn = $"AS{asnEl}";
                        intel.Org = conn.TryGetProperty("org", out var orgEl) ? orgEl.GetString() : null;
                        isp = conn.TryGetProperty("isp", out var ispEl) ? ispEl.GetString() : null;
                        if (string.IsNullOrWhiteSpace(intel.Org)) intel.Org = isp;
                    }
                    if (root.TryGetProperty("timezone", out var tz) && tz.ValueKind == JsonValueKind.Object)
                    {
                        intel.Timezone = tz.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    }
                }
            }
            catch
            {
            }
        }

        if (!gotGeo)
        {
            try
            {
                var raw = await client.GetStringAsync("https://api.ip.sb/geoip", ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;
                intel.Ip = root.TryGetProperty("ip", out var ipEl) ? ipEl.GetString() : null;
                intel.GeoCountryCode = root.TryGetProperty("country_code", out var cc) ? cc.GetString() : null;
                intel.City = root.TryGetProperty("city", out var city) ? city.GetString() : null;
                intel.Timezone = root.TryGetProperty("timezone", out var tz) ? tz.GetString() : null;
                intel.Org = root.TryGetProperty("organization", out var orgEl) ? orgEl.GetString() : null;
                if (root.TryGetProperty("asn", out var asnEl)) intel.Asn = $"AS{asnEl}";
            }
            catch
            {
            }
        }

        if (string.IsNullOrWhiteSpace(intel.Ip))
        {
            intel.Ip = intel.CloudflareIp;
        }

        if (apiHosting.HasValue || apiProxy.HasValue ||
            !string.IsNullOrWhiteSpace(intel.Org) || !string.IsNullOrWhiteSpace(isp) || !string.IsNullOrWhiteSpace(intel.Asn))
        {
            var (isDc, isProxy, label) = ClassifyIpPurity(apiHosting, apiProxy, intel.Org, isp, intel.Asn);
            intel.IsDatacenter = isDc;
            intel.IsProxy = isProxy;
            intel.IpPurityLabel = label;
        }

        intel.RegionMismatch =
            !string.IsNullOrWhiteSpace(intel.CloudflareLoc) &&
            !string.IsNullOrWhiteSpace(intel.GeoCountryCode) &&
            !string.Equals(intel.CloudflareLoc, intel.GeoCountryCode, StringComparison.OrdinalIgnoreCase);

        return intel;
    }
}
