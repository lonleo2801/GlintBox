package com.glintbox.android.service

import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.ServiceConnection
import android.os.IBinder
import androidx.core.content.ContextCompat
import com.glintbox.android.model.GlintLogLevel
import com.glintbox.android.model.LogEntryItem
import com.glintbox.android.model.RoutingMode
import com.glintbox.android.model.TrafficSample
import com.glintbox.android.model.VpnStatus
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.longOrNull

object VpnBridge {
    const val ACTION_BIND_UI = "com.glintbox.android.BIND_UI"
    const val ACTION_START = "com.glintbox.android.START_VPN"
    const val ACTION_STOP = "com.glintbox.android.STOP_VPN"

    private val jsonParser = Json { ignoreUnknownKeys = true }
    private val bridgeScope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    private val logsWriteLock = Any()

    @Volatile
    private var startingWatchdogJob: Job? = null

    private val _vpnStatus = MutableStateFlow(VpnStatus.DISCONNECTED)
    val vpnStatus: StateFlow<VpnStatus> = _vpnStatus.asStateFlow()

    private val _statusDetail = MutableStateFlow("未连接")
    val statusDetail: StateFlow<String> = _statusDetail.asStateFlow()

    private val _activeNodeIdFromService = MutableStateFlow<String?>(null)
    val activeNodeIdFromService: StateFlow<String?> = _activeNodeIdFromService.asStateFlow()

    private val _traffic = MutableStateFlow(TrafficSample())
    val traffic: StateFlow<TrafficSample> = _traffic.asStateFlow()

    private val _speedHistory = MutableStateFlow<List<TrafficSample>>(emptyList())
    val speedHistory: StateFlow<List<TrafficSample>> = _speedHistory.asStateFlow()

    private val _logs = MutableStateFlow<List<LogEntryItem>>(emptyList())
    val logs: StateFlow<List<LogEntryItem>> = _logs.asStateFlow()

    private val _reconnectLogs = MutableStateFlow<List<LogEntryItem>>(emptyList())
    val reconnectLogs: StateFlow<List<LogEntryItem>> = _reconnectLogs.asStateFlow()

    @Volatile
    private var service: IGlintService? = null

    @Volatile
    private var bound = false

    private val callback = object : IGlintCallback.Stub() {
        override fun onStateChanged(status: String?, detail: String?, activeNodeId: String?) {
            val parsed = runCatching { VpnStatus.valueOf(status ?: "DISCONNECTED") }.getOrDefault(VpnStatus.DISCONNECTED)
            publishState(parsed, detail ?: parsed.label, activeNodeId)
        }

        override fun onTrafficUpdated(upBytesPerSec: Long, downBytesPerSec: Long, totalUpBytes: Long, totalDownBytes: Long) {
            publishTraffic(upBytesPerSec, downBytesPerSec, totalUpBytes, totalDownBytes)
        }

        override fun onLogAppended(timestamp: Long, level: String?, source: String?, message: String?) {
            val lvl = runCatching { GlintLogLevel.valueOf(level ?: "INFO") }.getOrDefault(GlintLogLevel.INFO)
            publishLog(
                LogEntryItem(
                    timestamp = timestamp,
                    level = lvl,
                    source = source ?: "Core",
                    message = message.orEmpty()
                )
            )
        }
    }

    private val connection = object : ServiceConnection {
        override fun onServiceConnected(name: ComponentName?, binder: IBinder?) {
            val svc = IGlintService.Stub.asInterface(binder)
            service = svc
            runCatching {
                svc.registerCallback(callback)
                val statusName = svc.status
                val detail = svc.statusDetail
                val activeId = svc.activeNodeId
                val parsed = runCatching { VpnStatus.valueOf(statusName) }.getOrDefault(VpnStatus.DISCONNECTED)
                // Do not clobber in-progress starting state if service hasn't processed onStartCommand yet
                if (!(parsed == VpnStatus.DISCONNECTED && _vpnStatus.value == VpnStatus.STARTING)) {
                    publishState(parsed, detail ?: parsed.label, activeId)
                }
                loadRecentLogs(svc.recentLogsJson)
            }
        }

        override fun onServiceDisconnected(name: ComponentName?) {
            service = null
            bound = false
            publishState(VpnStatus.DISCONNECTED, "后台服务已断开", null)
        }
    }

    internal fun publishState(status: VpnStatus, detail: String, activeNodeId: String?) {
        if (status != VpnStatus.STARTING) {
            startingWatchdogJob?.cancel()
            startingWatchdogJob = null
        }
        _vpnStatus.value = status
        _statusDetail.value = detail
        if (!activeNodeId.isNullOrBlank()) {
            _activeNodeIdFromService.value = activeNodeId
        }
        if (status == VpnStatus.DISCONNECTED || status == VpnStatus.FAULTED) {
            _traffic.value = TrafficSample()
        }
    }

    internal fun publishTraffic(upBytesPerSec: Long, downBytesPerSec: Long, totalUpBytes: Long, totalDownBytes: Long) {
        val sample = TrafficSample(
            uploadBytesPerSec = upBytesPerSec,
            downloadBytesPerSec = downBytesPerSec,
            totalUploadBytes = totalUpBytes,
            totalDownloadBytes = totalDownBytes,
            timestamp = System.currentTimeMillis()
        )
        _traffic.value = sample
        _speedHistory.value = (_speedHistory.value + sample).takeLast(60)
    }

    internal fun isReconnectLog(entry: LogEntryItem): Boolean =
        entry.source.equals("Reconnect", ignoreCase = true) ||
            entry.source.equals("AutoReconnect", ignoreCase = true)

    internal fun publishLog(entry: LogEntryItem) {
        synchronized(logsWriteLock) {
            _logs.value = (_logs.value + entry).takeLast(500)
            if (isReconnectLog(entry)) {
                _reconnectLogs.value = (_reconnectLogs.value + entry).takeLast(5000)
            }
        }
    }

    fun bind(context: Context) {
        if (bound && service != null) return
        val appCtx = context.applicationContext
        val intent = Intent(appCtx, GlintVpnService::class.java).apply {
            action = ACTION_BIND_UI
        }
        bound = runCatching {
            appCtx.bindService(intent, connection, Context.BIND_AUTO_CREATE)
        }.getOrDefault(false)
    }

    fun startVpn(context: Context) {
        val appCtx = context.applicationContext
        bind(appCtx)
        startingWatchdogJob?.cancel()
        publishState(VpnStatus.STARTING, "正在启动隧道...", null)
        appendLocalLog(GlintLogLevel.INFO, "VPN", "请求启动 VPN 服务...")

        startingWatchdogJob = bridgeScope.launch {
            delay(20_000L)
            if (_vpnStatus.value == VpnStatus.STARTING) {
                val hint = "启动超时（20s），请点击「查看日志排查原因」，或在手机「应用启动管理」关闭自动管理后重试"
                appendLocalLog(GlintLogLevel.ERROR, "VPN", hint)
                publishState(VpnStatus.FAULTED, hint, null)
            }
        }

        val intent = Intent(appCtx, GlintVpnService::class.java).apply {
            action = ACTION_START
        }
        try {
            ContextCompat.startForegroundService(appCtx, intent)
        } catch (e: Exception) {
            val msg = "系统阻止启动后台 VPN 服务: ${e.message ?: e.javaClass.simpleName}"
            appendLocalLog(GlintLogLevel.ERROR, "VPN", msg)
            publishState(VpnStatus.FAULTED, msg, null)
        }
    }

    fun stopVpn(context: Context) {
        val appCtx = context.applicationContext
        startingWatchdogJob?.cancel()
        startingWatchdogJob = null
        GlintVpnService.requestStopIfRunning()
        val svc = service
        if (svc != null) {
            runCatching { svc.stopVpn() }
        }
        appCtx.sendBroadcast(Intent(ACTION_STOP).setPackage(appCtx.packageName))
    }

    fun reloadConfig() {
        runCatching { service?.reloadConfig() }
    }

    fun switchNode(nodeId: String): Boolean {
        return runCatching { service?.switchNode(nodeId) == true }.getOrDefault(false)
    }

    fun switchMode(mode: RoutingMode): Boolean {
        return runCatching { service?.switchMode(mode.name) == true }.getOrDefault(false)
    }

    fun appendLocalLog(level: GlintLogLevel, source: String, message: String) {
        publishLog(LogEntryItem(System.currentTimeMillis(), level, source, message))
    }

    fun clearLogs() {
        synchronized(logsWriteLock) {
            _logs.value = emptyList()
        }
    }

    private fun loadRecentLogs(jsonStr: String?) {
        if (jsonStr.isNullOrBlank()) return
        runCatching {
            val arr = jsonParser.parseToJsonElement(jsonStr) as? JsonArray ?: return
            val parsed = arr.mapNotNull { el ->
                val obj = el as? JsonObject ?: return@mapNotNull null
                LogEntryItem(
                    timestamp = (obj["ts"] as? JsonPrimitive)?.longOrNull ?: System.currentTimeMillis(),
                    level = runCatching {
                        GlintLogLevel.valueOf((obj["lvl"] as? JsonPrimitive)?.content ?: "INFO")
                    }.getOrDefault(GlintLogLevel.INFO),
                    source = (obj["src"] as? JsonPrimitive)?.content ?: "Core",
                    message = (obj["msg"] as? JsonPrimitive)?.content.orEmpty()
                )
            }
            if (parsed.isNotEmpty()) {
                synchronized(logsWriteLock) {
                    if (_logs.value.isEmpty()) {
                        _logs.value = parsed.takeLast(500)
                    }
                    val reconnectParsed = parsed.filter(::isReconnectLog)
                    if (reconnectParsed.isNotEmpty() && _reconnectLogs.value.isEmpty()) {
                        _reconnectLogs.value = reconnectParsed.takeLast(5000)
                    }
                }
            }
        }
    }
}
