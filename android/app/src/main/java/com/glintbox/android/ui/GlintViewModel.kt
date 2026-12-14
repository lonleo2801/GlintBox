package com.glintbox.android.ui

import android.app.Application
import android.content.pm.ApplicationInfo
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.glintbox.android.GlintBoxApp
import com.glintbox.android.core.config.RuleSimulator
import com.glintbox.android.core.parser.ShareLinkParser
import com.glintbox.android.core.parser.SingBoxJsonImporter
import com.glintbox.android.core.parser.SubscriptionFetchResult
import com.glintbox.android.core.parser.SubscriptionFetcher
import com.glintbox.android.core.parser.SubscriptionNodeMerger
import com.glintbox.android.core.runtime.AppReleaseInfo
import com.glintbox.android.core.runtime.AppUpdateCheckResult
import com.glintbox.android.core.runtime.AppUpdaterService
import com.glintbox.android.core.runtime.ClashApiClient
import com.glintbox.android.core.runtime.LogRedactor
import com.glintbox.android.core.storage.BackupService
import com.glintbox.android.model.ActiveConnectionItem
import com.glintbox.android.model.AndroidSettings
import com.glintbox.android.model.AppState
import com.glintbox.android.model.AppThemePreference
import com.glintbox.android.model.BackupImportMode
import com.glintbox.android.model.ConfigProfileMode
import com.glintbox.android.model.CustomRule
import com.glintbox.android.model.DnsOverrideConfig
import com.glintbox.android.model.GlintLogLevel
import com.glintbox.android.model.NodeProfile
import com.glintbox.android.model.PerAppProxyMode
import com.glintbox.android.model.RawProfileConfig
import com.glintbox.android.model.ReconnectConfig
import com.glintbox.android.model.RoutingMode
import com.glintbox.android.model.RuleTestInput
import com.glintbox.android.model.RuleTestResult
import com.glintbox.android.model.SubscriptionProfile
import com.glintbox.android.model.VpnStatus
import com.glintbox.android.remote.LanDiscoveryClient
import com.glintbox.android.remote.PairedHostRecord
import com.glintbox.android.remote.RelayHostPresence
import com.glintbox.android.remote.RelaySettings
import com.glintbox.android.remote.RelaySignalingClient
import com.glintbox.android.remote.RemoteKeyStore
import com.glintbox.android.remote.RemotePairingOffer
import com.glintbox.android.remote.RemoteSessionClient
import com.glintbox.android.remote.RemoteTrustStore
import com.glintbox.android.service.VpnBridge
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext
import java.io.File
import java.net.InetSocketAddress
import java.net.Socket
import java.time.Instant

data class InstalledAppInfo(
    val packageName: String,
    val label: String,
    val isSystem: Boolean
)

class GlintViewModel(application: Application) : AndroidViewModel(application) {
    private val app = application as GlintBoxApp
    private val store = app.configStore
    private val ruleSetManager = app.ruleSetManager
    private val clashApi = ClashApiClient()

    private val _appState = MutableStateFlow(store.loadState())
    val appState: StateFlow<AppState> = _appState.asStateFlow()

    val vpnStatus = VpnBridge.vpnStatus
    val statusDetail = VpnBridge.statusDetail
    val traffic = VpnBridge.traffic
    val speedHistory = VpnBridge.speedHistory
    val logs = VpnBridge.logs
    val reconnectLogs = VpnBridge.reconnectLogs

    private val _connections = MutableStateFlow<List<ActiveConnectionItem>>(emptyList())
    val connections: StateFlow<List<ActiveConnectionItem>> = _connections.asStateFlow()

    private val _connectionsTotals = MutableStateFlow(0L to 0L)
    val connectionsTotals: StateFlow<Pair<Long, Long>> = _connectionsTotals.asStateFlow()

    private val _installedApps = MutableStateFlow<List<InstalledAppInfo>>(emptyList())
    val installedApps: StateFlow<List<InstalledAppInfo>> = _installedApps.asStateFlow()

    private val _isBusy = MutableStateFlow(false)
    val isBusy: StateFlow<Boolean> = _isBusy.asStateFlow()

    private val _bannerMessage = MutableStateFlow<String?>(null)
    val bannerMessage: StateFlow<String?> = _bannerMessage.asStateFlow()

    private val _updateResult = MutableStateFlow<AppUpdateCheckResult?>(null)
    val updateResult: StateFlow<AppUpdateCheckResult?> = _updateResult.asStateFlow()

    private val _updateProgress = MutableStateFlow<Pair<Long, Long>?>(null)
    val updateProgress: StateFlow<Pair<Long, Long>?> = _updateProgress.asStateFlow()

    private val _updateDownloadError = MutableStateFlow<String?>(null)
    val updateDownloadError: StateFlow<String?> = _updateDownloadError.asStateFlow()

    private var connectionPollingJob: Job? = null
    private var autoCheckedUpdateOnce = false

    private val remoteKeyStore = RemoteKeyStore(app)
    private val remoteTrustStore = RemoteTrustStore(app)
    private val lanDiscoveryClient = LanDiscoveryClient(app)
    val remoteSessionClient = RemoteSessionClient(app, remoteKeyStore, remoteTrustStore)

    val remotePairedHosts = remoteTrustStore.hosts
    val remoteRelaySettings = remoteTrustStore.relaySettings
    val remoteDiscoveredHosts = lanDiscoveryClient.discoveredHosts
    val remoteScanning = lanDiscoveryClient.isScanning
    val remoteSessionState = remoteSessionClient.uiState

    private val _remoteWanPresences = MutableStateFlow<Map<String, RelayHostPresence>>(emptyMap())
    val remoteWanPresences: StateFlow<Map<String, RelayHostPresence>> = _remoteWanPresences.asStateFlow()

    private val _remoteRelayTestResult = MutableStateFlow<String?>(null)
    val remoteRelayTestResult: StateFlow<String?> = _remoteRelayTestResult.asStateFlow()

    private val _remoteTestingRelay = MutableStateFlow(false)
    val remoteTestingRelay: StateFlow<Boolean> = _remoteTestingRelay.asStateFlow()

    init {
        VpnBridge.bind(app)
        clashApi.configure(_appState.value.clashApiPort, _appState.value.clashApiSecret)

        viewModelScope.launch {
            VpnBridge.activeNodeIdFromService.collect { svcNodeId ->
                if (!svcNodeId.isNullOrBlank() && svcNodeId != _appState.value.activeNodeId) {
                    val exists = _appState.value.nodes.any { it.id == svcNodeId }
                    if (exists) {
                        _appState.value = _appState.value.copy(activeNodeId = svcNodeId)
                    }
                }
            }
        }

        viewModelScope.launch {
            delay(1200)
            if (_appState.value.autoCheckAppUpdates && !autoCheckedUpdateOnce) {
                autoCheckedUpdateOnce = true
                checkForUpdates(manual = false)
            }
        }

        viewModelScope.launch {
            VpnBridge.vpnStatus.collect { status ->
                if (status == VpnStatus.CONNECTED &&
                    _appState.value.autoCheckAppUpdates &&
                    _updateResult.value?.success != true
                ) {
                    delay(2000)
                    autoCheckedUpdateOnce = true
                    checkForUpdates(manual = false)
                }
            }
        }
    }

    fun clearBanner() {
        _bannerMessage.value = null
    }

    fun showBanner(message: String) {
        _bannerMessage.value = message
    }

    private fun updateState(reloadVpnIfConnected: Boolean = false, transform: (AppState) -> AppState) {
        val next = transform(_appState.value)
        _appState.value = next
        store.saveState(next)
        clashApi.configure(next.clashApiPort, next.clashApiSecret)
        if (reloadVpnIfConnected && isVpnRunning()) {
            VpnBridge.reloadConfig()
        }
    }

    fun isVpnRunning(): Boolean {
        val s = vpnStatus.value
        return s == VpnStatus.CONNECTED || s == VpnStatus.STARTING ||
            s == VpnStatus.RECONNECTING || s == VpnStatus.TEMPORARY_FAILOVER
    }

    fun startVpn() {
        val st = _appState.value
        if (st.profileMode == ConfigProfileMode.MANAGED && st.nodes.isEmpty()) {
            _bannerMessage.value = "请先导入或添加一个代理节点"
            return
        }
        if (st.profileMode == ConfigProfileMode.MANAGED && st.activeNodeId.isNullOrBlank() && st.nodes.isNotEmpty()) {
            updateState { it.copy(activeNodeId = it.nodes.first().id) }
        }
        VpnBridge.startVpn(app)
    }

    fun stopVpn() {
        VpnBridge.stopVpn(app)
    }

    fun selectNode(nodeId: String) {
        val exists = _appState.value.nodes.any { it.id == nodeId }
        if (!exists) return
        updateState { it.copy(activeNodeId = nodeId, profileMode = ConfigProfileMode.MANAGED) }
        if (isVpnRunning()) {
            viewModelScope.launch(Dispatchers.IO) {
                val switched = VpnBridge.switchNode(nodeId)
                if (!switched) {
                    VpnBridge.reloadConfig()
                }
            }
        }
    }

    fun setRoutingMode(mode: RoutingMode) {
        val old = _appState.value.routingMode
        if (old == mode) return
        updateState { it.copy(routingMode = mode) }
        if (isVpnRunning()) {
            viewModelScope.launch(Dispatchers.IO) {
                val needFullReload = old == RoutingMode.DIRECT || mode == RoutingMode.DIRECT
                if (needFullReload || !VpnBridge.switchMode(mode)) {
                    VpnBridge.reloadConfig()
                }
            }
        }
    }

    fun toggleStar(nodeId: String) {
        updateState { st ->
            st.copy(nodes = st.nodes.map { if (it.id == nodeId) it.copy(isStarred = !it.isStarred) else it })
        }
    }

    fun saveNode(node: NodeProfile) {
        val isExisting = _appState.value.nodes.any { it.id == node.id }
        updateState(reloadVpnIfConnected = isExisting && node.id == _appState.value.activeNodeId) { st ->
            val nextNodes = if (isExisting) {
                st.nodes.map { if (it.id == node.id) node else it }
            } else {
                st.nodes + node
            }
            val nextActive = st.activeNodeId ?: node.id
            st.copy(nodes = nextNodes, activeNodeId = nextActive)
        }
        _bannerMessage.value = if (isExisting) "已更新节点「${node.name}」" else "已添加节点「${node.name}」"
    }

    fun deleteNode(nodeId: String) {
        val wasActive = _appState.value.activeNodeId == nodeId
        updateState(reloadVpnIfConnected = wasActive) { st ->
            val nextNodes = st.nodes.filterNot { it.id == nodeId }
            val nextActive = if (st.activeNodeId == nodeId) nextNodes.firstOrNull()?.id else st.activeNodeId
            st.copy(nodes = nextNodes, activeNodeId = nextActive)
        }
    }

    fun importInput(
        rawText: String,
        subscriptionName: String = "新订阅",
        useProxyForSubscription: Boolean = false,
        importAsRawJson: Boolean = false
    ) {
        val trimmed = rawText.trim()
        if (trimmed.isEmpty()) {
            _bannerMessage.value = "导入内容不能为空"
            return
        }

        val isSingleUrl = !trimmed.contains('\n') &&
            !trimmed.contains('\r') &&
            (trimmed.startsWith("http://", ignoreCase = true) || trimmed.startsWith("https://", ignoreCase = true))

        if (isSingleUrl) {
            addAndFetchSubscription(subscriptionName.ifBlank { "新订阅" }, trimmed, useProxyForSubscription)
            return
        }

        if (importAsRawJson && SingBoxJsonImporter.looksLikeFullConfig(trimmed)) {
            val rawProfile = RawProfileConfig(
                name = subscriptionName.ifBlank { "原始 JSON 配置" },
                rawJson = trimmed
            )
            updateState(reloadVpnIfConnected = true) { st ->
                st.copy(
                    profileMode = ConfigProfileMode.RAW_JSON,
                    activeRawProfileId = rawProfile.id,
                    rawProfiles = st.rawProfiles + rawProfile
                )
            }
            _bannerMessage.value = "已导入原始 JSON 配置「${rawProfile.name}」并设为当前配置"
            return
        }

        val res = SubscriptionFetchResult()
        SubscriptionFetcher.parsePayload(trimmed, subscriptionId = null, result = res)
        if (res.nodes.isEmpty()) {
            _bannerMessage.value = res.error ?: res.warnings.firstOrNull() ?: "未能从输入中解析出节点"
            return
        }

        updateState { st ->
            val merged = st.nodes + res.nodes
            st.copy(
                nodes = merged,
                activeNodeId = st.activeNodeId ?: res.nodes.first().id,
                profileMode = ConfigProfileMode.MANAGED
            )
        }
        val warnHint = if (res.warnings.isNotEmpty()) "（${res.warnings.size} 条告警）" else ""
        _bannerMessage.value = "已导入 ${res.nodes.size} 个节点 [${res.formatDetected}]$warnHint"
    }

    fun addAndFetchSubscription(name: String, url: String, useProxy: Boolean) {
        viewModelScope.launch {
            _isBusy.value = true
            try {
                val existing = _appState.value.subscriptions.firstOrNull { it.url.equals(url.trim(), ignoreCase = true) }
                val sub = existing?.copy(name = name.trim().ifBlank { existing.name }, useProxyToUpdate = useProxy)
                    ?: SubscriptionProfile(name = name.trim().ifBlank { "新订阅" }, url = url.trim(), useProxyToUpdate = useProxy)

                if (existing == null) {
                    updateState { it.copy(subscriptions = it.subscriptions + sub) }
                } else {
                    updateState { st -> st.copy(subscriptions = st.subscriptions.map { if (it.id == sub.id) sub else it }) }
                }

                val msg = refreshSingleSubscriptionInternal(sub)
                _bannerMessage.value = msg
            } finally {
                _isBusy.value = false
            }
        }
    }

    fun refreshSubscription(subId: String) {
        val sub = _appState.value.subscriptions.firstOrNull { it.id == subId } ?: return
        viewModelScope.launch {
            _isBusy.value = true
            try {
                _bannerMessage.value = refreshSingleSubscriptionInternal(sub)
            } finally {
                _isBusy.value = false
            }
        }
    }

    fun refreshAllSubscriptions() {
        val subs = _appState.value.subscriptions.filter { it.enabled }
        if (subs.isEmpty()) {
            _bannerMessage.value = "暂无已启用的订阅"
            return
        }
        viewModelScope.launch {
            _isBusy.value = true
            try {
                val msgs = subs.map { refreshSingleSubscriptionInternal(it) }
                _bannerMessage.value = msgs.joinToString("；")
            } finally {
                _isBusy.value = false
            }
        }
    }

    private suspend fun refreshSingleSubscriptionInternal(sub: SubscriptionProfile): String {
        val mixedPort = if (isVpnRunning()) _appState.value.mixedPort else null
        val res = SubscriptionFetcher.fetch(sub, mixedPort)
        if (!res.success && res.nodes.isEmpty()) {
            val errMsg = res.error ?: "更新失败"
            updateState { st ->
                st.copy(subscriptions = st.subscriptions.map {
                    if (it.id == sub.id) it.copy(lastError = errMsg) else it
                })
            }
            return "订阅「${sub.name}」更新失败: $errMsg"
        }

        val currentState = _appState.value
        val mergeResult = SubscriptionNodeMerger.mergeSubscriptionNodes(currentState, sub.id, res.nodes)
        val updatedSub = sub.copy(
            allowInsecureTls = res.updatedAllowInsecureTls ?: sub.allowInsecureTls,
            lastUpdatedAt = Instant.now().toString(),
            lastError = null,
            formatDetected = res.formatDetected,
            userInfo = res.userInfo ?: sub.userInfo
        )
        val finalState = mergeResult.updatedState.copy(
            subscriptions = mergeResult.updatedState.subscriptions.map { if (it.id == sub.id) updatedSub else it }
        )
        _appState.value = finalState
        store.saveState(finalState)

        if (isVpnRunning() && (mergeResult.hasSubstantiveChanges || mergeResult.activeNodeReplaced)) {
            VpnBridge.reloadConfig()
        }

        return "订阅「${sub.name}」已更新：共 ${res.nodes.size} 节点（+${mergeResult.addedCount} / -${mergeResult.removedCount} / 改${mergeResult.updatedCount}）"
    }

    fun renameSubscription(subId: String, newName: String) {
        val clean = newName.trim()
        if (clean.isEmpty()) return
        updateState { st ->
            st.copy(subscriptions = st.subscriptions.map { if (it.id == subId) it.copy(name = clean) else it })
        }
    }

    fun deleteSubscription(subId: String, removeNodes: Boolean = true) {
        updateState(reloadVpnIfConnected = removeNodes) { st ->
            val nextSubs = st.subscriptions.filterNot { it.id == subId }
            val nextNodes = if (removeNodes) st.nodes.filterNot { it.subscriptionId == subId } else st.nodes
            val nextActive = if (st.activeNodeId != null && nextNodes.any { it.id == st.activeNodeId }) {
                st.activeNodeId
            } else {
                nextNodes.firstOrNull()?.id
            }
            st.copy(subscriptions = nextSubs, nodes = nextNodes, activeNodeId = nextActive)
        }
    }

    fun testNodeLatency(nodeId: String) {
        val node = _appState.value.nodes.firstOrNull { it.id == nodeId } ?: return
        viewModelScope.launch {
            val ms = measureNodeLatency(node)
            val now = Instant.now().toString()
            updateState { st ->
                st.copy(nodes = st.nodes.map {
                    if (it.id == nodeId) it.copy(lastLatencyMs = ms, lastTestedAt = now) else it
                })
            }
        }
    }

    fun testAllNodesLatency() {
        val nodes = _appState.value.nodes
        if (nodes.isEmpty()) return
        viewModelScope.launch {
            _isBusy.value = true
            try {
                val semaphore = Semaphore(6)
                val results = coroutineScope {
                    nodes.map { node ->
                        async {
                            semaphore.withPermit {
                                node.id to measureNodeLatency(node)
                            }
                        }
                    }.awaitAll()
                }.toMap()
                val now = Instant.now().toString()
                updateState { st ->
                    st.copy(nodes = st.nodes.map { n ->
                        results[n.id]?.let { ms -> n.copy(lastLatencyMs = ms, lastTestedAt = now) } ?: n
                    })
                }
                val okCount = results.values.count { it > 0 }
                _bannerMessage.value = "批量测延迟完成：$okCount / ${nodes.size} 个节点可用"
            } finally {
                _isBusy.value = false
            }
        }
    }

    private suspend fun measureNodeLatency(node: NodeProfile): Int {
        if (isVpnRunning()) {
            val apiMs = clashApi.testDelay(node.tag, _appState.value.latencyTestUrl, 5000)
            if (apiMs > 0) return apiMs
        }
        return withContext(Dispatchers.IO) {
            runCatching {
                val start = System.nanoTime()
                Socket().use { socket ->
                    socket.connect(InetSocketAddress(node.server, node.port), 4000)
                }
                ((System.nanoTime() - start) / 1_000_000L).toInt().coerceAtLeast(1)
            }.getOrDefault(-1)
        }
    }

    fun saveCustomRule(rule: CustomRule) {
        val exists = _appState.value.customRules.any { it.id == rule.id }
        updateState(reloadVpnIfConnected = true) { st ->
            val next = if (exists) {
                st.customRules.map { if (it.id == rule.id) rule else it }
            } else {
                val maxOrder = st.customRules.maxOfOrNull { it.order } ?: 0
                st.customRules + rule.copy(order = maxOrder + 1)
            }
            st.copy(customRules = next)
        }
    }

    fun toggleCustomRule(ruleId: String) {
        updateState(reloadVpnIfConnected = true) { st ->
            st.copy(customRules = st.customRules.map { if (it.id == ruleId) it.copy(enabled = !it.enabled) else it })
        }
    }

    fun deleteCustomRule(ruleId: String) {
        updateState(reloadVpnIfConnected = true) { st ->
            st.copy(customRules = st.customRules.filterNot { it.id == ruleId })
        }
    }

    fun simulateRule(input: RuleTestInput): RuleTestResult =
        RuleSimulator.evaluate(_appState.value, input)

    fun updateRuleSets() {
        viewModelScope.launch {
            _isBusy.value = true
            try {
                val mixedPort = if (isVpnRunning()) _appState.value.mixedPort else null
                val (nextState, count, errors) = ruleSetManager.updateAll(_appState.value, useProxy = mixedPort != null, mixedPort = mixedPort)
                _appState.value = nextState
                store.saveState(nextState)
                if (isVpnRunning() && count > 0) {
                    VpnBridge.reloadConfig()
                }
                _bannerMessage.value = if (errors.isEmpty()) {
                    "规则集更新完成，共更新 $count 项"
                } else {
                    "已更新 $count 项，${errors.size} 项失败：${errors.first()}"
                }
            } finally {
                _isBusy.value = false
            }
        }
    }

    fun saveDnsOverride(dns: DnsOverrideConfig, tunStack: String = _appState.value.androidSettings.tunStack) {
        updateState(reloadVpnIfConnected = true) { st ->
            st.copy(
                dnsOverride = dns,
                androidSettings = st.androidSettings.copy(tunStack = tunStack.ifBlank { "gvisor" })
            )
        }
        _bannerMessage.value = "DNS 与 TUN 设置已保存"
    }

    fun savePerAppProxy(mode: PerAppProxyMode, packages: List<String>, includeSystem: Boolean) {
        updateState(reloadVpnIfConnected = true) { st ->
            st.copy(
                androidSettings = st.androidSettings.copy(
                    perAppProxyMode = mode,
                    perAppPackages = packages.distinct().sorted(),
                    includeSystemApps = includeSystem
                )
            )
        }
        _bannerMessage.value = "分应用代理规则已更新"
    }

    fun loadInstalledApps() {
        if (_installedApps.value.isNotEmpty()) return
        viewModelScope.launch(Dispatchers.IO) {
            val pm = app.packageManager
            val flags = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                PackageManager.ApplicationInfoFlags.of(0L)
            } else null

            @Suppress("DEPRECATION")
            val apps = if (flags != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                pm.getInstalledApplications(flags)
            } else {
                pm.getInstalledApplications(0)
            }

            val list = apps
                .filter { it.packageName != app.packageName }
                .map { info ->
                    val isSys = (info.flags and ApplicationInfo.FLAG_SYSTEM) != 0
                    val label = runCatching { pm.getApplicationLabel(info).toString() }.getOrDefault(info.packageName)
                    InstalledAppInfo(info.packageName, label, isSys)
                }
                .sortedWith(compareBy<InstalledAppInfo> { it.isSystem }.thenBy { it.label.lowercase() })
            _installedApps.value = list
        }
    }

    fun updateTheme(preference: AppThemePreference, dynamicColor: Boolean) {
        updateState { st ->
            st.copy(
                themePreference = preference,
                androidSettings = st.androidSettings.copy(useDynamicColor = dynamicColor)
            )
        }
    }

    fun updateAndroidSettings(transform: (AndroidSettings) -> AndroidSettings, reloadVpn: Boolean = false) {
        updateState(reloadVpnIfConnected = reloadVpn) { st ->
            st.copy(androidSettings = transform(st.androidSettings))
        }
    }

    fun updateReconnectConfig(transform: (ReconnectConfig) -> ReconnectConfig) {
        updateState { st -> st.copy(reconnect = transform(st.reconnect)) }
    }

    fun updateNetworkSettings(
        mixedPort: Int,
        clashApiPort: Int,
        allowLan: Boolean,
        autoCheckUpdates: Boolean
    ) {
        updateState(reloadVpnIfConnected = true) { st ->
            st.copy(
                mixedPort = mixedPort.coerceIn(1024, 65535),
                clashApiPort = clashApiPort.coerceIn(1024, 65535),
                allowLan = allowLan,
                autoCheckAppUpdates = autoCheckUpdates
            )
        }
        _bannerMessage.value = "高级网络设置已保存"
    }

    fun selectRawProfile(profileId: String?) {
        updateState(reloadVpnIfConnected = true) { st ->
            if (profileId == null) {
                st.copy(profileMode = ConfigProfileMode.MANAGED)
            } else {
                st.copy(profileMode = ConfigProfileMode.RAW_JSON, activeRawProfileId = profileId)
            }
        }
    }

    fun deleteRawProfile(profileId: String) {
        updateState(reloadVpnIfConnected = true) { st ->
            val remaining = st.rawProfiles.filterNot { it.id == profileId }
            val mode = if (st.activeRawProfileId == profileId) ConfigProfileMode.MANAGED else st.profileMode
            st.copy(rawProfiles = remaining, profileMode = mode, activeRawProfileId = if (mode == ConfigProfileMode.MANAGED) null else st.activeRawProfileId)
        }
    }

    fun exportBackupToUri(uri: Uri, password: String?) {
        viewModelScope.launch(Dispatchers.IO) {
            try {
                val payload = BackupService.exportBackup(_appState.value, password?.takeIf { it.isNotEmpty() })
                app.contentResolver.openOutputStream(uri)?.use { out ->
                    out.write(payload.toByteArray(Charsets.UTF_8))
                } ?: throw IllegalStateException("无法打开输出文件")
                _bannerMessage.value = if (password.isNullOrEmpty()) "明文配置已导出 (.glintbox.json)" else "AES-256-GCM 加密配置已导出"
            } catch (e: Exception) {
                _bannerMessage.value = "导出失败: ${e.message}"
            }
        }
    }

    fun readUriText(uri: Uri): String? = runCatching {
        app.contentResolver.openInputStream(uri)?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }
    }.getOrNull()

    fun importBackupJson(json: String, mode: BackupImportMode, password: String?) {
        try {
            val next = BackupService.importBackup(json, _appState.value, mode, password)
            _appState.value = next
            store.saveState(next)
            clashApi.configure(next.clashApiPort, next.clashApiSecret)
            if (isVpnRunning()) VpnBridge.reloadConfig()
            _bannerMessage.value = "已导入配置（共 ${next.nodes.size} 个节点，${next.subscriptions.size} 个订阅）"
        } catch (e: Exception) {
            _bannerMessage.value = "导入配置失败: ${e.message}"
        }
    }

    fun exportRedactedLogs(): String = LogRedactor.formatRedactedLogBundle(logs.value, _appState.value)

    fun exportRedactedReconnectLogs(): String =
        LogRedactor.formatRedactedLogBundle(reconnectLogs.value, _appState.value)

    fun startConnectionsPolling() {
        connectionPollingJob?.cancel()
        connectionPollingJob = viewModelScope.launch {
            while (isActive) {
                if (isVpnRunning()) {
                    val snap = clashApi.fetchConnectionsSnapshot()
                    if (snap != null) {
                        _connections.value = snap.first
                        _connectionsTotals.value = snap.second to snap.third
                    }
                } else {
                    _connections.value = emptyList()
                    _connectionsTotals.value = 0L to 0L
                }
                delay(1500)
            }
        }
    }

    fun stopConnectionsPolling() {
        connectionPollingJob?.cancel()
        connectionPollingJob = null
    }

    fun closeConnection(id: String) {
        viewModelScope.launch {
            if (clashApi.closeConnection(id)) {
                val snap = clashApi.fetchConnectionsSnapshot()
                if (snap != null) _connections.value = snap.first
            }
        }
    }

    fun closeAllConnections() {
        viewModelScope.launch {
            if (clashApi.closeAllConnections()) {
                _connections.value = emptyList()
            }
        }
    }

    fun checkForUpdates(manual: Boolean) {
        viewModelScope.launch {
            if (manual) _isBusy.value = true
            try {
                val st = _appState.value
                val currentVersion = com.glintbox.android.BuildConfig.VERSION_NAME
                val abis = Build.SUPPORTED_ABIS?.toList().orEmpty().ifEmpty { listOf("arm64-v8a") }
                val res = AppUpdaterService.checkLatestRelease(
                    repo = st.appUpdateRepo,
                    currentVersion = currentVersion,
                    useProxy = isVpnRunning(),
                    mixedPort = st.mixedPort,
                    supportedAbis = abis
                )
                _updateResult.value = res
                if (manual || res.hasUpdate) {
                    if (!res.hasUpdate && manual) {
                        _bannerMessage.value = res.message
                    }
                }
            } finally {
                if (manual) _isBusy.value = false
            }
        }
    }

    fun clearUpdateDownloadError() {
        _updateDownloadError.value = null
    }

    fun dismissUpdateDialog() {
        _updateResult.value = null
        _updateProgress.value = null
        _updateDownloadError.value = null
    }

    fun downloadUpdateApk(release: AppReleaseInfo, onDownloaded: (File) -> Unit) {
        viewModelScope.launch {
            _updateDownloadError.value = null
            try {
                _updateProgress.value = 0L to release.assetSizeBytes
                val apkFile = AppUpdaterService.downloadApk(
                    release = release,
                    cacheDir = app.cacheDir,
                    useProxy = isVpnRunning(),
                    mixedPort = _appState.value.mixedPort
                ) { downloaded, total ->
                    _updateProgress.value = downloaded to total
                }
                _updateProgress.value = null
                _updateDownloadError.value = null
                onDownloaded(apkFile)
            } catch (e: Exception) {
                _updateProgress.value = null
                val msg = e.message?.takeIf { it.isNotBlank() } ?: "无法连接 GitHub，可选择代理节点后再试"
                _updateDownloadError.value = msg
                VpnBridge.appendLocalLog(GlintLogLevel.ERROR, "Updater", msg)
            }
        }
    }

    fun shareLinkForNode(node: NodeProfile): String? = ShareLinkParser.toShareLink(node)

    fun refreshLanHosts() {
        viewModelScope.launch {
            lanDiscoveryClient.scanNow()
        }
        viewModelScope.launch(Dispatchers.IO) {
            queryPairedHostsWanPresence()
        }
    }

    private fun queryPairedHostsWanPresence() {
        val paired = remoteTrustStore.hosts.value
        if (paired.isEmpty()) return
        val globalRelay = remoteTrustStore.getRelaySettings()
        val grouped = linkedMapOf<Pair<String, String>, MutableList<String>>()
        for (h in paired) {
            val srv = h.relayServer?.trim()?.takeIf { it.isNotEmpty() }
                ?: globalRelay.serverAddress.trim().takeIf { globalRelay.enabled && it.isNotEmpty() }
                ?: continue
            val tok = h.relayToken?.trim()?.takeIf { it.isNotEmpty() }
                ?: globalRelay.accessToken.trim().takeIf { globalRelay.enabled && it.isNotEmpty() }
                ?: continue
            grouped.getOrPut(srv to tok) { mutableListOf() }.add(h.hostId)
        }
        val nextMap = mutableMapOf<String, RelayHostPresence>()
        for ((cred, hostIds) in grouped) {
            runCatching {
                val res = RelaySignalingClient.queryHosts(
                    serverAddress = cred.first,
                    accessToken = cred.second,
                    clientId = remoteKeyStore.deviceId,
                    hostIds = hostIds
                )
                if (res.ok) {
                    res.hosts.forEach { p -> nextMap[p.hostId.lowercase()] = p }
                }
            }
        }
        if (nextMap.isNotEmpty()) {
            _remoteWanPresences.value = nextMap
        }
    }

    fun saveRemoteRelaySettings(settings: RelaySettings) {
        remoteTrustStore.saveRelaySettings(settings)
        _bannerMessage.value = if (settings.enabled) {
            "已保存跨网中继服务器配置"
        } else {
            "已关闭全局默认中继服务器"
        }
        refreshLanHosts()
    }

    fun testRemoteRelayConnection(serverAddress: String, accessToken: String) {
        val addr = serverAddress.trim()
        val tok = accessToken.trim()
        if (addr.isEmpty() || tok.isEmpty()) {
            _remoteRelayTestResult.value = "请填写中继服务器地址和访问密钥"
            return
        }
        if (_remoteTestingRelay.value) return
        _remoteTestingRelay.value = true
        _remoteRelayTestResult.value = "正在测试 $addr ..."

        viewModelScope.launch(Dispatchers.IO) {
            val resultText = runCatching {
                val hostIds = remoteTrustStore.hosts.value.map { it.hostId }
                val res = RelaySignalingClient.queryHosts(
                    serverAddress = addr,
                    accessToken = tok,
                    clientId = remoteKeyStore.deviceId,
                    hostIds = hostIds
                )
                if (!res.ok) {
                    "中继返回失败: ${res.message ?: "认证拒绝"}"
                } else {
                    val onlineCount = res.hosts.count { it.online }
                    val udp = RelaySignalingClient.probeUdpEndpoint(addr)
                    val udpMsg = if (udp != null) "UDP可用($udp)" else "仅TCP中继"
                    "连接成功 (${res.serverVersion}) · 观测IP ${res.observedIp} · $udpMsg · 在线主机 $onlineCount 台"
                }
            }.getOrElse { err ->
                "中继连接失败: ${err.message}"
            }
            _remoteRelayTestResult.value = resultText
            _remoteTestingRelay.value = false
        }
    }

    fun connectFromPairingUri(rawUri: String): Boolean {
        val parsed = RemotePairingOffer.parseUri(rawUri)
        if (parsed.isFailure) {
            _bannerMessage.value = parsed.exceptionOrNull()?.message ?: "配对码格式无效"
            return false
        }
        remoteSessionClient.connectWithPairingOffer(parsed.getOrThrow())
        return true
    }

    fun connectToPairedHost(host: PairedHostRecord, preferredIps: List<String> = emptyList()) {
        remoteSessionClient.connectToPairedHost(host, preferredIps)
    }

    fun updatePairedHostEndpoint(hostId: String, primaryIp: String, port: Int) {
        remoteTrustStore.updateHostEndpoint(hostId, primaryIp, port)
        _bannerMessage.value = "已更新直连地址 $primaryIp:$port"
    }

    fun removePairedHost(hostId: String) {
        remoteTrustStore.removeHost(hostId)
        if (remoteSessionClient.uiState.value.hostId.equals(hostId, ignoreCase = true)) {
            remoteSessionClient.disconnect()
        }
        _bannerMessage.value = "已撤销电脑配对信任"
    }

    fun disconnectRemoteSession() {
        remoteSessionClient.disconnect()
    }

    fun syncRemoteClipboardNow() {
        val sent = remoteSessionClient.sendCurrentClipboardNow()
        _bannerMessage.value = if (sent) "已推送当前手机剪贴板至电脑" else "手机剪贴板为空或超出 512KB 上限"
    }

    override fun onCleared() {
        remoteSessionClient.release()
        super.onCleared()
    }
}
