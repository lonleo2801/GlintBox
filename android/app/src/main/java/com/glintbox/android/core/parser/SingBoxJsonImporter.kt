package com.glintbox.android.core.parser

import com.glintbox.android.model.NodeProfile
import com.glintbox.android.model.NodeProtocol
import com.glintbox.android.model.TlsOptions
import com.glintbox.android.model.TransportOptions
import com.glintbox.android.model.WireGuardOptions
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.intOrNull

data class SingBoxImportResult(
    var isFullConfig: Boolean = false,
    val nodes: MutableList<NodeProfile> = mutableListOf(),
    val errors: MutableList<String> = mutableListOf()
)

object SingBoxJsonImporter {
    private val skippedTypes = setOf("direct", "block", "dns", "selector", "urltest")
    private val jsonParser = Json {
        ignoreUnknownKeys = true
        isLenient = true
        allowTrailingComma = true
    }

    fun looksLikeFullConfig(json: String): Boolean {
        if (json.isBlank()) return false
        return try {
            val root = jsonParser.parseToJsonElement(stripJsonComments(json)) as? JsonObject ?: return false
            root.containsKey("inbounds") || root.containsKey("route") || root.containsKey("dns")
        } catch (_: Exception) {
            false
        }
    }

    fun parse(json: String, subscriptionId: String? = null): SingBoxImportResult {
        val result = SingBoxImportResult()
        if (json.isBlank()) return result

        try {
            val root = jsonParser.parseToJsonElement(stripJsonComments(json))
            if (root is JsonArray) {
                parseOutboundArray(root, result, subscriptionId)
            } else if (root is JsonObject) {
                result.isFullConfig = root.containsKey("inbounds") || root.containsKey("route") || root.containsKey("dns")
                (root["outbounds"] as? JsonArray)?.let { parseOutboundArray(it, result, subscriptionId) }
                (root["endpoints"] as? JsonArray)?.let { parseEndpointsArray(it, result, subscriptionId) }
                if (!root.containsKey("outbounds") && !root.containsKey("endpoints") && root.containsKey("type")) {
                    tryParseSingleOutbound(root, result, subscriptionId)
                }
            }
        } catch (e: Exception) {
            result.errors.add("JSON 解析失败: ${e.message}")
        }
        return result
    }

    private fun parseOutboundArray(arr: JsonArray, result: SingBoxImportResult, subscriptionId: String?) {
        for (item in arr) {
            val obj = item as? JsonObject ?: continue
            tryParseSingleOutbound(obj, result, subscriptionId)
        }
    }

    private fun parseEndpointsArray(arr: JsonArray, result: SingBoxImportResult, subscriptionId: String?) {
        for (item in arr) {
            val obj = item as? JsonObject ?: continue
            val type = getString(obj, "type")?.lowercase()
            if (type != "wireguard") continue

            try {
                val tag = getString(obj, "tag") ?: "WireGuard"
                var server = ""
                var port = 51820
                var peerPub = ""
                var psk: String? = null
                var reserved: List<Int>? = null

                val peers = obj["peers"] as? JsonArray
                if (peers != null && peers.isNotEmpty()) {
                    val firstPeer = peers.firstOrNull() as? JsonObject
                    if (firstPeer != null) {
                        server = getString(firstPeer, "address") ?: ""
                        port = getInt(firstPeer, "port", 51820)
                        peerPub = getString(firstPeer, "public_key") ?: ""
                        psk = getString(firstPeer, "pre_shared_key")
                        (firstPeer["reserved"] as? JsonArray)?.let { resArr ->
                            reserved = resArr.mapNotNull { (it as? JsonPrimitive)?.intOrNull }
                        }
                    }
                }

                val localAddrs = getStringArray(obj, "address") ?: listOf("10.0.0.2/32")
                val (code, display) = RegionDetector.detect(tag, server)
                result.nodes.add(
                    NodeProfile(
                        name = tag,
                        protocol = NodeProtocol.WIREGUARD,
                        server = server,
                        port = port,
                        subscriptionId = subscriptionId,
                        regionCode = code,
                        regionDisplay = display,
                        wireGuard = WireGuardOptions(
                            privateKey = getString(obj, "private_key") ?: "",
                            peerPublicKey = peerPub,
                            preSharedKey = psk,
                            localAddresses = localAddrs,
                            reserved = reserved,
                            mtu = getInt(obj, "mtu", 1408)
                        )
                    )
                )
            } catch (e: Exception) {
                result.errors.add("WireGuard endpoint 解析失败: ${e.message}")
            }
        }
    }

    private fun tryParseSingleOutbound(item: JsonObject, result: SingBoxImportResult, subscriptionId: String?) {
        val type = getString(item, "type")?.lowercase()
        if (type.isNullOrBlank() || type in skippedTypes) return

        val tag = getString(item, "tag") ?: type.uppercase()
        try {
            val server = getString(item, "server") ?: ""
            val port = getInt(item, "server_port", 0)

            var node = when (type) {
                "vless" -> NodeProfile(
                    name = tag,
                    protocol = NodeProtocol.VLESS,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    uuid = getString(item, "uuid"),
                    flow = getString(item, "flow"),
                    packetEncoding = getString(item, "packet_encoding")
                )

                "vmess" -> NodeProfile(
                    name = tag,
                    protocol = NodeProtocol.VMESS,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    uuid = getString(item, "uuid"),
                    method = getString(item, "security") ?: "auto",
                    alterId = getInt(item, "alter_id", 0)
                )

                "trojan" -> NodeProfile(
                    name = tag,
                    protocol = NodeProtocol.TROJAN,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    password = getString(item, "password")
                )

                "shadowsocks" -> NodeProfile(
                    name = tag,
                    protocol = NodeProtocol.SHADOWSOCKS,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    method = getString(item, "method"),
                    password = getString(item, "password")
                )

                "hysteria2" -> {
                    val obfsObj = item["obfs"] as? JsonObject
                    NodeProfile(
                        name = tag,
                        protocol = NodeProtocol.HYSTERIA2,
                        server = server,
                        port = port,
                        subscriptionId = subscriptionId,
                        password = getString(item, "password"),
                        upMbps = getInt(item, "up_mbps", 0).takeIf { it > 0 },
                        downMbps = getInt(item, "down_mbps", 0).takeIf { it > 0 },
                        obfsType = obfsObj?.let { getString(it, "type") },
                        obfsPassword = obfsObj?.let { getString(it, "password") }
                    )
                }

                "tuic" -> NodeProfile(
                    name = tag,
                    protocol = NodeProtocol.TUIC,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    uuid = getString(item, "uuid"),
                    password = getString(item, "password"),
                    congestionControl = getString(item, "congestion_control"),
                    udpRelayMode = getString(item, "udp_relay_mode")
                )

                "anytls" -> NodeProfile(
                    name = tag,
                    protocol = NodeProtocol.ANYTLS,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    password = getString(item, "password")
                )

                "wireguard" -> NodeProfile(
                    name = tag,
                    protocol = NodeProtocol.WIREGUARD,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    wireGuard = WireGuardOptions(
                        privateKey = getString(item, "private_key"),
                        peerPublicKey = getString(item, "peer_public_key"),
                        preSharedKey = getString(item, "pre_shared_key"),
                        localAddresses = getStringArray(item, "local_address") ?: listOf("10.0.0.2/32"),
                        mtu = getInt(item, "mtu", 1408)
                    )
                )

                "socks" -> NodeProfile(
                    name = tag,
                    protocol = NodeProtocol.SOCKS5,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    username = getString(item, "username"),
                    password = getString(item, "password")
                )

                "http" -> NodeProfile(
                    name = tag,
                    protocol = NodeProtocol.HTTP,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    username = getString(item, "username"),
                    password = getString(item, "password")
                )

                else -> return
            }

            val tlsObj = item["tls"] as? JsonObject
            if (tlsObj != null) {
                val utlsObj = tlsObj["utls"] as? JsonObject
                val realityObj = tlsObj["reality"] as? JsonObject
                node = node.copy(
                    tls = TlsOptions(
                        enabled = getBool(tlsObj, "enabled"),
                        serverName = getString(tlsObj, "server_name"),
                        insecure = getBool(tlsObj, "insecure"),
                        alpn = getStringArray(tlsObj, "alpn"),
                        fingerprint = if (utlsObj != null && getBool(utlsObj, "enabled")) getString(utlsObj, "fingerprint") else null,
                        realityEnabled = realityObj != null && getBool(realityObj, "enabled"),
                        realityPublicKey = if (realityObj != null && getBool(realityObj, "enabled")) getString(realityObj, "public_key") else null,
                        realityShortId = if (realityObj != null && getBool(realityObj, "enabled")) getString(realityObj, "short_id") else null
                    )
                )
            }

            val trObj = item["transport"] as? JsonObject
            if (trObj != null) {
                val hdrObj = trObj["headers"] as? JsonObject
                val headers = hdrObj?.entries?.associate { it.key to ((it.value as? JsonPrimitive)?.content ?: it.value.toString()) }
                val hostFromHeader = headers?.get("Host")
                val hostFromArr = (trObj["host"] as? JsonArray)?.firstOrNull()?.let { (it as? JsonPrimitive)?.content }
                node = node.copy(
                    transport = TransportOptions(
                        network = getString(trObj, "type") ?: "tcp",
                        path = getString(trObj, "path"),
                        serviceName = getString(trObj, "service_name"),
                        headers = headers,
                        host = hostFromHeader ?: hostFromArr
                    )
                )
            }

            val (code, display) = RegionDetector.detect(node.name, node.server)
            node = node.copy(regionCode = code, regionDisplay = display)
            result.nodes.add(node)
        } catch (e: Exception) {
            result.errors.add("sing-box 节点 [$tag] 解析失败: ${e.message}")
        }
    }

    internal fun stripJsonComments(input: String): String {
        val sb = StringBuilder(input.length)
        var inString = false
        var escaped = false
        var i = 0
        while (i < input.length) {
            val ch = input[i]
            if (inString) {
                sb.append(ch)
                if (escaped) {
                    escaped = false
                } else if (ch == '\\') {
                    escaped = true
                } else if (ch == '"') {
                    inString = false
                }
                i++
                continue
            }
            if (ch == '"') {
                inString = true
                sb.append(ch)
                i++
                continue
            }
            if (ch == '/' && i + 1 < input.length && input[i + 1] == '/') {
                i += 2
                while (i < input.length && input[i] != '\n') i++
                continue
            }
            if (ch == '/' && i + 1 < input.length && input[i + 1] == '*') {
                i += 2
                while (i + 1 < input.length && !(input[i] == '*' && input[i + 1] == '/')) i++
                i += 2
                continue
            }
            sb.append(ch)
            i++
        }
        return sb.toString()
    }

    private fun getString(obj: JsonObject, name: String): String? {
        val prim = obj[name] as? JsonPrimitive ?: return null
        return if (prim.isString) prim.content else prim.content
    }

    private fun getInt(obj: JsonObject, name: String, def: Int): Int {
        val prim = obj[name] as? JsonPrimitive ?: return def
        return prim.intOrNull ?: prim.content.toIntOrNull() ?: def
    }

    private fun getBool(obj: JsonObject, name: String): Boolean {
        val prim = obj[name] as? JsonPrimitive ?: return false
        return prim.booleanOrNull ?: false
    }

    private fun getStringArray(obj: JsonObject, name: String): List<String>? {
        val arr = obj[name] as? JsonArray ?: return null
        return arr.mapNotNull { (it as? JsonPrimitive)?.content }.takeIf { it.isNotEmpty() }
    }
}
