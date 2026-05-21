package dev.composit.remote

import android.media.MediaCodec
import android.media.MediaFormat
import android.util.Log
import android.view.Surface
import java.nio.ByteBuffer

/**
 * Wraps Android's MediaCodec H.264 decoder rendering to a Surface.
 *
 * Wait for a keyframe, extract SPS/PPS from it, configure the codec with CSD-0,
 * then feed each Annex-B sample (with start codes) as an input buffer.
 *
 * Must be created with a valid output [Surface] before [decode] is called.
 */
class H264VideoDecoder(
    private val outputSurface: Surface,
    private val onSize: (width: Int, height: Int) -> Unit = { _, _ -> },
) {
    private var codec: MediaCodec? = null
    private var lastSps: ByteArray? = null
    private var lastPps: ByteArray? = null
    private val outputInfo = MediaCodec.BufferInfo()

    @Synchronized
    fun invalidate() {
        codec?.let {
            try { it.stop() } catch (_: Throwable) {}
            try { it.release() } catch (_: Throwable) {}
        }
        codec = null
        lastSps = null
        lastPps = null
    }

    @Synchronized
    fun decode(frame: CompleteVideoFrame) {
        val units = H264AnnexB.nalUnits(frame.nalData)
        if (units.isEmpty()) return

        if (frame.isKeyframe) {
            val sets = H264AnnexB.parameterSets(units)
            if (sets != null) {
                val spsChanged = !sets.sps.contentEquals(lastSps)
                val ppsChanged = !sets.pps.contentEquals(lastPps)
                if (spsChanged || ppsChanged || codec == null) {
                    configure(sets)
                }
            }
        }

        val c = codec ?: return
        val sample = H264AnnexB.annexBSample(units)
        if (sample.isEmpty()) return

        try {
            // Submit input
            val inIdx = c.dequeueInputBuffer(20_000L)
            if (inIdx >= 0) {
                val buf: ByteBuffer = c.getInputBuffer(inIdx) ?: return
                buf.clear()
                if (buf.remaining() < sample.size) {
                    Log.w(TAG, "Input buffer too small (${buf.remaining()} < ${sample.size}); dropping frame")
                    c.queueInputBuffer(inIdx, 0, 0, 0, 0)
                    return
                }
                buf.put(sample)
                val ptUs = frame.timestampMs * 1000L
                val flags = if (frame.isKeyframe) MediaCodec.BUFFER_FLAG_KEY_FRAME else 0
                c.queueInputBuffer(inIdx, 0, sample.size, ptUs, flags)
            }

            // Drain output (render to surface)
            var outIdx = c.dequeueOutputBuffer(outputInfo, 0L)
            while (outIdx >= 0) {
                c.releaseOutputBuffer(outIdx, /* render = */ true)
                outIdx = c.dequeueOutputBuffer(outputInfo, 0L)
            }
            if (outIdx == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED) {
                val fmt = c.outputFormat
                val w = fmt.getInteger(MediaFormat.KEY_WIDTH)
                val h = fmt.getInteger(MediaFormat.KEY_HEIGHT)
                onSize(w, h)
            }
        } catch (e: Throwable) {
            Log.w(TAG, "decode failed; resetting codec", e)
            invalidate()
        }
    }

    private fun configure(sets: H264AnnexB.ParameterSets) {
        invalidate()
        try {
            // We don't parse the SPS for dimensions — MediaCodec re-sizes on
            // INFO_OUTPUT_FORMAT_CHANGED. 1920x1080 is just an allocation hint.
            val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, 1920, 1080)
            format.setByteBuffer("csd-0", ByteBuffer.wrap(H264AnnexB.csd0(sets)))
            val c = MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_AVC)
            c.configure(format, outputSurface, null, 0)
            c.start()
            codec = c
            lastSps = sets.sps
            lastPps = sets.pps
        } catch (e: Throwable) {
            Log.e(TAG, "failed to configure decoder", e)
            invalidate()
        }
    }

    companion object {
        private const val TAG = "H264VideoDecoder"
    }
}
