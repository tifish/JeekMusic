package com.tinyfish.jeekmusic.ui.components

import androidx.compose.foundation.layout.*
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.analysis.LanguageFilter
import com.tinyfish.jeekmusic.analysis.LanguageTask
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.ui.main.MainViewModel
import kotlinx.coroutines.launch

@Composable fun languageFilterLabel(value: LanguageFilter): String = stringResource(when(value) {
    LanguageFilter.CHINESE -> R.string.language_chinese
    LanguageFilter.NON_CHINESE -> R.string.language_non_chinese
    LanguageFilter.ENGLISH -> R.string.language_english
    LanguageFilter.NON_ENGLISH -> R.string.language_non_english
})

@Composable internal fun LanguageDownloadDialog(onConfirm: () -> Unit, onDismiss: () -> Unit) = AlertDialog(
    onDismissRequest = onDismiss, title = { Text(stringResource(R.string.language_download_title)) },
    text = { Text(stringResource(R.string.language_download_hint)) },
    confirmButton = { TextButton(onClick = onConfirm) { Text(stringResource(R.string.language_download)) } },
    dismissButton = { TextButton(onClick = onDismiss) { Text(stringResource(R.string.cancel)) } },
)

@Composable private fun languageTaskLabel(task: LanguageTask): String = when(task.state) {
    "preparing" -> stringResource(R.string.language_downloading, task.downloaded / 1_000_000)
    "running" -> stringResource(R.string.language_progress, task.processed, task.total)
    "cancelling" -> stringResource(R.string.language_cancelling)
    "cancelled" -> stringResource(R.string.language_cancelled)
    "completed", "completed_with_errors" -> stringResource(R.string.language_complete, task.processed, task.total, task.failed)
    "failed" -> stringResource(R.string.language_failed)
    "download_required" -> stringResource(R.string.language_model_required)
    else -> stringResource(R.string.language_idle)
}

@OptIn(ExperimentalLayoutApi::class)
@Composable fun LanguageFilterControls(vm: MainViewModel) {
    val filter by vm.tagFilter.collectAsStateWithLifecycle()
    val task by vm.languageAnalysis.task.collectAsStateWithLifecycle()
    val coverage by vm.languageCoverage.collectAsStateWithLifecycle()
    var download by remember { mutableStateOf(false) }
    Text(stringResource(R.string.language_group), Modifier.padding(top = 12.dp), style = MaterialTheme.typography.labelMedium)
    Text(stringResource(R.string.language_filter_hint), style = MaterialTheme.typography.bodySmall)
    for (group in listOf(true, false)) FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        LanguageFilter.entries.filter { it.chineseGroup == group }.forEach { value ->
            FilterChip(selected = value in filter.languages, onClick = { vm.toggleLanguage(value) },
                label = { Text(languageFilterLabel(value)) }, colors = selectedChipColors(), modifier = Modifier.testTag("language_${value.name}"))
        }
    }
    coverage?.let { current ->
        Text(stringResource(R.string.language_coverage, current.cached, current.total, current.pending),
            style = MaterialTheme.typography.bodySmall, modifier = Modifier.testTag("language_coverage"))
        Text(stringResource(R.string.language_coverage_details, current.known, current.instrumental, current.unknown),
            style = MaterialTheme.typography.bodySmall, modifier = Modifier.testTag("language_coverage_details"))
    }
    if (task.state != "idle") Text(stringResource(R.string.language_local_task, languageTaskLabel(task)), style = MaterialTheme.typography.bodySmall)
    if (task.error != null) Text(task.error!!, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.error)
    TextButton(onClick = { if (task.busy) vm.languageAnalysis.cancel() else if (!vm.languageAnalysis.modelReady || task.state == "download_required") download = true else vm.languageAnalysis.start() },
        enabled = task.state != "cancelling" && (task.busy || coverage?.pending?.let { it > 0 } == true), modifier = Modifier.testTag("language_analyze")) {
        Text(stringResource(if (task.busy) R.string.language_cancel else R.string.language_analyze_library))
    }
    if (download) LanguageDownloadDialog(onConfirm = { download = false; vm.languageAnalysis.start(true) }, onDismiss = { download = false })
}
