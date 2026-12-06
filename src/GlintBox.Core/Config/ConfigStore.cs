using System.Text.Json;
using System.Text.Json.Serialization;
using GlintBox.Core.Models;
using GlintBox.Core.Runtime;

namespace GlintBox.Core.Config;

public sealed class ConfigStore
{
    private static readonly object WriteLock = new();

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public string AppDataDirectory { get; }
    public string StateFilePath => Path.Combine(AppDataDirectory, "state.json");
    public string ActiveConfigPath => Path.Combine(AppDataDirectory, "active-sing-box.json");
    public string CandidateConfigPath => Path.Combine(AppDataDirectory, "candidate-sing-box.json");
    public string LastGoodConfigPath => Path.Combine(AppDataDirectory, "last-good-sing-box.json");
    public string CacheDbPath => Path.Combine(AppDataDirectory, "cache.db");
    public string RuleSetsDirectory => Path.Combine(AppDataDirectory, "rulesets");
    public string ProxyBackupPath => Path.Combine(AppDataDirectory, "proxy-backup.json");

    public ConfigStore(string? customAppDataDir = null)
    {
        AppDataDirectory = customAppDataDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "GlintBox");
        Directory.CreateDirectory(AppDataDirectory);
        Directory.CreateDirectory(RuleSetsDirectory);

        if (customAppDataDir is null && !File.Exists(StateFilePath))
        {
            TryMigrateLegacySparkBoxData();
        }
    }

    private void TryMigrateLegacySparkBoxData()
    {
        try
        {
            var legacyDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SparkBox");
            var legacyState = Path.Combine(legacyDir, "state.json");
            if (!File.Exists(legacyState)) return;

            File.Copy(legacyState, StateFilePath, overwrite: false);

            var legacyRuleSetsDir = Path.Combine(legacyDir, "rulesets");
            if (Directory.Exists(legacyRuleSetsDir))
            {
                foreach (var srcSrs in Directory.EnumerateFiles(legacyRuleSetsDir, "*.srs"))
                {
                    var dstSrs = Path.Combine(RuleSetsDirectory, Path.GetFileName(srcSrs));
                    if (!File.Exists(dstSrs))
                    {
                        File.Copy(srcSrs, dstSrs, overwrite: false);
                    }
                }
            }
        }
        catch
        {
        }
    }

    public AppState LoadState()
    {
        if (!File.Exists(StateFilePath))
        {
            var initial = new AppState();
            SaveState(initial);
            return initial;
        }

        try
        {
            var json = File.ReadAllText(StateFilePath);
            var state = JsonSerializer.Deserialize<AppState>(json, JsonOptions);
            if (state is null)
            {
                return new AppState();
            }

            // Ensure default rulesets exist if missing
            if (state.RuleSets.Count == 0)
            {
                state.RuleSets = AppState.CreateDefaultRuleSets();
            }
            if (string.IsNullOrWhiteSpace(state.ClashApiSecret))
            {
                state.ClashApiSecret = Guid.NewGuid().ToString("N");
            }
            if (string.IsNullOrWhiteSpace(state.SpeedTestUrl) ||
                string.Equals(state.SpeedTestUrl.Trim(), "https://speed.cloudflare.com/__down?bytes=10485760", StringComparison.OrdinalIgnoreCase))
            {
                state.SpeedTestUrl = DiagnosticsService.DefaultSpeedTestUrl;
            }
            if (string.IsNullOrWhiteSpace(state.AppUpdateRepo) ||
                string.Equals(state.AppUpdateRepo.Trim(), "leon2801630/SparkBox", StringComparison.OrdinalIgnoreCase))
            {
                state.AppUpdateRepo = AppUpdaterService.DefaultRepository;
            }
            return state;
        }
        catch
        {
            return new AppState();
        }
    }

    public void SaveState(AppState state)
    {
        Directory.CreateDirectory(AppDataDirectory);
        var json = JsonSerializer.Serialize(state, JsonOptions);
        WriteAtomic(StateFilePath, json);
    }

    public void SaveLastGoodConfig(string configJson)
    {
        WriteAtomic(LastGoodConfigPath, configJson);
    }

    public string? LoadLastGoodConfig()
    {
        return File.Exists(LastGoodConfigPath) ? File.ReadAllText(LastGoodConfigPath) : null;
    }

    public static void WriteAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        lock (WriteLock)
        {
            try
            {
                File.WriteAllText(tmp, content);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
                catch
                {
                }
                throw;
            }
        }
    }
}
