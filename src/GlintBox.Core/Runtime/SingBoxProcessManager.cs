using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using GlintBox.Core.Config;
using GlintBox.Core.Models;
using GlintBox.Core.Windows;

namespace GlintBox.Core.Runtime;

public sealed class StartOrReloadResult
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public bool RolledBack { get; set; }
    public string? ActiveConfigJson { get; set; }
}

public sealed class SingBoxProcessManager : IDisposable
{
    private readonly ConfigStore _store;
    private readonly SingBoxConfigGenerator _generator;
    private readonly object _procLock = new();
    private static readonly object ConsoleSignalLock = new();
    private static readonly Regex AnsiEscapeRegex = new(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.Compiled);
    private Process? _process;
    private bool _stoppingIntentionally;
    private bool _lastStartedWithTun;

    private delegate bool ConsoleCtrlDelegate(uint ctrlType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate? handler, bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetConsoleProcessList(uint[] lpdwProcessList, uint dwProcessCount);

    public bool IsRunning
    {
        get
        {
            lock (_procLock)
            {
                return _process is not null && !_process.HasExited;
            }
        }
    }

    public int? CurrentProcessId
    {
        get
        {
            lock (_procLock)
            {
                return _process is not null && !_process.HasExited ? _process.Id : null;
            }
        }
    }

    public event Action<LogEntryItem>? LogReceived;
    public event Action<int?>? ProcessExitedUnexpectedly;

    public SingBoxProcessManager(ConfigStore store, SingBoxConfigGenerator generator)
    {
        _store = store;
        _generator = generator;
    }

    public string ResolveCoreExecutablePath(AppState state)
    {
        if (!string.IsNullOrWhiteSpace(state.CoreExecutablePath) && File.Exists(state.CoreExecutablePath))
        {
            return state.CoreExecutablePath;
        }

        var bundled = Path.Combine(AppContext.BaseDirectory, "core", "sing-box.exe");
        if (File.Exists(bundled)) return bundled;

        var appDataCore = Path.Combine(_store.AppDataDirectory, "core", "sing-box.exe");
        if (File.Exists(appDataCore)) return appDataCore;

        return bundled;
    }

    public async Task<string?> GetCoreVersionAsync(AppState state, CancellationToken ct = default)
    {
        var exe = ResolveCoreExecutablePath(state);
        if (!File.Exists(exe)) return null;

        try
        {
            var psi = new ProcessStartInfo(exe, "version")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var output = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            var firstLine = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return firstLine?.Trim();
        }
        catch
        {
            return null;
        }
    }

    public async Task<(bool Ok, string Output)> CheckConfigAsync(string exePath, string configPath, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(exePath, $"check -c \"{configPath}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 sing-box check");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);

        var stdout = StripAnsiEscapeCodes(await stdoutTask.ConfigureAwait(false)).Trim();
        var stderr = StripAnsiEscapeCodes(await stderrTask.ConfigureAwait(false)).Trim();
        var combined = string.Join(Environment.NewLine, new[] { stdout, stderr }.Where(s => !string.IsNullOrEmpty(s)));
        return (proc.ExitCode == 0, combined);
    }

    public async Task<StartOrReloadResult> StartOrReloadAsync(AppState state, CancellationToken ct = default)
    {
        var exe = ResolveCoreExecutablePath(state);
        if (!File.Exists(exe))
        {
            return new StartOrReloadResult
            {
                Success = false,
                ErrorMessage = $"未找到 sing-box 内核文件: {exe}"
            };
        }

        // 1. Port conflict pre-check (ignore our own current sing-box PID)
        var ownPid = CurrentProcessId;
        var mixedConflict = PortConflictChecker.CheckTcpPort(state.MixedPort, ownPid);
        if (mixedConflict.IsInUse)
        {
            return new StartOrReloadResult
            {
                Success = false,
                ErrorMessage = $"本地代理端口 {state.MixedPort} 已被进程 {mixedConflict.OwningProcessName} (PID {mixedConflict.OwningPid}) 占用，建议改用端口 {mixedConflict.SuggestedPort}。"
            };
        }

        if (state.ClashApiPort > 0)
        {
            var apiConflict = PortConflictChecker.CheckTcpPort(state.ClashApiPort, ownPid);
            if (apiConflict.IsInUse)
            {
                return new StartOrReloadResult
                {
                    Success = false,
                    ErrorMessage = $"控制 API 端口 {state.ClashApiPort} 已被进程 {apiConflict.OwningProcessName} (PID {apiConflict.OwningPid}) 占用，建议改用端口 {apiConflict.SuggestedPort}。"
                };
            }
        }

        // 2. Generate candidate config
        string candidateJson;
        try
        {
            candidateJson = _generator.Generate(state, new ConfigGenerationOptions
            {
                RuleSetsDirectory = _store.RuleSetsDirectory,
                CacheDbPath = _store.CacheDbPath,
                LogLevel = "info"
            });
            ConfigStore.WriteAtomic(_store.CandidateConfigPath, candidateJson);
        }
        catch (Exception ex)
        {
            return new StartOrReloadResult
            {
                Success = false,
                ErrorMessage = $"生成运行配置失败: {ex.Message}"
            };
        }

        // 3. Pre-flight sing-box check
        var (checkOk, checkOutput) = await CheckConfigAsync(exe, _store.CandidateConfigPath, ct).ConfigureAwait(false);
        if (!checkOk)
        {
            EmitLog(GlintLogLevel.Error, "Preflight", $"配置预检未通过: {checkOutput}");
            return new StartOrReloadResult
            {
                Success = false,
                ErrorMessage = $"sing-box 配置预检失败:\n{checkOutput}"
            };
        }

        // 4. Stop existing process, promote candidate, launch
        await StopAsync().ConfigureAwait(false);
        ConfigStore.WriteAtomic(_store.ActiveConfigPath, candidateJson);

        var started = LaunchProcess(exe, _store.ActiveConfigPath, state.EnableTun);
        if (!started)
        {
            return await TryRollbackAsync(exe, "新配置启动进程失败").ConfigureAwait(false);
        }

        await Task.Delay(500, ct).ConfigureAwait(false);
        if (!IsRunning)
        {
            return await TryRollbackAsync(exe, "新配置启动后内核立即退出，请检查端口权限或 TUN 驱动状态").ConfigureAwait(false);
        }

        _store.SaveLastGoodConfig(candidateJson);
        EmitLog(GlintLogLevel.Info, "Kernel", $"sing-box 内核已启动 (PID: {CurrentProcessId})");

        return new StartOrReloadResult
        {
            Success = true,
            ActiveConfigJson = candidateJson
        };
    }

    private async Task<StartOrReloadResult> TryRollbackAsync(string exe, string failureReason)
    {
        var lastGood = _store.LoadLastGoodConfig();
        if (!string.IsNullOrWhiteSpace(lastGood))
        {
            EmitLog(GlintLogLevel.Warn, "Rollback", $"{failureReason}，正在自动回滚至上一份可用配置...");
            ConfigStore.WriteAtomic(_store.ActiveConfigPath, lastGood);
            var lastGoodHasTun = lastGood.Contains("\"type\": \"tun\"", StringComparison.Ordinal);
            if (LaunchProcess(exe, _store.ActiveConfigPath, lastGoodHasTun))
            {
                await Task.Delay(400).ConfigureAwait(false);
                if (IsRunning)
                {
                    return new StartOrReloadResult
                    {
                        Success = false,
                        RolledBack = true,
                        ErrorMessage = $"{failureReason}，已自动回滚并恢复上一份可用配置。",
                        ActiveConfigJson = lastGood
                    };
                }
            }
        }

        return new StartOrReloadResult
        {
            Success = false,
            RolledBack = false,
            ErrorMessage = failureReason
        };
    }

    private bool LaunchProcess(string exePath, string configPath, bool isTun)
    {
        lock (_procLock)
        {
            _stoppingIntentionally = false;
            var psi = new ProcessStartInfo(exePath, $"run -c \"{configPath}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory
            };

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    EmitRawSingBoxLine(e.Data, GlintLogLevel.Info);
                }
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    EmitRawSingBoxLine(e.Data, GlintLogLevel.Warn);
                }
            };
            proc.Exited += (_, _) =>
            {
                var intentional = _stoppingIntentionally;
                int? code = null;
                try { code = proc.ExitCode; } catch { }
                if (!intentional)
                {
                    EmitLog(GlintLogLevel.Error, "Kernel", $"sing-box 进程意外退出 (ExitCode={code})");
                    ProcessExitedUnexpectedly?.Invoke(code);
                }
            };

            if (!proc.Start()) return false;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _process = proc;
            _lastStartedWithTun = isTun;
            return true;
        }
    }

    internal static bool TrySendGracefulCtrlC(Process proc)
    {
        try
        {
            if (proc.HasExited) return true;

            var buf = new uint[1];
            var hasOwnConsole = GetConsoleProcessList(buf, 1) > 0;
            if (hasOwnConsole) return false;

            lock (ConsoleSignalLock)
            {
                if (proc.HasExited) return true;
                if (!AttachConsole((uint)proc.Id)) return false;

                SetConsoleCtrlHandler(null, true);
                var sent = false;
                try
                {
                    sent = GenerateConsoleCtrlEvent(0, 0);
                    if (sent)
                    {
                        proc.WaitForExit(250);
                    }
                }
                finally
                {
                    FreeConsole();
                    Thread.Sleep(50);
                    SetConsoleCtrlHandler(null, false);
                }

                return sent;
            }
        }
        catch
        {
            return false;
        }
    }

    public async Task StopAsync()
    {
        Process? procToStop;
        bool wasTun;
        lock (_procLock)
        {
            _stoppingIntentionally = true;
            procToStop = _process;
            wasTun = _lastStartedWithTun;
            _process = null;
            _lastStartedWithTun = false;
        }

        if (procToStop is null) return;

        try
        {
            if (!procToStop.HasExited)
            {
                var sent = await Task.Run(() => TrySendGracefulCtrlC(procToStop)).ConfigureAwait(false);
                if (sent && !procToStop.HasExited)
                {
                    using var gracefulCts = new CancellationTokenSource(4000);
                    try
                    {
                        await procToStop.WaitForExitAsync(gracefulCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }

                if (!procToStop.HasExited)
                {
                    EmitLog(GlintLogLevel.Warn, "Kernel", "sing-box 未在宽限期内退出，执行强制结束。");
                    procToStop.Kill(entireProcessTree: true);
                    using var killCts = new CancellationTokenSource(2000);
                    try
                    {
                        await procToStop.WaitForExitAsync(killCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }

            if (wasTun)
            {
                await Task.Delay(250).ConfigureAwait(false);
                NetworkInterfaceGuard.FlushDnsCache();
            }

            EmitLog(GlintLogLevel.Info, "Kernel", "sing-box 内核已停止");
        }
        catch (Exception ex)
        {
            EmitLog(GlintLogLevel.Warn, "Kernel", $"停止 sing-box 时发生异常: {ex.Message}");
        }
        finally
        {
            procToStop.Dispose();
        }
    }

    public static string StripAnsiEscapeCodes(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return AnsiEscapeRegex.Replace(text, string.Empty);
    }

    private void EmitRawSingBoxLine(string line, GlintLogLevel defaultLevel)
    {
        var cleanLine = StripAnsiEscapeCodes(line).TrimEnd();
        if (string.IsNullOrWhiteSpace(cleanLine)) return;

        var lvl = defaultLevel;
        if (cleanLine.Contains("ERROR", StringComparison.OrdinalIgnoreCase) || cleanLine.Contains("FATAL", StringComparison.OrdinalIgnoreCase))
            lvl = GlintLogLevel.Error;
        else if (cleanLine.Contains("WARN", StringComparison.OrdinalIgnoreCase))
            lvl = GlintLogLevel.Warn;
        else if (cleanLine.Contains("DEBUG", StringComparison.OrdinalIgnoreCase))
            lvl = GlintLogLevel.Debug;
        else if (cleanLine.Contains("INFO", StringComparison.OrdinalIgnoreCase))
            lvl = GlintLogLevel.Info;

        EmitLog(lvl, "sing-box", cleanLine);
    }

    private void EmitLog(GlintLogLevel level, string source, string msg)
    {
        LogReceived?.Invoke(new LogEntryItem
        {
            Timestamp = DateTimeOffset.Now,
            Level = level,
            Source = source,
            Message = msg
        });
    }

    public void Dispose()
    {
        try
        {
            Task.Run(() => StopAsync()).Wait(TimeSpan.FromSeconds(5));
        }
        catch
        {
        }
    }
}
