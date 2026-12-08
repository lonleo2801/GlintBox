using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GlintBox.Core.Runtime;

public sealed class AppReleaseInfo
{
    public string TagName { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ReleaseNotes { get; set; } = string.Empty;
    public string HtmlUrl { get; set; } = string.Empty;
    public DateTimeOffset? PublishedAt { get; set; }
    public string AssetName { get; set; } = string.Empty;
    public string? DownloadUrl { get; set; }
    public long AssetSizeBytes { get; set; }
    public string? Sha256SumsUrl { get; set; }
    public string? ExpectedSha256 { get; set; }
}

public sealed class AppUpdateCheckResult
{
    public bool Success { get; set; }
    public bool HasUpdate { get; set; }
    public string CurrentVersion { get; set; } = "1.0.0";
    public AppReleaseInfo? Release { get; set; }
    public string Message { get; set; } = string.Empty;
}

public sealed class AppUpdaterService
{
    public const string DefaultRepository = "lonleo2801/GlintBox";

    private static readonly Regex RepoPattern = new(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.Compiled);
    private static readonly Regex ChecksumLineRegex = new(@"^\s*([A-Fa-f0-9]{64})\s+\*?(.+?)\s*$", RegexOptions.Compiled);
    private static readonly Regex MarkdownHeadingRegex = new(@"^\s*(#{1,6})\s+(.+?)\s*#*\s*$", RegexOptions.Compiled);
    private static readonly Regex WinWordRegex = new(@"\bwin\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string GetCurrentAppVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(AppUpdaterService).Assembly;
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var normalized = NormalizeVersion(infoVer);
        if (!string.IsNullOrEmpty(normalized))
        {
            return normalized;
        }

        var v = asm.GetName().Version;
        if (v is not null)
        {
            return v.Build >= 0 ? $"{v.Major}.{v.Minor}.{v.Build}" : $"{v.Major}.{v.Minor}.0";
        }

        return "1.0.0";
    }

    public static string NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
        {
            s = s[1..];
        }
        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
        {
            s = s[..plusIdx];
        }
        return s.Trim();
    }

    public static bool IsNewerVersion(string currentVersion, string candidateTag)
    {
        var cur = ParseSemVer(currentVersion);
        var cand = ParseSemVer(candidateTag);
        if (cur is null || cand is null) return false;

        var coreCmp = cand.Value.Core.CompareTo(cur.Value.Core);
        if (coreCmp != 0) return coreCmp > 0;

        var curPre = cur.Value.PreRelease;
        var candPre = cand.Value.PreRelease;
        if (string.IsNullOrEmpty(curPre) && string.IsNullOrEmpty(candPre)) return false;
        if (string.IsNullOrEmpty(candPre)) return true; // stable > prerelease
        if (string.IsNullOrEmpty(curPre)) return false;

        return string.Compare(candPre, curPre, StringComparison.OrdinalIgnoreCase) > 0;
    }

    public static AppReleaseInfo? ParseReleaseJson(string json, string currentVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
        {
            return null;
        }

        var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
        var version = NormalizeVersion(tag);
        if (string.IsNullOrWhiteSpace(version)) return null;

        var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? tag : tag;
        var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;
        var htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? htmlEl.GetString() ?? string.Empty : string.Empty;

        DateTimeOffset? publishedAt = null;
        if (root.TryGetProperty("published_at", out var pubEl) &&
            DateTimeOffset.TryParse(pubEl.GetString(), out var parsedDate))
        {
            publishedAt = parsedDate;
        }

        string? preferredAssetName = null;
        string? preferredUrl = null;
        long preferredSize = 0;
        string? preferredDigest = null;

        string? fallbackExeName = null;
        string? fallbackExeUrl = null;
        long fallbackExeSize = 0;
        string? fallbackExeDigest = null;

        string? shaSumsUrl = null;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var assetName = asset.TryGetProperty("name", out var anEl) ? anEl.GetString() ?? string.Empty : string.Empty;
                var dlUrl = asset.TryGetProperty("browser_download_url", out var dlEl) ? dlEl.GetString() : null;
                var size = asset.TryGetProperty("size", out var szEl) && szEl.TryGetInt64(out var sVal) ? sVal : 0;
                var digestRaw = asset.TryGetProperty("digest", out var dgEl) ? dgEl.GetString() : null;
                var digest = ExtractSha256Digest(digestRaw);

                if (assetName.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
                    assetName.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                {
                    shaSumsUrl ??= dlUrl;
                    continue;
                }

                if (string.IsNullOrWhiteSpace(dlUrl) || !assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (assetName.Contains("win-x64", StringComparison.OrdinalIgnoreCase) &&
                    assetName.Contains("GlintBox-Setup", StringComparison.OrdinalIgnoreCase))
                {
                    preferredAssetName = assetName;
                    preferredUrl = dlUrl;
                    preferredSize = size;
                    preferredDigest = digest;
                }
                else if (fallbackExeUrl is null)
                {
                    fallbackExeName = assetName;
                    fallbackExeUrl = dlUrl;
                    fallbackExeSize = size;
                    fallbackExeDigest = digest;
                }
            }
        }

        return new AppReleaseInfo
        {
            TagName = tag,
            Version = version,
            Name = string.IsNullOrWhiteSpace(name) ? tag : name,
            ReleaseNotes = ExtractPlatformReleaseNotes(body, "windows"),
            HtmlUrl = htmlUrl,
            PublishedAt = publishedAt,
            AssetName = preferredAssetName ?? fallbackExeName ?? $"GlintBox-Setup-{version}-win-x64.exe",
            DownloadUrl = preferredUrl ?? fallbackExeUrl,
            AssetSizeBytes = preferredUrl is not null ? preferredSize : fallbackExeSize,
            Sha256SumsUrl = shaSumsUrl,
            ExpectedSha256 = preferredUrl is not null ? preferredDigest : fallbackExeDigest
        };
    }

    public static string? ParseSha256FromChecksums(string checksumsText, string assetName)
    {
        if (string.IsNullOrWhiteSpace(checksumsText) || string.IsNullOrWhiteSpace(assetName))
        {
            return null;
        }

        foreach (var rawLine in checksumsText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var m = ChecksumLineRegex.Match(rawLine);
            if (!m.Success) continue;

            var hash = m.Groups[1].Value;
            var file = Path.GetFileName(m.Groups[2].Value.Trim());
            if (file.Equals(assetName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToUpperInvariant();
            }
        }

        return null;
    }

    public static string ExtractPlatformReleaseNotes(string? rawBody, string targetPlatform = "windows")
    {
        if (string.IsNullOrWhiteSpace(rawBody)) return string.Empty;

        var target = targetPlatform.Trim().ToLowerInvariant();
        var lines = rawBody.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var foundAnyPlatformSection = false;
        string? currentSection = null;
        var currentSectionLevel = int.MaxValue;
        var targetLines = new List<string>();
        var commonLines = new List<string>();

        foreach (var line in lines)
        {
            var m = MarkdownHeadingRegex.Match(line);
            if (m.Success)
            {
                var level = m.Groups[1].Value.Length;
                var title = m.Groups[2].Value.Trim();
                var classified = ClassifyPlatformHeading(title);

                if (classified is "windows" or "android")
                {
                    foundAnyPlatformSection = true;
                    currentSection = classified;
                    currentSectionLevel = level;
                    continue;
                }

                if (classified == "common")
                {
                    currentSection = "common";
                    currentSectionLevel = level;
                    continue;
                }

                if (currentSection is not null && level <= currentSectionLevel)
                {
                    currentSection = null;
                    currentSectionLevel = int.MaxValue;
                }
                else if (currentSection is not null)
                {
                    if (currentSection == target) targetLines.Add(line);
                    else if (currentSection == "common") commonLines.Add(line);
                }
                continue;
            }

            if (currentSection == target) targetLines.Add(line);
            else if (currentSection == "common") commonLines.Add(line);
        }

        if (!foundAnyPlatformSection)
        {
            return rawBody.Trim();
        }

        var targetText = string.Join('\n', targetLines).Trim();
        var commonText = string.Join('\n', commonLines).Trim();
        if (targetText.Length > 0 && commonText.Length > 0) return $"{targetText}\n\n{commonText}";
        if (targetText.Length > 0) return targetText;
        if (commonText.Length > 0) return commonText;
        return string.Empty;
    }

    private static string? ClassifyPlatformHeading(string title)
    {
        var lower = title.Trim().ToLowerInvariant();
        var isWin = lower.Contains("windows", StringComparison.Ordinal) ||
                    lower.Contains("桌面端", StringComparison.Ordinal) ||
                    lower.Contains("电脑端", StringComparison.Ordinal) ||
                    lower.Contains("pc端", StringComparison.Ordinal) ||
                    WinWordRegex.IsMatch(lower);
        var isAndroid = lower.Contains("android", StringComparison.Ordinal) ||
                        lower.Contains("安卓", StringComparison.Ordinal);

        if (isWin && isAndroid) return null;
        if (isWin) return "windows";
        if (isAndroid) return "android";
        if (lower.Contains("common", StringComparison.Ordinal) ||
            lower.Contains("shared", StringComparison.Ordinal) ||
            lower.Contains("通用", StringComparison.Ordinal) ||
            lower.Contains("双端", StringComparison.Ordinal) ||
            lower.Contains("全平台", StringComparison.Ordinal))
        {
            return "common";
        }
        return null;
    }

    public async Task<AppUpdateCheckResult> CheckLatestReleaseAsync(
        string? repo,
        string? currentVersion,
        bool useProxy,
        int? mixedPort,
        CancellationToken ct = default)
    {
        var curVer = NormalizeVersion(currentVersion);
        if (string.IsNullOrWhiteSpace(curVer)) curVer = GetCurrentAppVersion();

        var normalizedRepo = string.IsNullOrWhiteSpace(repo) ? DefaultRepository : repo.Trim();
        if (!RepoPattern.IsMatch(normalizedRepo))
        {
            return new AppUpdateCheckResult
            {
                Success = false,
                HasUpdate = false,
                CurrentVersion = curVer,
                Message = $"GitHub 仓库格式无效（应为 owner/repo）: {normalizedRepo}"
            };
        }

        var apiUrl = $"https://api.github.com/repos/{normalizedRepo}/releases/latest";

        try
        {
            using var response = await SendWithProxyFallbackAsync(
                apiUrl,
                useProxy,
                mixedPort,
                TimeSpan.FromSeconds(15),
                HttpCompletionOption.ResponseContentRead,
                ct).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new AppUpdateCheckResult
                {
                    Success = true,
                    HasUpdate = false,
                    CurrentVersion = curVer,
                    Message = "当前仓库尚未发布正式 Release"
                };
            }

            if (!response.IsSuccessStatusCode)
            {
                return new AppUpdateCheckResult
                {
                    Success = false,
                    HasUpdate = false,
                    CurrentVersion = curVer,
                    Message = $"检查更新失败 (HTTP {(int)response.StatusCode})"
                };
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var release = ParseReleaseJson(json, curVer);
            if (release is null)
            {
                return new AppUpdateCheckResult
                {
                    Success = true,
                    HasUpdate = false,
                    CurrentVersion = curVer,
                    Message = "暂未找到已发布的版本信息"
                };
            }

            var hasUpdate = IsNewerVersion(curVer, release.TagName);
            return new AppUpdateCheckResult
            {
                Success = true,
                HasUpdate = hasUpdate,
                CurrentVersion = curVer,
                Release = release,
                Message = hasUpdate
                    ? $"发现新版本 v{release.Version}"
                    : $"当前已是最新版本 (v{curVer})"
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new AppUpdateCheckResult
            {
                Success = false,
                HasUpdate = false,
                CurrentVersion = curVer,
                Message = "检查更新已取消"
            };
        }
        catch (Exception ex)
        {
            return new AppUpdateCheckResult
            {
                Success = false,
                HasUpdate = false,
                CurrentVersion = curVer,
                Message = $"检查更新失败: {ex.Message}"
            };
        }
    }

    public async Task<string> DownloadInstallerAsync(
        AppReleaseInfo release,
        bool useProxy,
        int? mixedPort,
        IProgress<(long DownloadedBytes, long TotalBytes)>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(release.DownloadUrl))
        {
            throw new InvalidOperationException("该 Release 未附带适用于 Windows x64 的安装包 (.exe)");
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "GlintBoxUpdate");
        Directory.CreateDirectory(tempDir);

        var safeName = Path.GetFileName(string.IsNullOrWhiteSpace(release.AssetName)
            ? $"GlintBox-Setup-{release.Version}-win-x64.exe"
            : release.AssetName);
        var targetPath = Path.Combine(tempDir, safeName);
        var tempPartPath = $"{targetPath}.{Guid.NewGuid():N}.part";

        try
        {
            using (var response = await SendWithProxyFallbackAsync(
                release.DownloadUrl,
                useProxy,
                mixedPort,
                TimeSpan.FromMinutes(10),
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var totalBytes = response.Content.Headers.ContentLength ?? release.AssetSizeBytes;

                await using var netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fileStream = new FileStream(tempPartPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

                var buffer = new byte[65536];
                long downloaded = 0;
                int read;
                while ((read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;
                    progress?.Report((downloaded, totalBytes));
                }
            }

            VerifyPeHeaderAndSize(tempPartPath);

            var expectedSha = release.ExpectedSha256;
            if (string.IsNullOrWhiteSpace(expectedSha) && !string.IsNullOrWhiteSpace(release.Sha256SumsUrl))
            {
                expectedSha = await TryFetchExpectedSha256Async(release.Sha256SumsUrl, safeName, useProxy, mixedPort, ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(expectedSha))
            {
                var actualSha = await ComputeFileSha256Async(tempPartPath, ct).ConfigureAwait(false);
                if (!actualSha.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"安装包 SHA256 校验不匹配（期望 {expectedSha[..12]}...，实际 {actualSha[..12]}...），已取消安装。");
                }
            }

            File.Move(tempPartPath, targetPath, overwrite: true);
            return targetPath;
        }
        catch
        {
            try { if (File.Exists(tempPartPath)) File.Delete(tempPartPath); } catch { }
            try { if (File.Exists(targetPath)) File.Delete(targetPath); } catch { }
            throw;
        }
    }

    public static void LaunchInstallerForAutoUpdate(string installerPath)
    {
        if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath))
        {
            throw new FileNotFoundException("找不到已下载的安装包文件", installerPath);
        }

        var psi = new ProcessStartInfo(installerPath)
        {
            UseShellExecute = true,
            Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS /AUTOUPDATE=1"
        };
        Process.Start(psi);
    }

    private async Task<string?> TryFetchExpectedSha256Async(
        string checksumsUrl,
        string assetName,
        bool useProxy,
        int? mixedPort,
        CancellationToken ct)
    {
        try
        {
            using var resp = await SendWithProxyFallbackAsync(
                checksumsUrl,
                useProxy,
                mixedPort,
                TimeSpan.FromSeconds(15),
                HttpCompletionOption.ResponseContentRead,
                ct).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode) return null;
            var content = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseSha256FromChecksums(content, assetName);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<HttpResponseMessage> SendWithProxyFallbackAsync(
        string url,
        bool useProxy,
        int? mixedPort,
        TimeSpan timeout,
        HttpCompletionOption completionOption,
        CancellationToken ct)
    {
        if (useProxy && mixedPort is > 0)
        {
            try
            {
                using var proxyClient = CreateHttpClient(useProxy: true, mixedPort.Value, timeout);
                return await proxyClient.GetAsync(url, completionOption, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Proxy attempt failed; fall back to direct network
            }
        }

        using var directClient = CreateHttpClient(useProxy: false, mixedPort: null, timeout);
        return await directClient.GetAsync(url, completionOption, ct).ConfigureAwait(false);
    }

    private static HttpClient CreateHttpClient(bool useProxy, int? mixedPort, TimeSpan timeout)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        if (useProxy && mixedPort is > 0)
        {
            handler.Proxy = new WebProxy($"http://127.0.0.1:{mixedPort.Value}");
            handler.UseProxy = true;
        }
        else
        {
            handler.UseProxy = false;
        }

        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"GlintBox-Updater/{GetCurrentAppVersion()}");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static void VerifyPeHeaderAndSize(string filePath)
    {
        var fi = new FileInfo(filePath);
        if (!fi.Exists || fi.Length < 1024 * 1024)
        {
            throw new InvalidDataException("下载的安装包文件不完整或体积异常。");
        }

        Span<byte> header = stackalloc byte[2];
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Read(header) < 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
        {
            throw new InvalidDataException("下载的文件不是有效的 Windows 可执行安装包（缺少 MZ 文件头）。");
        }
    }

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static string? ExtractSha256Digest(string? digestRaw)
    {
        if (string.IsNullOrWhiteSpace(digestRaw)) return null;
        var s = digestRaw.Trim();
        if (s.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            s = s[7..].Trim();
        }
        return s.Length == 64 ? s.ToUpperInvariant() : null;
    }

    private readonly record struct ParsedSemVer(Version Core, string PreRelease);

    private static ParsedSemVer? ParseSemVer(string? raw)
    {
        var s = NormalizeVersion(raw);
        if (string.IsNullOrWhiteSpace(s)) return null;

        var pre = string.Empty;
        var dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            pre = s[(dashIdx + 1)..].Trim();
            s = s[..dashIdx].Trim();
        }

        var parts = s.Split('.');
        if (parts.Length < 2 || parts.Length > 4) return null;

        if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor))
        {
            return null;
        }

        var patch = 0;
        if (parts.Length >= 3 && !int.TryParse(parts[2], out patch)) return null;
        var rev = 0;
        if (parts.Length == 4 && !int.TryParse(parts[3], out rev)) return null;

        return new ParsedSemVer(new Version(major, minor, patch, rev), pre);
    }
}
