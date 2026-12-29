package com.tinyfish.jeekmusic.util

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.ByteArrayInputStream
import java.io.File
import java.io.IOException

class StreamingIoTest {

    @get:Rule
    val temp = TemporaryFolder()

    @Test
    fun readUtf8Limited_streamsWithinLimitAndRejectsOversized() {
        val text = "你好 JeekMusic ".repeat(200)
        val bytes = text.toByteArray(Charsets.UTF_8)

        assertEquals(text, StreamingIo.readUtf8Limited(ByteArrayInputStream(bytes), bytes.size))
        assertNull(StreamingIo.readUtf8Limited(ByteArrayInputStream(bytes), bytes.size - 1))

        var threw = false
        try {
            StreamingIo.readUtf8Limited(ByteArrayInputStream(bytes), bytes.size - 1, throwOnExceed = true)
        } catch (_: IOException) {
            threw = true
        }
        assertTrue(threw)
    }

    @Test
    fun readAndWriteFileBytes_andVerifyDigest() {
        val file = File(temp.root, "sample.bin")
        val payload = ByteArray(20_000) { (it * 31).toByte() }
        StreamingIo.writeFileBytes(file, payload)

        assertArrayEquals(payload, StreamingIo.readFileBytesLimited(file, 20_000))
        assertNull(StreamingIo.readFileBytesLimited(file, 19_999))

        val (digest, len) = StreamingIo.sha256AndLength(ByteArrayInputStream(payload))
        assertEquals(payload.size.toLong(), len)
        assertTrue(StreamingIo.verifyFileDigest(file, len, digest))
        assertEquals(digest.joinToString("") { "%02x".format(it) }, StreamingIo.sha256Hex(file))

        val wrong = digest.copyOf().apply { this[0] = (this[0].toInt() xor 0xFF).toByte() }
        assertFalse(StreamingIo.verifyFileDigest(file, len, wrong))
        assertFalse(StreamingIo.verifyFileDigest(file, len + 1, digest))
    }
}
