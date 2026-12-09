package com.tinyfish.jeekmusic.analysis

/** v5 half-open source intervals and deterministic resampling, shared with desktop PcmMath. */
object PcmContract {
    fun windows(start: Long, duration: Long): List<LongRange> {
        if (duration <= 0) return emptyList()
        if (duration < 40_000) return listOf(start until start + duration)
        val result = mutableListOf<LongRange>()
        for (p in listOf(.3, .5, .7)) {
            var from = minOf(start + (duration * p).toLong(), start + duration - 10_000)
            result.lastOrNull()?.let { from = maxOf(from, it.last + 1) }
            if (from + 10_000 <= start + duration) result += from until from + 10_000
        }
        return result
    }
    fun additional(start: Long, duration: Long, used: List<LongRange>): List<LongRange> {
        if (duration < 40_000) return emptyList()
        val trackEnd = start + duration
        val result = mutableListOf<LongRange>()
        fun tryAdd(from: Long): Boolean {
            val end = from + 10_000
            if (from < start || end > trackEnd) return false
            if ((used + result).any { from <= it.last && end > it.first }) return false
            result += from until end
            return true
        }
        // Extend each initial body window (30%/50%/70%) by +10s to form 3x20s body coverage,
        // avoiding intro (10%) and outro (85%) dilution.
        for (w in used) {
            if (!tryAdd(w.last + 1)) tryAdd(w.first - 10_000)
            if (result.size == 3) break
        }
        return result
    }
    fun resample(input: FloatArray, source: Int, target: Int): FloatArray {
        require(source > 0 && target > 0)
        if (source == target) return input
        val ratio = source.toDouble() / target
        return FloatArray((input.size / ratio).toInt()) { i ->
            val position = i * ratio
            val from = position.toInt()
            if (source < target) {
                (input[from] + (input[minOf(from + 1, input.lastIndex)] - input[from]) * (position - from)).toFloat()
            } else {
                val to = minOf(input.size, ((i + 1) * ratio).toInt().coerceAtLeast(from + 1))
                var sum = 0f
                for (j in from until to) sum += input[j]
                sum / (to - from)
            }
        }
    }
    fun sample(value: Float) = if (value.isFinite()) value.coerceIn(-1f, 1f) else 0f
}
