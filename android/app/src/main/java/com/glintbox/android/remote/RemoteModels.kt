package com.glintbox.android.remote

import kotlinx.serialization.Serializable
import java.net.URI
import java.net.URLDecoder
import java.nio.charset.StandardCharsets
import java.security.MessageDigest

@Serializable
data class DisplayTargetInfo(
    val id: String = "",
    val kind: String = "display",
    val title: String = "",
    val left: Int = 0,
    val top: Int = 0,
    val width: Int = 0,
    val height: Int = 0,
    val dpiX: Int = 96,
    val dpiY: Int = 96,
    val isPrimary: Boolean = false
)

@Serializable
data class AuthChallengeMessage(
    val protocolVersion: Int = 1,
    val hostId: String = "",
    val hostName: String = "",
    val nonceBase64: String = "",
    val hostSignatureBase64: String = ""
)

@Serializable
data class AuthResponseMessage(
    val deviceId: String = "",
    val deviceName: String = "",
    val publicKeySpkiBase64: String = "",
    val pairingToken: String? = null,
    val clientSignatureBase64: String = "",
    val requestControl: Boolean = true
)

@Serializable
data class AuthResultMessage(
    val success: Boolean = false,
    val message: String = "",
    val paired: Boolean = false,
    val controlGranted: Boolean = false,
    val audioEnabled: Boolean = false,
    val clipboardEnabled: Boolean = false,
    val privacyCurtainActive: Boolean = false,
    val transportPath: String? = null,
    val isRelayed: Boolean = false,
    val targets: List<DisplayTargetInfo> = emptyList(),
    val activeTargetId: String? = null
)

@Serializable
data class VideoConfigMessage(
    val codec: String = "video/avc",
    val width: Int = 0,
    val height: Int = 0,
    val maxFps: Int = 30,
    val targetId: String = ""
)

@Serializable
data class AudioConfigMessage(
    val codec: String = "audio/mp4a-latm",
    val sampleRate: Int = 48000,
    val channels: Int = 2,
    val audioSpecificConfigBase64: String = ""
)

@Serializable
data class InputMouseMessage(
    val action: String = "move_rel",
    val x: Double = 0.0,
    val y: Double = 0.0,
    val button: Int = 0,
    val wheelDelta: Int = 0
)

@Serializable
data class InputKeyMessage(
    val action: String = "tap",
    val virtualKey: Int = 0,
    val modifiers: List<Int>? = null
)

@Serializable
data class InputTextMessage(
    val seq: Long = 0,
    val text: String = ""
)

@Serializable
data class ClipboardMessage(
    val text: String = "",
    val sha256: String = ""
)

@Serializable
data class ControlCommandMessage(
    val command: String = "",
    val targetId: String? = null,
    val flag: Boolean? = null,
    val intValue: Int? = null,
    val fps: Int? = null,
    val bitrateKbps: Int? = null
)

@Serializable
data class HostStateMessage(
    val privacyCurtainActive: Boolean = false,
    val desktopLockedOrSecure: Boolean = false,
    val audioEnabled: Boolean = false,
    val activeTargetId: String? = null,
    val activeTargetTitle: String? = null,
    val targets: List<DisplayTargetInfo> = emptyList(),
    val notice: String? = null,
    val textInputFocused: Boolean = false,
    val textInputFocusSeq: Long = 0L
)

@Serializable
data class PingPongMessage(
    val clientTimestampMs: Long = 0,
    val hostTimestampMs: Long = 0
)

@Serializable
data class LanHostAnnouncement(
    val version: Int = 1,
    val hostId: String = "",
    val hostName: String = "",
    val port: Int = 19789,
    val fingerprintSha256: String = "",
    val lanIps: List<String> = emptyList()
)

@Serializable
data class RelaySettings(
    val enabled: Boolean = false,
    val serverAddress: String = "",
    val accessToken: String = "",
    val allowWanDirectIpv6: Boolean = true,
    val allowWanUdpP2p: Boolean = true
)

@Serializable
data class RelayHostPresence(
    val hostId: String = "",
    val hostName: String = "",
    val online: Boolean = false,
    val listenPort: Int = 19789,
    val lanIps: List<String> = emptyList(),
    val publicIpv6s: List<String> = emptyList(),
    val observedIp: String? = null,
    val udpEndpoint: String? = null,
    val lastSeenMs: Long = 0L
)

@Serializable
data class PairedHostRecord(
    val hostId: String,
    val hostName: String,
    val certFingerprintSha256: String,
    val port: Int = 19789,
    val lanIps: List<String> = emptyList(),
    val publicIpv6s: List<String> = emptyList(),
    val relayServer: String? = null,
    val relayToken: String? = null,
    val pairedAtMs: Long = System.currentTimeMillis(),
    val lastConnectedMs: Long = System.currentTimeMillis()
)

data class DiscoveredLanHost(
    val hostId: String,
    val hostName: String,
    val port: Int,
    val fingerprintSha256: String,
    val lanIps: List<String>,
    val sourceAddress: String
)

data class RemotePairingOffer(
    val hostId: String,
    val hostName: String,
    val certFingerprintSha256: String,
    val token: String,
    val shortCode: String,
    val port: Int,
    val lanIps: List<String>,
    val relayServer: String? = null,
    val relayToken: String? = null
) {
    companion object {
        fun computeShortVerificationCode(fingerprintSha256: String, token: String): String {
            val digest = MessageDigest.getInstance("SHA-256")
                .digest("${fingerprintSha256.uppercase()}:$token".toByteArray(StandardCharsets.UTF_8))
            val value = (digest[0].toInt() and 0xFF) or
                ((digest[1].toInt() and 0xFF) shl 8) or
                ((digest[2].toInt() and 0xFF) shl 16) or
                ((digest[3].toInt() and 0xFF) shl 24)
            val positive = value.toLong() and 0xFFFFFFFFL
            return "%06d".format(positive % 1_000_000L)
        }

        fun parseUri(raw: String): Result<RemotePairingOffer> = runCatching {
            val trimmed = raw.trim()
            require(trimmed.isNotEmpty()) { "配对码内容为空" }

            val uri = URI(trimmed)
            require(uri.scheme.equals("glintbox-rd", ignoreCase = true) && uri.host.equals("pair", ignoreCase = true)) {
                "不是有效的 GlintBox 远程桌面配对码"
            }

            val params = mutableMapOf<String, String>()
            val rawQuery = uri.rawQuery.orEmpty()
            for (pair in rawQuery.split('&')) {
                if (pair.isEmpty()) continue
                val eqIdx = pair.indexOf('=')
                val key = if (eqIdx >= 0) pair.substring(0, eqIdx) else pair
                val valEnc = if (eqIdx >= 0) pair.substring(eqIdx + 1) else ""
                val decodedKey = URLDecoder.decode(key, StandardCharsets.UTF_8.name())
                val decodedVal = URLDecoder.decode(valEnc, StandardCharsets.UTF_8.name())
                params[decodedKey] = decodedVal
            }

            val hostId = params["hostId"]?.trim().orEmpty()
            val hostName = params["hostName"]?.trim()?.ifEmpty { "Windows 主机" } ?: "Windows 主机"
            val fp = params["fp"]?.trim().orEmpty().uppercase()
            val token = params["token"]?.trim().orEmpty()
            val portParsed = params["port"]?.trim()?.toIntOrNull()?.takeIf { it in 1..65535 } ?: 19789
            val ips = params["ips"].orEmpty()
                .split(',')
                .map { it.trim() }
                .filter { it.isNotEmpty() }
                .distinct()
            val relayServer = params["relay"]?.trim()?.takeIf { it.isNotEmpty() }
            val relayToken = params["rtok"]?.trim()?.takeIf { it.isNotEmpty() }

            val fpValid = fp.length == 64 && fp.all { it in '0'..'9' || it in 'A'..'F' }
            require(hostId.isNotEmpty() && fpValid && token.isNotEmpty()) {
                "配对码缺少必要参数或证书指纹无效"
            }

            RemotePairingOffer(
                hostId = hostId,
                hostName = hostName,
                certFingerprintSha256 = fp,
                token = token,
                shortCode = computeShortVerificationCode(fp, token),
                port = portParsed,
                lanIps = ips,
                relayServer = relayServer,
                relayToken = relayToken
            )
        }
    }
}
