package com.glintbox.android.remote

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTrack
import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import java.nio.ByteBuffer

class AacAudioPlayer {
    private val lock = Any()
    private var codec: MediaCodec? = null
    private var audioTrack: AudioTrack? = null
    private var sampleRate: Int = 48000
    private var channels: Int = 2
    private var pcmTempBuf = ByteArray(8192)
    private val bufferInfo = MediaCodec.BufferInfo()
    private var released = false

    @Volatile
    var isMuted: Boolean = false
        private set

    fun setMuted(muted: Boolean) {
        isMuted = muted
        synchronized(lock) {
            val track = audioTrack ?: return
            runCatching {
                if (muted) {
                    track.pause()
                    track.flush()
                } else if (!released) {
                    track.play()
                }
            }
        }
    }

    fun configure(rate: Int, ch: Int, ascBytes: ByteArray) {
        synchronized(lock) {
            if (released) return
            releaseAudioLocked()

            sampleRate = if (rate > 0) rate else 48000
            channels = if (ch == 1 || ch == 2) ch else 2
            val asc = if (ascBytes.isNotEmpty()) ascBytes else byteArrayOf(0x11, 0x90.toByte())

            runCatching {
                val c = MediaCodec.createDecoderByType("audio/mp4a-latm")
                val fmt = MediaFormat.createAudioFormat("audio/mp4a-latm", sampleRate, channels)
                fmt.setByteBuffer("csd-0", ByteBuffer.wrap(asc))
                fmt.setInteger(MediaFormat.KEY_IS_ADTS, 0)
                fmt.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, 16 * 1024)
                c.configure(fmt, null, null, 0)
                c.start()
                codec = c

                audioTrack = buildAudioTrack(sampleRate, channels).also { track ->
                    if (!isMuted) track.play()
                }
            }.onFailure {
                releaseAudioLocked()
            }
        }
    }

    fun feedFrame(rawAacAu: ByteArray, ptsUs: Long) {
        if (rawAacAu.isEmpty() || isMuted) return
        synchronized(lock) {
            val activeCodec = codec ?: return
            if (released) return

            try {
                val inIdx = activeCodec.dequeueInputBuffer(2_000L)
                if (inIdx >= 0) {
                    val buf = activeCodec.getInputBuffer(inIdx)
                    if (buf != null) {
                        buf.clear()
                        if (rawAacAu.size <= buf.remaining()) {
                            buf.put(rawAacAu)
                            activeCodec.queueInputBuffer(inIdx, 0, rawAacAu.size, ptsUs, 0)
                        } else {
                            activeCodec.queueInputBuffer(inIdx, 0, 0, 0L, 0)
                        }
                    } else {
                        activeCodec.queueInputBuffer(inIdx, 0, 0, 0L, 0)
                    }
                }

                while (true) {
                    val outIdx = activeCodec.dequeueOutputBuffer(bufferInfo, 0L)
                    if (outIdx >= 0) {
                        val outBuf = activeCodec.getOutputBuffer(outIdx)
                        val size = bufferInfo.size
                        if (outBuf != null && size > 0 && !isMuted) {
                            if (pcmTempBuf.size < size) pcmTempBuf = ByteArray(size)
                            outBuf.position(bufferInfo.offset)
                            outBuf.limit(bufferInfo.offset + size)
                            outBuf.get(pcmTempBuf, 0, size)
                            audioTrack?.write(pcmTempBuf, 0, size, AudioTrack.WRITE_NON_BLOCKING)
                        }
                        activeCodec.releaseOutputBuffer(outIdx, false)
                    } else if (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                        val fmt = activeCodec.outputFormat
                        val newRate = if (fmt.containsKey(MediaFormat.KEY_SAMPLE_RATE)) fmt.getInteger(MediaFormat.KEY_SAMPLE_RATE) else sampleRate
                        val newCh = if (fmt.containsKey(MediaFormat.KEY_CHANNEL_COUNT)) fmt.getInteger(MediaFormat.KEY_CHANNEL_COUNT) else channels
                        if (newRate != sampleRate || newCh != channels || audioTrack == null) {
                            sampleRate = newRate
                            channels = newCh
                            runCatching { audioTrack?.stop() }
                            runCatching { audioTrack?.release() }
                            audioTrack = buildAudioTrack(sampleRate, channels).also {
                                if (!isMuted) it.play()
                            }
                        }
                    } else {
                        break
                    }
                }
            } catch (_: Throwable) {
            }
        }
    }

    private fun buildAudioTrack(rate: Int, ch: Int): AudioTrack {
        val channelMask = if (ch == 1) AudioFormat.CHANNEL_OUT_MONO else AudioFormat.CHANNEL_OUT_STEREO
        val minBuf = AudioTrack.getMinBufferSize(rate, channelMask, AudioFormat.ENCODING_PCM_16BIT).coerceAtLeast(4096)
        val attrs = AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_SONIFICATION)
            .build()
        val format = AudioFormat.Builder()
            .setSampleRate(rate)
            .setChannelMask(channelMask)
            .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
            .build()

        val builder = AudioTrack.Builder()
            .setAudioAttributes(attrs)
            .setAudioFormat(format)
            .setTransferMode(AudioTrack.MODE_STREAM)
            .setBufferSizeInBytes(minBuf * 2)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            builder.setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
        }
        return builder.build()
    }

    private fun releaseAudioLocked() {
        val c = codec
        codec = null
        if (c != null) {
            runCatching { c.stop() }
            runCatching { c.release() }
        }
        val t = audioTrack
        audioTrack = null
        if (t != null) {
            runCatching { t.pause() }
            runCatching { t.flush() }
            runCatching { t.release() }
        }
    }

    fun release() {
        synchronized(lock) {
            released = true
            releaseAudioLocked()
        }
    }
}
