package com.tinyfish.jeekmusic.data.filter

import androidx.room.InvalidationTracker
import com.tinyfish.jeekmusic.data.db.ArtistEntity
import com.tinyfish.jeekmusic.data.db.JeekDatabase
import com.tinyfish.jeekmusic.data.db.SearchDao
import com.tinyfish.jeekmusic.data.db.TrackDao
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.db.TrackSearchEntry
import com.tinyfish.jeekmusic.data.scanner.MediaStoreSource
import com.tinyfish.jeekmusic.data.scanner.SortKeys
import com.tinyfish.jeekmusic.di.ApplicationScope
import com.tinyfish.jeekmusic.util.MemoryTrimRegistry
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicLong
import javax.inject.Inject
import javax.inject.Singleton

/** Search original fields and Han initials, using the same rules for artists and songs. */
class InitialsMatcher(private val keys: SortKeys) {
    class PreparedQuery internal constructor(
        val query: String,
        val matchInitials: Boolean,
    )

    private val cache = ConcurrentHashMap<String, String>()
    // BMP CJK 统一表意文字（0x4E00..0x9FFF）单字首字母缓存：42KB 数组避免万首曲库重复加锁调用 ICU Transliterator。
    private val bmpHanInitials = CharArray(BMP_HAN_END - BMP_HAN_START)
    private val extHanInitials = ConcurrentHashMap<Int, Char>()

    private fun hanInitial(cp: Int): Char {
        if (cp in BMP_HAN_START until BMP_HAN_END) {
            val cached = bmpHanInitials[cp - BMP_HAN_START]
            if (cached != UNSET) return cached
            val resolved = computeHanInitial(cp)
            bmpHanInitials[cp - BMP_HAN_START] = resolved
            return resolved
        }
        return extHanInitials.getOrPut(cp) { computeHanInitial(cp) }
    }

    private fun computeHanInitial(cp: Int): Char =
        keys.sortKey(String(Character.toChars(cp))).firstOrNull()?.takeIf { it in 'a'..'z' } ?: NO_INITIAL

    fun initials(text: String): String {
        if (text.isEmpty() || SortKeys.isPureAscii(text)) return ""
        cache[text]?.let { return it }
        if (cache.size > MAX_TEXT_CACHE_SIZE) cache.clear()
        val computed = buildString {
            var i = 0
            while (i < text.length) {
                val cp = Character.codePointAt(text, i)
                i += Character.charCount(cp)
                if (cp >= 128 && Character.UnicodeScript.of(cp) == Character.UnicodeScript.HAN) {
                    val ch = hanInitial(cp)
                    if (ch != NO_INITIAL) append(ch)
                }
            }
        }
        cache[text] = computed
        return computed
    }

    fun prepare(query: String): PreparedQuery? {
        val q = query.trim().lowercase(Locale.ROOT)
        if (q.isEmpty()) return null
        val matchInitials = q.all { it in 'a'..'z' || it in '0'..'9' }
        return PreparedQuery(q, matchInitials)
    }

    fun matchesField(prepared: PreparedQuery, field: String?): Boolean {
        if (field.isNullOrEmpty()) return false
        if (field.contains(prepared.query, ignoreCase = true)) return true
        return prepared.matchInitials && initials(field).contains(prepared.query)
    }

    fun matches(query: String, vararg fields: String?): Boolean {
        val prepared = prepare(query) ?: return false
        for (field in fields) {
            if (field != null && field.contains(prepared.query, ignoreCase = true)) return true
        }
        if (!prepared.matchInitials) return false
        for (field in fields) {
            if (field != null && initials(field).contains(prepared.query)) return true
        }
        return false
    }

    private companion object {
        const val BMP_HAN_START = 0x4E00
        const val BMP_HAN_END = 0xA000
        const val UNSET = '\u0000'
        const val NO_INITIAL = '\u0001'
        const val MAX_TEXT_CACHE_SIZE = 40_000
    }
}

@Singleton
class LibrarySearch @Inject constructor(
    private val db: JeekDatabase,
    private val dao: SearchDao,
    private val trackDao: TrackDao,
    @param:ApplicationScope private val appScope: CoroutineScope,
    memoryTrimRegistry: MemoryTrimRegistry,
) {
    private val matcher by lazy { InitialsMatcher(SortKeys.android()) }
    private val trackGeneration = AtomicLong(0L)
    private val artistGeneration = AtomicLong(0L)
    private val cacheReady = AtomicBoolean(false)
    @Volatile private var cachedTracks: List<TrackSearchEntry>? = null
    @Volatile private var cachedArtists: List<ArtistEntity>? = null

    init {
        memoryTrimRegistry.register {
            cachedTracks = null
            cachedArtists = null
        }
        appScope.launch(Dispatchers.IO) {
            db.invalidationTracker.addObserver(
                object : InvalidationTracker.Observer(arrayOf("track", "artist")) {
                    override fun onInvalidated(tables: Set<String>) {
                        if ("track" in tables) {
                            trackGeneration.incrementAndGet()
                            cachedTracks = null
                        }
                        if ("artist" in tables) {
                            artistGeneration.incrementAndGet()
                            cachedArtists = null
                        }
                    }
                },
            )
            cacheReady.set(true)
        }
    }

    private suspend fun trackEntries(): List<TrackSearchEntry> {
        cachedTracks?.let { return it }
        val gen = trackGeneration.get()
        val loaded = dao.allTrackSearchEntries()
        if (cacheReady.get() && trackGeneration.get() == gen) {
            cachedTracks = loaded
        }
        return loaded
    }

    private suspend fun allArtists(): List<ArtistEntity> {
        cachedArtists?.let { return it }
        val gen = artistGeneration.get()
        val loaded = dao.allArtists()
        if (cacheReady.get() && artistGeneration.get() == gen) {
            cachedArtists = loaded
        }
        return loaded
    }

    suspend fun tracks(query: String): List<TrackEntity> = withContext(Dispatchers.Default) {
        val q = query.trim()
        if (q.isEmpty()) return@withContext emptyList()
        if (q.all { it.isLetterOrDigit() && it.code < 128 }) {
            val prepared = matcher.prepare(q) ?: return@withContext emptyList()
            val matchedIds = ArrayList<Long>()
            for (entry in trackEntries()) {
                if (entry.fileName.contains(prepared.query, ignoreCase = true) ||
                    matcher.matchesField(prepared, entry.title) ||
                    matcher.matchesField(prepared, entry.artistDisplay) ||
                    matcher.matchesField(prepared, entry.album)
                ) {
                    matchedIds.add(entry.id)
                }
            }
            if (matchedIds.isEmpty()) return@withContext emptyList()
            matchedIds.chunked(SQL_CHUNK).flatMap { trackDao.byIds(it) }
        } else {
            dao.tracks("%" + MediaStoreSource.escapeLike(q) + "%")
        }
    }

    suspend fun artists(query: String, limit: Int): List<ArtistEntity> = withContext(Dispatchers.Default) {
        if (limit <= 0) return@withContext emptyList()
        val prepared = matcher.prepare(query) ?: return@withContext emptyList()
        val result = ArrayList<ArtistEntity>(minOf(limit, 32))
        for (artist in allArtists()) {
            if (matcher.matchesField(prepared, artist.name)) {
                result.add(artist)
                if (result.size >= limit) break
            }
        }
        result
    }

    private companion object {
        const val SQL_CHUNK = 500
    }
}
