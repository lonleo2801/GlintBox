package com.glintbox.android.ui.screens

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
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
import androidx.compose.material.icons.filled.ChevronRight
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.Dns
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.outlined.Apps
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.ExposedDropdownMenuBox
import androidx.compose.material3.ExposedDropdownMenuDefaults
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.MenuAnchorType
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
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
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.glintbox.android.core.util.FormatUtils
import com.glintbox.android.model.AppState
import com.glintbox.android.model.CustomRule
import com.glintbox.android.model.RoutingMode
import com.glintbox.android.model.RuleActionType
import com.glintbox.android.model.RuleMatchType
import com.glintbox.android.model.RuleTestInput
import com.glintbox.android.model.RuleTestResult
import com.glintbox.android.ui.InstalledAppInfo
import com.glintbox.android.ui.components.AppMultiSelectList

@Composable
fun RoutingScreen(
    state: AppState,
    installedApps: List<InstalledAppInfo>,
    onLoadApps: () -> Unit,
    isBusy: Boolean,
    onSelectRoutingMode: (RoutingMode) -> Unit,
    onOpenPerAppProxy: () -> Unit,
    onOpenDnsSettings: () -> Unit,
    onSaveRule: (CustomRule) -> Unit,
    onToggleRule: (String) -> Unit,
    onDeleteRule: (String) -> Unit,
    onSimulateRule: (RuleTestInput) -> RuleTestResult,
    onUpdateRuleSets: () -> Unit
) {
    var editingRule by remember { mutableStateOf<CustomRule?>(null) }
    var showSimulator by remember { mutableStateOf(false) }

    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        contentPadding = PaddingValues(16.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        if (isBusy) {
            item { LinearProgressIndicator(modifier = Modifier.fillMaxWidth()) }
        }

        // Mode Card
        item {
            Card(shape = RoundedCornerShape(20.dp)) {
                Column(
                    modifier = Modifier.padding(16.dp),
                    verticalArrangement = Arrangement.spacedBy(10.dp)
                ) {
                    Text("默认分流策略", style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                    val modes = RoutingMode.entries
                    SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                        modes.forEachIndexed { idx, mode ->
                            SegmentedButton(
                                selected = state.routingMode == mode,
                                onClick = { onSelectRoutingMode(mode) },
                                shape = SegmentedButtonDefaults.itemShape(index = idx, count = modes.size)
                            ) { Text(mode.displayName) }
                        }
                    }
                }
            }
        }

        // Sub-pages: Per-App Proxy & DNS Override
        item {
            Row(modifier = Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                Card(
                    onClick = onOpenPerAppProxy,
                    modifier = Modifier.weight(1f),
                    shape = RoundedCornerShape(18.dp)
                ) {
                    Row(
                        modifier = Modifier.padding(14.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Icon(Icons.Outlined.Apps, contentDescription = null, tint = MaterialTheme.colorScheme.primary)
                        Spacer(Modifier.width(10.dp))
                        Column(modifier = Modifier.weight(1f)) {
                            Text("分应用代理", fontWeight = FontWeight.SemiBold)
                            Text(
                                "${state.androidSettings.perAppProxyMode.displayName.take(4)} (${state.androidSettings.perAppPackages.size})",
                                style = MaterialTheme.typography.labelSmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        }
                        Icon(Icons.Default.ChevronRight, contentDescription = null)
                    }
                }
                Card(
                    onClick = onOpenDnsSettings,
                    modifier = Modifier.weight(1f),
                    shape = RoundedCornerShape(18.dp)
                ) {
                    Row(
                        modifier = Modifier.padding(14.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Icon(Icons.Default.Dns, contentDescription = null, tint = MaterialTheme.colorScheme.primary)
                        Spacer(Modifier.width(10.dp))
                        Column(modifier = Modifier.weight(1f)) {
                            Text("DNS 覆写", fontWeight = FontWeight.SemiBold)
                            Text(
                                if (state.dnsOverride.enableFakeIpInTun) "FakeIP 已开启" else "RealIP 模式",
                                style = MaterialTheme.typography.labelSmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        }
                        Icon(Icons.Default.ChevronRight, contentDescription = null)
                    }
                }
            }
        }

        // Custom Rules Header
        item {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text(
                    "自定义规则 (${state.customRules.size})",
                    style = MaterialTheme.typography.titleMedium,
                    fontWeight = FontWeight.Bold
                )
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(onClick = { showSimulator = true }) {
                        Icon(Icons.Default.PlayArrow, null, modifier = Modifier.size(16.dp))
                        Spacer(Modifier.width(4.dp))
                        Text("命中模拟")
                    }
                    FilledTonalButton(onClick = { editingRule = CustomRule(name = "新规则") }) {
                        Icon(Icons.Default.Add, null, modifier = Modifier.size(16.dp))
                        Spacer(Modifier.width(4.dp))
                        Text("添加")
                    }
                }
            }
        }

        if (state.customRules.isEmpty()) {
            item {
                Card(
                    colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.45f)),
                    shape = RoundedCornerShape(16.dp)
                ) {
                    Text(
                        "暂无自定义规则。系统已内置私有 IP、中国大陆域名/IP 直连与海外代理规则。",
                        modifier = Modifier.padding(16.dp),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            }
        } else {
            items(state.customRules.sortedBy { it.order }, key = { it.id }) { rule ->
                Card(
                    onClick = { editingRule = rule },
                    shape = RoundedCornerShape(16.dp)
                ) {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(horizontal = 14.dp, vertical = 10.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Column(modifier = Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
                            Text(
                                rule.name.ifBlank { rule.pattern },
                                fontWeight = FontWeight.SemiBold
                            )
                            Text(
                                "${rule.matchType.displayName}: ${rule.pattern} → ${rule.action.displayName}",
                                style = MaterialTheme.typography.labelSmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant
                            )
                        }
                        Switch(checked = rule.enabled, onCheckedChange = { onToggleRule(rule.id) })
                        IconButton(onClick = { onDeleteRule(rule.id) }) {
                            Icon(Icons.Default.Delete, contentDescription = "删除")
                        }
                    }
                }
            }
        }

        // Local RuleSets Header
        item {
            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(top = 6.dp),
                horizontalArrangement = Arrangement.SpaceBetween,
                verticalAlignment = Alignment.CenterVertically
            ) {
                Text("本地 .srs 规则集", style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Bold)
                FilledTonalButton(onClick = onUpdateRuleSets, enabled = !isBusy) {
                    Icon(Icons.Default.Refresh, null, modifier = Modifier.size(16.dp))
                    Spacer(Modifier.width(4.dp))
                    Text("联网更新")
                }
            }
        }

        items(state.ruleSets, key = { it.tag }) { rs ->
            Card(shape = RoundedCornerShape(14.dp)) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(horizontal = 14.dp, vertical = 10.dp),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text(rs.displayName.ifBlank { rs.tag }, fontWeight = FontWeight.Medium)
                        Text(rs.tag, style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                    Text(
                        text = if (rs.fileSizeBytes > 0) FormatUtils.formatBytes(rs.fileSizeBytes) else "缺失",
                        style = MaterialTheme.typography.labelMedium,
                        color = if (rs.fileSizeBytes > 0) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.error
                    )
                }
            }
        }
    }

    editingRule?.let { rule ->
        CustomRuleEditorDialog(
            initial = rule,
            state = state,
            installedApps = installedApps,
            onLoadApps = onLoadApps,
            onDismiss = { editingRule = null },
            onSave = {
                editingRule = null
                onSaveRule(it)
            }
        )
    }

    if (showSimulator) {
        RuleSimulatorDialog(
            onDismiss = { showSimulator = false },
            onSimulate = onSimulateRule
        )
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun CustomRuleEditorDialog(
    initial: CustomRule,
    state: AppState,
    installedApps: List<InstalledAppInfo>,
    onLoadApps: () -> Unit,
    onDismiss: () -> Unit,
    onSave: (CustomRule) -> Unit
) {
    var name by remember { mutableStateOf(initial.name) }
    var matchType by remember { mutableStateOf(initial.matchType) }
    var pattern by remember { mutableStateOf(initial.pattern) }
    var action by remember { mutableStateOf(initial.action) }
    var targetNodeId by remember { mutableStateOf(initial.targetNodeId) }
    var matchMenuExpanded by remember { mutableStateOf(false) }
    var actionMenuExpanded by remember { mutableStateOf(false) }
    var nodeMenuExpanded by remember { mutableStateOf(false) }
    var showAppPickerDialog by remember { mutableStateOf(false) }

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("编辑分流规则") },
        text = {
            Column(
                modifier = Modifier.verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                OutlinedTextField(value = name, onValueChange = { name = it }, label = { Text("规则名称") }, singleLine = true)

                ExposedDropdownMenuBox(expanded = matchMenuExpanded, onExpandedChange = { matchMenuExpanded = it }) {
                    OutlinedTextField(
                        value = matchType.displayName,
                        onValueChange = {},
                        readOnly = true,
                        label = { Text("匹配类型") },
                        trailingIcon = { ExposedDropdownMenuDefaults.TrailingIcon(expanded = matchMenuExpanded) },
                        modifier = Modifier.menuAnchor(MenuAnchorType.PrimaryNotEditable).fillMaxWidth()
                    )
                    ExposedDropdownMenu(expanded = matchMenuExpanded, onDismissRequest = { matchMenuExpanded = false }) {
                        RuleMatchType.entries.forEach { t ->
                            DropdownMenuItem(
                                text = { Text(t.displayName) },
                                onClick = { matchType = t; matchMenuExpanded = false }
                            )
                        }
                    }
                }

                OutlinedTextField(
                    value = pattern,
                    onValueChange = { pattern = it },
                    label = { Text("匹配内容 (逗号或换行分隔)") },
                    minLines = 2
                )

                if (matchType == RuleMatchType.PROCESS_NAME) {
                    FilledTonalButton(
                        onClick = {
                            onLoadApps()
                            showAppPickerDialog = true
                        },
                        modifier = Modifier.fillMaxWidth()
                    ) {
                        Icon(Icons.Outlined.Apps, contentDescription = null, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(6.dp))
                        Text("从已安装应用多选（支持筛选/全选/拖选）")
                    }
                }

                ExposedDropdownMenuBox(expanded = actionMenuExpanded, onExpandedChange = { actionMenuExpanded = it }) {
                    OutlinedTextField(
                        value = action.displayName,
                        onValueChange = {},
                        readOnly = true,
                        label = { Text("执行动作") },
                        trailingIcon = { ExposedDropdownMenuDefaults.TrailingIcon(expanded = actionMenuExpanded) },
                        modifier = Modifier.menuAnchor(MenuAnchorType.PrimaryNotEditable).fillMaxWidth()
                    )
                    ExposedDropdownMenu(expanded = actionMenuExpanded, onDismissRequest = { actionMenuExpanded = false }) {
                        listOf(RuleActionType.PROXY, RuleActionType.DIRECT, RuleActionType.REJECT, RuleActionType.SPECIFIC_NODE).forEach { act ->
                            DropdownMenuItem(
                                text = { Text(act.displayName) },
                                onClick = { action = act; actionMenuExpanded = false }
                            )
                        }
                    }
                }

                if (action == RuleActionType.SPECIFIC_NODE && state.nodes.isNotEmpty()) {
                    val selectedNodeName = state.nodes.firstOrNull { it.id == targetNodeId }?.name ?: state.nodes.first().name
                    ExposedDropdownMenuBox(expanded = nodeMenuExpanded, onExpandedChange = { nodeMenuExpanded = it }) {
                        OutlinedTextField(
                            value = selectedNodeName,
                            onValueChange = {},
                            readOnly = true,
                            label = { Text("目标节点") },
                            trailingIcon = { ExposedDropdownMenuDefaults.TrailingIcon(expanded = nodeMenuExpanded) },
                            modifier = Modifier.menuAnchor(MenuAnchorType.PrimaryNotEditable).fillMaxWidth()
                        )
                        ExposedDropdownMenu(expanded = nodeMenuExpanded, onDismissRequest = { nodeMenuExpanded = false }) {
                            state.nodes.forEach { n ->
                                DropdownMenuItem(
                                    text = { Text(n.name) },
                                    onClick = { targetNodeId = n.id; nodeMenuExpanded = false }
                                )
                            }
                        }
                    }
                }
            }
        },
        confirmButton = {
            TextButton(onClick = {
                if (pattern.isNotBlank()) {
                    onSave(
                        initial.copy(
                            name = name.trim().ifBlank { pattern.trim().take(24) },
                            matchType = matchType,
                            pattern = pattern.trim(),
                            action = action,
                            targetNodeId = if (action == RuleActionType.SPECIFIC_NODE) targetNodeId ?: state.nodes.firstOrNull()?.id else null
                        )
                    )
                }
            }) { Text("保存") }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) { Text("取消") }
        }
    )

    if (showAppPickerDialog) {
        val initialSelected = remember(showAppPickerDialog, pattern) {
            pattern.split(',', ';', '\n')
                .map { it.trim() }
                .filter { it.isNotEmpty() }
                .toSet()
        }
        var pickedPackages by remember(initialSelected) { mutableStateOf(initialSelected) }
        var search by remember { mutableStateOf("") }
        var includeSystem by remember { mutableStateOf(true) }

        AlertDialog(
            onDismissRequest = { showAppPickerDialog = false },
            title = { Text("多选应用包名") },
            text = {
                AppMultiSelectList(
                    apps = installedApps,
                    selectedPackages = pickedPackages,
                    onSelectionChange = { pickedPackages = it },
                    search = search,
                    onSearchChange = { search = it },
                    includeSystem = includeSystem,
                    onIncludeSystemChange = { includeSystem = it },
                    modifier = Modifier
                        .fillMaxWidth()
                        .heightIn(min = 260.dp, max = 420.dp)
                )
            },
            confirmButton = {
                TextButton(
                    enabled = pickedPackages.isNotEmpty(),
                    onClick = {
                        pattern = pickedPackages.sorted().joinToString(", ")
                        if (name == "新规则" || name.isBlank()) {
                            name = if (pickedPackages.size == 1) {
                                val pkg = pickedPackages.first()
                                installedApps.firstOrNull { it.packageName == pkg }?.label ?: pkg
                            } else {
                                "应用分流 (${pickedPackages.size} 个)"
                            }
                        }
                        showAppPickerDialog = false
                    }
                ) { Text("确定 (${pickedPackages.size})") }
            },
            dismissButton = {
                TextButton(onClick = { showAppPickerDialog = false }) { Text("取消") }
            }
        )
    }
}

@Composable
private fun RuleSimulatorDialog(
    onDismiss: () -> Unit,
    onSimulate: (RuleTestInput) -> RuleTestResult
) {
    var domainOrIp by remember { mutableStateOf("") }
    var processPkg by remember { mutableStateOf("") }
    var result by remember { mutableStateOf<RuleTestResult?>(null) }

    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text("分流命中模拟") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                OutlinedTextField(
                    value = domainOrIp,
                    onValueChange = { domainOrIp = it },
                    label = { Text("目标域名或 IP (如 www.google.com)") },
                    singleLine = true
                )
                OutlinedTextField(
                    value = processPkg,
                    onValueChange = { processPkg = it },
                    label = { Text("应用包名或进程名 (可选)") },
                    singleLine = true
                )
                result?.let { r ->
                    Card(colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.secondaryContainer)) {
                        Column(modifier = Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                            Text("命中: ${r.matchedRule}", fontWeight = FontWeight.SemiBold)
                            Text("动作: ${r.action} → ${r.targetOutbound}")
                            Text("DNS: ${r.dnsServer}", style = MaterialTheme.typography.bodySmall)
                            r.warnings.forEach { w ->
                                Text(w, color = MaterialTheme.colorScheme.error, style = MaterialTheme.typography.bodySmall)
                            }
                        }
                    }
                }
            }
        },
        confirmButton = {
            TextButton(onClick = {
                result = onSimulate(RuleTestInput(domainOrIp, processPkg))
            }) { Text("测试命中") }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) { Text("关闭") }
        }
    )
}
