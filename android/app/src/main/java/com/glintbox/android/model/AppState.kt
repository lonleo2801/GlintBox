package com.glintbox.android.model

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import java.util.UUID

@Serializable
enum class BackupImportMode {
    @SerialName("Overwrite") OVERWRITE,
    @SerialName("Merge") MERGE
}

@Serializable
data class BackupEnvelope(
    val formatVersion: Int = 1,
    val appName: String = "GlintBox",
    val exportedAt: String = java.time.Instant.now().toString(),
    val encrypted: Boolean = false,
    val kdf: String? = null,
    val iterations: Int = 0,
    val saltBase64: String? = null,
    val nonceBase64: String? = null,
    val tagBase64: String? = null,
    val ciphertextBase64: String? = null,
    val plainState: AppState? = null
)

@Serializable
enum class ConfigProfileMode {
    @SerialName("Managed") MANAGED,
    @SerialName("RawJson") RAW_JSON
}

@Serializable
enum class AppThemePreference(val displayName: String) {
    @SerialName("System") SYSTEM("跟随系统"),
    @SerialName("Light") LIGHT("浅色"),
    @SerialName("Dark") DARK("深色")
}

@Serializable
data class AppState(
    val schemaVersion: Int = 1,
    val profileMode: ConfigProfileMode = ConfigProfileMode.MANAGED,
    val activeNodeId: String? = null,
    val activeRawProfileId: String? = null,
    val enableSystemProxy: Boolean = true,
    val enableTun: Boolean = true,
    val bypassLanAndCnInSystemProxy: Boolean = true,
    val mixedPort: Int = 7890,
    val clashApiPort: Int = 9090,
    val clashApiSecret: String = UUID.randomUUID().toString().replace("-", ""),
    val allowLan: Boolean = false,
    val routingMode: RoutingMode = RoutingMode.RULE,
    val nodes: List<NodeProfile> = emptyList(),
    val subscriptions: List<SubscriptionProfile> = emptyList(),
    val rawProfiles: List<RawProfileConfig> = emptyList(),
    val customRules: List<CustomRule> = emptyList(),
    val ruleSets: List<RuleSetDefinition> = createDefaultRuleSets(),
    val claudePreset: ClaudePresetConfig = ClaudePresetConfig(),
    val dnsOverride: DnsOverrideConfig = DnsOverrideConfig(),
    val killSwitch: KillSwitchConfig = KillSwitchConfig(),
    val reconnect: ReconnectConfig = ReconnectConfig(),
    val autoTest: AutoNodeTestConfig = AutoNodeTestConfig(),
    val coreExecutablePath: String? = null,
    val autoCheckAppUpdates: Boolean = true,
    val appUpdateRepo: String = "lonleo2801/GlintBox",
    val ruleSetMirrorPrefix: String? = null,
    val latencyTestUrl: String = "https://www.gstatic.com/generate_204",
    val speedTestUrl: String = "https://fast.com/",
    val startWithWindows: Boolean = false,
    val startMinimized: Boolean = false,
    val autoConnectOnStart: Boolean = false,
    val wasConnectedLastSession: Boolean = false,
    val showFloatingOverlay: Boolean = false,
    val enableAnimations: Boolean = true,
    val enableGlassEffect: Boolean = true,
    val overlayLeft: Double = 100.0,
    val overlayTop: Double = 100.0,
    val themePreference: AppThemePreference = AppThemePreference.SYSTEM,
    val systemProxyBypassList: List<String> = DEFAULT_BYPASS_LIST,
    val androidSettings: AndroidSettings = AndroidSettings()
) {
    companion object {
        val DEFAULT_BYPASS_LIST = listOf(
            "localhost", "127.*", "10.*",
            "172.16.*", "172.17.*", "172.18.*", "172.19.*",
            "172.20.*", "172.21.*", "172.22.*", "172.23.*",
            "172.24.*", "172.25.*", "172.26.*", "172.27.*",
            "172.28.*", "172.29.*", "172.30.*", "172.31.*",
            "192.168.*", "100.64.*", "*.local", "<local>"
        )

        fun createDefaultRuleSets(): List<RuleSetDefinition> = listOf(
            RuleSetDefinition(
                tag = "geosite-private",
                displayName = "私有局域网域名",
                category = "geosite",
                localFileName = "geosite-private.srs",
                remoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geosite/rule-set/geosite-private.srs"
            ),
            RuleSetDefinition(
                tag = "geosite-cn",
                displayName = "中国大陆常见域名",
                category = "geosite",
                localFileName = "geosite-cn.srs",
                remoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geosite/rule-set/geosite-cn.srs"
            ),
            RuleSetDefinition(
                tag = "geoip-cn",
                displayName = "中国大陆 IP 段",
                category = "geoip",
                localFileName = "geoip-cn.srs",
                remoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geoip/rule-set/geoip-cn.srs"
            ),
            RuleSetDefinition(
                tag = "geosite-anthropic",
                displayName = "Anthropic / Claude 官方域名集",
                category = "geosite",
                localFileName = "geosite-anthropic.srs",
                remoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geosite/rule-set/geosite-anthropic.srs"
            ),
            RuleSetDefinition(
                tag = "geosite-geolocation-!cn",
                displayName = "非中国大陆主流海外域名",
                category = "geosite",
                localFileName = "geosite-geolocation-!cn.srs",
                remoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geosite/rule-set/geosite-geolocation-!cn.srs"
            ),
            RuleSetDefinition(
                tag = "geoip-us",
                displayName = "美国 IP 段",
                category = "geoip",
                localFileName = "geoip-us.srs",
                remoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geoip/rule-set/geoip-us.srs"
            ),
            RuleSetDefinition(
                tag = "geoip-jp",
                displayName = "日本 IP 段",
                category = "geoip",
                localFileName = "geoip-jp.srs",
                remoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geoip/rule-set/geoip-jp.srs"
            ),
            RuleSetDefinition(
                tag = "geoip-sg",
                displayName = "新加坡 IP 段",
                category = "geoip",
                localFileName = "geoip-sg.srs",
                remoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geoip/rule-set/geoip-sg.srs"
            ),
            RuleSetDefinition(
                tag = "geoip-hk",
                displayName = "香港 IP 段",
                category = "geoip",
                localFileName = "geoip-hk.srs",
                remoteUrl = "https://raw.githubusercontent.com/SagerNet/sing-geoip/rule-set/geoip-hk.srs"
            )
        )
    }
}
