package com.tinyfish.jeekmusic.ui.main

import com.tinyfish.jeekmusic.ui.components.verticalScrollWithScrollbar
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.lifecycle.compose.LifecycleResumeEffect
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import androidx.hilt.lifecycle.viewmodel.compose.hiltViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.tinyfish.jeekmusic.BuildConfig
import com.tinyfish.jeekmusic.R
import com.jeektools.update.AppUpdater
import com.jeektools.update.UpdateState
import dagger.hilt.android.lifecycle.HiltViewModel
import javax.inject.Inject

@HiltViewModel
class UpdateViewModel @Inject constructor(val updater: AppUpdater) : ViewModel()

/** 发现新版本时的提示、下载进度和失败提示（需求 U-6）。放在最外层，设置页里手动检查时也能显示。 */
@Composable
fun UpdatePrompt(viewModel: UpdateViewModel = hiltViewModel()) {
    val updater = viewModel.updater
    val state by updater.state.collectAsStateWithLifecycle()
    val download by updater.downloads.status.collectAsStateWithLifecycle()
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()) { updater.onForeground() }
    val confirmation = rememberLauncherForActivityResult(ActivityResultContracts.StartActivityForResult()) { updater.onForeground() }
    LifecycleResumeEffect(updater, state is UpdateState.ConfirmationRequired) {
        updater.onForeground()
        // Only a resumed activity opens the platform confirmation, including after the app was
        // backgrounded. A broadcast receiver cannot reliably launch UI under BAL restrictions.
        if (state is UpdateState.ConfirmationRequired) {
            updater.installer.takeConfirmation()?.let {
                runCatching { confirmation.launch(it) }.onFailure { updater.installer.cancel() }
            }
        }
        onPauseOrDispose { }
    }
    when (val s = state) {
        UpdateState.Idle -> Unit
        is UpdateState.Available -> AlertDialog(
            onDismissRequest = { updater.dismiss(skip = false) },
            title = { Text(stringResource(R.string.update_available_title, s.info.versionName)) },
            text = {
                Column {
                    Text(
                        stringResource(R.string.update_current_version, BuildConfig.VERSION_NAME),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    if (s.info.notes.isNotEmpty()) {
                        Text(
                            s.info.notes,
                            Modifier.padding(top = 8.dp).heightIn(max = 240.dp).verticalScrollWithScrollbar(rememberScrollState()),
                            style = MaterialTheme.typography.bodyMedium,
                        )
                    }
                    val prepared = download.takeIf { it.versionCode == s.info.versionCode }
                    Text(stringResource(when {
                        prepared?.ready == true -> R.string.update_download_ready
                        prepared?.progress != null -> R.string.update_download_wifi_progress
                        else -> R.string.update_download_wifi_summary
                    }), Modifier.padding(top = 12.dp).testTag("update_preparation"), style = MaterialTheme.typography.bodySmall)
                    val preparedProgress = prepared?.progress
                    if (preparedProgress != null && !prepared.ready) {
                        LinearProgressIndicator(progress = { preparedProgress }, modifier = Modifier.fillMaxWidth().padding(top = 8.dp))
                    }
                }
            },
            confirmButton = {
                TextButton(onClick = { updater.downloadAndInstall(s.info) }, modifier = Modifier.testTag("update_install")) {
                    Text(stringResource(R.string.update_install))
                }
            },
            dismissButton = {
                Row {
                    TextButton(onClick = { updater.dismiss(skip = true) }) { Text(stringResource(R.string.update_skip)) }
                    TextButton(onClick = { updater.dismiss(skip = false) }) { Text(stringResource(R.string.update_later)) }
                }
            },
        )
        is UpdateState.Downloading -> AlertDialog(
            onDismissRequest = {},
            title = { Text(stringResource(R.string.update_downloading, s.info.versionName)) },
            text = {
                Column {
                    LinearProgressIndicator(progress = { s.progress }, modifier = Modifier.fillMaxWidth())
                    Text("${(s.progress * 100).toInt()}%", Modifier.padding(top = 8.dp), style = MaterialTheme.typography.bodySmall)
                }
            },
            confirmButton = {},
        )
        is UpdateState.PermissionRequired -> AlertDialog(
            onDismissRequest = { updater.dismiss(skip = false) },
            title = { Text(stringResource(R.string.update_permission_title)) },
            text = { Text(stringResource(R.string.update_permission_summary)) },
            confirmButton = {
                TextButton(onClick = {
                    runCatching { permission.launch(updater.installer.permissionIntent()) }
                        .onFailure { updater.dismiss(skip = false) }
                }, modifier = Modifier.testTag("update_allow_installs")) { Text(stringResource(R.string.update_open_settings)) }
            },
            dismissButton = { TextButton(onClick = { updater.dismiss(skip = false) }) { Text(stringResource(R.string.update_later)) } },
        )
        is UpdateState.Installing -> AlertDialog(
            onDismissRequest = {},
            title = { Text(stringResource(R.string.update_installing)) },
            text = { Text(stringResource(R.string.update_installing_summary)) },
            confirmButton = {},
            dismissButton = { TextButton(onClick = { updater.installer.cancel() }) { Text(stringResource(R.string.close)) } },
        )
        is UpdateState.ConfirmationRequired -> AlertDialog(
            onDismissRequest = { updater.installer.cancel() },
            title = { Text(stringResource(R.string.update_confirmation_title)) },
            text = { Text(stringResource(R.string.update_confirmation_summary)) },
            confirmButton = {
                TextButton(onClick = {
                    val intent = updater.installer.takeConfirmation()
                    if (intent != null) runCatching { confirmation.launch(intent) }.onFailure { updater.installer.cancel() }
                    else updater.retryConfirmation()
                }, modifier = Modifier.testTag("update_continue_confirmation")) { Text(stringResource(R.string.update_continue)) }
            },
            dismissButton = { TextButton(onClick = { updater.installer.cancel() }) { Text(stringResource(R.string.close)) } },
        )
        is UpdateState.Failed -> AlertDialog(
            onDismissRequest = { updater.dismiss(skip = false) },
            title = { Text(stringResource(R.string.update_failed)) },
            text = { Text(s.message ?: stringResource(R.string.update_failed_unknown)) },
            confirmButton = { TextButton(onClick = { updater.downloadAndInstall(s.info) }) { Text(stringResource(R.string.retry)) } },
            dismissButton = { TextButton(onClick = { updater.dismiss(skip = false) }) { Text(stringResource(R.string.close)) } },
        )
    }
}
