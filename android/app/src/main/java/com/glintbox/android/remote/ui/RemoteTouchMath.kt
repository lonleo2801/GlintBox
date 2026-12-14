package com.glintbox.android.remote.ui

import kotlin.math.hypot
import kotlin.math.sign

data class NormalizedVideoPoint(
    val x: Double,
    val y: Double
)

object RemoteTouchMath {
    fun screenToNormalizedVideo(
        touchX: Float,
        touchY: Float,
        stageWidth: Float,
        stageHeight: Float,
        videoWidth: Int,
        videoHeight: Int,
        zoomScale: Float,
        panX: Float,
        panY: Float
    ): NormalizedVideoPoint {
        if (stageWidth <= 1f || stageHeight <= 1f) {
            return NormalizedVideoPoint(0.5, 0.5)
        }

        val vw = videoWidth.coerceAtLeast(64).toFloat()
        val vh = videoHeight.coerceAtLeast(64).toFloat()
        val videoAspect = (vw / vh).coerceIn(0.4f, 4f)
        val stageAspect = stageWidth / stageHeight

        val fittedW: Float
        val fittedH: Float
        if (stageAspect <= videoAspect) {
            fittedW = stageWidth
            fittedH = stageWidth / videoAspect
        } else {
            fittedH = stageHeight
            fittedW = stageHeight * videoAspect
        }

        val safeZoom = zoomScale.coerceAtLeast(0.5f)
        val lx = (touchX - stageWidth * 0.5f - panX) / safeZoom
        val ly = (touchY - stageHeight * 0.5f - panY) / safeZoom

        val normX = ((lx + fittedW * 0.5f) / fittedW).toDouble().coerceIn(0.0, 1.0)
        val normY = ((ly + fittedH * 0.5f) / fittedH).toDouble().coerceIn(0.0, 1.0)
        return NormalizedVideoPoint(normX, normY)
    }

    fun computeTrackpadDelta(
        dxPx: Float,
        dyPx: Float,
        videoWidth: Int,
        videoHeight: Int
    ): Pair<Double, Double> {
        val speed = hypot(dxPx.toDouble(), dyPx.toDouble())
        val baseGain = (videoWidth.coerceAtLeast(1280) / 1080.0).coerceIn(1.0, 2.2)
        val accel = when {
            speed < 4.0 -> 0.85
            speed < 18.0 -> 1.25
            else -> 1.9
        }
        val factor = baseGain * accel
        val outX = dxPx * factor
        val outY = dyPx * factor * (videoHeight.coerceAtLeast(720).toDouble() / videoWidth.coerceAtLeast(1280).toDouble() * 1.6).coerceIn(0.85, 1.2)
        return (if (dxPx == 0f) 0.0 else sign(outX) * kotlin.math.abs(outX)) to
            (if (dyPx == 0f) 0.0 else sign(outY) * kotlin.math.abs(outY))
    }
}
