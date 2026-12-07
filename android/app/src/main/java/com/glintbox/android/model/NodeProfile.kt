package com.glintbox.android.model

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.JsonElement
import java.util.UUID

@Serializable
enum class NodeProtocol(val displayName: String) {
    @SerialName("Vless") VLESS("VLESS"),
    @SerialName("Vmess") VMESS("VMess"),
    @SerialName("Trojan") TROJAN("Trojan"),
    @SerialName("Shadowsocks") SHADOWSOCKS("Shadowsocks"),
    @SerialName("Hysteria2") HYSTERIA2("Hysteria2"),
    @SerialName("Tuic") TUIC("TUIC"),
    @SerialName("AnyTls") ANYTLS("AnyTLS"),
    @SerialName("WireGuard") WIREGUARD("WireGuard"),
    @SerialName("Socks5") SOCKS5("SOCKS5"),
    @SerialName("Http") HTTP("HTTP")
}

@Serializable
data class TransportOptions(
    val network: String = "tcp",
    val host: String? = null,
    val path: String? = null,
    val serviceName: String? = null,
    val headers: Map<String, String>? = null
)

@Serializable
data class TlsOptions(
    val enabled: Boolean = false,
    val serverName: String? = null,
    val insecure: Boolean = false,
    val alpn: List<String>? = null,
    val fingerprint: String? = null,
    val realityEnabled: Boolean = false,
    val realityPublicKey: String? = null,
    val realityShortId: String? = null
)

@Serializable
data class WireGuardOptions(
    val privateKey: String? = null,
    val peerPublicKey: String? = null,
    val preSharedKey: String? = null,
    val localAddresses: List<String> = listOf("10.0.0.2/32"),
    val reserved: List<Int>? = null,
    val mtu: Int = 1408
)

@Serializable
data class NodeProfile(
    val id: String = UUID.randomUUID().toString().replace("-", "").take(12),
    val name: String = "未命名节点",
    val protocol: NodeProtocol = NodeProtocol.VLESS,
    val server: String = "",
    val port: Int = 443,
    val subscriptionId: String? = null,
    val regionCode: String? = null,
    val regionDisplay: String? = null,
    val isStarred: Boolean = false,
    val lastLatencyMs: Int? = null,
    val lastSpeedMbps: Double? = null,
    val lastTestedAt: String? = null,
    val lastVerifiedExitIp: String? = null,
    val lastIpPurityLabel: String? = null,
    val createdAt: String = java.time.Instant.now().toString(),
    val uuid: String? = null,
    val password: String? = null,
    val username: String? = null,
    val method: String? = null,
    val flow: String? = null,
    val alterId: Int = 0,
    val packetEncoding: String? = null,
    val upMbps: Int? = null,
    val downMbps: Int? = null,
    val obfsType: String? = null,
    val obfsPassword: String? = null,
    val congestionControl: String? = null,
    val udpRelayMode: String? = null,
    val transport: TransportOptions = TransportOptions(),
    val tls: TlsOptions = TlsOptions(),
    val wireGuard: WireGuardOptions? = null,
    val extraFields: Map<String, JsonElement>? = null
) {
    val tag: String get() = "node_$id"
}
