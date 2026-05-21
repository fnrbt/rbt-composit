package dev.composit.remote

import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * Wire-protocol constants and codecs mirroring src/Streaming.fs.
 *
 * Video datagrams: 16-byte little-endian header + H.264 Annex-B payload.
 * Input datagrams: 1-byte type code + fields.
 * Control datagrams: a single byte (0x10 hello, 0x11 keyframe).
 */
object CompositControl {
    const val CLIENT_HELLO: Byte = 0x10
    const val REQUEST_KEYFRAME: Byte = 0x11
}

object CompositInputType {
    const val MOUSE_MOVE: Byte = 1
    const val MOUSE_BUTTON: Byte = 2
    const val KEY_DOWN: Byte = 3
    const val KEY_UP: Byte = 4
    const val SCROLL: Byte = 5
}

/**
 * Parsed view of a UDP video datagram. Holds the *original* DatagramPacket
 * payload range so we can avoid an extra copy when fragments don't span buffers.
 */
data class DirectVideoPacket(
    val sequence: Long,           // u32 → kept as Long to avoid sign issues
    val timestampMs: Long,        // u32
    val fragmentIndex: Int,       // u16
    val fragmentCount: Int,       // u16 (clamped to >= 1)
    val frameType: Int,           // u8 (0 = keyframe per server convention)
    val flags: Int,               // u8
    val payload: ByteArray,
) {
    val isKeyframe: Boolean get() = frameType == 0

    companion object {
        const val HEADER_SIZE = 16

        fun parse(data: ByteArray, length: Int): DirectVideoPacket? {
            if (length < HEADER_SIZE) return null
            val buf = ByteBuffer.wrap(data, 0, length).order(ByteOrder.LITTLE_ENDIAN)
            val seq = buf.int.toLong() and 0xFFFFFFFFL
            val ts = buf.int.toLong() and 0xFFFFFFFFL
            val fragIdx = buf.short.toInt() and 0xFFFF
            val fragCount = (buf.short.toInt() and 0xFFFF).coerceAtLeast(1)
            val frameType = buf.get().toInt() and 0xFF
            val flags = buf.get().toInt() and 0xFF
            val payloadLen = buf.short.toInt() and 0xFFFF
            if (HEADER_SIZE + payloadLen > length) return null
            val payload = ByteArray(payloadLen)
            System.arraycopy(data, HEADER_SIZE, payload, 0, payloadLen)
            return DirectVideoPacket(seq, ts, fragIdx, fragCount, frameType, flags, payload)
        }
    }
}
