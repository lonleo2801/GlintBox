package com.glintbox.android.model

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import java.util.UUID

@Serializable
enum class RoutingMode(val displayName: String, val clashName: String) {
    @SerialName("Rule") RULE("规则分流", "rule"),
    @SerialName("Global") GLOBAL("全局代理", "global"),
    @SerialName("Direct") DIRECT("全局直连", "direct")
}

@Serializable
enum class RuleMatchType(val displayName: String) {
    @SerialName("Domain") DOMAIN("完整域名"),
    @SerialName("DomainSuffix") DOMAIN_SUFFIX("域名后缀"),
    @SerialName("DomainKeyword") DOMAIN_KEYWORD("域名关键字"),
    @SerialName("DomainRegex") DOMAIN_REGEX("域名正则"),
    @SerialName("IpCidr") IP_CIDR("IP CIDR"),
    @SerialName("ProcessName") PROCESS_NAME("进程/包名"),
    @SerialName("ProcessPath") PROCESS_PATH("进程路径"),
    @SerialName("GeoIp") GEO_IP("GeoIP 国家"),
    @SerialName("RuleSet") RULE_SET("规则集 Tag")
}

@Serializable
enum class RuleActionType(val displayName: String) {
    @SerialName("Proxy") PROXY("走代理"),
    @SerialName("Claude") CLAUDE("Claude 组"),
    @SerialName("Direct") DIRECT("直连"),
    @SerialName("Reject") REJECT("拦截"),
    @SerialName("SpecificNode") SPECIFIC_NODE("指定节点")
}

@Serializable
data class CustomRule(
    val id: String = UUID.randomUUID().toString().replace("-", "").take(10),
    val enabled: Boolean = true,
    val order: Int = 0,
    val name: String = "",
    val matchType: RuleMatchType = RuleMatchType.DOMAIN_SUFFIX,
    val pattern: String = "",
    val action: RuleActionType = RuleActionType.PROXY,
    val targetNodeId: String? = null,
    val note: String? = null
)

@Serializable
data class RuleSetDefinition(
    val tag: String = "",
    val displayName: String = "",
    val category: String = "geosite",
    val localFileName: String = "",
    val remoteUrl: String = "",
    val enabled: Boolean = true,
    val lastUpdatedAt: String? = null,
    val fileSizeBytes: Long = 0L
)

data class RuleTestInput(
    val domainOrIp: String? = null,
    val processOrPackage: String? = null
)

data class RuleTestResult(
    val matchedRule: String,
    val action: String,
    val targetOutbound: String,
    val dnsServer: String,
    val warnings: List<String> = emptyList()
)
