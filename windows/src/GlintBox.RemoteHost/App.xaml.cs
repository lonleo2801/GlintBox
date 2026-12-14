using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using GlintBox.Remote.Core.Ipc;
using GlintBox.RemoteHost.Server;

namespace GlintBox.RemoteHost;

public partial class App : Application
{
    private RemoteHostServer? _server;
    private CancellationTokenSource? _watchdogCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        if (e.Args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            var code = RemoteHostSelfTest.Run();
            Shutdown(code);
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, _) => CleanupAndStop();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupAndStop();
        TaskScheduler.UnobservedTaskException += (_, ev) => ev.SetObserved();

        string? dataDir = null;
        int? parentPid = null;
        for (var i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i].Equals("--data-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length)
            {
                dataDir = e.Args[++i];
            }
            else if (e.Args[i].Equals("--parent-pid", StringComparison.OrdinalIgnoreCase) && i + 1 < e.Args.Length && int.TryParse(e.Args[++i], out var pid))
            {
                parentPid = pid;
            }
        }

        _server = new RemoteHostServer(Dispatcher, dataDir);
        _server.Start();

        _watchdogCts = new CancellationTokenSource();
        var ct = _watchdogCts.Token;

        _ = Task.Run(() => ReadIpcLoopAsync(ct), ct);
        if (parentPid is > 0)
        {
            _ = Task.Run(() => WatchParentProcessAsync(parentPid.Value, ct), ct);
        }
    }

    private async Task ReadIpcLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var line = await Console.In.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    // Stdin closed => parent died
                    _server?.ShutdownNow();
                    break;
                }
                if (string.IsNullOrWhiteSpace(line)) continue;
                var cmd = RemoteHostIpcEvent.DeserializeCommand(line);
                if (cmd is not null)
                {
                    _server?.HandleIpcCommand(cmd);
                }
            }
        }
        catch
        {
        }
    }

    private async Task WatchParentProcessAsync(int parentPid, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var proc = Process.GetProcessById(parentPid);
                if (proc.HasExited)
                {
                    _server?.ShutdownNow();
                    return;
                }
            }
            catch
            {
                _server?.ShutdownNow();
                return;
            }

            try
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void CleanupAndStop()
    {
        try { _watchdogCts?.Cancel(); } catch { }
        try { _server?.Dispose(); } catch { }
        _server = null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupAndStop();
        base.OnExit(e);
    }
}
