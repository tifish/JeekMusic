package com.tinyfish.jeekmusic.data.cover

import android.net.Uri
import coil3.ImageLoader
import coil3.decode.DataSource
import coil3.decode.ImageSource
import coil3.fetch.FetchResult
import coil3.fetch.Fetcher
import coil3.fetch.SourceFetchResult
import coil3.key.Keyer
import coil3.request.Options
import com.tinyfish.jeekmusic.playback.MediaItemMapper
import java.io.File
import java.io.FileNotFoundException
import okio.FileSystem
import okio.Path.Companion.toOkioPath

/**
 * App 内封面加载请求模型：配合 [ArtworkKeyer] 和 [ArtworkFetcher] 直接挂起调用 [CoverStore]，
 * 绕过 [com.tinyfish.jeekmusic.playback.ArtworkProvider] 的同步 `runBlocking` IPC。
 */
data class ArtworkRequest(
    val trackId: Long,
    val large: Boolean,
    val version: Int = 0,
) {
    val cacheKey: String
        get() = "artwork:$trackId:${if (large) "large" else "small"}:$version"

    companion object {
        fun fromUri(uri: Uri, versions: Map<Long, Int>): ArtworkRequest? = parse(
            scheme = uri.scheme,
            authority = uri.authority,
            pathSegments = uri.pathSegments,
            queryVersion = uri.getQueryParameter("v")?.toIntOrNull() ?: 0,
            versions = versions,
        )

        internal fun parse(
            scheme: String?,
            authority: String?,
            pathSegments: List<String>,
            queryVersion: Int,
            versions: Map<Long, Int>,
            expectedAuthority: String = MediaItemMapper.ARTWORK_AUTHORITY,
        ): ArtworkRequest? {
            if (scheme != "content" || authority != expectedAuthority) return null
            if (pathSegments.getOrNull(0) != "track") return null
            val trackId = pathSegments.getOrNull(1)?.toLongOrNull() ?: return null
            val large = pathSegments.getOrNull(2) == "large"
            val mapVersion = versions[trackId] ?: 0
            return ArtworkRequest(trackId, large, maxOf(queryVersion, mapVersion))
        }
    }
}

class ArtworkKeyer : Keyer<ArtworkRequest> {
    override fun key(data: ArtworkRequest, options: Options): String = data.cacheKey
}

class ArtworkFetcher internal constructor(
    private val request: ArtworkRequest,
    private val fileSystem: FileSystem,
    private val loadCover: suspend (trackId: Long, large: Boolean) -> File?,
) : Fetcher {
    constructor(
        request: ArtworkRequest,
        options: Options,
        loadCover: suspend (trackId: Long, large: Boolean) -> File?,
    ) : this(request, options.fileSystem, loadCover)

    override suspend fun fetch(): FetchResult {
        val file = loadCover(request.trackId, request.large)
            ?: throw FileNotFoundException("no artwork for track=${request.trackId}")
        return SourceFetchResult(
            source = ImageSource(
                file = file.toOkioPath(),
                fileSystem = fileSystem,
            ),
            mimeType = "image/jpeg",
            dataSource = DataSource.DISK,
        )
    }

    class Factory(
        private val coverStoreProvider: () -> CoverStore,
    ) : Fetcher.Factory<ArtworkRequest> {
        override fun create(
            data: ArtworkRequest,
            options: Options,
            imageLoader: ImageLoader,
        ): Fetcher = ArtworkFetcher(data, options) { trackId, large ->
            coverStoreProvider().cachedFileById(trackId, large)
        }
    }
}
