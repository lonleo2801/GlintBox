package com.glintbox.android.ui.screens

import androidx.compose.animation.animateColorAsState
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.clickable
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
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.ArrowDownward
import androidx.compose.material.icons.filled.ArrowUpward
import androidx.compose.material.icons.filled.ChevronRight
import androidx.compose.material.icons.filled.PowerSettingsNew
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Shield
import androidx.compose.material.icons.filled.Speed
import androidx.compose.material.icons.filled.SystemUpdate
import androidx.compose.material.icons.outlined.Apps
import androidx.compose.material.icons.outlined.Article
import androidx.compose.material.icons.outlined.Hub
import androidx.compose.material3.AssistChip
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Path
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.glintbox.android.core.runtime.AppUpdateCheckResult
import com.glintbox.android.core.util.FormatUtils
import com.glintbox.android.model.AppState
import com.glintbox.android.model.ConfigProfileMode
import com.glintbox.android.model.RoutingMode
import com.glintbox.android.model.TrafficSample
import com.glintbox.android.model.VpnStatus
import com.glintbox.android.ui.theme.LocalGlintColors

@Composable
fun DashboardScreen(
    state: AppState,
    vpnStatus: VpnStatus,
    statusDetail: String,
    traffic: TrafficSample,
    speedHistory: List<TrafficSample>,
    updateResult: AppUpdateCheckResult?,
    onToggleConnection: () -> Unit,
    onSelectRoutingMode: (RoutingMode) -> Unit,
    onOpenNodes: () -> Unit,
    onOpenConnections: () -> Unit,
    onOpenLogs: () -> Unit,
    onOpenPerAppProxy: () -> Unit,
    onTestActiveLatency: (String) -> Unit,
    onOpenUpdateDialog: () -> Unit
) {
    val glintColors = LocalGlintColors.current
    val isConnected = vpnStatus == VpnStatus.CONNECTED || vpnStatus == VpnStatus.TEMPORARY_FAILOVER
    val isTransitioning = vpnStatus == VpnStatus.STARTING || vpnStatus == VpnStatus.RECONNECTING || vpnStatus == VpnStatus.STOPPING

    val activeNode = state.nodes.firstOrNull { it.id == state.activeNodeId }
    val activeRaw = state.rawProfiles.firstOrNull { it.id == state.activeRawProfileId }

    val heroContainerColor by animateColorAsState(
        targetValue = when (vpnStatus) {
            VpnStatus.CONNECTED -> MaterialTheme.colorScheme.primaryContainer
            VpnStatus.RECONNECTING, VpnStatus.TEMPORARY_FAILOVER -> MaterialTheme.colorScheme.tertiaryContainer
            VpnStatus.FAULTED -> MaterialTheme.colorScheme.errorContainer
            else -> MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.65f)
        },
        label = "heroColor"
    )

    LazyColumn(
        modifier = Modifier.fillMaxSize(),
        contentPadding = PaddingValues(16.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        if (updateResult?.hasUpdate == true && updateResult.release != null) {
            item {
                Card(
                    onClick = onOpenUpdateDialog,
                    colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.secondaryContainer),
                    shape = RoundedCornerShape(18.dp)
                ) {
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(horizontal = 16.dp, vertical = 12.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Icon(Icons.Default.SystemUpdate, contentDescription = null, tint = MaterialTheme.colorScheme.onSecondaryContainer)
                        Spacer(Modifier.width(12.dp))
                        Column(modifier = Modifier.weight(1f)) {
                            Text(
                                "发现新版本 v${updateResult.release.version}",
                                style = MaterialTheme.typography.titleSmall,
                                fontWeight = FontWeight.SemiBold
                            )
                            Text("点击查看更新说明并一键下载安装", style = MaterialTheme.typography.bodySmall)
                        }
                        Icon(Icons.Default.ChevronRight, contentDescription = null)
                    }
                }
            }
        }

        // Hero Connection Card
        item {
            Card(
                colors = CardDefaults.cardColors(containerColor = heroContainerColor),
                shape = RoundedCornerShape(24.dp)
            ) {
                Column(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(20.dp),
                    verticalArrangement = Arrangement.spacedBy(16.dp)
                ) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.SpaceBetween
                    ) {
                        Column(modifier = Modifier.weight(1f)) {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                Surface(
                                    shape = CircleShape,
                                    color = when (vpnStatus) {
                                        VpnStatus.CONNECTED -> glintColors.success
                                        VpnStatus.RECONNECTING, VpnStatus.TEMPORARY_FAILOVER, VpnStatus.STARTING -> glintColors.warning
                                        VpnStatus.FAULTED -> glintColors.danger
                                        else -> MaterialTheme.colorScheme.outline
                                    },
                                    modifier = Modifier.size(10.dp)
                                ) {}
                                Spacer(Modifier.width(8.dp))
                                Text(
                                    text = vpnStatus.label,
                                    style = MaterialTheme.typography.titleLarge,
                                    fontWeight = FontWeight.Bold
                                )
                            }
                            Spacer(Modifier.height(4.dp))
                            Text(
                                text = statusDetail,
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSurfaceVariant,
                                maxLines = 4,
                                overflow = TextOverflow.Ellipsis
                            )
                            if (vpnStatus == VpnStatus.FAULTED) {
                                Spacer(Modifier.height(8.dp))
                                FilledTonalButton(
                                    onClick = onOpenLogs,
                                    contentPadding = PaddingValues(horizontal = 12.dp, vertical = 4.dp)
                                ) {
                                    Icon(Icons.Outlined.Article, contentDescription = null, modifier = Modifier.size(16.dp))
                                    Spacer(Modifier.width(6.dp))
                                    Text("查看日志排查原因")
                                }
                            }
                        }

                        Button(
                            onClick = onToggleConnection,
                            shape = CircleShape,
                            contentPadding = PaddingValues(0.dp),
                            modifier = Modifier.size(64.dp),
                            colors = ButtonDefaults.buttonColors(
                                containerColor = if (isConnected || isTransitioning) {
                                    MaterialTheme.colorScheme.error
                                } else {
                                    MaterialTheme.colorScheme.primary
                                }
                            )
                        ) {
                            Icon(
                                imageVector = Icons.Default.PowerSettingsNew,
                                contentDescription = if (isConnected) "断开代理" else "启动代理",
                                modifier = Modifier.size(30.dp)
                            )
                        }
                    }

                    // Active Profile / Node pill
                    Surface(
                        shape = RoundedCornerShape(16.dp),
                        color = MaterialTheme.colorScheme.surface.copy(alpha = 0.8f),
                        modifier = Modifier
                            .fillMaxWidth()
                            .clickable(onClick = onOpenNodes)
                    ) {
                        Row(
                            modifier = Modifier.padding(horizontal = 14.dp, vertical = 12.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Icon(Icons.Default.Shield, contentDescription = null, tint = MaterialTheme.colorScheme.primary)
                            Spacer(Modifier.width(10.dp))
                            Column(modifier = Modifier.weight(1f)) {
                                if (state.profileMode == ConfigProfileMode.RAW_JSON && activeRaw != null) {
                                    Text("原始 JSON: ${activeRaw.name}", fontWeight = FontWeight.Medium, maxLines = 1, overflow = TextOverflow.Ellipsis)
                                    Text("点击切换节点或管理配置", style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                } else if (activeNode != null) {
                                    Text(activeNode.name, fontWeight = FontWeight.Medium, maxLines = 1, overflow = TextOverflow.Ellipsis)
                                    val latencyText = activeNode.lastLatencyMs?.let { if (it > 0) "${it}ms" else "超时" } ?: "未测速"
                                    Text(
                                        "${activeNode.protocol.displayName} · ${activeNode.regionDisplay ?: "未识别"} · $latencyText",
                                        style = MaterialTheme.typography.labelSmall,
                                        color = MaterialTheme.colorScheme.onSurfaceVariant
                                    )
                                } else {
                                    Text("尚未选择节点", fontWeight = FontWeight.Medium)
                                    Text("点击前往导入或选择代理节点", style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                }
                            }
                            if (activeNode != null && state.profileMode == ConfigProfileMode.MANAGED) {
                                AssistChip(
                                    onClick = { onTestActiveLatency(activeNode.id) },
                                    label = { Text("测延迟") },
                                    leadingIcon = { Icon(Icons.Default.Refresh, contentDescription = null, modifier = Modifier.size(16.dp)) }
                                )
                            } else {
                                Icon(Icons.Default.ChevronRight, contentDescription = null)
                            }
                        }
                    }
                }
            }
        }

        // Routing Mode Switcher
        item {
            Card(
                colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surface),
                shape = RoundedCornerShape(20.dp)
            ) {
                Column(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(16.dp),
                    verticalArrangement = Arrangement.spacedBy(10.dp)
                ) {
                    Text("分流模式", style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                    val modes = RoutingMode.entries
                    SingleChoiceSegmentedButtonRow(modifier = Modifier.fillMaxWidth()) {
                        modes.forEachIndexed { idx, mode ->
                            SegmentedButton(
                                selected = state.routingMode == mode,
                                onClick = { onSelectRoutingMode(mode) },
                                shape = SegmentedButtonDefaults.itemShape(index = idx, count = modes.size)
                            ) {
                                Text(mode.displayName, maxLines = 1)
                            }
                        }
                    }
                }
            }
        }

        // Live Traffic & Speed Chart
        item {
            Card(
                colors = CardDefaults.cardColors(containerColor = MaterialTheme.colorScheme.surface),
                shape = RoundedCornerShape(20.dp)
            ) {
                Column(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(16.dp),
                    verticalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.SpaceBetween,
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Icon(Icons.Default.Speed, contentDescription = null, tint = MaterialTheme.colorScheme.primary)
                            Spacer(Modifier.width(8.dp))
                            Text("实时流量速率", style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold)
                        }
                        Text(
                            "总计 ↑ ${FormatUtils.formatBytes(traffic.totalUploadBytes)}  ↓ ${FormatUtils.formatBytes(traffic.totalDownloadBytes)}",
                            style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant
                        )
                    }

                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(12.dp)
                    ) {
                        Surface(
                            modifier = Modifier.weight(1f),
                            shape = RoundedCornerShape(14.dp),
                            color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.55f)
                        ) {
                            Row(
                                modifier = Modifier.padding(12.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Icon(Icons.Default.ArrowDownward, contentDescription = null, tint = glintColors.success)
                                Spacer(Modifier.width(8.dp))
                                Column {
                                    Text("下载", style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                    Text(FormatUtils.formatSpeed(traffic.downloadBytesPerSec), style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Bold)
                                }
                            }
                        }
                        Surface(
                            modifier = Modifier.weight(1f),
                            shape = RoundedCornerShape(14.dp),
                            color = MaterialTheme.colorScheme.surfaceVariant.copy(alpha = 0.55f)
                        ) {
                            Row(
                                modifier = Modifier.padding(12.dp),
                                verticalAlignment = Alignment.CenterVertically
                            ) {
                                Icon(Icons.Default.ArrowUpward, contentDescription = null, tint = glintColors.info)
                                Spacer(Modifier.width(8.dp))
                                Column {
                                    Text("上传", style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                                    Text(FormatUtils.formatSpeed(traffic.uploadBytesPerSec), style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Bold)
                                }
                            }
                        }
                    }

                    SpeedSparklineChart(
                        samples = speedHistory,
                        downloadColor = glintColors.success,
                        uploadColor = glintColors.info,
                        gridColor = MaterialTheme.colorScheme.outlineVariant,
                        modifier = Modifier
                            .fillMaxWidth()
                            .height(110.dp)
                    )
                }
            }
        }

        // Quick Tools Row
        item {
            Row(
                modifier = Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(10.dp)
            ) {
                FilledTonalButton(
                    onClick = onOpenConnections,
                    modifier = Modifier.weight(1f),
                    contentPadding = PaddingValues(vertical = 12.dp)
                ) {
                    Icon(Icons.Outlined.Hub, contentDescription = null, modifier = Modifier.size(18.dp))
                    Spacer(Modifier.width(6.dp))
                    Text("活跃连接")
                }
                FilledTonalButton(
                    onClick = onOpenLogs,
                    modifier = Modifier.weight(1f),
                    contentPadding = PaddingValues(vertical = 12.dp)
                ) {
                    Icon(Icons.Outlined.Article, contentDescription = null, modifier = Modifier.size(18.dp))
                    Spacer(Modifier.width(6.dp))
                    Text("运行日志")
                }
                FilledTonalButton(
                    onClick = onOpenPerAppProxy,
                    modifier = Modifier.weight(1f),
                    contentPadding = PaddingValues(vertical = 12.dp)
                ) {
                    Icon(Icons.Outlined.Apps, contentDescription = null, modifier = Modifier.size(18.dp))
                    Spacer(Modifier.width(6.dp))
                    Text("分应用")
                }
            }
        }
    }
}

@Composable
private fun SpeedSparklineChart(
    samples: List<TrafficSample>,
    downloadColor: Color,
    uploadColor: Color,
    gridColor: Color,
    modifier: Modifier = Modifier
) {
    Canvas(modifier = modifier) {
        val w = size.width
        val h = size.height
        if (w <= 0f || h <= 0f) return@Canvas

        for (i in 1..2) {
            val y = h * i / 3f
            drawLine(
                color = gridColor.copy(alpha = 0.45f),
                start = Offset(0f, y),
                end = Offset(w, y),
                strokeWidth = 1.dp.toPx()
            )
        }

        if (samples.size < 2) return@Canvas
        val maxVal = samples.maxOf { maxOf(it.downloadBytesPerSec, it.uploadBytesPerSec) }
            .coerceAtLeast(1024L).toFloat()

        fun drawSeries(color: Color, fill: Boolean, valueSelector: (TrafficSample) -> Long) {
            val path = Path()
            val count = samples.size
            samples.forEachIndexed { idx, s ->
                val x = w * idx / (count - 1).coerceAtLeast(1)
                val ratio = (valueSelector(s).toFloat() / maxVal).coerceIn(0f, 1f)
                val y = h - ratio * (h * 0.86f) - h * 0.05f
                if (idx == 0) path.moveTo(x, y) else path.lineTo(x, y)
            }
            if (fill) {
                val fillPath = Path().apply {
                    addPath(path)
                    lineTo(w, h)
                    lineTo(0f, h)
                    close()
                }
                drawPath(
                    path = fillPath,
                    brush = Brush.verticalGradient(
                        listOf(color.copy(alpha = 0.28f), color.copy(alpha = 0.02f))
                    )
                )
            }
            drawPath(
                path = path,
                color = color,
                style = Stroke(width = 2.dp.toPx(), cap = StrokeCap.Round, join = StrokeJoin.Round)
            )
        }

        drawSeries(downloadColor, fill = true) { it.downloadBytesPerSec }
        drawSeries(uploadColor, fill = false) { it.uploadBytesPerSec }
    }
}
