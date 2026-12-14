package com.glintbox.android.remote

import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.view.Surface
import java.util.concurrent.atomic.AtomicLong

class H264SurfaceDecoder(
    private val onNeedKeyframe: () -> Unit
) {
    private val lock = Any()
    private var codec: MediaCodec? = null
    private var surface: Surface? = null
    private var width: Int = 1280
    private var height: Int = 720
    private var awaitingKeyframe: Boolean = true
    private var released: Boolean = false
    private val bufferInfo = MediaCodec.BufferInfo()
    private val lastKeyframeReqMs = AtomicLong(0L)

    fun configure(videoWidth: Int, videoHeight: Int) {
        if (videoWidth <= 0 || videoHeight <= 0) return
        synchronized(lock) {
            if (released) return
            val changed = videoWidth != width || videoHeight != height || codec == null
            width = videoWidth
            height = videoHeight
            if (changed && surface != null) {
                recreateCodecLocked()
            }
        }
    }

    fun attachSurface(newSurface: Surface) {
        synchronized(lock) {
            if (released) return
            surface = newSurface
            recreateCodecLocked()
        }
        requestKeyframeThrottled()
    }

    fun detachSurface(oldSurface: Surface? = null) {
        synchronized(lock) {
            if (oldSurface != null && surface != oldSurface) return
            releaseCodecLocked()
            surface = null
        }
    }

    fun feedFrame(annexB: ByteArray, ptsUs: Long, isKeyframe: Boolean) {
        if (annexB.isEmpty()) return
        synchronized(lock) {
            val activeCodec = codec ?: return
            if (surface == null || surface?.isValid != true) return

            if (awaitingKeyframe) {
                if (!isKeyframe) {
                    requestKeyframeThrottled()
                    return
                }
                awaitingKeyframe = false
            }

            try {
                val inIdx = activeCodec.dequeueInputBuffer(4_000L)
                if (inIdx >= 0) {
                    val inputBuf = activeCodec.getInputBuffer(inIdx)
                    if (inputBuf != null) {
                        inputBuf.clear()
                        if (annexB.size <= inputBuf.remaining()) {
                            inputBuf.put(annexB)
                            val flags = if (isKeyframe) MediaCodec.BUFFER_FLAG_KEY_FRAME else 0
                            activeCodec.queueInputBuffer(inIdx, 0, annexB.size, ptsUs, flags)
                        } else {
                            activeCodec.queueInputBuffer(inIdx, 0, 0, 0L, 0)
                        }
                    } else {
                        activeCodec.queueInputBuffer(inIdx, 0, 0, 0L, 0)
                    }
                }

                var firstOutputPoll = true
                while (true) {
                    val outIdx = activeCodec.dequeueOutputBuffer(bufferInfo, if (firstOutputPoll) 10_000L else 0L)
                    firstOutputPoll = false
                    if (outIdx >= 0) {
                        activeCodec.releaseOutputBuffer(outIdx, true)
                    } else if (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                        continue
                    } else {
                        break
                    }
                }
            } catch (_: Throwable) {
                awaitingKeyframe = true
                if (surface?.isValid == true) {
                    recreateCodecLocked()
                    requestKeyframeThrottled()
                }
            }
        }
    }

    private fun recreateCodecLocked() {
        releaseCodecLocked()
        val s = surface ?: return
        if (!s.isValid) return

        runCatching {
            val c = MediaCodec.createDecoderByType("video/avc")
            val format = MediaFormat.createVideoFormat("video/avc", width.coerceAtLeast(64), height.coerceAtLeast(64))
            format.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, 2 * 1024 * 1024)
            runCatching { format.setInteger(MediaFormat.KEY_PRIORITY, 0) }
            runCatching { format.setInteger(MediaFormat.KEY_OPERATING_RATE, 60) }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                runCatching { format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1) }
            }
            c.configure(format, s, null, 0)
            c.start()
            codec = c
            awaitingKeyframe = true
        }.onFailure {
            codec = null
            awaitingKeyframe = true
        }
    }

    private fun releaseCodecLocked() {
        val c = codec ?: return
        codec = null
        runCatching { c.stop() }
        runCatching { c.release() }
    }

    private fun requestKeyframeThrottled() {
        val now = System.currentTimeMillis()
        val prev = lastKeyframeReqMs.get()
        if (now - prev >= 600L && lastKeyframeReqMs.compareAndSet(prev, now)) {
            onNeedKeyframe()
        }
    }

    fun release() {
        synchronized(lock) {
            released = true
            releaseCodecLocked()
            surface = null
        }
    }
}
