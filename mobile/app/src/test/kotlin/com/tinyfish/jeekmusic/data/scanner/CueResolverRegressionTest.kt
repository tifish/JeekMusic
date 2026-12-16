package com.tinyfish.jeekmusic.data.scanner

import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.library.DocumentTree
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File
import java.nio.charset.Charset

class CueResolverRegressionTest {

    @get:Rule
    val temp = TemporaryFolder()

    private val accardoCueUtf8Bom: ByteArray = (
        "\uFEFFREM DISCID B7105C0C\r\n" +
            "PERFORMER \"Accardo\"\r\n" +
            "TITLE \"Diabolus in Musica\"\r\n" +
            "FILE \"Accardo - Diabolus in Musica.flac\" WAVE\r\n" +
            "  TRACK 01 AUDIO\r\n" +
            "    TITLE \"La Risata del Diavolo\"\r\n" +
            "    INDEX 00 00:00:00\r\n" +
            "    INDEX 01 00:00:32\r\n" +
            "  TRACK 02 AUDIO\r\n" +
            "    TITLE \"La campanella\"\r\n" +
            "    INDEX 01 00:34:32\r\n" +
            "  TRACK 03 AUDIO\r\n" +
            "    TITLE \"Capriccio per violino solo n.5\"\r\n" +
            "    INDEX 00 00:34:32\r\n" +
            "    INDEX 01 09:36:32\r\n"
        ).toByteArray(Charsets.UTF_8)

    private fun folder(relativePath: String = "Music/", treeDocId: String = "primary:Music") = LibraryFolderEntity(
        id = 1L,
        treeUri = "content://com.android.externalstorage.documents/tree/primary%3AMusic",
        treeDocumentId = treeDocId,
        volumeName = "external_primary",
        relativePath = relativePath,
        displayName = "Music",
        addedAt = 1L,
    )

    private fun audio(
        relativePath: String = "Music/Accardo - Diabolus in Musica 1977/",
        fileName: String = "Accardo - Diabolus in Musica.flac",
        durationMs: Long = 0L,
        size: Long = 334_579_648L,
    ) = MediaStoreAudio(
        mediaStoreId = 42L,
        volumeName = "external_primary",
        relativePath = relativePath,
        fileName = fileName,
        dateModified = 1_700_000_000L,
        size = size,
        durationMs = durationMs,
        mimeType = "audio/flac",
        bitrate = null,
    )

    @Test
    fun mediaStoreZeroDuration_fallsBackToTagDurationAndResolvesAccardoCue() {
        val f = folder()
        val a = audio(durationMs = 0L)
        val cueDocId = "primary:Music/Accardo - Diabolus in Musica 1977/Accardo - Diabolus in Musica.cue"
        val resolver = CueResolver(
            listDirectory = { _, _ ->
                DocumentTree.ListResult.Ok(
                    listOf(
                        DocumentTree.Child(cueDocId, "Accardo - Diabolus in Musica.cue", isDirectory = false),
                        DocumentTree.Child("primary:Music/Accardo - Diabolus in Musica 1977/Accardo - Diabolus in Musica.flac", a.fileName, isDirectory = false),
                    ),
                )
            },
            readDocument = { _, id -> if (id == cueDocId) accardoCueUtf8Bom else null },
            readDocumentLimited = { _, id, _ -> if (id == cueDocId) accardoCueUtf8Bom else null },
        )

        // 预筛阶段（recheckCue）durationMs=0 必须入列
        assertTrue(resolver.isCandidate(a))
        // 读到 TagLib 时长后仍应判定为候选
        assertTrue(resolver.isCandidate(a, fallbackDurationMs = 4_188_426L))
        // 普通短单曲不误判为整轨候选
        assertFalse(resolver.isCandidate(a.copy(size = 5_000_000L), fallbackDurationMs = 180_000L))

        val resolved = resolver.resolve(f, a, embeddedCue = null, directoryCache = mutableMapOf(), tagsDurationMs = 4_188_426L)
        assertNotNull(resolved)
        assertEquals("Diabolus in Musica", resolved!!.sheet.title)
        assertEquals(3, resolved.file.tracks.size)
        assertEquals(426L, resolved.file.tracks[0].startMs)
        assertEquals(34_426L, resolved.file.tracks[1].startMs)
        assertEquals(576_426L, resolved.file.tracks[2].startMs)
    }

    @Test
    fun zeroDurationLargeImage_withoutTagsDurationStillChecksExternalCue() {
        val f = folder()
        val large = audio(durationMs = 0L, size = 300_000_000L)
        val small = audio(durationMs = 0L, size = 5_000_000L)
        val cueDocId = "primary:Music/Accardo - Diabolus in Musica 1977/Accardo - Diabolus in Musica.cue"
        val resolver = CueResolver(
            listDirectory = { _, _ ->
                DocumentTree.ListResult.Ok(listOf(DocumentTree.Child(cueDocId, "Accardo - Diabolus in Musica.cue", isDirectory = false)))
            },
            readDocument = { _, id -> if (id == cueDocId) accardoCueUtf8Bom else null },
            readDocumentLimited = { _, id, _ -> if (id == cueDocId) accardoCueUtf8Bom else null },
        )

        assertNotNull(resolver.resolve(f, large, embeddedCue = null, directoryCache = mutableMapOf(), tagsDurationMs = null))
        assertNull(resolver.resolve(f, small, embeddedCue = null, directoryCache = mutableMapOf(), tagsDurationMs = null))
    }

    @Test
    fun documentTree_caseInsensitiveFolderPrefixAndFilesystemFallback() {
        val volumeRoot = temp.newFolder("storage-emulated-0")
        val albumDir = File(volumeRoot, "Music/Accardo - Diabolus in Musica 1977").apply { mkdirs() }
        val cueFile = File(albumDir, "Accardo - Diabolus in Musica.cue").apply { writeBytes(accardoCueUtf8Bom) }
        File(albumDir, "Accardo - Diabolus in Musica.flac").writeBytes(byteArrayOf(0x66, 0x4C, 0x61, 0x43))

        // 用户授权目录为小写 "music/"，而 MediaStore 返回 "Music/Accardo - ..."
        val lowerFolder = folder(relativePath = "music/", treeDocId = "primary:music")
        val docId = DocumentTree.directoryDocumentId(lowerFolder, "Music/Accardo - Diabolus in Musica 1977/")
        assertEquals("primary:music/Accardo - Diabolus in Musica 1977", docId)

        val listed = DocumentTree.listFromDirectory(volumeRoot, lowerFolder, "music/Accardo - Diabolus in Musica 1977/")
        assertTrue(listed is DocumentTree.ListResult.Ok)
        val children = (listed as DocumentTree.ListResult.Ok).children
        assertTrue(children.any { it.name == cueFile.name && !it.isDirectory })

        val read = DocumentTree.readFromDirectory(volumeRoot, "music/Accardo - Diabolus in Musica 1977/Accardo - Diabolus in Musica.cue", maxBytes = 2_000_000)
        assertTrue(read is DocumentTree.ReadResult.Ok)
        assertEquals(accardoCueUtf8Bom.size, (read as DocumentTree.ReadResult.Ok).bytes.size)
    }

    @Test
    fun explicitCueBinding_supportsCaseInsensitivePrefixAndCue5ExtensionMismatch() {
        val f = folder(relativePath = "music/", treeDocId = "primary:music")
        val a = audio(relativePath = "Music/Album/", fileName = "Concert.flac", durationMs = 0L)
        val cueWavDecl = (
            "TITLE \"Concert\"\n" +
                "FILE \"Concert.wav\" WAVE\n" +
                "  TRACK 01 AUDIO\n" +
                "    TITLE \"Part I\"\n" +
                "    INDEX 01 00:00:00\n" +
                "  TRACK 02 AUDIO\n" +
                "    TITLE \"Part II\"\n" +
                "    INDEX 01 05:00:00\n"
            ).toByteArray(Charsets.UTF_8)

        val resolver = CueResolver(
            listDirectory = { _, _ -> DocumentTree.ListResult.NotFound },
            readDocument = { _, _ -> null },
            readDocumentLimited = { _, id, _ ->
                if (id == "primary:music/Album/Concert.cue") cueWavDecl else null
            },
        )

        val resolved = resolver.resolve(
            folder = f,
            audio = a,
            embeddedCue = null,
            directoryCache = mutableMapOf(),
            explicitCuePaths = listOf("Music/Album/Concert.cue"),
            tagsDurationMs = 600_000L,
        )
        assertNotNull(resolved)
        assertEquals(2, resolved!!.file.tracks.size)
        assertEquals("Part II", resolved.file.tracks[1].title)
    }

    @Test
    fun charsetDetectorStrict_supportsBomGbkBig5ShiftJisAndRejectsBinary() {
        assertEquals("FILE \"a.flac\" WAVE", CharsetDetector.decodeStrictOrNull("\uFEFFFILE \"a.flac\" WAVE".toByteArray(Charsets.UTF_8)))
        assertEquals("周杰伦", CharsetDetector.decodeStrictOrNull("周杰伦".toByteArray(Charset.forName("GBK"))))
        assertEquals("日本語タイトル", CharsetDetector.decodeStrictOrNull("日本語タイトル".toByteArray(Charset.forName("Shift_JIS"))))
        val utf16Le = byteArrayOf(0xFF.toByte(), 0xFE.toByte()) + "TITLE \"Accardo\"".toByteArray(Charsets.UTF_16LE)
        assertEquals("TITLE \"Accardo\"", CharsetDetector.decodeStrictOrNull(utf16Le))
        assertNull(CharsetDetector.decodeStrictOrNull(byteArrayOf(0x46, 0x49, 0x00, 0x4C, 0x45)))
    }
}
