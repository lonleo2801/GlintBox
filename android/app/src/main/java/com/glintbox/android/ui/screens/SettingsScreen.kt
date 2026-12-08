package com.glintbox.android.ui.screens

import android.content.Intent
import android.net.Uri
import android.os.Build
import android.os.PowerManager
import android.provider.Settings
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.BatteryChargingFull
import androidx.compose.material.icons.filled.ChevronRight
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.Download
import androidx.compose.material.icons.filled.SystemUpdate
import androidx.compose.material.icons.filled.Upload
import androidx.compose.material.icons.filled.VpnLock
import androidx.compose.material.icons.outlined.Article
import androidx.compose.material.icons.outlined.Hub
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Card
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.RadioButton
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import com.glintbox.android.BuildConfig
import com.glintbox.android.model.AndroidSettings
import com.glintbox.android.model.AppState
import com.glintbox.android.model.AppThemePreference
import com.glintbox.android.model.ConfigProfileMode
import com.glintbox.android.model.ReconnectConfig

@Composable
fun SettingsScreen(
    state: AppState,
    isBusy: Boolean,
    onUpdateTheme: (AppThemePreference, Boolean) -> Unit,
    onUpdateAndroidSettings: ((AndroidSettings) -> AndroidSettings, Boolean) -> Unit,
    onUpdateReconnect: ((ReconnectConfig) -> ReconnectConfig) -> Unit,
    onUpdateNetworkPorts: (mixed: Int, clashApi: Int, allowLan: Boolean, autoCheckUpdate: Boolean) -> Unit,
    onSelectRawProfile: (String?) -> Unit,
    onDeleteRawProfile: (String) -> Unit,
    onRequestExportBackup: (password: String?) -> Unit,
    onRequestImportBackup: () -> Unit,
    onOpenConnections: () -> Unit,
    onOpenLogs: () -> Unit,
    onCheckUpdates: () -> Unit
) {
    val context = LocalContext.current
    var showExportDialog by remember { mutableStateOf(false) }
    var showPortsDialog by remember { mutableStateOf(false) }

    val isIgnoringBattery = remember {
        val pm = context.getSystemService(PowerManager::class.java)
        pm?.isIgnoringBatteryOptimizations(context.packageName) == true
    }

    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        contentPadding = PaddingValues(16.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        if (isBusy) {
            item { LinearProgressIndicator(modifier = Modifier.fillMaxWidth()) }
        }

        // Appearance
        item {
            Card(shape = RoundedCornerShape(20.dp)) {
                Column(
                    modifier = Modifier.padding(16.dp),
                    verticalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    Text("外观与主题", style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                    val themes = AppThemePreference.entries
                    SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                        themes.forEachIndexed { idx, pref ->
                            SegmentedButton(
                                selected = state.themePreference == pref,
                                onClick = { onUpdateTheme(pref, state.androidSettings.useDynamicColor) },
                                shape = SegmentedButtonDefaults.itemShape(index = idx, count = themes.size)
                            ) {
                                Text(pref.displayName)
                            }
                        }
                    }
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            horizontalArrangement = Arrangement.SpaceBetween,
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Column(modifier = Modifier.weight(1f)) {
                                Text("Material You 动态取色")
                                Text(
                                    "跟随系统壁纸配色（关闭则使用 GlintBox 品牌配色）",
                                    style = MaterialTheme.typography.labelSmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant
                                )
                            }
                            Switch(
                                checked = state.androidSettings.useDynamicColor,
                                onCheckedChange = { onUpdateTheme(state.themePreference, it) }
                            )
                        }
                    }
                }
            }
        }

        // Background Guard & Reconnect
        item {
            Card(shape = RoundedCornerShape(20.dp)) {
                Column(
                    modifier = Modifier.padding(16.dp),
                    verticalArrangement = Arrangement.spacedBy(10.dp)
                ) {
                    Text("连接守护与后台保活", style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                    SettingSwitchRow(
                        title = "断网 / 网络切换 / 唤醒自动重连",
                        subtitle = "Wi-Fi 与 5G 切换或息屏唤醒后自动校验并重连原节点",
                        checked = state.reconnect.autoReconnectEnabled,
                        onCheckedChange = { enabled -> onUpdateReconnect { it.copy(autoReconnectEnabled = enabled) } }
                    )
                    SettingSwitchRow(
                        title = "连续失败时临时切换备选节点",
                        subtitle = "主节点连续超时后暂切备用节点，后台持续探测原节点恢复后自动切回",
                        checked = state.reconnect.enableTemporaryFailover,
                        onCheckedChange = { enabled -> onUpdateReconnect { it.copy(enableTemporaryFailover = enabled) } }
                    )
                    SettingSwitchRow(
                        title = "通知栏实时显示网速",
                        checked = state.androidSettings.showNotificationSpeed,
                        onCheckedChange = { enabled -> onUpdateAndroidSettings({ it.copy(showNotificationSpeed = enabled) }, false) }
                    )
                    SettingSwitchRow(
                        title = "开机自动连接 VPN",
                        checked = state.androidSettings.autoConnectOnBoot,
                        onCheckedChange = { enabled -> onUpdateAndroidSettings({ it.copy(autoConnectOnBoot = enabled) }, false) }
                    )
                    SettingSwitchRow(
                        title = "允许部分系统/应用绕过 VPN (allowBypass)",
                        checked = state.androidSettings.allowBypassVpn,
                        onCheckedChange = { enabled -> onUpdateAndroidSettings({ it.copy(allowBypassVpn = enabled) }, true) }
                    )

                    Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        OutlinedButton(
                            onClick = {
                                val intent = Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS).apply {
                                    data = Uri.parse("package:${context.packageName}")
                                }
                                runCatching { context.startActivity(intent) }
                            },
                            modifier = Modifier.weight(1f)
                        ) {
                            Icon(Icons.Default.BatteryChargingFull, null)
                            Spacer(Modifier.width(4.dp))
                            Text(if (isIgnoringBattery) "已白名单" else "忽略电池优化")
                        }
                        OutlinedButton(
                            onClick = {
                                runCatching { context.startActivity(Intent(Settings.ACTION_VPN_SETTINGS)) }
                            },
                            modifier = Modifier.weight(1f)
                        ) {
                            Icon(Icons.Default.VpnLock, null)
                            Spacer(Modifier.width(4.dp))
                            Text("始终开启 VPN")
                        }
                    }

                    OutlinedButton(
                        onClick = {
                            val intent = Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS).apply {
                                data = Uri.parse("package:${context.packageName}")
                            }
                            runCatching { context.startActivity(intent) }
                        },
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Text("应用详情 / 自启动管理")
                    }

                    Text(
                        text = "免 Root 国产手机（荣耀 MagicOS / 华为 / 小米 / OPPO / vivo）建议：在「应用详情 -> 应用启动管理 / 省电策略」中关闭自动管理、允许自启动与后台活动，并授予通知与电池优化白名单。",
                        style = MaterialTheme.typography.labelSmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            }
        }

        // Cross-platform Backup (.glintbox.json)
        item {
            Card(shape = RoundedCornerShape(20.dp)) {
                Column(
                    modifier = Modifier.padding(16.dp),
                    verticalArrangement = Arrangement.spacedBy(10.dp)
                ) {
                    Text("配置备份与多端互通 (.glintbox.json)", style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                    Text(
                        "与 Windows 端 100% 互通，支持明文与 PBKDF2-SHA256 + AES-256-GCM 加密备份。",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                    Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                        OutlinedButton(onClick = { showExportDialog = true }, modifier = Modifier.weight(1f)) {
                            Icon(Icons.Default.Upload, null)
                            Spacer(Modifier.width(6.dp))
                            Text("导出配置")
                        }
                        OutlinedButton(onClick = onRequestImportBackup, modifier = Modifier.weight(1f)) {
                            Icon(Icons.Default.Download, null)
                            Spacer(Modifier.width(6.dp))
                            Text("导入配置")
                        }
                    }
                }
            }
        }

        // Raw Profiles if any
        if (state.rawProfiles.isNotEmpty()) {
            item {
                Card(shape = RoundedCornerShape(20.dp)) {
                    Column(
                        modifier = Modifier.padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        Text("配置模式 (托管节点 / 原始 JSON)", style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            RadioButton(
                                selected = state.profileMode == ConfigProfileMode.MANAGED,
                                onClick = { onSelectRawProfile(null) }
                            )
                            Text("托管模式（使用节点与规则页）")
                        }
                        state.rawProfiles.forEach { raw ->
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                RadioButton(
                                    selected = state.profileMode == ConfigProfileMode.RAW_JSON && state.activeRawProfileId == raw.id,
                                    onClick = { onSelectRawProfile(raw.id) }
                                )
                                Text(raw.name, modifier = Modifier.weight(1f))
                                IconButton(onClick = { onDeleteRawProfile(raw.id) }) {
                                    Icon(Icons.Default.Delete, contentDescription = "删除原始配置")
                                }
                            }
                        }
                    }
                }
            }
        }

        // Diagnostics, Ports & Update
        item {
            Card(shape = RoundedCornerShape(20.dp)) {
                Column(modifier = Modifier.padding(vertical = 4.dp)) {
                    SettingsNavRow("活跃连接管理", Icons.Outlined.Hub, onOpenConnections)
                    SettingsNavRow("运行日志与脱敏导出", Icons.Outlined.Article, onOpenLogs)
                    SettingsNavRow(
                        "本地端口与局域网共享 (Mixed ${state.mixedPort} / API ${state.clashApiPort})",
                        Icons.Default.ChevronRight,
                        { showPortsDialog = true }
                    )
                    SettingsNavRow(
                        "检查更新（当前 v${BuildConfig.VERSION_NAME}）",
                        Icons.Default.SystemUpdate,
                        onCheckUpdates
                    )
                }
            }
        }
    }

    if (showExportDialog) {
        var password by remember { mutableStateOf("") }
        AlertDialog(
            onDismissRequest = { showExportDialog = false },
            title = { Text("导出配置备份") },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text("留空密码将导出明文配置；输入密码将使用 AES-256-GCM 加密。")
                    OutlinedTextField(
                        value = password,
                        onValueChange = { password = it },
                        label = { Text("加密密码（可选）") },
                        visualTransformation = PasswordVisualTransformation(),
                        singleLine = true
                    )
                }
            },
            confirmButton = {
                TextButton(onClick = {
                    showExportDialog = false
                    onRequestExportBackup(password.takeIf { it.isNotEmpty() })
                }) { Text("选择保存位置") }
            },
            dismissButton = {
                TextButton(onClick = { showExportDialog = false }) { Text("取消") }
            }
        )
    }

    if (showPortsDialog) {
        var mixedStr by remember { mutableStateOf(state.mixedPort.toString()) }
        var apiStr by remember { mutableStateOf(state.clashApiPort.toString()) }
        var allowLan by remember { mutableStateOf(state.allowLan) }
        var autoCheckUpdate by remember { mutableStateOf(state.autoCheckAppUpdates) }
        AlertDialog(
            onDismissRequest = { showPortsDialog = false },
            title = { Text("高级网络与更新设置") },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    OutlinedTextField(value = mixedStr, onValueChange = { mixedStr = it }, label = { Text("Mixed 混合端口") }, singleLine = true)
                    OutlinedTextField(value = apiStr, onValueChange = { apiStr = it }, label = { Text("Clash API 端口") }, singleLine = true)
                    SettingSwitchRow("允许局域网设备连接代理 (0.0.0.0)", null, allowLan) { allowLan = it }
                    SettingSwitchRow("联网后自动检查 GitHub 新版本", null, autoCheckUpdate) { autoCheckUpdate = it }
                }
            },
            confirmButton = {
                TextButton(onClick = {
                    showPortsDialog = false
                    onUpdateNetworkPorts(
                        mixedStr.toIntOrNull() ?: state.mixedPort,
                        apiStr.toIntOrNull() ?: state.clashApiPort,
                        allowLan,
                        autoCheckUpdate
                    )
                }) { Text("保存") }
            },
            dismissButton = {
                TextButton(onClick = { showPortsDialog = false }) { Text("取消") }
            }
        )
    }
}

@Composable
private fun SettingSwitchRow(
    title: String,
    subtitle: String? = null,
    checked: Boolean,
    onCheckedChange: (Boolean) -> Unit
) {
    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically
    ) {
        Column(modifier = Modifier.weight(1f).padding(end = 12.dp)) {
            Text(title, style = MaterialTheme.typography.bodyMedium)
            if (!subtitle.isNullOrBlank()) {
                Text(subtitle, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
            }
        }
        Switch(checked = checked, onCheckedChange = onCheckedChange)
    }
}

@Composable
private fun SettingsNavRow(
    title: String,
    icon: androidx.compose.ui.graphics.vector.ImageVector,
    onClick: () -> Unit
) {
    TextButton(
        onClick = onClick,
        modifier = Modifier.fillMaxWidth(),
        contentPadding = PaddingValues(horizontal = 16.dp, vertical = 14.dp)
    ) {
        Icon(icon, contentDescription = null)
        Spacer(Modifier.width(12.dp))
        Text(title, modifier = Modifier.weight(1f), color = MaterialTheme.colorScheme.onSurface)
        Icon(Icons.Default.ChevronRight, contentDescription = null, tint = MaterialTheme.colorScheme.onSurfaceVariant)
    }
}
