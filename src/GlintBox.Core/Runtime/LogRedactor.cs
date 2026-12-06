using System.Text.RegularExpressions;
using GlintBox.Core.Models;

namespace GlintBox.Core.Runtime;

public static class LogRedactor
{
    private static readonly Regex UuidRegex = new(
        @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b",
        RegexOptions.Compiled);

    private static readonly Regex SecretFieldRegex = new(
        @"(""(?:password|uuid|private_key|public_key|pre_shared_key|secret|token|Authorization)""\s*:\s*"")([^""]+)("")",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex BearerRegex = new(
        @"(Bearer\s+)([A-Za-z0-9\-._~+/]+=*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string Redact(string input, AppState? state = null)
    {
        if (string.IsNullOrEmpty(input)) return input;

        var result = UuidRegex.Replace(input, "[REDACTED_UUID]");
        result = SecretFieldRegex.Replace(result, "$1[REDACTED]$3");
        result = BearerRegex.Replace(result, "$1[REDACTED_TOKEN]");

        if (state is not null)
        {
            if (!string.IsNullOrWhiteSpace(state.ClashApiSecret))
            {
                result = result.Replace(state.ClashApiSecret, "[REDACTED_SECRET]", StringComparison.Ordinal);
            }

            foreach (var node in state.Nodes)
            {
                if (!string.IsNullOrWhiteSpace(node.Server) && node.Server.Length > 3)
                {
                    result = result.Replace(node.Server, "[REDACTED_SERVER]", StringComparison.OrdinalIgnoreCase);
                }
                if (!string.IsNullOrWhiteSpace(node.Password) && node.Password.Length > 3)
                {
                    result = result.Replace(node.Password, "[REDACTED_PASSWORD]", StringComparison.Ordinal);
                }
                if (!string.IsNullOrWhiteSpace(node.Uuid) && node.Uuid.Length > 6)
                {
                    result = result.Replace(node.Uuid, "[REDACTED_UUID]", StringComparison.OrdinalIgnoreCase);
                }
                if (!string.IsNullOrWhiteSpace(node.Tls.RealityPublicKey))
                {
                    result = result.Replace(node.Tls.RealityPublicKey, "[REDACTED_KEY]", StringComparison.Ordinal);
                }
                if (!string.IsNullOrWhiteSpace(node.WireGuard?.PrivateKey))
                {
                    result = result.Replace(node.WireGuard.PrivateKey, "[REDACTED_KEY]", StringComparison.Ordinal);
                }
            }

            foreach (var sub in state.Subscriptions)
            {
                if (!string.IsNullOrWhiteSpace(sub.Url))
                {
                    result = result.Replace(sub.Url, "[REDACTED_SUB_URL]", StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        return result;
    }

    public static string FormatRedactedLogBundle(IEnumerable<LogEntryItem> logs, AppState? state = null)
    {
        var lines = logs.Select(l =>
            $"[{l.Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{l.Level,-5}] [{l.Source}] {Redact(l.Message, state)}");
        return string.Join(Environment.NewLine, lines);
    }
}
