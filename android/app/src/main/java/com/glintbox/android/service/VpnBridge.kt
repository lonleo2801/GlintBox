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
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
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

    @Volatile
    private var service: IGlintService? = null

    @Volatile
    private var bound = false

    private val callback = object : IGlintCallback.Stub() {
        override fun onStateChanged(status: String?, detail: String?, activeNodeId: String?) {
            val parsed = runCatching { VpnStatus.valueOf(status ?: "DISCONNECTED") }.getOrDefault(VpnStatus.DISCONNECTED)
            _vpnStatus.value = parsed
            _statusDetail.value = detail ?: parsed.label
            if (!activeNodeId.isNullOrBlank()) {
                _activeNodeIdFromService.value = activeNodeId
            }
            if (parsed == VpnStatus.DISCONNECTED) {
                _traffic.value = TrafficSample()
            }
        }

        override fun onTrafficUpdated(upBytesPerSec: Long, downBytesPerSec: Long, totalUpBytes: Long, totalDownBytes: Long) {
            val sample = TrafficSample(
                uploadBytesPerSec = upBytesPerSec,
                downloadBytesPerSec = downBytesPerSec,
                totalUploadBytes = totalUpBytes,
                totalDownloadBytes = totalDownBytes,
                timestamp = System.currentTimeMillis()
            )
            _traffic.value = sample
            val next = (_speedHistory.value + sample).takeLast(60)
            _speedHistory.value = next
        }

        override fun onLogAppended(timestamp: Long, level: String?, source: String?, message: String?) {
            val lvl = runCatching { GlintLogLevel.valueOf(level ?: "INFO") }.getOrDefault(GlintLogLevel.INFO)
            val entry = LogEntryItem(
                timestamp = timestamp,
                level = lvl,
                source = source ?: "Core",
                message = message.orEmpty()
            )
            _logs.value = (_logs.value + entry).takeLast(500)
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
                _vpnStatus.value = runCatching { VpnStatus.valueOf(statusName) }.getOrDefault(VpnStatus.DISCONNECTED)
                _statusDetail.value = detail ?: _vpnStatus.value.label
                if (!activeId.isNullOrBlank()) {
                    _activeNodeIdFromService.value = activeId
                }
                loadRecentLogs(svc.recentLogsJson)
            }
        }

        override fun onServiceDisconnected(name: ComponentName?) {
            service = null
            _vpnStatus.value = VpnStatus.DISCONNECTED
            _statusDetail.value = "后台服务已断开"
        }
    }

    fun bind(context: Context) {
        if (bound) return
        val appCtx = context.applicationContext
        val intent = Intent(appCtx, GlintVpnService::class.java).apply {
            action = ACTION_BIND_UI
        }
        bound = appCtx.bindService(intent, connection, Context.BIND_AUTO_CREATE)
    }

    fun startVpn(context: Context) {
        val appCtx = context.applicationContext
        bind(appCtx)
        _vpnStatus.value = VpnStatus.STARTING
        _statusDetail.value = "正在启动隧道..."
        val intent = Intent(appCtx, GlintVpnService::class.java).apply {
            action = ACTION_START
        }
        ContextCompat.startForegroundService(appCtx, intent)
    }

    fun stopVpn(context: Context) {
        val appCtx = context.applicationContext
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
        val entry = LogEntryItem(System.currentTimeMillis(), level, source, message)
        _logs.value = (_logs.value + entry).takeLast(500)
    }

    fun clearLogs() {
        _logs.value = emptyList()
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
                _logs.value = parsed.takeLast(500)
            }
        }
    }
}
