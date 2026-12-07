package com.glintbox.android.core.config

import com.glintbox.android.core.parser.RegionDetector
import com.glintbox.android.core.parser.ShareLinkParser
import com.glintbox.android.model.AppState
import com.glintbox.android.model.ClaudePresetConfig
import com.glintbox.android.model.CustomRule
import com.glintbox.android.model.RoutingMode
import com.glintbox.android.model.RuleActionType
import com.glintbox.android.model.RuleMatchType
import com.glintbox.android.model.RuleTestInput
import com.glintbox.android.model.RuleTestResult
import java.net.InetAddress

object RuleSimulator {
    fun evaluate(state: AppState, input: RuleTestInput): RuleTestResult {
        val target = (input.domainOrIp ?: "").trim()
        val proc = (input.processOrPackage ?: "").trim()
        val parsedIp = if (target.isNotEmpty() && ShareLinkParser.isIpAddressLiteral(target)) {
            runCatching { InetAddress.getByName(target.trimStart('[').trimEnd(']')) }.getOrNull()
        } else null
        val isIp = parsedIp != null

        if (state.routingMode == RoutingMode.DIRECT) {
            return RuleTestResult(
                matchedRule = "分流模式 = 全局直连 (Direct)",
                action = "直连",
                targetOutbound = "direct",
                dnsServer = state.dnsOverride.domesticDns
            )
        }

        if (parsedIp != null && isPrivateOrLoopback(parsedIp)) {
            return RuleTestResult(
                matchedRule = "内置私有/局域网 IP 段",
                action = "直连",
                targetOutbound = "direct",
                dnsServer = "local"
            )
        }

        for (rule in state.customRules.filter { it.enabled }.sortedBy { it.order }) {
            if (matchesCustomRule(rule, target, isIp, parsedIp, proc)) {
                if (rule.action == RuleActionType.CLAUDE) {
                    return evaluateClaudeMatch(state, "自定义规则: ${rule.name}")
                }
                val targetOutbound = resolveActionLabel(rule.action, rule.targetNodeId, state)
                return RuleTestResult(
                    matchedRule = "自定义规则: ${rule.name}",
                    action = rule.action.displayName,
                    targetOutbound = targetOutbound,
                    dnsServer = if (rule.action == RuleActionType.DIRECT) state.dnsOverride.domesticDns else state.dnsOverride.remoteDns
                )
            }
        }

        if (state.claudePreset.enabled && matchesClaude(state.claudePreset, target, isIp, parsedIp, proc)) {
            return evaluateClaudeMatch(state, "Claude 预设规则")
        }

        if (state.routingMode == RoutingMode.GLOBAL) {
            val mainNode = state.nodes.firstOrNull { it.id == state.activeNodeId }
            return RuleTestResult(
                matchedRule = "分流模式 = 全局代理 (Global)",
                action = "代理",
                targetOutbound = mainNode?.name ?: "proxy",
                dnsServer = state.dnsOverride.remoteDns
            )
        }

        if (!isIp && (target.endsWith(".cn", ignoreCase = true) || isKnownDomesticDomain(target))) {
            return RuleTestResult(
                matchedRule = "geosite-cn (中国大陆域名规则集)",
                action = "直连",
                targetOutbound = "direct",
                dnsServer = state.dnsOverride.domesticDns
            )
        }

        val activeNode = state.nodes.firstOrNull { it.id == state.activeNodeId }
        return RuleTestResult(
            matchedRule = "默认兜底规则 (Final -> 代理)",
            action = "代理",
            targetOutbound = activeNode?.name ?: "proxy",
            dnsServer = if (state.dnsOverride.enabled) state.dnsOverride.remoteDns else state.dnsOverride.domesticDns
        )
    }

    private fun matchesCustomRule(rule: CustomRule, target: String, isIp: Boolean, ip: InetAddress?, proc: String): Boolean {
        val items = rule.pattern.split(',', ';', '\n').map { it.trim() }.filter { it.isNotEmpty() }
        for (item in items) {
            when (rule.matchType) {
                RuleMatchType.DOMAIN ->
                    if (target.isNotEmpty() && target.equals(item, ignoreCase = true)) return true

                RuleMatchType.DOMAIN_SUFFIX -> {
                    val clean = item.trimStart('.')
                    if (target.isNotEmpty() &&
                        (target.equals(clean, ignoreCase = true) || target.endsWith(".$clean", ignoreCase = true))
                    ) return true
                }

                RuleMatchType.DOMAIN_KEYWORD ->
                    if (target.isNotEmpty() && target.contains(item, ignoreCase = true)) return true

                RuleMatchType.DOMAIN_REGEX ->
                    if (target.isNotEmpty() && runCatching { Regex(item, RegexOption.IGNORE_CASE).containsMatchIn(target) }.getOrDefault(false)) return true

                RuleMatchType.PROCESS_NAME -> {
                    val baseName = proc.substringAfterLast('/').substringAfterLast('\\')
                    if (baseName.isNotEmpty() && baseName.equals(item, ignoreCase = true)) return true
                }

                RuleMatchType.PROCESS_PATH ->
                    if (proc.isNotEmpty() && proc.equals(item, ignoreCase = true)) return true

                RuleMatchType.IP_CIDR ->
                    if (isIp && ip != null && ipInCidr(ip, item)) return true

                RuleMatchType.GEO_IP, RuleMatchType.RULE_SET -> Unit
            }
        }
        return false
    }

    private fun evaluateClaudeMatch(state: AppState, matchedLabel: String): RuleTestResult {
        val landing = state.nodes.firstOrNull { it.id == state.claudePreset.dedicatedNodeId }
            ?: state.nodes.firstOrNull { it.id == state.activeNodeId }
        val transit = state.nodes.firstOrNull { it.id == state.claudePreset.chainTransitNodeId }
        val useClaude = state.claudePreset.enabled
        val warnings = mutableListOf<String>()
        if (landing != null && state.claudePreset.warnRestrictedRegion) {
            val restricted = setOf("CN", "HK", "MO", "RU", "KP", "IR", "BY")
            if (landing.regionCode?.uppercase() in restricted) {
                warnings.add("警告：节点「${landing.name}」识别为受限地区（${RegionDetector.getDisplayName(landing.regionCode)}）。")
            }
        }
        return RuleTestResult(
            matchedRule = matchedLabel,
            action = if (useClaude) "Claude 专属通道" else "代理",
            targetOutbound = if (useClaude && transit != null && landing != null && transit.id != landing.id) {
                "${transit.name} → ${landing.name} (链式代理)"
            } else {
                landing?.name ?: if (useClaude) "claude" else "proxy"
            },
            dnsServer = state.dnsOverride.remoteDns,
            warnings = warnings
        )
    }

    private fun matchesClaude(cfg: ClaudePresetConfig, target: String, isIp: Boolean, ip: InetAddress?, proc: String): Boolean {
        if (isIp && ip != null) {
            for (cidr in ClaudePresetConfig.OfficialAnthropicIpCidrs) {
                if (ipInCidr(ip, cidr)) return true
            }
        }
        if (target.isNotBlank()) {
            val domains = if (cfg.includeAuxiliaryDomains) cfg.customDomains + ClaudePresetConfig.AuxiliaryAntiLeakDomains else cfg.customDomains
            for (d in domains) {
                val clean = d.trim().trimStart('.')
                if (clean.isNotEmpty() && (target.equals(clean, ignoreCase = true) || target.endsWith(".$clean", ignoreCase = true))) {
                    return true
                }
            }
        }
        if (proc.isNotBlank()) {
            val baseName = proc.substringAfterLast('/').substringAfterLast('\\')
            if (cfg.customProcessNames.any { it.equals(baseName, ignoreCase = true) }) return true
        }
        return false
    }

    private fun resolveActionLabel(action: RuleActionType, targetNodeId: String?, state: AppState): String = when (action) {
        RuleActionType.DIRECT -> "direct (直连)"
        RuleActionType.REJECT -> "reject (拦截)"
        RuleActionType.CLAUDE -> "claude (Claude 通道)"
        RuleActionType.SPECIFIC_NODE -> state.nodes.firstOrNull { it.id == targetNodeId }?.name ?: "指定节点"
        RuleActionType.PROXY -> state.nodes.firstOrNull { it.id == state.activeNodeId }?.name ?: "proxy (主代理)"
    }

    private fun isPrivateOrLoopback(ip: InetAddress): Boolean {
        if (ip.isLoopbackAddress || ip.isLinkLocalAddress || ip.isSiteLocalAddress) return true
        val bytes = ip.address
        if (bytes.size == 4) {
            val b0 = bytes[0].toInt() and 0xFF
            val b1 = bytes[1].toInt() and 0xFF
            return b0 == 10 || (b0 == 172 && b1 in 16..31) || (b0 == 192 && b1 == 168) || (b0 == 169 && b1 == 254)
        }
        return false
    }

    private fun ipInCidr(ip: InetAddress, cidr: String): Boolean {
        val parts = cidr.split('/')
        val network = runCatching { InetAddress.getByName(parts[0].trim()) }.getOrNull() ?: return false
        val ipBytes = ip.address
        val netBytes = network.address
        if (ipBytes.size != netBytes.size) return false
        val maxPrefix = ipBytes.size * 8
        val prefixLen = parts.getOrNull(1)?.toIntOrNull()?.coerceIn(0, maxPrefix) ?: maxPrefix
        val fullBytes = prefixLen / 8
        val remBits = prefixLen % 8
        for (i in 0 until fullBytes) {
            if (ipBytes[i] != netBytes[i]) return false
        }
        if (remBits > 0) {
            val mask = (0xFF shl (8 - remBits)) and 0xFF
            if ((ipBytes[fullBytes].toInt() and mask) != (netBytes[fullBytes].toInt() and mask)) return false
        }
        return true
    }

    private fun isKnownDomesticDomain(host: String): Boolean {
        val cnDomains = listOf(
            "baidu.com", "qq.com", "taobao.com", "tmall.com", "jd.com",
            "bilibili.com", "zhihu.com", "163.com", "126.com", "aliyun.com",
            "aliyuncs.com", "weibo.com", "douyin.com", "feishu.cn"
        )
        return cnDomains.any { host.equals(it, ignoreCase = true) || host.endsWith(".$it", ignoreCase = true) }
    }
}
