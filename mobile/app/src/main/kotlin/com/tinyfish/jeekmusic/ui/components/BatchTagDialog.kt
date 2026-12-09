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
import com.tinyfish.jeekmusic.analysis.*
import com.tinyfish.jeekmusic.data.db.TrackEntity
import kotlinx.coroutines.launch

internal val LANGUAGE_CHOICES: List<Pair<String, Int>> = listOf(
    "AUTO" to R.string.tags_automatic,
    "CHINESE" to R.string.language_chinese,
    "ENGLISH" to R.string.language_english,
    "CHINESE_ENGLISH" to R.string.language_mixed,
    "OTHER" to R.string.language_other,
    "INSTRUMENTAL" to R.string.tag_instrumental,
    "UNKNOWN" to R.string.language_unknown,
)

internal sealed interface InitialTagChoice {
    data object Mixed : InitialTagChoice
    data class Uniform(val value: Tag?) : InitialTagChoice
}

internal sealed interface InitialLanguageChoice {
    data object Mixed : InitialLanguageChoice
    data class Uniform(val value: String) : InitialLanguageChoice
}

internal fun manualLanguageCode(result: SingingLanguage?): String {
    if (result == null || result.source != "MANUAL") return "AUTO"
    val sorted = result.languages.sorted()
    for ((code, _) in LANGUAGE_CHOICES) {
        if (code == "AUTO") continue
        val expected = SingingLanguage.manual(code)
        if (result.state == expected.state && sorted == expected.languages.sorted()) return code
    }
    return "AUTO"
}

internal fun initialLanguageChoice(results: List<SingingLanguage?>): InitialLanguageChoice {
    if (results.isEmpty()) return InitialLanguageChoice.Mixed
    val states = results.map(::manualLanguageCode).distinct()
    return if (states.size == 1) InitialLanguageChoice.Uniform(states.single()) else InitialLanguageChoice.Mixed
}

internal fun isLanguageChoiceSelected(
    initial: InitialLanguageChoice,
    edit: String?,
    option: String,
): Boolean = if (edit != null) {
    edit == option
} else {
    initial is InitialLanguageChoice.Uniform && initial.value == option
}

internal fun toggleLanguageChoice(
    initial: InitialLanguageChoice,
    edit: String?,
    option: String,
): String? = when (initial) {
    is InitialLanguageChoice.Uniform -> if (option == initial.value) null else option
    InitialLanguageChoice.Mixed -> if (edit == option) null else option
}

internal fun initialTagChoice(infos: List<TagInfo>, dimension: TagDimension): InitialTagChoice {
    if (infos.isEmpty()) return InitialTagChoice.Mixed
    val states = infos.map { info -> if (dimension in info.manual) info.tags[dimension] else null }.distinct()
    return if (states.size == 1) InitialTagChoice.Uniform(states.single()) else InitialTagChoice.Mixed
}

internal fun isTagChoiceSelected(
    initial: InitialTagChoice,
    edits: Map<TagDimension, Tag?>,
    dimension: TagDimension,
    option: Tag?,
): Boolean = if (dimension in edits) {
    edits[dimension] == option
} else {
    initial is InitialTagChoice.Uniform && initial.value == option
}

internal fun toggleTagChoice(
    initial: InitialTagChoice,
    edits: Map<TagDimension, Tag?>,
    dimension: TagDimension,
    option: Tag?,
): Map<TagDimension, Tag?> = when (initial) {
    is InitialTagChoice.Uniform -> if (option == initial.value) edits - dimension else edits + (dimension to option)
    InitialTagChoice.Mixed -> if (dimension in edits && edits[dimension] == option) edits - dimension else edits + (dimension to option)
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
internal fun BatchTagDialog(tracks: List<TrackEntity>, vm: TrackMenuViewModel, onDismiss: () -> Unit) {
    val scope = rememberCoroutineScope()
    var infos by remember(tracks) { mutableStateOf<List<TagInfo>?>(null) }
    var languages by remember(tracks) { mutableStateOf<List<SingingLanguage?>?>(null) }
    var edits by remember(tracks) { mutableStateOf<Map<TagDimension, Tag?>>(emptyMap()) }
    var languageEdit by remember(tracks) { mutableStateOf<String?>(null) }
    var busy by remember { mutableStateOf(false) }
    var failed by remember { mutableStateOf(false) }
    var download by remember { mutableStateOf(false) }
    val task by vm.languageAnalysis.task.collectAsStateWithLifecycle()
    LaunchedEffect(tracks) { infos = tracks.map { vm.tagInfo(it) } }
    LaunchedEffect(tracks, task) { languages = tracks.map { vm.languages.result(it) } }
    AlertDialog(
        onDismissRequest = { if (!busy) onDismiss() },
        title = { Text(if (tracks.size == 1) tracks[0].title else stringResource(R.string.tags_batch_title, tracks.size)) },
        text = {
            Column(Modifier.verticalScrollWithScrollbar(rememberScrollState())) {
                if (tracks.size > 1) Text(stringResource(R.string.tags_batch_hint))
                infos?.let { current -> TagDimension.entries.forEach { dimension ->
                    val initial = initialTagChoice(current, dimension)
                    Text(dimensionLabel(dimension), Modifier.padding(top = 12.dp), color = MaterialTheme.colorScheme.primary)
                    val values = current.map { it.tags[dimension] }.distinct()
                    val sources = current.map { dimension in it.manual }.distinct()
                    Text((if (values.size == 1) values.single()?.let { tagLabel(it) } ?: stringResource(R.string.tag_none)
                        else stringResource(R.string.tags_mixed)) + " · " +
                        stringResource(if (sources.size > 1) R.string.tags_mixed_source else if (sources.singleOrNull() == true) R.string.tag_manual else R.string.tags_automatic),
                        style = MaterialTheme.typography.bodySmall)
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        FilterChip(
                            selected = isTagChoiceSelected(initial, edits, dimension, null),
                            enabled = !busy,
                            onClick = { edits = toggleTagChoice(initial, edits, dimension, null) },
                            label = { Text(stringResource(R.string.tags_automatic)) },
                            colors = selectedChipColors(),
                            modifier = Modifier.testTag("batch_auto_${dimension.name}"),
                        )
                        Tag.of(dimension).forEach { tag ->
                            FilterChip(
                                selected = isTagChoiceSelected(initial, edits, dimension, tag),
                                enabled = !busy,
                                onClick = { edits = toggleTagChoice(initial, edits, dimension, tag) },
                                label = { Text(tagLabel(tag)) },
                                colors = selectedChipColors(),
                                modifier = Modifier.testTag("batch_${tag.name}"),
                            )
                        }
                    }
                } }
                languages?.let { currentLanguages ->
                    val initialLang = initialLanguageChoice(currentLanguages)
                    Text(stringResource(R.string.language_group), Modifier.padding(top = 12.dp), color = MaterialTheme.colorScheme.primary)
                    val distinctLangs = currentLanguages.distinct()
                    val langSummary = if (distinctLangs.size > 1) {
                        stringResource(R.string.tags_mixed)
                    } else {
                        distinctLangs.firstOrNull()?.let { result ->
                            val label = when (result.state) {
                                "instrumental" -> stringResource(R.string.tag_instrumental)
                                "unknown" -> stringResource(R.string.language_unknown)
                                else -> result.languages.map { code -> when (code) {
                                    "zh", "yue" -> stringResource(R.string.language_chinese)
                                    "en" -> stringResource(R.string.language_english)
                                    else -> stringResource(R.string.language_other)
                                } }.distinct().joinToString(" / ")
                            }
                            label + " · " + stringResource(if (result.source == "MANUAL") R.string.tag_manual else R.string.tags_automatic)
                        } ?: (stringResource(R.string.language_unknown) + " · " + stringResource(R.string.tags_automatic))
                    }
                    Text(langSummary, style = MaterialTheme.typography.bodySmall)
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        LANGUAGE_CHOICES.forEach { (code, labelRes) ->
                            FilterChip(
                                selected = isLanguageChoiceSelected(initialLang, languageEdit, code),
                                enabled = !busy,
                                onClick = { languageEdit = toggleLanguageChoice(initialLang, languageEdit, code) },
                                label = { Text(stringResource(labelRes)) },
                                colors = selectedChipColors(),
                                modifier = Modifier.testTag("language_set_$code"),
                            )
                        }
                    }
                    TextButton(
                        enabled = !busy && !task.busy,
                        onClick = {
                            if (!vm.languageAnalysis.modelReady) download = true
                            else vm.languageAnalysis.start(targets = tracks, force = true)
                        },
                        contentPadding = PaddingValues(horizontal = 0.dp, vertical = 4.dp),
                    ) { Text(stringResource(R.string.language_reanalyze)) }
                }
                if (failed) Text(stringResource(R.string.tags_batch_failed), color = MaterialTheme.colorScheme.error)
            }
        },
        confirmButton = { TextButton(enabled = !busy && infos != null && languages != null && (edits.isNotEmpty() || languageEdit != null) && tracks.size <= 1000,
            onClick = {
                busy = true; failed = false
                scope.launch {
                    try {
                        if (edits.isNotEmpty()) { vm.applyTags(tracks, edits); edits = emptyMap() }
                        languageEdit?.let { vm.languages.setManual(tracks, it); languageEdit = null }
                        onDismiss()
                    }
                    catch (e: kotlinx.coroutines.CancellationException) { throw e }
                    catch (_: Exception) { failed = true }
                    finally { busy = false }
                }
            }, modifier = Modifier.testTag("batch_apply")) { Text(stringResource(R.string.tags_apply)) } },
        dismissButton = { TextButton(enabled = !busy, onClick = onDismiss) { Text(stringResource(R.string.cancel)) } },
    )
    if (download) LanguageDownloadDialog(onConfirm = { download = false; vm.languageAnalysis.start(true, tracks, true) }, onDismiss = { download = false })
}
