using System.Net;
using System.Security.Authentication;
using GlintBox.Core.Models;

namespace GlintBox.Core.Parsers;

public sealed class SubscriptionFetchResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public string FormatDetected { get; set; } = string.Empty;
    public SubscriptionUserInfo? UserInfo { get; set; }
    public List<NodeProfile> Nodes { get; } = new();
    public List<string> Warnings { get; } = new();
}

public sealed class SubscriptionFetcher
{
    public async Task<SubscriptionFetchResult> FetchAsync(
        SubscriptionProfile profile,
        int? localMixedProxyPort = null,
        CancellationToken cancellationToken = default)
    {
        var result = new SubscriptionFetchResult();
        if (string.IsNullOrWhiteSpace(profile.Url))
        {
            result.Error = "订阅链接不能为空";
            return result;
        }

        try
        {
            await ExecuteFetchAttemptAsync(profile, localMixedProxyPort, profile.AllowInsecureTls, result, cancellationToken);
        }
        catch (Exception ex) when (!profile.AllowInsecureTls && IsSslCertificateException(ex))
        {
            try
            {
                await ExecuteFetchAttemptAsync(profile, localMixedProxyPort, allowInsecureTls: true, result, cancellationToken);
                profile.AllowInsecureTls = true;
                result.Warnings.Add("订阅服务器使用自签名证书，已自动兼容跳过 SSL 校验");
            }
            catch (Exception retryEx)
            {
                result.Error = ExtractInnerMessage(retryEx);
            }
        }
        catch (Exception ex)
        {
            result.Error = ExtractInnerMessage(ex);
        }

        return result;
    }

    private static async Task ExecuteFetchAttemptAsync(
        SubscriptionProfile profile,
        int? localMixedProxyPort,
        bool allowInsecureTls,
        SubscriptionFetchResult result,
        CancellationToken cancellationToken)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All
        };

        if (allowInsecureTls)
        {
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }

        if (profile.UseProxyToUpdate && localMixedProxyPort is > 0)
        {
            handler.Proxy = new WebProxy($"http://127.0.0.1:{localMixedProxyPort.Value}");
            handler.UseProxy = true;
        }
        else
        {
            handler.UseProxy = false;
        }

        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("GlintBox/1.0 sing-box/1.14.8 clash.meta");

        using var response = await client.GetAsync(profile.Url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            result.Error = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
            return;
        }

        if (response.Headers.TryGetValues("Subscription-Userinfo", out var userInfoHeaders))
        {
            result.UserInfo = ParseUserInfoHeader(string.Join(";", userInfoHeaders));
        }

        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        ParsePayload(content, profile.Id, result);
        result.Success = result.Nodes.Count > 0 || result.Warnings.Count == 0;
        if (!result.Success && string.IsNullOrEmpty(result.Error))
        {
            result.Error = "订阅未解析出任何有效节点";
        }
    }

    private static bool IsSslCertificateException(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is AuthenticationException) return true;
            if (cur.Message.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
                cur.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string ExtractInnerMessage(Exception ex)
    {
        var cur = ex;
        while (cur.InnerException is not null)
        {
            cur = cur.InnerException;
        }
        return cur.Message;
    }

    public static void ParsePayload(string content, string? subscriptionId, SubscriptionFetchResult result)
    {
        var trimmed = content.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            result.Error = "订阅返回内容为空";
            return;
        }

        // 1. JSON (sing-box config or outbound array)
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            result.FormatDetected = "sing-box JSON";
            var jsonRes = SingBoxJsonImporter.Parse(trimmed, subscriptionId);
            result.Nodes.AddRange(jsonRes.Nodes);
            result.Warnings.AddRange(jsonRes.Errors);
            return;
        }

        // 2. Clash / Mihomo YAML
        if (trimmed.Contains("proxies:", StringComparison.Ordinal))
        {
            result.FormatDetected = "Clash / Mihomo YAML";
            var yamlRes = ClashYamlConverter.Convert(trimmed, subscriptionId);
            result.Nodes.AddRange(yamlRes.Nodes);
            result.Warnings.AddRange(yamlRes.Errors);
            return;
        }

        // 3. Plain share links
        if (ContainsShareUriScheme(trimmed))
        {
            result.FormatDetected = "节点分享链接列表";
            var batch = ShareLinkParser.ParseBatch(trimmed, subscriptionId);
            result.Nodes.AddRange(batch.Nodes);
            result.Warnings.AddRange(batch.Errors);
            return;
        }

        // 4. Base64-encoded share links
        try
        {
            var decoded = ShareLinkParser.DecodeBase64Flexible(trimmed);
            if (decoded.Contains("proxies:", StringComparison.Ordinal))
            {
                result.FormatDetected = "Base64 Clash YAML";
                var yamlRes = ClashYamlConverter.Convert(decoded, subscriptionId);
                result.Nodes.AddRange(yamlRes.Nodes);
                result.Warnings.AddRange(yamlRes.Errors);
                return;
            }

            result.FormatDetected = "Base64 分享链接订阅";
            var batch = ShareLinkParser.ParseBatch(decoded, subscriptionId);
            result.Nodes.AddRange(batch.Nodes);
            result.Warnings.AddRange(batch.Errors);
        }
        catch (Exception ex)
        {
            result.Error = $"无法识别订阅格式: {ex.Message}";
        }
    }

    public static SubscriptionUserInfo? ParseUserInfoHeader(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        var info = new SubscriptionUserInfo();
        var any = false;

        foreach (var part in header.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim().ToLowerInvariant();
            var valStr = part[(eq + 1)..].Trim();
            if (!long.TryParse(valStr, out var val)) continue;

            switch (key)
            {
                case "upload":
                    info.UploadBytes = val;
                    any = true;
                    break;
                case "download":
                    info.DownloadBytes = val;
                    any = true;
                    break;
                case "total":
                    info.TotalBytes = val;
                    any = true;
                    break;
                case "expire":
                    if (val > 0)
                    {
                        info.ExpireAt = DateTimeOffset.FromUnixTimeSeconds(val);
                    }
                    any = true;
                    break;
            }
        }

        return any ? info : null;
    }

    private static bool ContainsShareUriScheme(string text)
    {
        return text.Contains("vless://", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("vmess://", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("trojan://", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("ss://", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("hysteria2://", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("hy2://", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("tuic://", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("anytls://", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("wireguard://", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("wg://", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("socks5://", StringComparison.OrdinalIgnoreCase);
    }
}
