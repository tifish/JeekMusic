package com.tinyfish.jeekmusic.ui.settings

import com.tinyfish.jeekmusic.ui.components.verticalScrollWithScrollbar
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.unit.dp
import com.tinyfish.jeekmusic.R

/** 第三方库及其许可证（docs/design.md §13）。 */
private val THIRD_PARTY_LICENSES = listOf(
    "Android Jetpack (AndroidX, Compose, Room, DataStore, WorkManager, Navigation 3)" to "Apache-2.0",
    "CameraX" to "Apache-2.0",
    "Google ML Kit Barcode Scanning (bundled model)" to "ML Kit Terms of Service (developers.google.com/ml-kit/terms); bundled third-party notices",
    "Media3 / ExoPlayer" to "Apache-2.0",
    "Kotlin, kotlinx.coroutines" to "Apache-2.0",
    "Dagger / Hilt" to "Apache-2.0",
    "Coil" to "Apache-2.0",
    "Reorderable (Calvin Liang)" to "Apache-2.0",
    "Kyant0/taglib" to "Apache-2.0",
    "TagLib" to "LGPL-2.1 / MPL-1.1",
    "ONNX Runtime (Android)" to "MIT",
    "LAION CLAP2-XXS audio encoder (QInt8 ONNX)" to "Apache-2.0 — licenses/clap2-LICENSE.txt in APK assets",
    "whisper.cpp / ggml (pinned CPU runtime)" to "MIT — licenses/whisper-cpp-LICENSE.txt in APK assets",
    "Whisper tiny multilingual model (OpenAI, downloaded on request)" to "MIT — licenses/whisper-model-LICENSE.txt in APK assets",
    "LRCLIB (lrclib.net)" to "Online lyrics database, used only when online lyrics are turned on",
)

@Composable
fun LicensesDialog(onDismiss: () -> Unit) {
    val licenses = listOf(stringResource(R.string.app_name) to "MIT") + THIRD_PARTY_LICENSES
    AlertDialog(
        onDismissRequest = onDismiss,
        title = { Text(stringResource(R.string.settings_licenses)) },
        text = {
            Column(Modifier.verticalScrollWithScrollbar(rememberScrollState())) {
                licenses.forEach { (name, license) ->
                    Column(Modifier.padding(vertical = 6.dp)) {
                        Text(name, style = MaterialTheme.typography.bodyMedium)
                        Text(license, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                }
            }
        },
        confirmButton = { TextButton(onClick = onDismiss) { Text(stringResource(R.string.confirm)) } },
    )
}
