package com.glintbox.android.service

import com.glintbox.android.core.runtime.ClashApiClient
import com.glintbox.android.model.AppState
import com.glintbox.android.model.GlintLogLevel
import com.glintbox.android.model.VpnStatus
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock

/**
 * Monitors tunnel health, physical network switches (Wi-Fi <-> 5G), and Doze state
 * inside the :bg process, driving exponential-backoff recovery and optional temporary failover.
 */
class AndroidReconnectSupervisor(
    private val getState: () -> AppState,
    private val getCurrentActiveNodeId: () -> String?,
    private val getStatus: () -> VpnStatus,
    private val clashApi: ClashApiClient,
    private val onResetNetwork: () -> Unit,
    private val onReloadCore: suspend () -> Boolean,
    private val onSwitchNodeRuntime: suspend (String) -> Boolean,
    private val onStatusChanged: (VpnStatus, String, String?) -> Unit,
    private val onLog: (GlintLogLevel, String, String) -> Unit
) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val recoveryMutex = Mutex()
    private val backoffSeconds = longArrayOf(1L, 2L, 5L, 10L, 20L, 30L)

    @Volatile
    private var monitorJob: Job? = null

    @Volatile
    private var switchJob: Job? = null

    @Volatile
    private var isPaused = false

    @Volatile
    private var lastTrafficActiveMs = 0L

    @Volatile
    private var consecutiveFailures = 0

    @Volatile
    private var backoffIndex = 0

    @Volatile
    private var originalNodeId: String? = null

    @Volatile
    private var isTemporaryFailover = false

    fun start() {
        stop()
        consecutiveFailures = 0
        backoffIndex = 0
        lastTrafficActiveMs = System.currentTimeMillis()
        monitorJob = scope.launch {
            while (isActive) {
                val cfg = getState().reconnect
                val intervalMs = cfg.probeIntervalSeconds.coerceIn(10, 120) * 1000L
                delay(intervalMs)
                if (!isActive) break
                runPeriodicCheck()
            }
        }
    }

    fun stop() {
        monitorJob?.cancel()
        monitorJob = null
        switchJob?.cancel()
        switchJob = null
        consecutiveFailures = 0
        backoffIndex = 0
        originalNodeId = null
        isTemporaryFailover = false
    }

    fun destroy() {
        stop()
        scope.cancel()
    }

    fun setPaused(paused: Boolean) {
        isPaused = paused
    }

    fun notifyTrafficActive() {
        lastTrafficActiveMs = System.currentTimeMillis()
    }

    fun onPhysicalNetworkSwitched(newInterfaceName: String?) {
        val status = getStatus()
        if (status == VpnStatus.DISCONNECTED || status == VpnStatus.STOPPING || isPaused) return

        switchJob?.cancel()
        switchJob = scope.launch {
            // Debounce rapid connectivity callbacks during Wi-Fi <-> Cellular handoff
            delay(600L)
            onResetNetwork()
            val ifaceLabel = newInterfaceName ?: "未知接口"
            onLog(
                GlintLogLevel.INFO,
                "Reconnect",
                "触发重连检测（物理网络切换: $ifaceLabel），已重置底层套接字并校验连通性"
            )
            val state = getState()
            if (!state.reconnect.autoReconnectEnabled || state.nodes.isEmpty()) return@launch
            val probeUrl = state.reconnect.probeUrl.ifBlank { state.latencyTestUrl }
            val delayMs = clashApi.testDelay("proxy", probeUrl, 5000)
            if (delayMs > 0) {
                consecutiveFailures = 0
                backoffIndex = 0
                onLog(GlintLogLevel.INFO, "Reconnect", "物理网络切换后连通性校验通过 (${delayMs}ms)，无需重载核心")
            } else {
                handleProbeFailure("物理网络切换 ($ifaceLabel)")
            }
        }
    }

    private suspend fun runPeriodicCheck() {
        val status = getStatus()
        if (isPaused || (status != VpnStatus.CONNECTED && status != VpnStatus.TEMPORARY_FAILOVER)) {
            return
        }
        val state = getState()
        if (!state.reconnect.autoReconnectEnabled || state.nodes.isEmpty()) return

        val probeUrl = state.reconnect.probeUrl.ifBlank { state.latencyTestUrl }
        if (isTemporaryFailover) {
            tryRestoreOriginalNode(state, probeUrl)
        }

        // Skip active probing while payload traffic is actively flowing unless already degraded
        if (consecutiveFailures == 0 && System.currentTimeMillis() - lastTrafficActiveMs < 15_000L) {
            return
        }

        val delayMs = clashApi.testDelay("proxy", probeUrl, 5000)
        if (delayMs > 0) {
            if (consecutiveFailures > 0) {
                onLog(GlintLogLevel.INFO, "Reconnect", "隧道健康检查恢复 (${delayMs}ms)")
            }
            consecutiveFailures = 0
            backoffIndex = 0
        } else {
            handleProbeFailure("定时健康巡检超时")
        }
    }

    private suspend fun tryRestoreOriginalNode(state: AppState, probeUrl: String) {
        val origId = originalNodeId ?: return
        val origNode = state.nodes.firstOrNull { it.id == origId }
        if (origNode == null) {
            isTemporaryFailover = false
            originalNodeId = null
            return
        }
        val origDelay = clashApi.testDelay(origNode.tag, probeUrl, 4000)
        if (origDelay > 0 && onSwitchNodeRuntime(origNode.id)) {
            isTemporaryFailover = false
            originalNodeId = null
            consecutiveFailures = 0
            backoffIndex = 0
            onStatusChanged(VpnStatus.CONNECTED, "已恢复主节点 · ${origNode.name}", origNode.id)
            onLog(GlintLogLevel.INFO, "Reconnect", "主节点 ${origNode.name} 已恢复 (${origDelay}ms)，已切回")
        }
    }

    private suspend fun handleProbeFailure(triggerReason: String) = recoveryMutex.withLock {
        val state = getState()
        val status = getStatus()
        if (!state.reconnect.autoReconnectEnabled ||
            status == VpnStatus.DISCONNECTED ||
            status == VpnStatus.STOPPING ||
            isPaused
        ) {
            return@withLock
        }

        consecutiveFailures++
        onLog(
            GlintLogLevel.WARN,
            "Reconnect",
            "触发重连检测（触发原因: $triggerReason，连续失败第 $consecutiveFailures 次），重置套接字后重测..."
        )

        val probeUrl = state.reconnect.probeUrl.ifBlank { state.latencyTestUrl }
        onResetNetwork()
        val waitSec = backoffSeconds[backoffIndex.coerceIn(0, backoffSeconds.lastIndex)]
        backoffIndex = (backoffIndex + 1).coerceAtMost(backoffSeconds.lastIndex)
        delay(waitSec * 1000L)

        if (clashApi.testDelay("proxy", probeUrl, 5000) > 0) {
            consecutiveFailures = 0
            backoffIndex = 0
            onLog(GlintLogLevel.INFO, "Reconnect", "重置套接字后连通性已恢复（原触发原因: $triggerReason）")
            return@withLock
        }

        if (state.reconnect.enableTemporaryFailover &&
            consecutiveFailures >= state.reconnect.failoverThreshold &&
            !isTemporaryFailover &&
            state.nodes.size > 1
        ) {
            val activeId = getCurrentActiveNodeId()
            val candidates = state.nodes
                .filter { it.id != activeId }
                .sortedWith(compareBy({ (it.lastLatencyMs ?: Int.MAX_VALUE).let { ms -> if (ms > 0) ms else Int.MAX_VALUE } }))
                .take(4)

            for (candidate in candidates) {
                val probe = clashApi.testDelay(candidate.tag, probeUrl, 4000)
                if (probe > 0) {
                    if (originalNodeId == null) originalNodeId = activeId
                    if (onSwitchNodeRuntime(candidate.id)) {
                        isTemporaryFailover = true
                        consecutiveFailures = 0
                        backoffIndex = 0
                        onStatusChanged(
                            VpnStatus.TEMPORARY_FAILOVER,
                            "备选节点 · ${candidate.name} (${probe}ms)",
                            candidate.id
                        )
                        onLog(
                            GlintLogLevel.WARN,
                            "Reconnect",
                            "触发备选节点切换（触发原因: $triggerReason，连续失败 $consecutiveFailures 次）：主节点不可用，已临时切换至 ${candidate.name} (${probe}ms)"
                        )
                        return@withLock
                    }
                }
            }
        }

        if (consecutiveFailures >= 2) {
            onStatusChanged(VpnStatus.RECONNECTING, "正在重连核心...", getCurrentActiveNodeId())
            onLog(
                GlintLogLevel.ERROR,
                "Reconnect",
                "触发自动重连核心（触发原因: $triggerReason，连续失败 $consecutiveFailures 次）"
            )
            val ok = onReloadCore()
            if (ok) {
                consecutiveFailures = 0
                backoffIndex = 0
                onLog(GlintLogLevel.INFO, "Reconnect", "自动重连核心成功（触发原因: $triggerReason）")
            } else {
                onLog(GlintLogLevel.ERROR, "Reconnect", "自动重连核心未成功（触发原因: $triggerReason），等待下次重试")
            }
        }
    }
}