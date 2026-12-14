package com.glintbox.android.remote

import kotlinx.serialization.json.Json
import java.io.EOFException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.StandardCharsets
import java.security.MessageDigest

object RemoteFrameType {
    const val AUTH_CHALLENGE: Byte = 0x01
    const val AUTH_RESPONSE: Byte = 0x02
    const val AUTH_RESULT: Byte = 0x03

    const val VIDEO_CONFIG: Byte = 0x10
    const val VIDEO_FRAME: Byte = 0x11
    const val VIDEO_REQUEST_KEYFRAME: Byte = 0x12

    const val AUDIO_CONFIG: Byte = 0x20
    const val AUDIO_FRAME: Byte = 0x21

    const val INPUT_MOUSE: Byte = 0x30
    const val INPUT_KEY: Byte = 0x31
    const val INPUT_TEXT: Byte = 0x32
    const val INPUT_RELEASE_ALL: Byte = 0x33

    const val CLIPBOARD_TEXT: Byte = 0x40
    const val CONTROL_COMMAND: Byte = 0x50
    const val HOST_STATE_UPDATE: Byte = 0x51

    const val PING: Byte = 0x60
    const val PONG: Byte = 0x61
}

data class RemoteFrame(
    val type: Byte,
    val flags: Byte,
    val payload: ByteArray
)

data class DecodedVideoPayload(
    val ptsUs: Long,
    val isKeyframe: Boolean,
    val annexBData: ByteArray
)

data class DecodedAudioPayload(
    val ptsUs: Long,
    val rawAacAu: ByteArray
)

object RemoteProtocol {
    const val HEADER_SIZE = 8
    const val MAX_PAYLOAD_BYTES = 8 * 1024 * 1024
    const val MAX_CLIPBOARD_BYTES = 512 * 1024
    const val VIDEO_FLAG_KEYFRAME = 0x01

    val json = Json {
        ignoreUnknownKeys = true
        encodeDefaults = true
    }

    fun encodeFrame(type: Byte, flags: Byte, payload: ByteArray): ByteArray {
        require(payload.size <= MAX_PAYLOAD_BYTES) {
            "Payload exceeds max $MAX_PAYLOAD_BYTES bytes: ${payload.size}"
        }
        val wire = ByteArray(HEADER_SIZE + payload.size)
        wire[0] = type
        wire[1] = flags
        wire[2] = 0
        wire[3] = 0
        val len = payload.size
        wire[4] = ((len ushr 24) and 0xFF).toByte()
        wire[5] = ((len ushr 16) and 0xFF).toByte()
        wire[6] = ((len ushr 8) and 0xFF).toByte()
        wire[7] = (len and 0xFF).toByte()
        System.arraycopy(payload, 0, wire, HEADER_SIZE, payload.size)
        return wire
    }

    fun writeFrame(output: OutputStream, type: Byte, flags: Byte = 0, payload: ByteArray = ByteArray(0)) {
        val wire = encodeFrame(type, flags, payload)
        output.write(wire)
        output.flush()
    }

    fun readFrame(input: InputStream): RemoteFrame? {
        val header = ByteArray(HEADER_SIZE)
        if (!readExact(input, header)) return null

        val type = header[0]
        val flags = header[1]
        val len = ByteBuffer.wrap(header, 4, 4).order(ByteOrder.BIG_ENDIAN).int
        if (len < 0 || len > MAX_PAYLOAD_BYTES) {
            throw IllegalStateException("Invalid remote frame length: $len")
        }

        val payload = if (len == 0) {
            ByteArray(0)
        } else {
            ByteArray(len).also { buf ->
                if (!readExact(input, buf)) {
                    throw EOFException("Unexpected EOF reading payload")
                }
            }
        }
        return RemoteFrame(type, flags, payload)
    }

    private fun readExact(input: InputStream, buffer: ByteArray): Boolean {
        var offset = 0
        while (offset < buffer.size) {
            val n = input.read(buffer, offset, buffer.size - offset)
            if (n <= 0) {
                if (offset == 0) return false
                throw EOFException("Unexpected EOF while reading frame header/payload")
            }
            offset += n
        }
        return true
    }

    fun decodeVideoPayload(payload: ByteArray): DecodedVideoPayload {
        require(payload.size >= 9) { "Video payload too short: ${payload.size}" }
        val ptsUs = ByteBuffer.wrap(payload, 0, 8).order(ByteOrder.BIG_ENDIAN).long
        val isKeyframe = (payload[8].toInt() and VIDEO_FLAG_KEYFRAME) != 0
        val data = payload.copyOfRange(9, payload.size)
        return DecodedVideoPayload(ptsUs, isKeyframe, data)
    }

    fun decodeAudioPayload(payload: ByteArray): DecodedAudioPayload {
        require(payload.size >= 8) { "Audio payload too short: ${payload.size}" }
        val ptsUs = ByteBuffer.wrap(payload, 0, 8).order(ByteOrder.BIG_ENDIAN).long
        val data = payload.copyOfRange(8, payload.size)
        return DecodedAudioPayload(ptsUs, data)
    }

    fun sha256Hex(text: String): String = sha256Hex(text.toByteArray(StandardCharsets.UTF_8))

    fun sha256Hex(bytes: ByteArray): String {
        val digest = MessageDigest.getInstance("SHA-256").digest(bytes)
        val sb = StringBuilder(digest.size * 2)
        for (b in digest) {
            sb.append("%02X".format(b.toInt() and 0xFF))
        }
        return sb.toString()
    }
}
