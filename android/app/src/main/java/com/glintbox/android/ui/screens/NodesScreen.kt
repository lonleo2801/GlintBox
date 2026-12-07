package com.glintbox.android.ui.screens

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.Image
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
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
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.ContentCopy
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.Edit
import androidx.compose.material.icons.filled.MoreVert
import androidx.compose.material.icons.filled.QrCode
import androidx.compose.material.icons.filled.QrCodeScanner
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.RssFeed
import androidx.compose.material.icons.filled.Search
import androidx.compose.material.icons.filled.Speed
import androidx.compose.material.icons.filled.Star
import androidx.compose.material.icons.outlined.StarOutline
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.Checkbox
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.FilterChip
import androidx.compose.material3.FloatingActionButton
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
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.glintbox.android.core.util.FormatUtils
import com.glintbox.android.core.util.QrCodeUtils
import com.glintbox.android.model.AppState
import com.glintbox.android.model.NodeProfile
import com.glintbox.android.model.NodeProtocol
import com.glintbox.android.model.SubscriptionProfile
import com.glintbox.android.ui.theme.LocalGlintColors

@Composable
fun NodesScreen(
    state: AppState,
    isBusy: Boolean,
    onSelectNode: (String) -> Unit,
    onToggleStar: (String) -> Unit,
    onTestNodeLatency: (String) -> Unit,
    onTestAllLatency: () -> Unit,
    onDeleteNode: (String) -> Unit,
    onSaveNode: (NodeProfile) -> Unit,
    onImportInput: (rawText: String, subName: String, useProxy: Boolean, asRawJson: Boolean) -> Unit,
    onRefreshSubscription: (String) -> Unit,
    onRefreshAllSubscriptions: () -> Unit,
    onRenameSubscription: (String, String) -> Unit,
    onDeleteSubscription: (String) -> Unit,
    onShareLink: (NodeProfile) -> String?,
    onOpenQrScanner: () -> Unit
) {
    val clipboard = LocalClipboardManager.current
    var searchQuery by remember { mutableStateOf("") }
    var filterMode by remember { mutableStateOf("ALL") } // ALL, STARRED, or subscriptionId
    var showImportDialog by remember { mutableStateOf(false) }
    var showSubsDialog by remember { mutableStateOf(false) }
    var editingNode by remember { mutableStateOf<NodeProfile?>(null) }
    var sharingQrNode by remember { mutableStateOf<NodeProfile?>(null) }

    val filteredNodes = remember(state.nodes, searchQuery, filterMode) {
        state.nodes.filter { node ->
            val matchFilter = when (filterMode) {
                "ALL" -> true
                "STARRED" -> node.isStarred
                else -> node.subscriptionId == filterMode
            }
            val q = searchQuery.trim()
            val matchSearch = q.isEmpty() ||
                node.name.contains(q, ignoreCase = true) ||
                node.server.contains(q, ignoreCase = true) ||
                (node.regionDisplay ?: "").contains(q, ignoreCase = true)
            matchFilter && matchSearch
        }
    }

    Scaffold(
        floatingActionButton = {
            FloatingActionButton(onClick = { showImportDialog = true }) {
                Icon(Icons.Default.Add, contentDescription = "导入节点或订阅")
            }
        }
    ) { innerPadding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(innerPadding)
                .padding(horizontal = 16.dp, vertical = 10.dp),
            verticalArrangement = Arrangement.spacedBy(10.dp)
        ) {
            // Top action row
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                verticalAlignment = Alignment.CenterVertically
            ) {
                OutlinedTextField(
                    value = searchQuery,
                    onValueChange = { searchQuery = it },
                    placeholder = { Text("搜索节点、地区或服务器") },
                    leadingIcon = { Icon(Icons.Default.Search, contentDescription = null) },
                    singleLine = true,
                    shape = RoundedCornerShape(16.dp),
                    modifier = Modifier.weight(1f)
                )
                IconButton(onClick = onOpenQrScanner) {
                    Icon(Icons.Default.QrCodeScanner, contentDescription = "扫码导入")
                }
                IconButton(onClick = { showSubsDialog = true }) {
                    Icon(Icons.Default.RssFeed, contentDescription = "订阅管理")
                }
                IconButton(onClick = onTestAllLatency, enabled = !isBusy && state.nodes.isNotEmpty()) {
                    Icon(Icons.Default.Speed, contentDescription = "全部测延迟")
                }
            }

            // Filter chips
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .horizontalScroll(rememberScrollState()),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                FilterChip(
                    selected = filterMode == "ALL",
                    onClick = { filterMode = "ALL" },
                    label = { Text("全部 (${state.nodes.size})") }
                )
                FilterChip(
                    selected = filterMode == "STARRED",
                    onClick = { filterMode = "STARRED" },
                    label = { Text("星标 (${state.nodes.count { it.isStarred }})") }
                )
                state.subscriptions.forEach { sub ->
                    val count = state.nodes.count { it.subscriptionId == sub.id }
                    FilterChip(
                        selected = filterMode == sub.id,
                        onClick = { filterMode = sub.id },
                        label = { Text("${sub.name} ($count)") }
                    )
                }
            }

            if (isBusy) {
                LinearProgressIndicator(modifier = Modifier.fillMaxWidth())
            }

            if (filteredNodes.isEmpty()) {
                Box(modifier = Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                    Column(horizontalAlignment = Alignment.CenterHorizontally, verticalArrangement = Arrangement.spacedBy(10.dp)) {
                        Text(
                            text = if (state.nodes.isEmpty()) "暂无节点，点击右下角 + 导入链接/订阅或右上角扫码" else "没有匹配的节点",
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            OutlinedButton(onClick = { showImportDialog = true }) { Text("导入链接 / 订阅") }
                            OutlinedButton(onClick = onOpenQrScanner) { Text("扫码导入") }
                        }
                    }
                }
            } else {
                LazyColumn(
                    modifier = Modifier.fillMaxSize(),
                    contentPadding = PaddingValues(bottom = 84.dp),
                    verticalArrangement = Arrangement.spacedBy(10.dp)
                ) {
                    items(filteredNodes, key = { it.id }) { node ->
                        NodeItemCard(
                            node = node,
                            isSelected = node.id == state.activeNodeId,
                            onSelect = { onSelectNode(node.id) },
                            onToggleStar = { onToggleStar(node.id) },
                            onTestLatency = { onTestNodeLatency(node.id) },
                            onEdit = { editingNode = node },
                            onShowQr = { sharingQrNode = node },
                            onCopyLink = {
                                onShareLink(node)?.let { link ->
                                    clipboard.setText(AnnotatedString(link))
                                }
                            },
                            onDelete = { onDeleteNode(node.id) }
                        )
                    }
                }
            }
        }
    }

    if (showImportDialog) {
        ImportNodeOrSubDialog(
            initialText = clipboard.getText()?.text.orEmpty().takeIf {
                it.contains("://") || it.contains("proxies:") || it.trimStart().startsWith("{")
            }.orEmpty(),
            onDismiss = { showImportDialog = false },
            onAddManualNode = {
                showImportDialog = false
                editingNode = NodeProfile(name = "新建节点", protocol = NodeProtocol.VLESS, port = 443)
            },
            onConfirm = { text, name, useProxy, asRaw ->
                showImportDialog = false
                onImportInput(text, name, useProxy, asRaw)
            }
        )
    }

    if (showSubsDialog) {
        SubscriptionsManageDialog(
            subscriptions = state.subscriptions,
            onDismiss = { showSubsDialog = false },
            onRefreshOne = onRefreshSubscription,
            onRefreshAll = onRefreshAllSubscriptions,
            onRename = onRenameSubscription,
            onDelete = onDeleteSubscription
        )
    }

    editingNode?.let { node ->
        NodeEditorDialog(
            node = node,
            onDismiss = { editingNode = null },
            onSave = { updated ->
                editingNode = null
                onSaveNode(updated)
            }
        )
    }

    sharingQrNode?.let { node ->
        val shareUri = onShareLink(node)
        NodeQrShareDialog(
            nodeName = node.name,
            shareUri = shareUri,
            onDismiss = { sharingQrNode = null },
            onCopy = {
                if (!shareUri.isNullOrBlank()) clipboard.setText(AnnotatedString(shareUri))
            }
        )
    }
}

@Composable
private fun NodeItemCard(
    node: NodeProfile,
    isSelected: Boolean,
    onSelect: () -> Unit,
    onToggleStar: () -> Unit,
    onTestLatency: () -> Unit,
    onEdit: () -> Unit,
    onShowQr: () -> Unit,
    onCopyLink: () -> Unit,
    onDelete: () -> Unit
) {
    val glintColors = LocalGlintColors.current
    var showMenu by remember { mutableStateOf(false) }

    Card(
        onClick = onSelect,
        shape = RoundedCornerShape(18.dp),
        border = if (isSelected) BorderStroke(1.5.dp, MaterialTheme.colorScheme.primary) else null,
        colors = CardDefaults.cardColors(
            containerColor = if (isSelected) MaterialTheme.colorScheme.primaryContainer.copy(alpha = 0.45f)
            else MaterialTheme.colorScheme.surface
        )
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 14.dp, vertical = 12.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            if (isSelected) {
                Icon(
                    Icons.Default.CheckCircle,
                    contentDescription = null,
                    tint = MaterialTheme.colorScheme.primary,
                    modifier = Modifier.size(20.dp)
                )
                Spacer(Modifier.width(8.dp))
            }

            Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text(
                    text = node.name,
                    style = MaterialTheme.typography.titleSmall,
                    fontWeight = FontWeight.SemiBold,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                Row(
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(6.dp)
                ) {
                    Surface(
                        shape = RoundedCornerShape(6.dp),
                        color = MaterialTheme.colorScheme.secondaryContainer
                    ) {
                        Text(
                            node.protocol.displayName,
                            style = MaterialTheme.typography.labelSmall,
                            modifier = Modifier.padding(horizontal = 6.dp, vertical = 2.dp)
                        )
                    }
                    Text(
                        text = node.regionDisplay ?: "未识别",
                        style = MaterialTheme.typography.labelSmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                    Text(
                        text = "${node.server}:${node.port}",
                        style = MaterialTheme.typography.labelSmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                        maxLines = 1,
                        overflow = TextOverflow.Ellipsis
                    )
                }
            }

            val latency = node.lastLatencyMs
            val (latText, latColor) = when {
                latency == null -> "--" to MaterialTheme.colorScheme.onSurfaceVariant
                latency < 0 -> "超时" to glintColors.danger
                latency < 150 -> "${latency}ms" to glintColors.success
                latency < 400 -> "${latency}ms" to glintColors.warning
                else -> "${latency}ms" to glintColors.danger
            }

            Text(
                text = latText,
                color = latColor,
                style = MaterialTheme.typography.labelMedium,
                fontWeight = FontWeight.Bold,
                modifier = Modifier
                    .clickable(onClick = onTestLatency)
                    .padding(horizontal = 8.dp, vertical = 6.dp)
            )

            IconButton(onClick = onToggleStar, modifier = Modifier.size(34.dp)) {
                Icon(
                    imageVector = if (node.isStarred) Icons.Default.Star else Icons.Outlined.StarOutline,
                    contentDescription = "收藏",
                    tint = if (node.isStarred) glintColors.warning else MaterialTheme.colorScheme.onSurfaceVariant,
                    modifier = Modifier.size(20.dp)
                )
            }

            Box {
                IconButton(onClick = { showMenu = true }, modifier = Modifier.size(34.dp)) {
                    Icon(Icons.Default.MoreVert, contentDescription = "更多操作", modifier = Modifier.size(20.dp))
                }
                DropdownMenu(expanded = showMenu, onDismissRequest = { showMenu = false }) {
                    DropdownMenuItem(
                        text = { Text("测延迟") },
                        leadingIcon = { Icon(Icons.Default.Speed, null) },
                        onClick = { showMenu = false; onTestLatency() }
                    )
                    DropdownMenuItem(
                        text = { Text("编辑参数") },
                        leadingIcon = { Icon(Icons.Default.Edit, null) },
                        onClick = { showMenu = false; onEdit() }
                    )
                    DropdownMenuItem(
                        text = { Text("二维码分享") },
                        leadingIcon = { Icon(Icons.Default.QrCode, null) },
                        onClick = { showMenu = false; onShowQr() }
                    )
                    DropdownMenuItem(
                        text = { Text("复制分享链接") },
                        leadingIcon = { Icon(Icons.Default.ContentCopy, null) },
                        onClick = { showMenu = false; onCopyLink() }
                    )
                    DropdownMenuItem(
                        text = { Text("删除节点") },
                        leadingIcon = { Icon(Icons.Default.Delete, null) },
                        onClick = { showMenu = false; onDelete() }
                    )
                }
            }
        }
    }
}

@Composable
private fun ImportNodeOrSubDialog(
    initialText: String,
    onDismiss: () -> Unit,
    onAddManualNode: () -> Unit,
    onConfirm: (rawText: String, subName: String, useProxy: Boolean, asRawJson: Boolean) -> Unit
) {
    var rawText by remember { mutableStateOf(initialText) }
    var subName by remember { mutableStateOf("") }
    var useProxy by remember { mutableStateOf(false) }
    var asRawJson by remember { mutableStateOf(false) }

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("导入节点 / 订阅") },
        text = {
            Column(
                modifier = Modifier.verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                OutlinedTextField(
                    value = rawText,
                    onValueChange = { rawText = it },
                    label = { Text("订阅 URL / 分享链接 / Base64 / Clash YAML / JSON") },
                    minLines = 4,
                    maxLines = 8,
                    modifier = Modifier.fillMaxWidth()
                )
                OutlinedTextField(
                    value = subName,
                    onValueChange = { subName = it },
                    label = { Text("名称（导入订阅 URL 或原始配置时使用）") },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth()
                )
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Checkbox(checked = useProxy, onCheckedChange = { useProxy = it })
                    Text("通过当前代理拉取订阅", style = MaterialTheme.typography.bodySmall)
                }
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Checkbox(checked = asRawJson, onCheckedChange = { asRawJson = it })
                    Text("完整 sing-box JSON 时保留为原始配置模式", style = MaterialTheme.typography.bodySmall)
                }
                TextButton(onClick = onAddManualNode) {
                    Text("或手动创建单个节点...")
                }
            }
        },
        confirmButton = {
            TextButton(onClick = { onConfirm(rawText, subName, useProxy, asRawJson) }) {
                Text("导入")
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) { Text("取消") }
        }
    )
}

@Composable
private fun SubscriptionsManageDialog(
    subscriptions: List<SubscriptionProfile>,
    onDismiss: () -> Unit,
    onRefreshOne: (String) -> Unit,
    onRefreshAll: () -> Unit,
    onRename: (String, String) -> Unit,
    onDelete: (String) -> Unit
) {
    var renamingSub by remember { mutableStateOf<SubscriptionProfile?>(null) }
    var renameText by remember { mutableStateOf("") }

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("订阅管理 (${subscriptions.size})") },
        text = {
            if (subscriptions.isEmpty()) {
                Text("暂无订阅，可在节点页点击右下角 + 粘贴订阅 URL 导入。")
            } else {
                Column(
                    modifier = Modifier.verticalScroll(rememberScrollState()),
                    verticalArrangement = Arrangement.spacedBy(10.dp)
                ) {
                    subscriptions.forEach { sub ->
                        Card(
                            colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.5f))
                        ) {
                            Column(modifier = Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                Row(verticalAlignment = Alignment.CenterVertically) {
                                    Text(sub.name, fontWeight = FontWeight.SemiBold, modifier = Modifier.weight(1f))
                                    IconButton(onClick = { onRefreshOne(sub.id) }, modifier = Modifier.size(32.dp)) {
                                        Icon(Icons.Default.Refresh, contentDescription = "刷新", modifier = Modifier.size(18.dp))
                                    }
                                    IconButton(
                                        onClick = { renamingSub = sub; renameText = sub.name },
                                        modifier = Modifier.size(32.dp)
                                    ) {
                                        Icon(Icons.Default.Edit, contentDescription = "重命名", modifier = Modifier.size(18.dp))
                                    }
                                    IconButton(onClick = { onDelete(sub.id) }, modifier = Modifier.size(32.dp)) {
                                        Icon(Icons.Default.Delete, contentDescription = "删除", modifier = Modifier.size(18.dp))
                                    }
                                }
                                sub.userInfo?.let { info ->
                                    val totalText = info.totalBytes?.let { FormatUtils.formatBytes(it) } ?: "未知总量"
                                    Text(
                                        "已用 ${FormatUtils.formatBytes(info.usedBytes)} / $totalText (${info.usagePercentage.toInt()}%)",
                                        style = MaterialTheme.typography.labelSmall
                                    )
                                }
                                sub.lastError?.let {
                                    Text("错误: $it", color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.labelSmall)
                                }
                            }
                        }
                    }
                }
            }
        },
        confirmButton = {
            if (subscriptions.isNotEmpty()) {
                TextButton(onClick = onRefreshAll) { Text("全部刷新") }
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) { Text("关闭") }
        }
    )

    renamingSub?.let { sub ->
        AlertDialog(
            onDismissRequest = { renamingSub = null },
            title = { Text("重命名订阅") },
            text = {
                OutlinedTextField(
                    value = renameText,
                    onValueChange = { renameText = it },
                    label = { Text("订阅名称") },
                    singleLine = true
                )
            },
            confirmButton = {
                TextButton(onClick = {
                    onRename(sub.id, renameText)
                    renamingSub = null
                }) { Text("保存") }
            },
            dismissButton = {
                TextButton(onClick = { renamingSub = null }) { Text("取消") }
            }
        )
    }
}

@Composable
private fun NodeEditorDialog(
    node: NodeProfile,
    onDismiss: () -> Unit,
    onSave: (NodeProfile) -> Unit
) {
    var name by remember { mutableStateOf(node.name) }
    var server by remember { mutableStateOf(node.server) }
    var portStr by remember { mutableStateOf(node.port.toString()) }
    var uuid by remember { mutableStateOf(node.uuid.orEmpty()) }
    var password by remember { mutableStateOf(node.password.orEmpty()) }
    var method by remember { mutableStateOf(node.method.orEmpty()) }
    var flow by remember { mutableStateOf(node.flow.orEmpty()) }
    var network by remember { mutableStateOf(node.transport.network) }
    var wsPath by remember { mutableStateOf(node.transport.path.orEmpty()) }
    var wsHost by remember { mutableStateOf(node.transport.host.orEmpty()) }
    var tlsEnabled by remember { mutableStateOf(node.tls.enabled) }
    var sni by remember { mutableStateOf(node.tls.serverName.orEmpty()) }
    var insecure by remember { mutableStateOf(node.tls.insecure) }

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("编辑节点 (${node.protocol.displayName})") },
        text = {
            Column(
                modifier = Modifier.verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                OutlinedTextField(value = name, onValueChange = { name = it }, label = { Text("节点名称") }, singleLine = true)
                OutlinedTextField(value = server, onValueChange = { server = it }, label = { Text("服务器地址") }, singleLine = true)
                OutlinedTextField(value = portStr, onValueChange = { portStr = it }, label = { Text("端口") }, singleLine = true)
                OutlinedTextField(value = uuid, onValueChange = { uuid = it }, label = { Text("UUID (VLESS/VMess/TUIC)") }, singleLine = true)
                OutlinedTextField(value = password, onValueChange = { password = it }, label = { Text("密码 / 密钥") }, singleLine = true)
                OutlinedTextField(value = method, onValueChange = { method = it }, label = { Text("加密方式 (SS/VMess)") }, singleLine = true)
                OutlinedTextField(value = flow, onValueChange = { flow = it }, label = { Text("Flow (如 xtls-rprx-vision)") }, singleLine = true)
                OutlinedTextField(value = network, onValueChange = { network = it }, label = { Text("传输层 (tcp/ws/grpc/http)") }, singleLine = true)
                OutlinedTextField(value = wsHost, onValueChange = { wsHost = it }, label = { Text("Host / 伪装域名") }, singleLine = true)
                OutlinedTextField(value = wsPath, onValueChange = { wsPath = it }, label = { Text("Path / ServiceName") }, singleLine = true)
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Text("启用 TLS")
                    Switch(checked = tlsEnabled, onCheckedChange = { tlsEnabled = it })
                }
                OutlinedTextField(value = sni, onValueChange = { sni = it }, label = { Text("TLS SNI") }, singleLine = true)
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Text("跳过证书校验 (Insecure)")
                    Switch(checked = insecure, onCheckedChange = { insecure = it })
                }
            }
        },
        confirmButton = {
            TextButton(onClick = {
                val port = portStr.trim().toIntOrNull()?.coerceIn(1, 65535) ?: node.port
                onSave(
                    node.copy(
                        name = name.trim().ifBlank { "$server:$port" },
                        server = server.trim(),
                        port = port,
                        uuid = uuid.trim().takeIf { it.isNotEmpty() },
                        password = password.trim().takeIf { it.isNotEmpty() },
                        method = method.trim().takeIf { it.isNotEmpty() },
                        flow = flow.trim().takeIf { it.isNotEmpty() },
                        transport = node.transport.copy(
                            network = network.trim().ifBlank { "tcp" },
                            host = wsHost.trim().takeIf { it.isNotEmpty() },
                            path = wsPath.trim().takeIf { it.isNotEmpty() }
                        ),
                        tls = node.tls.copy(
                            enabled = tlsEnabled,
                            serverName = sni.trim().takeIf { it.isNotEmpty() },
                            insecure = insecure
                        )
                    )
                )
            }) { Text("保存") }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) { Text("取消") }
        }
    )
}

@Composable
private fun NodeQrShareDialog(
    nodeName: String,
    shareUri: String?,
    onDismiss: () -> Unit,
    onCopy: () -> Unit
) {
    val qrBitmap = remember(shareUri) {
        shareUri?.let { QrCodeUtils.generateQrBitmap(it, 600) }
    }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(nodeName, maxLines = 1, overflow = TextOverflow.Ellipsis) },
        text = {
            Column(
                modifier = Modifier.fillMaxWidth(),
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                if (qrBitmap != null) {
                    Image(
                        bitmap = qrBitmap.asImageBitmap(),
                        contentDescription = "节点二维码",
                        modifier = Modifier.size(230.dp)
                    )
                } else {
                    Text("当前节点暂不支持生成分享二维码")
                }
                if (!shareUri.isNullOrBlank()) {
                    Text(
                        shareUri,
                        style = MaterialTheme.typography.labelSmall,
                        maxLines = 3,
                        overflow = TextOverflow.Ellipsis,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            }
        },
        confirmButton = {
            TextButton(onClick = { onCopy(); onDismiss() }) { Text("复制链接") }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) { Text("关闭") }
        }
    )
}
