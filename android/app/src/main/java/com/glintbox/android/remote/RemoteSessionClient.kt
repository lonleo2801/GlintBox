package com.glintbox.android.remote

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.util.Base64
import android.view.Surface
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.io.Closeable
import java.io.InputStream
import java.io.OutputStream
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.charset.StandardCharsets
import java.security.SecureRandom
import java.security.cert.CertificateException
import java.security.cert.X509Certificate
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager

enum class RemoteConnectionState {
    IDLE,
    CONNECTING,
    CONNECTED,
    ERROR
}

data class RemoteSessionUiState(
    val state: RemoteConnectionState = RemoteConnectionState.IDLE,
    val hostId: String = "",
    val hostName: String = "",
    val connectedIp: String = "",
    val transportPath: String = "",
    val isRelayed: Boolean = false,
    val port: Int = 19789,
    val controlGranted: Boolean = true,
    val privacyCurtainActive: Boolean = false,
    val audioMuted: Boolean = false,
    val audioAvailable: Boolean = true,
    val clipboardEnabled: Boolean = true,
    val desktopLockedOrSecure: Boolean = false,
    val notice: String? = null,
    val errorMessage: String? = null,
    val videoWidth: Int = 1280,
    val videoHeight: Int = 720,
    val preferredMaxWidth: Int = 1280,
    val preferredFps: Int = 30,
    val fps: Int = 0,
    val rttMs: Long = 0,
    val targets: List<DisplayTargetInfo> = emptyList(),
    val activeTargetId: String? = null,
    val activeTargetTitle: String? = null,
    val textInputFocusSeq: Long = 0L
)

class RemoteSessionClient(
    context: Context,
    private val keyStore: RemoteKeyStore,
    private val trustStore: RemoteTrustStore
) {
    private val appContext = context.applicationContext
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val clipboardManager = appContext.getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager

    private val _uiState = MutableStateFlow(RemoteSessionUiState())
    val uiState: StateFlow<RemoteSessionUiState> = _uiState.asStateFlow()

    private val videoDecoder = H264SurfaceDecoder { requestKeyframe() }
    private val audioPlayer = AacAudioPlayer()

    private val framesInWindow = AtomicInteger(0)
    private val textSeq = AtomicLong(1L)

    @Volatile
    private var activeJob: Job? = null

    @Volatile
    private var writeChannel: Channel<RemoteFrame>? = null

    @Volatile
    private var activeSocket: SSLSocket? = null

    @Volatile
    private var activeExtraResource: Closeable? = null

    @Volatile
    private var clipboardListenerRegistered = false

    @Volatile
    private var lastRemoteClipboardSha: String? = null

    @Volatile
    private var lastSentClipboardSha: String? = null

    @Volatile
    private var lastAutoLanUpgradeMs: Long = 0L

    private val clipboardListener = ClipboardManager.OnPrimaryClipChangedListener {
        val clip = clipboardManager?.primaryClip ?: return@OnPrimaryClipChangedListener
        if (clip.itemCount <= 0) return@OnPrimaryClipChangedListener
        val text = clip.getItemAt(0).coerceToText(appContext)?.toString().orEmpty()
        handleLocalClipboardTextChanged(text)
    }

    fun connectWithPairingOffer(offer: RemotePairingOffer) {
        startConnection(
            hostId = offer.hostId,
            hostName = offer.hostName,
            expectedFp = offer.certFingerprintSha256,
            candidateIps = offer.lanIps,
            candidateIpv6s = emptyList(),
            port = offer.port,
            pairingToken = offer.token,
            overrideRelayServer = offer.relayServer,
            overrideRelayToken = offer.relayToken
        )
    }

    fun connectToPairedHost(host: PairedHostRecord, preferredIps: List<String> = emptyList()) {
        val mergedIps = (preferredIps + host.lanIps).filter { it.isNotBlank() }.distinct()
        startConnection(
            hostId = host.hostId,
            hostName = host.hostName,
            expectedFp = host.certFingerprintSha256,
            candidateIps = mergedIps,
            candidateIpv6s = host.publicIpv6s,
            port = host.port,
            pairingToken = null,
            overrideRelayServer = host.relayServer,
            overrideRelayToken = host.relayToken
        )
    }

    private fun startConnection(
        hostId: String,
        hostName: String,
        expectedFp: String,
        candidateIps: List<String>,
        candidateIpv6s: List<String>,
        port: Int,
        pairingToken: String?,
        overrideRelayServer: String?,
        overrideRelayToken: String?
    ) {
        disconnectInternal(sendBye = false)

        val globalRelay = trustStore.getRelaySettings()
        val effectiveRelayServer = overrideRelayServer?.trim()?.takeIf { it.isNotEmpty() }
            ?: globalRelay.serverAddress.trim().takeIf { globalRelay.enabled && it.isNotEmpty() }
        val effectiveRelayToken = overrideRelayToken?.trim()?.takeIf { it.isNotEmpty() }
            ?: globalRelay.accessToken.trim().takeIf { globalRelay.enabled && it.isNotEmpty() }
        val hasRelay = effectiveRelayServer != null && effectiveRelayToken != null

        if (candidateIps.isEmpty() && candidateIpv6s.isEmpty() && !hasRelay) {
            _uiState.value = RemoteSessionUiState(
                state = RemoteConnectionState.ERROR,
                hostId = hostId,
                hostName = hostName,
                errorMessage = "未找到电脑局域网 IP 地址，且未启用跨网中继；请刷新列表、修改直连 IP 或配置中继服务器"
            )
            return
        }

        val initialTarget = candidateIps.firstOrNull()?.let { "$it:$port" } ?: (effectiveRelayServer ?: "中继网络")
        _uiState.value = RemoteSessionUiState(
            state = RemoteConnectionState.CONNECTING,
            hostId = hostId,
            hostName = hostName,
            port = port,
            notice = "正在连接 $initialTarget ..."
        )

        activeJob = scope.launch {
            runSessionLoop(
                hostId = hostId,
                hostName = hostName,
                expectedFp = expectedFp,
                candidateIps = candidateIps,
                candidateIpv6s = candidateIpv6s,
                port = port,
                pairingToken = pairingToken,
                relayServer = effectiveRelayServer,
                relayToken = effectiveRelayToken,
                globalRelay = globalRelay
            )
        }
    }

    private data class EstablishedTlsTransport(
        val sslSocket: SSLSocket,
        val serverCert: X509Certificate,
        val connectedIp: String,
        val transportPath: String,
        val isRelayed: Boolean,
        val isWanP2p: Boolean = false,
        val effectivePort: Int,
        val discoveredLanIps: List<String>,
        val discoveredIpv6s: List<String>,
        val extraResource: Closeable? = null
    )

    private suspend fun tryRaceDirectTls(
        addresses: List<String>,
        port: Int,
        sslCtx: SSLContext,
        certCaptureLock: Any,
        lastVerifiedCertRef: Array<X509Certificate?>,
        labelPrefix: String,
        timeoutMs: Int
    ): EstablishedTlsTransport? {
        val uniqueAddrs = addresses.map { it.trim() }.filter { it.isNotEmpty() }.distinct()
        if (uniqueAddrs.isEmpty()) return null

        return coroutineScope {
            val winnerClaimed = AtomicBoolean(false)
            val resultDeferred = CompletableDeferred<EstablishedTlsTransport?>()
            val pendingCount = AtomicInteger(uniqueAddrs.size)
            val openSocketsLock = Any()
            val openSockets = mutableListOf<Socket>()

            val jobs = uniqueAddrs.map { ip ->
                launch(Dispatchers.IO) {
                    var raw: Socket? = null
                    var ssl: SSLSocket? = null
                    try {
                        val r = Socket()
                        raw = r
                        synchronized(openSocketsLock) { openSockets.add(r) }
                        r.tcpNoDelay = true
                        runCatching {
                            r.receiveBufferSize = 256 * 1024
                            r.sendBufferSize = 256 * 1024
                        }
                        r.connect(InetSocketAddress(ip, port), timeoutMs)
                        val wrapped = sslCtx.socketFactory.createSocket(r, ip, port, true) as SSLSocket
                        ssl = wrapped
                        synchronized(openSocketsLock) { openSockets.add(wrapped) }
                        wrapped.useClientMode = true
                        wrapped.soTimeout = 15_000
                        wrapped.startHandshake()

                        val cert = synchronized(certCaptureLock) { lastVerifiedCertRef[0] }
                            ?: wrapped.session.peerCertificates.firstOrNull() as? X509Certificate
                            ?: throw CertificateException("未获取到主机证书")

                        if (winnerClaimed.compareAndSet(false, true)) {
                            synchronized(openSocketsLock) {
                                openSockets.remove(r)
                                openSockets.remove(wrapped)
                            }
                            resultDeferred.complete(
                                EstablishedTlsTransport(
                                    sslSocket = wrapped,
                                    serverCert = cert,
                                    connectedIp = ip,
                                    transportPath = "$labelPrefix ($ip)",
                                    isRelayed = false,
                                    effectivePort = port,
                                    discoveredLanIps = emptyList(),
                                    discoveredIpv6s = emptyList()
                                )
                            )
                        } else {
                            runCatching { wrapped.close() }
                            runCatching { r.close() }
                        }
                    } catch (_: Throwable) {
                        runCatching { ssl?.close() }
                        runCatching { raw?.close() }
                    } finally {
                        if (pendingCount.decrementAndGet() == 0 && winnerClaimed.compareAndSet(false, true)) {
                            resultDeferred.complete(null)
                        }
                    }
                }
            }

            val winner = resultDeferred.await()
            jobs.forEach { it.cancel() }
            synchronized(openSocketsLock) {
                openSockets.forEach { sock -> runCatching { sock.close() } }
                openSockets.clear()
            }
            winner
        }
    }

    private suspend fun establishTlsTransport(
        hostId: String,
        candidateIps: List<String>,
        candidateIpv6s: List<String>,
        port: Int,
        expectedFp: String,
        relayServer: String?,
        relayToken: String?,
        globalRelay: RelaySettings
    ): EstablishedTlsTransport {
        val certCaptureLock = Any()
        val lastVerifiedCertRef = arrayOfNulls<X509Certificate>(1)
        val trustManager = object : X509TrustManager {
            override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {}
            override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {
                val cert = chain?.firstOrNull() ?: throw CertificateException("服务器未提供证书")
                val actualFp = keyStore.certSha256Hex(cert)
                if (!actualFp.equals(expectedFp, ignoreCase = true)) {
                    throw CertificateException("主机证书指纹不匹配")
                }
                synchronized(certCaptureLock) {
                    lastVerifiedCertRef[0] = cert
                }
            }
            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
        }

        val sslCtx = SSLContext.getInstance("TLS")
        sslCtx.init(null, arrayOf<TrustManager>(trustManager), SecureRandom())

        val hasRelay = !relayServer.isNullOrBlank() && !relayToken.isNullOrBlank()
        var discoveredLanIps = candidateIps
        var discoveredIpv6s = candidateIpv6s
        var effectivePort = port
        var discoveredServerUdpPort = 0

        // Tier 1: Fast parallel LAN IPv4 direct race
        if (candidateIps.isNotEmpty()) {
            _uiState.value = _uiState.value.copy(notice = "正在尝试局域网直连 (${candidateIps.first()})...")
            val lanWinner = tryRaceDirectTls(
                addresses = candidateIps,
                port = effectivePort,
                sslCtx = sslCtx,
                certCaptureLock = certCaptureLock,
                lastVerifiedCertRef = lastVerifiedCertRef,
                labelPrefix = "局域网直连",
                timeoutMs = if (hasRelay) 2200 else 3500
            )
            if (lanWinner != null) {
                return lanWinner
            }
        }

        // Tier 2: Signaling lookup + fresh LAN + Public IPv6 direct
        if (hasRelay) {
            _uiState.value = _uiState.value.copy(notice = "局域网未通，正在通过中继信令探测主机状态...")
            val statusResp = RelaySignalingClient.queryHosts(
                serverAddress = relayServer!!,
                accessToken = relayToken!!,
                clientId = keyStore.deviceId,
                hostIds = listOf(hostId)
            )
            if (!statusResp.ok) {
                throw IllegalStateException(statusResp.message?.ifBlank { null } ?: "中继信令认证失败")
            }

            val presence = statusResp.hosts.firstOrNull { it.hostId.equals(hostId, ignoreCase = true) }
            if (presence == null || !presence.online) {
                throw IllegalStateException("目标电脑局域网不可达，且当前未在线连接到中继服务器")
            }

            if (presence.listenPort in 1..65535) {
                effectivePort = presence.listenPort
            }
            if (statusResp.udpPort > 0) {
                discoveredServerUdpPort = statusResp.udpPort
            }

            val freshLan = presence.lanIps.filterNot { candidateIps.contains(it) }
            discoveredLanIps = (presence.lanIps + discoveredLanIps).filter { it.isNotBlank() }.distinct()
            discoveredIpv6s = (presence.publicIpv6s + discoveredIpv6s).filter { it.isNotBlank() }.distinct()

            if (freshLan.isNotEmpty()) {
                _uiState.value = _uiState.value.copy(notice = "发现主机新内网地址，正在尝试直连 (${freshLan.first()})...")
                val freshWinner = tryRaceDirectTls(
                    addresses = freshLan,
                    port = effectivePort,
                    sslCtx = sslCtx,
                    certCaptureLock = certCaptureLock,
                    lastVerifiedCertRef = lastVerifiedCertRef,
                    labelPrefix = "局域网直连",
                    timeoutMs = 1200
                )
                if (freshWinner != null) {
                    return freshWinner.copy(discoveredLanIps = discoveredLanIps, discoveredIpv6s = discoveredIpv6s)
                }
            }
        }

        if (globalRelay.allowWanDirectIpv6 && discoveredIpv6s.isNotEmpty()) {
            _uiState.value = _uiState.value.copy(notice = "正在尝试公网 IPv6 直连（免中继流量）...")
            val v6Winner = tryRaceDirectTls(
                addresses = discoveredIpv6s,
                port = effectivePort,
                sslCtx = sslCtx,
                certCaptureLock = certCaptureLock,
                lastVerifiedCertRef = lastVerifiedCertRef,
                labelPrefix = "公网 IPv6 直连",
                timeoutMs = 2200
            )
            if (v6Winner != null) {
                return v6Winner.copy(discoveredLanIps = discoveredLanIps, discoveredIpv6s = discoveredIpv6s)
            }
        }

        // Tier 3 & Tier 4: Signaling request -> IPv4 UDP Hole Punching P2P -> Zero-Trust VPS E2E Encrypted Relay Fallback
        if (!hasRelay) {
            throw IllegalStateException("无法连接目标电脑端口 $effectivePort")
        }

        var p2pUdp: DatagramSocket? = null
        var clientUdpEp: String? = null
        var clientLanUdpEps: List<String> = emptyList()
        if (globalRelay.allowWanUdpP2p) {
            val candidateUdp = runCatching { DatagramSocket() }.getOrNull()
            if (candidateUdp != null) {
                clientUdpEp = RelaySignalingClient.probeUdpOnSocket(
                    udp = candidateUdp,
                    serverAddress = relayServer!!,
                    udpPortOverride = discoveredServerUdpPort
                )
                clientLanUdpEps = RelaySignalingClient.collectLocalUdpEndpoints(candidateUdp)
                if (!clientUdpEp.isNullOrBlank() || clientLanUdpEps.isNotEmpty()) {
                    p2pUdp = candidateUdp
                } else {
                    runCatching { candidateUdp.close() }
                }
            }
        }

        _uiState.value = _uiState.value.copy(notice = "公网 IPv6 直连未通，正在协商跨网 P2P / 中继建链...")
        val connectReady = try {
            RelaySignalingClient.requestConnect(
                serverAddress = relayServer!!,
                accessToken = relayToken!!,
                clientId = keyStore.deviceId,
                clientName = keyStore.deviceName,
                targetHostId = hostId,
                clientUdpEndpoint = clientUdpEp,
                clientLanUdpEndpoints = clientLanUdpEps
            )
        } catch (t: Throwable) {
            runCatching { p2pUdp?.close() }
            throw t
        }
        val sessionId = connectReady.sessionId
        val bindToken = connectReady.bindToken
        if (!connectReady.ok || sessionId.isNullOrBlank() || bindToken.isNullOrBlank()) {
            runCatching { p2pUdp?.close() }
            throw IllegalStateException(connectReady.message.ifBlank { "中继建链请求被拒绝" })
        }

        // Tier 3: IPv4 UDP Hole Punching Direct P2P (Zero VPS media traffic)
        if (p2pUdp != null &&
            globalRelay.allowWanUdpP2p &&
            connectReady.p2pEnabled &&
            (!connectReady.hostUdpEndpoint.isNullOrBlank() || connectReady.hostLanUdpEndpoints.isNotEmpty()) &&
            !connectReady.punchCookie.isNullOrBlank()
        ) {
            var bridge: LoopbackUdpBridge? = null
            var p2pSsl: SSLSocket? = null
            try {
                val peerLabel = connectReady.hostUdpEndpoint
                    ?: connectReady.hostLanUdpEndpoints.firstOrNull()
                    ?: "P2P"
                _uiState.value = _uiState.value.copy(notice = "正在尝试 IPv4 UDP 打洞直连 ($peerLabel)...")
                val punched = GlintUdpTunnel.punchAndConnect(
                    socket = p2pUdp,
                    sessionId = sessionId,
                    peerUdpEndpoint = connectReady.hostUdpEndpoint,
                    punchCookie = connectReady.punchCookie,
                    timeoutMs = 2200,
                    extraPeerEndpoints = connectReady.hostLanUdpEndpoints
                )
                if (punched != null) {
                    val (tunnel, peerEp) = punched
                    bridge = tunnel.createLoopbackSocketBridge(extraCloseable = p2pUdp)
                    p2pUdp = null

                    _uiState.value = _uiState.value.copy(notice = "UDP 打洞成功，正在执行 TLS 1.3 端到端加密握手...")
                    p2pSsl = sslCtx.socketFactory.createSocket(bridge.clientSocket, "glintbox-$hostId", effectivePort, true) as SSLSocket
                    p2pSsl.useClientMode = true
                    p2pSsl.soTimeout = 15_000
                    p2pSsl.startHandshake()
                    val cert = synchronized(certCaptureLock) { lastVerifiedCertRef[0] }
                        ?: p2pSsl.session.peerCertificates.firstOrNull() as? X509Certificate
                        ?: throw CertificateException("未能验证主机证书")

                    val peerIpStr = peerEp.address.hostAddress ?: "P2P"
                    return EstablishedTlsTransport(
                        sslSocket = p2pSsl,
                        serverCert = cert,
                        connectedIp = peerIpStr,
                        transportPath = "公网 P2P 直连 ($peerIpStr:${peerEp.port})",
                        isRelayed = false,
                        isWanP2p = true,
                        effectivePort = effectivePort,
                        discoveredLanIps = discoveredLanIps,
                        discoveredIpv6s = discoveredIpv6s,
                        extraResource = bridge
                    )
                }
            } catch (c: CancellationException) {
                runCatching { p2pSsl?.close() }
                runCatching { bridge?.close() }
                runCatching { p2pUdp?.close() }
                throw c
            } catch (_: Throwable) {
                runCatching { p2pSsl?.close() }
                runCatching { bridge?.close() }
            }
        }
        runCatching { p2pUdp?.close() }

        // Tier 4: Zero-Trust VPS E2E Encrypted Relay Fallback
        _uiState.value = _uiState.value.copy(notice = "P2P 直连未通，正在建立 VPS 端到端加密中继隧道...")

        val boundSocket = RelaySignalingClient.bindDataTunnel(
            serverAddress = relayServer,
            accessToken = relayToken,
            sessionId = sessionId,
            role = "client",
            bindToken = bindToken,
            bindTimeoutMs = 12_000
        )

        var wrapped: SSLSocket? = null
        try {
            runCatching {
                boundSocket.tcpNoDelay = true
                boundSocket.receiveBufferSize = 256 * 1024
                boundSocket.sendBufferSize = 256 * 1024
            }
            _uiState.value = _uiState.value.copy(notice = "中继隧道已打通，正在执行 TLS 1.3 端到端加密握手...")
            wrapped = sslCtx.socketFactory.createSocket(boundSocket, "glintbox-$hostId", effectivePort, true) as SSLSocket
            wrapped.useClientMode = true
            wrapped.soTimeout = 15_000
            wrapped.startHandshake()
            val cert = synchronized(certCaptureLock) { lastVerifiedCertRef[0] }
                ?: wrapped.session.peerCertificates.firstOrNull() as? X509Certificate
                ?: throw CertificateException("未能验证主机证书")

            return EstablishedTlsTransport(
                sslSocket = wrapped,
                serverCert = cert,
                connectedIp = "VPS 中继",
                transportPath = "VPS 加密中继",
                isRelayed = true,
                effectivePort = effectivePort,
                discoveredLanIps = discoveredLanIps,
                discoveredIpv6s = discoveredIpv6s
            )
        } catch (t: Throwable) {
            runCatching { wrapped?.close() }
            runCatching { boundSocket.close() }
            throw t
        }
    }

    private suspend fun runSessionLoop(
        hostId: String,
        hostName: String,
        expectedFp: String,
        candidateIps: List<String>,
        candidateIpv6s: List<String>,
        port: Int,
        pairingToken: String?,
        relayServer: String?,
        relayToken: String?,
        globalRelay: RelaySettings
    ) {
        var sslSocket: SSLSocket? = null
        var extraResource: Closeable? = null
        try {
            val transport = establishTlsTransport(
                hostId = hostId,
                candidateIps = candidateIps,
                candidateIpv6s = candidateIpv6s,
                port = port,
                expectedFp = expectedFp,
                relayServer = relayServer,
                relayToken = relayToken,
                globalRelay = globalRelay
            )
            val sock = transport.sslSocket
            sslSocket = sock
            activeSocket = sock
            extraResource = transport.extraResource
            activeExtraResource = extraResource
            val serverCert = transport.serverCert
            val connectedIp = transport.connectedIp
            val effectivePort = transport.effectivePort
            val transportPath = transport.transportPath
            val isRelayed = transport.isRelayed

            val input: InputStream = sock.inputStream
            val output: OutputStream = sock.outputStream

            val challengeFrame = RemoteProtocol.readFrame(input)
                ?: throw IllegalStateException("握手期间连接断开")
            if (challengeFrame.type != RemoteFrameType.AUTH_CHALLENGE) {
                throw IllegalStateException("无效的握手响应帧")
            }

            val challenge = RemoteProtocol.json.decodeFromString(
                AuthChallengeMessage.serializer(),
                challengeFrame.payload.toString(StandardCharsets.UTF_8)
            )
            val nonce = Base64.decode(challenge.nonceBase64, Base64.DEFAULT)
            val hostSig = Base64.decode(challenge.hostSignatureBase64, Base64.DEFAULT)
            if (!keyStore.verifyHostSignature(serverCert, nonce, hostSig)) {
                throw SecurityException("电脑私钥签名验证失败，连接已中止")
            }

            val clientSig = keyStore.signDer(nonce)
            val authResp = AuthResponseMessage(
                deviceId = keyStore.deviceId,
                deviceName = keyStore.deviceName,
                publicKeySpkiBase64 = keyStore.publicKeySpkiBase64(),
                pairingToken = pairingToken,
                clientSignatureBase64 = Base64.encodeToString(clientSig, Base64.NO_WRAP),
                requestControl = true
            )
            val respBytes = RemoteProtocol.json.encodeToString(AuthResponseMessage.serializer(), authResp)
                .toByteArray(StandardCharsets.UTF_8)
            RemoteProtocol.writeFrame(output, RemoteFrameType.AUTH_RESPONSE, 0, respBytes)

            val resultFrame = RemoteProtocol.readFrame(input)
                ?: throw IllegalStateException("等待主机认证结果时断开")
            if (resultFrame.type != RemoteFrameType.AUTH_RESULT) {
                throw IllegalStateException("主机返回未知认证帧")
            }

            val authResult = RemoteProtocol.json.decodeFromString(
                AuthResultMessage.serializer(),
                resultFrame.payload.toString(StandardCharsets.UTF_8)
            )
            if (!authResult.success) {
                throw IllegalStateException(authResult.message.ifBlank { "主机拒绝了连接" })
            }

            // Authentication succeeded — increase socket timeout to non-blocking heartbeat detection & save trusted host
            sock.soTimeout = 0
            val actualHostName = challenge.hostName.ifBlank { hostName }
            val mergedLanIps = if (isRelayed || transport.isWanP2p) {
                transport.discoveredLanIps
            } else {
                val cleanDirect = if (!connectedIp.contains(':')) listOf(connectedIp) else emptyList()
                (cleanDirect + transport.discoveredLanIps).distinct()
            }

            trustStore.upsertHost(
                PairedHostRecord(
                    hostId = hostId,
                    hostName = actualHostName,
                    certFingerprintSha256 = expectedFp.uppercase(),
                    port = effectivePort,
                    lanIps = mergedLanIps,
                    publicIpv6s = transport.discoveredIpv6s,
                    relayServer = relayServer,
                    relayToken = relayToken,
                    lastConnectedMs = System.currentTimeMillis()
                )
            )

            if (pairingToken != null &&
                !relayServer.isNullOrBlank() &&
                !relayToken.isNullOrBlank() &&
                (!globalRelay.enabled || globalRelay.serverAddress.isBlank())
            ) {
                trustStore.saveRelaySettings(
                    globalRelay.copy(
                        enabled = true,
                        serverAddress = relayServer,
                        accessToken = relayToken
                    )
                )
            }

            audioPlayer.setMuted(!authResult.audioEnabled)
            val initialTitle = authResult.targets.firstOrNull { it.id == authResult.activeTargetId }?.title

            _uiState.value = RemoteSessionUiState(
                state = RemoteConnectionState.CONNECTED,
                hostId = hostId,
                hostName = actualHostName,
                connectedIp = connectedIp,
                transportPath = authResult.transportPath?.takeIf { it.isNotBlank() } ?: transportPath,
                isRelayed = isRelayed || authResult.isRelayed,
                port = effectivePort,
                controlGranted = authResult.controlGranted,
                privacyCurtainActive = authResult.privacyCurtainActive,
                audioMuted = !authResult.audioEnabled,
                audioAvailable = authResult.audioEnabled,
                clipboardEnabled = authResult.clipboardEnabled,
                targets = authResult.targets,
                activeTargetId = authResult.activeTargetId,
                activeTargetTitle = initialTitle
            )

            val ch = Channel<RemoteFrame>(Channel.UNLIMITED)
            writeChannel = ch
            if (authResult.clipboardEnabled) {
                registerClipboardListener()
            }

            val writerJob = scope.launch {
                try {
                    for (frame in ch) {
                        RemoteProtocol.writeFrame(output, frame.type, frame.flags, frame.payload)
                    }
                } catch (_: Throwable) {
                }
            }

            val pingJob = scope.launch {
                while (isActive) {
                    delay(1000L)
                    val fps = framesInWindow.getAndSet(0)
                    _uiState.value = _uiState.value.copy(fps = fps)
                    val ping = PingPongMessage(clientTimestampMs = System.currentTimeMillis())
                    enqueueJson(RemoteFrameType.PING, PingPongMessage.serializer(), ping)
                }
            }

            requestKeyframe()

            val lanProbeIps = (transport.discoveredLanIps + candidateIps)
                .map { it.trim() }
                .filter { it.isNotEmpty() && !it.contains(':') }
                .distinct()
            val autoLanTriggered = AtomicBoolean(false)
            val lanUpgradeJob: Job? = if ((isRelayed || transport.isWanP2p) && pairingToken == null && lanProbeIps.isNotEmpty()) {
                scope.launch(Dispatchers.IO) {
                    while (isActive) {
                        delay(10_000L)
                        val nowMs = System.currentTimeMillis()
                        if (lastAutoLanUpgradeMs > 0L && (nowMs - lastAutoLanUpgradeMs) < 25_000L) {
                            continue
                        }
                        val reachableIp = lanProbeIps.firstOrNull { ip ->
                            runCatching {
                                Socket().use { probe ->
                                    probe.connect(InetSocketAddress(ip, effectivePort), 700)
                                }
                                true
                            }.getOrDefault(false)
                        } ?: continue

                        if (!autoLanTriggered.compareAndSet(false, true)) break
                        lastAutoLanUpgradeMs = System.currentTimeMillis()
                        _uiState.value = _uiState.value.copy(
                            notice = "检测到局域网已恢复 ($reachableIp)，正在自动切回局域网直连（免流量）..."
                        )
                        delay(250L)
                        val nextLanIps = (listOf(reachableIp) + lanProbeIps).distinct()
                        scope.launch {
                            startConnection(
                                hostId = hostId,
                                hostName = actualHostName,
                                expectedFp = expectedFp,
                                candidateIps = nextLanIps,
                                candidateIpv6s = transport.discoveredIpv6s,
                                port = effectivePort,
                                pairingToken = null,
                                overrideRelayServer = relayServer,
                                overrideRelayToken = relayToken
                            )
                        }
                        break
                    }
                }
            } else null

            try {
                while (scope.isActive) {
                    val frame = RemoteProtocol.readFrame(input) ?: break
                    handleIncomingFrame(frame)
                }
            } finally {
                lanUpgradeJob?.cancel()
                pingJob.cancel()
                ch.close()
                writerJob.cancel()
            }

            if (_uiState.value.state == RemoteConnectionState.CONNECTED) {
                _uiState.value = _uiState.value.copy(
                    state = RemoteConnectionState.ERROR,
                    errorMessage = "远程桌面连接已关闭"
                )
            }
        } catch (ce: CancellationException) {
            throw ce
        } catch (t: Throwable) {
            _uiState.value = _uiState.value.copy(
                state = RemoteConnectionState.ERROR,
                errorMessage = t.message ?: "连接异常中断"
            )
        } finally {
            unregisterClipboardListener()
            writeChannel = null
            activeSocket = null
            activeExtraResource = null
            runCatching { sslSocket?.close() }
            runCatching { extraResource?.close() }
        }
    }

    private fun handleIncomingFrame(frame: RemoteFrame) {
        when (frame.type) {
            RemoteFrameType.VIDEO_CONFIG -> {
                val cfg = RemoteProtocol.json.decodeFromString(
                    VideoConfigMessage.serializer(),
                    frame.payload.toString(StandardCharsets.UTF_8)
                )
                videoDecoder.configure(cfg.width, cfg.height)
                _uiState.value = _uiState.value.copy(
                    videoWidth = cfg.width,
                    videoHeight = cfg.height,
                    preferredFps = if (cfg.maxFps > 0) cfg.maxFps else _uiState.value.preferredFps,
                    activeTargetId = cfg.targetId.ifBlank { _uiState.value.activeTargetId }
                )
            }

            RemoteFrameType.VIDEO_FRAME -> {
                val decoded = RemoteProtocol.decodeVideoPayload(frame.payload)
                videoDecoder.feedFrame(decoded.annexBData, decoded.ptsUs, decoded.isKeyframe)
                framesInWindow.incrementAndGet()
            }

            RemoteFrameType.AUDIO_CONFIG -> {
                val cfg = RemoteProtocol.json.decodeFromString(
                    AudioConfigMessage.serializer(),
                    frame.payload.toString(StandardCharsets.UTF_8)
                )
                val asc = runCatching {
                    Base64.decode(cfg.audioSpecificConfigBase64, Base64.DEFAULT)
                }.getOrDefault(byteArrayOf(0x11, 0x90.toByte()))
                audioPlayer.configure(cfg.sampleRate, cfg.channels, asc)
                _uiState.value = _uiState.value.copy(audioAvailable = true)
            }

            RemoteFrameType.AUDIO_FRAME -> {
                val decoded = RemoteProtocol.decodeAudioPayload(frame.payload)
                audioPlayer.feedFrame(decoded.rawAacAu, decoded.ptsUs)
            }

            RemoteFrameType.HOST_STATE_UPDATE -> {
                val st = RemoteProtocol.json.decodeFromString(
                    HostStateMessage.serializer(),
                    frame.payload.toString(StandardCharsets.UTF_8)
                )
                audioPlayer.setMuted(!st.audioEnabled)
                val nextFocusSeq = if (st.textInputFocused && st.textInputFocusSeq > _uiState.value.textInputFocusSeq) {
                    st.textInputFocusSeq
                } else {
                    _uiState.value.textInputFocusSeq
                }
                _uiState.value = _uiState.value.copy(
                    privacyCurtainActive = st.privacyCurtainActive,
                    desktopLockedOrSecure = st.desktopLockedOrSecure,
                    audioMuted = !st.audioEnabled,
                    targets = if (st.targets.isNotEmpty()) st.targets else _uiState.value.targets,
                    activeTargetId = st.activeTargetId ?: _uiState.value.activeTargetId,
                    activeTargetTitle = st.activeTargetTitle ?: _uiState.value.activeTargetTitle,
                    notice = st.notice,
                    textInputFocusSeq = nextFocusSeq
                )
            }

            RemoteFrameType.CLIPBOARD_TEXT -> {
                if (!_uiState.value.clipboardEnabled) return
                val clip = RemoteProtocol.json.decodeFromString(
                    ClipboardMessage.serializer(),
                    frame.payload.toString(StandardCharsets.UTF_8)
                )
                if (clip.text.isEmpty() ||
                    clip.text.toByteArray(StandardCharsets.UTF_8).size > RemoteProtocol.MAX_CLIPBOARD_BYTES
                ) {
                    return
                }
                val sha = RemoteProtocol.sha256Hex(clip.text)
                if (sha == lastRemoteClipboardSha) return
                lastRemoteClipboardSha = sha
                scope.launch(Dispatchers.Main) {
                    runCatching {
                        clipboardManager?.setPrimaryClip(ClipData.newPlainText("GlintBox Remote", clip.text))
                    }
                }
            }

            RemoteFrameType.PING -> {
                val ping = RemoteProtocol.json.decodeFromString(
                    PingPongMessage.serializer(),
                    frame.payload.toString(StandardCharsets.UTF_8)
                )
                enqueueJson(RemoteFrameType.PONG, PingPongMessage.serializer(), ping)
            }

            RemoteFrameType.PONG -> {
                val pong = RemoteProtocol.json.decodeFromString(
                    PingPongMessage.serializer(),
                    frame.payload.toString(StandardCharsets.UTF_8)
                )
                if (pong.clientTimestampMs > 0) {
                    val rtt = (System.currentTimeMillis() - pong.clientTimestampMs).coerceAtLeast(1L)
                    _uiState.value = _uiState.value.copy(rttMs = rtt)
                }
            }
        }
    }

    private fun handleLocalClipboardTextChanged(text: String) {
        if (!_uiState.value.clipboardEnabled || _uiState.value.state != RemoteConnectionState.CONNECTED) return
        if (text.isBlank()) return
        if (text.toByteArray(StandardCharsets.UTF_8).size > RemoteProtocol.MAX_CLIPBOARD_BYTES) return
        val sha = RemoteProtocol.sha256Hex(text)
        if (sha == lastRemoteClipboardSha || sha == lastSentClipboardSha) return
        lastSentClipboardSha = sha
        enqueueJson(RemoteFrameType.CLIPBOARD_TEXT, ClipboardMessage.serializer(), ClipboardMessage(text, sha))
    }

    fun sendCurrentClipboardNow(): Boolean {
        val clip = clipboardManager?.primaryClip ?: return false
        if (clip.itemCount <= 0) return false
        val text = clip.getItemAt(0).coerceToText(appContext)?.toString().orEmpty()
        if (text.isBlank() || text.toByteArray(StandardCharsets.UTF_8).size > RemoteProtocol.MAX_CLIPBOARD_BYTES) {
            return false
        }
        val sha = RemoteProtocol.sha256Hex(text)
        lastSentClipboardSha = sha
        enqueueJson(RemoteFrameType.CLIPBOARD_TEXT, ClipboardMessage.serializer(), ClipboardMessage(text, sha))
        return true
    }

    fun attachSurface(surface: Surface) {
        videoDecoder.attachSurface(surface)
    }

    fun detachSurface(surface: Surface) {
        videoDecoder.detachSurface(surface)
    }

    fun sendMouseRel(dx: Double, dy: Double) {
        if (!_uiState.value.controlGranted) return
        enqueueJson(
            RemoteFrameType.INPUT_MOUSE,
            InputMouseMessage.serializer(),
            InputMouseMessage(action = "move_rel", x = dx, y = dy)
        )
    }

    fun sendMouseAbs(normX: Double, normY: Double) {
        if (!_uiState.value.controlGranted) return
        enqueueJson(
            RemoteFrameType.INPUT_MOUSE,
            InputMouseMessage.serializer(),
            InputMouseMessage(action = "move_abs", x = normX.coerceIn(0.0, 1.0), y = normY.coerceIn(0.0, 1.0))
        )
    }

    fun sendMouseClickAbs(normX: Double, normY: Double, button: Int = 0) {
        if (!_uiState.value.controlGranted) return
        enqueueJson(
            RemoteFrameType.INPUT_MOUSE,
            InputMouseMessage.serializer(),
            InputMouseMessage(action = "click_abs", x = normX.coerceIn(0.0, 1.0), y = normY.coerceIn(0.0, 1.0), button = button)
        )
    }

    fun sendMouseButton(action: String, button: Int = 0) {
        if (!_uiState.value.controlGranted) return
        enqueueJson(
            RemoteFrameType.INPUT_MOUSE,
            InputMouseMessage.serializer(),
            InputMouseMessage(action = action, button = button)
        )
    }

    fun sendMouseClick(button: Int = 0) {
        sendMouseButton("down", button)
        sendMouseButton("up", button)
    }

    fun sendMouseWheel(wheelDelta: Int) {
        if (!_uiState.value.controlGranted || wheelDelta == 0) return
        enqueueJson(
            RemoteFrameType.INPUT_MOUSE,
            InputMouseMessage.serializer(),
            InputMouseMessage(action = "wheel", wheelDelta = wheelDelta)
        )
    }

    fun sendKeyDown(virtualKey: Int) {
        if (!_uiState.value.controlGranted) return
        enqueueJson(
            RemoteFrameType.INPUT_KEY,
            InputKeyMessage.serializer(),
            InputKeyMessage(action = "down", virtualKey = virtualKey)
        )
    }

    fun sendKeyUp(virtualKey: Int) {
        if (!_uiState.value.controlGranted) return
        enqueueJson(
            RemoteFrameType.INPUT_KEY,
            InputKeyMessage.serializer(),
            InputKeyMessage(action = "up", virtualKey = virtualKey)
        )
    }

    fun sendKeyTap(virtualKey: Int, modifiers: List<Int>? = null) {
        if (!_uiState.value.controlGranted) return
        val action = if (modifiers.isNullOrEmpty()) "tap" else "combo"
        enqueueJson(
            RemoteFrameType.INPUT_KEY,
            InputKeyMessage.serializer(),
            InputKeyMessage(action = action, virtualKey = virtualKey, modifiers = modifiers)
        )
    }

    fun sendReleaseAll() {
        writeChannel?.trySend(RemoteFrame(RemoteFrameType.INPUT_RELEASE_ALL, 0, ByteArray(0)))
    }

    fun sendText(text: String) {
        if (!_uiState.value.controlGranted || text.isEmpty()) return
        val seq = textSeq.getAndIncrement()
        enqueueJson(
            RemoteFrameType.INPUT_TEXT,
            InputTextMessage.serializer(),
            InputTextMessage(seq = seq, text = text)
        )
    }

    fun setPrivacyCurtain(enabled: Boolean) {
        enqueueJson(
            RemoteFrameType.CONTROL_COMMAND,
            ControlCommandMessage.serializer(),
            ControlCommandMessage(command = "set_privacy_curtain", flag = enabled)
        )
    }

    fun setAudioMuted(muted: Boolean) {
        audioPlayer.setMuted(muted)
        _uiState.value = _uiState.value.copy(audioMuted = muted)
        enqueueJson(
            RemoteFrameType.CONTROL_COMMAND,
            ControlCommandMessage.serializer(),
            ControlCommandMessage(command = "set_audio_muted", flag = muted)
        )
    }

    fun selectTarget(targetId: String) {
        enqueueJson(
            RemoteFrameType.CONTROL_COMMAND,
            ControlCommandMessage.serializer(),
            ControlCommandMessage(command = "select_target", targetId = targetId)
        )
    }

    fun setQuality(maxWidth: Int, fps: Int, bitrateKbps: Int) {
        _uiState.value = _uiState.value.copy(preferredMaxWidth = maxWidth, preferredFps = fps)
        enqueueJson(
            RemoteFrameType.CONTROL_COMMAND,
            ControlCommandMessage.serializer(),
            ControlCommandMessage(
                command = "set_quality",
                intValue = maxWidth,
                fps = fps,
                bitrateKbps = bitrateKbps
            )
        )
    }

    fun requestKeyframe() {
        writeChannel?.trySend(RemoteFrame(RemoteFrameType.VIDEO_REQUEST_KEYFRAME, 0, ByteArray(0)))
    }

    fun disconnect() {
        disconnectInternal(sendBye = true)
    }

    private fun disconnectInternal(sendBye: Boolean) {
        if (sendBye) {
            val ch = writeChannel
            val sock = activeSocket
            if (ch != null && sock != null && !sock.isClosed) {
                ch.trySend(RemoteFrame(RemoteFrameType.INPUT_RELEASE_ALL, 0, ByteArray(0)))
                val byeJson = RemoteProtocol.json.encodeToString(
                    ControlCommandMessage.serializer(),
                    ControlCommandMessage(command = "disconnect")
                ).toByteArray(StandardCharsets.UTF_8)
                ch.trySend(RemoteFrame(RemoteFrameType.CONTROL_COMMAND, 0, byeJson))
            }
        }

        unregisterClipboardListener()
        activeJob?.cancel()
        activeJob = null
        runCatching { activeSocket?.close() }
        activeSocket = null
        runCatching { activeExtraResource?.close() }
        activeExtraResource = null
        writeChannel?.close()
        writeChannel = null
        audioPlayer.setMuted(true)
        _uiState.value = RemoteSessionUiState()
    }

    fun release() {
        disconnectInternal(sendBye = true)
        videoDecoder.release()
        audioPlayer.release()
        scope.cancel()
    }

    private fun <T> enqueueJson(type: Byte, serializer: kotlinx.serialization.KSerializer<T>, msg: T) {
        val ch = writeChannel ?: return
        val bytes = RemoteProtocol.json.encodeToString(serializer, msg).toByteArray(StandardCharsets.UTF_8)
        ch.trySend(RemoteFrame(type, 0, bytes))
    }

    private fun registerClipboardListener() {
        if (clipboardListenerRegistered) return
        clipboardListenerRegistered = true
        scope.launch(Dispatchers.Main) {
            runCatching { clipboardManager?.addPrimaryClipChangedListener(clipboardListener) }
        }
    }

    private fun unregisterClipboardListener() {
        if (!clipboardListenerRegistered) return
        clipboardListenerRegistered = false
        scope.launch(Dispatchers.Main) {
            runCatching { clipboardManager?.removePrimaryClipChangedListener(clipboardListener) }
        }
    }
}
