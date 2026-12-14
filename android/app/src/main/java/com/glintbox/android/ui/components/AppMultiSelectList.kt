package com.glintbox.android.ui.components

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.detectDragGesturesAfterLongPress
import androidx.compose.foundation.gestures.scrollBy
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Search
import androidx.compose.material3.Checkbox
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.glintbox.android.ui.InstalledAppInfo
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlin.math.abs

@Composable
fun AppMultiSelectList(
    apps: List<InstalledAppInfo>,
    selectedPackages: Set<String>,
    onSelectionChange: (Set<String>) -> Unit,
    search: String,
    onSearchChange: (String) -> Unit,
    includeSystem: Boolean,
    onIncludeSystemChange: (Boolean) -> Unit,
    modifier: Modifier = Modifier
) {
    val filteredApps = remember(apps, includeSystem, search) {
        apps.filter { app ->
            (includeSystem || !app.isSystem) &&
                (search.isBlank() ||
                    app.label.contains(search, ignoreCase = true) ||
                    app.packageName.contains(search, ignoreCase = true))
        }
    }

    val listState = rememberLazyListState()
    val density = LocalDensity.current
    val railWidthPx = with(density) { 60.dp.toPx() }
    val autoScrollEdgePx = with(density) { 56.dp.toPx() }
    val autoScrollStepPx = with(density) { 14.dp.toPx() }

    val latestFiltered by rememberUpdatedState(filteredApps)
    val latestSelected by rememberUpdatedState(selectedPackages)
    val latestOnSelectionChange by rememberUpdatedState(onSelectionChange)

    var isDragSelecting by remember { mutableStateOf(false) }
    var dragTargetState by remember { mutableStateOf(true) }
    var lastDraggedIdx by remember { mutableIntStateOf(-1) }
    var pointerY by remember { mutableFloatStateOf(0f) }

    fun resolveIndexAtY(y: Float): Int? {
        val visible = listState.layoutInfo.visibleItemsInfo
        if (visible.isEmpty()) return null
        val yInt = y.toInt()
        for (item in visible) {
            if (yInt in item.offset until (item.offset + item.size)) {
                return item.index
            }
        }
        return when {
            yInt < visible.first().offset -> visible.first().index
            yInt >= visible.last().offset + visible.last().size -> visible.last().index
            else -> null
        }
    }

    fun applySpanTo(idx: Int) {
        val list = latestFiltered
        if (idx !in list.indices) return
        val prev = if (lastDraggedIdx in list.indices) lastDraggedIdx else idx
        val from = minOf(prev, idx)
        val to = maxOf(prev, idx)
        val updated = latestSelected.toMutableSet()
        for (i in from..to) {
            val pkg = list[i].packageName
            if (dragTargetState) updated.add(pkg) else updated.remove(pkg)
        }
        lastDraggedIdx = idx
        latestOnSelectionChange(updated)
    }

    LaunchedEffect(isDragSelecting) {
        if (!isDragSelecting) return@LaunchedEffect
        while (isActive) {
            val vpHeight = listState.layoutInfo.viewportEndOffset.toFloat()
            if (vpHeight > 0f) {
                val scrollDelta = when {
                    pointerY < autoScrollEdgePx -> -autoScrollStepPx
                    pointerY > vpHeight - autoScrollEdgePx -> autoScrollStepPx
                    else -> 0f
                }
                if (scrollDelta != 0f) {
                    listState.scrollBy(scrollDelta)
                    resolveIndexAtY(pointerY)?.let { applySpanTo(it) }
                }
            }
            delay(16L)
        }
    }

    Column(
        modifier = modifier,
        verticalArrangement = Arrangement.spacedBy(8.dp)
    ) {
        OutlinedTextField(
            value = search,
            onValueChange = onSearchChange,
            placeholder = { Text("搜索应用名称或包名（如 Google）") },
            leadingIcon = { Icon(Icons.Default.Search, contentDescription = null) },
            singleLine = true,
            shape = RoundedCornerShape(14.dp),
            modifier = Modifier.fillMaxWidth()
        )

        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.SpaceBetween,
            verticalAlignment = Alignment.CenterVertically
        ) {
            Text("显示系统应用", style = MaterialTheme.typography.bodyMedium)
            Switch(checked = includeSystem, onCheckedChange = onIncludeSystemChange)
        }

        Row(
            modifier = Modifier.fillMaxWidth(),
            horizontalArrangement = Arrangement.spacedBy(6.dp),
            verticalAlignment = Alignment.CenterVertically
        ) {
            FilledTonalButton(
                onClick = {
                    val toAdd = filteredApps.map { it.packageName }.toSet()
                    onSelectionChange(selectedPackages + toAdd)
                },
                enabled = filteredApps.isNotEmpty()
            ) {
                Text("全选", maxLines = 1)
            }
            OutlinedButton(
                onClick = {
                    val updated = selectedPackages.toMutableSet()
                    for (app in filteredApps) {
                        if (!updated.remove(app.packageName)) {
                            updated.add(app.packageName)
                        }
                    }
                    onSelectionChange(updated)
                },
                enabled = filteredApps.isNotEmpty()
            ) {
                Text("反选", maxLines = 1)
            }
            TextButton(
                onClick = {
                    val toRemove = filteredApps.map { it.packageName }.toSet()
                    onSelectionChange(selectedPackages - toRemove)
                },
                enabled = filteredApps.isNotEmpty()
            ) {
                Text("取消全选", maxLines = 1)
            }
        }

        Text(
            text = "已选 ${selectedPackages.size} · 当前筛选 ${filteredApps.size}（按住左侧勾选区或长按行上下滑可连选）",
            style = MaterialTheme.typography.labelSmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant
        )

        if (apps.isEmpty()) {
            Box(modifier = Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                CircularProgressIndicator()
            }
        } else {
            Box(
                modifier = Modifier
                    .fillMaxSize()
                    .pointerInput(listState) {
                        awaitPointerEventScope {
                            while (true) {
                                val down = awaitFirstDown(requireUnconsumed = false, pass = PointerEventPass.Initial)
                                if (down.position.x > railWidthPx) {
                                    while (true) {
                                        val ev = awaitPointerEvent(PointerEventPass.Initial)
                                        if (ev.changes.none { it.pressed }) break
                                    }
                                    continue
                                }

                                val startIdx = resolveIndexAtY(down.position.y)
                                val list = latestFiltered
                                if (startIdx == null || startIdx !in list.indices) {
                                    while (true) {
                                        val ev = awaitPointerEvent(PointerEventPass.Initial)
                                        if (ev.changes.none { it.pressed }) break
                                    }
                                    continue
                                }

                                var dragged = false
                                val touchSlop = viewConfiguration.touchSlop
                                val startPkg = list[startIdx].packageName
                                val targetState = startPkg !in latestSelected
                                pointerY = down.position.y

                                while (true) {
                                    val event = awaitPointerEvent(PointerEventPass.Initial)
                                    val change = event.changes.firstOrNull { it.id == down.id } ?: break
                                    if (!change.pressed) {
                                        if (!dragged) {
                                            val next = latestSelected.toMutableSet()
                                            if (!next.remove(startPkg)) next.add(startPkg)
                                            latestOnSelectionChange(next)
                                            change.consume()
                                        }
                                        break
                                    }

                                    val dy = change.position.y - down.position.y
                                    if (!dragged && abs(dy) > touchSlop) {
                                        dragged = true
                                        dragTargetState = targetState
                                        lastDraggedIdx = startIdx
                                        isDragSelecting = true
                                        applySpanTo(startIdx)
                                    }

                                    if (dragged) {
                                        pointerY = change.position.y
                                        resolveIndexAtY(pointerY)?.let { applySpanTo(it) }
                                        change.consume()
                                    }
                                }
                                isDragSelecting = false
                                lastDraggedIdx = -1
                            }
                        }
                    }
                    .pointerInput(listState) {
                        detectDragGesturesAfterLongPress(
                            onDragStart = { offset ->
                                val idx = resolveIndexAtY(offset.y) ?: return@detectDragGesturesAfterLongPress
                                val list = latestFiltered
                                if (idx !in list.indices) return@detectDragGesturesAfterLongPress
                                val startPkg = list[idx].packageName
                                dragTargetState = startPkg !in latestSelected
                                lastDraggedIdx = idx
                                pointerY = offset.y
                                isDragSelecting = true
                                applySpanTo(idx)
                            },
                            onDrag = { change, _ ->
                                if (isDragSelecting) {
                                    pointerY = change.position.y
                                    resolveIndexAtY(pointerY)?.let { applySpanTo(it) }
                                    change.consume()
                                }
                            },
                            onDragEnd = {
                                isDragSelecting = false
                                lastDraggedIdx = -1
                            },
                            onDragCancel = {
                                isDragSelecting = false
                                lastDraggedIdx = -1
                            }
                        )
                    }
            ) {
                LazyColumn(
                    state = listState,
                    modifier = Modifier.fillMaxSize(),
                    userScrollEnabled = !isDragSelecting
                ) {
                    items(filteredApps, key = { it.packageName }) { app ->
                        val checked = app.packageName in selectedPackages
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(vertical = 2.dp)
                                .clip(RoundedCornerShape(10.dp))
                                .background(
                                    if (checked) {
                                        MaterialTheme.colorScheme.primaryContainer.copy(alpha = 0.28f)
                                    } else {
                                        MaterialTheme.colorScheme.surface
                                    }
                                )
                                .clickable {
                                    onSelectionChange(
                                        if (checked) {
                                            selectedPackages - app.packageName
                                        } else {
                                            selectedPackages + app.packageName
                                        }
                                    )
                                }
                                .padding(vertical = 6.dp, horizontal = 4.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Checkbox(
                                checked = checked,
                                onCheckedChange = null
                            )
                            Column(
                                modifier = Modifier
                                    .weight(1f)
                                    .padding(start = 6.dp)
                            ) {
                                Text(
                                    text = app.label,
                                    fontWeight = FontWeight.Medium,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                                Text(
                                    text = app.packageName + if (app.isSystem) " · 系统" else "",
                                    style = MaterialTheme.typography.labelSmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                            }
                        }
                    }
                }
            }
        }
    }
}
