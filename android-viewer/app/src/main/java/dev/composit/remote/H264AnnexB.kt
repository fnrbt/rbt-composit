package dev.composit.remote

/** Helpers for working with H.264 Annex-B byte streams. */
object H264AnnexB {

    /** Slice [data] into NAL units (payloads only, no start codes). */
    fun nalUnits(data: ByteArray, offset: Int = 0, length: Int = data.size): List<ByteArray> {
        val end = offset + length
        val ranges = ArrayList<IntRange>()
        var i = offset
        var currentStart = -1
        while (i + 3 < end) {
            val startCodeLen = when {
                data[i] == 0.toByte() && data[i + 1] == 0.toByte() && data[i + 2] == 1.toByte() -> 3
                i + 4 < end && data[i] == 0.toByte() && data[i + 1] == 0.toByte() &&
                        data[i + 2] == 0.toByte() && data[i + 3] == 1.toByte() -> 4
                else -> 0
            }
            if (startCodeLen != 0) {
                if (currentStart in offset until i) {
                    ranges += currentStart until i
                }
                currentStart = i + startCodeLen
                i += startCodeLen
            } else {
                i++
            }
        }
        if (currentStart in offset until end) {
            ranges += currentStart until end
        }
        return ranges
            .map { r -> data.copyOfRange(r.first, r.last + 1) }
            .filter { it.isNotEmpty() }
    }

    fun nalType(unit: ByteArray): Int {
        if (unit.isEmpty()) return 0
        return unit[0].toInt() and 0x1F
    }

    data class ParameterSets(val sps: ByteArray, val pps: ByteArray)

    fun parameterSets(units: List<ByteArray>): ParameterSets? {
        val sps = units.firstOrNull { nalType(it) == 7 }
        val pps = units.firstOrNull { nalType(it) == 8 }
        if (sps != null && pps != null) return ParameterSets(sps, pps)
        return null
    }

    /**
     * Concatenate the payload NAL units back into Annex-B form
     * (4-byte start codes), excluding SPS/PPS — those are passed via CSD-0.
     */
    fun annexBSample(units: List<ByteArray>): ByteArray {
        var totalLen = 0
        for (u in units) {
            val t = nalType(u)
            if (t == 7 || t == 8) continue
            totalLen += 4 + u.size
        }
        val out = ByteArray(totalLen)
        var off = 0
        for (u in units) {
            val t = nalType(u)
            if (t == 7 || t == 8) continue
            out[off] = 0; out[off + 1] = 0; out[off + 2] = 0; out[off + 3] = 1
            System.arraycopy(u, 0, out, off + 4, u.size)
            off += 4 + u.size
        }
        return out
    }

    /** Build a CSD-0 buffer: SPS and PPS each prefixed with a 4-byte start code. */
    fun csd0(sets: ParameterSets): ByteArray {
        val out = ByteArray(4 + sets.sps.size + 4 + sets.pps.size)
        var o = 0
        out[o] = 0; out[o + 1] = 0; out[o + 2] = 0; out[o + 3] = 1; o += 4
        System.arraycopy(sets.sps, 0, out, o, sets.sps.size); o += sets.sps.size
        out[o] = 0; out[o + 1] = 0; out[o + 2] = 0; out[o + 3] = 1; o += 4
        System.arraycopy(sets.pps, 0, out, o, sets.pps.size)
        return out
    }
}
