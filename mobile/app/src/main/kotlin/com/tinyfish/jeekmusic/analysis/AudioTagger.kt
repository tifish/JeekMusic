package com.tinyfish.jeekmusic.analysis

import ai.onnxruntime.OnnxTensor
import ai.onnxruntime.OrtEnvironment
import ai.onnxruntime.OrtSession
import android.content.Context
import dagger.hilt.android.qualifiers.ApplicationContext
import java.io.File
import java.nio.ByteBuffer
import java.nio.FloatBuffer
import java.nio.LongBuffer
import javax.inject.Inject
import javax.inject.Singleton

/**
 * 与桌面端同一份 CLAP2-XXS QInt8 音频塔 ONNX（Apache 2.0，约 9.8MB）。
 * 完全在本地运行，放在 assets 里，首次分析时按需加载，分析完释放。
 */
@Singleton
class AudioTagger @Inject constructor(
    @param:ApplicationContext private val context: Context,
) {
    private var session: OrtSession? = null
    /** 跨 10 秒切片复用的堆外缓冲区，避免逐片重复 allocateDirect。 */
    private var validBuffer: ByteBuffer? = null

    @Synchronized
    fun analyze(pcm: FloatArray, sampleRate: Int = SAMPLE_RATE, checkCancelled: () -> Unit = {}): ModelScores? {
        val input = if (sampleRate == SAMPLE_RATE) pcm else PcmContract.resample(pcm, sampleRate, SAMPLE_RATE)
        return analyzeWindows(input, checkCancelled).first
    }

    /**
     * 32kHz 单声道 PCM → 按最多 10 秒切片提取 224 维音频嵌入，返回平均得分与逐段得分。
     */
    @Synchronized
    fun analyzeWindows(pcm: FloatArray, checkCancelled: () -> Unit = {}): Pair<ModelScores?, List<ModelScores>> {
        if (pcm.size < Clap2Model.MIN_SAMPLES) return null to emptyList()
        val chunks = mutableListOf<Pair<Int, Int>>()
        var offset = 0
        while (offset < pcm.size) {
            val len = minOf(Clap2Model.MAX_SAMPLES, pcm.size - offset)
            if (chunks.isNotEmpty() && len < Clap2Model.SAMPLE_RATE / 2) break
            chunks += offset to len
            offset += Clap2Model.MAX_SAMPLES
        }
        val env = OrtEnvironment.getEnvironment()
        val ort = session ?: createSession(env).also { session = it }
        val windows = ArrayList<ModelScores>(chunks.size)
        val sum = DoubleArray(Clap2Model.EMBEDDING_DIM)
        val validBytes = validBuffer ?: ByteBuffer.allocateDirect(Clap2Model.MAX_PATCHES).also { validBuffer = it }

        for ((start, len) in chunks) {
            checkCancelled()
            val patch = Clap2Model.extractPatches(pcm, start, len)
            validBytes.clear()
            for (b in patch.patchValid) validBytes.put(if (b) 1.toByte() else 0.toByte())
            validBytes.flip()
            OnnxTensor.createTensor(env, FloatBuffer.wrap(patch.patches), PATCHES_SHAPE).use { tPatches ->
                OnnxTensor.createTensor(env, LongBuffer.wrap(patch.patchCoord), COORD_SHAPE).use { tCoord ->
                    OnnxTensor.createTensor(env, validBytes, VALID_SHAPE, ai.onnxruntime.OnnxJavaType.BOOL).use { tValid ->
                        ort.run(mapOf("patches" to tPatches, "patch_coord" to tCoord, "patch_valid" to tValid)).use { result ->
                            @Suppress("UNCHECKED_CAST")
                            val raw = result[0].value as Array<FloatArray>
                            val emb = raw[0]
                            check(emb.size == Clap2Model.EMBEDDING_DIM) { "CLAP2 embedding dim mismatch: ${emb.size}" }
                            check(emb.all { it.isFinite() }) { "Non-finite CLAP2 output" }
                            windows += Clap2Model.score(emb)
                            for (i in sum.indices) sum[i] += emb[i].toDouble()
                        }
                    }
                }
            }
        }
        val meanEmb = FloatArray(Clap2Model.EMBEDDING_DIM) { (sum[it] / chunks.size).toFloat() }
        return Clap2Model.score(meanEmb) to windows
    }

    /** 释放模型内存；分析任务结束时调用。 */
    @Synchronized
    fun close() {
        session?.close()
        session = null
        validBuffer = null
    }

    private fun createSession(env: OrtEnvironment): OrtSession {
        val modelFile = ensureModelFile()
        val opts = OrtSession.SessionOptions().apply {
            setIntraOpNumThreads(2)
            setInterOpNumThreads(1)
        }
        return opts.use { env.createSession(modelFile.absolutePath, it) }
    }

    private fun ensureModelFile(): File {
        val dir = File(context.noBackupFilesDir, "models").apply { mkdirs() }
        val target = File(dir, Clap2Model.MODEL_FILE_NAME)
        val expected = context.assets.openFd(Clap2Model.MODEL_FILE_NAME).use { it.declaredLength }
        if (target.isFile && target.length() == expected) return target
        val tmp = File(dir, "${Clap2Model.MODEL_FILE_NAME}.tmp")
        context.assets.open(Clap2Model.MODEL_FILE_NAME).use { input ->
            tmp.outputStream().use { output -> input.copyTo(output) }
        }
        if (!tmp.renameTo(target)) {
            tmp.copyTo(target, overwrite = true)
            tmp.delete()
        }
        return target
    }

    companion object {
        const val SAMPLE_RATE = Clap2Model.SAMPLE_RATE
        private val PATCHES_SHAPE = longArrayOf(1L, Clap2Model.MAX_PATCHES.toLong(), Clap2Model.PATCH_DIM.toLong())
        private val COORD_SHAPE = longArrayOf(1L, Clap2Model.MAX_PATCHES.toLong(), 2L)
        private val VALID_SHAPE = longArrayOf(1L, Clap2Model.MAX_PATCHES.toLong())
    }
}
