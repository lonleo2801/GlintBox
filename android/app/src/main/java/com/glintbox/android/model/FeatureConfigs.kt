package com.glintbox.android.model

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import java.util.UUID

@Serializable
data class ClaudePresetConfig(
    val enabled: Boolean = false,
    val dedicatedNodeId: String? = null,
    val chainTransitNodeId: String? = null,
    val forceRemoteDns: Boolean = true,
    val forceIpv4: Boolean = true,
    val blockQuic: Boolean = true,
    val includeAuxiliaryDomains: Boolean = true,
    val blockWebRtcStun: Boolean = true,
    val linkKillSwitch: Boolean = false,
    val warnRestrictedRegion: Boolean = true,
    val lastVerifiedExitIp: String? = null,
    val lastVerifiedCountryCode: String? = null,
    val lastVerifiedAsn: String? = null,
    val customDomains: List<String> = listOf(
        "claude.ai",
        "anthropic.com",
        "claude.com",
        "clau.de",
        "api.anthropic.com",
        "console.anthropic.com",
        "docs.anthropic.com",
        "statsig.anthropic.com",
        "a-cdn.claude.ai",
        "claudeusercontent.com",
        "claudemcpclient.com"
    ),
    val customProcessNames: List<String> = listOf(
        "Claude.exe",
        "claude.exe",
        "cowork-svc.exe"
    )
) {
    companion object {
        val AuxiliaryAntiLeakDomains = listOf(
            "claudeusercontent.com",
            "claudemcpclient.com",
            "servd-anthropic-website.b-cdn.net",
            "statsig.com",
            "statsigapi.net",
            "sentry.io",
            "intercom.io",
            "intercomcdn.com",
            "cdn.usefathom.com",
            "datadoghq.com",
            "browser-intake-us5-datadoghq.com",
            "browser-intake-datadoghq.com",
            "datadoghq-browser-agent.com"
        )

        val OfficialAnthropicIpCidrs = listOf(
            "160.79.104.0/21",
            "2607:6bc0::/32"
        )
    }
}

@Serializable
data class DnsOverrideConfig(
    val enabled: Boolean = true,
    val bootstrapDns: String = "223.5.5.5",
    val domesticDns: String = "223.5.5.5",
    val domesticDnsType: String = "udp",
    val remoteDns: String = "https://1.1.1.1/dns-query",
    val finalDnsTarget: String = "remote",
    val queryTimeoutSeconds: Int = 5,
    val clientSubnet: String? = null,
    val sniffTimeoutMs: Int = 300,
    val reverseMapping: Boolean = true,
    val disableCache: Boolean = false,
    val disableExpire: Boolean = false,
    val enableOptimisticCache: Boolean = false,
    val enableFakeIpInTun: Boolean = false,
    val tunStrictRoute: Boolean = true,
    val fakeIpInet4Range: String = "198.18.0.0/15",
    val fakeIpInet6Range: String = "fc00::/18",
    val fakeIpExcludeDomains: List<String> = listOf(
        "lan",
        "local",
        "localhost.ptlogin2.qq.com",
        "dns.msftncsi.com",
        "msftconnecttest.com"
    ),
    val forceDomesticDnsDomains: List<String> = emptyList(),
    val forceRemoteDnsDomains: List<String> = emptyList(),
    val ipv6Strategy: String = "prefer_ipv4",
    val enableSniff: Boolean = true,
    val blockProxyQuic: Boolean = true,
    val staticHosts: Map<String, String> = emptyMap()
)

@Serializable
data class AutoNodeTestConfig(
    val enabled: Boolean = true,
    val testOnConnect: Boolean = true,
    val testAfterImport: Boolean = true,
    val autoDetectUnknownRegions: Boolean = true,
    val periodicIntervalMinutes: Int = 30,
    val autoSwitchOnUnreachable: Boolean = false
)

@Serializable
enum class KillSwitchScope {
    @SerialName("Global") GLOBAL,
    @SerialName("SpecificApps") SPECIFIC_APPS,
    @SerialName("SpecificDomainsOrClaude") SPECIFIC_DOMAINS_OR_CLAUDE
}

@Serializable
data class KillSwitchConfig(
    val enabled: Boolean = false,
    val scope: KillSwitchScope = KillSwitchScope.SPECIFIC_DOMAINS_OR_CLAUDE,
    val protectedAppPaths: List<String> = emptyList(),
    val protectedDomains: List<String> = emptyList(),
    val allowLan: Boolean = true,
    val allowDhcp: Boolean = true
)

@Serializable
data class ReconnectConfig(
    val autoReconnectEnabled: Boolean = true,
    val probeIntervalSeconds: Int = 20,
    val probeUrl: String = "https://www.gstatic.com/generate_204",
    val enableTemporaryFailover: Boolean = false,
    val failoverThreshold: Int = 3,
    val restoreOriginalIntervalSeconds: Int = 30
)

@Serializable
data class RawProfileConfig(
    val id: String = UUID.randomUUID().toString().replace("-", "").take(12),
    val name: String = "原始 JSON 配置",
    val rawJson: String = "{}",
    val injectClashApi: Boolean = true,
    val overlayInbounds: Boolean = true,
    val overlayDns: Boolean = false,
    val overlayClaudePreset: Boolean = false,
    val importedAt: String = java.time.Instant.now().toString()
)

@Serializable
enum class PerAppProxyMode(val displayName: String) {
    @SerialName("All") ALL("全部应用"),
    @SerialName("Include") INCLUDE("白名单（仅代理勾选应用）"),
    @SerialName("Exclude") EXCLUDE("黑名单（绕过勾选应用）")
}

@Serializable
data class AndroidSettings(
    val perAppProxyMode: PerAppProxyMode = PerAppProxyMode.ALL,
    val perAppPackages: List<String> = emptyList(),
    val includeSystemApps: Boolean = false,
    val useDynamicColor: Boolean = true,
    val showNotificationSpeed: Boolean = true,
    val allowBypassVpn: Boolean = true,
    val autoConnectOnBoot: Boolean = false,
    val tunStack: String = "gvisor"
)
