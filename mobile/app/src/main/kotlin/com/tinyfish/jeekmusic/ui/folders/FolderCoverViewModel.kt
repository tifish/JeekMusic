package com.tinyfish.jeekmusic.ui.folders

import android.net.Uri
import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.cover.CoverStore
import com.tinyfish.jeekmusic.data.cover.FolderCoverStore
import com.tinyfish.jeekmusic.data.db.TrackDao
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.scanner.MediaStoreSource
import com.tinyfish.jeekmusic.playback.ArtworkVersions
import com.tinyfish.jeekmusic.ui.navigation.MessageBus
import com.tinyfish.jeekmusic.ui.navigation.UiMessage
import dagger.hilt.android.lifecycle.HiltViewModel
import java.io.IOException
import javax.inject.Inject
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.flowOn
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit

internal data class FolderCovers(
    val tracks: List<TrackEntity>,
    val choice: String?,
    val image: Uri?,
    val versions: Map<Long, Int>,
    val fallback: Uri?,
)

// 目录路径末尾有 /，按路径排序时父目录在子目录之前。先放手选歌曲，再按专辑去重。
internal fun folderCoverCandidates(songs: List<TrackEntity>, path: String, choice: String?): List<TrackEntity> {
    val ordered = songs.filter { it.relativePath.startsWith(path) }
        .sortedWith(compareBy<TrackEntity> { it.relativePath }
            .thenBy(String.CASE_INSENSITIVE_ORDER) { it.fileName }.thenBy { it.trackKey })
    val selected = ordered.find { it.trackKey == choice }
    return (listOfNotNull(selected) + ordered).distinctBy { it.albumKey ?: it.trackKey }
}

@HiltViewModel
internal class FolderCoverViewModel @Inject constructor(
    private val choices: FolderCoverStore,
    private val tracks: TrackDao,
    private val covers: CoverStore,
    private val messages: MessageBus,
) : ViewModel() {
    private val slots = Semaphore(4)

    // 只观察可见目录，不受标签筛选影响。封面更新时无需重新排序整个曲库。
    fun candidates(id: Long, path: String) = combine(
        tracks.observeUnder(id, MediaStoreSource.escapeLike(path)).distinctUntilChanged(),
        choices.observe(id, path),
    ) { all, choice ->
        FolderCovers(folderCoverCandidates(all, path, choice.value), choice.value, choice.image, emptyMap(), choice.fallback)
    }.combine(ArtworkVersions.versions) { options, versions ->
        options.copy(versions = if (versions.isEmpty()) emptyMap() else buildMap {
            for (track in options.tracks) versions[track.id]?.let { put(track.id, it) }
        })
    }.distinctUntilChanged().flowOn(Dispatchers.Default)

    suspend fun available(track: TrackEntity) = slots.withPermit {
        try {
            covers.hasCover(track)
        } catch (_: IOException) {
            false
        } catch (_: SecurityException) {
            false
        }
    }

    fun select(id: Long, path: String, track: TrackEntity? = null, image: Uri? = null) = viewModelScope.launch(Dispatchers.IO) {
        try {
            if (track != null && !available(track)) {
                messages.post(UiMessage(R.string.artist_cover_missing))
                return@launch
            }
            choices.select(id, path, track?.trackKey, image)
        } catch (e: CancellationException) {
            throw e
        } catch (e: Exception) {
            android.util.Log.w("FolderCover", "Cannot update folder cover", e)
            messages.post(UiMessage(R.string.folder_cover_failed))
        }
    }
}
