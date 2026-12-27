package com.tinyfish.jeekmusic.data.filter

import com.tinyfish.jeekmusic.data.db.TagDao
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import com.tinyfish.jeekmusic.data.settings.TagFilter
import com.tinyfish.jeekmusic.di.ApplicationScope
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.flatMapLatest
import kotlinx.coroutines.flow.flowOf
import kotlinx.coroutines.flow.flowOn
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.shareIn
import javax.inject.Inject
import javax.inject.Singleton

/**
 * 全局的智能标签筛选（需求 M-6）：标题栏上切换，所有歌曲列表都按它过滤，
 * 保存在设置里，切换标签和重启 App 后保持。四个维度可以同时筛选（同时满足）。
 */
@OptIn(ExperimentalCoroutinesApi::class)
@Singleton
class TagFilterRepository private constructor(
    private val settings: SettingsRepository,
    private val tagDao: TagDao,
    private val languages: LanguageRepository?,
    scope: CoroutineScope?,
    @Suppress("UNUSED_PARAMETER") marker: Unit,
) {
    @Inject constructor(
        settings: SettingsRepository,
        tagDao: TagDao,
        languages: LanguageRepository,
        @ApplicationScope scope: CoroutineScope,
    ) : this(settings, tagDao, languages, scope, Unit)

    constructor(
        settings: SettingsRepository,
        tagDao: TagDao,
        languages: LanguageRepository? = null,
    ) : this(settings, tagDao, languages, null, Unit)

    val filter: Flow<TagFilter> = settings.settings.map { it.tagFilter }.distinctUntilChanged()

    private val filterWithAllowedKeys: Flow<Pair<TagFilter, Set<String>?>> = filter.flatMapLatest { f ->
        val active = f.active
        if (!f.isActive) return@flatMapLatest flowOf(f to null)
        val sources=active.map { tag -> tagDao.observeKeys(tag.dimension.name, tag.name) }.toMutableList()
        if(f.onlyManual) sources.add(tagDao.observeManualKeys())
        if(f.unannotated) sources.add(tagDao.observeUnannotatedKeys())
        if(f.languages.isNotEmpty()) sources.add(languages?.results?.map { results ->
            results.filterValues { result -> f.languages.all(result::matches) }.keys.toList()
        } ?: flowOf(emptyList()))
        combine(sources) { lists ->
            f to lists.map { it.toHashSet() }.reduce { a, b -> a.apply { retainAll(b) } }
        }
    }.distinctUntilChanged().flowOn(Dispatchers.Default).let { flow ->
        if (scope != null) flow.shareIn(scope, SharingStarted.WhileSubscribed(stopTimeoutMillis = 5_000, replayExpirationMillis = 5_000), replay = 1)
        else flow
    }

    /** 当前筛选允许的 track_key（各维度的交集）；null 表示不筛选。分类结果变化（分析完成、手动修正）时自动更新。 */
    val allowedKeys: Flow<Set<String>?> = filterWithAllowedKeys.map { it.second }.distinctUntilChanged()

    /** 等待当前筛选条件对应的允许集合计算完成，避免刚改筛选后读到共享流里缓存的旧结果。 */
    suspend fun awaitCurrentAllowedKeys(): Set<String>? =
        combine(filter, filterWithAllowedKeys) { latest, (computedFor, keys) ->
            if (computedFor == latest) true to keys else false to null
        }.first { it.first }.second

    suspend fun set(filter: TagFilter) = settings.setTagFilter(filter)
}

/** 按 [allowedKeys] 过滤；null 表示不筛选，原样返回。 */
inline fun <T> List<T>.filterByTags(allowedKeys: Set<String>?, key: (T) -> String?): List<T> =
    if (allowedKeys == null) this else filter { item -> key(item)?.let { it in allowedKeys } == true }
