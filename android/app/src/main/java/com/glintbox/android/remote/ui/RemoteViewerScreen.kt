package com.glintbox.android.remote.ui

import android.app.Activity
import android.content.Context
import android.content.ContextWrapper
import android.content.pm.ActivityInfo
import android.graphics.SurfaceTexture
import android.view.Surface
import android.view.TextureView
import android.view.WindowManager
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.detectDragGestures
import androidx.compose.foundation.gestures.detectVerticalDragGestures
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxWithConstraints
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.offset
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.Send
import androidx.compose.material.icons.automirrored.filled.VolumeOff
import androidx.compose.material.icons.automirrored.filled.VolumeUp
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.ContentPasteGo
import androidx.compose.material.icons.filled.DesktopAccessDisabled
import androidx.compose.material.icons.filled.DesktopWindows
import androidx.compose.material.icons.filled.Keyboard
import androidx.compose.material.icons.filled.Mouse
import androidx.compose.material.icons.filled.ScreenRotation
import androidx.compose.material.icons.filled.TouchApp
import androidx.compose.material.icons.filled.Tune
import androidx.compose.material.icons.filled.Visibility
import androidx.compose.material.icons.filled.VisibilityOff
import androidx.compose.material.icons.filled.ZoomOutMap
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.graphicsLayer
import androidx.compose.ui.hapticfeedback.HapticFeedbackType
import androidx.compose.ui.input.pointer.PointerEventPass
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.platform.LocalHapticFeedback
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.text.TextRange
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.TextFieldValue
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.IntOffset
import androidx.compose.ui.unit.dp
import androidx.compose.ui.viewinterop.AndroidView
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import com.glintbox.android.remote.RemoteConnectionState
import com.glintbox.android.remote.RemoteSessionUiState
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlin.math.abs
import kotlin.math.hypot
import kotlin.math.roundToInt

private enum class ViewerInputMode {
    DIRECT_TOUCH,
    TRACKPAD
}

private data class ModifierKeySpec(
    val label: String,
    val vk: Int
)

private data class ShortcutChipSpec(
    val label: String,
    val vk: Int,
    val modifiers: List<Int>? = null
)

private data class QualityPresetSpec(
    val label: String,
    val maxWidth: Int,
    val fps: Int,
    val bitrateKbps: Int
)

private val StickyModifiers = listOf(
    ModifierKeySpec("Ctrl", 0x11),
    ModifierKeySpec("Alt", 0x12),
    ModifierKeySpec("Shift", 0x10),
    ModifierKeySpec("Win", 0x5B)
)

private val PrimaryShortcuts = listOf(
    ShortcutChipSpec("Esc", 0x1B),
    ShortcutChipSpec("Tab", 0x09),
    ShortcutChipSpec("Enter", 0x0D),
    ShortcutChipSpec("退格", 0x08),
    ShortcutChipSpec("Del", 0x2E),
    ShortcutChipSpec("空格", 0x20),
    ShortcutChipSpec("↑", 0x26),
    ShortcutChipSpec("↓", 0x28),
    ShortcutChipSpec("←", 0x25),
    ShortcutChipSpec("→", 0x27),
    ShortcutChipSpec("Home", 0x24),
    ShortcutChipSpec("End", 0x23),
    ShortcutChipSpec("PgUp", 0x21),
    ShortcutChipSpec("PgDn", 0x22)
)

private val ComboShortcuts = listOf(
    ShortcutChipSpec("Ctrl+C", 0x43, listOf(0x11)),
    ShortcutChipSpec("Ctrl+V", 0x56, listOf(0x11)),
    ShortcutChipSpec("Ctrl+X", 0x58, listOf(0x11)),
    ShortcutChipSpec("Ctrl+Z", 0x5A, listOf(0x11)),
    ShortcutChipSpec("Ctrl+A", 0x41, listOf(0x11)),
    ShortcutChipSpec("Alt+Tab", 0x09, listOf(0x12)),
    ShortcutChipSpec("Win+D", 0x44, listOf(0x5B)),
    ShortcutChipSpec("任务管理器", 0x1B, listOf(0x11, 0x10))
)

private val FunctionKeys = (1..12).map { idx ->
    ShortcutChipSpec("F$idx", 0x6F + idx)
}

private val QualityPresets = listOf(
    QualityPresetSpec("原画 60fps", 0, 60, 20000),
    QualityPresetSpec("1080p 60fps", 1920, 60, 14000),
    QualityPresetSpec("1080p 30fps", 1920, 30, 8000),
    QualityPresetSpec("720p 30fps", 1280, 30, 4000),
    QualityPresetSpec("流畅省流 720p", 1280, 24, 1500)
)

private const val IME_SENTINEL = "\u200B"

private tailrec fun Context.findActivity(): Activity? = when (this) {
    is Activity -> this
    is ContextWrapper -> baseContext.findActivity()
    else -> null
}

@Composable
fun RemoteViewerScreen(
    uiState: RemoteSessionUiState,
    onAttachSurface: (Surface) -> Unit,
    onDetachSurface: (Surface) -> Unit,
    onRequestKeyframe: () -> Unit,
    onSendMouseRel: (Double, Double) -> Unit,
    onSendMouseAbs: (Double, Double) -> Unit,
    onSendMouseClickAbs: (Double, Double, Int) -> Unit,
    onSendMouseButton: (String, Int) -> Unit,
    onSendMouseClick: (Int) -> Unit,
    onSendMouseWheel: (Int) -> Unit,
    onSendKeyDown: (Int) -> Unit,
    onSendKeyUp: (Int) -> Unit,
    onSendKeyTap: (Int, List<Int>?) -> Unit,
    onSendReleaseAll: () -> Unit,
    onSendText: (String) -> Unit,
    onSyncClipboardNow: () -> Unit,
    onTogglePrivacyCurtain: (Boolean) -> Unit,
    onToggleAudioMuted: (Boolean) -> Unit,
    onSelectTarget: (String) -> Unit,
    onSetQuality: (Int, Int, Int) -> Unit,
    onDisconnectAndBack: () -> Unit
) {
    val context = LocalContext.current
    val view = LocalView.current
    val activity = remember(context) { context.findActivity() }
    val haptic = LocalHapticFeedback.current
    val scope = rememberCoroutineScope()
    val density = LocalDensity.current
    val keyboardController = LocalSoftwareKeyboardController.current
    val imeFocusRequester = remember { FocusRequester() }

    var inputMode by remember { mutableStateOf(ViewerInputMode.DIRECT_TOUCH) }
    var isLandscape by remember { mutableStateOf(true) }
    var showMenuOverlay by remember { mutableStateOf(false) }
    var showImeBar by remember { mutableStateOf(false) }
    var showFKeys by remember { mutableStateOf(false) }
    var showTargetPicker by remember { mutableStateOf(false) }
    var showMouseStrip by remember { mutableStateOf(true) }
    var imeFieldValue by remember { mutableStateOf(TextFieldValue(IME_SENTINEL, TextRange(1))) }

    var zoomScale by remember { mutableFloatStateOf(1f) }
    var panOffset by remember { mutableStateOf(Offset.Zero) }
    var attachedSurface by remember { mutableStateOf<Surface?>(null) }

    val lockedMods = remember { mutableStateMapOf<Int, Boolean>() }

    // Floating menu ball position in pixels (initialized once BoxWithConstraints resolves)
    var ballPosInitialized by remember { mutableStateOf(false) }
    var ballX by remember { mutableFloatStateOf(32f) }
    var ballY by remember { mutableFloatStateOf(32f) }

    LaunchedEffect(isLandscape) {
        activity?.let { act ->
            act.requestedOrientation = if (isLandscape) {
                ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
            } else {
                ActivityInfo.SCREEN_ORIENTATION_PORTRAIT
            }
        }
    }

    DisposableEffect(Unit) {
        activity?.window?.let { win ->
            win.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
            val ctrl = WindowCompat.getInsetsController(win, view)
            ctrl.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            ctrl.hide(WindowInsetsCompat.Type.systemBars())
        }

        onDispose {
            onSendReleaseAll()
            attachedSurface?.let {
                onDetachSurface(it)
                runCatching { it.release() }
            }
            attachedSurface = null
            activity?.let { act ->
                act.requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED
                act.window?.let { win ->
                    win.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
                    WindowCompat.getInsetsController(win, view).show(WindowInsetsCompat.Type.systemBars())
                }
            }
        }
    }

    fun releaseStickyModifiers() {
        lockedMods.clear()
        onSendReleaseAll()
    }

    val videoAspect = remember(uiState.videoWidth, uiState.videoHeight) {
        val w = uiState.videoWidth.coerceAtLeast(64)
        val h = uiState.videoHeight.coerceAtLeast(64)
        (w.toFloat() / h.toFloat()).coerceIn(0.4f, 4f)
    }

    BoxWithConstraints(
        modifier = Modifier
            .fillMaxSize()
            .background(Color.Black)
    ) {
        val stageW = constraints.maxWidth.toFloat()
        val stageH = constraints.maxHeight.toFloat()
        val ballSizePx = with(density) { 46.dp.toPx() }
        val quickBtnReservePx = with(density) { 52.dp.toPx() }
        val edgePadPx = with(density) { 14.dp.toPx() }

        LaunchedEffect(uiState.textInputFocusSeq, uiState.state) {
            if (uiState.state == RemoteConnectionState.CONNECTED && uiState.textInputFocusSeq > 0L) {
                showImeBar = true
                delay(60L)
                runCatching { imeFocusRequester.requestFocus() }
                keyboardController?.show()
            }
        }

        LaunchedEffect(showImeBar) {
            if (showImeBar) {
                delay(60L)
                runCatching { imeFocusRequester.requestFocus() }
                keyboardController?.show()
            } else {
                keyboardController?.hide()
                imeFieldValue = TextFieldValue(IME_SENTINEL, TextRange(1))
            }
        }

        LaunchedEffect(stageW, stageH) {
            val maxBallY = (stageH - ballSizePx - quickBtnReservePx - edgePadPx).coerceAtLeast(edgePadPx)
            if (!ballPosInitialized && stageW > 100f && stageH > 100f) {
                ballX = (stageW - ballSizePx - edgePadPx).coerceAtLeast(edgePadPx)
                ballY = edgePadPx
                ballPosInitialized = true
            } else if (ballPosInitialized) {
                ballX = ballX.coerceIn(edgePadPx, (stageW - ballSizePx - edgePadPx).coerceAtLeast(edgePadPx))
                ballY = ballY.coerceIn(edgePadPx, maxBallY)
            }
        }

        // Main Gesture Surface + Video Viewport
        Box(
            modifier = Modifier
                .fillMaxSize()
                .pointerInput(inputMode, uiState.videoWidth, uiState.videoHeight) {
                    val tapSlop = viewConfiguration.touchSlop.coerceAtLeast(18f)
                    var lastDirectTapTimeMs = 0L
                    var lastDirectTapScreenPos = Offset.Zero
                    var lastDirectTapNormPt: NormalizedVideoPoint? = null

                    awaitEachGesture {
                        val firstDown = awaitFirstDown(requireUnconsumed = false)
                        val downPos = firstDown.position
                        val downTimeMs = System.currentTimeMillis()
                        var maxPointers = 1
                        var totalTravel = 0f
                        var draggingLeftButton = false
                        var multiTouchOccurred = false
                        var longPressFired = false
                        var gestureAlive = true
                        var oneFingerStill = true

                        var lastCentroid = downPos
                        var lastSpan = 0f
                        var prevPositions = mapOf(firstDown.id to downPos)

                        val longPressJob: Job = scope.launch {
                            delay(400L)
                            if (gestureAlive && oneFingerStill && !multiTouchOccurred && totalTravel < tapSlop) {
                                longPressFired = true
                                haptic.performHapticFeedback(HapticFeedbackType.LongPress)
                                if (inputMode == ViewerInputMode.DIRECT_TOUCH) {
                                    val pt = RemoteTouchMath.screenToNormalizedVideo(
                                        touchX = downPos.x,
                                        touchY = downPos.y,
                                        stageWidth = size.width.toFloat(),
                                        stageHeight = size.height.toFloat(),
                                        videoWidth = uiState.videoWidth,
                                        videoHeight = uiState.videoHeight,
                                        zoomScale = zoomScale,
                                        panX = panOffset.x,
                                        panY = panOffset.y
                                    )
                                    onSendMouseClickAbs(pt.x, pt.y, 1) // In-place right click
                                } else {
                                    draggingLeftButton = true
                                    onSendMouseButton("down", 0)
                                }
                            }
                        }

                        while (true) {
                            val event = awaitPointerEvent(PointerEventPass.Main)
                            val active = event.changes.filter { it.pressed }
                            if (active.isEmpty()) break

                            if (active.size > maxPointers) maxPointers = active.size

                            if (active.size >= 2) {
                                oneFingerStill = false
                                longPressJob.cancel()
                                if (!multiTouchOccurred && draggingLeftButton) {
                                    draggingLeftButton = false
                                    onSendMouseButton("up", 0)
                                }
                                multiTouchOccurred = true

                                val centroid = Offset(
                                    active.map { it.position.x }.average().toFloat(),
                                    active.map { it.position.y }.average().toFloat()
                                )
                                val span = hypot(
                                    (active[0].position.x - active[1].position.x).toDouble(),
                                    (active[0].position.y - active[1].position.y).toDouble()
                                ).toFloat()

                                val avgDy = active.map { ch ->
                                    val prev = prevPositions[ch.id] ?: ch.position
                                    ch.position.y - prev.y
                                }.average().toFloat()

                                if (lastSpan > 10f && span > 10f) {
                                    val spanDelta = abs(span - lastSpan)
                                    val factor = span / lastSpan
                                    val nextZoom = (zoomScale * factor).coerceIn(1f, 4f)

                                    if (zoomScale <= 1.03f && spanDelta < 6f && abs(avgDy) > 2f && nextZoom <= 1.03f) {
                                        onSendMouseWheel((-avgDy * 4.0f).roundToInt())
                                    } else {
                                        zoomScale = if (nextZoom <= 1.02f) 1f else nextZoom
                                        if (zoomScale == 1f) {
                                            panOffset = Offset.Zero
                                        } else {
                                            val deltaC = centroid - lastCentroid
                                            val maxX = size.width * (zoomScale - 1f) * 0.5f
                                            val maxY = size.height * (zoomScale - 1f) * 0.5f
                                            panOffset = Offset(
                                                (panOffset.x + deltaC.x).coerceIn(-maxX, maxX),
                                                (panOffset.y + deltaC.y).coerceIn(-maxY, maxY)
                                            )
                                        }
                                    }
                                }
                                lastCentroid = centroid
                                lastSpan = span
                            } else {
                                // Single pointer active
                                lastSpan = 0f
                                val p = active[0]
                                val prev = prevPositions[p.id] ?: p.position
                                val d = p.position - prev
                                totalTravel += hypot(d.x.toDouble(), d.y.toDouble()).toFloat()

                                if (totalTravel > tapSlop) {
                                    oneFingerStill = false
                                    longPressJob.cancel()
                                }

                                if (inputMode == ViewerInputMode.DIRECT_TOUCH) {
                                    if (!longPressFired && !multiTouchOccurred && totalTravel > tapSlop) {
                                        if (!draggingLeftButton) {
                                            draggingLeftButton = true
                                            val sPt = RemoteTouchMath.screenToNormalizedVideo(
                                                downPos.x, downPos.y,
                                                size.width.toFloat(), size.height.toFloat(),
                                                uiState.videoWidth, uiState.videoHeight,
                                                zoomScale, panOffset.x, panOffset.y
                                            )
                                            onSendMouseAbs(sPt.x, sPt.y)
                                            onSendMouseButton("down", 0)
                                        }
                                        val cPt = RemoteTouchMath.screenToNormalizedVideo(
                                            p.position.x, p.position.y,
                                            size.width.toFloat(), size.height.toFloat(),
                                            uiState.videoWidth, uiState.videoHeight,
                                            zoomScale, panOffset.x, panOffset.y
                                        )
                                        onSendMouseAbs(cPt.x, cPt.y)
                                    }
                                } else {
                                    // TRACKPAD: drive real Windows cursor (zero fake cursor overlay!)
                                    if (!multiTouchOccurred && (abs(d.x) > 0.2f || abs(d.y) > 0.2f)) {
                                        val (vx, vy) = RemoteTouchMath.computeTrackpadDelta(
                                            d.x, d.y, uiState.videoWidth, uiState.videoHeight
                                        )
                                        onSendMouseRel(vx, vy)
                                    }
                                }
                            }

                            prevPositions = active.associate { it.id to it.position }
                            event.changes.forEach { it.consume() }
                        }

                        gestureAlive = false
                        longPressJob.cancel()
                        val nowMs = System.currentTimeMillis()
                        val elapsedMs = nowMs - downTimeMs

                        if (draggingLeftButton) {
                            onSendMouseButton("up", 0)
                        } else if (!longPressFired) {
                            if (inputMode == ViewerInputMode.DIRECT_TOUCH) {
                                if (!multiTouchOccurred && totalTravel < tapSlop * 1.15f && elapsedMs < 380L) {
                                    val distFromLast = hypot(
                                        (downPos.x - lastDirectTapScreenPos.x).toDouble(),
                                        (downPos.y - lastDirectTapScreenPos.y).toDouble()
                                    ).toFloat()
                                    val prevNorm = lastDirectTapNormPt
                                    val tapPt = if (nowMs - lastDirectTapTimeMs <= 380L &&
                                        distFromLast <= tapSlop * 2f &&
                                        prevNorm != null
                                    ) {
                                        lastDirectTapTimeMs = 0L
                                        lastDirectTapNormPt = null
                                        prevNorm
                                    } else {
                                        val computed = RemoteTouchMath.screenToNormalizedVideo(
                                            downPos.x, downPos.y,
                                            size.width.toFloat(), size.height.toFloat(),
                                            uiState.videoWidth, uiState.videoHeight,
                                            zoomScale, panOffset.x, panOffset.y
                                        )
                                        lastDirectTapTimeMs = nowMs
                                        lastDirectTapScreenPos = downPos
                                        lastDirectTapNormPt = computed
                                        computed
                                    }
                                    onSendMouseClickAbs(tapPt.x, tapPt.y, 0)
                                }
                            } else {
                                if (maxPointers >= 2 && totalTravel < tapSlop * 1.6f && elapsedMs < 320L) {
                                    onSendMouseClick(1)
                                } else if (maxPointers == 1 && totalTravel < tapSlop * 1.15f && elapsedMs < 320L) {
                                    onSendMouseClick(0)
                                }
                            }
                        }
                    }
                },
            contentAlignment = Alignment.Center
        ) {
            val fillByWidth = (this@BoxWithConstraints.maxWidth / this@BoxWithConstraints.maxHeight) <= videoAspect
            Box(
                modifier = Modifier
                    .then(
                        if (fillByWidth) Modifier.fillMaxWidth().aspectRatio(videoAspect)
                        else Modifier.fillMaxHeight().aspectRatio(videoAspect)
                    )
                    .graphicsLayer(
                        scaleX = zoomScale,
                        scaleY = zoomScale,
                        translationX = panOffset.x,
                        translationY = panOffset.y
                    )
            ) {
                AndroidView(
                    modifier = Modifier.fillMaxSize(),
                    factory = { ctx ->
                        TextureView(ctx).apply {
                            surfaceTextureListener = object : TextureView.SurfaceTextureListener {
                                override fun onSurfaceTextureAvailable(st: SurfaceTexture, w: Int, h: Int) {
                                    val s = Surface(st)
                                    attachedSurface = s
                                    onAttachSurface(s)
                                    onRequestKeyframe()
                                }

                                override fun onSurfaceTextureSizeChanged(st: SurfaceTexture, w: Int, h: Int) {
                                    onRequestKeyframe()
                                }

                                override fun onSurfaceTextureDestroyed(st: SurfaceTexture): Boolean {
                                    attachedSurface?.let {
                                        onDetachSurface(it)
                                        runCatching { it.release() }
                                    }
                                    attachedSurface = null
                                    return true
                                }

                                override fun onSurfaceTextureUpdated(st: SurfaceTexture) {}
                            }
                        }
                    }
                )
            }
        }

        // Trackpad Floating Quick Mouse Strip (Left hold/drag, Right click, Scroll Wheel)
        if (uiState.state == RemoteConnectionState.CONNECTED &&
            inputMode == ViewerInputMode.TRACKPAD &&
            showMouseStrip &&
            !showImeBar
        ) {
            Surface(
                color = Color(0xBB0F172A),
                shape = RoundedCornerShape(14.dp),
                modifier = Modifier
                    .align(Alignment.CenterEnd)
                    .padding(end = 12.dp)
            ) {
                Column(
                    modifier = Modifier.padding(6.dp),
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(6.dp)
                ) {
                    // Tactile holdable Left Mouse button
                    Surface(
                        color = Color(0xFF1E293B),
                        shape = RoundedCornerShape(10.dp),
                        modifier = Modifier
                            .width(46.dp)
                            .height(44.dp)
                            .pointerInput(Unit) {
                                awaitEachGesture {
                                    awaitFirstDown(requireUnconsumed = false)
                                    onSendMouseButton("down", 0)
                                    haptic.performHapticFeedback(HapticFeedbackType.TextHandleMove)
                                    while (true) {
                                        val ev = awaitPointerEvent(PointerEventPass.Main)
                                        if (ev.changes.none { it.pressed }) break
                                    }
                                    onSendMouseButton("up", 0)
                                }
                            }
                    ) {
                        Box(contentAlignment = Alignment.Center) {
                            Text("左键", color = Color.White, style = MaterialTheme.typography.labelSmall, fontWeight = FontWeight.SemiBold)
                        }
                    }

                    // Right Mouse button
                    Surface(
                        color = Color(0xFF1E293B),
                        shape = RoundedCornerShape(10.dp),
                        modifier = Modifier
                            .width(46.dp)
                            .height(38.dp)
                            .clickable { onSendMouseClick(1) }
                    ) {
                        Box(contentAlignment = Alignment.Center) {
                            Text("右键", color = Color.White, style = MaterialTheme.typography.labelSmall, fontWeight = FontWeight.SemiBold)
                        }
                    }

                    // Vertical Scroll Wheel Strip
                    Surface(
                        color = Color(0xFF334155),
                        shape = RoundedCornerShape(10.dp),
                        modifier = Modifier
                            .width(46.dp)
                            .height(88.dp)
                            .pointerInput(Unit) {
                                detectVerticalDragGestures { _, dragAmount ->
                                    if (abs(dragAmount) > 1f) {
                                        onSendMouseWheel((-dragAmount * 3.0f).roundToInt())
                                    }
                                }
                            }
                    ) {
                        Column(
                            modifier = Modifier.fillMaxSize(),
                            horizontalAlignment = Alignment.CenterHorizontally,
                            verticalArrangement = Arrangement.SpaceEvenly
                        ) {
                            Text("▲", color = Color(0xFF94A3B8), style = MaterialTheme.typography.labelSmall)
                            Text("滚轮", color = Color.White, style = MaterialTheme.typography.labelSmall)
                            Text("▼", color = Color(0xFF94A3B8), style = MaterialTheme.typography.labelSmall)
                        }
                    }
                }
            }
        }

        // UAC / Lock Screen Warning Banner
        if (uiState.desktopLockedOrSecure || !uiState.notice.isNullOrBlank()) {
            val msg = uiState.notice ?: "电脑处于锁屏或 UAC 安全桌面，请先在电脑解锁"
            Surface(
                color = Color(0xDDE11D48),
                shape = RoundedCornerShape(10.dp),
                modifier = Modifier
                    .align(Alignment.TopCenter)
                    .padding(top = 12.dp, start = 20.dp, end = 72.dp)
            ) {
                Row(
                    modifier = Modifier.padding(horizontal = 12.dp, vertical = 7.dp),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp)
                ) {
                    Icon(Icons.Default.DesktopAccessDisabled, contentDescription = null, tint = Color.White, modifier = Modifier.size(16.dp))
                    Text(msg, color = Color.White, style = MaterialTheme.typography.labelMedium)
                }
            }
        }

        // Draggable Translucent Floating Menu Ball + 1-Tap Quick Keyboard Button
        if (uiState.state == RemoteConnectionState.CONNECTED) {
            Column(
                modifier = Modifier.offset { IntOffset(ballX.roundToInt(), ballY.roundToInt()) },
                horizontalAlignment = Alignment.CenterHorizontally,
                verticalArrangement = Arrangement.spacedBy(8.dp)
            ) {
                Surface(
                    color = Color(0xBB0F172A),
                    shape = CircleShape,
                    shadowElevation = 6.dp,
                    modifier = Modifier
                        .size(46.dp)
                        .clip(CircleShape)
                        .pointerInput(stageW, stageH) {
                            detectDragGestures { change, dragAmount ->
                                change.consume()
                                val maxY = (stageH - ballSizePx - quickBtnReservePx - edgePadPx).coerceAtLeast(edgePadPx)
                                ballX = (ballX + dragAmount.x).coerceIn(edgePadPx, (stageW - ballSizePx - edgePadPx).coerceAtLeast(edgePadPx))
                                ballY = (ballY + dragAmount.y).coerceIn(edgePadPx, maxY)
                            }
                        }
                        .clickable { showMenuOverlay = !showMenuOverlay }
                ) {
                    Box(contentAlignment = Alignment.Center) {
                        Column(horizontalAlignment = Alignment.CenterHorizontally) {
                            Icon(Icons.Default.Tune, contentDescription = "远控菜单", tint = Color.White, modifier = Modifier.size(18.dp))
                            Text(
                                text = if (uiState.rttMs > 0) "${uiState.rttMs}ms" else "菜单",
                                color = Color(0xFF94A3B8),
                                style = MaterialTheme.typography.labelSmall,
                                maxLines = 1
                            )
                        }
                    }
                }

                Surface(
                    color = if (showImeBar) MaterialTheme.colorScheme.primary else Color(0xBB0F172A),
                    shape = CircleShape,
                    shadowElevation = 6.dp,
                    modifier = Modifier
                        .size(42.dp)
                        .clip(CircleShape)
                        .clickable { showImeBar = !showImeBar }
                ) {
                    Box(contentAlignment = Alignment.Center) {
                        Icon(
                            Icons.Default.Keyboard,
                            contentDescription = "弹出/收起键盘",
                            tint = Color.White,
                            modifier = Modifier.size(20.dp)
                        )
                    }
                }
            }
        }

        // Expanded Floating UU-Style Control Sheet Overlay
        if (showMenuOverlay) {
            Box(
                modifier = Modifier
                    .fillMaxSize()
                    .background(Color(0x88000000))
                    .clickable { showMenuOverlay = false },
                contentAlignment = Alignment.Center
            ) {
                Surface(
                    color = Color(0xEB0F172A),
                    shape = RoundedCornerShape(20.dp),
                    modifier = Modifier
                        .fillMaxWidth(0.9f)
                        .padding(12.dp)
                        .clickable(
                            interactionSource = remember { MutableInteractionSource() },
                            indication = null
                        ) {}
                ) {
                    Column(
                        modifier = Modifier
                            .verticalScroll(rememberScrollState())
                            .padding(16.dp),
                        verticalArrangement = Arrangement.spacedBy(12.dp)
                    ) {
                        Row(
                            modifier = Modifier.fillMaxWidth(),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Column(modifier = Modifier.weight(1f)) {
                                Text(
                                    text = uiState.hostName.ifBlank { "Windows 电脑" },
                                    color = Color.White,
                                    style = MaterialTheme.typography.titleMedium,
                                    fontWeight = FontWeight.Bold
                                )
                                Text(
                                    text = "${uiState.videoWidth}×${uiState.videoHeight} · ${uiState.fps} FPS · RTT ${uiState.rttMs}ms · ${uiState.transportPath.ifBlank { uiState.connectedIp }}",
                                    color = Color(0xFF94A3B8),
                                    style = MaterialTheme.typography.labelSmall
                                )
                            }
                            Button(
                                onClick = {
                                    releaseStickyModifiers()
                                    showMenuOverlay = false
                                    onDisconnectAndBack()
                                },
                                colors = ButtonDefaults.buttonColors(containerColor = Color(0xFFE11D48))
                            ) {
                                Icon(Icons.Default.Close, contentDescription = null, modifier = Modifier.size(16.dp))
                                Spacer(Modifier.width(4.dp))
                                Text("断开")
                            }
                        }

                        // Touch Control Mode Selector
                        Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                            Text("操控模式 (参考 UU 远程)", color = Color(0xFFCBD5E1), style = MaterialTheme.typography.labelMedium)
                            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                                FilterChip(
                                    selected = inputMode == ViewerInputMode.DIRECT_TOUCH,
                                    onClick = { inputMode = ViewerInputMode.DIRECT_TOUCH },
                                    leadingIcon = { Icon(Icons.Default.TouchApp, contentDescription = null, modifier = Modifier.size(16.dp)) },
                                    label = { Text("触屏直控 (指哪点哪)") }
                                )
                                FilterChip(
                                    selected = inputMode == ViewerInputMode.TRACKPAD,
                                    onClick = { inputMode = ViewerInputMode.TRACKPAD },
                                    leadingIcon = { Icon(Icons.Default.Mouse, contentDescription = null, modifier = Modifier.size(16.dp)) },
                                    label = { Text("模拟鼠标 (真实光标)") }
                                )
                                if (inputMode == ViewerInputMode.TRACKPAD) {
                                    FilterChip(
                                        selected = showMouseStrip,
                                        onClick = { showMouseStrip = !showMouseStrip },
                                        label = { Text(if (showMouseStrip) "鼠键条:开" else "鼠键条:关") }
                                    )
                                }
                            }
                        }

                        // Screen, Keyboard & Tools Row
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(8.dp)
                        ) {
                            FilterChip(
                                selected = !isLandscape,
                                onClick = { isLandscape = !isLandscape },
                                leadingIcon = { Icon(Icons.Default.ScreenRotation, contentDescription = null, modifier = Modifier.size(16.dp)) },
                                label = { Text(if (isLandscape) "切竖屏" else "切横屏") }
                            )
                            FilterChip(
                                selected = zoomScale > 1.02f,
                                onClick = {
                                    zoomScale = 1f
                                    panOffset = Offset.Zero
                                    showMenuOverlay = false
                                },
                                leadingIcon = { Icon(Icons.Default.ZoomOutMap, contentDescription = null, modifier = Modifier.size(16.dp)) },
                                label = { Text("复位缩放") }
                            )
                            FilterChip(
                                selected = showImeBar,
                                onClick = {
                                    showImeBar = !showImeBar
                                    showMenuOverlay = false
                                },
                                leadingIcon = { Icon(Icons.Default.Keyboard, contentDescription = null, modifier = Modifier.size(16.dp)) },
                                label = { Text("键盘 / 中文") }
                            )
                            FilterChip(
                                selected = uiState.privacyCurtainActive,
                                onClick = { onTogglePrivacyCurtain(!uiState.privacyCurtainActive) },
                                leadingIcon = {
                                    Icon(
                                        if (uiState.privacyCurtainActive) Icons.Default.VisibilityOff else Icons.Default.Visibility,
                                        contentDescription = null,
                                        modifier = Modifier.size(16.dp)
                                    )
                                },
                                label = { Text(if (uiState.privacyCurtainActive) "隐私黑屏:开" else "隐私黑屏") }
                            )
                            FilterChip(
                                selected = !uiState.audioMuted,
                                onClick = { onToggleAudioMuted(!uiState.audioMuted) },
                                leadingIcon = {
                                    Icon(
                                        if (uiState.audioMuted) Icons.AutoMirrored.Filled.VolumeOff else Icons.AutoMirrored.Filled.VolumeUp,
                                        contentDescription = null,
                                        modifier = Modifier.size(16.dp)
                                    )
                                },
                                label = { Text(if (uiState.audioMuted) "已静音" else "声音开") }
                            )
                            FilterChip(
                                selected = false,
                                onClick = {
                                    onSyncClipboardNow()
                                    showMenuOverlay = false
                                },
                                leadingIcon = { Icon(Icons.Default.ContentPasteGo, contentDescription = null, modifier = Modifier.size(16.dp)) },
                                label = { Text("同步剪贴板") }
                            )
                            FilterChip(
                                selected = showTargetPicker,
                                onClick = { showTargetPicker = !showTargetPicker },
                                leadingIcon = { Icon(Icons.Default.DesktopWindows, contentDescription = null, modifier = Modifier.size(16.dp)) },
                                label = { Text("切换屏幕/窗口 (${uiState.targets.size})") }
                            )
                        }

                        if (showTargetPicker && uiState.targets.isNotEmpty()) {
                            Column(verticalArrangement = Arrangement.spacedBy(4.dp)) {
                                uiState.targets.forEach { target ->
                                    Surface(
                                        color = if (target.id == uiState.activeTargetId) Color(0xFF312E81) else Color(0xFF1E293B),
                                        shape = RoundedCornerShape(8.dp),
                                        modifier = Modifier
                                            .fillMaxWidth()
                                            .clickable {
                                                onSelectTarget(target.id)
                                                showTargetPicker = false
                                                showMenuOverlay = false
                                            }
                                    ) {
                                        Text(
                                            text = target.title,
                                            color = Color.White,
                                            style = MaterialTheme.typography.bodySmall,
                                            maxLines = 1,
                                            overflow = TextOverflow.Ellipsis,
                                            modifier = Modifier.padding(horizontal = 12.dp, vertical = 8.dp)
                                        )
                                    }
                                }
                            }
                        }

                        // Quality & FPS Presets
                        Column(verticalArrangement = Arrangement.spacedBy(6.dp)) {
                            Text("清晰度与帧率", color = Color(0xFFCBD5E1), style = MaterialTheme.typography.labelMedium)
                            Row(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .horizontalScroll(rememberScrollState()),
                                horizontalArrangement = Arrangement.spacedBy(8.dp)
                            ) {
                                QualityPresets.forEach { preset ->
                                    val selected = uiState.preferredMaxWidth == preset.maxWidth && uiState.preferredFps == preset.fps
                                    FilterChip(
                                        selected = selected,
                                        onClick = {
                                            onSetQuality(preset.maxWidth, preset.fps, preset.bitrateKbps)
                                            showMenuOverlay = false
                                        },
                                        label = { Text(preset.label) }
                                    )
                                }
                            }
                        }
                    }
                }
            }
        }

        // Bottom Collapsible Sticky Modifiers + Extended Keyboard + Chinese IME Bar
        if (showImeBar && uiState.state == RemoteConnectionState.CONNECTED) {
            Surface(
                color = Color(0xEB0F172A),
                shape = RoundedCornerShape(topStart = 16.dp, topEnd = 16.dp),
                modifier = Modifier
                    .align(Alignment.BottomCenter)
                    .fillMaxWidth()
                    .imePadding()
            ) {
                Column(
                    modifier = Modifier.padding(horizontal = 10.dp, vertical = 8.dp),
                    verticalArrangement = Arrangement.spacedBy(6.dp)
                ) {
                    // Row 1: Sticky modifier locks + F-keys toggle + Hide
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .horizontalScroll(rememberScrollState()),
                        horizontalArrangement = Arrangement.spacedBy(6.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        StickyModifiers.forEach { mod ->
                            val isLocked = lockedMods[mod.vk] == true
                            Surface(
                                color = if (isLocked) MaterialTheme.colorScheme.primary else Color(0xFF1E293B),
                                shape = RoundedCornerShape(8.dp),
                                modifier = Modifier.clickable {
                                    val next = !isLocked
                                    lockedMods[mod.vk] = next
                                    if (next) onSendKeyDown(mod.vk) else onSendKeyUp(mod.vk)
                                }
                            ) {
                                Text(
                                    text = if (isLocked) "${mod.label} 锁定" else mod.label,
                                    color = Color.White,
                                    style = MaterialTheme.typography.labelMedium,
                                    fontWeight = if (isLocked) FontWeight.Bold else FontWeight.Normal,
                                    modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp)
                                )
                            }
                        }
                        if (lockedMods.values.any { it }) {
                            Surface(
                                color = Color(0xFF7F1D1D),
                                shape = RoundedCornerShape(8.dp),
                                modifier = Modifier.clickable { releaseStickyModifiers() }
                            ) {
                                Text("全部松开", color = Color.White, style = MaterialTheme.typography.labelMedium, modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp))
                            }
                        }
                        Surface(
                            color = if (showFKeys) MaterialTheme.colorScheme.secondaryContainer else Color(0xFF1E293B),
                            shape = RoundedCornerShape(8.dp),
                            modifier = Modifier.clickable { showFKeys = !showFKeys }
                        ) {
                            Text("F1-F12", color = Color.White, style = MaterialTheme.typography.labelMedium, modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp))
                        }
                        Surface(
                            color = Color(0xFF334155),
                            shape = RoundedCornerShape(8.dp),
                            modifier = Modifier.clickable { showImeBar = false }
                        ) {
                            Text("收起键盘", color = Color.White, style = MaterialTheme.typography.labelMedium, modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp))
                        }
                    }

                    // Optional F1-F12 row
                    if (showFKeys) {
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .horizontalScroll(rememberScrollState()),
                            horizontalArrangement = Arrangement.spacedBy(6.dp)
                        ) {
                            FunctionKeys.forEach { fk ->
                                Surface(
                                    color = Color(0xFF1E293B),
                                    shape = RoundedCornerShape(8.dp),
                                    modifier = Modifier.clickable { onSendKeyTap(fk.vk, null) }
                                ) {
                                    Text(fk.label, color = Color.White, style = MaterialTheme.typography.labelMedium, modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp))
                                }
                            }
                        }
                    }

                    // Row 2: Common combos + navigation keys
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .horizontalScroll(rememberScrollState()),
                        horizontalArrangement = Arrangement.spacedBy(6.dp)
                    ) {
                        (PrimaryShortcuts + ComboShortcuts).forEach { chip ->
                            Surface(
                                color = Color(0xFF1E293B),
                                shape = RoundedCornerShape(8.dp),
                                modifier = Modifier.clickable { onSendKeyTap(chip.vk, chip.modifiers) }
                            ) {
                                Text(chip.label, color = Color.White, style = MaterialTheme.typography.labelMedium, modifier = Modifier.padding(horizontal = 10.dp, vertical = 6.dp))
                            }
                        }
                    }

                    // Row 3: Live Chinese/English IME box (auto-commits on candidate pick, Backspace/Enter pass through)
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        OutlinedTextField(
                            value = imeFieldValue,
                            onValueChange = { next ->
                                when {
                                    next.text.isEmpty() -> {
                                        onSendKeyTap(0x08, null)
                                        imeFieldValue = TextFieldValue(IME_SENTINEL, TextRange(1))
                                    }
                                    next.composition != null -> {
                                        imeFieldValue = next
                                    }
                                    else -> {
                                        val committed = next.text.replace(IME_SENTINEL, "")
                                        if (committed.isNotEmpty()) {
                                            if (committed == "\n") {
                                                onSendKeyTap(0x0D, null)
                                            } else {
                                                onSendText(committed.replace("\n", ""))
                                                if (committed.endsWith('\n')) {
                                                    onSendKeyTap(0x0D, null)
                                                }
                                            }
                                            imeFieldValue = TextFieldValue(IME_SENTINEL, TextRange(1))
                                        } else {
                                            imeFieldValue = TextFieldValue(IME_SENTINEL, TextRange(1))
                                        }
                                    }
                                }
                            },
                            label = { Text("实时输入至电脑（中英文自动上屏 · 支持退格与回车）", maxLines = 1, overflow = TextOverflow.Ellipsis) },
                            singleLine = true,
                            colors = OutlinedTextFieldDefaults.colors(
                                focusedTextColor = Color.White,
                                unfocusedTextColor = Color.White,
                                focusedBorderColor = MaterialTheme.colorScheme.primary,
                                unfocusedBorderColor = Color(0xFF475569),
                                focusedLabelColor = Color(0xFF93C5FD),
                                unfocusedLabelColor = Color(0xFF94A3B8)
                            ),
                            keyboardOptions = KeyboardOptions(imeAction = ImeAction.Send),
                            keyboardActions = KeyboardActions(
                                onSend = {
                                    val pending = imeFieldValue.text.replace(IME_SENTINEL, "")
                                    if (pending.isNotEmpty()) {
                                        onSendText(pending)
                                    } else {
                                        onSendKeyTap(0x0D, null)
                                    }
                                    imeFieldValue = TextFieldValue(IME_SENTINEL, TextRange(1))
                                }
                            ),
                            modifier = Modifier
                                .weight(1f)
                                .focusRequester(imeFocusRequester)
                        )
                        Button(
                            onClick = {
                                val pending = imeFieldValue.text.replace(IME_SENTINEL, "")
                                if (pending.isNotEmpty()) {
                                    onSendText(pending)
                                    imeFieldValue = TextFieldValue(IME_SENTINEL, TextRange(1))
                                } else {
                                    onSendKeyTap(0x0D, null)
                                }
                            }
                        ) {
                            Icon(Icons.AutoMirrored.Filled.Send, contentDescription = "发送 / 回车", modifier = Modifier.size(18.dp))
                        }
                    }
                }
            }
        }

        // Connecting / Error Overlay
        if (uiState.state == RemoteConnectionState.CONNECTING) {
            Box(
                modifier = Modifier
                    .fillMaxSize()
                    .background(Color(0xAA000000)),
                contentAlignment = Alignment.Center
            ) {
                Column(
                    horizontalAlignment = Alignment.CenterHorizontally,
                    verticalArrangement = Arrangement.spacedBy(12.dp),
                    modifier = Modifier.padding(24.dp)
                ) {
                    CircularProgressIndicator(color = MaterialTheme.colorScheme.primary)
                    Text(
                        text = uiState.notice ?: "正在建立加密远程连接...",
                        color = Color.White,
                        style = MaterialTheme.typography.bodyMedium
                    )
                    OutlinedButton(onClick = onDisconnectAndBack) {
                        Text("取消连接", color = Color.White)
                    }
                }
            }
        } else if (uiState.state == RemoteConnectionState.ERROR) {
            Box(
                modifier = Modifier
                    .fillMaxSize()
                    .background(Color(0xCC000000)),
                contentAlignment = Alignment.Center
            ) {
                Surface(
                    color = Color(0xFF1E293B),
                    shape = RoundedCornerShape(16.dp),
                    modifier = Modifier.padding(24.dp)
                ) {
                    Column(
                        modifier = Modifier.padding(20.dp),
                        horizontalAlignment = Alignment.CenterHorizontally,
                        verticalArrangement = Arrangement.spacedBy(12.dp)
                    ) {
                        Text("远程连接已断开", color = Color.White, style = MaterialTheme.typography.titleMedium, fontWeight = FontWeight.Bold)
                        Text(
                            text = uiState.errorMessage ?: "无法连接到电脑主机",
                            color = Color(0xFFCBD5E1),
                            style = MaterialTheme.typography.bodySmall
                        )
                        Button(
                            onClick = {
                                releaseStickyModifiers()
                                onDisconnectAndBack()
                            },
                            colors = ButtonDefaults.buttonColors(containerColor = MaterialTheme.colorScheme.primary)
                        ) {
                            Text("返回远控列表")
                        }
                    }
                }
            }
        }
    }
}
