using System.Diagnostics;
using System.IO;
using System.Text;
using GlintBox.Remote.Core.Ipc;
using GlintBox.Remote.Core.Models;

namespace GlintBox.App.Services;

/// <summary>
/// Manages the out-of-process elevated GlintBox.RemoteHost.exe child process over UTF-8 JSON lines.
/// </summary>
public sealed class RemoteHostProcessManager : IDisposable
{
    private const string HostExeName = "GlintBox.RemoteHost.exe";
    private static readonly int[] RestartBackoffMs = { 1000, 2000, 4000 };

    private readonly object _gate = new();
    private readonly Queue<DateTimeOffset> _recentRestarts = new();

    private Process? _process;
    private StreamWriter? _stdinWriter;
    private CancellationTokenSource? _readCts;
    private string? _customDataDir;
    private bool _intentionalStop;
    private bool _disposed;

    public bool AutoRestart { get; set; } = true;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _process is { HasExited: false };
            }
        }
    }

    public event Action<RemoteHostIpcEvent>? EventReceived;
    public event Action<string>? LogMessage;
    public event Action<bool>? RunningStateChanged;

    public static string? ResolveHostExecutablePath()
    {
        var baseDir = AppContext.BaseDirectory;
        var direct = Path.Combine(baseDir, HostExeName);
        if (File.Exists(direct))
        {
            return direct;
        }

        string[] candidates =
        {
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "GlintBox.RemoteHost", "bin", "Release", "net9.0-windows10.0.22621.0", HostExeName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "GlintBox.RemoteHost", "bin", "Debug", "net9.0-windows10.0.22621.0", HostExeName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "GlintBox.RemoteHost", "bin", "x64", "Release", "net9.0-windows10.0.22621.0", HostExeName)),
            Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "GlintBox.RemoteHost", "bin", "x64", "Debug", "net9.0-windows10.0.22621.0", HostExeName))
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    public bool Start(string? customDataDir = null)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            if (_process is { HasExited: false }) return true;

            _intentionalStop = false;
            _recentRestarts.Clear();
            if (!string.IsNullOrWhiteSpace(customDataDir))
            {
                _customDataDir = customDataDir;
            }

            return StartLocked();
        }
    }

    private bool StartLocked()
    {
        var exePath = ResolveHostExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath))
        {
            EmitLog("未找到 GlintBox.RemoteHost.exe，无法启动远程桌面宿主进程");
            return false;
        }

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        psi.ArgumentList.Add("--parent-pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        if (!string.IsNullOrWhiteSpace(_customDataDir))
        {
            psi.ArgumentList.Add("--data-dir");
            psi.ArgumentList.Add(_customDataDir);
        }

        Process proc;
        try
        {
            proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            if (!proc.Start())
            {
                proc.Dispose();
                EmitLog("启动 GlintBox.RemoteHost.exe 失败");
                return false;
            }
        }
        catch (Exception ex)
        {
            EmitLog($"启动远程桌面宿主异常: {ex.Message}");
            return false;
        }

        var stdinWriter = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true
        };
        var readCts = new CancellationTokenSource();

        _process = proc;
        _stdinWriter = stdinWriter;
        _readCts = readCts;

        EmitLog($"远程桌面宿主已启动 (PID: {proc.Id})");
        NotifyRunningStateChanged(true);

        var ct = readCts.Token;
        _ = Task.Run(() => ReadStdoutLoopAsync(proc, ct), ct);
        _ = Task.Run(() => ReadStderrLoopAsync(proc, ct), ct);
        _ = Task.Run(() => MonitorProcessExitAsync(proc), CancellationToken.None);
        return true;
    }

    public bool SendCommand(RemoteHostIpcCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        lock (_gate)
        {
            if (_disposed || _process is null || _process.HasExited || _stdinWriter is null)
            {
                return false;
            }

            try
            {
                var line = RemoteHostIpcEvent.SerializeCommand(command);
                _stdinWriter.WriteLine(line);
                return true;
            }
            catch (Exception ex)
            {
                EmitLog($"向远程宿主发送命令失败 ({command.Action}): {ex.Message}");
                return false;
            }
        }
    }

    public bool UpdateSettings(RemoteDesktopSettings settings) =>
        SendCommand(new RemoteHostIpcCommand { Action = "update_settings", Settings = settings });

    public bool RequestPairingOffer() =>
        SendCommand(new RemoteHostIpcCommand { Action = "generate_pairing" });

    public bool DisconnectClient() =>
        SendCommand(new RemoteHostIpcCommand { Action = "disconnect_client" });

    public bool RevokeDevice(string deviceId) =>
        SendCommand(new RemoteHostIpcCommand { Action = "revoke_device", DeviceId = deviceId });

    public bool SetPrivacyCurtain(bool enabled) =>
        SendCommand(new RemoteHostIpcCommand { Action = "set_privacy_curtain", Flag = enabled });

    public bool SelectTarget(string targetId) =>
        SendCommand(new RemoteHostIpcCommand { Action = "select_target", TargetId = targetId });

    public bool RequestState() =>
        SendCommand(new RemoteHostIpcCommand { Action = "request_state" });

    public void StopSync()
    {
        Process? proc;
        StreamWriter? stdin;
        CancellationTokenSource? cts;

        lock (_gate)
        {
            _intentionalStop = true;
            proc = _process;
            stdin = _stdinWriter;
            cts = _readCts;
            _process = null;
            _stdinWriter = null;
            _readCts = null;
        }

        if (proc is null && stdin is null && cts is null)
        {
            return;
        }

        try
        {
            if (stdin is not null && proc is { HasExited: false })
            {
                stdin.WriteLine(RemoteHostIpcEvent.SerializeCommand(new RemoteHostIpcCommand { Action = "shutdown" }));
                stdin.Flush();
            }
        }
        catch
        {
        }

        try { cts?.Cancel(); } catch { }

        if (proc is not null)
        {
            try
            {
                if (!proc.HasExited && !proc.WaitForExit(2000))
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1000);
                }
            }
            catch
            {
            }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        }

        try { stdin?.Dispose(); } catch { }
        try { cts?.Dispose(); } catch { }

        NotifyRunningStateChanged(false);
    }

    private async Task ReadStdoutLoopAsync(Process proc, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await proc.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                RemoteHostIpcEvent? ev = null;
                try
                {
                    ev = RemoteHostIpcEvent.DeserializeEvent(line);
                }
                catch
                {
                }

                if (ev is null) continue;

                if (!string.IsNullOrWhiteSpace(ev.Message) &&
                    (string.Equals(ev.Event, "log", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(ev.Event, "error", StringComparison.OrdinalIgnoreCase)))
                {
                    EmitLog(ev.Message);
                }

                try
                {
                    EventReceived?.Invoke(ev);
                }
                catch
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private async Task ReadStderrLoopAsync(Process proc, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await proc.StandardError.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                if (!string.IsNullOrWhiteSpace(line))
                {
                    EmitLog($"[RemoteHost stderr] {line}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private async Task MonitorProcessExitAsync(Process proc)
    {
        try
        {
            await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }

        int exitCode = -1;
        try { exitCode = proc.ExitCode; } catch { }

        bool shouldRestart = false;
        bool wasIntentional;
        int backoffMs = RestartBackoffMs[0];

        StreamWriter? stdinToDispose = null;
        CancellationTokenSource? ctsToDispose = null;

        lock (_gate)
        {
            if (!ReferenceEquals(_process, proc))
            {
                return;
            }

            wasIntentional = _disposed || _intentionalStop;
            stdinToDispose = _stdinWriter;
            ctsToDispose = _readCts;
            _process = null;
            _stdinWriter = null;
            _readCts = null;

            if (!wasIntentional && AutoRestart)
            {
                var now = DateTimeOffset.UtcNow;
                while (_recentRestarts.Count > 0 && now - _recentRestarts.Peek() > TimeSpan.FromSeconds(60))
                {
                    _recentRestarts.Dequeue();
                }

                if (_recentRestarts.Count < RestartBackoffMs.Length)
                {
                    backoffMs = RestartBackoffMs[_recentRestarts.Count];
                    _recentRestarts.Enqueue(now);
                    shouldRestart = true;
                }
            }
        }

        try { ctsToDispose?.Cancel(); } catch { }
        try { stdinToDispose?.Dispose(); } catch { }
        try { ctsToDispose?.Dispose(); } catch { }
        try { proc.Dispose(); } catch { }

        NotifyRunningStateChanged(false);

        if (wasIntentional)
        {
            return;
        }

        if (!shouldRestart)
        {
            EmitLog($"远程桌面宿主意外退出 (ExitCode={exitCode})，60 秒内重启次数已达上限或已禁用自动拉起");
            return;
        }

        EmitLog($"远程桌面宿主意外退出 (ExitCode={exitCode})，{backoffMs}ms 后自动重启...");
        try
        {
            await Task.Delay(backoffMs, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        lock (_gate)
        {
            if (_disposed || _intentionalStop || !AutoRestart || _process is { HasExited: false })
            {
                return;
            }
            _ = StartLocked();
        }
    }

    private void EmitLog(string message)
    {
        try
        {
            LogMessage?.Invoke(message);
        }
        catch
        {
        }
    }

    private void NotifyRunningStateChanged(bool running)
    {
        try
        {
            RunningStateChanged?.Invoke(running);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        StopSync();
    }
}
