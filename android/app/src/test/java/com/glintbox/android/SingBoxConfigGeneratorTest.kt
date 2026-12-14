package com.glintbox.android

import com.glintbox.android.core.config.ConfigGenerationOptions
import com.glintbox.android.core.config.SingBoxConfigGenerator
import com.glintbox.android.model.AppState
import com.glintbox.android.model.ClaudePresetConfig
import com.glintbox.android.model.CustomRule
import com.glintbox.android.model.NodeProfile
import com.glintbox.android.model.NodeProtocol
import com.glintbox.android.model.RoutingMode
import com.glintbox.android.model.RuleActionType
import com.glintbox.android.model.RuleMatchType
import com.glintbox.android.model.TlsOptions
import com.glintbox.android.model.WireGuardOptions
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.boolean
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

class SingBoxConfigGeneratorTest {
    @Test
    fun generateManagedTunConfig_WithAllModesAndCustomPackageRule() {
        val tempDir = createTempDir("gb_rulesets")
        try {
            File(tempDir, "geosite-private.srs").writeBytes(byteArrayOf(1, 2, 3))
            File(tempDir, "geosite-cn.srs").writeBytes(byteArrayOf(1, 2, 3))
            File(tempDir, "geoip-cn.srs").writeBytes(byteArrayOf(1, 2, 3))
            File(tempDir, "geosite-geolocation-!cn.srs").writeBytes(byteArrayOf(1, 2, 3))

            val vless = NodeProfile(
                id = "n1",
                name = "US Node",
                protocol = NodeProtocol.VLESS,
                server = "us.example.com",
                port = 443,
                uuid = "11111111-2222-3333-4444-555555555555",
                tls = TlsOptions(enabled = true, serverName = "us.example.com")
            )
            val wg = NodeProfile(
                id = "n2",
                name = "WG Node",
                protocol = NodeProtocol.WIREGUARD,
                server = "198.51.100.10",
                port = 51820,
                wireGuard = WireGuardOptions(privateKey = "priv", peerPublicKey = "pub")
            )

            val state = AppState(
                activeNodeId = vless.id,
                enableTun = true,
                routingMode = RoutingMode.RULE,
                nodes = listOf(vless, wg),
                customRules = listOf(
                    CustomRule(
                        order = 1,
                        name = "WeChat Direct",
                        matchType = RuleMatchType.PROCESS_NAME,
                        pattern = "com.tencent.mm",
                        action = RuleActionType.DIRECT
                    )
                )
            )

            val jsonStr = SingBoxConfigGenerator.generate(
                state,
                ConfigGenerationOptions(ruleSetsDirectory = tempDir.absolutePath, cacheDbPath = "cache.db")
            )

            val root = Json.parseToJsonElement(jsonStr).jsonObject
            val inbounds = root["inbounds"]!!.jsonArray
            val tun = inbounds.first { it.jsonObject["tag"]!!.jsonPrimitive.content == "tun-in" }.jsonObject
            assertTrue(tun["auto_route"]!!.jsonPrimitive.boolean)
            assertTrue(tun["strict_route"]!!.jsonPrimitive.boolean)

            val endpoints = root["endpoints"]!!.jsonArray
            assertEquals(1, endpoints.size)
            assertEquals("wireguard", endpoints[0].jsonObject["type"]!!.jsonPrimitive.content)

            val rules = root["route"]!!.jsonObject["rules"]!!.jsonArray
            val pkgRule = rules.firstOrNull { it.jsonObject.containsKey("package_name") }?.jsonObject
            assertNotNull(pkgRule)
            assertEquals("direct", pkgRule!!["outbound"]!!.jsonPrimitive.content)

            // FakeIP test
            val fakeIpState = state.copy(dnsOverride = state.dnsOverride.copy(enableFakeIpInTun = true))
            val fakeIpJson = SingBoxConfigGenerator.generate(
                fakeIpState,
                ConfigGenerationOptions(ruleSetsDirectory = tempDir.absolutePath, cacheDbPath = "cache.db")
            )
            assertTrue(fakeIpJson.contains("\"dns-fakeip\""))
            assertTrue(fakeIpJson.contains("\"store_fakeip\": true"))

            // Direct mode omits fakeip
            val directState = fakeIpState.copy(routingMode = RoutingMode.DIRECT)
            val directJson = SingBoxConfigGenerator.generate(
                directState,
                ConfigGenerationOptions(ruleSetsDirectory = tempDir.absolutePath, cacheDbPath = "cache.db")
            )
            assertFalse(directJson.contains("\"dns-fakeip\""))
        } finally {
            tempDir.deleteRecursively()
        }
    }

    @Test
    fun generateManagedTunRuleConfig_AntiGoogleCnHijack_FakeIpHttpsSvcb_And_FastQuicReject() {
        val tempDir = createTempDir("gb_rulesets_google")
        try {
            File(tempDir, "geosite-private.srs").writeBytes(byteArrayOf(1, 2, 3))
            File(tempDir, "geosite-cn.srs").writeBytes(byteArrayOf(1, 2, 3))
            File(tempDir, "geoip-cn.srs").writeBytes(byteArrayOf(1, 2, 3))
            File(tempDir, "geosite-geolocation-!cn.srs").writeBytes(byteArrayOf(1, 2, 3))
            File(tempDir, "geosite-anthropic.srs").writeBytes(byteArrayOf(1, 2, 3))

            val node = NodeProfile(
                id = "n1",
                name = "HY2 Node",
                protocol = NodeProtocol.HYSTERIA2,
                server = "hy2.example.com",
                port = 443,
                password = "pass",
                tls = TlsOptions(enabled = true, serverName = "hy2.example.com", alpn = listOf("h3"))
            )

            val state = AppState(
                activeNodeId = node.id,
                enableTun = true,
                routingMode = RoutingMode.RULE,
                nodes = listOf(node),
                claudePreset = ClaudePresetConfig(enabled = true, forceRemoteDns = true, forceIpv4 = true, blockQuic = true),
                customRules = listOf(
                    CustomRule(
                        order = 1,
                        name = "Claude Core",
                        matchType = RuleMatchType.DOMAIN_SUFFIX,
                        pattern = "claude.ai,anthropic.com",
                        action = RuleActionType.CLAUDE
                    )
                )
            ).let { base ->
                base.copy(dnsOverride = base.dnsOverride.copy(enabled = true, enableFakeIpInTun = true, blockProxyQuic = true, ipv6Strategy = "ipv4_only"))
            }

            val jsonStr = SingBoxConfigGenerator.generate(
                state,
                ConfigGenerationOptions(ruleSetsDirectory = tempDir.absolutePath, cacheDbPath = "cache.db")
            )
            val root = Json.parseToJsonElement(jsonStr).jsonObject

            fun JsonObject.str(key: String): String? = (this[key] as? JsonPrimitive)?.content

            fun JsonObject.hasSuffix(s: String) =
                (this["domain_suffix"] as? JsonArray)?.any { (it as? JsonPrimitive)?.content == s } == true

            fun JsonObject.hasQueryType(qt: String) =
                (this["query_type"] as? JsonArray)?.any { (it as? JsonPrimitive)?.content == qt } == true

            val dnsRules = root["dns"]!!.jsonObject["rules"]!!.jsonArray.map { it.jsonObject }
            val googleFakeIdx = dnsRules.indexOfFirst { it.hasSuffix("gstatic.com") && it.str("server") == "dns-fakeip" }
            val cnDnsIdx = dnsRules.indexOfFirst { (it["rule_set"] as? JsonArray)?.any { rs -> (rs as? JsonPrimitive)?.content == "geosite-cn" } == true }
            val googleSuppressIdx = dnsRules.indexOfFirst { it.hasSuffix("gstatic.com") && it.str("action") == "predefined" && it.hasQueryType("HTTPS") && it.hasQueryType("SVCB") }
            val catchAllSuppressIdx = dnsRules.indexOfFirst { !it.containsKey("domain_suffix") && !it.containsKey("rule_set") && it.str("action") == "predefined" && it.hasQueryType("HTTPS") && it.hasQueryType("SVCB") }
            val catchAllFakeIdx = dnsRules.indexOfFirst { !it.containsKey("domain_suffix") && !it.containsKey("rule_set") && it.str("server") == "dns-fakeip" }

            assertTrue(googleSuppressIdx >= 0 && googleFakeIdx > googleSuppressIdx)
            assertTrue(cnDnsIdx > googleFakeIdx)
            assertTrue(catchAllSuppressIdx > cnDnsIdx && catchAllFakeIdx > catchAllSuppressIdx)

            val routeRules = root["route"]!!.jsonObject["rules"]!!.jsonArray.map { it.jsonObject }
            routeRules.filter { it.str("action") == "reject" }.forEach { r ->
                assertFalse("No slow drop method allowed", r.str("method") == "drop")
                assertEquals("default", r.str("method"))
            }
            val globalQuicIdx = routeRules.indexOfFirst {
                it.str("action") == "reject" &&
                    it.str("protocol") == "quic" &&
                    !it.containsKey("rule_set") &&
                    !it.containsKey("domain_suffix")
            }
            val claudeUdp443Idx = routeRules.indexOfFirst {
                it.str("action") == "reject" &&
                    it.hasSuffix("claude.ai") &&
                    it.str("network") == "udp" &&
                    it.str("port") == "443"
            }
            val googleUdp443Idx = routeRules.indexOfFirst {
                it.str("action") == "reject" &&
                    it.hasSuffix("gstatic.com") &&
                    it.hasSuffix("ampproject.org") &&
                    it.str("network") == "udp" &&
                    it.str("port") == "443"
            }
            val overseasUdp443Idx = routeRules.indexOfFirst {
                it.str("action") == "reject" &&
                    it.str("network") == "udp" &&
                    it.str("port") == "443" &&
                    !it.containsKey("domain_suffix") &&
                    !it.containsKey("ip_cidr") &&
                    !it.containsKey("clash_mode")
            }
            val claudeCustomIdx = routeRules.indexOfFirst {
                it.str("outbound") == "claude" && it.hasSuffix("claude.ai")
            }
            val googleRouteIdx = routeRules.indexOfFirst {
                it.str("outbound") == "proxy" && it.hasSuffix("gstatic.com") && it.hasSuffix("ampproject.org")
            }
            val cnRouteIdx = routeRules.indexOfFirst {
                it.str("outbound") == "direct" &&
                    (it["rule_set"] as? JsonArray)?.any { rs -> (rs as? JsonPrimitive)?.content == "geosite-cn" } == true
            }
            val notCnRouteIdx = routeRules.indexOfFirst {
                it.str("outbound") == "proxy" &&
                    (it["rule_set"] as? JsonArray)?.any { rs -> (rs as? JsonPrimitive)?.content == "geosite-geolocation-!cn" } == true
            }
            assertTrue(globalQuicIdx in 0 until claudeCustomIdx)
            assertTrue(claudeUdp443Idx in 0 until claudeCustomIdx)
            assertTrue(googleUdp443Idx in 0 until googleRouteIdx && googleRouteIdx in 0 until cnRouteIdx)
            assertTrue(overseasUdp443Idx in (cnRouteIdx + 1) until notCnRouteIdx)

            // prefer_ipv4 + enableFakeIpInTun must NOT emit unroutable AAAA FakeIP
            val p4Json = SingBoxConfigGenerator.generate(
                state.copy(dnsOverride = state.dnsOverride.copy(ipv6Strategy = "prefer_ipv4")),
                ConfigGenerationOptions(ruleSetsDirectory = tempDir.absolutePath, cacheDbPath = "cache.db")
            )
            val p4DnsRules = Json.parseToJsonElement(p4Json).jsonObject["dns"]!!.jsonObject["rules"]!!.jsonArray.map { it.jsonObject }
            val p4Suppress = p4DnsRules.first { !it.containsKey("domain_suffix") && !it.containsKey("rule_set") && it.str("action") == "predefined" }
            val p4FakeIp = p4DnsRules.first { !it.containsKey("domain_suffix") && !it.containsKey("rule_set") && it.str("server") == "dns-fakeip" }
            assertTrue(p4Suppress.hasQueryType("AAAA") && p4Suppress.hasQueryType("HTTPS") && p4Suppress.hasQueryType("SVCB"))
            assertTrue(p4FakeIp.hasQueryType("A") && !p4FakeIp.hasQueryType("AAAA"))

            // RealIP check
            val realIpJson = SingBoxConfigGenerator.generate(
                state.copy(dnsOverride = state.dnsOverride.copy(enableFakeIpInTun = false)),
                ConfigGenerationOptions(ruleSetsDirectory = tempDir.absolutePath, cacheDbPath = "cache.db")
            )
            val realDnsRules = Json.parseToJsonElement(realIpJson).jsonObject["dns"]!!.jsonObject["rules"]!!.jsonArray.map { it.jsonObject }
            val realGoogleIdx = realDnsRules.indexOfFirst { it.hasSuffix("gstatic.com") && it.str("server") == "dns-remote" }
            val realCnIdx = realDnsRules.indexOfFirst { (it["rule_set"] as? JsonArray)?.any { rs -> (rs as? JsonPrimitive)?.content == "geosite-cn" } == true }
            assertTrue(realGoogleIdx in 0 until realCnIdx)
        } finally {
            tempDir.deleteRecursively()
        }
    }
}
