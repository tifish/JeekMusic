package com.tinyfish.jeekmusic.data.cover

import coil3.decode.DataSource
import coil3.fetch.SourceFetchResult
import java.io.File
import java.io.FileNotFoundException
import kotlinx.coroutines.runBlocking
import okio.FileSystem
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class ArtworkCoilTest {

    @get:Rule
    val temp = TemporaryFolder()

    @Test
    fun artworkRequestParse_handlesTrackUrisAndVersions_andIgnoresNonArtworkUris() {
        val authority = "com.tinyfish.jeekmusic.debug.artwork"

        val small = ArtworkRequest.parse(
            scheme = "content",
            authority = authority,
            pathSegments = listOf("track", "42", "small"),
            queryVersion = 0,
            versions = emptyMap(),
            expectedAuthority = authority,
        )
        assertEquals(ArtworkRequest(42L, large = false, version = 0), small)

        val largeWithMapVersion = ArtworkRequest.parse(
            scheme = "content",
            authority = authority,
            pathSegments = listOf("track", "42", "large"),
            queryVersion = 1,
            versions = mapOf(42L to 3),
            expectedAuthority = authority,
        )
        assertEquals(ArtworkRequest(42L, large = true, version = 3), largeWithMapVersion)

        val largeWithHigherUriVersion = ArtworkRequest.parse(
            scheme = "content",
            authority = authority,
            pathSegments = listOf("track", "42", "large"),
            queryVersion = 5,
            versions = mapOf(42L to 2),
            expectedAuthority = authority,
        )
        assertEquals(ArtworkRequest(42L, large = true, version = 5), largeWithHigherUriVersion)

        // 文件夹自定义图片（file://）和其他 authority 不应被拦截
        assertNull(
            ArtworkRequest.parse(
                scheme = "file",
                authority = "",
                pathSegments = listOf("data", "folder-covers", "cover-1.jpg"),
                queryVersion = 0,
                versions = emptyMap(),
                expectedAuthority = authority,
            ),
        )
        assertNull(
            ArtworkRequest.parse(
                scheme = "content",
                authority = "other.authority",
                pathSegments = listOf("track", "42", "small"),
                queryVersion = 0,
                versions = emptyMap(),
                expectedAuthority = authority,
            ),
        )
    }

    @Test
    fun artworkRequestCacheKey_distinguishesTrackSizeAndVersion() {
        val kSmall0 = ArtworkRequest(10L, large = false, version = 0).cacheKey
        val kLarge0 = ArtworkRequest(10L, large = true, version = 0).cacheKey
        val kSmall1 = ArtworkRequest(10L, large = false, version = 1).cacheKey

        assertTrue(kSmall0 != kLarge0)
        assertTrue(kSmall0 != kSmall1)
        assertEquals("artwork:10:small:0", kSmall0)
        assertEquals("artwork:10:large:0", kLarge0)
        assertEquals("artwork:10:small:1", kSmall1)
    }

    @Test
    fun artworkFetcher_returnsDiskSourceWhenCoverExists_andThrowsWhenMissing() = runBlocking {
        val bytes = "jpeg-bytes".toByteArray()
        val file = File(temp.newFolder("coil"), "cover.jpg").apply { writeBytes(bytes) }
        var requestedId = -1L
        var requestedLarge = false

        val fetcher = ArtworkFetcher(ArtworkRequest(77L, large = true, version = 2), FileSystem.SYSTEM) { id, large ->
            requestedId = id
            requestedLarge = large
            file
        }

        val result = fetcher.fetch()
        assertEquals(77L, requestedId)
        assertTrue(requestedLarge)
        assertTrue(result is SourceFetchResult)
        val sourceResult = result as SourceFetchResult
        assertEquals(DataSource.DISK, sourceResult.dataSource)
        assertEquals("image/jpeg", sourceResult.mimeType)
        sourceResult.source.use { src ->
            assertArrayEquals(bytes, src.source().readByteArray())
        }

        val missingFetcher = ArtworkFetcher(ArtworkRequest(88L, large = false, version = 0), FileSystem.SYSTEM) { _, _ -> null }
        var threwNotFound = false
        try {
            missingFetcher.fetch()
        } catch (_: FileNotFoundException) {
            threwNotFound = true
        }
        assertTrue(threwNotFound)
    }
}
