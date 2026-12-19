package com.tinyfish.jeekmusic.data.scanner

import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.library.DocumentTree
import com.tinyfish.jeekmusic.data.settings.ScanConfig
import com.tinyfish.jeekmusic.playback.NativeFfmpegAudio
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File
import java.nio.charset.Charset

class FormatSupportTest {

    @get:Rule
    val temp = TemporaryFolder()

    private fun folder(relativePath: String = "Music/", treeDocId: String = "primary:Music") = LibraryFolderEntity(
        id = 1L,
        treeUri = "content://com.android.externalstorage.documents/tree/primary%3AMusic",
        treeDocumentId = treeDocId,
        volumeName = "external_primary",
        relativePath = relativePath,
        displayName = "Music",
        addedAt = 1L,
    )

    @Test
    fun supportedFormatsAlignsWithDesktopAndRoutesFfmpegFormats() {
        val allSupported = listOf(
            "a.mp3", "a.flac", "a.m4a", "a.mp4", "a.aac", "a.ogg", "a.oga", "a.opus", "a.wav",
            "a.aif", "a.aiff", "a.ape", "a.wma", "a.tak", "a.wv", "a.mpc", "a.mka", "a.amr",
        )
        for (name in allSupported) {
            assertTrue("Expected supported: $name", SupportedFormats.isSupported(name))
            assertTrue("Expected uppercase supported: ${name.uppercase()}", SupportedFormats.isSupported(name.uppercase()))
        }
        assertFalse(SupportedFormats.isSupported("notes.txt"))
        assertFalse(SupportedFormats.isSupported("cover.jpg"))

        val ffmpegFormats = listOf("a.ape", "a.wv", "a.tak", "a.wma", "a.aif", "a.aiff", "a.mpc")
        for (name in ffmpegFormats) {
            assertTrue("Expected FFmpeg routing for $name", SupportedFormats.requiresFfmpeg(name))
        }
        assertTrue(SupportedFormats.requiresFfmpeg("lossless.m4a", "audio/alac"))
        assertFalse(SupportedFormats.requiresFfmpeg("song.mp3", "audio/mpeg"))
        assertFalse(SupportedFormats.requiresFfmpeg("song.flac", "audio/flac"))
        assertFalse(SupportedFormats.requiresFfmpeg("song.m4a", "audio/mp4"))
    }

    @Test
    fun documentTreeFilesystemScanDiscoversNonMediaStoreFormatsDeduplicatesAndHandlesUpdates() {
        val volumeRoot = temp.newFolder("storage-emulated-0")
        val albumDir = File(volumeRoot, "Music/Lossless").apply { mkdirs() }
        val hiddenDir = File(volumeRoot, "Music/.jeekmusic").apply { mkdirs() }

        File(albumDir, "01.ape").writeBytes("MAC ".toByteArray())
        File(albumDir, "02.wv").writeBytes("wvpk".toByteArray())
        File(albumDir, "03.tak").writeBytes("tBaK".toByteArray())
        File(albumDir, "04.wma").writeBytes(byteArrayOf(0x30, 0x26, 0xb2.toByte(), 0x75))
        File(albumDir, "05.aiff").writeBytes("FORM0000AIFF".toByteArray())
        File(albumDir, "06.mpc").writeBytes("MPCK".toByteArray())
        File(albumDir, "already_indexed.flac").writeBytes("fLaC".toByteArray())
        File(albumDir, "album.cue").writeText("TITLE \"Test\"")
        File(hiddenDir, "hidden.ape").writeBytes("MAC ".toByteArray())

        val f = folder()
        val knownLower = setOf("external_primary:music/lossless/already_indexed.flac")
        val discovered = DocumentTree.scanAudioFilesFromDirectory(volumeRoot, f, knownLower)
        val names = discovered.map { it.fileName }.sorted()

        assertEquals(listOf("01.ape", "02.wv", "03.tak", "04.wma", "05.aiff", "06.mpc"), names)
        assertTrue(discovered.all { it.mediaStoreId == 0L })
        assertTrue(discovered.all { it.relativePath == "Music/Lossless/" })

        // 定点刷新 onlyFiles 仅返回目标文件
        val single = DocumentTree.scanAudioFilesFromDirectory(
            volumeRoot,
            f,
            knownLower,
            onlyFiles = setOf("external_primary:Music/Lossless/03.tak"),
        )
        assertEquals(listOf("03.tak"), single.map { it.fileName })

        // 删除文件后再次扫描不再包含已删除项
        assertTrue(File(albumDir, "03.tak").delete())
        val afterDelete = DocumentTree.scanAudioFilesFromDirectory(volumeRoot, f, knownLower)
        assertFalse(afterDelete.any { it.fileName == "03.tak" })
    }

    @Test
    fun cueResolverSupportsExtendedAudioImageFormats() {
        val f = folder()
        val cueBytes = (
            "PERFORMER \"Accardo\"\n" +
                "TITLE \"Concert\"\n" +
                "FILE \"Concert.wav\" WAVE\n" +
                "  TRACK 01 AUDIO\n" +
                "    TITLE \"Mov 1\"\n" +
                "    INDEX 01 00:00:00\n" +
                "  TRACK 02 AUDIO\n" +
                "    TITLE \"Mov 2\"\n" +
                "    INDEX 01 05:12:00\n"
            ).toByteArray(Charsets.UTF_8)

        val cueDocId = "primary:Music/Album/Concert.cue"
        for (ext in listOf("ape", "wv", "tak", "wma", "aiff", "mpc", "mp3", "m4a", "ogg", "opus")) {
            val fileName = "Concert.$ext"
            val audio = MediaStoreAudio(
                mediaStoreId = 0L,
                volumeName = "external_primary",
                relativePath = "Music/Album/",
                fileName = fileName,
                dateModified = 1_700_000_000L,
                size = 50_000_000L,
                durationMs = 0L,
                mimeType = SupportedFormats.mimeTypeFor(fileName),
                bitrate = null,
            )
            val resolver = CueResolver(
                listDirectory = { _, _ ->
                    DocumentTree.ListResult.Ok(
                        listOf(
                            DocumentTree.Child(cueDocId, "Concert.cue", isDirectory = false),
                            DocumentTree.Child("primary:Music/Album/$fileName", fileName, isDirectory = false),
                        ),
                    )
                },
                readDocument = { _, id -> if (id == cueDocId) cueBytes else null },
                readDocumentLimited = { _, id, _ -> if (id == cueDocId) cueBytes else null },
            )
            assertTrue("Expected CUE candidate for .$ext", resolver.isCandidate(audio, fallbackDurationMs = 600_000L))
            val resolved = resolver.resolve(f, audio, embeddedCue = null, directoryCache = mutableMapOf(), tagsDurationMs = 600_000L)
            assertNotNull("Expected resolved CUE for .$ext", resolved)
            assertEquals(2, resolved!!.file.tracks.size)
            assertEquals("Mov 2", resolved.file.tracks[1].title)
        }
    }

    @Test
    fun tagReaderMergesFfmpegMetadataFallbackAndPreservesGbkAndAlac() {
        // 模拟 .tak：TagLib 返回 null，完全由 FFmpeg 探针提供时长、采样率、标签、内嵌 CUE 与 GBK 乱码修复
        val gbkTitle = String("夜曲".toByteArray(Charset.forName("GBK")), Charsets.ISO_8859_1)
        val raw = arrayOf(
            "245000", "912", "44100", "2", "tak",
            "title", gbkTitle,
            "artist", "Jay Chou",
            "album", "November's Chopin",
            "album_artist", "Jay Chou",
            "track", "1/12",
            "disc", "1/1",
            "date", "2005-11-01",
            "genre", "Pop",
            "lyrics", "[00:01.00]test lyric",
            "cuesheet", "TITLE \"Album\"\nFILE \"a.tak\" WAVE\n  TRACK 01 AUDIO\n    INDEX 01 00:00:00\n",
        )
        val probed = NativeFfmpegAudio.parseProbedMetadata(raw)
        assertNotNull(probed)

        val merged = TagReader.mergeTags(primary = null, probed = probed, legacyCharset = Charset.forName("GBK"))
        assertNotNull(merged)
        assertEquals("夜曲", merged!!.title)
        assertEquals(listOf("Jay Chou"), merged.artists)
        assertEquals("November's Chopin", merged.album)
        assertEquals(1, merged.trackNo)
        assertEquals(1, merged.discNo)
        assertEquals(2005, merged.year)
        assertEquals(245_000L, merged.durationMs)
        assertEquals(912, merged.bitrate)
        assertEquals(44_100, merged.sampleRate)
        assertEquals("tak", merged.codec)
        assertTrue(merged.hasLyrics)
        assertNotNull(merged.cueSheet)

        // 模拟 .m4a ALAC：TrackFactory 标记 mimeType = "audio/alac" 供播放路由零 I/O 识别
        val alacProbed = NativeFfmpegAudio.parseProbedMetadata(arrayOf("180000", "980", "44100", "2", "alac"))
        val alacTags = TagReader.mergeTags(
            primary = TrackTags(
                title = "Lossless Track",
                artists = listOf("Artist"),
                album = "Album",
                albumArtist = null,
                trackNo = 1,
                discNo = null,
                year = 2024,
                genre = null,
                hasLyrics = false,
                cueSheet = null,
                durationMs = 180_000L,
                bitrate = 980,
                sampleRate = 44_100,
            ),
            probed = alacProbed,
        )
        val audio = MediaStoreAudio(
            mediaStoreId = 99L,
            volumeName = "external_primary",
            relativePath = "Music/",
            fileName = "lossless.m4a",
            dateModified = 1_700_000_000L,
            size = 20_000_000L,
            durationMs = 180_000L,
            mimeType = "audio/mp4",
            bitrate = 980_000,
        )
        val built = TrackFactory(ScanConfig()).build(audio, folderId = 1L, tags = alacTags)
        assertEquals("audio/alac", built.entity.mimeType)
        assertTrue(SupportedFormats.requiresFfmpeg(built.entity.fileName, built.entity.mimeType))
    }
}
