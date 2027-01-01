package com.tinyfish.jeekmusic.playback

import com.tinyfish.jeekmusic.data.db.FolderDao
import com.tinyfish.jeekmusic.data.db.FolderPlaybackDao
import com.tinyfish.jeekmusic.data.db.FolderPlaybackEntity
import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.db.TrackEntity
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

/** 按文件夹单独持久化上次播放的曲目、位置与最后修改时间（UTC ms），供续播与 Mesh LWW 同步使用。 */
@Singleton
class FolderPlaybackStore @Inject constructor(
    private val folderDao: FolderDao,
    private val folderPlaybackDao: FolderPlaybackDao,
) {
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
}
