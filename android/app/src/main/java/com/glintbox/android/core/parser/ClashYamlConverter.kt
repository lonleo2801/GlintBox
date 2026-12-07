package com.glintbox.android.core.parser

import com.glintbox.android.model.NodeProfile
import com.glintbox.android.model.NodeProtocol
import com.glintbox.android.model.TlsOptions
import com.glintbox.android.model.TransportOptions
import com.glintbox.android.model.WireGuardOptions
import org.snakeyaml.engine.v2.api.Load
import org.snakeyaml.engine.v2.api.LoadSettings

object ClashYamlConverter {
    fun convert(yamlContent: String, subscriptionId: String? = null): ShareLinkBatchResult {
        val result = ShareLinkBatchResult()
        if (yamlContent.isBlank()) return result

        val parsedObj: Any? = try {
            val loader = Load(LoadSettings.builder().setAllowDuplicateKeys(true).build())
            loader.loadFromString(yamlContent)
        } catch (e: Exception) {
            result.errors.add("YAML 解析失败: ${e.message}")
            return result
        }

        val root = parsedObj as? Map<*, *>
        if (root == null) {
            result.errors.add("YAML 根节点不是有效映射对象")
            return result
        }

        val proxyList = getAny(root, "proxies") as? List<*>
        if (proxyList == null) {
            result.errors.add("YAML 中未找到 proxies 列表")
            return result
        }

        proxyList.forEachIndexed { index, item ->
            val map = item as? Map<*, *> ?: return@forEachIndexed
            try {
                val node = convertProxyItem(map, subscriptionId)
                if (node != null) result.nodes.add(node)
            } catch (e: Exception) {
                val name = getString(map, "name") ?: "#${index + 1}"
                result.errors.add("Clash 节点 [$name] 转换失败: ${e.message}")
            }
        }
        return result
    }

    private fun convertProxyItem(map: Map<*, *>, subscriptionId: String?): NodeProfile? {
        val type = (getString(map, "type") ?: "").lowercase()
        val name = getString(map, "name") ?: "未命名节点"
        val server = getString(map, "server") ?: throw IllegalArgumentException("缺少 server")
        val port = getInt(map, "port")
        if (port <= 0) throw IllegalArgumentException("端口无效")

        var node = when (type) {
            "vless" -> applyClashTlsAndTransport(
                NodeProfile(
                    name = name,
                    protocol = NodeProtocol.VLESS,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    uuid = getString(map, "uuid") ?: throw IllegalArgumentException("VLESS 缺少 uuid"),
                    flow = getString(map, "flow"),
                    packetEncoding = getString(map, "packet-encoding")
                ),
                map,
                defaultTls = false
            )

            "vmess" -> applyClashTlsAndTransport(
                NodeProfile(
                    name = name,
                    protocol = NodeProtocol.VMESS,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    uuid = getString(map, "uuid") ?: throw IllegalArgumentException("VMess 缺少 uuid"),
                    alterId = getInt(map, "alterId"),
                    method = getString(map, "cipher") ?: "auto"
                ),
                map,
                defaultTls = false
            )

            "trojan" -> applyClashTlsAndTransport(
                NodeProfile(
                    name = name,
                    protocol = NodeProtocol.TROJAN,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    password = getString(map, "password") ?: throw IllegalArgumentException("Trojan 缺少 password")
                ),
                map,
                defaultTls = true
            )

            "ss" -> NodeProfile(
                name = name,
                protocol = NodeProtocol.SHADOWSOCKS,
                server = server,
                port = port,
                subscriptionId = subscriptionId,
                method = getString(map, "cipher") ?: "aes-256-gcm",
                password = getString(map, "password") ?: ""
            )

            "hysteria2" -> applyClashTlsAndTransport(
                NodeProfile(
                    name = name,
                    protocol = NodeProtocol.HYSTERIA2,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    password = getString(map, "password") ?: "",
                    obfsType = getString(map, "obfs"),
                    obfsPassword = getString(map, "obfs-password"),
                    upMbps = parseSpeedMbps(getString(map, "up")),
                    downMbps = parseSpeedMbps(getString(map, "down"))
                ),
                map,
                defaultTls = true
            )

            "tuic" -> applyClashTlsAndTransport(
                NodeProfile(
                    name = name,
                    protocol = NodeProtocol.TUIC,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    uuid = getString(map, "uuid") ?: "",
                    password = getString(map, "password") ?: "",
                    congestionControl = getString(map, "congestion-controller") ?: "bbr",
                    udpRelayMode = getString(map, "udp-relay-mode") ?: "native"
                ),
                map,
                defaultTls = true
            )

            "anytls" -> applyClashTlsAndTransport(
                NodeProfile(
                    name = name,
                    protocol = NodeProtocol.ANYTLS,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    password = getString(map, "password") ?: ""
                ),
                map,
                defaultTls = true
            )

            "wireguard" -> {
                val localAddrs = mutableListOf<String>()
                getString(map, "ip")?.let { localAddrs.add(if ('/' in it) it else "$it/32") }
                getString(map, "ipv6")?.let { localAddrs.add(if ('/' in it) it else "$it/128") }
                if (localAddrs.isEmpty()) localAddrs.add("10.0.0.2/32")
                val mtu = getInt(map, "mtu").let { if (it > 0) it else 1408 }
                NodeProfile(
                    name = name,
                    protocol = NodeProtocol.WIREGUARD,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    wireGuard = WireGuardOptions(
                        privateKey = getString(map, "private-key") ?: "",
                        peerPublicKey = getString(map, "public-key") ?: "",
                        preSharedKey = getString(map, "pre-shared-key") ?: getString(map, "preshared-key"),
                        localAddresses = localAddrs,
                        mtu = mtu,
                        reserved = getIntList(map, "reserved")
                    )
                )
            }

            "socks5" -> NodeProfile(
                name = name,
                protocol = NodeProtocol.SOCKS5,
                server = server,
                port = port,
                subscriptionId = subscriptionId,
                username = getString(map, "username"),
                password = getString(map, "password")
            )

            "http" -> applyClashTlsAndTransport(
                NodeProfile(
                    name = name,
                    protocol = NodeProtocol.HTTP,
                    server = server,
                    port = port,
                    subscriptionId = subscriptionId,
                    username = getString(map, "username"),
                    password = getString(map, "password")
                ),
                map,
                defaultTls = false
            )

            else -> return null
        }

        val (code, display) = RegionDetector.detect(node.name, node.server)
        node = node.copy(regionCode = code, regionDisplay = display)
        return node
    }

    private fun applyClashTlsAndTransport(node: NodeProfile, map: Map<*, *>, defaultTls: Boolean): NodeProfile {
        var tlsEnabled = defaultTls || getBool(map, "tls")
        val sni = getString(map, "servername") ?: getString(map, "sni")
        val fp = getString(map, "client-fingerprint")
        val explicitSkip = getString(map, "skip-cert-verify")
            ?: getString(map, "allow-insecure")
            ?: getString(map, "insecure")
        val skipVerify = if (explicitSkip != null) {
            explicitSkip.equals("true", ignoreCase = true) || explicitSkip == "1"
        } else {
            (node.protocol == NodeProtocol.HYSTERIA2 || node.protocol == NodeProtocol.TUIC) &&
                ShareLinkParser.isIpAddressLiteral(sni ?: node.server)
        }
        val alpn = getStringList(map, "alpn")

        var realityEnabled = false
        var realityPk: String? = null
        var realitySid: String? = null
        val reality = getMap(map, "reality-opts")
        if (reality != null) {
            tlsEnabled = true
            realityEnabled = true
            realityPk = getString(reality, "public-key")
            realitySid = getString(reality, "short-id")
        }

        val net = (getString(map, "network") ?: "tcp").lowercase()
        val mappedNet = when (net) {
            "ws" -> "ws"
            "grpc" -> "grpc"
            "http", "h2" -> "http"
            else -> "tcp"
        }

        var path: String? = null
        var host: String? = null
        var serviceName: String? = null
        var headers: Map<String, String>? = null

        if (net == "ws") {
            val wsOpts = getMap(map, "ws-opts")
            if (wsOpts != null) {
                path = getString(wsOpts, "path") ?: "/"
                val hdrMap = getMap(wsOpts, "headers")
                if (hdrMap != null) {
                    headers = hdrMap.entries.associate {
                        (it.key?.toString() ?: "") to (it.value?.toString() ?: "")
                    }
                    host = headers["Host"]
                }
            }
        } else if (net == "grpc") {
            val grpcOpts = getMap(map, "grpc-opts")
            if (grpcOpts != null) {
                serviceName = getString(grpcOpts, "grpc-service-name")
            }
        } else if (net == "http" || net == "h2") {
            val h2Opts = getMap(map, "h2-opts")
            if (h2Opts != null) {
                host = getStringList(h2Opts, "host")?.firstOrNull()
                path = getString(h2Opts, "path")
            }
        }

        return node.copy(
            tls = TlsOptions(
                enabled = tlsEnabled,
                serverName = sni ?: if (tlsEnabled) node.server else null,
                fingerprint = fp,
                insecure = skipVerify,
                alpn = alpn,
                realityEnabled = realityEnabled,
                realityPublicKey = realityPk,
                realityShortId = realitySid
            ),
            transport = TransportOptions(
                network = mappedNet,
                host = host,
                path = path,
                serviceName = serviceName,
                headers = headers
            )
        )
    }

    private fun getAny(map: Map<*, *>, key: String): Any? {
        if (map.containsKey(key)) return map[key]
        return map.entries.firstOrNull { it.key?.toString()?.equals(key, ignoreCase = true) == true }?.value
    }

    private fun getMap(map: Map<*, *>, key: String): Map<*, *>? = getAny(map, key) as? Map<*, *>

    private fun getString(map: Map<*, *>, key: String): String? {
        val raw = getAny(map, key)?.toString()?.trim() ?: return null
        return raw.takeIf { it.isNotEmpty() }
    }

    private fun getInt(map: Map<*, *>, key: String): Int = getString(map, key)?.toIntOrNull() ?: 0

    private fun getBool(map: Map<*, *>, key: String): Boolean {
        val s = getString(map, key) ?: return false
        return s.equals("true", ignoreCase = true) || s == "1"
    }

    private fun getStringList(map: Map<*, *>, key: String): List<String>? {
        val list = getAny(map, key) as? List<*> ?: return null
        return list.mapNotNull { it?.toString()?.trim()?.takeIf { s -> s.isNotEmpty() } }.takeIf { it.isNotEmpty() }
    }

    private fun getIntList(map: Map<*, *>, key: String): List<Int>? {
        val list = getAny(map, key) as? List<*> ?: return null
        return list.mapNotNull { it?.toString()?.toIntOrNull() }.takeIf { it.isNotEmpty() }
    }

    private fun parseSpeedMbps(s: String?): Int? {
        if (s.isNullOrBlank()) return null
        val digits = s.takeWhile { it.isDigit() }
        return digits.toIntOrNull()?.takeIf { it > 0 }
    }
}
