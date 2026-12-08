package com.glintbox.android.ui.screens

import android.content.Intent
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.ContentCopy
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.Search
import androidx.compose.material.icons.filled.Share
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.AnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.unit.dp
import com.glintbox.android.model.GlintLogLevel
import com.glintbox.android.model.LogEntryItem
import com.glintbox.android.ui.theme.LocalGlintColors
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun LogsScreen(
    logs: List<LogEntryItem>,
    reconnectLogs: List<LogEntryItem>,
    onExportRedacted: () -> String,
    onExportRedactedReconnect: () -> String,
    onClearLogs: () -> Unit,
    onBack: () -> Unit
) {
    val context = LocalContext.current
    val clipboard = LocalClipboardManager.current
    var showReconnectOnly by remember { mutableStateOf(false) }
    var levelFilter by remember { mutableStateOf<GlintLogLevel?>(null) }
    var search by remember { mutableStateOf("") }
    val glintColors = LocalGlintColors.current

    val filtered = remember(logs, reconnectLogs, showReconnectOnly, levelFilter, search) {
        val baseList = if (showReconnectOnly) reconnectLogs.asReversed() else logs.asReversed()
        baseList.filter { entry ->
            val levelOk = showReconnectOnly || levelFilter == null || entry.level == levelFilter
            levelOk && (search.isBlank() ||
                entry.message.contains(search, ignoreCase = true) ||
                entry.source.contains(search, ignoreCase = true))
        }
    }

    val timeFmt = remember { SimpleDateFormat("HH:mm:ss", Locale.US) }
    val exportFn: () -> String = { if (showReconnectOnly) onExportRedactedReconnect() else onExportRedacted() }

    Scaffold(
        topBar = {
            TopAppBar(
                title = {
                    Text(
                        if (showReconnectOnly) "重连日志 (${filtered.size})"
                        else "运行日志 (${filtered.size})"
                    )
                },
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "返回")
                    }
                },
                actions = {
                    IconButton(onClick = {
                        clipboard.setText(AnnotatedString(exportFn()))
                    }) {
                        Icon(Icons.Default.ContentCopy, contentDescription = "复制脱敏日志")
                    }
                    IconButton(onClick = {
                        val bundle = exportFn()
                        val sendIntent = Intent(Intent.ACTION_SEND).apply {
                            type = "text/plain"
                            putExtra(Intent.EXTRA_TEXT, bundle)
                        }
                        context.startActivity(Intent.createChooser(sendIntent, "分享脱敏日志"))
                    }) {
                        Icon(Icons.Default.Share, contentDescription = "分享脱敏日志")
                    }
                    IconButton(onClick = onClearLogs) {
                        Icon(Icons.Default.Delete, contentDescription = "清空")
                    }
                }
            )
        }
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .padding(horizontal = 16.dp, vertical = 8.dp),
            verticalArrangement = Arrangement.spacedBy(8.dp)
        ) {
            OutlinedTextField(
                value = search,
                onValueChange = { search = it },
                placeholder = { Text("过滤日志关键字") },
                leadingIcon = { Icon(Icons.Default.Search, contentDescription = null) },
                singleLine = true,
                shape = RoundedCornerShape(14.dp),
                modifier = Modifier.fillMaxWidth()
            )

            Row(
                modifier = Modifier
                    .fillMaxWidth()
                    .horizontalScroll(rememberScrollState()),
                horizontalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                FilterChip(
                    selected = showReconnectOnly,
                    onClick = { showReconnectOnly = !showReconnectOnly },
                    label = { Text("重连日志 (${reconnectLogs.size})") }
                )
                FilterChip(
                    selected = !showReconnectOnly && levelFilter == null,
                    onClick = {
                        showReconnectOnly = false
                        levelFilter = null
                    },
                    label = { Text("全部") }
                )
                GlintLogLevel.entries.forEach { lvl ->
                    FilterChip(
                        selected = !showReconnectOnly && levelFilter == lvl,
                        onClick = {
                            showReconnectOnly = false
                            levelFilter = lvl
                        },
                        label = { Text(lvl.label) }
                    )
                }
            }

            if (showReconnectOnly) {
                Text(
                    "仅展示本次运行以来的全部自动重连与触发原因记录（不随常规日志滚动或清空丢失）",
                    style = MaterialTheme.typography.labelSmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant
                )
            }

            if (filtered.isEmpty()) {
                Box(modifier = Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                    Text(
                        if (showReconnectOnly) "运行以来尚未触发过自动重连" else "暂无日志",
                        color = MaterialTheme.colorScheme.onSurfaceVariant
                    )
                }
            } else {
                LazyColumn(
                    verticalArrangement = Arrangement.spacedBy(6.dp),
                    contentPadding = PaddingValues(bottom = 24.dp)
                ) {
                    items(filtered) { item ->
                        val color = when (item.level) {
                            GlintLogLevel.ERROR -> glintColors.danger
                            GlintLogLevel.WARN -> glintColors.warning
                            GlintLogLevel.DEBUG -> MaterialTheme.colorScheme.onSurfaceVariant
                            GlintLogLevel.INFO -> MaterialTheme.colorScheme.onSurface
                        }
                        Text(
                            text = "[${timeFmt.format(Date(item.timestamp))}] [${item.level.label}] [${item.source}] ${item.message}",
                            color = color,
                            fontFamily = FontFamily.Monospace,
                            style = MaterialTheme.typography.bodySmall
                        )
                    }
                }
            }
        }
    }
}
