package com.tinyfish.jeekmusic.ui.components

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.tags.FileTag
import com.tinyfish.jeekmusic.ui.settings.openAllFilesSettings
import com.tinyfish.jeekmusic.ui.settings.rememberAllFilesAccess
import kotlinx.coroutines.launch

@Composable
internal fun FileTagsDialog(track: TrackEntity, viewModel: TrackMenuViewModel, dismiss: () -> Unit) {
    val context = LocalContext.current
    val access = rememberAllFilesAccess()
    val scope = rememberCoroutineScope()
    val original = remember(track) {
        mapOf(
            FileTag.TITLE to track.titleTag,
            FileTag.ARTIST to track.artistRaw?.replace("\u0000", " / "),
            FileTag.ALBUM to track.album,
            FileTag.ALBUM_ARTIST to track.albumArtist,
            FileTag.GENRE to track.genre,
            FileTag.YEAR to track.year?.toString(),
            FileTag.TRACK to track.trackNo?.toString(),
            FileTag.DISC to track.discNo?.toString(),
        ).mapValues { it.value.orEmpty() }
    }
    var values by remember(original) { mutableStateOf(original) }
    val changes = values.mapValues { it.value.trim() }.filter { (key, value) -> value != original[key] }
    var saving by remember { mutableStateOf(false) }
    var error by remember { mutableStateOf<Int?>(null) }
    val valid = changes.all { (key, value) -> key.valid(value) }
    AlertDialog(
        modifier = Modifier.imePadding(),
        onDismissRequest = { if (!saving) dismiss() },
        title = { Text(stringResource(R.string.file_tags_edit)) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(track.fileName, maxLines = 1, overflow = TextOverflow.MiddleEllipsis)
                if (!access) {
                    Text(stringResource(R.string.file_tags_permission))
                } else {
                    error?.let { Text(stringResource(it), color = MaterialTheme.colorScheme.error) }
                    Column(Modifier.weight(1f, fill = false).verticalScrollWithScrollbar(rememberScrollState()),
                        verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        for ((field, value) in values) {
                            val label = when (field) {
                                FileTag.TITLE -> R.string.file_tags_title
                                FileTag.ARTIST -> R.string.file_tags_artist
                                FileTag.ALBUM -> R.string.info_album
                                FileTag.ALBUM_ARTIST -> R.string.file_tags_album_artist
                                FileTag.GENRE -> R.string.info_genre
                                FileTag.YEAR -> R.string.info_year
                                FileTag.TRACK -> R.string.info_track
                                FileTag.DISC -> R.string.file_tags_disc
                            }
                            val invalid = field in changes && !field.valid(value.trim())
                            OutlinedTextField(
                                value, { values = values + (field to it); error = null },
                                modifier = Modifier.fillMaxWidth(), enabled = !saving,
                                label = { Text(stringResource(label)) }, singleLine = true, isError = invalid,
                                supportingText = if (invalid) ({ Text(stringResource(R.string.file_tags_invalid)) }) else null,
                                keyboardOptions = if (field.limit == null) KeyboardOptions.Default else KeyboardOptions(keyboardType = KeyboardType.Number),
                            )
                        }
                    }
                }
            }
        },
        confirmButton = {
            if (!access) {
                TextButton(onClick = { openAllFilesSettings(context) }) { Text(stringResource(R.string.all_files_grant)) }
            } else {
                TextButton(enabled = !saving && valid && changes.isNotEmpty(), onClick = {
                    saving = true
                    scope.launch {
                        error = try { viewModel.saveFileTags(track, changes) } catch (e: Exception) { R.string.file_tags_failed }
                        saving = false
                        if (error == null) dismiss()
                    }
                }) { Text(stringResource(if (saving) R.string.file_tags_saving else R.string.save)) }
            }
        },
        dismissButton = { TextButton(enabled = !saving, onClick = dismiss) { Text(stringResource(R.string.cancel)) } },
    )
}
