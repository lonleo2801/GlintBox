package com.glintbox.android.service

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.net.ConnectivityManager
import android.net.IpPrefix
import android.net.NetworkCapabilities
import android.net.ProxyInfo
import android.net.VpnService
import android.os.Build
import android.os.IBinder
import android.os.ParcelFileDescriptor
import android.os.PowerManager
import android.os.Process
import android.os.RemoteCallbackList
import android.system.OsConstants
import androidx.core.content.ContextCompat
import com.glintbox.android.BuildConfig
import com.glintbox.android.core.config.ConfigGenerationOptions
import com.glintbox.android.core.config.SingBoxConfigGenerator
import com.glintbox.android.core.runtime.ClashApiClient
import com.glintbox.android.core.runtime.LogRedactor
import com.glintbox.android.core.runtime.RuleSetManager
import com.glintbox.android.core.storage.ConfigStore
import com.glintbox.android.model.AppState
import com.glintbox.android.model.GlintLogLevel
import com.glintbox.android.model.LogEntryItem
import com.glintbox.android.model.PerAppProxyMode
import com.glintbox.android.model.RoutingMode
import com.glintbox.android.model.VpnStatus
import io.nekohasekai.libbox.BridgeOptions
import io.nekohasekai.libbox.BridgeSession
import io.nekohasekai.libbox.CommandClient
import io.nekohasekai.libbox.CommandClientHandler
import io.nekohasekai.libbox.CommandClientOptions
import io.nekohasekai.libbox.CommandServer
import io.nekohasekai.libbox.CommandServerHandler
import io.nekohasekai.libbox.ConnectionEvents
import io.nekohasekai.libbox.ConnectionOwner
import io.nekohasekai.libbox.InterfaceUpdateListener
import io.nekohasekai.libbox.Libbox
import io.nekohasekai.libbox.LocalDNSTransport
import io.nekohasekai.libbox.LogIterator
import io.nekohasekai.libbox.NeighborUpdateListener
import io.nekohasekai.libbox.NetworkInterface
import io.nekohasekai.libbox.NetworkInterfaceIterator
import io.nekohasekai.libbox.Notification
import io.nekohasekai.libbox.OutboundGroupItemIterator
import io.nekohasekai.libbox.OutboundGroupIterator
import io.nekohasekai.libbox.OverrideOptions
import io.nekohasekai.libbox.PlatformInterface
import io.nekohasekai.libbox.PlatformUser
import io.nekohasekai.libbox.SetupOptions
import io.nekohasekai.libbox.ShellSession
import io.nekohasekai.libbox.StatusMessage
import io.nekohasekai.libbox.StringIterator
import io.nekohasekai.libbox.SystemProxyStatus
import io.nekohasekai.libbox.TunOptions
import io.nekohasekai.libbox.WIFIState
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import java.io.File
import java.net.InetAddress
import java.net.InetSocketAddress
import java.util.concurrent.atomic.AtomicBoolean

class GlintVpnService : VpnService(), PlatformInterface, CommandServerHandler {

    companion object {
        private val libboxSetupDone = AtomicBoolean(false)
        private const val MAX_LOG_BUFFER = 500

        @Volatile
        private var activeInstance: GlintVpnService? = null

        fun requestStopIfRunning() {
            val inst = activeInstance ?: return
            inst.serviceScope.launch { inst.stopVpnInternal() }
        }
    }

    private val serviceScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val lifecycleMutex = Mutex()
    private val callbackLock = Any()
    private val logLock = Any()
    private val callbacks = RemoteCallbackList<IGlintCallback>()
    private val logBuffer = ArrayDeque<LogEntryItem>(MAX_LOG_BUFFER)

    private lateinit var notification: ServiceNotification
    private lateinit var configStore: ConfigStore
    private lateinit var ruleSetManager: RuleSetManager
    private lateinit var localResolver: LocalResolver
    private lateinit var clashApi: ClashApiClient
    private lateinit var reconnectSupervisor: AndroidReconnectSupervisor

    @Volatile
    private var currentState: AppState = AppState()

    @Volatile
    private var vpnStatus: VpnStatus = VpnStatus.DISCONNECTED

    @Volatile
    private var statusDetail: String = VpnStatus.DISCONNECTED.label

    @Volatile
    private var activeNodeId: String? = null

    @Volatile
    private var isDevicePaused = false

    @Volatile
    private var myTunInterfaceName: String = ""

    @Volatile
    private var totalUpBytes = 0L

    @Volatile
    private var totalDownBytes = 0L

    @Volatile
    private var lastUpBps = 0L

    @Volatile
    private var lastDownBps = 0L

    @Volatile
    private var commandServer: CommandServer? = null

    @Volatile
    private var logClient: CommandClient? = null

    @Volatile
    private var tunPfd: ParcelFileDescriptor? = null

    private var receiverRegistered = false

    private val systemReceiver = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            when (intent?.action) {
                VpnBridge.ACTION_STOP -> {
                    serviceScope.launch { stopVpnInternal() }
                }

                PowerManager.ACTION_DEVICE_IDLE_MODE_CHANGED -> {
                    val pm = getSystemService(PowerManager::class.java)
                    val isIdle = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                        pm?.isDeviceIdleMode == true
                    } else {
                        false
                    }
                    if (isIdle) {
                        isDevicePaused = true
                        reconnectSupervisor.setPaused(true)
                        commandServer?.pause()
                        appendLog(GlintLogLevel.DEBUG, "Power", "设备进入 Doze 休眠，暂停核心空闲任务")
                    } else {
                        isDevicePaused = false
                        reconnectSupervisor.setPaused(false)
                        commandServer?.wake()
                        appendLog(GlintLogLevel.DEBUG, "Power", "设备退出 Doze 休眠，恢复隧道活动")
                    }
                }

                Intent.ACTION_SCREEN_ON -> {
                    commandServer?.recordScreenState(true)
                    if (isDevicePaused) {
                        isDevicePaused = false
                        reconnectSupervisor.setPaused(false)
                        commandServer?.wake()
                    }
                }

                Intent.ACTION_SCREEN_OFF -> {
                    commandServer?.recordScreenState(false)
                }
            }
        }
    }

    private val logClientHandler = object : CommandClientHandler {
        override fun connected() {}
        override fun disconnected(message: String?) {}
        override fun setDefaultLogLevel(level: Int) {}
        override fun clearLogs() {
            synchronized(logLock) { logBuffer.clear() }
        }

        override fun writeLogs(messageList: LogIterator?) {
            val iter = messageList ?: return
            while (iter.hasNext()) {
                val entry = iter.next() ?: continue
                val level = mapLibboxLogLevel(entry.level)
                val msg = entry.message.orEmpty().trim()
                if (msg.isNotEmpty()) {
                    appendLog(level, "sing-box", msg)
                }
            }
        }

        override fun writeStatus(message: StatusMessage?) {}
        override fun writeGroups(message: OutboundGroupIterator?) {}
        override fun writeOutbounds(message: OutboundGroupItemIterator?) {}
        override fun initializeClashMode(modeList: StringIterator?, currentMode: String?) {}
        override fun updateClashMode(newMode: String?) {}
        override fun writeConnectionEvents(events: ConnectionEvents?) {}
    }

    private val binder = object : IGlintService.Stub() {
        override fun getStatus(): String = vpnStatus.name
        override fun getStatusDetail(): String = statusDetail
        override fun getActiveNodeId(): String = activeNodeId.orEmpty()

        override fun reloadConfig() {
            serviceScope.launch { startOrReloadInternal(isReload = true) }
        }

        override fun stopVpn() {
            serviceScope.launch { stopVpnInternal() }
        }

        override fun switchNode(nodeId: String?): Boolean {
            if (nodeId.isNullOrBlank()) return false
            return runBlocking { switchNodeInternal(nodeId, updatePersisted = true) }
        }

        override fun switchMode(modeName: String?): Boolean {
            val mode = runCatching { RoutingMode.valueOf(modeName.orEmpty()) }.getOrNull() ?: return false
            return runBlocking {
                val latest = configStore.loadState()
                if (latest.routingMode == mode) {
                    return@runBlocking true
                }
                val updated = latest.copy(routingMode = mode)
                currentState = updated
                configStore.saveState(updated)
                appendLog(GlintLogLevel.INFO, "Route", "已切换分流模式: ${mode.displayName}")

                val isActive = vpnStatus == VpnStatus.CONNECTED ||
                    vpnStatus == VpnStatus.TEMPORARY_FAILOVER ||
                    vpnStatus == VpnStatus.RECONNECTING
                if (isActive) {
                    startOrReloadInternal(isReload = true)
                } else {
                    true
                }
            }
        }

        override fun getRecentLogsJson(): String {
            val items = synchronized(logLock) { logBuffer.toList() }
            val arr = items.map { item ->
                JsonObject(
                    mapOf(
                        "ts" to JsonPrimitive(item.timestamp),
                        "lvl" to JsonPrimitive(item.level.name),
                        "src" to JsonPrimitive(item.source),
                        "msg" to JsonPrimitive(item.message)
                    )
                )
            }
            return JsonArray(arr).toString()
        }

        override fun registerCallback(callback: IGlintCallback?) {
            if (callback == null) return
            val callingPid = android.os.Binder.getCallingPid()
            synchronized(callbackLock) {
                callbacks.register(callback, callingPid)
            }
        }

        override fun unregisterCallback(callback: IGlintCallback?) {
            if (callback == null) return
            synchronized(callbackLock) {
                callbacks.unregister(callback)
            }
        }
    }

    override fun onCreate() {
        super.onCreate()
        activeInstance = this
        notification = ServiceNotification(this)
        configStore = ConfigStore(filesDir)
        ruleSetManager = RuleSetManager(configStore)
        localResolver = LocalResolver(this)
        clashApi = ClashApiClient().apply {
            onTrafficReceived = { sample ->
                lastUpBps = sample.uploadBytesPerSec
                lastDownBps = sample.downloadBytesPerSec
                if (sample.uploadBytesPerSec > 0 || sample.downloadBytesPerSec > 0) {
                    reconnectSupervisor.notifyTrafficActive()
                }
                broadcastTraffic(sample.uploadBytesPerSec, sample.downloadBytesPerSec, totalUpBytes, totalDownBytes)
                val nodeName = resolveActiveNodeName()
                notification.update(
                    status = vpnStatus,
                    nodeName = nodeName,
                    upBps = lastUpBps,
                    downBps = lastDownBps,
                    showSpeed = currentState.androidSettings.showNotificationSpeed
                )
            }
            onConnectionsUpdated = { _, upTotal, downTotal ->
                totalUpBytes = upTotal
                totalDownBytes = downTotal
                broadcastTraffic(lastUpBps, lastDownBps, totalUpBytes, totalDownBytes)
            }
        }

        reconnectSupervisor = AndroidReconnectSupervisor(
            getState = { currentState },
            getCurrentActiveNodeId = { activeNodeId },
            getStatus = { vpnStatus },
            clashApi = clashApi,
            onResetNetwork = { runCatching { commandServer?.resetNetwork() } },
            onReloadCore = { startOrReloadInternal(isReload = true) },
            onSwitchNodeRuntime = { targetId -> switchNodeInternal(targetId, updatePersisted = false) },
            onStatusChanged = { newStatus, detail, nodeId -> updateState(newStatus, detail, nodeId) },
            onLog = { lvl, src, msg -> appendLog(lvl, src, msg) }
        )

        val filter = IntentFilter().apply {
            addAction(VpnBridge.ACTION_STOP)
            addAction(Intent.ACTION_SCREEN_ON)
            addAction(Intent.ACTION_SCREEN_OFF)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                addAction(PowerManager.ACTION_DEVICE_IDLE_MODE_CHANGED)
            }
        }
        ContextCompat.registerReceiver(this, systemReceiver, filter, ContextCompat.RECEIVER_NOT_EXPORTED)
        receiverRegistered = true
    }

    override fun onBind(intent: Intent?): IBinder? {
        if (intent?.action == SERVICE_INTERFACE) {
            return super.onBind(intent)
        }
        if (intent?.action == VpnBridge.ACTION_BIND_UI) {
            return binder
        }
        return super.onBind(intent)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        return when (intent?.action) {
            VpnBridge.ACTION_STOP -> {
                serviceScope.launch { stopVpnInternal() }
                START_NOT_STICKY
            }

            VpnBridge.ACTION_START, SERVICE_INTERFACE, null -> {
                try {
                    // Must enter foreground immediately before async setup on Android 12+
                    notification.startForegroundCompat("GlintBox", "正在启动隧道...")
                } catch (e: Exception) {
                    val msg = "无法启动后台通知服务: ${e.message ?: e.javaClass.simpleName}"
                    appendLog(GlintLogLevel.ERROR, "VPN", msg)
                    updateState(VpnStatus.FAULTED, msg, activeNodeId)
                    stopSelf()
                    return START_NOT_STICKY
                }
                serviceScope.launch { startOrReloadInternal(isReload = false) }
                START_STICKY
            }

            else -> START_STICKY
        }
    }

    override fun onRevoke() {
        appendLog(GlintLogLevel.WARN, "VPN", "系统已回收 VPN 权限，隧道即将停止")
        serviceScope.launch { stopVpnInternal() }
        super.onRevoke()
    }

    override fun onDestroy() {
        if (activeInstance === this) {
            activeInstance = null
        }
        if (receiverRegistered) {
            runCatching { unregisterReceiver(systemReceiver) }
            receiverRegistered = false
        }
        reconnectSupervisor.destroy()
        clashApi.stopStreaming()
        runBlocking {
            runCatching { stopCoreLocked() }
            runCatching { DefaultNetworkMonitor.stop() }
        }
        synchronized(callbackLock) {
            callbacks.kill()
        }
        notification.cancel()
        serviceScope.cancel()
        super.onDestroy()
    }

    private suspend fun startOrReloadInternal(isReload: Boolean): Boolean = lifecycleMutex.withLock {
        try {
            val loaded = configStore.loadState()
            val withRulesets = ruleSetManager.ensureBundledRuleSetsCopied(assets, loaded)
            if (withRulesets != loaded) {
                configStore.saveState(withRulesets)
            }
            val effectiveState = withRulesets.copy(enableTun = true)
            currentState = effectiveState
            activeNodeId = effectiveState.activeNodeId ?: effectiveState.nodes.firstOrNull()?.id

            if (prepare(this) != null) {
                appendLog(GlintLogLevel.ERROR, "VPN", "尚未授予系统 VPN 权限，请在主界面授权后启动")
                updateState(VpnStatus.FAULTED, "未授予 VPN 权限", activeNodeId)
                stopForegroundCompat()
                stopSelf()
                return@withLock false
            }

            if (!isReload) {
                updateState(VpnStatus.STARTING, "正在准备内核与规则集...", activeNodeId)
            }

            appendLog(GlintLogLevel.INFO, "VPN", "1/4 正在生成配置 (stack=${effectiveState.androidSettings.tunStack})...")
            val configJson = SingBoxConfigGenerator.generate(
                effectiveState,
                ConfigGenerationOptions(
                    ruleSetsDirectory = configStore.ruleSetsDir.absolutePath,
                    cacheDbPath = configStore.cacheDbFile.absolutePath,
                    logLevel = "info",
                    includeInterfaceNameInTun = false,
                    tunStack = effectiveState.androidSettings.tunStack,
                    useLocalDnsBootstrap = true
                )
            )
            ConfigStore.writeAtomic(configStore.candidateConfigFile, configJson)

            appendLog(GlintLogLevel.INFO, "VPN", "2/4 正在启动默认网络监听...")
            DefaultNetworkMonitor.start(this) { newIface ->
                reconnectSupervisor.onPhysicalNetworkSwitched(newIface)
            }
            if (DefaultNetworkMonitor.defaultNetwork == null) {
                appendLog(GlintLogLevel.WARN, "VPN", "暂未检测到可用物理网络（Wi-Fi/移动数据）")
            }

            appendLog(GlintLogLevel.INFO, "VPN", "3/4 正在初始化 libbox 内核与 TUN...")
            ensureLibboxInitialized()
            val server = ensureCommandServerStarted()
            val overrides = buildOverrideOptions(effectiveState)

            try {
                server.startOrReloadService(configJson, overrides)
            } catch (primaryErr: Exception) {
                val redacted = LogRedactor.redact(primaryErr.message ?: primaryErr.toString(), effectiveState)
                appendLog(GlintLogLevel.ERROR, "sing-box", "内核配置应用失败: $redacted")
                val lastGood = if (isReload) configStore.loadLastGoodConfig() else null
                if (!lastGood.isNullOrBlank()) {
                    appendLog(GlintLogLevel.WARN, "sing-box", "尝试回滚到上一次稳定配置...")
                    server.startOrReloadService(lastGood, overrides)
                    ConfigStore.writeAtomic(configStore.activeConfigFile, lastGood)
                } else {
                    throw primaryErr
                }
            }

            ConfigStore.writeAtomic(configStore.activeConfigFile, configJson)
            configStore.saveLastGoodConfig(configJson)
            persistConnectedFlag(true)

            clashApi.configure(effectiveState.clashApiPort, effectiveState.clashApiSecret)
            clashApi.startStreaming()
            reconnectSupervisor.start()

            val activeName = resolveActiveNodeName()
            updateState(VpnStatus.CONNECTED, "已连接 · $activeName", activeNodeId)
            serviceScope.launch { startLogClientIfNeeded() }
            notification.update(
                status = VpnStatus.CONNECTED,
                nodeName = activeName,
                upBps = lastUpBps,
                downBps = lastDownBps,
                showSpeed = effectiveState.androidSettings.showNotificationSpeed,
                force = true
            )
            GlintTileService.requestTileSync(this)
            appendLog(GlintLogLevel.INFO, "VPN", "4/4 隧道启动完成 ($activeName)")
            true
        } catch (e: Exception) {
            val redacted = LogRedactor.redact(e.message ?: e.toString(), currentState)
            appendLog(GlintLogLevel.ERROR, "VPN", "隧道启动失败: $redacted")
            updateState(VpnStatus.FAULTED, "启动失败: $redacted", activeNodeId)
            if (!isReload) {
                runCatching { stopCoreLocked() }
                runCatching { DefaultNetworkMonitor.stop() }
                stopForegroundCompat()
                stopSelf()
            }
            false
        }
    }

    private suspend fun stopVpnInternal() = lifecycleMutex.withLock {
        if (vpnStatus == VpnStatus.DISCONNECTED) {
            stopForegroundCompat()
            stopSelf()
            return@withLock
        }
        updateState(VpnStatus.STOPPING, "正在断开连接...", activeNodeId)
        reconnectSupervisor.stop()
        clashApi.stopStreaming()
        runCatching { stopCoreLocked() }
        runCatching { DefaultNetworkMonitor.stop() }
        persistConnectedFlag(false)
        totalUpBytes = 0L
        totalDownBytes = 0L
        lastUpBps = 0L
        lastDownBps = 0L
        updateState(VpnStatus.DISCONNECTED, "未连接", activeNodeId)
        GlintTileService.requestTileSync(this)
        notification.cancel()
        stopForegroundCompat()
        stopSelf()
    }

    private suspend fun switchNodeInternal(nodeId: String, updatePersisted: Boolean): Boolean {
        val state = configStore.loadState()
        currentState = state
        val targetNode = state.nodes.firstOrNull { it.id == nodeId } ?: return false
        val ok = clashApi.switchProxy("proxy", targetNode.tag)
        if (ok) {
            activeNodeId = nodeId
            if (updatePersisted) {
                val updated = state.copy(activeNodeId = nodeId)
                currentState = updated
                configStore.saveState(updated)
            }
            if (vpnStatus == VpnStatus.CONNECTED || vpnStatus == VpnStatus.TEMPORARY_FAILOVER) {
                val detail = if (vpnStatus == VpnStatus.TEMPORARY_FAILOVER) {
                    "备选节点 · ${targetNode.name}"
                } else {
                    "已连接 · ${targetNode.name}"
                }
                updateState(vpnStatus, detail, nodeId)
                notification.update(
                    status = vpnStatus,
                    nodeName = targetNode.name,
                    upBps = lastUpBps,
                    downBps = lastDownBps,
                    showSpeed = currentState.androidSettings.showNotificationSpeed,
                    force = true
                )
            }
            appendLog(GlintLogLevel.INFO, "Node", "已切换节点: ${targetNode.name}")
        }
        return ok
    }

    private fun stopCoreLocked() {
        runCatching { logClient?.disconnect() }
        logClient = null
        runCatching { commandServer?.closeService() }
        runCatching { commandServer?.close() }
        commandServer = null
        runCatching { tunPfd?.close() }
        tunPfd = null
    }

    private fun ensureLibboxInitialized() {
        if (!libboxSetupDone.compareAndSet(false, true)) return
        val baseDir = File(filesDir, "libbox").apply { mkdirs() }
        val needFixStack = BuildConfig.DEBUG ||
            Build.VERSION.SDK_INT in Build.VERSION_CODES.N..Build.VERSION_CODES.N_MR1 ||
            Build.VERSION.SDK_INT >= Build.VERSION_CODES.P
        val opts = SetupOptions().apply {
            setBasePath(baseDir.absolutePath)
            setWorkingPath(filesDir.absolutePath)
            setTempPath(cacheDir.absolutePath)
            setFixAndroidStack(needFixStack)
            setLogMaxLines(MAX_LOG_BUFFER.toLong())
            setDebug(BuildConfig.DEBUG)
            setCrashReportSource("GlintBox")
            setAppVersion(BuildConfig.VERSION_NAME)
            setAppMarketingVersion(BuildConfig.VERSION_NAME)
        }
        Libbox.setup(opts)
    }

    private fun ensureCommandServerStarted(): CommandServer {
        commandServer?.let { return it }
        runCatching { Libbox.promoteOOMDraft() }
        runCatching { Libbox.discardPowerReportDraft() }
        val server = Libbox.newCommandServer(this, this)
        server.start()
        commandServer = server
        return server
    }

    private fun startLogClientIfNeeded() {
        if (logClient != null) return
        val opts = CommandClientOptions().apply {
            addCommand(Libbox.CommandLog)
        }
        val client = Libbox.newCommandClient(logClientHandler, opts)
        runCatching {
            client.connect()
            logClient = client
        }
    }

    private fun buildOverrideOptions(state: AppState): OverrideOptions {
        val opts = OverrideOptions()
        val androidCfg = state.androidSettings
        when (androidCfg.perAppProxyMode) {
            PerAppProxyMode.INCLUDE -> {
                val allowed = androidCfg.perAppPackages.filter { it.isNotBlank() && it != packageName }.distinct()
                if (allowed.isNotEmpty()) {
                    opts.setIncludePackage(KotlinStringIterator(allowed))
                } else {
                    opts.setExcludePackage(KotlinStringIterator(listOf(packageName)))
                }
            }

            PerAppProxyMode.EXCLUDE -> {
                val excluded = (androidCfg.perAppPackages.filter { it.isNotBlank() } + packageName).distinct()
                opts.setExcludePackage(KotlinStringIterator(excluded))
            }

            PerAppProxyMode.ALL -> {
                opts.setExcludePackage(KotlinStringIterator(listOf(packageName)))
            }
        }
        return opts
    }

    private fun stopForegroundCompat() {
        runCatching {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
                stopForeground(STOP_FOREGROUND_REMOVE)
            } else {
                @Suppress("DEPRECATION")
                stopForeground(true)
            }
        }
    }

    private fun persistConnectedFlag(connected: Boolean) {
        runCatching {
            val latest = configStore.loadState()
            if (latest.wasConnectedLastSession != connected) {
                configStore.saveState(latest.copy(wasConnectedLastSession = connected))
            }
        }
    }

    private fun resolveActiveNodeName(): String {
        val id = activeNodeId ?: currentState.activeNodeId
        return currentState.nodes.firstOrNull { it.id == id }?.name ?: "GlintBox"
    }

    // ---- libbox PlatformInterface implementation ----

    override fun localDNSTransport(): LocalDNSTransport = localResolver

    override fun usePlatformAutoDetectInterfaceControl(): Boolean = true

    override fun autoDetectInterfaceControl(fd: Int) {
        if (!protect(fd)) {
            appendLog(GlintLogLevel.DEBUG, "VPN", "protect($fd) 返回 false")
        }
    }

    override fun openTun(options: TunOptions?): Int {
        if (prepare(this) != null) {
            throw IllegalStateException("android: missing vpn permission")
        }
        val opts = options ?: throw IllegalArgumentException("TunOptions 为空")
        runCatching { tunPfd?.close() }
        tunPfd = null

        val builder = Builder()
            .setSession("GlintBox")
            .setMtu(opts.mtu.coerceIn(1280, 9000))

        var hasIpv4 = false
        var hasIpv6 = false

        val v4Addrs = opts.inet4Address
        while (v4Addrs.hasNext()) {
            val p = v4Addrs.next() ?: continue
            builder.addAddress(p.address(), p.prefix())
            hasIpv4 = true
        }

        val v6Addrs = opts.inet6Address
        while (v6Addrs.hasNext()) {
            val p = v6Addrs.next() ?: continue
            builder.addAddress(p.address(), p.prefix())
            hasIpv6 = true
        }

        if (opts.autoRoute) {
            if (opts.dnsMode?.value != Libbox.DNSModeDisabled) {
                runCatching {
                    val dnsIter = opts.dnsServerAddress
                    while (dnsIter.hasNext()) {
                        val dnsAddr = dnsIter.next()
                        if (!dnsAddr.isNullOrBlank()) {
                            builder.addDnsServer(dnsAddr)
                        }
                    }
                }
            }

            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                var addedExplicitV4 = false
                val v4Routes = opts.inet4RouteAddress
                while (v4Routes.hasNext()) {
                    val p = v4Routes.next() ?: continue
                    builder.addRoute(IpPrefix(InetAddress.getByName(p.address()), p.prefix()))
                    addedExplicitV4 = true
                }
                if (!addedExplicitV4 && hasIpv4) {
                    builder.addRoute("0.0.0.0", 0)
                }
                val v4Excludes = opts.inet4RouteExcludeAddress
                while (v4Excludes.hasNext()) {
                    val p = v4Excludes.next() ?: continue
                    builder.excludeRoute(IpPrefix(InetAddress.getByName(p.address()), p.prefix()))
                }

                var addedExplicitV6 = false
                val v6Routes = opts.inet6RouteAddress
                while (v6Routes.hasNext()) {
                    val p = v6Routes.next() ?: continue
                    builder.addRoute(IpPrefix(InetAddress.getByName(p.address()), p.prefix()))
                    addedExplicitV6 = true
                }
                if (!addedExplicitV6 && hasIpv6) {
                    builder.addRoute("::", 0)
                }
                val v6Excludes = opts.inet6RouteExcludeAddress
                while (v6Excludes.hasNext()) {
                    val p = v6Excludes.next() ?: continue
                    builder.excludeRoute(IpPrefix(InetAddress.getByName(p.address()), p.prefix()))
                }
            } else {
                val v4Ranges = opts.inet4RouteRange
                while (v4Ranges.hasNext()) {
                    val p = v4Ranges.next() ?: continue
                    builder.addRoute(p.address(), p.prefix())
                }
                val v6Ranges = opts.inet6RouteRange
                while (v6Ranges.hasNext()) {
                    val p = v6Ranges.next() ?: continue
                    builder.addRoute(p.address(), p.prefix())
                }
            }

            val includeList = readStringIterator(opts.includePackage)
            val excludeList = readStringIterator(opts.excludePackage)
            if (includeList.isNotEmpty()) {
                for (pkg in includeList) {
                    if (pkg == packageName) continue
                    runCatching { builder.addAllowedApplication(pkg) }
                }
            } else {
                for (pkg in (excludeList + packageName).distinct()) {
                    runCatching { builder.addDisallowedApplication(pkg) }
                }
            }
        } else {
            runCatching { builder.addDisallowedApplication(packageName) }
        }

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            builder.setMetered(false)
            if (opts.isHTTPProxyEnabled) {
                val bypass = readStringIterator(opts.httpProxyBypassDomain)
                builder.setHttpProxy(
                    ProxyInfo.buildDirectProxy(
                        opts.httpProxyServer,
                        opts.httpProxyServerPort,
                        bypass
                    )
                )
            }
        }

        if (currentState.androidSettings.allowBypassVpn) {
            builder.allowBypass()
        }

        val pfd = builder.establish() ?: throw IllegalStateException("VpnService.Builder.establish() 返回空句柄")
        tunPfd = pfd
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.LOLLIPOP_MR1) {
            runCatching { setUnderlyingNetworks(null) }
        }
        return pfd.fd
    }

    override fun findConnectionOwner(
        ipProtocol: Int,
        sourceAddress: String?,
        sourcePort: Int,
        destinationAddress: String?,
        destinationPort: Int
    ): ConnectionOwner {
        val owner = ConnectionOwner()
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return owner
        return runCatching {
            val connectivity = getSystemService(ConnectivityManager::class.java) ?: return owner
            val uid = connectivity.getConnectionOwnerUid(
                ipProtocol,
                InetSocketAddress(sourceAddress.orEmpty(), sourcePort),
                InetSocketAddress(destinationAddress.orEmpty(), destinationPort)
            )
            if (uid != Process.INVALID_UID) {
                owner.setUserId(uid)
                val pkgs = packageManager.getPackagesForUid(uid)?.toList().orEmpty()
                if (pkgs.isNotEmpty()) {
                    owner.setUserName(pkgs.first())
                    owner.setAndroidPackageNames(KotlinStringIterator(pkgs))
                }
            }
            owner
        }.getOrDefault(owner)
    }

    override fun startDefaultInterfaceMonitor(listener: InterfaceUpdateListener?) {
        DefaultNetworkMonitor.setListener(this, listener)
    }

    override fun closeDefaultInterfaceMonitor(listener: InterfaceUpdateListener?) {
        DefaultNetworkMonitor.setListener(this, null)
    }

    @Suppress("DEPRECATION")
    override fun getInterfaces(): NetworkInterfaceIterator {
        val result = mutableListOf<NetworkInterface>()
        val seenNames = hashSetOf<String>()
        val connectivity = getSystemService(ConnectivityManager::class.java)
        val sysByName = runCatching {
            java.net.NetworkInterface.getNetworkInterfaces()?.toList()?.associateBy { it.name }
        }.getOrNull() ?: emptyMap()

        if (connectivity != null) {
            val networks = runCatching { connectivity.allNetworks }.getOrNull().orEmpty()
            for (net in networks) {
                val linkProps = runCatching { connectivity.getLinkProperties(net) }.getOrNull() ?: continue
                val caps = runCatching { connectivity.getNetworkCapabilities(net) }.getOrNull() ?: continue
                if (caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) continue
                val name = linkProps.interfaceName?.takeIf { it.isNotBlank() } ?: continue
                if (name == myTunInterfaceName || !seenNames.add(name)) continue

                val cidrs = linkProps.linkAddresses.mapNotNull { la ->
                    val rawIp = la.address?.hostAddress?.substringBefore('%')?.trim() ?: return@mapNotNull null
                    if (rawIp.isEmpty()) null else "$rawIp/${la.prefixLength}"
                }

                val sysNi = sysByName[name]
                    ?: runCatching { java.net.NetworkInterface.getByName(name) }.getOrNull()

                var flags = 0
                if (caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)) {
                    flags = flags or OsConstants.IFF_UP or OsConstants.IFF_RUNNING or OsConstants.IFF_BROADCAST or OsConstants.IFF_MULTICAST
                }
                if (sysNi != null) {
                    runCatching {
                        if (sysNi.isUp) flags = flags or OsConstants.IFF_UP or OsConstants.IFF_RUNNING
                        if (sysNi.isLoopback) flags = flags or OsConstants.IFF_LOOPBACK
                        if (sysNi.isPointToPoint) flags = flags or OsConstants.IFF_POINTOPOINT
                        if (sysNi.supportsMulticast()) flags = flags or OsConstants.IFF_MULTICAST
                    }
                }

                val mtuVal = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    linkProps.mtu.takeIf { it > 0 } ?: runCatching { sysNi?.mtu }.getOrNull()?.takeIf { it > 0 } ?: 1500
                } else {
                    runCatching { sysNi?.mtu }.getOrNull()?.takeIf { it > 0 } ?: 1500
                }

                val libboxType = when {
                    caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) -> Libbox.InterfaceTypeWIFI
                    caps.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) -> Libbox.InterfaceTypeCellular
                    caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) -> Libbox.InterfaceTypeEthernet
                    else -> Libbox.InterfaceTypeOther
                }
                val dnsServers = linkProps.dnsServers.mapNotNull {
                    it.hostAddress?.substringBefore('%')?.trim()?.takeIf { s -> s.isNotEmpty() }
                }
                val gateways = linkProps.routes.mapNotNull { route ->
                    if (route.destination.prefixLength != 0) return@mapNotNull null
                    val gw = route.gateway ?: return@mapNotNull null
                    if (gw.isAnyLocalAddress) return@mapNotNull null
                    gw.hostAddress?.substringBefore('%')?.trim()?.takeIf { s -> s.isNotEmpty() }
                }
                val metered = !caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED)

                val iface = NetworkInterface().apply {
                    setIndex(DefaultNetworkMonitor.resolveInterfaceIndex(name))
                    setMTU(mtuVal)
                    setName(name)
                    setAddresses(KotlinStringIterator(cidrs))
                    setFlags(flags)
                    setType(libboxType)
                    setDNSServer(KotlinStringIterator(dnsServers))
                    setGateway(KotlinStringIterator(gateways))
                    setMetered(metered)
                }
                result.add(iface)
            }
        }
        return KotlinNetworkInterfaceIterator(result)
    }

    override fun underNetworkExtension(): Boolean = false

    override fun includeAllNetworks(): Boolean = false

    override fun readWIFIState(): WIFIState? = null

    override fun clearDNSCache() {}

    override fun sendNotification(notification: Notification?) {
        val title = notification?.title.orEmpty()
        val body = notification?.body.orEmpty()
        if (title.isNotBlank() || body.isNotBlank()) {
            appendLog(GlintLogLevel.INFO, "sing-box", "$title $body".trim())
        }
    }

    override fun cancelNotification(identifier: String?, typeID: Int) {}

    override fun startNeighborMonitor(listener: NeighborUpdateListener?) {}

    override fun closeNeighborMonitor(listener: NeighborUpdateListener?) {}

    override fun registerMyInterface(name: String?) {
        myTunInterfaceName = name.orEmpty()
    }

    override fun usePlatformShell(): Boolean = false

    override fun checkPlatformShell() {}

    override fun openShellSession(
        user: PlatformUser?,
        command: String?,
        environ: StringIterator?,
        term: String?,
        rows: Int,
        cols: Int
    ): ShellSession = throw UnsupportedOperationException("Platform shell is unsupported on Android")

    override fun lookupUser(username: String?): PlatformUser =
        throw UnsupportedOperationException("User lookup is unsupported on Android")

    override fun lookupSFTPServer(): String =
        throw UnsupportedOperationException("SFTP server lookup is unsupported on Android")

    override fun readSystemSSHHostKey(): String =
        throw UnsupportedOperationException("SSH host key is unsupported on Android")

    override fun tailscaleHostname(): String = ""

    override fun usePlatformBridge(): Boolean = false

    override fun createBridge(options: BridgeOptions?): BridgeSession =
        throw UnsupportedOperationException("Platform bridge is unsupported on Android")

    // ---- libbox CommandServerHandler implementation ----

    override fun serviceStop() {
        serviceScope.launch { stopVpnInternal() }
    }

    override fun serviceReload() {
        serviceScope.launch { startOrReloadInternal(isReload = true) }
    }

    override fun getSystemProxyStatus(): SystemProxyStatus =
        SystemProxyStatus().apply {
            setAvailable(false)
            setEnabled(false)
        }

    override fun setSystemProxyEnabled(enabled: Boolean) {}

    override fun triggerNativeCrash() {}

    override fun writeDebugMessage(message: String?) {
        val text = message?.trim().orEmpty()
        if (text.isNotEmpty()) {
            appendLog(GlintLogLevel.DEBUG, "sing-box", text)
        }
    }

    override fun connectSSHAgent(): Int = -1

    // ---- Helpers & AIDL Broadcasts ----

    private fun updateState(status: VpnStatus, detail: String, nodeId: String?) {
        vpnStatus = status
        statusDetail = detail
        if (!nodeId.isNullOrBlank()) {
            activeNodeId = nodeId
        }
        VpnBridge.publishState(status, detail, activeNodeId)
        val selfPid = Process.myPid()
        synchronized(callbackLock) {
            val count = callbacks.beginBroadcast()
            try {
                for (i in 0 until count) {
                    val cookiePid = callbacks.getBroadcastCookie(i) as? Int
                    if (cookiePid == selfPid) continue
                    runCatching {
                        callbacks.getBroadcastItem(i).onStateChanged(status.name, detail, activeNodeId.orEmpty())
                    }
                }
            } finally {
                callbacks.finishBroadcast()
            }
        }
    }

    private fun broadcastTraffic(upBps: Long, downBps: Long, totalUp: Long, totalDown: Long) {
        VpnBridge.publishTraffic(upBps, downBps, totalUp, totalDown)
        val selfPid = Process.myPid()
        synchronized(callbackLock) {
            val count = callbacks.beginBroadcast()
            try {
                for (i in 0 until count) {
                    val cookiePid = callbacks.getBroadcastCookie(i) as? Int
                    if (cookiePid == selfPid) continue
                    runCatching {
                        callbacks.getBroadcastItem(i).onTrafficUpdated(upBps, downBps, totalUp, totalDown)
                    }
                }
            } finally {
                callbacks.finishBroadcast()
            }
        }
    }

    private fun appendLog(level: GlintLogLevel, source: String, rawMessage: String) {
        val clean = LogRedactor.redact(rawMessage, currentState)
        val entry = LogEntryItem(
            timestamp = System.currentTimeMillis(),
            level = level,
            source = source,
            message = clean
        )
        synchronized(logLock) {
            if (logBuffer.size >= MAX_LOG_BUFFER) {
                logBuffer.removeFirst()
            }
            logBuffer.addLast(entry)
        }
        VpnBridge.publishLog(entry)
        val selfPid = Process.myPid()
        synchronized(callbackLock) {
            val count = callbacks.beginBroadcast()
            try {
                for (i in 0 until count) {
                    val cookiePid = callbacks.getBroadcastCookie(i) as? Int
                    if (cookiePid == selfPid) continue
                    runCatching {
                        callbacks.getBroadcastItem(i).onLogAppended(entry.timestamp, entry.level.name, entry.source, entry.message)
                    }
                }
            } finally {
                callbacks.finishBroadcast()
            }
        }
    }

    private fun mapLibboxLogLevel(level: Int): GlintLogLevel = when {
        level <= 2 -> GlintLogLevel.ERROR
        level == 3 -> GlintLogLevel.WARN
        level == 4 -> GlintLogLevel.INFO
        else -> GlintLogLevel.DEBUG
    }

    private fun readStringIterator(iterator: StringIterator?): List<String> {
        if (iterator == null) return emptyList()
        val list = mutableListOf<String>()
        while (iterator.hasNext()) {
            val value = iterator.next()
            if (!value.isNullOrBlank()) {
                list.add(value)
            }
        }
        return list
    }

    private class KotlinStringIterator(private val items: List<String>) : StringIterator {
        private var index = 0
        override fun len(): Int = items.size
        override fun hasNext(): Boolean = index < items.size
        override fun next(): String = if (index < items.size) items[index++] else ""
    }

    private class KotlinNetworkInterfaceIterator(private val items: List<NetworkInterface>) : NetworkInterfaceIterator {
        private var index = 0
        override fun hasNext(): Boolean = index < items.size
        override fun next(): NetworkInterface? = if (index < items.size) items[index++] else null
    }
}