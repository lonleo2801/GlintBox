using System.IO.Compression;
using System.Net;
using System.Text.Json;
using GlintBox.Core.Config;
using GlintBox.Core.Models;

namespace GlintBox.Core.Runtime;

public sealed class CoreReleaseInfo
{
    public string TagName { get; set; } = string.Empty;
    public string? DownloadUrl { get; set; }
}

public sealed class CoreUpdaterService
{
    private readonly ConfigStore _store;
    private readonly SingBoxProcessManager _processManager;

    public CoreUpdaterService(ConfigStore store, SingBoxProcessManager processManager)
    {
        _store = store;
        _processManager = processManager;
    }

    public async Task<CoreReleaseInfo?> CheckLatestReleaseAsync(bool useProxy, int? mixedPort, CancellationToken ct = default)
    {
        var handler = new HttpClientHandler();
        if (useProxy && mixedPort is > 0)
        {
            handler.Proxy = new WebProxy($"http://127.0.0.1:{mixedPort.Value}");
            handler.UseProxy = true;
        }

        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("GlintBox-Updater/1.0");

        var json = await client.GetStringAsync("https://api.github.com/repos/SagerNet/sing-box/releases/latest", ct);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";

        string? dlUrl = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (name.EndsWith("windows-amd64.zip", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("legacy", StringComparison.OrdinalIgnoreCase))
                {
                    dlUrl = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    break;
                }
            }
        }

        return new CoreReleaseInfo { TagName = tag, DownloadUrl = dlUrl };
    }

    public async Task<string> DownloadAndInstallAsync(
        CoreReleaseInfo release,
        AppState state,
        bool useProxy,
        int? mixedPort,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(release.DownloadUrl))
        {
            throw new InvalidOperationException("未找到适用于 windows-amd64 的安装包链接");
        }

        var handler = new HttpClientHandler();
        if (useProxy && mixedPort is > 0)
        {
            handler.Proxy = new WebProxy($"http://127.0.0.1:{mixedPort.Value}");
            handler.UseProxy = true;
        }

        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("GlintBox-Updater/1.0");

        var tmpZip = Path.Combine(Path.GetTempPath(), $"sb_core_{Guid.NewGuid():N}.zip");
        var tmpDir = Path.Combine(Path.GetTempPath(), $"sb_core_{Guid.NewGuid():N}");

        try
        {
            var bytes = await client.GetByteArrayAsync(release.DownloadUrl, ct);
            await File.WriteAllBytesAsync(tmpZip, bytes, ct);
            ZipFile.ExtractToDirectory(tmpZip, tmpDir, overwriteFiles: true);

            var foundExe = Directory.EnumerateFiles(tmpDir, "sing-box.exe", SearchOption.AllDirectories).FirstOrDefault()
                           ?? throw new FileNotFoundException("压缩包内未找到 sing-box.exe");

            var targetDir = Path.Combine(_store.AppDataDirectory, "core");
            Directory.CreateDirectory(targetDir);
            var targetExe = Path.Combine(targetDir, "sing-box.exe");

            var wasRunning = _processManager.IsRunning;
            if (wasRunning)
            {
                await _processManager.StopAsync();
            }

            File.Copy(foundExe, targetExe, overwrite: true);
            state.CoreExecutablePath = targetExe;
            _store.SaveState(state);

            if (wasRunning)
            {
                await _processManager.StartOrReloadAsync(state, ct);
            }

            return targetExe;
        }
        finally
        {
            try { File.Delete(tmpZip); } catch { }
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }
}
