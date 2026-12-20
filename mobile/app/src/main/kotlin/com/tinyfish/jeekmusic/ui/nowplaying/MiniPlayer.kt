package com.tinyfish.jeekmusic.ui.nowplaying

import androidx.compose.foundation.clickable
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.compose.foundation.gestures.detectHorizontalDragGestures
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.systemGestureExclusion
import androidx.compose.material3.FilledTonalIconButton
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.IconButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Surface
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.ui.components.Artwork
import com.tinyfish.jeekmusic.ui.components.formatDuration
import com.tinyfish.jeekmusic.ui.theme.MusicBackground
import com.tinyfish.jeekmusic.ui.theme.musicBackground

/**
 * 底部悬浮迷你播放条（需求 T-7）：封面、标题、艺术家、上一首 / 播放暂停 / 下一首，点击展开播放页。
 * 调整进度（需求 T-7）：顶部的进度条有圆点标出当前位置，进度条所在的 24dp 高的区域内按下即跳到手指位置、
 * 拖动时圆点跟着手指；在播放条其他地方左右拖动则按距离相对调整。拖动时副标题显示目标时间，松手后才跳转。
 */
@Composable
fun MiniPlayer(viewModel: PlayerViewModel, onExpand: () -> Unit) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    val nowPlaying = state.nowPlaying ?: return
    // 细进度条每秒刷新一次；App 在后台时停止收集（docs/design.md §7.7）
    val position by remember { viewModel.position(1_000) }.collectAsStateWithLifecycle(0L)
    val duration = state.durationMs
    // 拖动中跟手；松手后保持在目标位置，直到每秒一次的播放位置追上（避免先跳回旧位置）
    val seek = rememberSeekState(position, duration)
    val dragFraction = seek.dragging
    val progress = seek.shown(if (duration > 0) (position.toFloat() / duration).coerceIn(0f, 1f) else 0f)

    val currentProgress by rememberUpdatedState(progress)

    Box(
        Modifier
            .fillMaxWidth()
            .navigationBarsPadding()
            .padding(horizontal = 12.dp, vertical = 6.dp),
    ) {
        Surface(
            shape = RoundedCornerShape(20.dp),
            color = Color.Transparent,
            contentColor = MaterialTheme.colorScheme.onSurface,
            shadowElevation = 1.dp,
            modifier = Modifier.fillMaxWidth().testTag("mini_player"),
        ) {
            // 整个播放条都能左右拖动，按拖动距离相对调整进度（拖满一个屏宽 = 整首歌）；点击仍然打开播放页
            Column(
                Modifier.musicBackground(MusicBackground.MiniPlayer).pointerInput(duration) {
                    if (duration <= 0) return@pointerInput
                    detectHorizontalDragGestures(
                        onDragStart = { seek.dragging = currentProgress },
                        onDragEnd = { seek.release()?.let { viewModel.seekTo((it * duration).toLong()) } },
                        onDragCancel = { seek.cancel() },
                    ) { change, dragAmount ->
                        change.consume()
                        seek.dragging = ((seek.dragging ?: currentProgress) + dragAmount / size.width).coerceIn(0f, 1f)
                    }
                },
            ) {
                SeekStrip(
                    progress = progress,
                    dragging = dragFraction != null,
                    enabled = duration > 0,
                    onDrag = { seek.dragging = it },
                    onRelease = { seek.release()?.let { viewModel.seekTo((it * duration).toLong()) } },
                    onCancel = { seek.cancel() },
                )
                Row(
                    Modifier
                        .fillMaxWidth()
                        .clickable(onClick = onExpand)
                        .padding(horizontal = 12.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Artwork(nowPlaying.artworkUri, 48.dp, cornerRadius = 14.dp)
                    Spacer(Modifier.width(12.dp))
                    Column(Modifier.weight(1f), verticalArrangement = Arrangement.spacedBy(1.dp)) {
                        Text(
                            nowPlaying.title,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                            style = MaterialTheme.typography.bodyLarge,
                            fontWeight = FontWeight.SemiBold,
                        )
                        Text(
                            dragFraction?.let { "${formatDuration((it * duration).toLong())} / ${formatDuration(duration)}" }
                                ?: nowPlaying.artist ?: stringResource(R.string.unknown_artist),
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                            style = if (dragFraction != null) MaterialTheme.typography.labelSmall else MaterialTheme.typography.bodySmall,
                            color = if (dragFraction != null) MaterialTheme.colorScheme.primary else MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                }
                Row(
                    Modifier.fillMaxWidth().padding(top = 4.dp, bottom = 8.dp),
                    horizontalArrangement = Arrangement.spacedBy(16.dp, Alignment.CenterHorizontally),
                ) {
                    IconButton(onClick = viewModel::previous, modifier = Modifier.size(48.dp).testTag("mini_previous")) {
                        Icon(
                            painterResource(R.drawable.ic_skip_previous),
                            contentDescription = stringResource(R.string.action_previous),
                            modifier = Modifier.size(22.dp),
                        )
                    }
                    FilledTonalIconButton(
                        onClick = viewModel::togglePlayPause,
                        modifier = Modifier.size(48.dp).testTag("mini_play_pause"),
                        colors = IconButtonDefaults.filledTonalIconButtonColors(
                            containerColor = MaterialTheme.colorScheme.primary.copy(alpha = 0.12f),
                            contentColor = MaterialTheme.colorScheme.primary,
                        ),
                    ) {
                        Icon(
                            painterResource(if (state.isPlaying) R.drawable.ic_pause else R.drawable.ic_play),
                            contentDescription = stringResource(if (state.isPlaying) R.string.action_pause else R.string.action_play),
                            modifier = Modifier.size(22.dp),
                        )
                    }
                    IconButton(onClick = viewModel::next, modifier = Modifier.size(48.dp).testTag("mini_next")) {
                        Icon(
                            painterResource(R.drawable.ic_skip_next),
                            contentDescription = stringResource(R.string.action_next),
                            modifier = Modifier.size(22.dp),
                        )
                    }
                }
            }
        }
    }
}

/**
 * 迷你播放条顶部的进度条：圆点标出当前位置；整条 [StripHeight] 高的区域都是热区，
 * 按下立即跳到手指所在的位置（拖动时圆点跟着手指走），松手后由 [onRelease] 真正跳转。
 * 按下和移动事件都在这里消费掉，外层"整条相对拖动"的手势不会同时触发；
 * 这一条排除了系统的边缘返回手势，贴着屏幕边缘也能拖。
 */
@Composable
private fun SeekStrip(
    progress: Float,
    dragging: Boolean,
    enabled: Boolean,
    onDrag: (Float) -> Unit,
    onRelease: () -> Unit,
    onCancel: () -> Unit,
) {
    val active = MaterialTheme.colorScheme.primary
    val inactive = MaterialTheme.colorScheme.onSurface.copy(alpha = 0.13f)
    val currentOnDrag by rememberUpdatedState(onDrag)
    val currentOnRelease by rememberUpdatedState(onRelease)
    val currentOnCancel by rememberUpdatedState(onCancel)
    Box(
        Modifier
            .fillMaxWidth()
            .height(StripHeight)
            // 从屏幕左右边缘开始拖动时，不触发系统的"返回"手势（只排除这 24dp 高的一条，系统上限是每边 200dp）
            .systemGestureExclusion()
            .testTag("mini_seek")
            .pointerInput(enabled) {
                if (!enabled) return@pointerInput
                val inset = StripInset.toPx()
                fun fraction(x: Float) = ((x - inset) / (size.width - 2 * inset)).coerceIn(0f, 1f)
                awaitEachGesture {
                    val down = awaitFirstDown()
                    down.consume()
                    currentOnDrag(fraction(down.position.x))
                    while (true) {
                        val change = awaitPointerEvent().changes.firstOrNull { it.id == down.id }
                        if (change == null) {
                            currentOnCancel()
                            break
                        }
                        if (!change.pressed) {
                            change.consume()
                            currentOnRelease()
                            break
                        }
                        change.consume()
                        currentOnDrag(fraction(change.position.x))
                    }
                }
            }
            .drawBehind {
                val inset = StripInset.toPx()
                val y = size.height / 2
                val track = (if (dragging) 5.dp else 2.dp).toPx()
                val x = inset + (size.width - 2 * inset) * progress
                drawLine(inactive, Offset(inset, y), Offset(size.width - inset, y), strokeWidth = track, cap = StrokeCap.Round)
                drawLine(active, Offset(inset, y), Offset(x, y), strokeWidth = track, cap = StrokeCap.Round)
                drawCircle(active, radius = (if (dragging) 7.5.dp else 3.5.dp).toPx(), center = Offset(x, y))
            },
    )
}

private val StripHeight = 24.dp
private val StripInset = 20.dp
