using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GlintBox.Core.Models;

namespace GlintBox.Core.Config;

public static class BackupService
{
    private const int Pbkdf2Iterations = 100_000;

    public static string ExportBackup(AppState state, string? password = null)
    {
        if (string.IsNullOrEmpty(password))
        {
            var envelope = new BackupEnvelope
            {
                Encrypted = false,
                PlainState = state
            };
            return JsonSerializer.Serialize(envelope, ConfigStore.JsonOptions);
        }

        var stateJson = JsonSerializer.Serialize(state, ConfigStore.JsonOptions);
        var plaintext = Encoding.UTF8.GetBytes(stateJson);

        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = DeriveKey(password, salt);

        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];

        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag);
        }

        var encryptedEnvelope = new BackupEnvelope
        {
            Encrypted = true,
            Kdf = "PBKDF2-SHA256",
            Iterations = Pbkdf2Iterations,
            SaltBase64 = Convert.ToBase64String(salt),
            NonceBase64 = Convert.ToBase64String(nonce),
            TagBase64 = Convert.ToBase64String(tag),
            CiphertextBase64 = Convert.ToBase64String(ciphertext)
        };

        return JsonSerializer.Serialize(encryptedEnvelope, ConfigStore.JsonOptions);
    }

    public static AppState ImportBackup(string backupJson, AppState currentState, BackupImportMode mode, string? password = null)
    {
        var envelope = JsonSerializer.Deserialize<BackupEnvelope>(backupJson, ConfigStore.JsonOptions)
                       ?? throw new InvalidDataException("无效的备份文件格式");

        AppState imported;
        if (!envelope.Encrypted)
        {
            imported = envelope.PlainState ?? throw new InvalidDataException("备份文件缺少配置内容");
        }
        else
        {
            if (string.IsNullOrEmpty(password))
            {
                throw new UnauthorizedAccessException("该备份文件已加密，请提供解密密码");
            }

            var salt = Convert.FromBase64String(envelope.SaltBase64 ?? throw new InvalidDataException("缺少 Salt"));
            var nonce = Convert.FromBase64String(envelope.NonceBase64 ?? throw new InvalidDataException("缺少 Nonce"));
            var tag = Convert.FromBase64String(envelope.TagBase64 ?? throw new InvalidDataException("缺少 Tag"));
            var ciphertext = Convert.FromBase64String(envelope.CiphertextBase64 ?? throw new InvalidDataException("缺少密文"));

            var iterations = envelope.Iterations > 0 ? envelope.Iterations : Pbkdf2Iterations;
            var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
            var plaintext = new byte[ciphertext.Length];

            try
            {
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(nonce, ciphertext, tag, plaintext);
            }
            catch (CryptographicException)
            {
                throw new UnauthorizedAccessException("密码错误或备份文件已损坏");
            }

            var stateJson = Encoding.UTF8.GetString(plaintext);
            imported = JsonSerializer.Deserialize<AppState>(stateJson, ConfigStore.JsonOptions)
                       ?? throw new InvalidDataException("解密后状态解析失败");
        }

        if (mode == BackupImportMode.Overwrite)
        {
            if (imported.RuleSets.Count == 0)
            {
                imported.RuleSets = AppState.CreateDefaultRuleSets();
            }
            return imported;
        }

        // Merge mode
        var merged = JsonSerializer.Deserialize<AppState>(
            JsonSerializer.Serialize(currentState, ConfigStore.JsonOptions), ConfigStore.JsonOptions)!;

        foreach (var node in imported.Nodes)
        {
            if (!merged.Nodes.Any(n => n.Id == node.Id || (n.Name == node.Name && n.Server == node.Server && n.Port == node.Port)))
            {
                merged.Nodes.Add(node);
            }
        }

        foreach (var sub in imported.Subscriptions)
        {
            if (!merged.Subscriptions.Any(s => s.Url.Equals(sub.Url, StringComparison.OrdinalIgnoreCase)))
            {
                merged.Subscriptions.Add(sub);
            }
        }

        foreach (var raw in imported.RawProfiles)
        {
            if (!merged.RawProfiles.Any(r => r.Id == raw.Id))
            {
                merged.RawProfiles.Add(raw);
            }
        }

        var maxOrder = merged.CustomRules.Count > 0 ? merged.CustomRules.Max(r => r.Order) : 0;
        foreach (var cr in imported.CustomRules)
        {
            if (!merged.CustomRules.Any(r => r.MatchType == cr.MatchType && r.Pattern == cr.Pattern && r.Action == cr.Action))
            {
                cr.Order = ++maxOrder;
                merged.CustomRules.Add(cr);
            }
        }

        foreach (var d in imported.ClaudePreset.CustomDomains)
        {
            if (!merged.ClaudePreset.CustomDomains.Contains(d, StringComparer.OrdinalIgnoreCase))
            {
                merged.ClaudePreset.CustomDomains.Add(d);
            }
        }

        foreach (var app in imported.KillSwitch.ProtectedAppPaths)
        {
            if (!merged.KillSwitch.ProtectedAppPaths.Contains(app, StringComparer.OrdinalIgnoreCase))
            {
                merged.KillSwitch.ProtectedAppPaths.Add(app);
            }
        }

        return merged;
    }

    public static bool IsEncryptedBackup(string backupJson)
    {
        try
        {
            var env = JsonSerializer.Deserialize<BackupEnvelope>(backupJson, ConfigStore.JsonOptions);
            return env?.Encrypted == true;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] DeriveKey(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
}
