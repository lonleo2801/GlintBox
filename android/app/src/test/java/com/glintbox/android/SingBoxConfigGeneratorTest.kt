package com.glintbox.android

import com.glintbox.android.core.config.ConfigGenerationOptions
import com.glintbox.android.core.config.SingBoxConfigGenerator
import com.glintbox.android.model.AppState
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
}
