package com.glintbox.android

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.net.VpnService
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.activity.viewModels
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.AltRoute
import androidx.compose.material.icons.filled.Dashboard
import androidx.compose.material.icons.filled.DesktopWindows
import androidx.compose.material.icons.filled.Dns
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.delay
import androidx.core.content.ContextCompat
import androidx.core.content.FileProvider
import com.glintbox.android.core.storage.BackupService
import com.glintbox.android.core.util.FormatUtils
import com.glintbox.android.model.BackupImportMode
import com.glintbox.android.model.VpnStatus
import com.glintbox.android.remote.ui.RemoteDevicesScreen
import com.glintbox.android.remote.ui.RemoteViewerScreen
import com.glintbox.android.service.VpnBridge
import com.glintbox.android.ui.GlintViewModel
import com.glintbox.android.ui.screens.ConnectionsScreen
import com.glintbox.android.ui.screens.DashboardScreen
import com.glintbox.android.ui.screens.DnsSettingsScreen
import com.glintbox.android.ui.screens.LogsScreen
import com.glintbox.android.ui.screens.NodesScreen
import com.glintbox.android.ui.screens.PerAppProxyScreen
import com.glintbox.android.ui.screens.QrScannerScreen
import com.glintbox.android.ui.screens.RoutingScreen
import com.glintbox.android.ui.screens.SettingsScreen
import com.glintbox.android.ui.theme.GlintBoxTheme
import java.io.File

private enum class MainTab(val label: String) {
    DASHBOARD("仪表盘"),
    NODES("节点"),
    ROUTING("分流"),
    REMOTE("远控"),
    SETTINGS("设置")
}

private enum class SubRoute {
    NONE,
    QR_SCANNER,
    PER_APP_PROXY,
    DNS_SETTINGS,
    CONNECTIONS,
    LOGS,
    REMOTE_VIEWER
}

class MainActivity : ComponentActivity() {
    companion object {
        const val EXTRA_REQUEST_CONNECT = "extra_request_connect"
    }

    private val viewModel: GlintViewModel by viewModels()

    override fun onCreate(savedInstanceState: Bundle?) {
        enableEdgeToEdge()
        super.onCreate(savedInstanceState)

        val incomingJson = readBackupIntentJson(intent)
        val autoConnectRequested = intent?.getBooleanExtra(EXTRA_REQUEST_CONNECT, false) == true

        setContent {
            val state by viewModel.appState.collectAsState()
            val vpnStatus by viewModel.vpnStatus.collectAsState()
            val statusDetail by viewModel.statusDetail.collectAsState()
            val traffic by viewModel.traffic.collectAsState()
            val speedHistory by viewModel.speedHistory.collectAsState()
            val logs by viewModel.logs.collectAsState()
            val reconnectLogs by viewModel.reconnectLogs.collectAsState()
            val connections by viewModel.connections.collectAsState()
            val connectionsTotals by viewModel.connectionsTotals.collectAsState()
            val installedApps by viewModel.installedApps.collectAsState()
            val isBusy by viewModel.isBusy.collectAsState()
            val bannerMessage by viewModel.bannerMessage.collectAsState()
            val updateResult by viewModel.updateResult.collectAsState()
            val updateProgress by viewModel.updateProgress.collectAsState()
            val updateDownloadError by viewModel.updateDownloadError.collectAsState()

            GlintBoxTheme(
                themePreference = state.themePreference,
                useDynamicColor = state.androidSettings.useDynamicColor
            ) {
                GlintMainScreen(
                    viewModel = viewModel,
                    state = state,
                    vpnStatus = vpnStatus,
                    statusDetail = statusDetail,
                    traffic = traffic,
                    speedHistory = speedHistory,
                    logs = logs,
                    reconnectLogs = reconnectLogs,
                    connections = connections,
                    connectionsTotals = connectionsTotals,
                    installedApps = installedApps,
                    isBusy = isBusy,
                    bannerMessage = bannerMessage,
                    updateResult = updateResult,
                    updateProgress = updateProgress,
                    updateDownloadError = updateDownloadError,
                    initialBackupJson = incomingJson,
                    autoConnectRequested = autoConnectRequested
                )
            }
        }
    }

    private fun readBackupIntentJson(intent: Intent?): String? {
        val data = intent?.data ?: return null
        return runCatching {
            contentResolver.openInputStream(data)?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }
        }.getOrNull()
    }
}

@Composable
private fun GlintMainScreen(
    viewModel: GlintViewModel,
    state: com.glintbox.android.model.AppState,
    vpnStatus: VpnStatus,
    statusDetail: String,
    traffic: com.glintbox.android.model.TrafficSample,
    speedHistory: List<com.glintbox.android.model.TrafficSample>,
    logs: List<com.glintbox.android.model.LogEntryItem>,
    reconnectLogs: List<com.glintbox.android.model.LogEntryItem>,
    connections: List<com.glintbox.android.model.ActiveConnectionItem>,
    connectionsTotals: Pair<Long, Long>,
    installedApps: List<com.glintbox.android.ui.InstalledAppInfo>,
    isBusy: Boolean,
    bannerMessage: String?,
    updateResult: com.glintbox.android.core.runtime.AppUpdateCheckResult?,
    updateProgress: Pair<Long, Long>?,
    updateDownloadError: String?,
    initialBackupJson: String?,
    autoConnectRequested: Boolean
) {
    val context = LocalContext.current
    val snackbarHostState = remember { SnackbarHostState() }
    val remotePairedHosts by viewModel.remotePairedHosts.collectAsState()
    val remoteRelaySettings by viewModel.remoteRelaySettings.collectAsState()
    val remoteDiscoveredHosts by viewModel.remoteDiscoveredHosts.collectAsState()
    val remoteWanPresences by viewModel.remoteWanPresences.collectAsState()
    val remoteScanning by viewModel.remoteScanning.collectAsState()
    val remoteRelayTestResult by viewModel.remoteRelayTestResult.collectAsState()
    val remoteTestingRelay by viewModel.remoteTestingRelay.collectAsState()
    val remoteSessionState by viewModel.remoteSessionState.collectAsState()
    var activeTab by remember { mutableStateOf(MainTab.DASHBOARD) }
    var subRoute by remember { mutableStateOf(SubRoute.NONE) }
    var pendingExportPassword by remember { mutableStateOf<String?>(null) }
    var pendingBackupJsonToImport by remember { mutableStateOf(initialBackupJson) }
    var showUpdateDialog by remember { mutableStateOf(false) }
    var autoPromptedUpdateTag by remember { mutableStateOf<String?>(null) }
    var askedNotificationPermission by remember { mutableStateOf(false) }

    LaunchedEffect(updateResult) {
        val rel = updateResult?.release
        if (updateResult?.hasUpdate == true && rel != null && autoPromptedUpdateTag != rel.tagName) {
            autoPromptedUpdateTag = rel.tagName
            showUpdateDialog = true
        }
    }

    val vpnPermissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { result ->
        if (result.resultCode == android.app.Activity.RESULT_OK) {
            viewModel.startVpn()
        } else {
            viewModel.showBanner("未授予系统 VPN 权限，请在系统弹窗中点击确定（荣耀/华为设备请检查应用分身或隐私空间冲突后重试）")
        }
    }

    fun proceedToVpnPrepareAndStart() {
        val prepareIntent = VpnService.prepare(context)
        if (prepareIntent != null) {
            vpnPermissionLauncher.launch(prepareIntent)
        } else {
            viewModel.startVpn()
        }
    }

    val notificationPermissionLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { _ ->
        proceedToVpnPrepareAndStart()
    }

    fun requestStartOrToggleVpn() {
        val running = viewModel.isVpnRunning()
        if (running) {
            viewModel.stopVpn()
            return
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            val granted = ContextCompat.checkSelfPermission(
                context,
                Manifest.permission.POST_NOTIFICATIONS
            ) == PackageManager.PERMISSION_GRANTED
            if (!granted && !askedNotificationPermission) {
                askedNotificationPermission = true
                notificationPermissionLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                return
            }
        }
        proceedToVpnPrepareAndStart()
    }

    val exportBackupLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.CreateDocument("application/json")
    ) { uri ->
        if (uri != null) {
            viewModel.exportBackupToUri(uri, pendingExportPassword)
        }
        pendingExportPassword = null
    }

    val importBackupLauncher = rememberLauncherForActivityResult(
        ActivityResultContracts.OpenDocument()
    ) { uri ->
        if (uri != null) {
            val content = viewModel.readUriText(uri)
            if (!content.isNullOrBlank()) {
                pendingBackupJsonToImport = content
            }
        }
    }

    LaunchedEffect(autoConnectRequested) {
        if (autoConnectRequested && !viewModel.isVpnRunning()) {
            requestStartOrToggleVpn()
        }
    }

    LaunchedEffect(bannerMessage) {
        val msg = bannerMessage ?: return@LaunchedEffect
        snackbarHostState.showSnackbar(msg)
        viewModel.clearBanner()
    }

    fun installApkFile(file: File) {
        val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", file)
        val installIntent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        context.startActivity(installIntent)
    }

    BackHandler(enabled = subRoute != SubRoute.NONE) {
        if (subRoute == SubRoute.REMOTE_VIEWER) {
            viewModel.disconnectRemoteSession()
        }
        subRoute = SubRoute.NONE
    }

    when (subRoute) {
        SubRoute.QR_SCANNER -> {
            QrScannerScreen(
                onBack = { subRoute = SubRoute.NONE },
                onResult = { scanned ->
                    val trimmed = scanned.trim()
                    if (trimmed.startsWith("glintbox-rd://", ignoreCase = true)) {
                        activeTab = MainTab.REMOTE
                        if (viewModel.connectFromPairingUri(trimmed)) {
                            subRoute = SubRoute.REMOTE_VIEWER
                        } else {
                            subRoute = SubRoute.NONE
                        }
                    } else {
                        subRoute = SubRoute.NONE
                        viewModel.importInput(scanned)
                    }
                }
            )
        }

        SubRoute.REMOTE_VIEWER -> {
            val session = viewModel.remoteSessionClient
            RemoteViewerScreen(
                uiState = remoteSessionState,
                onAttachSurface = { session.attachSurface(it) },
                onDetachSurface = { session.detachSurface(it) },
                onRequestKeyframe = { session.requestKeyframe() },
                onSendMouseRel = { dx, dy -> session.sendMouseRel(dx, dy) },
                onSendMouseAbs = { nx, ny -> session.sendMouseAbs(nx, ny) },
                onSendMouseClickAbs = { nx, ny, btn -> session.sendMouseClickAbs(nx, ny, btn) },
                onSendMouseButton = { action, btn -> session.sendMouseButton(action, btn) },
                onSendMouseClick = { btn -> session.sendMouseClick(btn) },
                onSendMouseWheel = { delta -> session.sendMouseWheel(delta) },
                onSendKeyDown = { vk -> session.sendKeyDown(vk) },
                onSendKeyUp = { vk -> session.sendKeyUp(vk) },
                onSendKeyTap = { vk, mods -> session.sendKeyTap(vk, mods) },
                onSendReleaseAll = { session.sendReleaseAll() },
                onSendText = { txt -> session.sendText(txt) },
                onSyncClipboardNow = { viewModel.syncRemoteClipboardNow() },
                onTogglePrivacyCurtain = { enabled -> session.setPrivacyCurtain(enabled) },
                onToggleAudioMuted = { muted -> session.setAudioMuted(muted) },
                onSelectTarget = { targetId -> session.selectTarget(targetId) },
                onSetQuality = { maxW, fps, bitrate -> session.setQuality(maxW, fps, bitrate) },
                onDisconnectAndBack = {
                    viewModel.disconnectRemoteSession()
                    subRoute = SubRoute.NONE
                }
            )
        }

        SubRoute.PER_APP_PROXY -> {
            PerAppProxyScreen(
                settings = state.androidSettings,
                installedApps = installedApps,
                onLoadApps = { viewModel.loadInstalledApps() },
                onSave = { mode, pkgs, includeSys -> viewModel.savePerAppProxy(mode, pkgs, includeSys) },
                onBack = { subRoute = SubRoute.NONE }
            )
        }

        SubRoute.DNS_SETTINGS -> {
            DnsSettingsScreen(
                config = state.dnsOverride,
                tunStack = state.androidSettings.tunStack,
                onSave = { dns, stack -> viewModel.saveDnsOverride(dns, stack) },
                onBack = { subRoute = SubRoute.NONE }
            )
        }

        SubRoute.CONNECTIONS -> {
            ConnectionsScreen(
                connections = connections,
                totals = connectionsTotals,
                onStartPolling = { viewModel.startConnectionsPolling() },
                onStopPolling = { viewModel.stopConnectionsPolling() },
                onCloseConnection = { viewModel.closeConnection(it) },
                onCloseAll = { viewModel.closeAllConnections() },
                onBack = { subRoute = SubRoute.NONE }
            )
        }

        SubRoute.LOGS -> {
            LogsScreen(
                logs = logs,
                reconnectLogs = reconnectLogs,
                onExportRedacted = { viewModel.exportRedactedLogs() },
                onExportRedactedReconnect = { viewModel.exportRedactedReconnectLogs() },
                onClearLogs = { VpnBridge.clearLogs() },
                onBack = { subRoute = SubRoute.NONE }
            )
        }

        SubRoute.NONE -> {
            Scaffold(
                snackbarHost = { SnackbarHost(snackbarHostState) },
                bottomBar = {
                    NavigationBar {
                        NavigationBarItem(
                            selected = activeTab == MainTab.DASHBOARD,
                            onClick = { activeTab = MainTab.DASHBOARD },
                            icon = { Icon(Icons.Default.Dashboard, contentDescription = null) },
                            label = { Text(MainTab.DASHBOARD.label) }
                        )
                        NavigationBarItem(
                            selected = activeTab == MainTab.NODES,
                            onClick = { activeTab = MainTab.NODES },
                            icon = { Icon(Icons.Default.Dns, contentDescription = null) },
                            label = { Text(MainTab.NODES.label) }
                        )
                        NavigationBarItem(
                            selected = activeTab == MainTab.ROUTING,
                            onClick = { activeTab = MainTab.ROUTING },
                            icon = { Icon(Icons.AutoMirrored.Filled.AltRoute, contentDescription = null) },
                            label = { Text(MainTab.ROUTING.label) }
                        )
                        NavigationBarItem(
                            selected = activeTab == MainTab.REMOTE,
                            onClick = { activeTab = MainTab.REMOTE },
                            icon = { Icon(Icons.Default.DesktopWindows, contentDescription = null) },
                            label = { Text(MainTab.REMOTE.label) }
                        )
                        NavigationBarItem(
                            selected = activeTab == MainTab.SETTINGS,
                            onClick = { activeTab = MainTab.SETTINGS },
                            icon = { Icon(Icons.Default.Settings, contentDescription = null) },
                            label = { Text(MainTab.SETTINGS.label) }
                        )
                    }
                }
            ) { innerPadding ->
                Box(modifier = Modifier.padding(innerPadding)) {
                    when (activeTab) {
                        MainTab.DASHBOARD -> DashboardScreen(
                            state = state,
                            vpnStatus = vpnStatus,
                            statusDetail = statusDetail,
                            traffic = traffic,
                            speedHistory = speedHistory,
                            updateResult = updateResult,
                            onToggleConnection = ::requestStartOrToggleVpn,
                            onSelectRoutingMode = { viewModel.setRoutingMode(it) },
                            onOpenNodes = { activeTab = MainTab.NODES },
                            onOpenConnections = { subRoute = SubRoute.CONNECTIONS },
                            onOpenLogs = { subRoute = SubRoute.LOGS },
                            onOpenPerAppProxy = { subRoute = SubRoute.PER_APP_PROXY },
                            onTestActiveLatency = { viewModel.testNodeLatency(it) },
                            onOpenUpdateDialog = { showUpdateDialog = true }
                        )

                        MainTab.NODES -> NodesScreen(
                            state = state,
                            isBusy = isBusy,
                            onSelectNode = { viewModel.selectNode(it) },
                            onToggleStar = { viewModel.toggleStar(it) },
                            onTestNodeLatency = { viewModel.testNodeLatency(it) },
                            onTestAllLatency = { viewModel.testAllNodesLatency() },
                            onDeleteNode = { viewModel.deleteNode(it) },
                            onSaveNode = { viewModel.saveNode(it) },
                            onImportInput = { raw, name, useProxy, asRaw ->
                                viewModel.importInput(raw, name, useProxy, asRaw)
                            },
                            onRefreshSubscription = { viewModel.refreshSubscription(it) },
                            onRefreshAllSubscriptions = { viewModel.refreshAllSubscriptions() },
                            onRenameSubscription = { id, newName -> viewModel.renameSubscription(id, newName) },
                            onDeleteSubscription = { viewModel.deleteSubscription(it) },
                            onShareLink = { viewModel.shareLinkForNode(it) },
                            onOpenQrScanner = { subRoute = SubRoute.QR_SCANNER }
                        )

                        MainTab.ROUTING -> RoutingScreen(
                            state = state,
                            installedApps = installedApps,
                            onLoadApps = { viewModel.loadInstalledApps() },
                            isBusy = isBusy,
                            onSelectRoutingMode = { viewModel.setRoutingMode(it) },
                            onOpenPerAppProxy = { subRoute = SubRoute.PER_APP_PROXY },
                            onOpenDnsSettings = { subRoute = SubRoute.DNS_SETTINGS },
                            onSaveRule = { viewModel.saveCustomRule(it) },
                            onToggleRule = { viewModel.toggleCustomRule(it) },
                            onDeleteRule = { viewModel.deleteCustomRule(it) },
                            onSimulateRule = { viewModel.simulateRule(it) },
                            onUpdateRuleSets = { viewModel.updateRuleSets() }
                        )

                        MainTab.REMOTE -> RemoteDevicesScreen(
                            pairedHosts = remotePairedHosts,
                            discoveredHosts = remoteDiscoveredHosts,
                            wanPresences = remoteWanPresences,
                            relaySettings = remoteRelaySettings,
                            relayTestResult = remoteRelayTestResult,
                            isTestingRelay = remoteTestingRelay,
                            isScanning = remoteScanning,
                            onRefreshLan = { viewModel.refreshLanHosts() },
                            onOpenQrScanner = { subRoute = SubRoute.QR_SCANNER },
                            onConnectPairingUri = { uri ->
                                if (viewModel.connectFromPairingUri(uri)) {
                                    subRoute = SubRoute.REMOTE_VIEWER
                                }
                            },
                            onConnectPairedHost = { host, preferredIps ->
                                viewModel.connectToPairedHost(host, preferredIps)
                                subRoute = SubRoute.REMOTE_VIEWER
                            },
                            onUpdatePairedHostEndpoint = { hostId, ip, port ->
                                viewModel.updatePairedHostEndpoint(hostId, ip, port)
                            },
                            onRemovePairedHost = { hostId ->
                                viewModel.removePairedHost(hostId)
                            },
                            onSaveRelaySettings = { settings ->
                                viewModel.saveRemoteRelaySettings(settings)
                            },
                            onTestRelayConnection = { addr, tok ->
                                viewModel.testRemoteRelayConnection(addr, tok)
                            }
                        )

                        MainTab.SETTINGS -> SettingsScreen(
                            state = state,
                            isBusy = isBusy,
                            onUpdateTheme = { pref, dyn -> viewModel.updateTheme(pref, dyn) },
                            onUpdateAndroidSettings = { fn, reload -> viewModel.updateAndroidSettings(fn, reload) },
                            onUpdateReconnect = { fn -> viewModel.updateReconnectConfig(fn) },
                            onUpdateNetworkPorts = { m, a, lan, upd -> viewModel.updateNetworkSettings(m, a, lan, upd) },
                            onSelectRawProfile = { viewModel.selectRawProfile(it) },
                            onDeleteRawProfile = { viewModel.deleteRawProfile(it) },
                            onRequestExportBackup = { pass ->
                                pendingExportPassword = pass
                                exportBackupLauncher.launch("GlintBox-Backup.glintbox.json")
                            },
                            onRequestImportBackup = {
                                importBackupLauncher.launch(arrayOf("application/json", "application/octet-stream", "*/*"))
                            },
                            onOpenConnections = { subRoute = SubRoute.CONNECTIONS },
                            onOpenLogs = { subRoute = SubRoute.LOGS },
                            onCheckUpdates = {
                                viewModel.checkForUpdates(manual = true)
                                showUpdateDialog = true
                            }
                        )
                    }
                }
            }
        }
    }

    pendingBackupJsonToImport?.let { json ->
        val encrypted = remember(json) { BackupService.isEncryptedBackup(json) }
        var password by remember { mutableStateOf("") }
        var mergeMode by remember { mutableStateOf(true) }

        AlertDialog(
            onDismissRequest = { pendingBackupJsonToImport = null },
            title = { Text("导入 .glintbox.json 备份") },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Text(if (encrypted) "该备份已使用 AES-256-GCM 加密，请输入密码。" else "明文配置备份。")
                    if (encrypted) {
                        OutlinedTextField(
                            value = password,
                            onValueChange = { password = it },
                            label = { Text("解密密码") },
                            visualTransformation = PasswordVisualTransformation(),
                            singleLine = true
                        )
                    }
                    TextButton(onClick = { mergeMode = !mergeMode }) {
                        Text(if (mergeMode) "导入模式：合并追加（保留现有节点）点击切换" else "导入模式：全量覆盖（替换全部配置）点击切换")
                    }
                }
            },
            confirmButton = {
                TextButton(onClick = {
                    val mode = if (mergeMode) BackupImportMode.MERGE else BackupImportMode.OVERWRITE
                    viewModel.importBackupJson(json, mode, password.takeIf { it.isNotEmpty() })
                    pendingBackupJsonToImport = null
                }) { Text("导入") }
            },
            dismissButton = {
                TextButton(onClick = { pendingBackupJsonToImport = null }) { Text("取消") }
            }
        )
    }

    val rel = updateResult?.release
    if (showUpdateDialog && rel != null && updateResult?.hasUpdate == true) {
        var showNodePicker by remember(rel.tagName) { mutableStateOf(false) }
        var chosenNodeId by remember(state.activeNodeId, state.nodes) {
            mutableStateOf(state.activeNodeId ?: state.nodes.firstOrNull()?.id)
        }
        var pendingDownloadAfterConnect by remember(rel.tagName) { mutableStateOf(false) }
        var sawVpnStarting by remember(rel.tagName) { mutableStateOf(false) }

        LaunchedEffect(updateDownloadError) {
            if (!updateDownloadError.isNullOrBlank()) {
                showNodePicker = true
            }
        }

        LaunchedEffect(vpnStatus, pendingDownloadAfterConnect) {
            if (!pendingDownloadAfterConnect) return@LaunchedEffect
            if (vpnStatus == VpnStatus.STARTING || vpnStatus == VpnStatus.RECONNECTING) {
                sawVpnStarting = true
            } else if (vpnStatus == VpnStatus.CONNECTED) {
                delay(800)
                pendingDownloadAfterConnect = false
                sawVpnStarting = false
                viewModel.downloadUpdateApk(rel) { apkFile ->
                    showUpdateDialog = false
                    installApkFile(apkFile)
                }
            } else if (sawVpnStarting && vpnStatus == VpnStatus.DISCONNECTED) {
                pendingDownloadAfterConnect = false
                sawVpnStarting = false
            }
        }

        AlertDialog(
            onDismissRequest = {
                if (updateProgress == null && !pendingDownloadAfterConnect) {
                    showUpdateDialog = false
                    viewModel.clearUpdateDownloadError()
                }
            },
            title = { Text("发现新版本 ${rel.tagName}") },
            text = {
                Column(
                    modifier = Modifier.verticalScroll(rememberScrollState()),
                    verticalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    Text("安装包: ${rel.assetName}", style = MaterialTheme.typography.labelMedium)
                    if (rel.assetSizeBytes > 0) {
                        Text("大小: ${FormatUtils.formatBytes(rel.assetSizeBytes)}", style = MaterialTheme.typography.labelSmall)
                    }
                    Text(
                        rel.releaseNotes.ifBlank { "该版本暂无安卓端功能变更。" },
                        style = MaterialTheme.typography.bodySmall
                    )

                    updateDownloadError?.let { errText ->
                        Card(
                            colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.errorContainer),
                            shape = RoundedCornerShape(10.dp)
                        ) {
                            Text(
                                text = "下载失败（可能是 GitHub 连接受阻）：$errText",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onErrorContainer,
                                modifier = Modifier.padding(10.dp)
                            )
                        }
                    }

                    if (pendingDownloadAfterConnect) {
                        LinearProgressIndicator(modifier = Modifier.fillMaxWidth())
                        Text("正在连接所选代理节点，连通后将自动下载...", style = MaterialTheme.typography.labelSmall)
                    }

                    updateProgress?.let { (dl, total) ->
                        if (total > 0) {
                            LinearProgressIndicator(
                                progress = { (dl.toFloat() / total.toFloat()).coerceIn(0f, 1f) },
                                modifier = Modifier.fillMaxWidth()
                            )
                            Text("${FormatUtils.formatBytes(dl)} / ${FormatUtils.formatBytes(total)}")
                        } else {
                            LinearProgressIndicator(modifier = Modifier.fillMaxWidth())
                        }
                    }

                    if (updateProgress == null && !pendingDownloadAfterConnect) {
                        TextButton(
                            onClick = { showNodePicker = !showNodePicker },
                            modifier = Modifier.fillMaxWidth()
                        ) {
                            Text(
                                if (showNodePicker) {
                                    "收起节点选择 ▲"
                                } else {
                                    "连不上 GitHub？选择代理节点连接后下载 ▼"
                                }
                            )
                        }
                    }

                    if (showNodePicker && updateProgress == null && !pendingDownloadAfterConnect) {
                        if (state.nodes.isEmpty()) {
                            Text(
                                "暂无可用代理节点，请先前往「节点」页导入节点后再下载。",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        } else {
                            Column(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .heightIn(max = 180.dp)
                                    .verticalScroll(rememberScrollState()),
                                verticalArrangement = Arrangement.spacedBy(2.dp)
                            ) {
                                state.nodes.forEach { node ->
                                    val selected = node.id == chosenNodeId
                                    Row(
                                        modifier = Modifier
                                            .fillMaxWidth()
                                            .clip(RoundedCornerShape(8.dp))
                                            .clickable { chosenNodeId = node.id }
                                            .padding(horizontal = 4.dp, vertical = 2.dp),
                                        verticalAlignment = Alignment.CenterVertically
                                    ) {
                                        RadioButton(
                                            selected = selected,
                                            onClick = { chosenNodeId = node.id }
                                        )
                                        Column(modifier = Modifier.weight(1f)) {
                                            Text(
                                                text = node.name,
                                                style = MaterialTheme.typography.bodySmall,
                                                fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal,
                                                maxLines = 1,
                                                overflow = TextOverflow.Ellipsis
                                            )
                                            val latText = node.lastLatencyMs?.let { if (it > 0) " · ${it}ms" else "" }.orEmpty()
                                            Text(
                                                text = "${node.protocol.displayName}$latText",
                                                style = MaterialTheme.typography.labelSmall,
                                                color = MaterialTheme.colorScheme.onSurfaceVariant
                                            )
                                        }
                                    }
                                }
                            }

                            val targetId = chosenNodeId
                            if (targetId != null) {
                                val alreadyConnectedSame = vpnStatus == VpnStatus.CONNECTED && state.activeNodeId == targetId
                                FilledTonalButton(
                                    onClick = {
                                        viewModel.clearUpdateDownloadError()
                                        if (alreadyConnectedSame) {
                                            viewModel.downloadUpdateApk(rel) { apkFile ->
                                                showUpdateDialog = false
                                                installApkFile(apkFile)
                                            }
                                        } else {
                                            viewModel.selectNode(targetId)
                                            sawVpnStarting = false
                                            pendingDownloadAfterConnect = true
                                            if (!viewModel.isVpnRunning()) {
                                                requestStartOrToggleVpn()
                                            }
                                        }
                                    },
                                    modifier = Modifier.fillMaxWidth()
                                ) {
                                    Text(
                                        if (alreadyConnectedSame) {
                                            "使用当前节点重试下载"
                                        } else if (viewModel.isVpnRunning()) {
                                            "切换到该节点并下载"
                                        } else {
                                            "连接所选节点并下载"
                                        }
                                    )
                                }
                            }
                        }
                    }
                }
            },
            confirmButton = {
                TextButton(
                    enabled = updateProgress == null && !pendingDownloadAfterConnect && !rel.downloadUrl.isNullOrBlank(),
                    onClick = {
                        viewModel.downloadUpdateApk(rel) { apkFile ->
                            showUpdateDialog = false
                            installApkFile(apkFile)
                        }
                    }
                ) { Text("下载并安装") }
            },
            dismissButton = {
                TextButton(
                    enabled = updateProgress == null && !pendingDownloadAfterConnect,
                    onClick = {
                        showUpdateDialog = false
                        viewModel.clearUpdateDownloadError()
                    }
                ) { Text("稍后再说") }
            }
        )
    }
}
