using System.Text.RegularExpressions;

namespace GlintBox.Core.Parsers;

public static class RegionDetector
{
    private sealed record RegionSpec(string Code, string DisplayName, string[] Keywords);

    private static readonly RegionSpec[] Regions =
    {
        new("US", "US · 美国", new[] { "🇺🇸", "美国", "美西", "美东", "洛杉矶", "圣何塞", "西雅图", "纽约", "芝加哥", "达拉斯", "硅谷", "迈阿密", "凤凰城", "United States", "America", "USA", "Los Angeles", "San Jose", "Seattle", "New York", "Dallas", "Chicago", "Silicon Valley", "Miami", "LAX", "SJC", "SEA", "JFK", "ORD", "DFW", "SFO", "IAD" }),
        new("JP", "JP · 日本", new[] { "🇯🇵", "日本", "东京", "大阪", "名古屋", "福冈", "Japan", "Tokyo", "Osaka", "Nagoya", "TYO", "NRT", "HND", "KIX" }),
        new("SG", "SG · 新加坡", new[] { "🇸🇬", "新加坡", "狮城", "Singapore", "SIN" }),
        new("TW", "TW · 台湾", new[] { "🇹🇼", "台湾", "台北", "新北", "高雄", "台中", "Taiwan", "Taipei", "Taichung", "Kaohsiung", "TPE" }),
        new("HK", "HK · 香港", new[] { "🇭🇰", "香港", "Hong Kong", "HongKong", "HKG" }),
        new("MO", "MO · 澳门", new[] { "🇲🇴", "澳门", "Macau", "Macao", "MFM" }),
        new("KR", "KR · 韩国", new[] { "🇰🇷", "韩国", "首尔", "釜山", "Korea", "Seoul", "Busan", "ICN", "SEL" }),
        new("GB", "GB · 英国", new[] { "🇬🇧", "英国", "伦敦", "曼彻斯特", "United Kingdom", "Britain", "London", "Manchester", "UK", "LHR", "LON" }),
        new("DE", "DE · 德国", new[] { "🇩🇪", "德国", "法兰克福", "柏林", "慕尼黑", "Germany", "Frankfurt", "Berlin", "Munich", "FRA" }),
        new("NL", "NL · 荷兰", new[] { "🇳🇱", "荷兰", "阿姆斯特丹", "Netherlands", "Amsterdam", "AMS" }),
        new("FR", "FR · 法国", new[] { "🇫🇷", "法国", "巴黎", "马赛", "France", "Paris", "CDG" }),
        new("CA", "CA · 加拿大", new[] { "🇨🇦", "加拿大", "多伦多", "温哥华", "蒙特利尔", "Canada", "Toronto", "Vancouver", "Montreal", "YYZ", "YVR" }),
        new("AU", "AU · 澳大利亚", new[] { "🇦🇺", "澳大利亚", "澳洲", "悉尼", "墨尔本", "Australia", "Sydney", "Melbourne", "SYD", "MEL" }),
        new("CH", "CH · 瑞士", new[] { "🇨🇭", "瑞士", "苏黎世", "日内瓦", "Switzerland", "Zurich", "Geneva", "ZRH" }),
        new("SE", "SE · 瑞典", new[] { "🇸🇪", "瑞典", "斯德哥尔摩", "Sweden", "Stockholm", "ARN" }),
        new("FI", "FI · 芬兰", new[] { "🇫🇮", "芬兰", "赫尔辛基", "Finland", "Helsinki", "HEL" }),
        new("IE", "IE · 爱尔兰", new[] { "🇮🇪", "爱尔兰", "都柏林", "Ireland", "Dublin", "DUB" }),
        new("IN", "IN · 印度", new[] { "🇮🇳", "印度", "孟买", "新德里", "班加罗尔", "India", "Mumbai", "Delhi", "Bangalore", "BOM" }),
        new("MY", "MY · 马来西亚", new[] { "🇲🇾", "马来西亚", "大马", "吉隆坡", "Malaysia", "Kuala Lumpur", "KUL" }),
        new("TH", "TH · 泰国", new[] { "🇹🇭", "泰国", "曼谷", "Thailand", "Bangkok", "BKK" }),
        new("PH", "PH · 菲律宾", new[] { "🇵🇭", "菲律宾", "马尼拉", "Philippines", "Manila", "MNL" }),
        new("VN", "VN · 越南", new[] { "🇻🇳", "越南", "胡志明", "河内", "Vietnam", "Ho Chi Minh", "Hanoi", "SGN", "HAN" }),
        new("ID", "ID · 印尼", new[] { "🇮🇩", "印度尼西亚", "印尼", "雅加达", "Indonesia", "Jakarta", "CGK" }),
        new("TR", "TR · 土耳其", new[] { "🇹🇷", "土耳其", "伊斯坦布尔", "Turkey", "Istanbul", "IST" }),
        new("RU", "RU · 俄罗斯", new[] { "🇷🇺", "俄罗斯", "莫斯科", "圣彼得堡", "Russia", "Moscow", "SVO" }),
        new("CN", "CN · 中国大陆", new[] { "🇨🇳", "中国", "大陆", "回国", "北京", "上海", "广州", "深圳", "China", "Beijing", "Shanghai" }),
        new("IR", "IR · 伊朗", new[] { "🇮🇷", "伊朗", "Iran" }),
        new("KP", "KP · 朝鲜", new[] { "🇰🇵", "朝鲜", "North Korea" }),
        new("BY", "BY · 白俄罗斯", new[] { "🇧🇾", "白俄罗斯", "Belarus" })
    };

    private static readonly HashSet<string> ClaudeRestrictedCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "CN", "HK", "MO", "RU", "KP", "IR", "BY"
    };

    private static readonly Regex IsoBoundaryRegex = new(
        @"(?:^|[^A-Za-z])(US|JP|SG|TW|HK|MO|KR|GB|UK|DE|NL|FR|CA|AU|CH|SE|FI|IE|IN|MY|TH|PH|VN|ID|TR|RU|CN|IR|KP|BY)(?:[^A-Za-z]|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static (string Code, string Display) Detect(string? nodeName, string? serverHost = null)
    {
        var text = nodeName ?? string.Empty;

        foreach (var region in Regions)
        {
            foreach (var kw in region.Keywords)
            {
                if (IsAsciiToken(kw))
                {
                    if (ContainsWord(text, kw))
                    {
                        return (region.Code, region.DisplayName);
                    }
                }
                else
                {
                    if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
                    {
                        return (region.Code, region.DisplayName);
                    }
                }
            }
        }

        var match = IsoBoundaryRegex.Match(text);
        if (match.Success)
        {
            var code = match.Groups[1].Value.ToUpperInvariant();
            if (code == "UK") code = "GB";
            var found = Regions.FirstOrDefault(r => r.Code.Equals(code, StringComparison.OrdinalIgnoreCase));
            if (found is not null)
            {
                return (found.Code, found.DisplayName);
            }
        }

        if (!string.IsNullOrWhiteSpace(serverHost))
        {
            var hostLower = serverHost.ToLowerInvariant();
            if (hostLower.EndsWith(".jp")) return ("JP", "JP · 日本");
            if (hostLower.EndsWith(".sg")) return ("SG", "SG · 新加坡");
            if (hostLower.EndsWith(".tw")) return ("TW", "TW · 台湾");
            if (hostLower.EndsWith(".hk")) return ("HK", "HK · 香港");
            if (hostLower.EndsWith(".uk")) return ("GB", "GB · 英国");
            if (hostLower.EndsWith(".de")) return ("DE", "DE · 德国");
            if (hostLower.EndsWith(".nl")) return ("NL", "NL · 荷兰");
            if (hostLower.EndsWith(".us")) return ("US", "US · 美国");
        }

        return ("UNKNOWN", "未识别地区");
    }

    public static string GetDisplayName(string? regionCode)
    {
        if (string.IsNullOrWhiteSpace(regionCode) || regionCode.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase))
        {
            return "未识别地区";
        }

        var normalized = regionCode.Equals("UK", StringComparison.OrdinalIgnoreCase)
            ? "GB"
            : regionCode.ToUpperInvariant();

        var found = Regions.FirstOrDefault(r => r.Code.Equals(normalized, StringComparison.OrdinalIgnoreCase));
        return found?.DisplayName ?? normalized;
    }

    public static bool IsClaudeRestrictedRegion(string? regionCode)
    {
        return !string.IsNullOrWhiteSpace(regionCode) && ClaudeRestrictedCodes.Contains(regionCode);
    }

    public static string? GetClaudeRegionWarning(string? regionCode, string? nodeName = null)
    {
        if (string.IsNullOrWhiteSpace(regionCode) || regionCode.Equals("UNKNOWN", StringComparison.OrdinalIgnoreCase))
        {
            return $"节点“{nodeName ?? "未命名"}”未能识别归属地区，建议先执行“Claude 专项连通性检测”确认出口不在受限区域。";
        }

        if (IsClaudeRestrictedRegion(regionCode))
        {
            var display = GetDisplayName(regionCode);
            return $"警告：节点“{nodeName ?? "未命名"}”识别为 Anthropic 受限地区（{display}），直连 Claude 极易被拦截或触发封号风险，建议改用美国/日本/新加坡等干净落地节点或开启前置中转链式代理。";
        }

        return null;
    }

    private static bool IsAsciiToken(string s)
    {
        foreach (var ch in s)
        {
            if (ch > 127) return false;
        }
        return true;
    }

    private static bool ContainsWord(string text, string word)
    {
        var idx = 0;
        while ((idx = text.IndexOf(word, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var leftOk = idx == 0 || !char.IsAsciiLetter(text[idx - 1]);
            var rightIdx = idx + word.Length;
            var rightOk = rightIdx >= text.Length || !char.IsAsciiLetter(text[rightIdx]);
            if (leftOk && rightOk)
            {
                return true;
            }
            idx += Math.Max(1, word.Length);
        }
        return false;
    }
}
