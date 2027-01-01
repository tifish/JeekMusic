package com.tinyfish.jeekmusic.data.db

import androidx.compose.runtime.Immutable
import androidx.room.ColumnInfo
import androidx.room.Dao
import androidx.room.Embedded
import androidx.room.Insert
import androidx.room.OnConflictStrategy
import androidx.room.Query
import androidx.room.Transaction
import androidx.room.Update
import kotlinx.coroutines.flow.Flow

data class FolderWithCount(
    @Embedded val folder: LibraryFolderEntity,
    @ColumnInfo(name = "track_count") val trackCount: Int,
)

/** 某个艺术家在当前筛选下的歌曲数。 */
data class ArtistCount(
    @ColumnInfo(name = "artist_id") val artistId: Long,
    val count: Int,
)

data class ArtistTrackKey(@ColumnInfo(name = "artist_id") val artistId: Long, @ColumnInfo(name = "track_key") val trackKey: String)

data class DirectoryCount(
    @ColumnInfo(name = "relative_path") val relativePath: String,
    val count: Int,
)

data class TrackPathKey(
    @ColumnInfo(name = "relative_path") val relativePath: String,
    @ColumnInfo(name = "track_key") val trackKey: String,
)

/** 扫描时用于增量比对的最小信息。 */
data class TrackSignature(
    val id: Long,
    @ColumnInfo(name = "track_key") val trackKey: String,
    @ColumnInfo(name = "file_key") val fileKey: String,
    @ColumnInfo(name = "date_modified") val dateModified: Long,
    @ColumnInfo(name = "modified_nanos") val modifiedNanos: Int?,
    val size: Long,
    @ColumnInfo(name = "media_store_id") val mediaStoreId: Long = 0L,
)

/** 断点续播恢复队列时用于校验存在性的轻量投影，避免一次拉取全量 26 列 TrackEntity。 */
data class TrackQueueRef(
    val id: Long,
    @ColumnInfo(name = "track_key") val trackKey: String,
)

/** 播放队列弹窗按需渲染可视区间曲目时的轻量投影（仅 3 列，避免拉取全量 TrackEntity）。 */
@Immutable
data class TrackQueueDisplay(
    val id: Long,
    val title: String,
    @ColumnInfo(name = "artist_display") val artistDisplay: String,
)

/** 文件夹封面同步所需的轻量卷与目录投影。 */
data class TrackVolumePath(
    @ColumnInfo(name = "track_key") val trackKey: String,
    @ColumnInfo(name = "volume_name") val volumeName: String,
    @ColumnInfo(name = "relative_path") val relativePath: String,
)

/** 用户数据与分析特征同步所需的轻量曲目投影（6 列替代全表 26 列）。 */
data class TrackSyncInfo(
    @ColumnInfo(name = "track_key") val trackKey: String,
    val size: Long,
    @ColumnInfo(name = "duration_ms") val durationMs: Long,
    @ColumnInfo(name = "start_ms") val startMs: Long?,
    @ColumnInfo(name = "cue_track_no") val cueTrackNo: Int?,
    @ColumnInfo(name = "date_modified") val dateModified: Long,
)

@Dao
interface FolderDao {
    @Insert
    suspend fun insert(folder: LibraryFolderEntity): Long

    @Query("DELETE FROM library_folder WHERE id IN (:ids)")
    suspend fun delete(ids: List<Long>)

    @Query("SELECT * FROM library_folder ORDER BY display_name")
    fun observeAll(): Flow<List<LibraryFolderEntity>>

    @Query(
        """
        SELECT f.*, (SELECT COUNT(*) FROM track t WHERE t.folder_id = f.id) AS track_count
        FROM library_folder f ORDER BY f.display_name
        """,
    )
    fun observeWithTrackCounts(): Flow<List<FolderWithCount>>

    @Query("SELECT * FROM library_folder ORDER BY display_name")
    suspend fun all(): List<LibraryFolderEntity>

    @Query("SELECT * FROM library_folder WHERE id = :id")
    suspend fun byId(id: Long): LibraryFolderEntity?

    @Query(
        """
        SELECT f.*, (
            SELECT COUNT(*) FROM track t WHERE t.folder_id = f.id
            AND (:mood IS NULL OR t.track_key IN (SELECT track_key FROM track_tag WHERE dimension = 'MOOD' AND value = :mood))
            AND (:voice IS NULL OR t.track_key IN (SELECT track_key FROM track_tag WHERE dimension = 'VOICE' AND value = :voice))
            AND (:genre IS NULL OR t.track_key IN (SELECT track_key FROM track_tag WHERE dimension = 'GENRE' AND value = :genre))
        AND (:calmness IS NULL OR t.track_key IN (SELECT track_key FROM track_tag WHERE dimension = 'CALMNESS' AND value = :calmness))
        AND (:onlyManual = 0 OR t.track_key IN (SELECT track_key FROM track_tag WHERE source='MANUAL' AND value IS NOT NULL AND dimension IN ('MOOD','VOICE','GENRE','CALMNESS')))
        AND (:onlyUnannotated = 0 OR t.track_key NOT IN (SELECT track_key FROM track_tag WHERE source='MANUAL' AND value IS NOT NULL AND dimension IN ('MOOD','VOICE','GENRE','CALMNESS')))
        ) AS track_count
        FROM library_folder f ORDER BY f.display_name
        """,
    )
    fun observeWithCounts(mood: String?, voice: String?, genre: String?, calmness: String? = null, onlyManual: Boolean=false, onlyUnannotated: Boolean=false): Flow<List<FolderWithCount>>
}

@Dao
interface TrackDao {
    @Query("SELECT id, track_key, file_key, date_modified, modified_nanos, size, media_store_id FROM track")
    suspend fun signatures(): List<TrackSignature>

    @Query("SELECT id, track_key, file_key, date_modified, modified_nanos, size, media_store_id FROM track WHERE track_key IN (:keys)")
    suspend fun signaturesByKeys(keys: List<String>): List<TrackSignature>

    @Query("SELECT relative_path, file_name, track_key FROM track WHERE cue_track_no IS NULL OR cue_track_no = 1")
    suspend fun filePathKeys(): List<TrackFilePathKey>

    @Query("UPDATE track SET modified_nanos = :nanos WHERE file_key = :key AND date_modified = :seconds AND size = :size")
    suspend fun updateModifiedPrecision(key: String, seconds: Long, size: Long, nanos: Int?)

    @Query("UPDATE track SET media_store_id = :mediaStoreId WHERE file_key = :key")
    suspend fun updateMediaStoreId(key: String, mediaStoreId: Long)

    @Insert(onConflict = OnConflictStrategy.ABORT)
    suspend fun insert(tracks: List<TrackEntity>): List<Long>

    @Update
    suspend fun update(tracks: List<TrackEntity>)

    @Query("DELETE FROM track WHERE id IN (:ids)")
    suspend fun delete(ids: List<Long>)

    @Query("SELECT * FROM track WHERE id = :id")
    suspend fun byId(id: Long): TrackEntity?

    @Query("SELECT * FROM track WHERE id IN (:ids)")
    suspend fun byIds(ids: List<Long>): List<TrackEntity>

    @Query("SELECT * FROM track WHERE track_key = :trackKey LIMIT 1")
    suspend fun byTrackKey(trackKey: String): TrackEntity?

    @Query("SELECT * FROM track WHERE track_key IN (:keys)")
    suspend fun byTrackKeys(keys: List<String>): List<TrackEntity>

    @Query("SELECT id, track_key FROM track WHERE track_key IN (:keys)")
    suspend fun queueRefsByTrackKeys(keys: List<String>): List<TrackQueueRef>

    @Query("SELECT id, title, artist_display FROM track WHERE id IN (:ids)")
    suspend fun queueDisplayByIds(ids: List<Long>): List<TrackQueueDisplay>

    @Query("SELECT file_key FROM track WHERE id = :id")
    suspend fun fileKeyById(id: Long): String?

    @Query("SELECT track_key FROM track")
    suspend fun allTrackKeys(): List<String>

    @Query("SELECT track_key, volume_name, relative_path FROM track")
    suspend fun allVolumePaths(): List<TrackVolumePath>

    @Query("SELECT track_key, size, duration_ms, start_ms, cue_track_no, date_modified FROM track")
    suspend fun allSyncInfo(): List<TrackSyncInfo>

    @Query("SELECT * FROM track")
    suspend fun all(): List<TrackEntity>

    @Query("SELECT * FROM track")
    fun observeAll(): Flow<List<TrackEntity>>

    @Query("SELECT track_key, folder_id FROM track")
    fun observeFolderKeys(): Flow<List<TrackFolderKey>>

    @Query("SELECT track_key, date_modified, modified_nanos, size, start_ms, end_ms, duration_ms FROM track")
    fun observeLanguageKeys(): Flow<List<TrackLanguageKey>>

    @Query("SELECT COUNT(*) FROM track")
    fun observeCount(): Flow<Int>

    /** 某个音乐文件夹下、以 prefix 开头的各目录的歌曲数（只算符合筛选的），用来在内存中折叠出子文件夹。 */
    @Query(
        """
        SELECT relative_path, COUNT(*) AS count FROM track t
        WHERE folder_id = :folderId AND relative_path LIKE :prefix || '%' ESCAPE '\'
        AND (:mood IS NULL OR t.track_key IN (SELECT track_key FROM track_tag WHERE dimension = 'MOOD' AND value = :mood))
        AND (:voice IS NULL OR t.track_key IN (SELECT track_key FROM track_tag WHERE dimension = 'VOICE' AND value = :voice))
        AND (:genre IS NULL OR t.track_key IN (SELECT track_key FROM track_tag WHERE dimension = 'GENRE' AND value = :genre))
        AND (:calmness IS NULL OR t.track_key IN (SELECT track_key FROM track_tag WHERE dimension = 'CALMNESS' AND value = :calmness))
        AND (:onlyManual = 0 OR t.track_key IN (SELECT track_key FROM track_tag WHERE source='MANUAL' AND value IS NOT NULL AND dimension IN ('MOOD','VOICE','GENRE','CALMNESS')))
        AND (:onlyUnannotated = 0 OR t.track_key NOT IN (SELECT track_key FROM track_tag WHERE source='MANUAL' AND value IS NOT NULL AND dimension IN ('MOOD','VOICE','GENRE','CALMNESS')))
        GROUP BY relative_path
        """,
    )
    fun observeDirectoryCounts(folderId: Long, prefix: String, mood: String?, voice: String?, genre: String?, calmness: String? = null, onlyManual: Boolean=false, onlyUnannotated: Boolean=false): Flow<List<DirectoryCount>>

    @Query("SELECT relative_path, COUNT(*) AS count FROM track WHERE folder_id = :folderId GROUP BY relative_path")
    fun observeAllDirectoryCounts(folderId: Long): Flow<List<DirectoryCount>>

    @Query("SELECT relative_path, COUNT(*) AS count FROM track WHERE folder_id = :folderId AND relative_path >= :start AND relative_path < :end GROUP BY relative_path")
    fun observeDirectoryCountsInRange(folderId: Long, start: String, end: String): Flow<List<DirectoryCount>>

    @Query("SELECT relative_path, track_key FROM track WHERE folder_id = :folderId")
    fun observeAllPathKeys(folderId: Long): Flow<List<TrackPathKey>>

    @Query("SELECT relative_path, track_key FROM track WHERE folder_id = :folderId AND relative_path >= :start AND relative_path < :end")
    fun observePathKeysInRange(folderId: Long, start: String, end: String): Flow<List<TrackPathKey>>

    @Query("SELECT * FROM track WHERE folder_id = :folderId AND relative_path = :relativePath")
    fun observeInDirectory(folderId: Long, relativePath: String): Flow<List<TrackEntity>>

    @Query("SELECT * FROM track WHERE folder_id = :folderId AND relative_path = :relativePath")
    suspend fun inDirectory(folderId: Long, relativePath: String): List<TrackEntity>

    @Query("SELECT * FROM track WHERE folder_id = :folderId")
    suspend fun allInFolder(folderId: Long): List<TrackEntity>

    @Query("SELECT * FROM track WHERE folder_id = :folderId AND relative_path >= :start AND relative_path < :end")
    suspend fun inRange(folderId: Long, start: String, end: String): List<TrackEntity>

    @Query("SELECT * FROM track WHERE folder_id = :folderId")
    fun observeAllInFolder(folderId: Long): Flow<List<TrackEntity>>

    @Query("SELECT * FROM track WHERE folder_id = :folderId AND relative_path >= :start AND relative_path < :end")
    fun observeInRange(folderId: Long, start: String, end: String): Flow<List<TrackEntity>>

    @Query(
        """
        SELECT * FROM track
        WHERE folder_id = :folderId
        ORDER BY relative_path ASC, file_name COLLATE NOCASE ASC, track_key ASC
        LIMIT :limit OFFSET :offset
        """,
    )
    suspend fun coverCandidatesAll(folderId: Long, limit: Int, offset: Int): List<TrackEntity>

    @Query(
        """
        SELECT * FROM track
        WHERE folder_id = :folderId AND relative_path >= :start AND relative_path < :end
        ORDER BY relative_path ASC, file_name COLLATE NOCASE ASC, track_key ASC
        LIMIT :limit OFFSET :offset
        """,
    )
    suspend fun coverCandidatesInRange(folderId: Long, start: String, end: String, limit: Int, offset: Int): List<TrackEntity>

    @Query(
        """
        SELECT t.* FROM track t JOIN track_artist ta ON ta.track_id = t.id
        JOIN artist a ON a.id = ta.artist_id WHERE a.name_key = :nameKey
        ORDER BY t.id ASC
        LIMIT :limit OFFSET :offset
        """,
    )
    suspend fun coverCandidatesByArtist(nameKey: String, limit: Int, offset: Int): List<TrackEntity>

    @Query(
        """
        SELECT t.* FROM track t JOIN track_artist ta ON ta.track_id = t.id
        JOIN artist a ON a.id = ta.artist_id WHERE a.name_key = :nameKey
        """,
    )
    fun observeByArtist(nameKey: String): Flow<List<TrackEntity>>

    @Query("SELECT * FROM track WHERE album_key = :albumKey ORDER BY disc_no, track_no, file_name")
    fun observeByAlbum(albumKey: String): Flow<List<TrackEntity>>

    /** 写入封面、歌词后立即更新文件大小（修改时间保持不变），不用等重新扫描。 */
    @Query("UPDATE track SET size = :size WHERE file_key = :fileKey")
    suspend fun updateSize(fileKey: String, size: Long)

    /** 本 App 把歌词写进了这个文件（需求 LY-11）；修改时间和大小都更新过，之后的扫描不会再读它。 */
    @Query("UPDATE track SET has_embedded_lyrics = 1 WHERE file_key = :fileKey")
    suspend fun setHasEmbeddedLyrics(fileKey: String)

    @Query("SELECT * FROM track WHERE album_key = :albumKey ORDER BY disc_no, track_no, file_name")
    suspend fun byAlbum(albumKey: String): List<TrackEntity>

    @Query("SELECT id FROM track WHERE album_key = :albumKey")
    suspend fun idsByAlbum(albumKey: String): List<Long>
}

data class TrackFilePathKey(
    @ColumnInfo(name = "relative_path") val relativePath: String,
    @ColumnInfo(name = "file_name") val fileName: String,
    @ColumnInfo(name = "track_key") val trackKey: String,
)

data class TrackSearchEntry(
    val id: Long,
    val title: String,
    @ColumnInfo(name = "artist_display") val artistDisplay: String,
    val album: String?,
    @ColumnInfo(name = "file_name") val fileName: String,
)

data class TrackFolderKey(
    @ColumnInfo(name = "track_key") val trackKey: String,
    @ColumnInfo(name = "folder_id") val folderId: Long,
)

data class TrackLanguageKey(
    @ColumnInfo(name = "track_key") val trackKey: String,
    @ColumnInfo(name = "date_modified") val dateModified: Long,
    @ColumnInfo(name = "modified_nanos") val modifiedNanos: Int?,
    val size: Long,
    @ColumnInfo(name = "start_ms") val startMs: Long?,
    @ColumnInfo(name = "end_ms") val endMs: Long?,
    @ColumnInfo(name = "duration_ms") val durationMs: Long,
) {
    fun languageSignature() = "$dateModified:$modifiedNanos:$size:$startMs:$endMs:$durationMs"
}

@Dao
interface ArtistDao {
    @Query("SELECT ta.artist_id, t.track_key FROM track_artist ta JOIN track t ON ta.track_id = t.id")
    fun observeLinks(): Flow<List<ArtistTrackKey>>
    @Query("SELECT * FROM artist WHERE name_key IN (:keys)")
    suspend fun byNameKeys(keys: List<String>): List<ArtistEntity>

    @Insert(onConflict = OnConflictStrategy.IGNORE)
    suspend fun insert(artists: List<ArtistEntity>): List<Long>

    @Insert(onConflict = OnConflictStrategy.IGNORE)
    suspend fun insertLinks(links: List<TrackArtistEntity>)

    @Query("DELETE FROM track_artist WHERE track_id IN (:trackIds)")
    suspend fun deleteLinks(trackIds: List<Long>)

    @Query("DELETE FROM track_artist")
    suspend fun deleteAllLinks()

    @Query("DELETE FROM artist WHERE id NOT IN (SELECT artist_id FROM track_artist)")
    suspend fun deleteOrphans()

    @Query("UPDATE artist SET track_count = (SELECT COUNT(*) FROM track_artist ta WHERE ta.artist_id = artist.id)")
    suspend fun updateTrackCounts()

    @Query("SELECT * FROM artist ORDER BY CASE WHEN name_key = '' THEN 1 ELSE 0 END, sort_key, name_key")
    fun observeAll(): Flow<List<ArtistEntity>>

    @Query("SELECT * FROM artist WHERE name_key = :nameKey")
    fun observeByNameKey(nameKey: String): Flow<ArtistEntity?>

    @Query("SELECT * FROM artist WHERE name_key IN (:keys)")
    fun observeByNameKeys(keys: List<String>): Flow<List<ArtistEntity>>

    /** 每个艺术家符合筛选的歌曲数；没有这类歌的艺术家不在结果里。 */
    @Query(
        """
        SELECT ta.artist_id, COUNT(*) AS count FROM track_artist ta
        JOIN track t ON t.id = ta.track_id
        WHERE (:mood IS NULL OR t.track_key IN (SELECT track_key FROM track_tag WHERE dimension = 'MOOD' AND value = :mood))
        AND (:voice IS NULL OR t.track_key IN (SELECT track_key FROM track_tag WHERE dimension = 'VOICE' AND value = :voice))
        AND (:genre IS NULL OR t.track_key IN (SELECT track_key FROM track_tag WHERE dimension = 'GENRE' AND value = :genre))
        AND (:calmness IS NULL OR t.track_key IN (SELECT track_key FROM track_tag WHERE dimension = 'CALMNESS' AND value = :calmness))
        AND (:onlyManual = 0 OR t.track_key IN (SELECT track_key FROM track_tag WHERE source='MANUAL' AND value IS NOT NULL AND dimension IN ('MOOD','VOICE','GENRE','CALMNESS')))
        AND (:onlyUnannotated = 0 OR t.track_key NOT IN (SELECT track_key FROM track_tag WHERE source='MANUAL' AND value IS NOT NULL AND dimension IN ('MOOD','VOICE','GENRE','CALMNESS')))
        GROUP BY ta.artist_id
        """,
    )
    fun observeCounts(mood: String?, voice: String?, genre: String?, calmness: String? = null, onlyManual: Boolean=false, onlyUnannotated: Boolean=false): Flow<List<ArtistCount>>
}

@Dao
interface TabDao {
    @Query("SELECT * FROM pinned_tab ORDER BY position")
    fun observeAll(): Flow<List<PinnedTabEntity>>

    @Query("DELETE FROM pinned_tab WHERE type = :type")
    suspend fun deleteType(type: String)

    @Query("SELECT * FROM pinned_tab ORDER BY position")
    suspend fun all(): List<PinnedTabEntity>

    @Insert(onConflict = OnConflictStrategy.IGNORE)
    suspend fun insert(tabs: List<PinnedTabEntity>)

    @Query("DELETE FROM pinned_tab WHERE type = :type AND ref = :ref")
    suspend fun delete(type: String, ref: String)

    @Query("UPDATE pinned_tab SET position = :position WHERE id = :id")
    suspend fun setPosition(id: Long, position: Int)
}

data class PlaylistWithCount(
    @Embedded val playlist: PlaylistEntity,
    @ColumnInfo(name = "item_count") val itemCount: Int,
)

/** 播放列表条目；track 为空表示文件暂时不可用（需求 PL-3）。 */
data class PlaylistEntry(
    @Embedded(prefix = "item_") val item: PlaylistItemEntity,
    @Embedded val track: TrackEntity?,
)

@Dao
interface PlaylistDao {
    @Query(
        """
        SELECT p.*, (SELECT COUNT(*) FROM playlist_item i WHERE i.playlist_id = p.id) AS item_count
        FROM playlist p ORDER BY p.name COLLATE NOCASE
        """,
    )
    fun observeAll(): Flow<List<PlaylistWithCount>>

    @Query("SELECT * FROM playlist ORDER BY name COLLATE NOCASE")
    suspend fun all(): List<PlaylistEntity>

    @Query("SELECT * FROM playlist WHERE id = :id")
    fun observe(id: Long): Flow<PlaylistEntity?>

    @Insert
    suspend fun insert(playlist: PlaylistEntity): Long

    @Query("UPDATE playlist SET name = :name, updated_at = :now WHERE id = :id")
    suspend fun rename(id: Long, name: String, now: Long)

    @Query("UPDATE playlist SET updated_at = :now WHERE id = :id")
    suspend fun touch(id: Long, now: Long)

    @Query("DELETE FROM playlist WHERE id = :id")
    suspend fun delete(id: Long)

    @Query(
        """
        SELECT i.id AS item_id, i.playlist_id AS item_playlist_id, i.position AS item_position, i.track_key AS item_track_key, t.*
        FROM playlist_item i LEFT JOIN track t ON t.track_key = i.track_key
        WHERE i.playlist_id = :playlistId ORDER BY i.position
        """,
    )
    fun observeEntries(playlistId: Long): Flow<List<PlaylistEntry>>

    @Query("SELECT * FROM playlist_item WHERE playlist_id = :playlistId ORDER BY position")
    suspend fun items(playlistId: Long): List<PlaylistItemEntity>

    @Query("SELECT COALESCE(MAX(position), -1) FROM playlist_item WHERE playlist_id = :playlistId")
    suspend fun maxPosition(playlistId: Long): Int

    @Insert
    suspend fun insertItems(items: List<PlaylistItemEntity>)

    @Query("DELETE FROM playlist_item WHERE id = :itemId")
    suspend fun deleteItem(itemId: Long)

    @Query("DELETE FROM playlist_item WHERE playlist_id = :playlistId")
    suspend fun clearItems(playlistId: Long)
}

@Dao
interface QueueDao {
    @Query("SELECT track_key FROM queue_item ORDER BY position")
    suspend fun trackKeys(): List<String>

    @Query("DELETE FROM queue_item")
    suspend fun clear()

    @Insert
    suspend fun insert(items: List<QueueItemEntity>)
}

@Dao
interface SearchDao {
    /** 曲库每次变化都会发出（Room 的 Flow 在表失效时重新查询）：搜索结果据此刷新，文件改名、移动、删除后不显示旧的。 */
    @Query("SELECT COUNT(*) FROM track")
    fun trackChanges(): Flow<Int>

    /**
     * 匹配的全部歌曲，不排序也不限制条数：SQL 排不了拼音（COLLATE NOCASE 对中文是按 Unicode 码位），
     * 由调用方在内存里按拼音排好再截取（docs/design.md §5.6）。
     */
    @Query(
        """
        SELECT * FROM track WHERE title LIKE :pattern ESCAPE '\' OR artist_display LIKE :pattern ESCAPE '\'
        OR album LIKE :pattern ESCAPE '\' OR file_name LIKE :pattern ESCAPE '\'
        """,
    )
    suspend fun tracks(pattern: String): List<TrackEntity>

    @Query("SELECT id, title, artist_display, album, file_name FROM track")
    suspend fun allTrackSearchEntries(): List<TrackSearchEntry>

    @Query("SELECT * FROM artist ORDER BY sort_key")
    suspend fun allArtists(): List<ArtistEntity>

    @Query("""SELECT * FROM artist WHERE name LIKE :pattern ESCAPE '\' ORDER BY sort_key LIMIT :limit""")
    suspend fun artists(pattern: String, limit: Int): List<ArtistEntity>

    @Query(
        """
        SELECT a.* FROM artist a JOIN track_artist ta ON ta.artist_id = a.id
        WHERE ta.track_id = :trackId ORDER BY a.sort_key
        """,
    )
    suspend fun artistsOfTrack(trackId: Long): List<ArtistEntity>
}

@Dao
interface LyricsDao {
    @Query("SELECT offset_ms FROM lyrics_offset WHERE track_key = :trackKey")
    suspend fun offset(trackKey: String): Long?

    @Insert(onConflict = OnConflictStrategy.REPLACE)
    suspend fun setOffset(offset: LyricsOffsetEntity)

    @Query("DELETE FROM lyrics_offset WHERE track_key = :trackKey")
    suspend fun clearOffset(trackKey: String)

    @Query("SELECT * FROM lyrics_offset")
    suspend fun allOffsets(): List<LyricsOffsetEntity>

    @Query("SELECT * FROM lyrics_cache WHERE track_key = :trackKey")
    suspend fun cached(trackKey: String): LyricsCacheEntity?

    @Insert(onConflict = OnConflictStrategy.REPLACE)
    suspend fun cache(entry: LyricsCacheEntity)

    @Query("DELETE FROM lyrics_cache")
    suspend fun clearCache()

    @Query("SELECT * FROM lyrics_cache WHERE content IS NOT NULL")
    suspend fun cachedWithContent(): List<LyricsCacheEntity>

    @Query("DELETE FROM lyrics_cache WHERE track_key = :trackKey")
    suspend fun deleteCached(trackKey: String)
}

@Dao
interface TagDao {
    /** 写入封面、歌词后文件大小变了，但音频没变：把同一文件（CUE 整轨的各首）的分析签名改成新的，不用重新分析。 */
    @Query(
        """
        UPDATE track_features SET signature = :newSignature
        WHERE signature = :oldSignature AND track_key IN (SELECT track_key FROM track WHERE file_key = :fileKey)
        """,
    )
    suspend fun renameSignature(fileKey: String, oldSignature: String, newSignature: String)

    /** 还没分析、文件变了、或者分析算法升级了的歌曲。 */
    @Query(
        """
        SELECT t.* FROM track t LEFT JOIN track_features f ON f.track_key = t.track_key
        WHERE f.track_key IS NULL OR f.signature != (t.date_modified || ':' || t.size) OR f.analyzer_version != :version
        OR (f.analysis_attempts < 3 AND (f.failed = 1 OR f.analysis_evidence IS NULL OR f.vocal_score IS NULL
            OR f.classical_score IS NULL OR f.calm_level IS NULL OR f.energy_level IS NULL OR f.orchestra_level IS NULL))
        LIMIT :limit
        """,
    )
    suspend fun pending(version: Int, limit: Int): List<TrackEntity>

    @Query(
        """
        SELECT COUNT(*) FROM track t LEFT JOIN track_features f ON f.track_key = t.track_key
        WHERE f.track_key IS NULL OR f.signature != (t.date_modified || ':' || t.size) OR f.analyzer_version != :version
        OR (f.analysis_attempts < 3 AND (f.failed = 1 OR f.analysis_evidence IS NULL OR f.vocal_score IS NULL
            OR f.classical_score IS NULL OR f.calm_level IS NULL OR f.energy_level IS NULL OR f.orchestra_level IS NULL))
        """,
    )
    fun observePendingCount(version: Int): Flow<Int>

    @Insert(onConflict = OnConflictStrategy.REPLACE)
    suspend fun saveFeatures(features: TrackFeaturesEntity)

    @Query("SELECT EXISTS(SELECT 1 FROM track_features WHERE analyzer_version < :version)")
    suspend fun hasObsoleteFeatures(version: Int): Boolean

    @Query("DELETE FROM track_features WHERE analyzer_version < :version")
    suspend fun deleteObsoleteFeatures(version: Int): Int

    /** 智能标签用的歌名和专辑名（曲名补救古典，需求 M-10）。 */
    @Query("SELECT track_key AS trackKey, title, album FROM track")
    suspend fun titles(): List<TrackTitle>

    @Query("SELECT track_key AS trackKey, title, album FROM track WHERE track_key = :trackKey LIMIT 1")
    suspend fun title(trackKey: String): TrackTitle?

    @Query("SELECT track_key AS trackKey, title, album FROM track WHERE track_key IN (:keys)")
    suspend fun titlesByKeys(keys: List<String>): List<TrackTitle>

    @Query("SELECT f.* FROM track_features f JOIN track t ON f.track_key = t.track_key WHERE f.failed = 0 AND f.signature = (t.date_modified || ':' || t.size)")
    suspend fun allFeatures(): List<TrackFeaturesEntity>

    @Query("SELECT f.* FROM track_features f JOIN track t ON f.track_key = t.track_key WHERE f.track_key IN (:keys) AND f.failed = 0 AND f.signature = (t.date_modified || ':' || t.size)")
    suspend fun currentFeaturesByKeys(keys: List<String>): List<TrackFeaturesEntity>

    @Query("SELECT * FROM track_features WHERE track_key = :trackKey")
    suspend fun features(trackKey: String): TrackFeaturesEntity?

    @Query("SELECT f.* FROM track_features f JOIN track t ON f.track_key = t.track_key WHERE f.track_key = :trackKey AND f.signature = (t.date_modified || ':' || t.size)")
    suspend fun currentFeatures(trackKey: String): TrackFeaturesEntity?

    @Query("SELECT * FROM tag_override")
    suspend fun overrides(): List<TagOverrideEntity>

    @Query("SELECT * FROM tag_override WHERE track_key = :trackKey")
    suspend fun overrides(trackKey: String): List<TagOverrideEntity>

    @Query("SELECT * FROM tag_override WHERE track_key IN (:keys)")
    suspend fun overridesByKeys(keys: List<String>): List<TagOverrideEntity>

    @Insert(onConflict = OnConflictStrategy.REPLACE)
    suspend fun setOverride(entity: TagOverrideEntity)

    @Insert
    suspend fun saveReview(entity: TagReviewEntity)

    @Query("SELECT COALESCE(MAX(id),0) FROM tag_review")
    suspend fun latestReviewId(): Long

    @Query("SELECT * FROM tag_review WHERE id>:after ORDER BY id LIMIT 100")
    suspend fun reviewsAfter(after: Long): List<TagReviewEntity>

    @Query("SELECT * FROM tag_review WHERE track_key = :trackKey ORDER BY id DESC LIMIT 100")
    suspend fun reviews(trackKey: String): List<TagReviewEntity>

    @Query("DELETE FROM tag_override WHERE track_key = :trackKey AND dimension = :dimension")
    suspend fun clearOverride(trackKey: String, dimension: String)

    @Query("DELETE FROM track_tag")
    suspend fun clearTags()

    @Query("DELETE FROM track_tag WHERE track_key IN (:keys)")
    suspend fun deleteTagsForTracks(keys: List<String>)

    @Query("SELECT COUNT(*) FROM track_tag")
    suspend fun countTags(): Int

    @Insert(onConflict = OnConflictStrategy.REPLACE)
    suspend fun insertTags(tags: List<TrackTagEntity>)

    @Query("SELECT DISTINCT track_key FROM track_tag WHERE source='MANUAL' AND value IS NOT NULL AND dimension IN ('MOOD','VOICE','GENRE','CALMNESS')")
    fun observeManualKeys(): Flow<List<String>>

    @Query("SELECT track_key FROM track WHERE track_key NOT IN (SELECT track_key FROM track_tag WHERE source='MANUAL' AND value IS NOT NULL AND dimension IN ('MOOD','VOICE','GENRE','CALMNESS'))")
    fun observeUnannotatedKeys(): Flow<List<String>>

    @Query("SELECT track_key FROM track_tag WHERE dimension = :dimension AND value = :value")
    fun observeKeys(dimension: String, value: String): Flow<List<String>>
}

/** 歌曲的歌名和专辑名，见 [TagDao.titles]。 */
data class TrackTitle(val trackKey: String, val title: String, val album: String?)

/**
 * 改名、移动音乐文件后，把它的稳定键（track_key = file_key = "卷:相对路径文件名"）换成新的（需求 F-10，docs/design.md §4.7）。
 * 播放列表、续播队列、标签、分析结果、歌词偏移和缓存都按 track_key 引用，一起换掉，这些记录才不会丢。
 */
@Dao
interface FileMoveDao {
    /** 曲库里的这首歌就地换成新位置，id 不变；date_modified 置 -1 让下次扫描重新读标签（标题可能来自文件名）。 */
    @Query(
        "UPDATE track SET track_key = :newKey, file_key = :newKey, folder_id = :folderId, relative_path = :relativePath, " +
            "file_name = :fileName, date_modified = -1 WHERE track_key = :oldKey",
    )
    suspend fun moveTrack(oldKey: String, newKey: String, folderId: Long, relativePath: String, fileName: String)

    @Query("UPDATE playlist_item SET track_key = :newKey WHERE track_key = :oldKey")
    suspend fun movePlaylistItems(oldKey: String, newKey: String)

    @Query("UPDATE queue_item SET track_key = :newKey WHERE track_key = :oldKey")
    suspend fun moveQueueItems(oldKey: String, newKey: String)

    @Query("UPDATE OR REPLACE lyrics_offset SET track_key = :newKey WHERE track_key = :oldKey")
    suspend fun moveLyricsOffset(oldKey: String, newKey: String)

    @Query("UPDATE OR REPLACE lyrics_cache SET track_key = :newKey WHERE track_key = :oldKey")
    suspend fun moveLyricsCache(oldKey: String, newKey: String)

    @Query("UPDATE OR REPLACE track_features SET track_key = :newKey WHERE track_key = :oldKey")
    suspend fun moveFeatures(oldKey: String, newKey: String)

    @Query("UPDATE OR REPLACE tag_override SET track_key = :newKey WHERE track_key = :oldKey")
    suspend fun moveTagOverrides(oldKey: String, newKey: String)

    @Query("UPDATE tag_review SET track_key = :newKey WHERE track_key = :oldKey")
    suspend fun moveTagReviews(oldKey: String, newKey: String)

    @Query("UPDATE OR REPLACE track_tag SET track_key = :newKey WHERE track_key = :oldKey")
    suspend fun moveTags(oldKey: String, newKey: String)

    @Query("UPDATE folder_playback SET track_key = :newKey WHERE track_key = :oldKey")
    suspend fun moveFolderPlayback(oldKey: String, newKey: String)

    @Transaction
    suspend fun move(oldKey: String, newKey: String, folderId: Long, relativePath: String, fileName: String) {
        moveTrack(oldKey, newKey, folderId, relativePath, fileName)
        movePlaylistItems(oldKey, newKey)
        moveQueueItems(oldKey, newKey)
        moveLyricsOffset(oldKey, newKey)
        moveLyricsCache(oldKey, newKey)
        moveFeatures(oldKey, newKey)
        moveTagOverrides(oldKey, newKey)
        moveTagReviews(oldKey, newKey)
        moveTags(oldKey, newKey)
        moveFolderPlayback(oldKey, newKey)
    }
}

@Dao
interface FolderPlaybackDao {
    @Query("SELECT * FROM folder_playback WHERE folder_id = :folderId AND dir = :dir")
    suspend fun get(folderId: Long, dir: String): FolderPlaybackEntity?

    @Query("SELECT * FROM folder_playback WHERE folder_id = :folderId AND dir = :dir")
    fun observe(folderId: Long, dir: String): Flow<FolderPlaybackEntity?>

    @Query("SELECT * FROM folder_playback")
    suspend fun all(): List<FolderPlaybackEntity>

    @Insert(onConflict = OnConflictStrategy.REPLACE)
    suspend fun upsert(entry: FolderPlaybackEntity)

    @Query("DELETE FROM folder_playback WHERE folder_id = :folderId AND dir = :dir")
    suspend fun delete(folderId: Long, dir: String)
}
