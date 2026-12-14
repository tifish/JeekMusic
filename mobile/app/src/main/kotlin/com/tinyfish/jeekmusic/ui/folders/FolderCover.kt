package com.tinyfish.jeekmusic.ui.folders

import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.RadioButton
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.key
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.produceState
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.hilt.lifecycle.viewmodel.compose.hiltViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.playback.MediaItemMapper
import com.tinyfish.jeekmusic.ui.components.Artwork

@Composable
internal fun FolderCover(
    id: Long,
    path: String,
    name: String,
    size: Dp = 48.dp,
    editable: Boolean = true,
    viewModel: FolderCoverViewModel = hiltViewModel(),
) = key(id, path) {
    val coverFlow = remember(viewModel, id, path) { viewModel.cover(id, path) }
    val initialCover = remember(viewModel, id, path) { viewModel.peekCover(id, path) }
    val cover by coverFlow.collectAsStateWithLifecycle(initialCover)
    var choosing by rememberSaveable { mutableStateOf(false) }
    val label = stringResource(R.string.folder_cover_choose)
    val modifier = Modifier.testTag("folder_cover:$id:$path")
    Artwork(cover, size, if (editable) modifier.clickable(onClickLabel = label) { choosing = true } else modifier)
    if (choosing) {
        FolderCoverPickerDialog(
            id = id,
            path = path,
            name = name,
            label = label,
            viewModel = viewModel,
            onDismiss = { choosing = false },
        )
    }
}

@Composable
private fun FolderCoverPickerDialog(
    id: Long,
    path: String,
    name: String,
    label: String,
    viewModel: FolderCoverViewModel,
    onDismiss: () -> Unit,
) {
    val flow = remember(viewModel, id, path) { viewModel.candidates(id, path) }
    val candidates by flow.collectAsStateWithLifecycle(null)
    val picker = rememberLauncherForActivityResult(ActivityResultContracts.GetContent()) { uri ->
        if (uri != null) {
            viewModel.select(id, path, image = uri)
            onDismiss()
        }
    }
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(label) },
        text = {
            Column {
                Text(name, maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.titleMedium)
                LazyColumn(Modifier.heightIn(max = 360.dp)) {
                    item {
                        Row(
                            Modifier.fillMaxWidth().clickable { picker.launch("image/*") }.padding(vertical = 8.dp),
                            verticalAlignment = Alignment.CenterVertically,
                            horizontalArrangement = Arrangement.spacedBy(12.dp),
                        ) {
                            if (candidates?.image != null) Artwork(candidates?.image, 52.dp)
                            Text(stringResource(R.string.folder_cover_image), Modifier.weight(1f), color = MaterialTheme.colorScheme.primary)
                            RadioButton(selected = candidates?.image != null, onClick = null)
                        }
                    }
                    items(candidates?.tracks.orEmpty(), key = { it.id }) { track ->
                        val available by produceState<Boolean?>(null, track, candidates?.versions?.get(track.id)) {
                            value = viewModel.available(track)
                        }
                        Row(
                            Modifier.fillMaxWidth().clickable(enabled = available == true) {
                                viewModel.select(id, path, track)
                                onDismiss()
                            }.padding(vertical = 8.dp),
                            horizontalArrangement = Arrangement.spacedBy(12.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Artwork(if (available == true) MediaItemMapper.artworkUri(track.id) else null, 52.dp)
                            Column(Modifier.weight(1f)) {
                                Text(track.title, maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.titleSmall)
                                Text(
                                    if (available == false) stringResource(R.string.artist_cover_missing) else track.album ?: track.fileName,
                                    maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.bodySmall,
                                )
                            }
                            RadioButton(selected = candidates?.choice == track.trackKey, onClick = null, enabled = available == true)
                        }
                    }
                }
            }
        },
        confirmButton = {
            TextButton(onClick = {
                viewModel.select(id, path)
                onDismiss()
            }, enabled = candidates?.choice != null) { Text(stringResource(R.string.tags_automatic)) }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text(stringResource(R.string.cancel)) } },
    )
}
