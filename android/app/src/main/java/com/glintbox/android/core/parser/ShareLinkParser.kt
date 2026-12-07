package com.glintbox.android.core.parser

import com.glintbox.android.model.NodeProfile
import com.glintbox.android.model.NodeProtocol
import com.glintbox.android.model.TlsOptions
import com.glintbox.android.model.TransportOptions
import com.glintbox.android.model.WireGuardOptions
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonObject
import java.net.InetAddress
import java.net.URLDecoder
import java.net.URLEncoder
import kotlin.io.encoding.Base64
import kotlin.io.encoding.ExperimentalEncodingApi

data class ShareLinkBatchResult(
    val nodes: MutableList<NodeProfile> = mutableListOf(),
    val errors: MutableList<String> = mutableListOf()
)

@OptIn(ExperimentalEncodingApi::class)
object ShareLinkParser {
    private val compactJson = Json { ignoreUnknownKeys = true }

    fun parseBatch(rawText: String, subscriptionId: String? = null): ShareLinkBatchResult {
        val result = ShareLinkBatchResult()
        if (rawText.isBlank()) return result

        val lines = rawText.split(Regex("\r\n|\n|\r"))
        lines.forEachIndexed { idx, rawLine ->
            val line = rawLine.trim()
            if (line.isBlank() || line.startsWith("#")) return@forEachIndexed
            try {
                val node = parseSingle(line, subscriptionId)
                if (node != null) result.nodes.add(node)
            } catch (e: Exception) {
                result.errors.add("第 ${idx + 1} 行解析失败: ${e.message}")
            }
        }
        return result
    }

    fun parseSingle(uriString: String, subscriptionId: String? = null): NodeProfile? {
        val trimmed = uriString.trim()
        val schemeEnd = trimmed.indexOf("://")
        if (schemeEnd <= 0) {
            throw IllegalArgumentException("缺少协议头 (例如 vless://, vmess://, ss://)")
        }

        val scheme = trimmed.substring(0, schemeEnd).lowercase()
        val parsed = when (scheme) {
            "vless" -> parseVless(trimmed)
            "vmess" -> parseVmess(trimmed)
            "trojan" -> parseTrojan(trimmed)
            "ss" -> parseShadowsocks(trimmed)
            "hysteria2", "hy2" -> parseHysteria2(trimmed)
            "tuic" -> parseTuic(trimmed)
            "anytls" -> parseAnyTls(trimmed)
            "wireguard", "wg" -> parseWireGuard(trimmed)
            "socks", "socks5", "socks5h" -> parseSocks(trimmed)
            "http", "https" -> parseHttp(trimmed, scheme == "https")
            else -> throw UnsupportedOperationException("暂不支持协议: $scheme")
        }

        val (code, display) = RegionDetector.detect(parsed.name, parsed.server)
        return parsed.copy(
            subscriptionId = subscriptionId,
            regionCode = code,
            regionDisplay = display
        )
    }

    private fun parseVless(raw: String): NodeProfile {
        val (userInfo, host, port, query, fragment) = splitUri(raw)
        val base = NodeProfile(
            protocol = NodeProtocol.VLESS,
            name = fragment.ifBlank { "$host:$port" },
            server = host,
            port = port,
            uuid = unescape(userInfo),
            flow = nullIfEmpty(query["flow"]),
            packetEncoding = nullIfEmpty(query["packetEncoding"])
        )
        return applyTransportAndTls(base, query, defaultTls = false)
    }

    private fun parseVmess(raw: String): NodeProfile {
        val body = raw.substring("vmess://".length)
        val hashIdx = body.indexOf('#')
        val outerFragment = if (hashIdx >= 0) unescape(body.substring(hashIdx + 1)) else null
        val payloadPart = if (hashIdx >= 0) body.substring(0, hashIdx) else body

        if (payloadPart.contains('@')) {
            val (userInfo, host, port, query, fragment) = splitUri(raw)
            val base = NodeProfile(
                protocol = NodeProtocol.VMESS,
                name = fragment.ifBlank { "$host:$port" },
                server = host,
                port = port,
                uuid = unescape(userInfo),
                method = nullIfEmpty(query["encryption"]) ?: "auto",
                alterId = query["aid"]?.toIntOrNull() ?: 0
            )
            return applyTransportAndTls(base, query, defaultTls = false)
        }

        val jsonStr = decodeBase64Flexible(payloadPart)
        val root = compactJson.parseToJsonElement(jsonStr).jsonObject
        val hostVal = getJsonString(root, "add")
            ?: throw IllegalArgumentException("VMess 缺少 add 服务器地址")
        val portVal = getJsonInt(root, "port")
        if (portVal <= 0) throw IllegalArgumentException("VMess 端口无效")

        val ps = getJsonString(root, "ps")
        val net = (getJsonString(root, "net") ?: "tcp").lowercase()
        val tlsStr = (getJsonString(root, "tls") ?: "").lowercase()
        val sni = nullIfEmpty(getJsonString(root, "sni")) ?: nullIfEmpty(getJsonString(root, "host"))
        val alpnRaw = getJsonString(root, "alpn")

        return NodeProfile(
            protocol = NodeProtocol.VMESS,
            name = when {
                !ps.isNullOrBlank() -> ps
                !outerFragment.isNullOrBlank() -> outerFragment
                else -> "$hostVal:$portVal"
            },
            server = hostVal,
            port = portVal,
            uuid = getJsonString(root, "id") ?: "",
            alterId = getJsonInt(root, "aid"),
            method = nullIfEmpty(getJsonString(root, "scy")) ?: "auto",
            transport = TransportOptions(
                network = when (net) {
                    "ws", "websocket" -> "ws"
                    "grpc" -> "grpc"
                    "httpupgrade" -> "httpupgrade"
                    "h2", "http" -> "http"
                    else -> "tcp"
                },
                host = nullIfEmpty(getJsonString(root, "host")),
                path = nullIfEmpty(getJsonString(root, "path")),
                serviceName = if (net == "grpc") nullIfEmpty(getJsonString(root, "path")) else null
            ),
            tls = TlsOptions(
                enabled = tlsStr in setOf("tls", "xtls", "true", "1"),
                serverName = sni,
                fingerprint = nullIfEmpty(getJsonString(root, "fp")),
                alpn = splitCsv(alpnRaw),
                insecure = getJsonBool(root, "allowInsecure") || getJsonBool(root, "skip-cert-verify")
            )
        )
    }

    private fun parseTrojan(raw: String): NodeProfile {
        val (userInfo, host, port, query, fragment) = splitUri(raw)
        val base = NodeProfile(
            protocol = NodeProtocol.TROJAN,
            name = fragment.ifBlank { "$host:$port" },
            server = host,
            port = port,
            password = unescape(userInfo)
        )
        return applyTransportAndTls(base, query, defaultTls = true)
    }

    private fun parseShadowsocks(raw: String): NodeProfile {
        val body = raw.substring("ss://".length)
        val hashIdx = body.indexOf('#')
        val fragment = if (hashIdx >= 0) unescape(body.substring(hashIdx + 1)) else ""
        val main = if (hashIdx >= 0) body.substring(0, hashIdx) else body

        val qIdx = main.indexOf('?')
        val core = if (qIdx >= 0) main.substring(0, qIdx) else main

        val method: String
        val password: String
        val host: String
        val port: Int

        if (core.contains('@')) {
            val atIdx = core.lastIndexOf('@')
            val userPart = core.substring(0, atIdx)
            val addrPart = core.substring(atIdx + 1)
            val hp = parseHostPort(addrPart)
            host = hp.first
            port = hp.second

            val decodedUser = if (userPart.contains(':')) unescape(userPart) else decodeBase64Flexible(userPart)
            val colonIdx = decodedUser.indexOf(':')
            if (colonIdx <= 0) throw IllegalArgumentException("SS 用户凭据格式无效")
            method = decodedUser.substring(0, colonIdx)
            password = decodedUser.substring(colonIdx + 1)
        } else {
            val decoded = decodeBase64Flexible(core)
            val atIdx = decoded.lastIndexOf('@')
            if (atIdx <= 0) throw IllegalArgumentException("SS Legacy 格式缺少 @")
            val creds = decoded.substring(0, atIdx)
            val addrPart = decoded.substring(atIdx + 1)
            val hp = parseHostPort(addrPart)
            host = hp.first
            port = hp.second
            val colonIdx = creds.indexOf(':')
            if (colonIdx <= 0) throw IllegalArgumentException("SS 加密方式或密码格式无效")
            method = creds.substring(0, colonIdx)
            password = creds.substring(colonIdx + 1)
        }

        return NodeProfile(
            protocol = NodeProtocol.SHADOWSOCKS,
            name = fragment.ifBlank { "$host:$port" },
            server = host,
            port = port,
            method = method,
            password = password
        )
    }

    private fun parseHysteria2(raw: String): NodeProfile {
        val (userInfo, host, port, query, fragment) = splitUri(raw)
        val sni = nullIfEmpty(query["sni"]) ?: host
        return NodeProfile(
            protocol = NodeProtocol.HYSTERIA2,
            name = fragment.ifBlank { "$host:$port" },
            server = host,
            port = port,
            password = unescape(userInfo),
            obfsType = nullIfEmpty(query["obfs"]),
            obfsPassword = nullIfEmpty(query["obfs-password"]),
            upMbps = parseMbps(query["upmbps"] ?: query["up"]),
            downMbps = parseMbps(query["downmbps"] ?: query["down"]),
            tls = TlsOptions(
                enabled = true,
                serverName = sni,
                insecure = parseInsecureFlag(query, sni, defaultTrueForRawIp = true),
                alpn = splitCsv(query["alpn"])
            )
        )
    }

    private fun parseTuic(raw: String): NodeProfile {
        val (userInfo, host, port, query, fragment) = splitUri(raw)
        val decodedUser = unescape(userInfo)
        val colonIdx = decodedUser.indexOf(':')
        val uuid = if (colonIdx >= 0) decodedUser.substring(0, colonIdx) else decodedUser
        val password = if (colonIdx >= 0) decodedUser.substring(colonIdx + 1) else ""
        val sni = nullIfEmpty(query["sni"]) ?: host

        return NodeProfile(
            protocol = NodeProtocol.TUIC,
            name = fragment.ifBlank { "$host:$port" },
            server = host,
            port = port,
            uuid = uuid,
            password = password,
            congestionControl = nullIfEmpty(query["congestion_control"]) ?: "bbr",
            udpRelayMode = nullIfEmpty(query["udp_relay_mode"]) ?: "native",
            tls = TlsOptions(
                enabled = true,
                serverName = sni,
                insecure = parseInsecureFlag(query, sni, defaultTrueForRawIp = true),
                alpn = splitCsv(query["alpn"]) ?: listOf("h3")
            )
        )
    }

    private fun parseAnyTls(raw: String): NodeProfile {
        val (userInfo, host, port, query, fragment) = splitUri(raw)
        val sni = nullIfEmpty(query["sni"]) ?: host
        return NodeProfile(
            protocol = NodeProtocol.ANYTLS,
            name = fragment.ifBlank { "$host:$port" },
            server = host,
            port = port,
            password = unescape(userInfo),
            tls = TlsOptions(
                enabled = true,
                serverName = sni,
                insecure = parseInsecureFlag(query, sni, defaultTrueForRawIp = false),
                fingerprint = nullIfEmpty(query["fp"]),
                alpn = splitCsv(query["alpn"])
            )
        )
    }

    private fun parseWireGuard(raw: String): NodeProfile {
        val (userInfo, host, port, query, fragment) = splitUri(raw)
        val localAddrs = splitCsv(query["address"]) ?: listOf("10.0.0.2/32")
        val reservedInts = splitCsv(query["reserved"])?.mapNotNull { it.toIntOrNull() }?.takeIf { it.isNotEmpty() }
        val mtu = query["mtu"]?.toIntOrNull()?.takeIf { it > 0 } ?: 1408

        return NodeProfile(
            protocol = NodeProtocol.WIREGUARD,
            name = fragment.ifBlank { "WG $host:$port" },
            server = host,
            port = port,
            wireGuard = WireGuardOptions(
                privateKey = unescape(userInfo),
                peerPublicKey = nullIfEmpty(query["publickey"]) ?: nullIfEmpty(query["pbk"]) ?: "",
                preSharedKey = nullIfEmpty(query["presharedkey"]) ?: nullIfEmpty(query["psk"]),
                localAddresses = localAddrs,
                reserved = reservedInts,
                mtu = mtu
            )
        )
    }

    private fun parseSocks(raw: String): NodeProfile {
        val (userInfo, host, port, _, fragment) = splitUri(raw)
        val (username, password) = parseUserPass(userInfo, allowBase64 = true)
        return NodeProfile(
            protocol = NodeProtocol.SOCKS5,
            name = fragment.ifBlank { "SOCKS5 $host:$port" },
            server = host,
            port = port,
            username = username,
            password = password
        )
    }

    private fun parseHttp(raw: String, useTls: Boolean): NodeProfile {
        val (userInfo, host, port, query, fragment) = splitUri(raw)
        val (username, password) = parseUserPass(userInfo, allowBase64 = false)
        return NodeProfile(
            protocol = NodeProtocol.HTTP,
            name = fragment.ifBlank { "HTTP $host:$port" },
            server = host,
            port = port,
            username = username,
            password = password,
            tls = TlsOptions(
                enabled = useTls,
                serverName = if (useTls) (nullIfEmpty(query["sni"]) ?: host) else null,
                insecure = isTruthy(query["insecure"])
            )
        )
    }

    fun toShareLink(node: NodeProfile): String? {
        val nameEsc = escape(node.name)
        return when (node.protocol) {
            NodeProtocol.VLESS -> {
                val q = buildQuery(
                    linkedMapOf(
                        "encryption" to "none",
                        "type" to node.transport.network,
                        "security" to when {
                            node.tls.realityEnabled -> "reality"
                            node.tls.enabled -> "tls"
                            else -> "none"
                        },
                        "sni" to node.tls.serverName,
                        "fp" to node.tls.fingerprint,
                        "pbk" to node.tls.realityPublicKey,
                        "sid" to node.tls.realityShortId,
                        "flow" to node.flow,
                        "alpn" to node.tls.alpn?.takeIf { it.isNotEmpty() }?.joinToString(","),
                        "host" to node.transport.host,
                        "path" to node.transport.path,
                        "serviceName" to node.transport.serviceName,
                        "allowInsecure" to if (node.tls.insecure) "1" else null
                    )
                )
                "vless://${escape(node.uuid.orEmpty())}@${formatHostForUri(node.server)}:${node.port}$q#$nameEsc"
            }

            NodeProtocol.VMESS -> {
                val obj = JsonObject(
                    mapOf(
                        "v" to JsonPrimitive("2"),
                        "ps" to JsonPrimitive(node.name),
                        "add" to JsonPrimitive(node.server),
                        "port" to JsonPrimitive(node.port.toString()),
                        "id" to JsonPrimitive(node.uuid.orEmpty()),
                        "aid" to JsonPrimitive(node.alterId.toString()),
                        "scy" to JsonPrimitive(node.method ?: "auto"),
                        "net" to JsonPrimitive(node.transport.network),
                        "type" to JsonPrimitive("none"),
                        "host" to JsonPrimitive(node.transport.host.orEmpty()),
                        "path" to JsonPrimitive(
                            if (node.transport.network == "grpc") node.transport.serviceName.orEmpty()
                            else node.transport.path.orEmpty()
                        ),
                        "tls" to JsonPrimitive(if (node.tls.enabled) "tls" else ""),
                        "sni" to JsonPrimitive(node.tls.serverName.orEmpty()),
                        "alpn" to JsonPrimitive(node.tls.alpn?.takeIf { it.isNotEmpty() }?.joinToString(",").orEmpty()),
                        "fp" to JsonPrimitive(node.tls.fingerprint.orEmpty())
                    )
                )
                val b64 = Base64.encode(obj.toString().toByteArray(Charsets.UTF_8))
                "vmess://$b64"
            }

            NodeProtocol.TROJAN -> {
                val q = buildQuery(
                    linkedMapOf(
                        "type" to node.transport.network,
                        "sni" to node.tls.serverName,
                        "fp" to node.tls.fingerprint,
                        "alpn" to node.tls.alpn?.takeIf { it.isNotEmpty() }?.joinToString(","),
                        "host" to node.transport.host,
                        "path" to node.transport.path,
                        "serviceName" to node.transport.serviceName,
                        "allowInsecure" to if (node.tls.insecure) "1" else null
                    )
                )
                "trojan://${escape(node.password.orEmpty())}@${formatHostForUri(node.server)}:${node.port}$q#$nameEsc"
            }

            NodeProtocol.SHADOWSOCKS -> {
                val cred = "${node.method ?: "aes-256-gcm"}:${node.password.orEmpty()}"
                val b64 = Base64.encode(cred.toByteArray(Charsets.UTF_8)).trimEnd('=')
                "ss://$b64@${formatHostForUri(node.server)}:${node.port}#$nameEsc"
            }

            NodeProtocol.HYSTERIA2 -> {
                val q = buildQuery(
                    linkedMapOf(
                        "sni" to node.tls.serverName,
                        "insecure" to if (node.tls.insecure) "1" else null,
                        "obfs" to node.obfsType,
                        "obfs-password" to node.obfsPassword,
                        "upmbps" to node.upMbps?.toString(),
                        "downmbps" to node.downMbps?.toString(),
                        "alpn" to node.tls.alpn?.takeIf { it.isNotEmpty() }?.joinToString(",")
                    )
                )
                "hysteria2://${escape(node.password.orEmpty())}@${formatHostForUri(node.server)}:${node.port}$q#$nameEsc"
            }

            NodeProtocol.TUIC -> {
                val q = buildQuery(
                    linkedMapOf(
                        "sni" to node.tls.serverName,
                        "congestion_control" to node.congestionControl,
                        "udp_relay_mode" to node.udpRelayMode,
                        "allow_insecure" to if (node.tls.insecure) "1" else null,
                        "alpn" to node.tls.alpn?.takeIf { it.isNotEmpty() }?.joinToString(",")
                    )
                )
                "tuic://${escape(node.uuid.orEmpty())}:${escape(node.password.orEmpty())}@${formatHostForUri(node.server)}:${node.port}$q#$nameEsc"
            }

            NodeProtocol.ANYTLS -> {
                val q = buildQuery(
                    linkedMapOf(
                        "sni" to node.tls.serverName,
                        "fp" to node.tls.fingerprint,
                        "insecure" to if (node.tls.insecure) "1" else null,
                        "alpn" to node.tls.alpn?.takeIf { it.isNotEmpty() }?.joinToString(",")
                    )
                )
                "anytls://${escape(node.password.orEmpty())}@${formatHostForUri(node.server)}:${node.port}$q#$nameEsc"
            }

            NodeProtocol.WIREGUARD -> {
                val wg = node.wireGuard ?: return null
                val q = buildQuery(
                    linkedMapOf(
                        "publickey" to wg.peerPublicKey,
                        "presharedkey" to wg.preSharedKey,
                        "address" to wg.localAddresses.joinToString(","),
                        "mtu" to wg.mtu.toString(),
                        "reserved" to wg.reserved?.takeIf { it.isNotEmpty() }?.joinToString(",")
                    )
                )
                "wireguard://${escape(wg.privateKey.orEmpty())}@${formatHostForUri(node.server)}:${node.port}$q#$nameEsc"
            }

            NodeProtocol.SOCKS5 -> {
                val auth = if (!node.username.isNullOrEmpty()) {
                    "${escape(node.username)}:${escape(node.password.orEmpty())}@"
                } else ""
                "socks5://$auth${formatHostForUri(node.server)}:${node.port}#$nameEsc"
            }

            NodeProtocol.HTTP -> {
                val scheme = if (node.tls.enabled) "https" else "http"
                val auth = if (!node.username.isNullOrEmpty()) {
                    "${escape(node.username)}:${escape(node.password.orEmpty())}@"
                } else ""
                "$scheme://$auth${formatHostForUri(node.server)}:${node.port}#$nameEsc"
            }
        }
    }

    private fun applyTransportAndTls(
        node: NodeProfile,
        query: Map<String, String>,
        defaultTls: Boolean
    ): NodeProfile {
        val net = (query["type"] ?: "tcp").lowercase()
        val mappedNet = when (net) {
            "ws", "websocket" -> "ws"
            "grpc" -> "grpc"
            "httpupgrade" -> "httpupgrade"
            "h2", "http" -> "http"
            else -> "tcp"
        }

        val sec = (query["security"] ?: "").lowercase()
        val isReality = sec == "reality" || !query["pbk"].isNullOrBlank()
        val isTls = defaultTls || sec in setOf("tls", "reality", "xtls") || isReality
        val sni = nullIfEmpty(query["sni"]) ?: nullIfEmpty(query["peer"]) ?: if (isTls) node.server else null

        return node.copy(
            transport = node.transport.copy(
                network = mappedNet,
                host = nullIfEmpty(query["host"]),
                path = nullIfEmpty(query["path"]),
                serviceName = nullIfEmpty(query["serviceName"]) ?: nullIfEmpty(query["servicename"])
            ),
            tls = node.tls.copy(
                enabled = isTls,
                realityEnabled = isReality,
                realityPublicKey = nullIfEmpty(query["pbk"]),
                realityShortId = nullIfEmpty(query["sid"]),
                serverName = sni,
                fingerprint = nullIfEmpty(query["fp"]),
                alpn = splitCsv(query["alpn"]),
                insecure = parseInsecureFlag(query, sni ?: node.server, defaultTrueForRawIp = false)
            )
        )
    }

    private fun parseInsecureFlag(query: Map<String, String>, serverOrSni: String?, defaultTrueForRawIp: Boolean): Boolean {
        val keys = listOf("insecure", "allowInsecure", "allow_insecure", "skip-cert-verify", "skip_cert_verify")
        for (k in keys) {
            val v = query[k]
            if (!v.isNullOrBlank()) return isTruthy(v)
        }
        return defaultTrueForRawIp && !serverOrSni.isNullOrBlank() && isIpAddressLiteral(serverOrSni)
    }

    internal fun isIpAddressLiteral(host: String): Boolean {
        val clean = host.trim().trimStart('[').trimEnd(']')
        if (clean.isEmpty()) return false
        val ipv4 = Regex("^\\d{1,3}(\\.\\d{1,3}){3}$")
        if (ipv4.matches(clean)) {
            return clean.split('.').all { it.toIntOrNull() in 0..255 }
        }
        if (clean.contains(':')) {
            return runCatching { InetAddress.getByName(clean) }.isSuccess
        }
        return false
    }

    private data class UriParts(
        val userInfo: String,
        val host: String,
        val port: Int,
        val query: Map<String, String>,
        val fragment: String
    )

    private fun splitUri(raw: String): UriParts {
        val schemeEnd = raw.indexOf("://")
        val rest = raw.substring(schemeEnd + 3)

        val hashIdx = rest.indexOf('#')
        val fragment = if (hashIdx >= 0) unescape(rest.substring(hashIdx + 1)) else ""
        val withoutFrag = if (hashIdx >= 0) rest.substring(0, hashIdx) else rest

        val qIdx = withoutFrag.indexOf('?')
        val queryStr = if (qIdx >= 0) withoutFrag.substring(qIdx + 1) else ""
        var authority = if (qIdx >= 0) withoutFrag.substring(0, qIdx) else withoutFrag

        val slashIdx = authority.indexOf('/')
        if (slashIdx >= 0) {
            authority = authority.substring(0, slashIdx)
        }

        var userInfo = ""
        var hostPort = authority
        val atIdx = authority.lastIndexOf('@')
        if (atIdx >= 0) {
            userInfo = authority.substring(0, atIdx)
            hostPort = authority.substring(atIdx + 1)
        }

        val (host, port) = parseHostPort(hostPort)
        val query = parseQueryString(queryStr)
        return UriParts(userInfo, host, port, query, fragment)
    }

    private fun parseHostPort(hostPortRaw: String): Pair<String, Int> {
        val hostPort = hostPortRaw.trim()
        val host: String
        val portStr: String

        if (hostPort.startsWith('[')) {
            val closeBracket = hostPort.indexOf(']')
            if (closeBracket < 0) throw IllegalArgumentException("IPv6 地址缺少 ]")
            host = hostPort.substring(1, closeBracket)
            val after = hostPort.substring(closeBracket + 1)
            portStr = if (after.startsWith(':')) after.substring(1) else ""
        } else {
            val lastColon = hostPort.lastIndexOf(':')
            if (lastColon <= 0) throw IllegalArgumentException("端口缺失: $hostPort")
            host = hostPort.substring(0, lastColon)
            portStr = hostPort.substring(lastColon + 1)
        }

        val port = portStr.toIntOrNull()
        if (port == null || port !in 1..65535) {
            throw IllegalArgumentException("端口无效: $portStr")
        }
        return host to port
    }

    private fun parseQueryString(queryStr: String): Map<String, String> {
        if (queryStr.isBlank()) return emptyMap()
        val map = linkedMapOf<String, String>()
        for (pair in queryStr.split('&')) {
            if (pair.isEmpty()) continue
            val eq = pair.indexOf('=')
            if (eq > 0) {
                val k = unescape(pair.substring(0, eq))
                val v = unescape(pair.substring(eq + 1))
                map[k] = v
            } else if (eq < 0) {
                map[unescape(pair)] = ""
            }
        }
        return map
    }

    private fun parseUserPass(userInfo: String, allowBase64: Boolean): Pair<String?, String?> {
        if (userInfo.isBlank()) return null to null
        var raw = userInfo
        if (allowBase64 && !raw.contains(':') && !raw.contains('%')) {
            raw = runCatching { decodeBase64Flexible(raw) }.getOrElse { raw }
        } else {
            raw = unescape(raw)
        }
        val colon = raw.indexOf(':')
        return if (colon < 0) raw to null else raw.substring(0, colon) to raw.substring(colon + 1)
    }

    fun decodeBase64Flexible(input: String): String {
        var s = input.trim().replace('-', '+').replace('_', '/').replace("\r", "").replace("\n", "")
        when (s.length % 4) {
            2 -> s += "=="
            3 -> s += "="
        }
        val bytes = Base64.decode(s)
        return String(bytes, Charsets.UTF_8)
    }

    private fun formatHostForUri(host: String): String =
        if (host.contains(':') && !host.startsWith('[')) "[$host]" else host

    private fun buildQuery(pairs: Map<String, String?>): String {
        val items = pairs.entries
            .filter { !it.value.isNullOrBlank() }
            .map { "${escape(it.key)}=${escape(it.value!!)}" }
        return if (items.isEmpty()) "" else "?" + items.joinToString("&")
    }

    private fun escape(value: String): String =
        URLEncoder.encode(value, "UTF-8").replace("+", "%20")

    private fun unescape(value: String): String =
        runCatching { URLDecoder.decode(value.replace("+", "%2B"), "UTF-8") }.getOrDefault(value)

    private fun nullIfEmpty(value: String?): String? = value?.trim()?.takeIf { it.isNotEmpty() }

    private fun isTruthy(value: String?): Boolean =
        value != null && (value == "1" || value.equals("true", ignoreCase = true) || value.equals("yes", ignoreCase = true))

    private fun splitCsv(value: String?): List<String>? {
        if (value.isNullOrBlank()) return null
        return value.split(',').map { it.trim() }.filter { it.isNotEmpty() }.takeIf { it.isNotEmpty() }
    }

    private fun parseMbps(value: String?): Int? {
        if (value.isNullOrBlank()) return null
        val digits = value.takeWhile { it.isDigit() }
        return digits.toIntOrNull()?.takeIf { it > 0 }
    }

    private fun getJsonString(obj: JsonObject, prop: String): String? {
        val el = obj[prop] ?: return null
        val prim = el as? JsonPrimitive ?: return null
        return if (prim.isString) prim.content else prim.content
    }

    private fun getJsonInt(obj: JsonObject, prop: String): Int {
        val el = obj[prop] ?: return 0
        val prim = el as? JsonPrimitive ?: return 0
        return prim.intOrNull ?: prim.content.toIntOrNull() ?: 0
    }

    private fun getJsonBool(obj: JsonObject, prop: String): Boolean {
        val el = obj[prop] ?: return false
        val prim = el as? JsonPrimitive ?: return false
        return prim.booleanOrNull ?: isTruthy(prim.content)
    }
}
