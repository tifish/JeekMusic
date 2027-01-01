package com.tinyfish.jeekmusic.ui.components

import androidx.compose.ui.graphics.Color
import androidx.compose.material3.IconButtonDefaults
import androidx.compose.material3.FilterChipDefaults
import androidx.compose.runtime.setValue
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.compositionLocalOf
import androidx.compose.runtime.snapshotFlow
import androidx.compose.runtime.Immutable
import kotlinx.coroutines.flow.first
import androidx.compose.foundation.interaction.collectIsDraggedAsState
import android.os.SystemClock
import com.tinyfish.jeekmusic.data.settings.OnlineSource
import androidx.compose.runtime.collectAsState
import com.tinyfish.jeekmusic.playback.ArtworkVersions
import com.tinyfish.jeekmusic.data.settings.SongSort
import com.tinyfish.jeekmusic.data.settings.TagFilter
import com.tinyfish.jeekmusic.analysis.AnalysisState
import com.tinyfish.jeekmusic.analysis.AnalysisStatus
import com.tinyfish.jeekmusic.analysis.Tag
import com.tinyfish.jeekmusic.analysis.TagDimension
import android.net.Uri
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.clickable
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.RowScope
import androidx.compose.ui.semantics.Role
import androidx.compose.material3.VerticalDivider
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.lazy.LazyListState
import kotlin.math.abs
import androidx.compose.foundation.gestures.scrollBy
import androidx.compose.foundation.gestures.animateScrollBy
import androidx.compose.material3.SmallFloatingActionButton
import androidx.compose.runtime.derivedStateOf
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import kotlinx.coroutines.launch
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.Checkbox
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.pluralStringResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import coil3.compose.AsyncImage
import coil3.compose.LocalPlatformContext
import coil3.request.ImageRequest
import coil3.size.Precision
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.cover.ArtworkRequest
import com.tinyfish.jeekmusic.ui.theme.activeSurface
import com.tinyfish.jeekmusic.ui.theme.rememberedSurface
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.playback.MediaItemMapper

/**
 * 封面；没有封面时显示黑胶唱片占位图。
 * 占位图始终画在下面、图片叠在上面，避免 SubcomposeAsyncImage 在长列表中的子组合开销（docs/design.md §5.7）。
 */
private val TrackRowShape = RoundedCornerShape(14.dp)

@Composable
fun Artwork(uri: Uri?, size: Dp, modifier: Modifier = Modifier, cornerRadius: Dp = 10.dp) {
    val shape = remember(cornerRadius) { RoundedCornerShape(cornerRadius) }
    Box(
        modifier
            .size(size)
            .clip(shape)
            .background(MaterialTheme.colorScheme.surfaceContainerHighest)
            .border(0.5.dp, MaterialTheme.colorScheme.outlineVariant.copy(alpha = 0.35f), shape),
        contentAlignment = Alignment.Center,
    ) {
        val seed = remember(uri) { uri?.pathSegments?.getOrNull(1)?.hashCode() ?: 0 }
        RecordSleeve(Modifier.fillMaxSize(), centered = true, seed = seed)
        if (uri != null) {
            // App 内歌曲封面通过挂起式 ArtworkFetcher 直连 CoverStore（绕过 ArtworkProvider 的同步阻塞）；
            // 文件夹自定义本地图片等非 track URI 仍走默认 Coil Fetcher。
            // 换过封面的歌曲版本号递增，只有受影响的封面缓存键变化并重新加载（需求 C-3）。
            val context = LocalPlatformContext.current
            val targetPx = with(LocalDensity.current) { size.roundToPx().coerceAtLeast(1) }
            val versions = ArtworkVersions.versions.collectAsState()
            val request by remember(uri, targetPx, context) {
                derivedStateOf {
                    val data = ArtworkRequest.fromUri(uri, versions.value) ?: ArtworkVersions.withVersion(uri, versions.value)
                    ImageRequest.Builder(context)
                        .data(data)
                        .size(targetPx, targetPx)
                        .precision(Precision.INEXACT)
                        .build()
                }
            }
            AsyncImage(
                model = request,
                contentDescription = null,
                contentScale = ContentScale.Crop,
                modifier = Modifier.fillMaxSize(),
            )
        }
    }
}

/**
 * 歌曲列表项（docs/design.md §5.7）。长按或点右侧更多按钮打开"更多"菜单。只接收不可变数据，"正在播放"通过 [isCurrent] 单独传入。
 */
@OptIn(ExperimentalFoundationApi::class)
@Composable
fun TrackRow(
    track: TrackEntity,
    isCurrent: Boolean,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    subtitle: String = trackSubtitle(track),
    showArtwork: Boolean = true,
    leading: (@Composable () -> Unit)? = null,
    selection: TrackSelection? = LocalTrackSelection.current,
    isRemembered: Boolean = false,
    rememberedPositionMs: Long? = null,
) {
    val remembered = isRemembered && !isCurrent
    val highlight = when {
        isCurrent -> MaterialTheme.colorScheme.primary
        remembered -> MaterialTheme.colorScheme.tertiary
        else -> MaterialTheme.colorScheme.onSurface
    }
    val openMenu = LocalTrackMenu.current
    // 多选时（需求 F-10）点击和长按都是选中 / 取消；平时长按或点击右侧按钮打开"更多"菜单
    val selecting = selection?.active == true
    val selected = selection?.isSelected(track.id) == true
    val displaySubtitle = if (remembered) {
        val badge = if (rememberedPositionMs != null && rememberedPositionMs > 0L) {
            stringResource(R.string.remembered_playback_at, formatDuration(rememberedPositionMs))
        } else {
            stringResource(R.string.remembered_playback_mark)
        }
        if (subtitle.isNotEmpty()) "$badge · $subtitle" else badge
    } else {
        subtitle
    }
    Row(
        modifier
            .fillMaxWidth()
            .padding(horizontal = 8.dp, vertical = 1.dp)
            .clip(TrackRowShape)
            // 正在播放的歌整行加柔和圆角底色，一眼就能找到（需求 U-11）；上次播放的歌用独立暖色高亮；选中的用另一种底色
            .background(
                when {
                    selected -> MaterialTheme.colorScheme.secondaryContainer
                    isCurrent -> currentRowColor()
                    remembered -> rememberedRowColor()
                    else -> Color.Transparent
                },
            )
            .then(
                if (!selected && remembered) {
                    Modifier.border(1.dp, MaterialTheme.colorScheme.tertiary.copy(alpha = 0.38f), TrackRowShape)
                } else {
                    Modifier
                },
            )
            .combinedClickable(
                onClick = { if (selecting) selection.toggle(track) else onClick() },
                onLongClick = { if (selecting) selection.toggle(track) else openMenu(track, selection?.let { s -> { s.start(track) } }) },
            )
            .padding(start = 10.dp, end = if (selecting) 12.dp else 4.dp, top = 8.dp, bottom = 8.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        if (selecting) {
            Checkbox(checked = selected, onCheckedChange = null, modifier = Modifier.padding(end = 10.dp))
        }
        when {
            leading != null -> leading()
            showArtwork -> Box {
                val artworkUri = remember(track.id) { MediaItemMapper.artworkUri(track.id) }
                Artwork(artworkUri, 52.dp, cornerRadius = 13.dp)
                when {
                    isCurrent -> NowPlayingMark(52.dp, 13.dp)
                    remembered -> RememberedPlaybackMark(52.dp, 13.dp)
                }
            }
        }
        Spacer(Modifier.width(12.dp))
        Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(2.dp)) {
            Text(
                track.title,
                maxLines = 2,
                overflow = TextOverflow.Ellipsis,
                color = highlight,
                fontWeight = when {
                    isCurrent -> FontWeight.Bold
                    remembered -> FontWeight.SemiBold
                    else -> FontWeight.Medium
                },
                style = MaterialTheme.typography.bodyLarge,
            )
            Text(
                displaySubtitle,
                maxLines = 1,
                overflow = TextOverflow.Ellipsis,
                style = MaterialTheme.typography.bodySmall,
                color = if (remembered) MaterialTheme.colorScheme.tertiary.copy(alpha = 0.85f) else MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
        Spacer(Modifier.width(8.dp))
        Text(
            formatDuration(track.durationMs),
            style = MaterialTheme.typography.labelSmall,
            color = MaterialTheme.colorScheme.onSurfaceVariant,
        )
        if (!selecting) {
            IconButton(
                onClick = { openMenu(track, selection?.let { s -> { s.start(track) } }) },
                modifier = Modifier.size(40.dp),
            ) {
                Icon(
                    painterResource(R.drawable.ic_more_vert),
                    contentDescription = stringResource(R.string.action_more),
                    modifier = Modifier.size(18.dp),
                    tint = MaterialTheme.colorScheme.onSurfaceVariant.copy(alpha = 0.7f),
                )
            }
        }
    }
}

/** 成对的列表操作共用一块浅底，左右两边的触控范围等宽。 */
@Composable
internal fun ListActionBar(modifier: Modifier = Modifier, content: @Composable RowScope.() -> Unit) {
    Row(
        modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 8.dp)
            .clip(RoundedCornerShape(14.dp))
            .background(MaterialTheme.colorScheme.surfaceContainer),
        verticalAlignment = Alignment.CenterVertically,
        content = content,
    )
}

@Composable
internal fun RowScope.ListAction(icon: Int, label: String, onClick: () -> Unit, modifier: Modifier = Modifier) {
    Row(
        modifier.weight(1f).clickable(role = Role.Button, onClick = onClick)
            .heightIn(min = 48.dp).padding(horizontal = 6.dp, vertical = 6.dp),
        horizontalArrangement = Arrangement.Center,
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Icon(painterResource(icon), contentDescription = null, tint = MaterialTheme.colorScheme.primary, modifier = Modifier.size(20.dp))
        Spacer(Modifier.width(8.dp))
        Text(label, style = MaterialTheme.typography.labelLarge, maxLines = 2, overflow = TextOverflow.Ellipsis)
    }
}

@Composable
internal fun ListActionDivider() {
    VerticalDivider(Modifier.height(20.dp), color = MaterialTheme.colorScheme.outlineVariant)
}

@Composable
fun PlayShuffleBar(
    onPlayAll: () -> Unit,
    onShuffle: () -> Unit,
    modifier: Modifier = Modifier,
) {
    ListActionBar(modifier) {
        ListAction(R.drawable.ic_play, stringResource(R.string.action_play_all), onPlayAll)
        ListActionDivider()
        ListAction(R.drawable.ic_shuffle, stringResource(R.string.action_shuffle), onShuffle)
    }
}

@Composable
fun trackSubtitle(track: TrackEntity): String {
    val artist = track.artistDisplay.ifEmpty { stringResource(R.string.unknown_artist) }
    return if (track.album.isNullOrEmpty()) artist else "$artist · ${track.album}"
}

/** 标签页内二级页面的标题栏（全局顶栏之下）。 */
@Composable
fun SubScreenHeader(title: String, onBack: () -> Unit, modifier: Modifier = Modifier, subtitle: String? = null, actions: @Composable () -> Unit = {}) {
    Row(
        modifier.fillMaxWidth().padding(start = 4.dp, end = 8.dp, top = 4.dp, bottom = 4.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        IconButton(onClick = onBack) {
            Icon(painterResource(R.drawable.ic_arrow_back), contentDescription = stringResource(R.string.action_back))
        }
        Column(Modifier.weight(1f)) {
            Text(title, style = MaterialTheme.typography.titleLarge, maxLines = 1, overflow = TextOverflow.Ellipsis)
            if (subtitle != null) {
                Text(subtitle, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant, maxLines = 1, overflow = TextOverflow.Ellipsis)
            }
        }
        actions()
    }
}

@Composable
fun SectionHeader(text: String, modifier: Modifier = Modifier) {
    Text(
        text,
        modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 8.dp),
        style = MaterialTheme.typography.labelLarge,
        color = MaterialTheme.colorScheme.primary,
    )
}

@Composable
fun songCount(count: Int): String = pluralStringResource(R.plurals.song_count, count, count)

@Composable
fun CenteredMessage(text: String, modifier: Modifier = Modifier) {
    Box(modifier.fillMaxSize().padding(32.dp), contentAlignment = Alignment.Center) {
        Text(text, color = MaterialTheme.colorScheme.onSurfaceVariant, style = MaterialTheme.typography.bodyMedium)
    }
}

@Composable
fun VerticalSpace(height: Dp) = Spacer(Modifier.height(height))

/**
 * 把第 [index] 项滚动到列表可视区域的正中间（列表开头和结尾处做不到时尽量靠近）。
 * 先按可见条目的平均高度估算偏移量滚过去，到位后再按实际高度微调。
 */
suspend fun LazyListState.scrollToCenter(index: Int, animate: Boolean = true) {
    val info = layoutInfo
    val viewport = info.viewportEndOffset - info.viewportStartOffset
    val itemSize = info.visibleItemsInfo.map { it.size }.average().takeIf { !it.isNaN() }?.toInt() ?: 0
    val estimate = ((viewport - itemSize) / 2).coerceAtLeast(0)
    if (animate) animateScrollToItem(index, -estimate) else scrollToItem(index, -estimate)

    val after = layoutInfo
    val item = after.visibleItemsInfo.firstOrNull { it.index == index } ?: return
    val delta = (item.offset + item.size / 2f) - (after.viewportStartOffset + after.viewportEndOffset) / 2f
    if (abs(delta) < 1f) return
    if (animate) animateScrollBy(delta) else scrollBy(delta)
}

/** 智能标签的名称：运动 / 非运动 / 人声 / 纯音乐 / 古典 / 非古典（需求 M-1）。 */
@Composable
fun tagLabel(tag: Tag): String = stringResource(
    when (tag) {
        Tag.SPORT -> R.string.tab_sport
        Tag.NON_SPORT -> R.string.tag_non_sport
        Tag.VOCAL -> R.string.tag_vocal
        Tag.INSTRUMENTAL -> R.string.tag_instrumental
        Tag.CLASSICAL -> R.string.tag_classical
        Tag.NON_CLASSICAL -> R.string.tag_non_classical
        Tag.CALM -> R.string.tag_calm
        Tag.NON_CALM -> R.string.tag_non_calm
    },
)

@Composable
fun dimensionLabel(dimension: TagDimension): String = stringResource(
    when (dimension) {
        TagDimension.MOOD -> R.string.dim_mood
        TagDimension.VOICE -> R.string.dim_voice
        TagDimension.GENRE -> R.string.dim_genre
        TagDimension.CALMNESS -> R.string.dim_calmness
    },
)

/** 筛选的显示名称：选中的标签用"·"连接，比如"非运动·纯音乐"；没有筛选时为"全部"。 */
@Composable
fun filterLabel(filter: TagFilter): String =
    if (!filter.isActive) stringResource(R.string.filter_all) else (filter.active.map { tagLabel(it) }+filter.languages.map { languageFilterLabel(it) }+listOfNotNull(if(filter.onlyManual) stringResource(R.string.filter_manual) else if(filter.unannotated) stringResource(R.string.filter_unannotated) else null)).joinToString("·")

/** 排序方式的名称：默认 / 修改时间 / 文件名 / 歌名 / 歌手（需求 U-8）。 */
@Composable
fun sortName(sort: SongSort): String = stringResource(
    when (sort) {
        SongSort.MODIFIED -> R.string.sort_modified
        SongSort.FILE_NAME -> R.string.sort_file_name
        SongSort.TITLE -> R.string.sort_title
        SongSort.ARTIST -> R.string.sort_artist
        SongSort.ALBUM -> R.string.sort_album
        SongSort.DURATION -> R.string.sort_duration
        SongSort.FORMAT -> R.string.sort_format
    },
)

/** 标题栏上的排序提示，比如"按歌名"。 */
@Composable
fun sortLabel(sort: SongSort): String = stringResource(R.string.sort_label, sortName(sort))

/** 筛选后列表为空时的提示。 */
@Composable
fun FilterEmptyMessage(filter: TagFilter) = CenteredMessage(stringResource(R.string.filter_empty, filterLabel(filter)))

fun formatDuration(ms: Long): String {
    val totalSeconds = (ms / 1000).coerceAtLeast(0)
    val hours = totalSeconds / 3600
    val minutes = (totalSeconds % 3600) / 60
    val seconds = totalSeconds % 60
    return if (hours > 0) "%d:%02d:%02d".format(hours, minutes, seconds) else "%d:%02d".format(minutes, seconds)
}

/**
 * "定位到正在播放"按钮（需求 P-10）：当前列表里有正在播放的歌曲、且它不在屏幕上时显示。
 * [index] 是正在播放的歌曲在 LazyColumn 中的位置（包括标题等其他条目），-1 表示不在列表中。
 * 点击后把这首歌滚动到列表正中间。
 */
@Composable
fun LocateCurrentButton(listState: LazyListState, index: Int, modifier: Modifier = Modifier) {
    // 必须在下面的提前 return 之前创建：滚动途中歌曲一进入屏幕按钮就会隐藏，
    // 如果作用域跟着按钮离开组合，滚动动画会被取消，歌曲停在屏幕最下方
    val scope = rememberCoroutineScope()
    FollowCurrentTrack(listState, index)
    if (index < 0) return
    val visible by remember(index) {
        derivedStateOf { listState.layoutInfo.visibleItemsInfo.any { it.index == index } }
    }
    if (visible) return
    SmallFloatingActionButton(
        onClick = { scope.launch { listState.scrollToCenter(index) } },
        modifier = modifier.padding(16.dp),
        containerColor = MaterialTheme.colorScheme.surfaceContainerHigh,
        contentColor = MaterialTheme.colorScheme.primary,
    ) {
        Icon(painterResource(R.drawable.ic_my_location), contentDescription = stringResource(R.string.action_locate_current))
    }
}

/** 正在播放的歌曲和是否在播放，供 [FollowCurrentTrack] 使用；在界面根部提供。 */
@Immutable
data class PlaybackStatus(val trackId: Long? = null, val playing: Boolean = false)

val LocalPlaybackStatus = compositionLocalOf { PlaybackStatus() }

/**
 * 播放时让正在播放的歌一直在列表的屏幕上（需求 U-10）。[index] 是它在 LazyColumn 里的位置，-1 表示不在这个列表里。
 * 换歌（不管是连续播放、播放全部、随机播放还是从别处开始播放）、开始播放、或者播放中打开这个列表时，
 * 如果它在这个列表里但不完整在屏幕上，就把它滚到中间。用户最近 3 秒内自己滚动过列表时不跟随，免得和用户抢；
 * [enabled] 为 false 时（拖动排序队列）也不跟随，换歌的事记着，恢复后再跟随。
 */
@Composable
fun FollowCurrentTrack(listState: LazyListState, index: Int, enabled: Boolean = true) {
    val status = LocalPlaybackStatus.current
    val dragged by listState.interactionSource.collectIsDraggedAsState()
    var lastUserScroll by remember { mutableLongStateOf(0L) }
    // 按下和松手都记一下：松手后列表可能还在惯性滚动。刚显示时（还没拖过）不算
    LaunchedEffect(dragged) { if (dragged || lastUserScroll != 0L) lastUserScroll = SystemClock.elapsedRealtime() }
    var seenTrack by remember { mutableStateOf(status.trackId) }
    // 初始为 false：播放中打开列表也算"开始播放"
    var seenPlaying by remember { mutableStateOf(false) }
    // 换了歌或开始播放，但还没把它滚到屏幕上（列表还没加载、不在这个列表里或暂时不跟随）
    var pending by remember { mutableStateOf(false) }
    LaunchedEffect(index, status, enabled) {
        if (status.trackId != seenTrack || (status.playing && !seenPlaying)) pending = true
        seenTrack = status.trackId
        seenPlaying = status.playing
        if (!pending || !enabled || index < 0) return@LaunchedEffect
        if (dragged || SystemClock.elapsedRealtime() - lastUserScroll < FOLLOW_PAUSE_MS) {
            pending = false
            return@LaunchedEffect
        }
        // 刚打开的列表要等第一次布局完成（有了可视区域和这一行）才知道它在不在屏幕上
        val firstLayout = listState.layoutInfo.viewportEndOffset <= 0
        snapshotFlow { listState.layoutInfo }.first { it.viewportEndOffset > 0 && it.totalItemsCount > index }
        // 刚打开时直接跳过去，不用动画从头滚过去
        if (!listState.isFullyVisible(index)) listState.scrollToCenter(index, animate = !firstLayout)
        // 滚完才算完成：途中列表数据或播放状态变了，这次会被取消，下一次接着做
        pending = false
    }
}

internal fun LazyListState.isFullyVisible(index: Int): Boolean {
    val info = layoutInfo
    val item = info.visibleItemsInfo.firstOrNull { it.index == index } ?: return false
    return item.offset >= 0 && item.offset + item.size <= info.viewportEndOffset - info.afterContentPadding
}

private const val FOLLOW_PAUSE_MS = 3_000L

/** 正在播放的那一行的底色。 */
@Composable
fun currentRowColor(): Color = MaterialTheme.colorScheme.activeSurface

/** 文件夹上次播放那一行的底色（未正在播放时显示）。 */
@Composable
fun rememberedRowColor(): Color = MaterialTheme.colorScheme.rememberedSurface

/** 盖在正在播放的歌的封面上：半透明遮罩加一个"正在播放"图标。 */
@Composable
fun NowPlayingMark(size: Dp, cornerRadius: Dp = 10.dp) {
    Box(
        Modifier.size(size).clip(RoundedCornerShape(cornerRadius)).background(Color.Black.copy(alpha = 0.45f)),
        contentAlignment = Alignment.Center,
    ) {
        Icon(
            painterResource(R.drawable.ic_equalizer),
            contentDescription = stringResource(R.string.now_playing_mark),
            tint = Color.White,
            modifier = Modifier.size(size * 0.48f),
        )
    }
}

/** 盖在文件夹上次播放曲目封面上：半透明遮罩加续播播放图标。 */
@Composable
fun RememberedPlaybackMark(size: Dp, cornerRadius: Dp = 10.dp) {
    Box(
        Modifier.size(size).clip(RoundedCornerShape(cornerRadius)).background(Color.Black.copy(alpha = 0.36f)),
        contentAlignment = Alignment.Center,
    ) {
        Icon(
            painterResource(R.drawable.ic_play),
            contentDescription = stringResource(R.string.remembered_playback_mark),
            tint = Color.White,
            modifier = Modifier.size(size * 0.46f),
        )
    }
}

/** 选中时使用柔和主题底色的 FilterChip 颜色。 */
@Composable
fun selectedChipColors() = FilterChipDefaults.filterChipColors(
    selectedContainerColor = MaterialTheme.colorScheme.primaryContainer,
    selectedLabelColor = MaterialTheme.colorScheme.onPrimaryContainer,
    selectedLeadingIconColor = MaterialTheme.colorScheme.onPrimaryContainer,
    selectedTrailingIconColor = MaterialTheme.colorScheme.onPrimaryContainer,
)

/** 开关型的图标按钮（随机播放、循环、睡眠定时……）：打开时用浅底和主题色图标。 */
@Composable
fun ToggleIconButton(
    checked: Boolean,
    onClick: () -> Unit,
    icon: Int,
    contentDescription: String,
    modifier: Modifier = Modifier,
) {
    IconButton(
        onClick = onClick,
        modifier = modifier,
        colors = IconButtonDefaults.iconButtonColors(
            containerColor = if (checked) MaterialTheme.colorScheme.primary.copy(alpha = 0.12f) else Color.Transparent,
            contentColor = if (checked) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant,
        ),
    ) {
        Icon(painterResource(icon), contentDescription = contentDescription)
    }
}

/** 在线歌词、封面来源的名称（docs/design.md §8.4）。 */
@Composable
fun sourceName(source: OnlineSource): String = stringResource(
    when (source) {
        OnlineSource.NETEASE -> R.string.source_netease
        OnlineSource.QQ -> R.string.source_qq
        OnlineSource.ITUNES -> R.string.source_itunes
        OnlineSource.MUSICBRAINZ -> R.string.source_musicbrainz
        OnlineSource.LRCLIB -> R.string.source_lrclib
    },
)

/** 智能标签分析的状态文案：在设置页和筛选菜单共用。 */
@Composable
fun analysisStatusText(pending: Int, status: AnalysisStatus): String {
    val pendingLabel = if (pending > 0) pluralStringResource(R.plurals.mood_pending, pending, pending) else null
    return when (status.state) {
        AnalysisState.STARTING ->
            if (pendingLabel != null) stringResource(R.string.mood_analysis_starting, pendingLabel)
            else stringResource(R.string.mood_analysis_starting_no_count)
        AnalysisState.RUNNING -> when {
            status.done > 0 && pendingLabel != null -> stringResource(R.string.mood_analysis_running_progress, status.done, pendingLabel)
            status.done > 0 -> stringResource(R.string.mood_analysis_running_finishing, status.done)
            pendingLabel != null -> stringResource(R.string.mood_analysis_running, pendingLabel)
            else -> stringResource(R.string.mood_analysis_running_generic)
        }
        AnalysisState.WAITING_BATTERY ->
            if (pendingLabel != null) stringResource(R.string.mood_analysis_waiting_battery, pendingLabel)
            else stringResource(R.string.mood_all_analyzed)
        AnalysisState.WAITING_CHARGING ->
            if (pendingLabel != null) stringResource(R.string.mood_analysis_waiting_charging, pendingLabel)
            else stringResource(R.string.mood_all_analyzed)
        AnalysisState.IDLE ->
            pendingLabel ?: stringResource(R.string.mood_all_analyzed)
    }
}
