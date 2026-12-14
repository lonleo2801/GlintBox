package com.glintbox.android.remote.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CloudQueue
import androidx.compose.material.icons.filled.Computer
import androidx.compose.material.icons.filled.DeleteOutline
import androidx.compose.material.icons.filled.Edit
import androidx.compose.material.icons.filled.Link
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.QrCodeScanner
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.AssistChip
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.glintbox.android.remote.DiscoveredLanHost
import com.glintbox.android.remote.PairedHostRecord
import com.glintbox.android.remote.RelayHostPresence
import com.glintbox.android.remote.RelaySettings
import com.glintbox.android.ui.theme.LocalGlintColors

@Composable
fun RemoteDevicesScreen(
    pairedHosts: List<PairedHostRecord>,
    discoveredHosts: List<DiscoveredLanHost>,
    wanPresences: Map<String, RelayHostPresence>,
    relaySettings: RelaySettings,
    relayTestResult: String?,
    isTestingRelay: Boolean,
    isScanning: Boolean,
    onRefreshLan: () -> Unit,
    onOpenQrScanner: () -> Unit,
    onConnectPairingUri: (String) -> Unit,
    onConnectPairedHost: (PairedHostRecord, List<String>) -> Unit,
    onUpdatePairedHostEndpoint: (String, String, Int) -> Unit,
    onRemovePairedHost: (String) -> Unit,
    onSaveRelaySettings: (RelaySettings) -> Unit,
    onTestRelayConnection: (String, String) -> Unit
) {
    val glintColors = LocalGlintColors.current
    var showManualUriDialog by remember { mutableStateOf(false) }
    var showRelayDialog by remember { mutableStateOf(false) }
    var editingHost by remember { mutableStateOf<PairedHostRecord?>(null) }
    var hostPendingDelete by remember { mutableStateOf<PairedHostRecord?>(null) }

    LaunchedEffect(Unit) {
        onRefreshLan()
    }

    Scaffold { innerPadding ->
        LazyColumn(
            modifier = Modifier
                .fillMaxSize()
                .padding(innerPadding),
            contentPadding = PaddingValues(16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            item {
                Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Text(
                        text = "远程桌面控制 (局域网 + 跨网穿透)",
                        style = MaterialTheme.typography.headlineSmall,
                        fontWeight = FontWeight.Bold
                    )
                    Text(
                        text = "首次在电脑端「远程桌面」开启服务并扫码配对后，系统按「局域网直连 → 公网 IPv6 直连 → VPS 端到端加密中继」自动切换；支持管理员窗口、声音回传、中文输入、剪贴板和隐私黑屏。",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )

                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        Button(
                            onClick = onOpenQrScanner,
                            modifier = Modifier.weight(1f)
                        ) {
                            Icon(Icons.Default.QrCodeScanner, contentDescription = null, modifier = Modifier.size(18.dp))
                            Spacer(Modifier.width(6.dp))
                            Text("扫码配对电脑", maxLines = 1, overflow = TextOverflow.Ellipsis)
                        }

                        FilledTonalButton(
                            onClick = onRefreshLan,
                            enabled = !isScanning
                        ) {
                            Icon(Icons.Default.Refresh, contentDescription = null, modifier = Modifier.size(18.dp))
                            Spacer(Modifier.width(4.dp))
                            Text("刷新", maxLines = 1)
                        }

                        OutlinedButton(onClick = { showManualUriDialog = true }) {
                            Icon(Icons.Default.Link, contentDescription = null, modifier = Modifier.size(18.dp))
                            Spacer(Modifier.width(4.dp))
                            Text("粘贴码", maxLines = 1)
                        }
                    }

                    Card(
                        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.45f)),
                        shape = RoundedCornerShape(14.dp)
                    ) {
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(horizontal = 12.dp, vertical = 10.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(10.dp)
                        ) {
                            Icon(
                                Icons.Default.CloudQueue,
                                contentDescription = null,
                                tint = if (relaySettings.enabled) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant
                            )
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text = if (relaySettings.enabled && relaySettings.serverAddress.isNotBlank()) {
                                        "跨网中继已启用"
                                    } else {
                                        "跨网中继未配置（仅局域网直连）"
                                    },
                                    style = MaterialTheme.typography.labelLarge,
                                    fontWeight = FontWeight.SemiBold
                                )
                                Text(
                                    text = if (relaySettings.enabled && relaySettings.serverAddress.isNotBlank()) {
                                        relaySettings.serverAddress
                                    } else {
                                        "扫码含中继信息的二维码可自动填入，或手动设置自建 VPS"
                                    },
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            }
                            TextButton(onClick = { showRelayDialog = true }) {
                                Text("中继设置")
                            }
                        }
                    }

                    if (isScanning) {
                        LinearProgressIndicator(modifier = Modifier.fillMaxWidth())
                    }
                }
            }

            item {
                Text(
                    text = "已配对电脑 (${pairedHosts.size})",
                    style = MaterialTheme.typography.titleMedium,
                    fontWeight = FontWeight.SemiBold,
                    modifier = Modifier.padding(top = 4.dp)
                )
            }

            if (pairedHosts.isEmpty()) {
                item {
                    Card(
                        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.5f)),
                        shape = RoundedCornerShape(16.dp)
                    ) {
                        Column(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(16.dp),
                            verticalArrangement = Arrangement.spacedBy(6.dp)
                        ) {
                            Text("尚未配对任何 Windows 电脑", fontWeight = FontWeight.Medium)
                            Text(
                                "在电脑端 GlintBox 打开左侧「远程桌面」，启用服务后点击「扫码配对电脑」扫描屏幕上的二维码即可绑定。",
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        }
                    }
                }
            } else {
                items(pairedHosts, key = { it.hostId }) { host ->
                    val liveDiscovery = discoveredHosts.firstOrNull {
                        it.hostId.equals(host.hostId, ignoreCase = true)
                    }
                    val wanPresence = wanPresences[host.hostId.lowercase()]?.takeIf { it.online }
                    val preferredIps = ((liveDiscovery?.lanIps ?: emptyList()) + (wanPresence?.lanIps ?: emptyList())).distinct()
                    val ipSummary = (preferredIps + host.lanIps).distinct().take(2).joinToString(" / ")
                    val hasIpv6 = (wanPresence?.publicIpv6s?.isNotEmpty() == true) || host.publicIpv6s.isNotEmpty()
                    val effectivePort = liveDiscovery?.port ?: wanPresence?.listenPort ?: host.port

                    val badgeInfo = when {
                        liveDiscovery != null -> "局域网在线" to glintColors.success
                        wanPresence != null && hasIpv6 -> "公网在线 · IPv6" to MaterialTheme.colorScheme.primary
                        wanPresence != null -> "公网在线 · 中继" to MaterialTheme.colorScheme.tertiary
                        !host.relayServer.isNullOrBlank() || (relaySettings.enabled && relaySettings.serverAddress.isNotBlank()) ->
                            "离线 / 重试" to MaterialTheme.colorScheme.onSurfaceVariant
                        else -> null
                    }

                    Card(
                        shape = RoundedCornerShape(16.dp),
                        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surface)
                    ) {
                        Column(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(14.dp),
                            verticalArrangement = Arrangement.spacedBy(10.dp)
                        ) {
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Icon(
                                    Icons.Default.Computer,
                                    contentDescription = null,
                                    tint = MaterialTheme.colorScheme.primary
                                )
                                Spacer(Modifier.width(10.dp))
                                Column(modifier = Modifier.weight(1f)) {
                                    Text(
                                        text = liveDiscovery?.hostName ?: wanPresence?.hostName ?: host.hostName,
                                        style = MaterialTheme.typography.titleMedium,
                                        fontWeight = FontWeight.SemiBold,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                    val relayHint = host.relayServer?.let { " · 中继 $it" }.orEmpty()
                                    Text(
                                        text = "${ipSummary.ifBlank { "跨网主机" }} : $effectivePort · 指纹 ${host.certFingerprintSha256.take(8)}$relayHint",
                                        style = MaterialTheme.typography.bodySmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                }
                                badgeInfo?.let { (badgeText, badgeColor) ->
                                    Surface(
                                        color = badgeColor.copy(alpha = 0.16f),
                                        shape = RoundedCornerShape(999.dp)
                                    ) {
                                        Text(
                                            text = badgeText,
                                            color = badgeColor,
                                            style = MaterialTheme.typography.labelSmall,
                                            modifier = Modifier.padding(horizontal = 8.dp, vertical = 4.dp)
                                        )
                                    }
                                }
                            }

                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.spacedBy(8.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Button(
                                    onClick = { onConnectPairedHost(host, preferredIps) },
                                    modifier = Modifier.weight(1f)
                                ) {
                                    Icon(Icons.Default.PlayArrow, contentDescription = null, modifier = Modifier.size(18.dp))
                                    Spacer(Modifier.width(4.dp))
                                    Text(if (liveDiscovery == null && wanPresence != null) "跨网控制" else "连接控制")
                                }
                                IconButton(onClick = { editingHost = host }) {
                                    Icon(Icons.Default.Edit, contentDescription = "修改 IP / 端口")
                                }
                                IconButton(onClick = { hostPendingDelete = host }) {
                                    Icon(
                                        Icons.Default.DeleteOutline,
                                        contentDescription = "撤销配对",
                                        tint = MaterialTheme.colorScheme.error
                                    )
                                }
                            }
                        }
                    }
                }
            }

            item {
                Text(
                    text = "局域网发现的电脑 (${discoveredHosts.size})",
                    style = MaterialTheme.typography.titleMedium,
                    fontWeight = FontWeight.SemiBold,
                    modifier = Modifier.padding(top = 6.dp)
                )
            }

            if (discoveredHosts.isEmpty()) {
                item {
                    Text(
                        text = if (isScanning) "正在广播探测同一 Wi-Fi / 局域网内的 GlintBox 电脑..." else "暂未探测到局域网在线主机，请确认电脑已开启远程桌面且处于同一网段。",
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            } else {
                items(discoveredHosts, key = { "lan_${it.hostId}" }) { lanHost ->
                    val pairedMatch = pairedHosts.firstOrNull {
                        it.hostId.equals(lanHost.hostId, ignoreCase = true)
                    }
                    Card(
                        shape = RoundedCornerShape(14.dp),
                        colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.45f))
                    ) {
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(14.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(10.dp)
                        ) {
                            Column(modifier = Modifier.weight(1f)) {
                                Text(lanHost.hostName, fontWeight = FontWeight.SemiBold)
                                Text(
                                    text = "${lanHost.lanIps.firstOrNull().orEmpty()}:${lanHost.port} · 指纹 ${lanHost.fingerprintSha256.take(8)}",
                                    style = MaterialTheme.typography.bodySmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant
                                )
                            }
                            if (pairedMatch != null) {
                                AssistChip(
                                    onClick = { onConnectPairedHost(pairedMatch, lanHost.lanIps) },
                                    label = { Text("已配对 · 直连") }
                                )
                            } else {
                                OutlinedButton(onClick = onOpenQrScanner) {
                                    Text("扫码绑定")
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    if (showManualUriDialog) {
        var uriInput by remember { mutableStateOf("") }
        AlertDialog(
            onDismissRequest = { showManualUriDialog = false },
            title = { Text("粘贴配对链接") },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text("从电脑端「复制链接」后粘贴 glintbox-rd://pair?... 即可配对并连接。")
                    OutlinedTextField(
                        value = uriInput,
                        onValueChange = { uriInput = it },
                        label = { Text("glintbox-rd://pair?...") },
                        maxLines = 4,
                        modifier = Modifier.fillMaxWidth()
                    )
                }
            },
            confirmButton = {
                TextButton(
                    enabled = uriInput.trim().isNotEmpty(),
                    onClick = {
                        showManualUriDialog = false
                        onConnectPairingUri(uriInput.trim())
                    }
                ) { Text("配对并连接") }
            },
            dismissButton = {
                TextButton(onClick = { showManualUriDialog = false }) { Text("取消") }
            }
        )
    }

    editingHost?.let { host ->
        var ipText by remember(host.hostId) { mutableStateOf(host.lanIps.firstOrNull().orEmpty()) }
        var portText by remember(host.hostId) { mutableStateOf(host.port.toString()) }
        AlertDialog(
            onDismissRequest = { editingHost = null },
            title = { Text("设置直连地址 · ${host.hostName}") },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedTextField(
                        value = ipText,
                        onValueChange = { ipText = it },
                        label = { Text("电脑局域网 IPv4") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    OutlinedTextField(
                        value = portText,
                        onValueChange = { portText = it.filter { ch -> ch.isDigit() } },
                        label = { Text("TCP 端口 (默认 19789)") },
                        singleLine = true,
                        keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Number),
                        modifier = Modifier.fillMaxWidth()
                    )
                }
            },
            confirmButton = {
                TextButton(
                    enabled = ipText.trim().isNotEmpty(),
                    onClick = {
                        val p = portText.toIntOrNull()?.coerceIn(1, 65535) ?: host.port
                        onUpdatePairedHostEndpoint(host.hostId, ipText.trim(), p)
                        editingHost = null
                    }
                ) { Text("保存") }
            },
            dismissButton = {
                TextButton(onClick = { editingHost = null }) { Text("取消") }
            }
        )
    }

    hostPendingDelete?.let { host ->
        AlertDialog(
            onDismissRequest = { hostPendingDelete = null },
            title = { Text("撤销配对信任") },
            text = { Text("确定解绑电脑「${host.hostName}」吗？解绑后需重新扫码才能连接。") },
            confirmButton = {
                TextButton(
                    onClick = {
                        onRemovePairedHost(host.hostId)
                        hostPendingDelete = null
                    }
                ) { Text("解绑", color = MaterialTheme.colorScheme.error) }
            },
            dismissButton = {
                TextButton(onClick = { hostPendingDelete = null }) { Text("取消") }
            }
        )
    }

    if (showRelayDialog) {
        var enabledInput by remember(relaySettings) { mutableStateOf(relaySettings.enabled) }
        var serverInput by remember(relaySettings) { mutableStateOf(relaySettings.serverAddress) }
        var tokenInput by remember(relaySettings) { mutableStateOf(relaySettings.accessToken) }
        var ipv6Input by remember(relaySettings) { mutableStateOf(relaySettings.allowWanDirectIpv6) }
        var udpP2pInput by remember(relaySettings) { mutableStateOf(relaySettings.allowWanUdpP2p) }

        AlertDialog(
            onDismissRequest = { showRelayDialog = false },
            title = { Text("跨网直连与 VPS 加密中继") },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween
                    ) {
                        Text("启用跨网信令与加密中继", style = MaterialTheme.typography.bodyMedium)
                        Switch(checked = enabledInput, onCheckedChange = { enabledInput = it })
                    }
                    OutlinedTextField(
                        value = serverInput,
                        onValueChange = { serverInput = it },
                        label = { Text("服务器地址 (IP:端口)") },
                        placeholder = { Text("1.2.3.4:19790") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    OutlinedTextField(
                        value = tokenInput,
                        onValueChange = { tokenInput = it },
                        label = { Text("共享访问密钥 (--token)") },
                        visualTransformation = PasswordVisualTransformation(),
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween
                    ) {
                        Text("优先公网 IPv6 直连", style = MaterialTheme.typography.bodyMedium)
                        Switch(checked = ipv6Input, onCheckedChange = { ipv6Input = it })
                    }
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween
                    ) {
                        Text("优先 IPv4 UDP 打洞直连（免流量）", style = MaterialTheme.typography.bodyMedium)
                        Switch(checked = udpP2pInput, onCheckedChange = { udpP2pInput = it })
                    }
                    OutlinedButton(
                        enabled = !isTestingRelay && serverInput.isNotBlank() && tokenInput.isNotBlank(),
                        onClick = { onTestRelayConnection(serverInput.trim(), tokenInput.trim()) },
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Text(if (isTestingRelay) "正在测试连通性..." else "测试中继连通性")
                    }
                    if (!relayTestResult.isNullOrBlank()) {
                        Text(
                            text = relayTestResult,
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.primary
                        )
                    }
                }
            },
            confirmButton = {
                TextButton(
                    onClick = {
                        onSaveRelaySettings(
                            RelaySettings(
                                enabled = enabledInput,
                                serverAddress = serverInput.trim(),
                                accessToken = tokenInput.trim(),
                                allowWanDirectIpv6 = ipv6Input,
                                allowWanUdpP2p = udpP2pInput
                            )
                        )
                        showRelayDialog = false
                    }
                ) { Text("保存") }
            },
            dismissButton = {
                TextButton(onClick = { showRelayDialog = false }) { Text("取消") }
            }
        )
    }
}
