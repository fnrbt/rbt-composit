package dev.composit.remote

/** A complete H.264 frame after fragment reassembly (NAL data is Annex-B). */
data class CompleteVideoFrame(
    val timestampMs: Long,
    val isKeyframe: Boolean,
    val nalData: ByteArray,
)

/**
 * Reassembles fragmented H.264 frames keyed by timestamp.
 * Drops oldest in-flight frames when the table grows beyond a small bound.
 */
class H264FrameReassembler {
    private class PendingFrame(
        val fragmentCount: Int,
        val isKeyframe: Boolean,
        val createdAt: Long,
    ) {
        val fragments: Array<ByteArray?> = arrayOfNulls(fragmentCount)
        var received: Int = 0
        var totalLength: Int = 0
    }

    private val pending = HashMap<Long, PendingFrame>()
    private var packetCounter: Long = 0

    fun reset() {
        pending.clear()
        packetCounter = 0
    }

    fun accept(packet: DirectVideoPacket): CompleteVideoFrame? {
        packetCounter++
        pruneOldFrames()

        val fragCount = packet.fragmentCount
        val fragIdx = packet.fragmentIndex
        if (fragIdx < 0 || fragIdx >= fragCount) return null

        if (fragCount == 1) {
            return CompleteVideoFrame(packet.timestampMs, packet.isKeyframe, packet.payload)
        }

        val existing = pending[packet.timestampMs]
        val frame = if (existing == null || existing.fragmentCount != fragCount) {
            PendingFrame(fragCount, packet.isKeyframe, packetCounter).also {
                pending[packet.timestampMs] = it
            }
        } else existing

        if (frame.fragments[fragIdx] == null) {
            frame.fragments[fragIdx] = packet.payload
            frame.received += 1
            frame.totalLength += packet.payload.size
        }

        if (frame.received < frame.fragmentCount) return null

        // All fragments present — concatenate in order.
        val out = ByteArray(frame.totalLength)
        var off = 0
        for (i in 0 until frame.fragmentCount) {
            val f = frame.fragments[i] ?: return null
            System.arraycopy(f, 0, out, off, f.size)
            off += f.size
        }
        pending.remove(packet.timestampMs)
        return CompleteVideoFrame(packet.timestampMs, frame.isKeyframe, out)
    }

    private fun pruneOldFrames() {
        if (pending.size <= 64) return
        val cutoff = if (packetCounter > 240) packetCounter - 240 else 0
        val it = pending.entries.iterator()
        while (it.hasNext()) {
            if (it.next().value.createdAt < cutoff) it.remove()
        }
    }
}
