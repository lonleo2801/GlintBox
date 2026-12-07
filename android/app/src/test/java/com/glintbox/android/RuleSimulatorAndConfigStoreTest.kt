package com.glintbox.android

import com.glintbox.android.core.config.RuleSimulator
import com.glintbox.android.core.storage.ConfigStore
import com.glintbox.android.model.AppState
import com.glintbox.android.model.CustomRule
import com.glintbox.android.model.NodeProfile
import com.glintbox.android.model.NodeProtocol
import com.glintbox.android.model.RoutingMode
import com.glintbox.android.model.RuleActionType
import com.glintbox.android.model.RuleMatchType
import com.glintbox.android.model.RuleTestInput
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class RuleSimulatorAndConfigStoreTest {
    @Test
    fun ruleSimulatorEvaluatesCustomCnAndFallback() {
        val usNode = NodeProfile(id = "us1", name = "US Node", protocol = NodeProtocol.VLESS, server = "us.example.com", port = 443)
        val state = AppState(
            activeNodeId = usNode.id,
            routingMode = RoutingMode.RULE,
            nodes = listOf(usNode),
            customRules = listOf(
                CustomRule(
                    order = 1,
                    name = "Block Ads",
                    matchType = RuleMatchType.DOMAIN_SUFFIX,
                    pattern = "doubleclick.net",
                    action = RuleActionType.REJECT
                ),
                CustomRule(
                    order = 2,
                    name = "WeChat Direct",
                    matchType = RuleMatchType.PROCESS_NAME,
                    pattern = "com.tencent.mm",
                    action = RuleActionType.DIRECT
                )
            )
        )

        val adRes = RuleSimulator.evaluate(state, RuleTestInput(domainOrIp = "ad.doubleclick.net"))
        assertTrue(adRes.matchedRule.contains("Block Ads"))
        assertEquals("reject (拦截)", adRes.targetOutbound)

        val appRes = RuleSimulator.evaluate(state, RuleTestInput(domainOrIp = "1.2.3.4", processOrPackage = "com.tencent.mm"))
        assertEquals("direct (直连)", appRes.targetOutbound)

        val cnRes = RuleSimulator.evaluate(state, RuleTestInput(domainOrIp = "www.baidu.com"))
        assertEquals("直连", cnRes.action)

        val globalRes = RuleSimulator.evaluate(state, RuleTestInput(domainOrIp = "www.anthropic.com"))
        assertEquals("US Node", globalRes.targetOutbound)
    }

    @Test
    fun configStoreSavesAndLoadsStateAtomically() {
        val dir = createTempDir("gb_store_test")
        try {
            val store = ConfigStore(dir)
            val initial = store.loadState()
            assertEquals("lonleo2801/GlintBox", initial.appUpdateRepo)
            assertTrue(initial.ruleSets.isNotEmpty())

            val updated = initial.copy(
                mixedPort = 7895,
                nodes = listOf(NodeProfile(id = "n9", name = "Test", server = "1.2.3.4", port = 443))
            )
            store.saveState(updated)
            val reloaded = store.loadState()
            assertEquals(7895, reloaded.mixedPort)
            assertEquals(1, reloaded.nodes.size)
            assertEquals("Test", reloaded.nodes.first().name)
        } finally {
            dir.deleteRecursively()
        }
    }
}
