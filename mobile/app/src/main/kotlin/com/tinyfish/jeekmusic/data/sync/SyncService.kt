package com.tinyfish.jeekmusic.data.sync

import com.tinyfish.jeekmusic.analysis.complete
import com.tinyfish.jeekmusic.analysis.AnalysisEvidence

import com.tinyfish.jeekmusic.data.cover.folderCovers
import android.content.Context
import android.os.Build
import android.util.AtomicFile
import android.util.Log
import androidx.room.withTransaction
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.BuildConfig
import com.tinyfish.jeekmusic.analysis.TagRepository
import com.tinyfish.jeekmusic.data.backup.BackupRefs
import com.tinyfish.jeekmusic.data.db.*
import com.tinyfish.jeekmusic.data.library.*
import com.tinyfish.jeekmusic.data.scanner.ArtistSplitConfig
import com.tinyfish.jeekmusic.data.scanner.FileNameFormat
import com.tinyfish.jeekmusic.data.scanner.LibraryScanner
import com.tinyfish.jeekmusic.data.settings.ScanConfig
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import com.tinyfish.jeekmusic.di.ApplicationScope
import com.tinyfish.jeekmusic.util.AtomicFileCommit
import com.tinyfish.jeekmusic.util.StreamingIo
import dagger.hilt.android.qualifiers.ApplicationContext
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.nio.charset.Charset
import java.util.UUID
import javax.inject.Inject
import javax.inject.Singleton

/** 同步时间戳、设备标识和历史与用户数据在同一个 Room 事务中提交。 */
@Singleton
class SyncService @Inject constructor(
    @param:ApplicationContext private val context: Context,
    private val db: JeekDatabase,
    private val settings: SettingsRepository,
    private val scanner: LibraryScanner,
    private val tree: DocumentTree,
    private val tags: TagRepository,
    private val lan: LanSyncStore,
    coverStore: com.tinyfish.jeekmusic.data.cover.CoverStore,
    @param:ApplicationScope private val scope: CoroutineScope,
) {
    private val mutex = Mutex()
    private val syncRows = GroupSqlRows(db)
    private var skipCacheWrites = false // Protected by mutex.
    internal val meshReplica = MeshReplica(syncRows, cacheSpaceAvailable = {
        !skipCacheWrites && context.filesDir.usableSpace >= 256L * 1024 * 1024
    }) { System.currentTimeMillis() }
    internal val folderArt = FolderCoverSync(context, db, lan, coverStore)
    private val coverChoices = ArtistCoverChoices(syncRows)
    internal val artistCovers = db.groupSyncRowDao().observeKind(ArtistCoverChoices.KIND)
        .distinctUntilChanged().map { rows ->
            rows.associate { it.key.removePrefix(GroupUserData.ARTIST_COVER_PREFIX) to it.value.ifEmpty { null } }
        }

    internal suspend fun setArtistCover(nameKey: String, track: TrackEntity?): Boolean = db.withTransaction {
        // A scan or tag edit may have changed the artist while the selection dialog was open.
        if (track != null && (db.trackDao().byId(track.id)?.trackKey != track.trackKey ||
                db.searchDao().artistsOfTrack(track.id).none { it.nameKey == nameKey })) return@withTransaction false
        coverChoices.set(nameKey, track?.trackKey)
        true
    }

    private var groupLibrarySignatures: List<String>? = null
    @Volatile var groupActive = false
        private set
    private val journal = AtomicFile(File(context.filesDir, "sync-state.json"))
    private var metadata = JSONObject()
    private var lastSavedJournal: String? = null
    private var loaded = false
    private var previous = metadata.optJSONObject("state")?.let(SyncFormat::stateFromJson) ?: SyncState()
    private var ids = metadata.optJSONObject("playlist_ids") ?: JSONObject()
    private var refs = metadata.optJSONObject("references") ?: JSONObject()
    private var history = metadata.optJSONArray("history") ?: JSONArray()
    private var device = SyncDevice(metadata.optString("id").ifEmpty { UUID.randomUUID().toString() },
        metadata.optString("name").ifEmpty { Build.MODEL }, "android", BuildConfig.VERSION_NAME)
    private var started = false
    private val lastWritten = mutableMapOf<Long, String>()
    private val lastFeatures = mutableMapOf<Long, String>()
    private var restoreDismissed = false
    private val _devices = MutableStateFlow<List<Pair<String, Long>>>(emptyList())
    val devices = _devices.asStateFlow()
    private val _status = MutableStateFlow("")
    val status: StateFlow<String> = _status.asStateFlow()
    private val _offer = MutableStateFlow(false)
    val offer: StateFlow<Boolean> = _offer.asStateFlow()
    val deviceName get() = device.name

    @OptIn(FlowPreview::class)
    fun start() {
        if (started) return
        started = true
        scope.launch(Dispatchers.IO) {
            merge(
                db.invalidationTracker.createFlow("playlist", "playlist_item", "pinned_tab", "tag_override", "lyrics_offset", "track", "track_language").map { Unit },
                artistCovers.map { Unit },
                context.folderCovers.data.map { prefs -> prefs.asMap().filterKeys { it.name.startsWith("edit:") } }
                    .distinctUntilChanged().map { Unit },
                settings.settings.map { it.scan }.distinctUntilChanged().map { Unit },
            ).debounce(2_000).collect { syncNow() }
        }
        scope.launch(Dispatchers.IO) {
            db.invalidationTracker.createFlow("track_features").debounce(30_000).collect { syncNow() }
        }
    }

    fun onForeground() { if (started) scope.launch(Dispatchers.IO) { syncNow() } }
    fun acceptRestore() {
        scope.launch(Dispatchers.IO) {
            mutex.withLock { ensureLoaded(); metadata.put("initialized", true); restoreDismissed = false; saveJournal(); _offer.value = false }
            syncNow()
        }
    }
    fun dismissRestore() { restoreDismissed = true; _offer.value = false }

    private suspend fun ensureLoaded() {
        if (loaded) return
        val stored = db.syncJournalDao().read()
        if(!adapterSettings.contains("legacy_directory")) adapterSettings.edit().putBoolean("legacy_directory",stored!=null || journal.baseFile.exists()).apply()
        metadata = stored?.let(::JSONObject) ?: runCatching { JSONObject(AtomicFileCommit.readUtf8(journal)) }.getOrDefault(JSONObject())
        lastSavedJournal = stored
        previous = metadata.optJSONObject("state")?.let(SyncFormat::stateFromJson) ?: SyncState()
        ids = metadata.optJSONObject("playlist_ids") ?: JSONObject()
        refs = metadata.optJSONObject("references") ?: JSONObject()
        history = metadata.optJSONArray("history") ?: JSONArray()
        device = device.copy(id = metadata.optString("id").ifEmpty { device.id }, name = metadata.optString("name").ifEmpty { Build.MODEL })
        val legacy = settings.legacyArtistCovers()
        // 常规冷启动表已就绪且无待清理旧缓存时，跳过空写事务，避免阻塞首屏与首次切页的 SQLite 读/触发器同步。
        val needsInit = !meshReplica.active || syncRows.hasRetiredCaches() || meshReplica.needsCachePreparation() || legacy.isNotEmpty()
        if (needsInit) {
            db.withTransaction {
                meshReplica.ensureInitialized(device.id)
                syncRows.pruneRetiredCaches()
                meshReplica.prepareCacheStorage()
                coverChoices.migrate(legacy)
            }
        }
        loaded = true
        groupActive = meshReplica.active
        if (stored == null) saveJournal()
    }

    private suspend fun saveJournal() {
        metadata.put("id", device.id).put("name", device.name).put("state", SyncFormat.stateToJson(previous))
            .put("playlist_ids", ids).put("references", refs).put("history", history)
        val encoded = metadata.toString()
        if (encoded == lastSavedJournal) return
        db.syncJournalDao().write(SyncJournalEntity(content = encoded))
        lastSavedJournal = encoded
    }

    private suspend fun applyPendingRules() {
        if (!metadata.optBoolean("pending_rules")) return
        previous.rules?.value?.let { v ->
            val config = ScanConfig(ArtistSplitConfig(v.artistSeparators.toSet(), v.artistExceptions), v.inferFromFileName,
                runCatching { FileNameFormat.valueOf(v.fileNameFormat) }.getOrDefault(FileNameFormat.ARTIST_TITLE),
                v.legacyCharset?.let { runCatching { Charset.forName(it) }.getOrNull() })
            if (settings.current().scan != config) { settings.setScanConfig(config); scanner.rebuildArtists() }
        }
        metadata.remove("pending_rules")
        saveJournal()
    }

    private fun reference(key: String, roots: List<BackupRefs.Root>): String {
        if (key.startsWith("foreign:")) return key.removePrefix("foreign:")
        val found = lan.reference(key) ?: BackupRefs.refOf(key, roots)
        if (found != null) refs.put(key, found)
        return found ?: refs.optString(key, key)
    }

    private suspend fun capture(
        folders: List<LibraryFolderEntity>,
        excludeTrackKeys: Set<String> = emptySet(),
        canonical: (String) -> String,
    ): SyncState {
        val now = System.currentTimeMillis()
        val roots = folders.map { BackupRefs.Root(it.volumeName, it.relativePath) }
        val currentLists = db.playlistDao().all().associate { p ->
            val key = p.id.toString()
            val uid = ids.optString(key).ifEmpty {
                (if (!metadata.optBoolean("initialized")) SyncFormat.legacyUid(p.name) else UUID.randomUUID().toString()).also { ids.put(key, it) }
            }
            val items = db.playlistDao().items(p.id)
                .filter { it.trackKey.startsWith("foreign:") || it.trackKey !in excludeTrackKeys }
                .map { canonical(reference(it.trackKey, roots)) }
            uid to SyncPlaylist(uid, p.name, p.updatedAt, items)
        }
        val deleted = previous.deletedPlaylists.toMutableMap()
        for (uid in previous.playlists.keys - currentLists.keys) deleted[uid] = now
        val scan = settings.current().scan
        val rules = SyncRules(scan.split.separators.sorted(), scan.split.exceptions, scan.inferFromFileName, scan.fileNameFormat.name, scan.legacyCharset?.name())
        val nav = SyncFormat.normalizeNavigation(db.tabDao().all().map { NavRef(it.type, it.ref.takeIf(String::isNotEmpty)) })
        val overrides = previous.tagOverrides.mapValues { it.value.toMutableMap() }.toMutableMap()
        val groupNull = meshReplica.active
        val actual = db.tagDao().overrides()
            .filter { it.trackKey.startsWith("foreign:") || it.trackKey !in excludeTrackKeys }
            .sortedBy { !it.trackKey.startsWith("foreign:") }
            .associate { (canonical(reference(it.trackKey, roots)) to it.dimension) to when {
                it.value != null -> it.value
                groupNull -> null
                it.dimension == "MOOD" -> "NON_SPORT"
                it.dimension == "GENRE" -> "NON_CLASSICAL"
                else -> null
            } }
        val keys = actual.keys + overrides.flatMap { (ref, dims) -> dims.keys.map { ref to it } }
        for ((ref, dim) in keys) {
            val value = actual[ref to dim]
            val old = previous.tagOverrides[ref]?.get(dim)
            overrides.getOrPut(ref) { mutableMapOf() }[dim] = if (old != null && old.value == value) old else Stamped(value, maxOf(now, (old?.updatedAt ?: 0) + 1))
        }
        val offsets = previous.lyricsOffsets.toMutableMap()
        val actualOffsets = db.lyricsDao().allOffsets()
            .filter { it.trackKey.startsWith("foreign:") || it.trackKey !in excludeTrackKeys }
            .sortedBy { !it.trackKey.startsWith("foreign:") }
            .associate { canonical(reference(it.trackKey, roots)) to it.offsetMs }
        for (ref in actualOffsets.keys + offsets.keys) {
            val value = actualOffsets[ref] ?: 0L
            val old = previous.lyricsOffsets[ref]
            offsets[ref] = if (old != null && old.value == value) old else Stamped(value, now)
        }
        return SyncState(
            if (previous.rules?.value == rules) previous.rules else Stamped(rules, if (previous.rules == null) 0 else now),
            if (previous.nav?.value == nav) previous.nav else Stamped(nav, if (previous.nav == null) 0 else now),
            currentLists, deleted, overrides, offsets,
        )
    }

    suspend fun syncNow(forceWrite: Boolean = false, directoryRequested: Boolean = true, incoming: SyncFile? = null, incomingFeatures: JSONObject? = null): Int = withContext(Dispatchers.IO) {
        mutex.withLock {
            try {
                ensureLoaded()
                if(groupActive && incoming == null) {
                    meshFrameUnlocked { true }
                    return@withLock 0
                }
                val directory = directoryRequested && directoryEnabled
                applyPendingRules()
                if (scanner.busy.value) { if(incoming!=null) error("Library scan busy; retry user-data exchange"); return@withLock 0 }
                val folders = db.folderDao().all()
                if (folders.isEmpty() && incoming==null && directory) return@withLock 0
                val roots = folders.map { BackupRefs.Root(it.volumeName, it.relativePath) }
                val tracks = db.trackDao().allSyncInfo()
                val refToKey = tracks.map { reference(it.trackKey, roots).lowercase() to it.trackKey }.groupBy { it.first }
                    .filterValues { it.size == 1 }.mapValues { it.value.single().second }
                val matcher = BackupRefs.Matcher(refToKey)
                fun match(ref: String) = matcher.match(ref.replace('\\', '/').lowercase())
                fun canonical(ref: String) = match(ref)?.let { reference(it, roots) } ?: ref
                val remotes = mutableListOf<SyncFile>()
                incoming?.let { remotes += it.copy(state = SyncMerge.normalizeReferences(it.state, ::canonical)) }
                if(directory) File(context.filesDir, "lan-inbox.json").takeIf { it.exists() }?.let { file ->
                    StreamingIo.readFileUtf8Limited(file, MAX_SYNC_FILE_BYTES)?.let(SyncFormat::parse)?.let { f -> remotes += f.copy(state = SyncMerge.normalizeReferences(f.state, ::canonical)) }
                }
                for (folder in if(directory) folders else emptyList()) {
                    val files = tree.list(folder, DocumentTree.appPath(folder, "sync")).filter { it.name.endsWith(".json") && !it.name.endsWith(".features.json") }
                    for (file in files) {
                        val text = tree.readLimited(folder, file.documentId, 32_000_000)?.toString(Charsets.UTF_8) ?: continue
                        SyncFormat.parse(text)?.let { f -> remotes += f.copy(state = SyncMerge.normalizeReferences(f.state, ::canonical)) }
                    }
                    if (files.isEmpty()) {
                        val appDir = tree.findChild(folder, folder.treeDocumentId, DocumentTree.APP_DIR)
                        val old = appDir?.let { tree.findChild(folder, it.documentId, "backup.json") }
                        old?.let { tree.readLimited(folder, it.documentId, 32_000_000)?.toString(Charsets.UTF_8)?.let(SyncFormat::parseLegacy)?.let(remotes::add) }
                    }
                }
                _devices.value = SyncMerge.latestPerDevice(remotes, device.id).map { it.device.name to it.writtenAt }
                if (!metadata.optBoolean("initialized") && previous.playlists.isEmpty() && db.playlistDao().all().isEmpty() && remotes.any { it.device.id != device.id }) {
                    if (!restoreDismissed) _offer.value = true
                    return@withLock 0
                }
                // Capture and apply share Room's transaction so UI edits cannot be lost while reading remote files.
                val result = db.withTransaction {
                    previous = SyncMerge.normalizeReferences(previous, ::canonical)
                    val local = capture(folders, canonical = ::canonical)
                    val merged = SyncMerge.merge(local, remotes, device.id, System.currentTimeMillis())
                    apply(merged, ::match)
                    if (merged.state.rules?.value != local.rules?.value) metadata.put("pending_rules", true)
                    previous = merged.state
                    metadata.put("initialized", true)
                    saveJournal()
                    merged
                }
                applyPendingRules()
                val stateText = SyncFormat.stateToJson(previous).toString()
                val bytes = SyncFormat.toJson(SyncFile(device, System.currentTimeMillis(), previous)).toString(2).toByteArray()
                var written = 0
                for (folder in if(directory) folders else emptyList()) {
                    val exists = tree.list(folder, DocumentTree.appPath(folder, "sync")).any { it.name == SyncFormat.fileName(device.id) }
                    if (forceWrite || stateText != lastWritten[folder.id] || !exists) if (write(folder, SyncFormat.fileName(device.id), bytes)) { lastWritten[folder.id] = stateText; written++ }
                }
                shareFeatures(if(directory) folders else emptyList(), tracks, roots, ::match, incomingFeatures)
                if (result.changes.isNotEmpty()) tags.recomputeAll()
                _status.value = if (result.changes.isEmpty()) context.getString(R.string.sync_done) else result.changes.groupBy { it.deviceName }.entries.joinToString("; ") { context.getString(R.string.sync_changes, it.key, it.value.size) }
                written
            } catch (e: CancellationException) { loaded = false; throw e }
            catch (e: Exception) { loaded = false; Log.w("SyncService", "同步失败", e); _status.value = context.getString(R.string.sync_failed, e.message.orEmpty()); if(incoming!=null) throw e; 0 }
        }
    }

    private suspend fun apply(
        result: MergeResult,
        match: (String) -> String?,
        preserveLocalPlaylistTracks: Set<String> = emptySet(),
    ): Boolean {
        var modified = false
        val now = System.currentTimeMillis()
        for (old in result.replaced) history.put(JSONObject().put("at", now).put("from", old.deviceName)
            .put("playlist", SyncFormat.stateToJson(SyncState(playlists = mapOf(old.old.uid to old.old))).getJSONArray("playlists").getJSONObject(0)))
        for (i in history.length() - 1 downTo 0) if (now - history.getJSONObject(i).getLong("at") > 30L * 86400000) history.remove(i)
        val existing = db.playlistDao().all().associateBy { ids.optString(it.id.toString()) }
        for ((uid, p) in result.state.playlists) {
            val mine = existing[uid]
            val id = mine?.id ?: db.playlistDao().insert(PlaylistEntity(name = p.name, createdAt = now, updatedAt = p.updatedAt)).also {
                ids.put(it.toString(), uid)
                modified = true
            }
            val currentKeys = db.playlistDao().items(id).map { it.trackKey }
            val keys = p.items.map { match(it) ?: "foreign:$it" }.toMutableList()
            if (preserveLocalPlaylistTracks.isNotEmpty()) {
                for (localKey in currentKeys) {
                    if (!localKey.startsWith("foreign:") && localKey in preserveLocalPlaylistTracks && localKey !in keys) {
                        keys += localKey
                    }
                }
            }
            if (mine == null || mine.updatedAt != p.updatedAt || currentKeys != keys) {
                db.playlistDao().rename(id, p.name, p.updatedAt)
                db.playlistDao().clearItems(id)
                db.playlistDao().insertItems(keys.mapIndexed { i, key -> PlaylistItemEntity(playlistId = id, position = i, trackKey = key) })
                modified = true
            }
        }
        for ((uid, at) in result.state.deletedPlaylists) existing[uid]?.takeIf { it.updatedAt <= at }?.let {
            db.playlistDao().delete(it.id)
            modified = true
        }
        result.state.nav?.let { n ->
            val current = db.tabDao().all()
            val normalized = SyncFormat.normalizeNavigation(n.value)
            if (current.map { NavRef(it.type, it.ref.takeIf(String::isNotEmpty)) } != normalized) {
                current.map { it.type }.distinct().forEach { db.tabDao().deleteType(it) }
                db.tabDao().insert(normalized.mapIndexed { i, v -> PinnedTabEntity(type = v.type, ref = v.ref.orEmpty(), position = i) })
                modified = true
            }
        }
        val existingOverrides = db.tagDao().overrides().associateBy { it.trackKey to it.dimension }
        for ((ref, dims) in result.state.tagOverrides) for ((dim, stamp) in dims) {
            val key = match(ref) ?: "foreign:$ref"
            val old = existingOverrides[key to dim]
            if (stamp.value == null) {
                if (old != null) { db.tagDao().clearOverride(key, dim); modified = true }
            } else if (old?.value != stamp.value) {
                db.tagDao().setOverride(TagOverrideEntity(key, dim, stamp.value))
                modified = true
            }
            if (key != "foreign:$ref" && existingOverrides.containsKey("foreign:$ref" to dim)) {
                db.tagDao().clearOverride("foreign:$ref", dim)
                modified = true
            }
        }
        for (o in existingOverrides.values) if (o.trackKey.startsWith("foreign:") && match(o.trackKey.removePrefix("foreign:")) != null) {
            db.tagDao().clearOverride(o.trackKey, o.dimension)
            modified = true
        }
        val existingOffsets = db.lyricsDao().allOffsets().associateBy { it.trackKey }
        for ((ref, stamp) in result.state.lyricsOffsets) {
            val key = match(ref) ?: "foreign:$ref"
            if (existingOffsets[key]?.offsetMs != stamp.value) {
                db.lyricsDao().setOffset(LyricsOffsetEntity(key, stamp.value))
                modified = true
            }
            if (key != "foreign:$ref" && existingOffsets.containsKey("foreign:$ref")) {
                db.lyricsDao().clearOffset("foreign:$ref")
                modified = true
            }
        }
        for (o in existingOffsets.values) if (o.trackKey.startsWith("foreign:") && match(o.trackKey.removePrefix("foreign:")) != null) {
            db.lyricsDao().clearOffset(o.trackKey)
            modified = true
        }
        return modified
    }

    private fun write(folder: LibraryFolderEntity, name: String, bytes: ByteArray): Boolean {
        val dir = tree.appDirectory(folder, "sync") ?: return false
        val tmpName = "$name.tmp"
        tree.findChild(folder, dir, tmpName)?.let { tree.delete(folder, it.documentId) }
        val tmp = tree.create(folder, dir, "application/octet-stream", tmpName) ?: return false
        if (tmp.name != tmpName || !tree.write(folder, tmp.documentId, bytes)) return false
        val current = tree.findChild(folder, dir, name)
        if (current != null) {
            tree.findChild(folder, dir, "$name.prev")?.let { tree.delete(folder, it.documentId) }
            if (!tree.rename(folder, current.documentId, "$name.prev")) { tree.delete(folder, tmp.documentId); return false }
        }
        if (tree.rename(folder, tmp.documentId, name)) return true
        // Restore the original name if a provider fails the second rename.
        tree.findChild(folder, dir, "$name.prev")?.let { tree.rename(folder, it.documentId, name) }
        return false
    }

    private suspend fun shareFeatures(folders: List<LibraryFolderEntity>, tracks: List<TrackSyncInfo>, roots: List<BackupRefs.Root>, match: (String) -> String?, incoming: JSONObject? = null, export: Boolean = false, notify: Boolean = true): JSONObject {
        if(folders.isEmpty() && incoming==null && !export) return JSONObject()
        val byKey = tracks.associateBy { it.trackKey }
        var imported = false
        val featureInputs = folders.flatMap { folder -> tree.list(folder, DocumentTree.appPath(folder, "sync")).filter { it.name.endsWith(".features.json") && it.name != SyncFormat.featuresFileName(device.id) }
            .mapNotNull { file -> runCatching { JSONObject(tree.readLimited(folder, file.documentId, 32_000_000)?.toString(Charsets.UTF_8) ?: "") }.getOrNull() } }.toMutableList()
        incoming?.let(featureInputs::add)
        if(incoming==null) File(context.filesDir, "lan-inbox.features.json").takeIf { it.exists() }?.let { file -> runCatching { StreamingIo.readFileUtf8Limited(file, MAX_SYNC_FILE_BYTES)?.let(::JSONObject) }.getOrNull()?.let(featureInputs::add) }
        for (json in featureInputs) {
            if (json.optInt("format") != 2 || json.optInt("analyzer_version") != TagRepository.ANALYZER_VERSION) continue
            val items = json.optJSONObject("items") ?: continue
            for (ref in items.keys()) {
                val t = match(ref)?.let(byKey::get) ?: continue
                val item = items.optJSONObject(ref) ?: continue
                if (!cacheTrackMatches(t.size, t.durationMs, t.startMs ?: 0L, t.cueTrackNo != null, item.optLong("size"), item.optLong("duration_ms"), item.optLong("start_ms", t.startMs ?: 0L))) continue
                val old = db.tagDao().features(t.trackKey)
                if (old != null && old.complete() && old.analyzerVersion == TagRepository.ANALYZER_VERSION && old.signature == "${t.dateModified}:${t.size}") continue
                val f = item.optJSONObject("features") ?: continue
                val evidence = f.optString("analysis_evidence").takeIf { AnalysisEvidence.parse(it)?.let { evidence -> evidence.contract == TagRepository.ANALYZER_VERSION && evidence.complete } == true } ?: continue
                if (listOf("vocal_score", "classical_score", "calm_level", "energy_level", "orchestra_level")
                    .any { f.isNull(it) || !f.optDouble(it).isFinite() }) continue
                fun number(key: String): Double? = if (!f.has(key) || f.isNull(key)) null else f.optDouble(key).takeIf(Double::isFinite)
                db.tagDao().saveFeatures(TrackFeaturesEntity(t.trackKey, "${t.dateModified}:${t.size}", TagRepository.ANALYZER_VERSION,
                    number("bpm"), number("bpm_confidence") ?: 0.0, number("loudness") ?: -70.0, number("loudness_range") ?: 0.0,
                    number("onset_rate") ?: 0.0, number("centroid_hz") ?: 0.0, number("low_ratio") ?: 0.0, System.currentTimeMillis(), false,
                    number("vocal_score"), number("classical_score"), number("calm_level"), number("energy_level"), number("orchestra_level"), evidence, 1))
                imported = true
            }
        }
        if (imported && notify) tags.recomputeAll()
        if(folders.isEmpty() && !export) return JSONObject()
        val items = JSONObject()
        for (f in db.tagDao().allFeatures().filter { it.complete() && it.analyzerVersion == TagRepository.ANALYZER_VERSION }) {
            val t = byKey[f.trackKey] ?: continue
            if (f.signature != "${t.dateModified}:${t.size}") continue
            val data = JSONObject().put("bpm", f.bpm ?: JSONObject.NULL).put("bpm_confidence", f.bpmConfidence).put("loudness", f.loudness)
                .put("loudness_range", f.loudnessRange).put("onset_rate", f.onsetRate).put("centroid_hz", f.centroidHz).put("low_ratio", f.lowRatio)
                .put("vocal_score", f.vocalScore ?: JSONObject.NULL).put("classical_score", f.classicalScore ?: JSONObject.NULL)
                .put("calm_level", f.calmLevel ?: JSONObject.NULL).put("energy_level", f.energyLevel ?: JSONObject.NULL).put("orchestra_level", f.orchestraLevel ?: JSONObject.NULL)
                .put("analysis_evidence", f.analysisEvidence).put("analysis_attempts", f.analysisAttempts)
            items.put(reference(t.trackKey, roots), JSONObject().put("size", t.size).put("duration_ms", t.durationMs).put("features", data))
        }
        val text = JSONObject().put("format", 2).put("analyzer_version", TagRepository.ANALYZER_VERSION).put("items", items).toString()
        for (folder in folders) {
            val name = SyncFormat.featuresFileName(device.id)
            if (lastFeatures[folder.id] != text || tree.list(folder, DocumentTree.appPath(folder, "sync")).none { it.name == name })
                if (write(folder, name, text.toByteArray())) lastFeatures[folder.id] = text
        }
        return JSONObject(text)
    }

    suspend fun renameDevice(name: String) = withContext(Dispatchers.IO) { mutex.withLock { ensureLoaded(); device = device.copy(name = name.trim().ifEmpty { Build.MODEL }); lastWritten.clear(); saveJournal() } }
    suspend fun lanDeviceId(): String = mutex.withLock { ensureLoaded(); device.id }
    suspend fun exportLan(includeFeatures: Boolean = true): JSONObject = withContext(Dispatchers.IO) {
        mutex.withLock {
            ensureLoaded()
            if(groupActive)throw GroupSyncException("upgrade_required")
            val folders = db.folderDao().all()
            val state = capture(folders) { it }
            val result = JSONObject().put("state", SyncFormat.toJson(SyncFile(device, System.currentTimeMillis(), state)))
            val roots=folders.map { BackupRefs.Root(it.volumeName,it.relativePath) }
            result.getJSONObject("state").put("vocal_languages", LanguageExchange(db).export { reference(it, roots) })
            if(includeFeatures) result.put("features",shareFeatures(emptyList(),db.trackDao().allSyncInfo(),roots,{ null },export=true))
            saveJournal()
            result
        }
    }
    suspend fun acceptLan(payload: JSONObject) = withContext(Dispatchers.IO) {
        val state=SyncFormat.parse(payload.getJSONObject("state").toString()) ?: error("Invalid LAN state")
        mutex.withLock { ensureLoaded(); metadata.put("initialized",true); saveJournal() }
        syncNow(directoryRequested=false,incoming=state,incomingFeatures=payload.optJSONObject("features"))
        mutex.withLock {
            val roots = db.folderDao().all().map { BackupRefs.Root(it.volumeName,it.relativePath) }
            val references = db.trackDao().allTrackKeys().groupBy { reference(it,roots).lowercase() }
                .filterValues { it.size == 1 }.mapValues { it.value.single() }
            val matcher = BackupRefs.Matcher(references)
            LanguageExchange(db).accept(payload.getJSONObject("state").optJSONObject("vocal_languages")) { matcher.match(it.lowercase()) }
        }
    }
    private val adapterSettings=context.getSharedPreferences("sync-adapter",Context.MODE_PRIVATE)
    val directoryEnabled get()=!groupActive && adapterSettings.getBoolean("legacy_directory",true)
    fun setDirectoryEnabled(enabled: Boolean) { check(!enabled || !groupActive) { "Group sync requires format 3" };adapterSettings.edit().putBoolean("legacy_directory",enabled).apply() }

    internal suspend fun <T> meshFrame(operation: suspend (MeshReplica) -> T): T = withContext(Dispatchers.IO) {
        mutex.withLock { ensureLoaded(); meshFrameUnlocked(operation = operation) }
    }
    /** Lightweight protocol step inside the replica transaction without re-scanning all library projections. */
    internal suspend fun <T> meshProtocolStep(operation: suspend (MeshReplica) -> T): T = withContext(Dispatchers.IO) {
        mutex.withLock {
            ensureLoaded()
            try {
                val result = db.withTransaction {
                    if (!meshReplica.active) meshReplica.ensureInitialized(device.id)
                    operation(meshReplica)
                }
                groupActive = meshReplica.active
                result
            } catch (exception: Exception) {
                loaded = false
                throw exception
            }
        }
    }
    /** Applies incoming pull pages without re-capturing all local projections on every 200-row page. */
    internal suspend fun <T> meshReceiveStep(captureLocal: Boolean = false, operation: suspend (MeshReplica) -> T): T = withContext(Dispatchers.IO) {
        mutex.withLock { ensureLoaded(); meshFrameUnlocked(captureLocal = captureLocal, operation = operation) }
    }
    suspend fun groupStatus(): JSONObject = withContext(Dispatchers.IO) { mutex.withLock {
        ensureLoaded()
        (if (meshReplica.active) meshReplica.info().put("joined", true) else JSONObject().put("joined", false))
            .put("mode", "mesh")
            .put("folderPlaybackProtocol", 1)
    } }
    private fun canonicalMeshReference(value: String): String {
        val mappings = lan.mappings().filter { LanMappingTargets.isCurrent(it) }
        var reference = value
        var peerId = ""
        if (reference.startsWith("peer:")) {
            val slash = reference.indexOf('/', 5)
            if (slash > 5) {
                peerId = reference.substring(5, slash)
                reference = reference.substring(slash + 1)
            }
        }
        if (reference.startsWith("root:")) {
            val slash = reference.indexOf('/', 5)
            if (slash > 5) {
                val rootId = reference.substring(5, slash)
                val mapping = mappings.firstOrNull {
                    it.optString("rootId") == rootId && (peerId.isEmpty() || it.optString("peerId") == peerId)
                }
                val collection = mapping?.optString("collectionId")?.ifEmpty { rootId } ?: rootId
                return "collection:$collection" + reference.substring(slash)
            }
        }
        return if (BackupRefs.isManagedReference(reference)) reference else "device:${device.id}/$reference"
    }
    internal suspend fun forgetCollectionProjection(collectionId: String) = withContext(Dispatchers.IO) { mutex.withLock {
        if (collectionId.isEmpty()) return@withLock
        ensureLoaded()
        db.withTransaction {
            if (meshReplica.active) meshReplica.forgetCollectionProjection(collectionId)
        }
        groupLibrarySignatures = null
    } }

    internal suspend fun reapplyCollectionFolderPlayback(collectionId: String) = withContext(Dispatchers.IO) { mutex.withLock {
        if (collectionId.isEmpty()) return@withLock
        ensureLoaded()
        db.withTransaction {
            if (meshReplica.active) meshReplica.reapplyCollectionFolderPlayback(collectionId)
        }
        groupLibrarySignatures = null
    } }

    internal suspend fun bindGroupMapping(mapping: JSONObject) = withContext(Dispatchers.IO) { mutex.withLock {
        ensureLoaded()
        meshFrameUnlocked { true }
        val roots = db.folderDao().all().map { BackupRefs.Root(it.volumeName, it.relativePath) }
        val rows = GroupSqlRows(db)
        db.withTransaction {
            for (trackKey in db.trackDao().allTrackKeys()) {
                val raw = reference(trackKey, roots)
                val old = if (BackupRefs.isManagedReference(raw)) canonicalMeshReference(raw) else "device:${device.id}/local:$trackKey"
                rows.put("binding-references", trackKey, JSONObject().put("reference", old).toString())
            }
            metadata.put("group_pending_binding", mapping); saveJournal()
        }
        lan.saveMapping(mapping)
        meshFrameUnlocked { true }
    } }
    private data class FeatureSeedCache(
        val row: com.tinyfish.jeekmusic.data.db.TrackFeaturesEntity,
        val size: Long,
        val durationMs: Long,
        val startMs: Long,
        val suffix: String,
        val canonicalPayload: String,
    )
    private val featureSeedCache = HashMap<String, FeatureSeedCache>()

    private suspend fun <T> meshFrameUnlocked(captureLocal: Boolean = true, operation: suspend (MeshReplica) -> T): T {
        try {
            return meshFrameAttempt(captureLocal, operation)
        } catch (error: android.database.sqlite.SQLiteException) {
            if (loaded || error !is android.database.sqlite.SQLiteFullException &&
                error !is android.database.sqlite.SQLiteBlobTooBigException &&
                error !is android.database.sqlite.SQLiteConstraintException) throw error
            // Restore the rolled-back journal before retrying durable changes once.
            skipCacheWrites = true
            try {
                ensureLoaded()
                return meshFrameAttempt(captureLocal, operation)
            } finally {
                skipCacheWrites = false
            }
        }
    }

    private suspend fun <T> meshFrameAttempt(captureLocal: Boolean, operation: suspend (MeshReplica) -> T): T {
        applyPendingRules()
        val pendingBinding = metadata.optJSONObject("group_pending_binding")
        if (pendingBinding != null) lan.saveMapping(pendingBinding)
        val folders = db.folderDao().all()
        val roots = folders.map { BackupRefs.Root(it.volumeName, it.relativePath) }
        val foldersById = folders.associateBy { it.id }
        val syncedFolderCollections = buildSyncedFolderCollections(folders)
        val collectionToFolder = syncedFolderCollections.entries.associate { (folderId, cid) -> cid to foldersById[folderId] }
            .filterValues { it != null }.mapValues { it.value!! }
        var historicalMap = emptyMap<String, String>()
        fun canonical(value: String): String = canonicalMeshReference(value).let { historicalMap[it] ?: historicalMap[value] ?: it }
        val tracks = db.trackDao().allSyncInfo()
        val byKey = tracks.associateBy { it.trackKey }
        val unsyncedTrackKeys = tracks
            .filter { !lan.isTrackInSyncedFolder(it.trackKey) }
            .map { it.trackKey }
            .toSet()
        val folderFrame = if (captureLocal) folderArt.frame(byKey.keys) else null
        val librarySignatures = tracks.map { "${it.trackKey}:${it.size}:${it.dateModified}:${it.durationMs}:${it.startMs}" }
        val references = tracks
            .filter { it.trackKey !in unsyncedTrackKeys }
            .associate { track ->
                val reference = reference(track.trackKey, roots)
                track.trackKey to if (BackupRefs.isManagedReference(reference)) canonical(reference) else "device:${device.id}/local:${track.trackKey}"
            }
        val index = references.entries.groupBy { it.value }.filterValues { it.size == 1 }.mapValues { it.value.single().key }
        val bindingRows = GroupSqlRows(db)
        if (pendingBinding != null) {
            val moves = mutableMapOf<String, String>()
            var after = ""
            while (true) {
                val page = bindingRows.scan("binding-references", after)
                for (row in page) references[row.key]?.let { next -> val old = JSONObject(row.value).getString("reference"); if (old != next) moves[old] = next }
                if (page.isEmpty()) break; after = page.last().key
            }
            historicalMap = moves
        }
        fun cachedFeatureSeed(row: TrackFeaturesEntity, track: TrackSyncInfo): Pair<String, String> {
            val startMs = track.startMs ?: 0L
            val cached = featureSeedCache[row.trackKey]
            if (cached != null && cached.row == row && cached.size == track.size && cached.durationMs == track.durationMs && cached.startMs == startMs) {
                return cached.suffix to cached.canonicalPayload
            }
            val payload = JSONObject()
                .put("analyzer_version", row.analyzerVersion)
                .put("size", track.size)
                .put("duration_ms", track.durationMs)
                .put("start_ms", startMs)
                .put("features", featureJson(row))
            val nextSuffix = "${row.analyzerVersion}:${track.size}:${track.durationMs}:$startMs"
            val nextCanonical = GroupUserData.canonical(payload)
            featureSeedCache[row.trackKey] = FeatureSeedCache(row, track.size, track.durationMs, startMs, nextSuffix, nextCanonical)
            return nextSuffix to nextCanonical
        }
        // 在开启 Room 写事务之前预热所有特征 JSON 规范化缓存，把最耗时的纯 CPU 序列化移出 SQLite 写锁区间。
        if (captureLocal) {
            for (row in db.tagDao().allFeatures()) {
                if (!row.complete() || row.analyzerVersion != TagRepository.ANALYZER_VERSION) continue
                val track = byKey[row.trackKey] ?: continue
                if (row.signature != "${track.dateModified}:${track.size}") continue
                cachedFeatureSeed(row, track)
            }
        }
        fun match(value: String) = index[value] ?: index[canonical(value)]
        suspend fun projection(): SyncState {
            val captured = capture(folders, excludeTrackKeys = unsyncedTrackKeys, canonical = ::canonical)
            return if (metadata.optBoolean("pending_rules")) captured.copy(rules = previous.rules) else captured
        }
        suspend fun resolveForeignFolderPlaybacks() {
            for (row in db.folderPlaybackDao().all()) {
                if (!row.trackKey.startsWith("foreign:")) continue
                val foreignRef = row.trackKey.removePrefix("foreign:")
                val folder = foldersById[row.folderId]
                val cid = syncedFolderCollections[row.folderId]
                val matched = match(foreignRef) ?: if (folder != null && cid != null) {
                    val prefix = "collection:$cid/"
                    if (foreignRef.startsWith(prefix)) findTrackKeyInFolder(folder, foreignRef.removePrefix(prefix), byKey) else null
                } else null
                if (matched != null) {
                    db.folderPlaybackDao().upsert(row.copy(trackKey = matched))
                }
            }
        }
        suspend fun addFolderPlaybackSeeds(result: MutableMap<String, GroupSeed>) {
            if (syncedFolderCollections.isEmpty()) return
            for (row in db.folderPlaybackDao().all()) {
                val cid = syncedFolderCollections[row.folderId] ?: continue
                val folder = foldersById[row.folderId] ?: continue
                val dir = com.tinyfish.jeekmusic.playback.FolderPlaybackPaths.normalizeDir(row.dir)
                val key = GroupUserData.FOLDER_PLAYBACK_PREFIX + "collection:$cid/$dir"
                if (!GroupUserData.validFolderPlaybackKey(key)) continue
                val folderRefPrefix = "collection:$cid/$dir"
                val relTrack = if (row.trackKey.startsWith("foreign:")) {
                    val foreignRef = row.trackKey.removePrefix("foreign:")
                    if (foreignRef.startsWith(folderRefPrefix)) foreignRef.removePrefix(folderRefPrefix) else null
                } else if (row.trackKey in byKey) {
                    val folderPrefix = "${folder.volumeName}:${folder.relativePath}"
                    if (row.trackKey.startsWith(folderPrefix)) {
                        val relFromRoot = row.trackKey.removePrefix(folderPrefix)
                        if (dir.isEmpty()) relFromRoot
                        else if (relFromRoot.startsWith(dir, ignoreCase = true)) relFromRoot.substring(dir.length)
                        else null
                    } else null
                } else null
                if (relTrack.isNullOrEmpty() || !GroupUserData.isCoverReference(folderRefPrefix + relTrack)) continue
                result[key] = GroupSeed(GroupUserData.formatFolderPlaybackPayload(relTrack, row.positionMs), row.updatedAt)
            }
        }
        suspend fun applyFolderPlaybackMutation(mutation: GroupMutation) {
            val (cid, dir) = GroupUserData.tryParseFolderPlaybackKey(mutation.key) ?: return
            val folder = collectionToFolder[cid] ?: return
            val remoteStamp = mutation.version.clock.physicalMs
            val existing = db.folderPlaybackDao().get(folder.id, dir)
            if (existing != null && existing.updatedAt > remoteStamp) return
            if (mutation.payload == null) {
                if (existing != null) db.folderPlaybackDao().delete(folder.id, dir)
                return
            }
            val (relTrack, posMs) = GroupUserData.tryParseFolderPlaybackPayload(mutation.payload) ?: return
            val fullRef = "collection:$cid/$dir$relTrack"
            val matched = match(fullRef) ?: findTrackKeyInFolder(folder, dir + relTrack, byKey)
            val trackKey = matched ?: "foreign:$fullRef"
            if (existing != null && existing.trackKey == trackKey && existing.positionMs == posMs && existing.updatedAt == remoteStamp) return
            db.folderPlaybackDao().upsert(FolderPlaybackEntity(folder.id, dir, trackKey, posMs, remoteStamp))
        }
        suspend fun seeds(): Map<String, GroupSeed> {
            val state = SyncFormat.stateToJson(projection())
            state.put("vocal_languages", LanguageExchange(db).export { if (it in unsyncedTrackKeys) null else references[it] ?: canonical(reference(it, roots)) })
            val result = GroupUserData.flatten(state).toMutableMap()
            coverChoices.project(result, references, ::match)
            folderFrame?.let { result.putAll(it.seeds) }
            addFolderPlaybackSeeds(result)
            for (row in db.tagDao().allFeatures().filter { it.complete() && it.analyzerVersion == TagRepository.ANALYZER_VERSION }) {
                val track = byKey[row.trackKey] ?: continue
                val ref = references[track.trackKey] ?: continue
                val expectedSig = "${track.dateModified}:${track.size}"
                if (row.signature != expectedSig) continue
                val (suffix, canonicalPayload) = cachedFeatureSeed(row, track)
                result[GroupUserData.tupleKey("features", ref, suffix)] = GroupSeed(canonicalPayload, row.analyzedAt)
            }
            return result
        }
        var changed = false
        var committed = false
        try {
            val result = db.withTransaction {
                if (!meshReplica.active) meshReplica.ensureInitialized(device.id)
                var capturedSeeds: Map<String, GroupSeed>? = null
                if (captureLocal) {
                    previous = SyncMerge.normalizeReferences(previous, ::canonical)
                    resolveForeignFolderPlaybacks()
                    if (groupLibrarySignatures != librarySignatures || pendingBinding != null) {
                        if (apply(MergeResult(projection(), emptyList(), emptyList()), ::match, unsyncedTrackKeys)) changed = true
                    }
                    if (historicalMap.isNotEmpty()) meshReplica.rebindReferences({ historicalMap[it] ?: it }, seeds())
                    val s = seeds(); capturedSeeds = s; meshReplica.capture(s)
                }
                val result = operation(meshReplica)
                if (captureLocal && (groupLibrarySignatures != librarySignatures || pendingBinding != null)) {
                    meshReplica.reapplyCaches(capturedSeeds) { key ->
                        val kind = if (key.startsWith("language:")) "language" else if (key.startsWith("features:")) "features" else return@reapplyCaches false
                        val rest = key.removePrefix("$kind:")
                        val colon = rest.indexOf(':')
                        val length = if (colon > 0) rest.substring(0, colon).toIntOrNull() else null
                        val body = if (length != null) rest.substring(colon + 1) else ""
                        length != null && length > 0 && body.length > length && body[length] == ':' &&
                            (kind != "features" || body.startsWith("${TagRepository.ANALYZER_VERSION}:", length + 1)) &&
                            match(body.substring(0, length)) != null
                    }
                }
                while (true) {
                    val mutations = meshReplica.pendingApply(); if (mutations.isEmpty()) break
                    val (folderPlaybacks, afterFolderPlayback) = mutations.filterNot { GroupUserData.isFolderCover(it.key) }
                        .partition { GroupUserData.isFolderPlayback(it.key) }
                    for (mutation in folderPlaybacks) applyFolderPlaybackMutation(mutation)
                    val (covers, others) = afterFolderPlayback.partition { GroupUserData.isArtistCover(it.key) }
                    for (mutation in covers) coverChoices.apply(mutation, ::match)
                    val nonCacheMutations = others.filterNot { GroupUserData.isCache(it.key) }
                    val cacheMutations = others.filter { GroupUserData.isCache(it.key) }
                    val stamp = if (nonCacheMutations.isNotEmpty()) {
                        val local = projection()
                        val newest = GroupUserData.flatten(SyncFormat.stateToJson(local)).values.maxOfOrNull { it.editedAtMs } ?: 0
                        if (newest >= GroupSyncContract.MAX_INTEGER) throw GroupSyncException("clock_exhausted")
                        maxOf(System.currentTimeMillis(), newest + 1)
                    } else System.currentTimeMillis()
                    if (cacheMutations.isNotEmpty()) {
                        val batch = materializeCacheBatch(cacheMutations, stamp) { ref, size, durationMs, startMs ->
                            val track = match(ref)?.let(byKey::get) ?: return@materializeCacheBatch false
                            cacheTrackMatches(track.size, track.durationMs, track.startMs ?: 0L, track.cueTrackNo != null, size, durationMs, startMs)
                        }
                        if (batch.languageInputs.isNotEmpty()) {
                            LanguageExchange(db).acceptBatch(batch.languageInputs, ::match)
                        }
                        for ((version, items) in batch.featuresByVersion) {
                            shareFeatures(emptyList(), tracks, roots, ::match, JSONObject().put("format", 2).put("analyzer_version", version).put("items", items), notify = false)
                        }
                    }
                    if (nonCacheMutations.isNotEmpty()) {
                        val local = projection()
                        val changes = SyncFormat.stateFromJson(GroupUserData.materialize(nonCacheMutations, stamp))
                        val merged = SyncMerge.merge(local, listOf(SyncFile(SyncDevice("mesh-projection", "同步网络", "mesh", "3"), stamp, changes)), device.id, stamp, retainTombstones = true)
                        apply(merged, ::match, unsyncedTrackKeys)
                        if (changes.rules != null) metadata.put("pending_rules", true)
                        previous = merged.state
                    }
                    meshReplica.projected(seeds(), mutations)
                    if (others.isNotEmpty()) changed = true
                }
                metadata.put("initialized", true)
                if (pendingBinding != null) {
                    while (true) {
                        val page = bindingRows.scan("binding-references"); if (page.isEmpty()) break
                        for (row in page) bindingRows.delete("binding-references", row.key)
                    }
                    metadata.remove("group_pending_binding")
                }
                saveJournal()
                result
            }
            committed = true
            folderFrame?.publish(meshReplica)
            groupActive = meshReplica.active
            if (captureLocal) groupLibrarySignatures = librarySignatures
            if (groupActive) adapterSettings.edit().putBoolean("legacy_directory", false).apply()
            applyPendingRules()
            if (changed) tags.recomputeAll()
            return result
        } catch (exception: Exception) {
            if (!committed) loaded = false
            throw exception
        }
    }

    private fun buildSyncedFolderCollections(folders: List<LibraryFolderEntity>): Map<Long, String> {
        if (folders.isEmpty()) return emptyMap()
        val localEntries = lan.localFolders()
        val disabledCollections = localEntries
            .filter { !it.optBoolean("enabled", true) }
            .mapNotNull { it.optString("collectionId").takeIf(String::isNotEmpty) }
            .toSet()
        val byPath = mutableMapOf<Pair<String, String>, String>()
        for (entry in localEntries) {
            if (!entry.optBoolean("enabled", true)) continue
            val cid = entry.optString("collectionId")
            val vol = entry.optString("volume")
            val rel = com.tinyfish.jeekmusic.playback.FolderPlaybackPaths.normalizeDir(entry.optString("relative"))
            if (cid.isNotEmpty() && vol.isNotEmpty()) byPath[vol to rel] = cid
        }
        for (mapping in lan.mappings()) {
            if (!LanMappingTargets.isCurrent(mapping) || !mapping.optBoolean("enabled", true)) continue
            val cid = mapping.optString("collectionId").ifEmpty { mapping.optString("rootId") }
            if (cid.isEmpty() || cid in disabledCollections) continue
            val vol = mapping.optString("volume")
            val rel = com.tinyfish.jeekmusic.playback.FolderPlaybackPaths.normalizeDir(mapping.optString("relative"))
            if (vol.isNotEmpty()) byPath.putIfAbsent(vol to rel, cid)
        }
        val result = mutableMapOf<Long, String>()
        for (folder in folders) {
            val key = folder.volumeName to com.tinyfish.jeekmusic.playback.FolderPlaybackPaths.normalizeDir(folder.relativePath)
            byPath[key]?.let { result[folder.id] = it }
        }
        return result
    }

    private fun findTrackKeyInFolder(
        folder: LibraryFolderEntity,
        relativeWithOptionalCue: String,
        byKey: Map<String, TrackSyncInfo>,
    ): String? {
        val exact = "${folder.volumeName}:${folder.relativePath}$relativeWithOptionalCue"
        if (exact in byKey) return exact
        val folderPrefix = "${folder.volumeName}:${folder.relativePath}"
        return byKey.keys.firstOrNull { key ->
            key.startsWith(folderPrefix) && key.removePrefix(folderPrefix).equals(relativeWithOptionalCue, ignoreCase = true)
        }
    }
    private fun featureJson(row: TrackFeaturesEntity)=JSONObject()
        .put("bpm",row.bpm ?: JSONObject.NULL).put("bpm_confidence",row.bpmConfidence).put("loudness",row.loudness)
        .put("loudness_range",row.loudnessRange).put("onset_rate",row.onsetRate).put("centroid_hz",row.centroidHz).put("low_ratio",row.lowRatio)
        .put("vocal_score",row.vocalScore ?: JSONObject.NULL).put("classical_score",row.classicalScore ?: JSONObject.NULL)
        .put("calm_level",row.calmLevel ?: JSONObject.NULL).put("energy_level",row.energyLevel ?: JSONObject.NULL).put("orchestra_level",row.orchestraLevel ?: JSONObject.NULL)
        .put("analysis_evidence",row.analysisEvidence).put("analysis_attempts",row.analysisAttempts)
    suspend fun history(): List<Pair<Int, String>> = withContext(Dispatchers.IO) { mutex.withLock { ensureLoaded(); List(history.length()) { it to history.getJSONObject(it).getJSONObject("playlist").getString("name") } } }
    suspend fun restoreHistory(index: Int) = withContext(Dispatchers.IO) {
        mutex.withLock {
            ensureLoaded()
            val item = history.optJSONObject(index)?.optJSONObject("playlist") ?: return@withLock
            val p = SyncFormat.stateFromJson(JSONObject().put("playlists", JSONArray().put(item))).playlists.values.single()
            val restored = p.copy(updatedAt = System.currentTimeMillis())
            val nextPrevious = previous.copy(playlists = previous.playlists + (p.uid to restored))
            val roots = db.folderDao().all().map { BackupRefs.Root(it.volumeName, it.relativePath) }
            val tracks = db.trackDao().allTrackKeys()
            val references = tracks.associate { trackKey ->
                val ref = reference(trackKey, roots)
                trackKey to if (BackupRefs.isManagedReference(ref)) canonicalMeshReference(ref) else "device:${device.id}/local:$trackKey"
            }
            val canonicalIndex = references.entries.groupBy { it.value }.filterValues { it.size == 1 }.mapValues { it.value.single().key }
            val matcher = BackupRefs.Matcher(tracks.associate { reference(it, roots).lowercase() to it })
            fun matchRestored(value: String) = canonicalIndex[value] ?: canonicalIndex[canonicalMeshReference(value)] ?: matcher.match(value.lowercase())
            var committed = false
            try {
                db.withTransaction {
                    apply(MergeResult(nextPrevious, emptyList(), emptyList()), ::matchRestored)
                    previous = nextPrevious
                    saveJournal()
                }
                committed = true
            } catch (exception: Exception) {
                if (!committed) loaded = false
                throw exception
            }
        }
        syncNow()
    }

    internal data class MaterializedCacheBatch(
        val languageInputs: List<JSONObject>,
        val featuresByVersion: Map<Int, JSONObject>,
    )

    companion object {
        private const val MAX_SYNC_FILE_BYTES = 32_000_000

        internal fun materializeCacheBatch(
            cacheMutations: List<GroupMutation>,
            stamp: Long,
            matchesTrack: (ref: String, size: Long, durationMs: Long, startMs: Long) -> Boolean,
        ): MaterializedCacheBatch {
            val languageInputs = mutableListOf<JSONObject>()
            val byVersion = mutableMapOf<Int, JSONObject>()
            for (mutation in cacheMutations) {
                val cache = GroupUserData.materialize(listOf(mutation), stamp)
                cache.optJSONObject("vocal_languages")?.let(languageInputs::add)
                val entries = cache.optJSONArray("analysis_cache")
                if (entries != null) {
                    repeat(entries.length()) { index ->
                        val entry = entries.getJSONObject(index)
                        val ref = entry.getString("reference")
                        if (matchesTrack(ref, entry.getLong("size"), entry.getLong("duration_ms"), entry.getLong("start_ms"))) {
                            val version = entry.getInt("analyzer_version")
                            byVersion.getOrPut(version) { JSONObject() }.put(ref, entry)
                        }
                    }
                }
            }
            return MaterializedCacheBatch(languageInputs, byVersion)
        }

        /**
         * Cross-platform cache matching: whole files (non-CUE) match by exact path + byte size
         * because Windows TagLib and Android MediaStore can diverge by tens of seconds on VBR MP3s
         * without Xing/VBRI headers; CUE sub-tracks share one parent file size so still require
         * exact start_ms and <=1s duration match.
         */
        internal fun cacheTrackMatches(
            trackSize: Long,
            trackDurationMs: Long,
            trackStartMs: Long,
            isCue: Boolean,
            entrySize: Long,
            entryDurationMs: Long,
            entryStartMs: Long,
        ): Boolean {
            if (entrySize != trackSize || entryStartMs != trackStartMs) return false
            if (isCue || trackStartMs > 0L) return kotlin.math.abs(entryDurationMs - trackDurationMs) <= 1000L
            return true
        }
    }
}
