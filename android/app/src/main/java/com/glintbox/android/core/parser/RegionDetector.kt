package com.glintbox.android.core.parser

object RegionDetector {
    private data class RegionSpec(val code: String, val displayName: String, val keywords: List<String>)

    private val regions = listOf(
        RegionSpec("US", "US · 美国", listOf("🇺🇸", "美国", "美西", "美东", "洛杉矶", "圣何塞", "西雅图", "纽约", "芝加哥", "达拉斯", "硅谷", "迈阿密", "凤凰城", "United States", "America", "USA", "Los Angeles", "San Jose", "Seattle", "New York", "Dallas", "Chicago", "Silicon Valley", "Miami", "LAX", "SJC", "SEA", "JFK", "ORD", "DFW", "SFO", "IAD")),
        RegionSpec("JP", "JP · 日本", listOf("🇯🇵", "日本", "东京", "大阪", "名古屋", "福冈", "Japan", "Tokyo", "Osaka", "Nagoya", "TYO", "NRT", "HND", "KIX")),
        RegionSpec("SG", "SG · 新加坡", listOf("🇸🇬", "新加坡", "狮城", "Singapore", "SIN")),
        RegionSpec("TW", "TW · 台湾", listOf("🇹🇼", "台湾", "台北", "新北", "高雄", "台中", "Taiwan", "Taipei", "Taichung", "Kaohsiung", "TPE")),
        RegionSpec("HK", "HK · 香港", listOf("🇭🇰", "香港", "Hong Kong", "HongKong", "HKG")),
        RegionSpec("MO", "MO · 澳门", listOf("🇲🇴", "澳门", "Macau", "Macao", "MFM")),
        RegionSpec("KR", "KR · 韩国", listOf("🇰🇷", "韩国", "首尔", "釜山", "Korea", "Seoul", "Busan", "ICN", "SEL")),
        RegionSpec("GB", "GB · 英国", listOf("🇬🇧", "英国", "伦敦", "曼彻斯特", "United Kingdom", "Britain", "London", "Manchester", "UK", "LHR", "LON")),
        RegionSpec("DE", "DE · 德国", listOf("🇩🇪", "德国", "法兰克福", "柏林", "慕尼黑", "Germany", "Frankfurt", "Berlin", "Munich", "FRA")),
        RegionSpec("NL", "NL · 荷兰", listOf("🇳🇱", "荷兰", "阿姆斯特丹", "Netherlands", "Amsterdam", "AMS")),
        RegionSpec("FR", "FR · 法国", listOf("🇫🇷", "法国", "巴黎", "马赛", "France", "Paris", "CDG")),
        RegionSpec("CA", "CA · 加拿大", listOf("🇨🇦", "加拿大", "多伦多", "温哥华", "蒙特利尔", "Canada", "Toronto", "Vancouver", "Montreal", "YYZ", "YVR")),
        RegionSpec("AU", "AU · 澳大利亚", listOf("🇦🇺", "澳大利亚", "澳洲", "悉尼", "墨尔本", "Australia", "Sydney", "Melbourne", "SYD", "MEL")),
        RegionSpec("CH", "CH · 瑞士", listOf("🇨🇭", "瑞士", "苏黎世", "日内瓦", "Switzerland", "Zurich", "Geneva", "ZRH")),
        RegionSpec("SE", "SE · 瑞典", listOf("🇸🇪", "瑞典", "斯德哥尔摩", "Sweden", "Stockholm", "ARN")),
        RegionSpec("FI", "FI · 芬兰", listOf("🇫🇮", "芬兰", "赫尔辛基", "Finland", "Helsinki", "HEL")),
        RegionSpec("IE", "IE · 爱尔兰", listOf("🇮🇪", "爱尔兰", "都柏林", "Ireland", "Dublin", "DUB")),
        RegionSpec("IN", "IN · 印度", listOf("🇮🇳", "印度", "孟买", "新德里", "班加罗尔", "India", "Mumbai", "Delhi", "Bangalore", "BOM")),
        RegionSpec("MY", "MY · 马来西亚", listOf("🇲🇾", "马来西亚", "大马", "吉隆坡", "Malaysia", "Kuala Lumpur", "KUL")),
        RegionSpec("TH", "TH · 泰国", listOf("🇹🇭", "泰国", "曼谷", "Thailand", "Bangkok", "BKK")),
        RegionSpec("PH", "PH · 菲律宾", listOf("🇵🇭", "菲律宾", "马尼拉", "Philippines", "Manila", "MNL")),
        RegionSpec("VN", "VN · 越南", listOf("🇻🇳", "越南", "胡志明", "河内", "Vietnam", "Ho Chi Minh", "Hanoi", "SGN", "HAN")),
        RegionSpec("ID", "ID · 印尼", listOf("🇮🇩", "印度尼西亚", "印尼", "雅加达", "Indonesia", "Jakarta", "CGK")),
        RegionSpec("TR", "TR · 土耳其", listOf("🇹🇷", "土耳其", "伊斯坦布尔", "Turkey", "Istanbul", "IST")),
        RegionSpec("RU", "RU · 俄罗斯", listOf("🇷🇺", "俄罗斯", "莫斯科", "圣彼得堡", "Russia", "Moscow", "SVO")),
        RegionSpec("CN", "CN · 中国大陆", listOf("🇨🇳", "中国", "大陆", "回国", "北京", "上海", "广州", "深圳", "China", "Beijing", "Shanghai")),
        RegionSpec("IR", "IR · 伊朗", listOf("🇮🇷", "伊朗", "Iran")),
        RegionSpec("KP", "KP · 朝鲜", listOf("🇰🇵", "朝鲜", "North Korea")),
        RegionSpec("BY", "BY · 白俄罗斯", listOf("🇧🇾", "白俄罗斯", "Belarus"))
    )

    private val isoBoundaryRegex = Regex(
        "(?:^|[^A-Za-z])(US|JP|SG|TW|HK|MO|KR|GB|UK|DE|NL|FR|CA|AU|CH|SE|FI|IE|IN|MY|TH|PH|VN|ID|TR|RU|CN|IR|KP|BY)(?:[^A-Za-z]|$)",
        RegexOption.IGNORE_CASE
    )

    fun detect(nodeName: String?, serverHost: String? = null): Pair<String, String> {
        val text = nodeName.orEmpty()

        for (region in regions) {
            for (kw in region.keywords) {
                if (isAsciiToken(kw)) {
                    if (containsWord(text, kw)) {
                        return region.code to region.displayName
                    }
                } else if (text.contains(kw, ignoreCase = true)) {
                    return region.code to region.displayName
                }
            }
        }

        val match = isoBoundaryRegex.find(text)
        if (match != null) {
            var code = match.groupValues[1].uppercase()
            if (code == "UK") code = "GB"
            val found = regions.firstOrNull { it.code.equals(code, ignoreCase = true) }
            if (found != null) {
                return found.code to found.displayName
            }
        }

        if (!serverHost.isNullOrBlank()) {
            val hostLower = serverHost.lowercase()
            when {
                hostLower.endsWith(".jp") -> return "JP" to "JP · 日本"
                hostLower.endsWith(".sg") -> return "SG" to "SG · 新加坡"
                hostLower.endsWith(".tw") -> return "TW" to "TW · 台湾"
                hostLower.endsWith(".hk") -> return "HK" to "HK · 香港"
                hostLower.endsWith(".uk") -> return "GB" to "GB · 英国"
                hostLower.endsWith(".de") -> return "DE" to "DE · 德国"
                hostLower.endsWith(".nl") -> return "NL" to "NL · 荷兰"
                hostLower.endsWith(".us") -> return "US" to "US · 美国"
            }
        }

        return "UNKNOWN" to "未识别地区"
    }

    fun getDisplayName(regionCode: String?): String {
        if (regionCode.isNullOrBlank() || regionCode.equals("UNKNOWN", ignoreCase = true)) {
            return "未识别地区"
        }
        val normalized = if (regionCode.equals("UK", ignoreCase = true)) "GB" else regionCode.uppercase()
        return regions.firstOrNull { it.code.equals(normalized, ignoreCase = true) }?.displayName ?: normalized
    }

    private fun isAsciiToken(s: String): Boolean = s.all { it.code <= 127 }

    private fun containsWord(text: String, word: String): Boolean {
        var idx = 0
        while (true) {
            idx = text.indexOf(word, idx, ignoreCase = true)
            if (idx < 0) break
            val leftOk = idx == 0 || !isAsciiLetter(text[idx - 1])
            val rightIdx = idx + word.length
            val rightOk = rightIdx >= text.length || !isAsciiLetter(text[rightIdx])
            if (leftOk && rightOk) return true
            idx += maxOf(1, word.length)
        }
        return false
    }

    private fun isAsciiLetter(ch: Char): Boolean = ch in 'a'..'z' || ch in 'A'..'Z'
}
