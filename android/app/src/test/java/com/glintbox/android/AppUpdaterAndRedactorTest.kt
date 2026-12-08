package com.glintbox.android

import com.glintbox.android.core.runtime.AppUpdaterService
import com.glintbox.android.core.runtime.LogRedactor
import com.glintbox.android.model.AppState
import com.glintbox.android.model.GlintLogLevel
import com.glintbox.android.model.LogEntryItem
import com.glintbox.android.model.NodeProfile
import com.glintbox.android.model.SubscriptionProfile
import com.glintbox.android.service.VpnBridge
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test

class AppUpdaterAndRedactorTest {
    @Test
    fun updaterSelectsMatchingAbiApkAndParsesChecksum() {
        assertTrue(AppUpdaterService.isNewerVersion("1.0.1", "v1.1.0"))
        assertFalse(AppUpdaterService.isNewerVersion("1.1.0", "v1.1.0"))
        assertTrue(AppUpdaterService.isNewerVersion("1.1.0-beta.1", "v1.1.0"))

        val releaseJson = """
            {
              "tag_name": "v1.2.0",
              "name": "GlintBox v1.2.0",
              "body": "Notes",
              "html_url": "https://github.com/lonleo2801/GlintBox/releases/tag/v1.2.0",
              "assets": [
                { "name": "GlintBox-Setup-1.2.0-win-x64.exe", "browser_download_url": "https://example.com/win.exe", "size": 50000000 },
                { "name": "GlintBox-1.2.0-android-armeabi-v7a.apk", "browser_download_url": "https://example.com/v7a.apk", "size": 20000000 },
                { "name": "GlintBox-1.2.0-android-arm64-v8a.apk", "browser_download_url": "https://example.com/arm64.apk", "size": 22000000, "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" },
                { "name": "GlintBox-1.2.0-android-universal.apk", "browser_download_url": "https://example.com/uni.apk", "size": 40000000 },
                { "name": "SHA256SUMS.txt", "browser_download_url": "https://example.com/SHA256SUMS.txt", "size": 512 }
              ]
            }
        """.trimIndent()

        val relArm64 = AppUpdaterService.parseReleaseJson(releaseJson, listOf("arm64-v8a", "armeabi-v7a"))
        assertNotNull(relArm64)
        assertEquals("GlintBox-1.2.0-android-arm64-v8a.apk", relArm64!!.assetName)
        assertEquals("https://example.com/arm64.apk", relArm64.downloadUrl)
        assertEquals("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF", relArm64.expectedSha256)

        val relFallback = AppUpdaterService.parseReleaseJson(releaseJson, listOf("mips64"))
        assertEquals("GlintBox-1.2.0-android-universal.apk", relFallback!!.assetName)

        val sums = """
            aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  GlintBox-Setup-1.2.0-win-x64.exe
            bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb  GlintBox-1.2.0-android-arm64-v8a.apk
        """.trimIndent()
        assertEquals(
            "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB",
            AppUpdaterService.parseSha256FromChecksums(sums, "GlintBox-1.2.0-android-arm64-v8a.apk")
        )
    }

    @Test
    fun logRedactorScrubsSensitiveValues() {
        val state = AppState(
            clashApiSecret = "secret_999",
            nodes = listOf(NodeProfile(name = "n1", server = "edge.secret.org", port = 443, password = "pw123", uuid = "11111111-2222-3333-4444-555555555555")),
            subscriptions = listOf(SubscriptionProfile(name = "s1", url = "https://sub.secret.org/feed?token=xyz"))
        )
        val raw = "dial edge.secret.org uuid 11111111-2222-3333-4444-555555555555 pass pw123 api secret_999 sub https://sub.secret.org/feed?token=xyz"
        val clean = LogRedactor.redact(raw, state)
        assertFalse(clean.contains("edge.secret.org"))
        assertFalse(clean.contains("11111111-2222-3333-4444-555555555555"))
        assertFalse(clean.contains("pw123"))
        assertFalse(clean.contains("secret_999"))
        assertFalse(clean.contains("token=xyz"))
    }

    @Test
    fun updaterExtractsAndroidOnlyReleaseNotes() {
        val releaseJson = """
            {
              "tag_name": "v1.1.1",
              "name": "GlintBox v1.1.1",
              "body": "# GlintBox v1.1.1 (Windows + Android)\n\n## Windows\n- 优化电脑端更新说明\n\n## Android\n### 返回键修复\n- 修复国产手机连接问题\n- 按系统返回优先回到上级页面",
              "html_url": "https://github.com/lonleo2801/GlintBox/releases/tag/v1.1.1",
              "assets": [
                { "name": "GlintBox-1.1.1-android-arm64-v8a.apk", "browser_download_url": "https://example.com/arm64.apk", "size": 22000000 }
              ]
            }
        """.trimIndent()

        val rel = AppUpdaterService.parseReleaseJson(releaseJson, listOf("arm64-v8a"))
        assertNotNull(rel)
        assertTrue(rel!!.releaseNotes.contains("修复国产手机连接问题"))
        assertTrue(rel.releaseNotes.contains("### 返回键修复"))
        assertFalse(rel.releaseNotes.contains("电脑端"))
        assertFalse(rel.releaseNotes.contains("## Windows"))

        val winOnly = """
            ## Windows
            - 仅桌面端修改
        """.trimIndent()
        assertEquals("", AppUpdaterService.extractPlatformReleaseNotes(winOnly, "android"))
        assertEquals("Notes", AppUpdaterService.extractPlatformReleaseNotes("Notes", "android"))
    }

    @Test
    fun vpnBridgeReconnectLogsSurviveFloodAndClear() {
        VpnBridge.clearLogs()
        val marker = "触发重连检测（触发原因: 测试物理网络切换-${System.nanoTime()}）"
        VpnBridge.publishLog(
            LogEntryItem(
                timestamp = System.currentTimeMillis(),
                level = GlintLogLevel.WARN,
                source = "Reconnect",
                message = marker
            )
        )
        for (i in 0 until 600) {
            VpnBridge.publishLog(
                LogEntryItem(
                    timestamp = System.currentTimeMillis(),
                    level = GlintLogLevel.INFO,
                    source = "sing-box",
                    message = "regular log $i"
                )
            )
        }
        assertTrue(VpnBridge.reconnectLogs.value.any { it.message == marker })

        VpnBridge.clearLogs()
        assertTrue(VpnBridge.logs.value.isEmpty())
        assertTrue(VpnBridge.reconnectLogs.value.any { it.message == marker })
    }
}
