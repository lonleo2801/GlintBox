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
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.AltRoute
import androidx.compose.material.icons.filled.Dashboard
import androidx.compose.material.icons.filled.Dns
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Icon
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.OutlinedTextField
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
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import androidx.core.content.ContextCompat
import androidx.core.content.FileProvider
import com.glintbox.android.core.storage.BackupService
import com.glintbox.android.core.util.FormatUtils
import com.glintbox.android.model.BackupImportMode
import com.glintbox.android.model.VpnStatus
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
    SETTINGS("设置")
}

private enum class SubRoute {
    NONE,
    QR_SCANNER,
    PER_APP_PROXY,
    DNS_SETTINGS,
    CONNECTIONS,
    LOGS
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
    initialBackupJson: String?,
    autoConnectRequested: Boolean
) {
    val context = LocalContext.current
    val snackbarHostState = remember { SnackbarHostState() }
    var activeTab by remember { mutableStateOf(MainTab.DASHBOARD) }
    var subRoute by remember { mutableStateOf(SubRoute.NONE) }
    var pendingExportPassword by remember { mutableStateOf<String?>(null) }
    var pendingBackupJsonToImport by remember { mutableStateOf(initialBackupJson) }
    var showUpdateDialog by remember { mutableStateOf(false) }
    var askedNotificationPermission by remember { mutableStateOf(false) }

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
        subRoute = SubRoute.NONE
    }

    when (subRoute) {
        SubRoute.QR_SCANNER -> {
            QrScannerScreen(
                onBack = { subRoute = SubRoute.NONE },
                onResult = { scanned ->
                    subRoute = SubRoute.NONE
                    viewModel.importInput(scanned)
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
                            icon = { Icon(Icons.Default.AltRoute, contentDescription = null) },
                            label = { Text(MainTab.ROUTING.label) }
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
        AlertDialog(
            onDismissRequest = { if (updateProgress == null) showUpdateDialog = false },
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
                }
            },
            confirmButton = {
                TextButton(
                    enabled = updateProgress == null && !rel.downloadUrl.isNullOrBlank(),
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
                    enabled = updateProgress == null,
                    onClick = { showUpdateDialog = false }
                ) { Text("稍后再说") }
            }
        )
    }
}
