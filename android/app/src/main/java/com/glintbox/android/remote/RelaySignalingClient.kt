package com.glintbox.android.remote

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.io.EOFException
import java.io.InputStream
import java.io.OutputStream
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec
import javax.net.ssl.SSLSocket
import javax.net.ssl.SSLSocketFactory

data class RelayEndpoint(
    val host: String,
    val port: Int,
    val useTls: Boolean
)

@Serializable
data class RelayHelloWire(
    val type: String = "",
    val version: Int = 1,
    val nonce: String = "",
    val observedIp: String = "",
    val udpPort: Int = 0
)

@Serializable
data class RelayQueryHostsWire(
    val type: String = "query_hosts",
    val clientId: String,
    val hostIds: List<String>,
    val authMac: String
)

@Serializable
data class RelayHostsStatusWire(
    val type: String = "",
    val ok: Boolean = false,
    val serverVersion: String = "",
    val observedIp: String = "",
    val message: String? = null,
    val hosts: List<RelayHostPresence> = emptyList(),
    val udpPort: Int = 0
)

@Serializable
data class RelayRequestConnectWire(
    val type: String = "request_connect",
    val clientId: String,
    val clientName: String,
    val targetHostId: String,
    val clientUdpEndpoint: String? = null,
    val clientLanUdpEndpoints: List<String> = emptyList(),
    val authMac: String
)

@Serializable
data class RelayConnectReadyWire(
    val type: String = "",
    val ok: Boolean = false,
    val message: String = "",
    val sessionId: String? = null,
    val bindToken: String? = null,
    val hostListenPort: Int = 19789,
    val hostLanIps: List<String> = emptyList(),
    val hostPublicIpv6s: List<String> = emptyList(),
    val hostObservedIp: String? = null,
    val hostUdpEndpoint: String? = null,
    val hostLanUdpEndpoints: List<String> = emptyList(),
    val punchCookie: String? = null,
    val p2pEnabled: Boolean = false
)

@Serializable
data class RelayBindTunnelWire(
    val type: String = "bind_tunnel",
    val sessionId: String,
    val role: String,
    val bindToken: String,
    val authMac: String
)

@Serializable
data class RelayBoundWire(
    val type: String = "",
    val ok: Boolean = false,
    val sessionId: String = "",
    val message: String? = null
)

@Serializable
private data class RelayUdpProbeWire(
    val nonce: String = "",
    val ip: String = "",
    val port: Int = 0
)

object RelaySignalingClient {
    const val DEFAULT_PORT = 19790
    const val MAX_CONTROL_FRAME_BYTES = 65_536
    private const val UDP_PROBE_PREFIX = "GLINTBOX_UDP_PROBE_V1|"
    private const val BASE64_CHARS = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"

    private val wireJson = Json {
        ignoreUnknownKeys = true
        encodeDefaults = true
    }

    /**
     * Pure Kotlin RFC-4648 standard Base64 encoder that works identically on API 24+ and JVM unit tests.
     */
    fun encodeBase64Std(bytes: ByteArray): String {
        if (bytes.isEmpty()) return ""
        val sb = StringBuilder(((bytes.size + 2) / 3) * 4)
        var i = 0
        while (i < bytes.size) {
            val b0 = bytes[i].toInt() and 0xFF
            val hasB1 = i + 1 < bytes.size
            val hasB2 = i + 2 < bytes.size
            val b1 = if (hasB1) bytes[i + 1].toInt() and 0xFF else 0
            val b2 = if (hasB2) bytes[i + 2].toInt() and 0xFF else 0

            val triple = (b0 shl 16) or (b1 shl 8) or b2
            sb.append(BASE64_CHARS[(triple ushr 18) and 0x3F])
            sb.append(BASE64_CHARS[(triple ushr 12) and 0x3F])
            sb.append(if (hasB1) BASE64_CHARS[(triple ushr 6) and 0x3F] else '=')
            sb.append(if (hasB2) BASE64_CHARS[triple and 0x3F] else '=')
            i += 3
        }
        return sb.toString()
    }

    fun computeAuthMacBase64(accessToken: String, nonce: String, msgType: String, subjectId: String): String {
        val payload = "glintbox-relay-v1|$nonce|$msgType|$subjectId".toByteArray(StandardCharsets.UTF_8)
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(accessToken.toByteArray(StandardCharsets.UTF_8), "HmacSHA256"))
        return encodeBase64Std(mac.doFinal(payload))
    }

    fun parseHostPort(raw: String): RelayEndpoint? {
        var trimmed = raw.trim()
        if (trimmed.isEmpty()) return null

        var useTls = false
        if (trimmed.startsWith("tls://", ignoreCase = true)) {
            useTls = true
            trimmed = trimmed.substring(6).trim()
        } else if (trimmed.startsWith("tcp://", ignoreCase = true)) {
            trimmed = trimmed.substring(6).trim()
        }

        val slash = trimmed.indexOf('/')
        if (slash >= 0) {
            trimmed = trimmed.substring(0, slash).trim()
        }
        if (trimmed.isEmpty()) return null

        if (trimmed.startsWith('[')) {
            val close = trimmed.indexOf(']')
            if (close <= 1) return null
            val host = trimmed.substring(1, close).trim()
            if (host.isEmpty()) return null
            val rest = trimmed.substring(close + 1)
            val port = when {
                rest.isEmpty() -> if (useTls) 443 else DEFAULT_PORT
                rest.startsWith(':') -> rest.substring(1).toIntOrNull()?.takeIf { it in 1..65535 } ?: return null
                else -> return null
            }
            return RelayEndpoint(host, port, useTls)
        }

        val firstColon = trimmed.indexOf(':')
        val lastColon = trimmed.lastIndexOf(':')
        if (firstColon > 0 && firstColon == lastColon) {
            val host = trimmed.substring(0, firstColon).trim()
            val port = trimmed.substring(firstColon + 1).trim().toIntOrNull()?.takeIf { it in 1..65535 } ?: return null
            if (host.isEmpty()) return null
            return RelayEndpoint(host, port, useTls)
        }

        // Unbracketed bare IPv6 (multiple colons) or bare hostname/IPv4
        val defaultPort = if (useTls) 443 else DEFAULT_PORT
        return RelayEndpoint(trimmed, defaultPort, useTls)
    }

    fun writeFrameBytes(output: OutputStream, payload: ByteArray) {
        require(payload.isNotEmpty() && payload.size <= MAX_CONTROL_FRAME_BYTES) {
            "Invalid relay control frame length: ${payload.size}"
        }
        val packet = ByteArray(4 + payload.size)
        ByteBuffer.wrap(packet, 0, 4).order(ByteOrder.BIG_ENDIAN).putInt(payload.size)
        System.arraycopy(payload, 0, packet, 4, payload.size)
        output.write(packet)
        output.flush()
    }

    fun readFrameBytes(input: InputStream): ByteArray? {
        val lenBuf = ByteArray(4)
        if (!readExactOrEof(input, lenBuf)) return null
        val len = ByteBuffer.wrap(lenBuf).order(ByteOrder.BIG_ENDIAN).int
        if (len <= 0 || len > MAX_CONTROL_FRAME_BYTES) {
            throw IllegalStateException("Invalid relay frame length: $len")
        }
        val payload = ByteArray(len)
        if (!readExactOrEof(input, payload)) {
            throw EOFException("Unexpected EOF reading relay payload")
        }
        return payload
    }

    private fun readExactOrEof(input: InputStream, buf: ByteArray): Boolean {
        var offset = 0
        while (offset < buf.size) {
            val n = input.read(buf, offset, buf.size - offset)
            if (n <= 0) {
                if (offset == 0) return false
                throw EOFException("Unexpected EOF during relay frame read")
            }
            offset += n
        }
        return true
    }

    private fun connectAndReadHello(endpoint: RelayEndpoint, timeoutMs: Int): Pair<Socket, RelayHelloWire> {
        val raw = Socket()
        var active: Socket = raw
        try {
            raw.tcpNoDelay = true
            raw.soTimeout = timeoutMs
            raw.connect(InetSocketAddress(endpoint.host, endpoint.port), timeoutMs)
            if (endpoint.useTls) {
                val sslFactory = SSLSocketFactory.getDefault() as SSLSocketFactory
                val ssl = sslFactory.createSocket(raw, endpoint.host, endpoint.port, true) as SSLSocket
                ssl.useClientMode = true
                ssl.soTimeout = timeoutMs
                ssl.startHandshake()
                active = ssl
            }

            val helloBytes = readFrameBytes(active.inputStream)
                ?: throw EOFException("中继服务器在发送欢迎包前关闭了连接")
            val hello = wireJson.decodeFromString(
                RelayHelloWire.serializer(),
                helloBytes.toString(StandardCharsets.UTF_8)
            )
            require(hello.type == "hello" && hello.nonce.isNotBlank()) {
                "中继服务器返回了无效握手"
            }
            return active to hello
        } catch (t: Throwable) {
            runCatching { active.close() }
            if (active !== raw) runCatching { raw.close() }
            throw t
        }
    }

    fun queryHosts(
        serverAddress: String,
        accessToken: String,
        clientId: String,
        hostIds: List<String>,
        timeoutMs: Int = 5_000
    ): RelayHostsStatusWire {
        val endpoint = parseHostPort(serverAddress)
            ?: throw IllegalArgumentException("中继服务器地址格式无效")
        val (sock, hello) = connectAndReadHello(endpoint, timeoutMs)
        sock.use { s ->
            val req = RelayQueryHostsWire(
                clientId = clientId,
                hostIds = hostIds,
                authMac = computeAuthMacBase64(accessToken, hello.nonce, "query_hosts", clientId)
            )
            val reqBytes = wireJson.encodeToString(RelayQueryHostsWire.serializer(), req)
                .toByteArray(StandardCharsets.UTF_8)
            writeFrameBytes(s.outputStream, reqBytes)

            val respBytes = readFrameBytes(s.inputStream)
                ?: throw EOFException("中继服务器未返回在线状态")
            val decoded = wireJson.decodeFromString(
                RelayHostsStatusWire.serializer(),
                respBytes.toString(StandardCharsets.UTF_8)
            )
            return if (decoded.udpPort <= 0 && hello.udpPort > 0) {
                decoded.copy(udpPort = hello.udpPort)
            } else {
                decoded
            }
        }
    }

    fun requestConnect(
        serverAddress: String,
        accessToken: String,
        clientId: String,
        clientName: String,
        targetHostId: String,
        clientUdpEndpoint: String? = null,
        clientLanUdpEndpoints: List<String> = emptyList(),
        timeoutMs: Int = 7_000
    ): RelayConnectReadyWire {
        val endpoint = parseHostPort(serverAddress)
            ?: throw IllegalArgumentException("中继服务器地址格式无效")
        val (sock, hello) = connectAndReadHello(endpoint, timeoutMs)
        sock.use { s ->
            val req = RelayRequestConnectWire(
                clientId = clientId,
                clientName = clientName,
                targetHostId = targetHostId,
                clientUdpEndpoint = clientUdpEndpoint?.trim()?.takeIf { it.isNotEmpty() },
                clientLanUdpEndpoints = clientLanUdpEndpoints,
                authMac = computeAuthMacBase64(accessToken, hello.nonce, "request_connect", targetHostId)
            )
            val reqBytes = wireJson.encodeToString(RelayRequestConnectWire.serializer(), req)
                .toByteArray(StandardCharsets.UTF_8)
            writeFrameBytes(s.outputStream, reqBytes)

            val respBytes = readFrameBytes(s.inputStream)
                ?: throw EOFException("中继服务器未返回建链响应")
            return wireJson.decodeFromString(
                RelayConnectReadyWire.serializer(),
                respBytes.toString(StandardCharsets.UTF_8)
            )
        }
    }

    /**
     * Binds a dedicated TCP socket to a pending relay session with ZERO over-read,
     * leaving the socket positioned cleanly at byte 0 of the peer's E2E TLS handshake.
     */
    fun bindDataTunnel(
        serverAddress: String,
        accessToken: String,
        sessionId: String,
        role: String,
        bindToken: String,
        bindTimeoutMs: Int = 12_000
    ): Socket {
        val endpoint = parseHostPort(serverAddress)
            ?: throw IllegalArgumentException("中继服务器地址格式无效")
        val (sock, hello) = connectAndReadHello(endpoint, bindTimeoutMs)
        try {
            val req = RelayBindTunnelWire(
                sessionId = sessionId,
                role = role,
                bindToken = bindToken,
                authMac = computeAuthMacBase64(accessToken, hello.nonce, "bind_tunnel", sessionId)
            )
            val reqBytes = wireJson.encodeToString(RelayBindTunnelWire.serializer(), req)
                .toByteArray(StandardCharsets.UTF_8)
            writeFrameBytes(sock.outputStream, reqBytes)

            val boundBytes = readFrameBytes(sock.inputStream)
                ?: throw EOFException("等待主机加入中继隧道时连接关闭")
            val bound = wireJson.decodeFromString(
                RelayBoundWire.serializer(),
                boundBytes.toString(StandardCharsets.UTF_8)
            )
            if (bound.type != "bound" || !bound.ok) {
                throw IllegalStateException(bound.message?.ifBlank { null } ?: "中继隧道绑定失败")
            }
            return sock
        } catch (t: Throwable) {
            runCatching { sock.close() }
            throw t
        }
    }

    fun probeUdpEndpoint(serverAddress: String, udpPortOverride: Int = 0): String? = runCatching {
        DatagramSocket().use { udp ->
            probeUdpOnSocket(udp, serverAddress, udpPortOverride)
        }
    }.getOrNull()

    fun collectLocalUdpEndpoints(udp: DatagramSocket): List<String> = runCatching {
        val port = udp.localPort
        if (port <= 0) return emptyList()
        val result = linkedSetOf<String>()
        val ifaces = java.net.NetworkInterface.getNetworkInterfaces() ?: return emptyList()
        while (ifaces.hasMoreElements()) {
            val ni = ifaces.nextElement()
            if (!ni.isUp || ni.isLoopback || ni.isVirtual) continue
            val nameLower = "${ni.name} ${ni.displayName}".lowercase()
            if (nameLower.contains("tun") || nameLower.contains("ppp") || nameLower.contains("dummy")) continue
            val addrs = ni.inetAddresses
            while (addrs.hasMoreElements()) {
                val addr = addrs.nextElement()
                if (addr is java.net.Inet4Address && !addr.isLoopbackAddress && !addr.isLinkLocalAddress) {
                    val ip = addr.hostAddress ?: continue
                    result.add("$ip:$port")
                    if (result.size >= 6) return result.toList()
                }
            }
        }
        result.toList()
    }.getOrDefault(emptyList())

    fun probeUdpOnSocket(
        udp: DatagramSocket,
        serverAddress: String,
        udpPortOverride: Int = 0
    ): String? = runCatching {
        val endpoint = parseHostPort(serverAddress) ?: return null
        val port = if (udpPortOverride > 0) udpPortOverride else endpoint.port
        val nonce = (System.nanoTime() and 0xFFFFFFFFFFFFL).toString(16)
        val probeBytes = "$UDP_PROBE_PREFIX$nonce".toByteArray(StandardCharsets.UTF_8)
        val prevTimeout = udp.soTimeout
        try {
            udp.soTimeout = 1800
            val addrs = InetAddress.getAllByName(endpoint.host)
            val chosen = addrs.firstOrNull { it is java.net.Inet4Address } ?: addrs.first()
            udp.send(DatagramPacket(probeBytes, probeBytes.size, chosen, port))
            val recvBuf = ByteArray(512)
            val deadlineMs = System.currentTimeMillis() + 1800L
            while (System.currentTimeMillis() < deadlineMs) {
                val rem = (deadlineMs - System.currentTimeMillis()).toInt().coerceAtLeast(1)
                udp.soTimeout = rem
                val pkt = DatagramPacket(recvBuf, recvBuf.size)
                udp.receive(pkt)
                val jsonText = String(pkt.data, pkt.offset, pkt.length, StandardCharsets.UTF_8)
                val resp = runCatching { wireJson.decodeFromString(RelayUdpProbeWire.serializer(), jsonText) }.getOrNull()
                    ?: continue
                if (resp.nonce == nonce && resp.ip.isNotBlank() && resp.port > 0) {
                    return "${resp.ip}:${resp.port}"
                }
            }
            null
        } finally {
            runCatching { udp.soTimeout = prevTimeout }
        }
    }.getOrNull()
}
