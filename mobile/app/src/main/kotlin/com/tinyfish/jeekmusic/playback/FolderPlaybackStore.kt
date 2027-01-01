package com.tinyfish.jeekmusic.playback

import com.tinyfish.jeekmusic.data.db.FolderDao
import com.tinyfish.jeekmusic.data.db.FolderPlaybackDao
import com.tinyfish.jeekmusic.data.db.FolderPlaybackEntity
import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.db.TrackEntity
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.emitAll
import kotlinx.coroutines.flow.flow
import javax.inject.Inject
import javax.inject.Singleton

/** 文件夹相对目录规范化与续播位置计算（与桌面端 LibraryDb.NormalizeFolderDir 保持一致）。 */
object FolderPlaybackPaths {
    fun normalizeDir(dir: String?): String {
        if (dir.isNullOrEmpty()) return ""
        val normalized = dir.replace('\\', '/').trimStart('/')
        if (normalized.isEmpty()) return ""
        return if (normalized.endsWith('/')) normalized else "$normalized/"
    }

    /** 将卷内目录路径（如 "Music/Sub/"）转换为相对于音乐文件夹根目录的子目录（如 "Sub/"，根目录为 ""）。 */
    fun relativeDir(folderRelativePath: String, targetRelativePath: String): String {
        val base = normalizeDir(folderRelativePath)
        val target = normalizeDir(targetRelativePath)
        if (base.isEmpty()) return target
        if (target.equals(base, ignoreCase = true)) return ""
        if (target.startsWith(base, ignoreCase = true)) return normalizeDir(target.substring(base.length))
        return ""
    }

    fun belongsToFolder(folder: LibraryFolderEntity, sourceRelativePath: String, track: TrackEntity): Boolean {
        if (track.folderId != folder.id) return false
        val sourceDir = normalizeDir(sourceRelativePath)
        val trackDir = normalizeDir(track.relativePath)
        return sourceDir.isEmpty() || trackDir.startsWith(sourceDir, ignoreCase = true)
    }

    fun clampResumePositionMs(positionMs: Long, durationMs: Long): Long {
        val maxMs = if (durationMs > 1_000L) durationMs - 1_000L else 0L
        return positionMs.coerceIn(0L, maxMs)
    }
}

/** 文件夹视图中匹配到的上次播放曲目及其已钳制的续播位置。 */
data class RememberedFolderTrack(val trackId: Long, val positionMs: Long)

/** 点击文件夹曲目或“播放全部”时的续播决策。 */
sealed interface FolderPlayDecision {
    /** 当前播放器正是同一文件夹的同一首曲目（播放或暂停中）：保持进度，暂停时继续播放。 */
    data object KeepOrResumeCurrent : FolderPlayDecision
    /** 切入文件夹队列并从指定索引与位置开始播放。 */
    data class Play(val startIndex: Int?, val startPositionMs: Long) : FolderPlayDecision
}

/** 根据文件夹记录与当前可见曲目列表解析需要高亮的上次播放曲目。 */
fun resolveRememberedFolderTrack(
    saved: FolderPlaybackEntity?,
    tracks: List<TrackEntity>,
): RememberedFolderTrack? {
    val key = saved?.trackKey?.takeIf { it.isNotEmpty() } ?: return null
    val track = tracks.firstOrNull { it.trackKey == key } ?: return null
    return RememberedFolderTrack(
        trackId = track.id,
        positionMs = FolderPlaybackPaths.clampResumePositionMs(saved.positionMs, track.durationMs),
    )
}

/** 按文件夹单独持久化上次播放的曲目、位置与最后修改时间（UTC ms），供续播与 Mesh LWW 同步使用。 */
@Singleton
class FolderPlaybackStore @Inject constructor(
    private val folderDao: FolderDao,
    private val folderPlaybackDao: FolderPlaybackDao,
) {
    fun observe(folderId: Long, relativePath: String): Flow<FolderPlaybackEntity?> = flow {
        val folder = folderDao.byId(folderId)
        if (folder == null) {
            emit(null)
            return@flow
        }
        val dir = FolderPlaybackPaths.relativeDir(folder.relativePath, relativePath)
        emitAll(folderPlaybackDao.observe(folder.id, dir))
    }

    suspend fun record(
        source: QueueSource.Folder,
        track: TrackEntity,
        positionMs: Long,
        nowMs: Long = System.currentTimeMillis(),
    ): Boolean {
        val folder = folderDao.byId(source.folderId) ?: return false
        if (!FolderPlaybackPaths.belongsToFolder(folder, source.relativePath, track)) return false
        val dir = FolderPlaybackPaths.relativeDir(folder.relativePath, source.relativePath)
        val pos = positionMs.coerceAtLeast(0L)
        val existing = folderPlaybackDao.get(folder.id, dir)
        if (existing != null && existing.trackKey == track.trackKey && existing.positionMs == pos) return false
        val updatedAt = if (existing == null) nowMs else maxOf(nowMs, existing.updatedAt + 1L)
        folderPlaybackDao.upsert(FolderPlaybackEntity(folder.id, dir, track.trackKey, pos, updatedAt))
        return true
    }

    /** 查找文件夹上次播放的曲目索引与位置；无记录或曲目已删/不在当前列表时返回 null 以平滑回退。 */
    suspend fun resolveResume(source: QueueSource.Folder, tracks: List<TrackEntity>): Pair<Int, Long>? {
        if (tracks.isEmpty()) return null
        val folder = folderDao.byId(source.folderId) ?: return null
        val dir = FolderPlaybackPaths.relativeDir(folder.relativePath, source.relativePath)
        val saved = folderPlaybackDao.get(folder.id, dir) ?: return null
        if (saved.trackKey.isEmpty()) return null
        val index = tracks.indexOfFirst { it.trackKey == saved.trackKey }
        if (index < 0) return null
        val clamped = FolderPlaybackPaths.clampResumePositionMs(saved.positionMs, tracks[index].durationMs)
        return index to clamped
    }

    /**
     * 解析文件夹播放请求：
     * - 点击的正是当前正在播放/暂停的同一文件夹曲目（非手动插队、未播完）：保持当前进度；
     * - 点击的正好匹配该文件夹上次播放记录（且非显式随机）：从记录的 position_ms（已钳制）续播；
     * - 点击该文件夹内其他曲目：从 0ms 开始播放；
     * - “播放全部”（startIndex == null 且 shuffle != true）：延续此前按文件夹自动续播。
     */
    suspend fun resolvePlayDecision(
        source: QueueSource.Folder,
        tracks: List<TrackEntity>,
        startIndex: Int?,
        shuffle: Boolean?,
        currentSource: QueueSource?,
        currentTrackId: Long?,
        currentIsManual: Boolean,
        currentEnded: Boolean,
    ): FolderPlayDecision {
        if (startIndex != null) {
            val clicked = tracks.getOrNull(startIndex)
            if (clicked != null && !currentEnded && !currentIsManual && currentTrackId == clicked.id && currentSource == source) {
                return FolderPlayDecision.KeepOrResumeCurrent
            }
            if (shuffle != true) {
                val resume = resolveResume(source, tracks)
                if (resume != null && resume.first == startIndex) {
                    return FolderPlayDecision.Play(startIndex, resume.second)
                }
            }
            return FolderPlayDecision.Play(startIndex, 0L)
        }
        if (shuffle != true) {
            val resume = resolveResume(source, tracks)
            if (resume != null) {
                return FolderPlayDecision.Play(resume.first, resume.second)
            }
        }
        return FolderPlayDecision.Play(null, 0L)
    }
}
