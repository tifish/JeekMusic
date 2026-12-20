package com.tinyfish.jeekmusic.ui.settings

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.sync.LanPairingUiState
import com.tinyfish.jeekmusic.data.sync.LanSyncService

@Composable
fun LanPairingDialogs(lan: LanSyncService) {
    val state by lan.lanPairing.uiState.collectAsStateWithLifecycle()
    when (val s = state) {
        LanPairingUiState.Idle -> Unit
        is LanPairingUiState.PromptConnect -> {
            val endpoint = s.server.hosts.firstOrNull().orEmpty()
            AlertDialog(
                onDismissRequest = lan.lanPairing::dismissPrompt,
                title = { Text(stringResource(R.string.lan_discover_found_title)) },
                text = {
                    Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Text(stringResource(R.string.lan_discover_found_message, s.server.name, endpoint))
                        TextButton(onClick = { lan.lanPairing.ignoreServer(s.server) }) {
                            Text(stringResource(R.string.lan_discover_ignore))
                        }
                    }
                },
                confirmButton = {
                    TextButton(onClick = { lan.lanPairing.confirmConnect(s.server) }) {
                        Text(stringResource(R.string.lan_discover_connect))
                    }
                },
                dismissButton = {
                    TextButton(onClick = lan.lanPairing::dismissPrompt) {
                        Text(stringResource(R.string.lan_discover_later))
                    }
                },
            )
        }
        is LanPairingUiState.Requesting -> {
            AlertDialog(
                onDismissRequest = lan.lanPairing::cancelPairing,
                title = { Text(stringResource(R.string.lan_discover_requesting_title)) },
                text = {
                    Row(
                        modifier = Modifier.fillMaxWidth().padding(vertical = 8.dp),
                        horizontalArrangement = Arrangement.spacedBy(16.dp),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        CircularProgressIndicator()
                        Text(stringResource(R.string.lan_discover_requesting_message, s.server.name))
                    }
                },
                confirmButton = {
                    TextButton(onClick = lan.lanPairing::cancelPairing) {
                        Text(stringResource(R.string.cancel))
                    }
                },
            )
        }
        is LanPairingUiState.WaitingDesktopConfirm -> {
            AlertDialog(
                onDismissRequest = lan.lanPairing::cancelPairing,
                title = { Text(stringResource(R.string.lan_confirm_waiting_title)) },
                text = {
                    Column(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalAlignment = Alignment.CenterHorizontally,
                        verticalArrangement = Arrangement.spacedBy(10.dp),
                    ) {
                        Text(stringResource(R.string.lan_confirm_waiting_message, s.server.name))
                        Text(
                            text = s.code,
                            fontSize = 44.sp,
                            fontWeight = FontWeight.Bold,
                            color = MaterialTheme.colorScheme.primary,
                        )
                        Text(
                            text = stringResource(R.string.lan_confirm_remaining_seconds, s.remainingSeconds),
                            style = MaterialTheme.typography.bodySmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                        )
                    }
                },
                confirmButton = {
                    TextButton(onClick = lan.lanPairing::cancelPairing) {
                        Text(stringResource(R.string.cancel))
                    }
                },
            )
        }
        is LanPairingUiState.ResultError -> {
            val detail = when (s.reasonCode) {
                "wrong_code" -> stringResource(R.string.lan_confirm_error_wrong_code)
                "user_rejected" -> stringResource(R.string.lan_confirm_error_rejected)
                "expired" -> stringResource(R.string.lan_confirm_error_expired)
                "pairing_in_progress" -> stringResource(R.string.lan_confirm_error_busy)
                "rate_limited" -> stringResource(R.string.lan_confirm_error_rate_limited)
                else -> stringResource(R.string.lan_confirm_error_network)
            }
            AlertDialog(
                onDismissRequest = lan.lanPairing::clearError,
                title = { Text(stringResource(R.string.lan_confirm_error_title)) },
                text = { Text(detail) },
                confirmButton = {
                    TextButton(onClick = { lan.lanPairing.confirmConnect(s.server) }) {
                        Text(stringResource(R.string.lan_confirm_retry))
                    }
                },
                dismissButton = {
                    TextButton(onClick = lan.lanPairing::clearError) {
                        Text(stringResource(R.string.cancel))
                    }
                },
            )
        }
    }
}
