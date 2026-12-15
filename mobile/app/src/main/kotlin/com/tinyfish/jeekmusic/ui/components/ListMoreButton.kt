package com.tinyfish.jeekmusic.ui.components

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.hilt.lifecycle.viewmodel.compose.hiltViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.online.FetchProgress
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.online.DownloadKind
import com.tinyfish.jeekmusic.data.online.ListDownloadScheduler
import com.tinyfish.jeekmusic.data.settings.SettingsRepository
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.launch
import javax.inject.Inject

@HiltViewModel
class ListDownloadViewModel @Inject constructor(
    private val scheduler: ListDownloadScheduler,
    private val settings: SettingsRepository,
) : ViewModel() {
    // 按需创建 WorkManager 进度流，避免首次打开文件夹或固定艺术家时在主线程提前触发 WorkManager 初始化。
    private val progress = java.util.EnumMap<DownloadKind, StateFlow<FetchProgress?>>(DownloadKind::class.java)

    fun progress(kind: DownloadKind): StateFlow<FetchProgress?> = progress.getOrPut(kind) {
        scheduler.progress(kind).stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), null)
    }

    suspend fun enabled(kind: DownloadKind): Boolean = settings.current().let {
        if (kind == DownloadKind.COVERS) it.onlineCovers else it.onlineLyrics
    }

    suspend fun enable(kind: DownloadKind) {
        if (kind == DownloadKind.COVERS) settings.setOnlineCovers(true) else settings.setOnlineLyrics(true)
    }

    fun start(kind: DownloadKind, tracks: List<TrackEntity>) = scheduler.start(kind, tracks.map { it.id })

    fun cancel(kind: DownloadKind) = scheduler.cancel(kind)
}

/**
 * 歌曲列表标题栏的"更多"按钮（需求 U-12）：[items] 是这个列表自己的条目（播放全部、改名等），
 * 后面是下载这些歌的封面 / 歌词（需求 C-6、LY-13）和多选（需求 F-10，改名、移动、删除在多选操作栏里）。
 */
@Composable
fun ListMoreButton(
    download: (DownloadKind) -> Unit,
    selection: TrackSelection,
    items: (@Composable (close: () -> Unit) -> Unit)? = null,
) {
    var menuOpen by remember { mutableStateOf(false) }
    val close = { menuOpen = false }
    // 包一层 Box，菜单才会对齐这个按钮
    Box {
        IconButton(onClick = { menuOpen = true }, modifier = Modifier.testTag("list_more")) {
            Icon(painterResource(R.drawable.ic_more_vert), contentDescription = stringResource(R.string.action_more))
        }
        DropdownMenu(expanded = menuOpen, onDismissRequest = close) {
            if (items != null) {
                items(close)
                HorizontalDivider()
            }
            ListDownloadMenuItems(download, onClick = close)
            DropdownMenuItem(
                text = { Text(stringResource(R.string.menu_select)) },
                onClick = { close(); selection.begin() },
                leadingIcon = { Icon(painterResource(R.drawable.ic_checklist), contentDescription = null) },
                modifier = Modifier.testTag("list_select"),
            )
        }
    }
}

/** "下载这些歌的封面""下载这些歌的歌词"两个菜单项；[onClick] 用来关闭所在的菜单。 */
@Composable
fun ListDownloadMenuItems(download: (DownloadKind) -> Unit, onClick: () -> Unit) {
    DownloadKind.entries.forEach { kind ->
        DropdownMenuItem(
            text = { Text(stringResource(if (kind == DownloadKind.COVERS) R.string.list_download_covers else R.string.list_download_lyrics)) },
            onClick = {
                onClick()
                download(kind)
            },
            leadingIcon = { Icon(painterResource(if (kind == DownloadKind.COVERS) R.drawable.ic_image else R.drawable.ic_lyrics), contentDescription = null) },
            modifier = Modifier.testTag("list_download_${kind.name}"),
        )
    }
}

/**
 * 给列表里的所有歌下载封面或歌词（需求 C-6、LY-13），返回开始下载的函数，并负责显示相关对话框：
 * 还没开启在线封面 / 歌词时先说明会发送哪些信息，确认后开启并下载；下载在后台进行，对话框显示进度。
 */
@Composable
fun rememberListDownload(tracks: suspend () -> List<TrackEntity>, viewModel: ListDownloadViewModel = hiltViewModel()): (DownloadKind) -> Unit {
    val scope = rememberCoroutineScope()
    var asking by remember { mutableStateOf<DownloadKind?>(null) }
    var showing by remember { mutableStateOf<DownloadKind?>(null) }

    fun start(kind: DownloadKind) = scope.launch {
        viewModel.start(kind, tracks())
        showing = kind
    }

    asking?.let { kind ->
        val covers = kind == DownloadKind.COVERS
        AlertDialog(
            onDismissRequest = { asking = null },
            title = { Text(stringResource(if (covers) R.string.online_covers_privacy_title else R.string.online_lyrics_privacy_title)) },
            text = { Text(stringResource(if (covers) R.string.online_covers_privacy else R.string.online_lyrics_privacy)) },
            confirmButton = {
                TextButton(onClick = {
                    asking = null
                    scope.launch {
                        viewModel.enable(kind)
                        start(kind)
                    }
                }) { Text(stringResource(R.string.list_download_enable)) }
            },
            dismissButton = { TextButton(onClick = { asking = null }) { Text(stringResource(R.string.cancel)) } },
        )
    }

    showing?.let { kind -> DownloadProgressDialog(kind, viewModel) { showing = null } }

    return { kind -> scope.launch { if (viewModel.enabled(kind)) start(kind) else asking = kind } }
}

@Composable
private fun DownloadProgressDialog(kind: DownloadKind, viewModel: ListDownloadViewModel, onDismiss: () -> Unit) {
    val progress by viewModel.progress(kind).collectAsStateWithLifecycle()
    val p = progress
    val finished = p != null && !p.running && !p.waiting
    val covers = kind == DownloadKind.COVERS
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(stringResource(if (covers) R.string.list_download_covers else R.string.list_download_lyrics)) },
        text = {
            Column {
                Text(
                    when {
                        p == null || p.waiting -> stringResource(R.string.list_download_waiting)
                        p.checking && covers -> stringResource(R.string.list_download_checking)
                        p.checking -> stringResource(R.string.list_download_checking_lyrics)
                        finished && covers -> stringResource(R.string.list_download_covers_done, p.missing, p.found)
                        finished -> stringResource(R.string.list_download_lyrics_done, p.missing, p.found)
                        else -> stringResource(R.string.list_download_progress, p.done, p.total, p.found)
                    },
                    modifier = Modifier.testTag("list_download_status"),
                )
                if (p != null && p.running && p.total > 0) {
                    LinearProgressIndicator(
                        progress = { p.done.toFloat() / p.total },
                        modifier = Modifier.fillMaxWidth().padding(top = 16.dp),
                    )
                }
                if (!finished) {
                    Text(
                        stringResource(R.string.list_download_background_hint),
                        Modifier.padding(top = 12.dp),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                }
            }
        },
        confirmButton = {
            TextButton(onClick = onDismiss) { Text(stringResource(if (finished) R.string.confirm else R.string.list_download_background)) }
        },
        dismissButton = {
            if (!finished) {
                TextButton(onClick = { viewModel.cancel(kind); onDismiss() }) { Text(stringResource(R.string.list_download_stop)) }
            }
        },
    )
}
