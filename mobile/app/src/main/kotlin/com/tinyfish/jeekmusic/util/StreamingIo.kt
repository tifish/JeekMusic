package com.tinyfish.jeekmusic.util

import android.util.AtomicFile
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileOutputStream
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.io.OutputStreamWriter
import java.security.DigestOutputStream
import java.security.MessageDigest

/**
 * 流式 I/O 与哈希校验工具：避免大文件整块 `readText()`/`readBytes()` 及重复内存拷贝。
 */
object StreamingIo {
    private const val BUFFER_SIZE = 8 * 1024

    /** 按上限流式读取字节数组；超过 [maxBytes] 时返回 null（或 [throwOnExceed] 为 true 时抛异常）。 */
    fun readBytesLimited(input: InputStream, maxBytes: Int, throwOnExceed: Boolean = false): ByteArray? {
        val out = ByteArrayOutputStream(minOf(maxBytes, BUFFER_SIZE))
        val buffer = ByteArray(BUFFER_SIZE)
        var total = 0
        while (true) {
            val read = input.read(buffer)
            if (read < 0) break
            total += read
            if (total > maxBytes) {
                if (throwOnExceed) throw IOException("Stream exceeds maximum allowed size ($maxBytes bytes)")
                return null
            }
            out.write(buffer, 0, read)
        }
        return out.toByteArray()
    }

    /** 按上限流式读取文件字节数组；空文件或超出 [maxBytes] 时返回 null。 */
    fun readFileBytesLimited(file: File, maxBytes: Int): ByteArray? {
        val length = file.length()
        if (length !in 1..maxBytes.toLong()) return null
        return file.inputStream().buffered(BUFFER_SIZE).use { readBytesLimited(it, maxBytes) }
    }

    /** 按上限流式读取 UTF-8 文本；避免先构造整块 ByteArray 再转 String 的双倍峰值。 */
    fun readUtf8Limited(input: InputStream, maxBytes: Int, throwOnExceed: Boolean = false): String? {
        val limited = LimitedInputStream(input, maxBytes.toLong())
        return try {
            limited.bufferedReader(Charsets.UTF_8).use { reader ->
                val sb = StringBuilder()
                val buf = CharArray(BUFFER_SIZE)
                while (true) {
                    val n = reader.read(buf)
                    if (n < 0) break
                    sb.append(buf, 0, n)
                }
                sb.toString()
            }
        } catch (e: StreamLimitExceededException) {
            if (throwOnExceed) throw IOException("UTF-8 stream exceeds maximum allowed size ($maxBytes bytes)", e)
            null
        }
    }

    /** 按上限流式读取本地 UTF-8 文件；超出上限时返回 null。 */
    fun readFileUtf8Limited(file: File, maxBytes: Int): String? {
        if (file.length() > maxBytes.toLong()) return null
        return file.inputStream().use { readUtf8Limited(it, maxBytes) }
    }

    /** 流式写入字节到文件，避免大块非缓冲写。 */
    fun writeFileBytes(file: File, bytes: ByteArray) {
        FileOutputStream(file).buffered(BUFFER_SIZE).use { it.write(bytes) }
    }

    /** 流式计算输入流 SHA-256 原始摘要与字节数。 */
    fun sha256AndLength(input: InputStream): Pair<ByteArray, Long> {
        val digest = MessageDigest.getInstance("SHA-256")
        val buffer = ByteArray(BUFFER_SIZE)
        var total = 0L
        while (true) {
            val read = input.read(buffer)
            if (read < 0) break
            digest.update(buffer, 0, read)
            total += read
        }
        return digest.digest() to total
    }

    /** 流式计算文件 SHA-256 十六进制小写字符串。 */
    fun sha256Hex(file: File): String =
        file.inputStream().use { sha256AndLength(it).first }.joinToString("") { "%02x".format(it) }

    /** 流式校验文件长度与 SHA-256 是否与预期一致，不将文件内容整块读入内存。 */
    fun verifyFileDigest(file: File, expectedLength: Long, expectedSha256: ByteArray): Boolean {
        if (!file.isFile || file.length() != expectedLength) return false
        val (actualDigest, actualLength) = file.inputStream().use(::sha256AndLength)
        return actualLength == expectedLength && actualDigest.contentEquals(expectedSha256)
    }

    private class StreamLimitExceededException : IOException()

    private class LimitedInputStream(
        private val delegate: InputStream,
        private val maxBytes: Long,
    ) : InputStream() {
        private var seen = 0L

        override fun read(): Int {
            val b = delegate.read()
            if (b >= 0) {
                seen++
                if (seen > maxBytes) throw StreamLimitExceededException()
            }
            return b
        }

        override fun read(b: ByteArray, off: Int, len: Int): Int {
            val n = delegate.read(b, off, len)
            if (n > 0) {
                seen += n
                if (seen > maxBytes) throw StreamLimitExceededException()
            }
            return n
        }

        override fun close() = delegate.close()
    }
}

/**
 * 基于 [AtomicFile] 的流式提交与流式哈希校验工具：
 * 写入时边写边算 SHA-256 与字节长度，`finishWrite` 后再流式比对磁盘文件摘要，
 * 消除 `bytes` 与 `baseFile.readBytes()` 双份整文件驻留内存。
 */
object AtomicFileCommit {
    fun readUtf8(target: AtomicFile): String =
        target.openRead().bufferedReader(Charsets.UTF_8).use { it.readText() }

    fun writeUtf8AndVerify(target: AtomicFile, content: CharSequence, errorMessage: String) {
        val stream = target.startWrite()
        try {
            val digest = MessageDigest.getInstance("SHA-256")
            val counter = CountingOutputStream(DigestOutputStream(stream, digest))
            val writer = OutputStreamWriter(counter, Charsets.UTF_8)
            writer.append(content)
            writer.flush()
            stream.fd.sync()
            target.finishWrite(stream)
            val expectedLength = counter.count
            val expectedDigest = digest.digest()
            if (File(target.baseFile.path + ".new").exists() ||
                !StreamingIo.verifyFileDigest(target.baseFile, expectedLength, expectedDigest)
            ) {
                throw IOException(errorMessage)
            }
        } catch (e: Exception) {
            runCatching { target.failWrite(stream) }.onFailure { e.addSuppressed(it) }
            throw e
        }
    }

    private class CountingOutputStream(private val delegate: OutputStream) : OutputStream() {
        var count: Long = 0L
            private set

        override fun write(b: Int) {
            delegate.write(b)
            count++
        }

        override fun write(b: ByteArray, off: Int, len: Int) {
            delegate.write(b, off, len)
            count += len
        }

        override fun flush() = delegate.flush()
    }
}
