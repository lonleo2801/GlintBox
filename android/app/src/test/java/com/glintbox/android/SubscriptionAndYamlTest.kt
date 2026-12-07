package com.glintbox.android

import com.glintbox.android.core.parser.ClashYamlConverter
import com.glintbox.android.core.parser.SingBoxJsonImporter
import com.glintbox.android.core.parser.SubscriptionFetchResult
import com.glintbox.android.core.parser.SubscriptionFetcher
import com.glintbox.android.core.parser.SubscriptionNodeMerger
import com.glintbox.android.model.AppState
import com.glintbox.android.model.NodeProtocol
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.io.encoding.Base64
import kotlin.io.encoding.ExperimentalEncodingApi

class SubscriptionAndYamlTest {
    @Test
    fun parseClashYamlAndSingBoxJsonAndUserInfo() {
        val yaml = """
            proxies:
              - name: "🇺🇸 US VLESS"
                type: vless
                server: us.example.com
                port: 443
                uuid: 11111111-2222-3333-4444-555555555555
                tls: true
                servername: www.microsoft.com
                reality-opts:
                  public-key: PUB123
                  short-id: abcd
              - name: "🇯🇵 JP Hy2"
                type: hysteria2
                server: jp.example.com
                port: 8443
                password: pw
                up: "50 Mbps"
                down: "200 Mbps"
        """.trimIndent()

        val yamlRes = ClashYamlConverter.convert(yaml, "sub1")
        assertEquals(2, yamlRes.nodes.size)
        assertEquals(NodeProtocol.VLESS, yamlRes.nodes[0].protocol)
        assertTrue(yamlRes.nodes[0].tls.realityEnabled)
        assertEquals(50, yamlRes.nodes[1].upMbps)

        val sbJson = """
            {
              "outbounds": [
                { "type": "trojan", "tag": "HK Trojan", "server": "hk.example.com", "server_port": 443, "password": "pw", "tls": { "enabled": true } }
              ],
              "endpoints": [
                { "type": "wireguard", "tag": "WG SG", "address": ["10.0.0.2/32"], "private_key": "priv", "peers": [{ "address": "1.2.3.4", "port": 51820, "public_key": "pub" }] }
              ]
            }
        """.trimIndent()
        val sbRes = SingBoxJsonImporter.parse(sbJson, "sub1")
        assertEquals(2, sbRes.nodes.size)
        assertEquals(NodeProtocol.TROJAN, sbRes.nodes[0].protocol)
        assertEquals(NodeProtocol.WIREGUARD, sbRes.nodes[1].protocol)

        val userInfo = SubscriptionFetcher.parseUserInfoHeader("upload=1073741824; download=2147483648; total=10737418240; expire=1800000000")
        assertNotNull(userInfo)
        assertEquals(3L * 1024 * 1024 * 1024, userInfo!!.usedBytes)
    }

    @OptIn(ExperimentalEncodingApi::class)
    @Test
    fun parseBase64SubscriptionAndMergePreservesIdsAndLatency() {
        val raw = "vless://11111111-2222-3333-4444-555555555555@us1.example.com:443#US%201\ntrojan://pw@jp1.example.com:443#JP%201"
        val b64 = Base64.encode(raw.toByteArray(Charsets.UTF_8))
        val fetchRes = SubscriptionFetchResult()
        SubscriptionFetcher.parsePayload(b64, "sub_a", fetchRes)
        assertEquals(2, fetchRes.nodes.size)

        val existingNode = fetchRes.nodes[0].copy(
            id = "fixed_id_1",
            isStarred = true,
            lastLatencyMs = 88
        )
        val state = AppState(
            activeNodeId = "fixed_id_1",
            nodes = listOf(existingNode, fetchRes.nodes[1])
        )

        val fetchedUpdated = listOf(
            fetchRes.nodes[0].copy(id = "new_random_id", port = 8443),
            fetchRes.nodes[1].copy(id = "new_random_2")
        )
        val mergeRes = SubscriptionNodeMerger.mergeSubscriptionNodes(state, "sub_a", fetchedUpdated)
        assertTrue(mergeRes.hasSubstantiveChanges)
        assertFalse(mergeRes.activeNodeReplaced)
        assertEquals(1, mergeRes.updatedCount)
        assertEquals("fixed_id_1", mergeRes.updatedState.activeNodeId)
        val mergedFirst = mergeRes.updatedState.nodes.first { it.id == "fixed_id_1" }
        assertTrue(mergedFirst.isStarred)
        assertEquals(88, mergedFirst.lastLatencyMs)
        assertEquals(8443, mergedFirst.port)
    }
}
