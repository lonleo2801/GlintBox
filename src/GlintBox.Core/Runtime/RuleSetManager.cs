using System.Net;
using GlintBox.Core.Config;
using GlintBox.Core.Models;

namespace GlintBox.Core.Runtime;

public sealed class RuleSetManager
{
    private readonly ConfigStore _store;

    public RuleSetManager(ConfigStore store)
    {
        _store = store;
    }

    public void EnsureBundledRuleSetsCopied(AppState state)
    {
        var bundledDir = Path.Combine(AppContext.BaseDirectory, "rulesets");
        Directory.CreateDirectory(_store.RuleSetsDirectory);

        foreach (var def in state.RuleSets)
        {
            var dest = Path.Combine(_store.RuleSetsDirectory, def.LocalFileName);
            var src = Path.Combine(bundledDir, def.LocalFileName);

            if (File.Exists(src) && !File.Exists(dest))
            {
                File.Copy(src, dest, overwrite: true);
            }

            if (File.Exists(dest))
            {
                var fi = new FileInfo(dest);
                def.FileSizeBytes = fi.Length;
                def.LastUpdatedAt ??= fi.LastWriteTimeUtc;
            }
        }
    }

    public async Task<(int UpdatedCount, List<string> Errors)> UpdateAllAsync(
        AppState state,
        bool useProxy,
        int? mixedPort,
        CancellationToken ct = default)
    {
        var updated = 0;
        var errors = new List<string>();

        var handler = new HttpClientHandler();
        if (useProxy && mixedPort is > 0)
        {
            handler.Proxy = new WebProxy($"http://127.0.0.1:{mixedPort.Value}");
            handler.UseProxy = true;
        }

        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("GlintBox-RuleUpdater/1.0");

        foreach (var def in state.RuleSets)
        {
            try
            {
                var url = string.IsNullOrWhiteSpace(state.RuleSetMirrorPrefix)
                    ? def.RemoteUrl
                    : $"{state.RuleSetMirrorPrefix.TrimEnd('/')}/{def.RemoteUrl}";

                var bytes = await client.GetByteArrayAsync(url, ct);
                if (bytes.Length < 16)
                {
                    errors.Add($"{def.Tag}: 返回文件过小");
                    continue;
                }

                var dest = Path.Combine(_store.RuleSetsDirectory, def.LocalFileName);
                var tmp = dest + ".tmp";
                await File.WriteAllBytesAsync(tmp, bytes, ct);
                File.Move(tmp, dest, overwrite: true);

                def.FileSizeBytes = bytes.Length;
                def.LastUpdatedAt = DateTimeOffset.Now;
                updated++;
            }
            catch (Exception ex)
            {
                errors.Add($"{def.Tag}: {ex.Message}");
            }
        }

        return (updated, errors);
    }
}
