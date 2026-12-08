package com.glintbox.android

import com.glintbox.android.core.config.ConfigGenerationOptions
import com.glintbox.android.core.config.SingBoxConfigGenerator
import com.glintbox.android.model.AppState
import com.glintbox.android.model.ClaudePresetConfig
import com.glintbox.android.model.ConfigProfileMode
import com.glintbox.android.model.CustomRule
import com.glintbox.android.model.NodeProfile
import com.glintbox.android.model.NodeProtocol
import com.glintbox.android.model.RawProfileConfig
import com.glintbox.android.model.RoutingMode
import com.glintbox.android.model.RuleActionType
import com.glintbox.android.model.RuleMatchType
import com.glintbox.android.model.TlsOptions
import com.glintbox.android.model.TransportOptions
import com.glintbox.android.model.WireGuardOptions
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File
import java.util.UUID
import java.util.concurrent.TimeUnit

class AndroidSingBoxCheckIntegrationTest {

    private fun findMonorepoRoot(): File? {
        var dir: File? = File(System.getProperty("user.dir") ?: ".").absoluteFile
        while (dir != null) {
            if (File(dir, "shared/rulesets").isDirectory && File(dir, "windows/assets/core").isDirectory) {
                return dir
            }
            dir = dir.parentFile
        }
        return null
    }

    private fun resolveSingBoxExeAndRuleSets(): Pair<File, File>? {
        val root = findMonorepoRoot() ?: return null
        val exe = File(root, "windows/assets/core/sing-box.exe")
        val ruleSetsDir = File(root, "shared/rulesets")
        if (!exe.isFile || !ruleSetsDir.isDirectory) return null
        return exe to ruleSetsDir
    }

    private fun buildRichAndroidState(): AppState {
        val vlessNode = NodeProfile(
            id = "and_us",
            name = "US Reality",
            protocol = NodeProtocol.VLESS,
            server = "us.example.com",
            port = 443,
            uuid = "11111111-2222-3333-4444-555555555555",
            flow = "xtls-rprx-vision",
            tls = TlsOptions(
                enabled = true,
                realityEnabled = true,
                realityPublicKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                realityShortId = "abcd",
                serverName = "www.microsoft.com",
                fingerprint = "chrome"
            )
        )
        val trojanNode = NodeProfile(
            id = "and_hk",
            name = "HK Trojan",
            protocol = NodeProtocol.TROJAN,
            server = "hk.example.com",
            port = 443,
            password = "trojan_password",
            tls = TlsOptions(enabled = true, serverName = "hk.example.com"),
            transport = TransportOptions(network = "ws", host = "hk.example.com", path = "/ws")
        )
        val hy2Node = NodeProfile(
            id = "and_jp",
            name = "JP Hy2",
            protocol = NodeProtocol.HYSTERIA2,
            server = "jp.example.com",
            port = 8443,
            password = "hy2_password",
            upMbps = 50,
            downMbps = 200,
            obfsType = "salamander",
            obfsPassword = "obfs_password",
            tls = TlsOptions(enabled = true, serverName = "jp.example.com")
        )
        val wgNode = NodeProfile(
            id = "and_wg",
            name = "US WireGuard",
            protocol = NodeProtocol.WIREGUARD,
            server = "198.51.100.10",
            port = 51820,
            wireGuard = WireGuardOptions(
                privateKey = "yAnz5TF+lXXJte14tji3zlMNq+hd2rYUIgJBgB3fBmk=",
                peerPublicKey = "xTIBA5rboUvnH4htodjb6e697QjLERt1NAB4mZqp8Dg=",
                localAddresses = listOf("10.0.0.2/32"),
                mtu = 1408
            )
        )

        return AppState(
            activeNodeId = vlessNode.id,
            enableTun = true,
            mixedPort = 17890,
            clashApiPort = 19090,
            clashApiSecret = "android_test_secret",
            routingMode = RoutingMode.RULE,
            nodes = listOf(vlessNode, trojanNode, hy2Node, wgNode),
            claudePreset = ClaudePresetConfig(enabled = false),
            customRules = listOf(
                CustomRule(
                    order = 1,
                    name = "WeChat Direct",
                    matchType = RuleMatchType.PROCESS_NAME,
                    pattern = "com.tencent.mm",
                    action = RuleActionType.DIRECT
                ),
                CustomRule(
                    order = 2,
                    name = "Ads Block",
                    matchType = RuleMatchType.DOMAIN_SUFFIX,
                    pattern = "doubleclick.net",
                    action = RuleActionType.REJECT
                )
            )
        )
    }

    private fun assertSingBoxCheckPasses(exe: File, configJson: String, scenario: String) {
        val tmp = File(System.getProperty("java.io.tmpdir"), "glint_and_${UUID.randomUUID()}.json")
        tmp.writeText(configJson, Charsets.UTF_8)
        try {
            val proc = ProcessBuilder(exe.absolutePath, "check", "-c", tmp.absolutePath)
                .redirectErrorStream(true)
                .start()
            val output = proc.inputStream.bufferedReader(Charsets.UTF_8).readText()
            val finished = proc.waitFor(15, TimeUnit.SECONDS)
            assertTrue("[$scenario] sing-box check timed out", finished)
            assertTrue("[$scenario] sing-box check exited ${proc.exitValue()}:\n$output", proc.exitValue() == 0)
            assertFalse("[$scenario] FATAL found in output:\n$output", output.contains("FATAL", ignoreCase = true))
            assertFalse("[$scenario] deprecated warning found in output:\n$output", output.contains("deprecated", ignoreCase = true))
        } finally {
            tmp.delete()
        }
    }

    @Test
    fun androidGeneratedConfigs_PassRealSingBoxCheckAcrossAllScenarios() {
        val resolved = resolveSingBoxExeAndRuleSets()
        val isWindows = System.getProperty("os.name").orEmpty().contains("Windows", ignoreCase = true)
        if (isWindows) {
            assertTrue("Expected windows/assets/core/sing-box.exe and shared/rulesets on Windows", resolved != null)
        } else {
            assumeTrue("Skipping Windows sing-box.exe integration check on non-Windows host", resolved != null)
        }
        val (exe, ruleSetsDir) = resolved!!

        val cacheDb = File(System.getProperty("java.io.tmpdir"), "glint_cache_${UUID.randomUUID()}.db").absolutePath
        val baseOpts = ConfigGenerationOptions(
            ruleSetsDirectory = ruleSetsDir.absolutePath,
            cacheDbPath = cacheDb,
            logLevel = "info",
            includeInterfaceNameInTun = false,
            tunStack = "gvisor",
            useLocalDnsBootstrap = true
        )

        // 1. Rule mode + RealIP + TUN (gvisor + local DNS bootstrap)
        val ruleRealIp = buildRichAndroidState()
        val ruleRealIpJson = SingBoxConfigGenerator.generate(ruleRealIp, baseOpts)
        assertTrue(ruleRealIpJson.contains("\"stack\": \"gvisor\""))
        assertTrue(ruleRealIpJson.contains("\"type\": \"local\""))
        assertSingBoxCheckPasses(exe, ruleRealIpJson, "Rule+RealIP+TUN(gvisor)")

        // 2. Rule mode + FakeIP + TUN
        val ruleFakeIp = ruleRealIp.copy(dnsOverride = ruleRealIp.dnsOverride.copy(enableFakeIpInTun = true))
        assertSingBoxCheckPasses(exe, SingBoxConfigGenerator.generate(ruleFakeIp, baseOpts), "Rule+FakeIP+TUN")

        // 3. Global mode + TUN
        val globalState = ruleRealIp.copy(routingMode = RoutingMode.GLOBAL)
        assertSingBoxCheckPasses(exe, SingBoxConfigGenerator.generate(globalState, baseOpts), "Global+TUN")

        // 4. Direct mode + TUN
        val directState = ruleRealIp.copy(routingMode = RoutingMode.DIRECT)
        assertSingBoxCheckPasses(exe, SingBoxConfigGenerator.generate(directState, baseOpts), "Direct+TUN")

        // 5. WireGuard active node + TUN
        val wgState = ruleRealIp.copy(activeNodeId = "and_wg")
        assertSingBoxCheckPasses(exe, SingBoxConfigGenerator.generate(wgState, baseOpts), "WireGuard+TUN")

        // 6. Raw JSON overlay
        val rawState = AppState(
            profileMode = ConfigProfileMode.RAW_JSON,
            activeRawProfileId = "raw_and",
            enableTun = true,
            mixedPort = 17896,
            clashApiPort = 19096,
            rawProfiles = listOf(
                RawProfileConfig(
                    id = "raw_and",
                    name = "Raw Android",
                    injectClashApi = true,
                    overlayInbounds = true,
                    overlayDns = true,
                    overlayClaudePreset = false,
                    rawJson = """
                        {
                          "outbounds": [
                            { "type": "socks", "tag": "my-socks", "server": "127.0.0.1", "server_port": 1080 },
                            { "type": "direct", "tag": "direct" }
                          ],
                          "route": {
                            "rules": [ { "action": "sniff" } ],
                            "final": "my-socks"
                          }
                        }
                    """.trimIndent()
                )
            )
        )
        assertSingBoxCheckPasses(exe, SingBoxConfigGenerator.generate(rawState, baseOpts), "RawOverlay+TUN")
    }
}