package com.tinyfish.jeekmusic.ui.settings

import android.net.Uri
import android.Manifest
import android.os.Build
import android.os.Environment
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.pm.PackageManager
import android.net.wifi.WifiManager
import android.provider.Settings
import android.provider.DocumentsContract
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalResources
import androidx.compose.ui.text.style.TextOverflow
import androidx.core.content.ContextCompat
import androidx.lifecycle.compose.LifecycleResumeEffect
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.testTagsAsResourceId
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.tinyfish.jeekmusic.R
import androidx.compose.foundation.shape.RoundedCornerShape
import com.tinyfish.jeekmusic.data.sync.FileReconciliation
import com.tinyfish.jeekmusic.data.sync.LanConnectionRoute
import com.tinyfish.jeekmusic.data.sync.LanMappingTargets
import com.tinyfish.jeekmusic.data.sync.LanMappingBusyException
import com.tinyfish.jeekmusic.data.sync.LanPeerRoute
import com.tinyfish.jeekmusic.data.sync.LanPeerSettings
import com.tinyfish.jeekmusic.data.sync.LanSyncService
import com.tinyfish.jeekmusic.data.sync.SyncNetworkPolicy
import com.tinyfish.jeekmusic.data.sync.LanInvitation
import com.tinyfish.jeekmusic.data.sync.LanProtocol
import com.tinyfish.jeekmusic.data.sync.LanRemoteException
import com.tinyfish.jeekmusic.data.sync.WifiCandidate
import com.tinyfish.jeekmusic.data.sync.WifiCandidateSource
import com.tinyfish.jeekmusic.data.sync.WifiSyncHelper
import com.tinyfish.jeekmusic.data.sync.isWifiSsidExcluded
import com.tinyfish.jeekmusic.data.sync.normalizeWifiSsid
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.CancellationException
import org.json.JSONObject

@OptIn(ExperimentalLayoutApi::class)
@Composable
fun LanSyncSettings(lan: LanSyncService) {
    val status by lan.status.collectAsStateWithLifecycle()
    val schedule by lan.schedule.collectAsStateWithLifecycle()
    val network by lan.networkPolicy.state.collectAsStateWithLifecycle()
    val revision by lan.revision.collectAsStateWithLifecycle()
    val storeRevision by lan.store.revision.collectAsStateWithLifecycle()
    val liveRoutes by lan.liveRoutes.collectAsStateWithLifecycle()
    val lanScanning by lan.lanPairing.isScanning.collectAsStateWithLifecycle()
    val lanScanEmpty by lan.lanPairing.lastScanEmpty.collectAsStateWithLifecycle()
    val ignoredCount = remember(revision, storeRevision) { lan.store.ignoredLanServers().size }
    val scope = rememberCoroutineScope()
    val context = LocalContext.current
    val resources = LocalResources.current
    var mtimeAllowed by remember { mutableStateOf(Environment.isExternalStorageManager()) }
    var wifiLocationGranted by remember { mutableStateOf(WifiSyncHelper.hasWifiSsidPermission(context)) }
    var localNetworkGranted by remember { mutableStateOf(SyncNetworkPolicy.hasLocalNetworkPermission(context)) }
    var managingExcludedWifis by remember { mutableStateOf(false) }
    var resumeCount by remember { mutableIntStateOf(0) }
    var clockTick by remember { mutableIntStateOf(0) }
    val localNetworkPermission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        localNetworkGranted = allowed || SyncNetworkPolicy.hasLocalNetworkPermission(context)
    }
    LifecycleResumeEffect(Unit) {
        mtimeAllowed = Environment.isExternalStorageManager()
        wifiLocationGranted = WifiSyncHelper.hasWifiSsidPermission(context)
        localNetworkGranted = SyncNetworkPolicy.hasLocalNetworkPermission(context)
        resumeCount++
        onPauseOrDispose {}
    }
    val peers = remember(revision, storeRevision) { lan.store.peers() }
    val selectedPeer = remember(revision, storeRevision) { lan.store.selectedPeerId() }
    val mappings = remember(revision, storeRevision) { lan.store.mappings().filter { it.optString("peerId") == selectedPeer } }
    val connection = peers.singleOrNull { it.getString("peerId") == selectedPeer }
    val paired = connection != null
    val nowMs = remember(clockTick, revision, storeRevision, schedule.backoffUntil) { System.currentTimeMillis() }
    val nextBackoffExpiry = remember(peers, schedule.backoffUntil, nowMs) {
        buildList {
            if (schedule.backoffUntil > nowMs) add(schedule.backoffUntil)
            for (peer in peers) {
                val until = peer.optJSONObject("schedule")?.optLong("backoffUntil") ?: 0L
                if (until > nowMs) add(until)
            }
        }.minOrNull()
    }
    LaunchedEffect(nextBackoffExpiry) {
        val target = nextBackoffExpiry ?: return@LaunchedEffect
        val waitMs = (target - System.currentTimeMillis()).coerceAtLeast(0L) + 50L
        delay(waitMs)
        clockTick++
    }
    LaunchedEffect(selectedPeer, network.wifiOnly, network.wifiConnected, network.blockedWifiSsid, localNetworkGranted, resumeCount) {
        if (selectedPeer.isNotEmpty()) {
            lan.probeConnection(selectedPeer, showChecking = liveRoutes[selectedPeer] == null)
        }
    }
    var scanning by remember { mutableStateOf(false) }
    var cameraDenied by remember { mutableStateOf(false) }
    var candidate by remember { mutableStateOf<LanInvitation?>(null) }
    var notice by remember { mutableStateOf<String?>(null) }
    val cameraPermission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        if (allowed) scanning = true else cameraDenied = true
    }
    var pairing by remember { mutableStateOf(false) }
    var invitation by remember { mutableStateOf("") }
    var roots by remember { mutableStateOf<List<JSONObject>?>(null) }
    var choosingRoots by remember { mutableStateOf(false) }
    var rootsError by remember { mutableStateOf<String?>(null) }
    var editing by remember { mutableStateOf<JSONObject?>(null) }
    var error by remember { mutableStateOf<String?>(null) }
    var busy by remember { mutableStateOf(false) }
    var forget by remember { mutableStateOf<JSONObject?>(null) }
    var forgetPeer by remember { mutableStateOf<JSONObject?>(null) }
    var details by rememberSaveable { mutableStateOf(false) }
    val enabledMappings = mappings.any { LanMappingTargets.isCurrent(it) && it.optBoolean("enabled", true) }
    suspend fun refreshRoots() {
        busy = true; rootsError = null
        try { roots = lan.roots() }
        catch (e: CancellationException) { throw e }
        catch (e: Exception) { rootsError = resources.getString(R.string.lan_roots_failed, e.message.orEmpty()) }
        finally { busy = false }
    }
    Column(Modifier.fillMaxWidth()) {
        SettingsSectionHeader(stringResource(R.string.sync_connection))
        SettingSummary(stringResource(R.string.lan_intro), Modifier.padding(horizontal = 16.dp, vertical = 8.dp))
        if (connection != null) {
            val liveRoute = liveRoutes[selectedPeer]
            PeerConnectionStatusCard(
                peer = connection,
                liveRoute = liveRoute,
                enabled = !busy,
                onRecheck = { scope.launch { lan.probeConnection(selectedPeer, showChecking = true) } },
                modifier = Modifier.padding(horizontal = 16.dp, vertical = 6.dp).testTag("lan_connection"),
            )
        } else {
            SettingSummary(
                stringResource(R.string.sync_not_paired),
                Modifier.padding(horizontal = 16.dp, vertical = 8.dp).testTag("lan_connection"),
            )
        }
        if (!localNetworkGranted && Build.VERSION.SDK_INT >= Build.VERSION_CODES.CINNAMON_BUN) {
            Surface(
                modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 6.dp).testTag("lan_local_network_permission_card"),
                shape = RoundedCornerShape(12.dp),
                color = MaterialTheme.colorScheme.errorContainer,
            ) {
                Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text(
                        stringResource(R.string.sync_local_network_permission_title),
                        style = MaterialTheme.typography.titleSmall,
                        color = MaterialTheme.colorScheme.onErrorContainer,
                    )
                    Text(
                        stringResource(R.string.sync_local_network_permission_help),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onErrorContainer,
                    )
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        Button(onClick = { localNetworkPermission.launch(Manifest.permission.ACCESS_LOCAL_NETWORK) }) {
                            Text(stringResource(R.string.sync_local_network_permission_grant))
                        }
                        OutlinedButton(onClick = {
                            context.startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:${context.packageName}")))
                        }) {
                            Text(stringResource(R.string.lan_open_settings))
                        }
                    }
                }
            }
        }
        for (peer in peers) {
            val id = peer.getString("peerId")
            val peerLiveRoute = liveRoutes[id]
            val summary = stringResource(peerRowSummaryRes(peer, selectedPeer, peerLiveRoute, nowMs))
            val source = peer.optString("source", "paired")
            val introducer = peer.optString("introducedBy")
            val authSummary = when {
                source == "mesh" && introducer.isNotEmpty() -> stringResource(R.string.sync_peer_mesh_by, introducer)
                source == "mesh" -> stringResource(R.string.sync_peer_mesh_auto)
                else -> stringResource(R.string.sync_peer_direct_paired)
            }
            val syncEnabled = LanPeerSettings.isSyncEnabled(peer)
            SettingItem(
                peer.optString("name", peer.optString("host")),
                summary = "${formatPeerEndpoints(peer, peerLiveRoute)}\n$authSummary · $summary",
                enabled = !busy,
                modifier = Modifier.testTag("sync_peer_$id"),
                onClick = { lan.selectPeer(id); roots = null; rootsError = null },
            )
            SwitchRow(
                title = stringResource(R.string.sync_peer_enable_sync),
                summary = if (syncEnabled) stringResource(R.string.sync_peer_sync_on_help) else stringResource(R.string.sync_peer_sync_off_help),
                checked = syncEnabled,
                enabled = !busy,
                modifier = Modifier.testTag("sync_peer_enabled_$id"),
                onChange = { lan.setPeerSyncEnabled(id, it) },
            )
        }
        if (paired) {
            SettingItem(
                stringResource(R.string.sync_peer_forget),
                summary = stringResource(R.string.sync_peer_forget_help),
                enabled = !busy && !status.running,
                modifier = Modifier.testTag("sync_peer_forget"),
                onClick = { forgetPeer = connection },
            )
            SettingItem(
                stringResource(R.string.sync_mesh_now),
                enabled = !busy && !status.running,
                modifier = Modifier.testTag("sync_mesh_now"),
                onClick = {
                    scope.launch {
                        busy = true
                        try { lan.synchronizeMesh() }
                        catch (e: Exception) { if (e is CancellationException) throw e; error = e.message ?: e.javaClass.simpleName }
                        finally { busy = false }
                    }
                },
            )
        }
        SettingItem(
            stringResource(R.string.lan_discover_scan),
            summary = if (lanScanning) stringResource(R.string.lan_discover_scanning)
            else if (lanScanEmpty) stringResource(R.string.lan_discover_none_found)
            else stringResource(R.string.lan_discover_scan_summary),
            enabled = !busy && !status.running && !lanScanning,
            modifier = Modifier.testTag("lan_discover_scan"),
            onClick = { lan.lanPairing.scanManually() },
        )
        if (ignoredCount > 0) {
            SettingItem(
                stringResource(R.string.lan_discover_reset_ignored),
                summary = stringResource(R.string.lan_discover_reset_ignored_summary, ignoredCount),
                enabled = !busy && !status.running,
                onClick = { lan.lanPairing.clearIgnoredServers() },
            )
        }
        SettingItem(stringResource(R.string.lan_scan), enabled = !busy && !status.running, modifier = Modifier.testTag("lan_scan"), onClick = {
            if (ContextCompat.checkSelfPermission(context, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) scanning = true
            else cameraPermission.launch(Manifest.permission.CAMERA)
        })
        SettingItem(stringResource(R.string.lan_pair_manual), modifier = Modifier.testTag("lan_pair_manual"),
            enabled = !busy && !status.running, onClick = { pairing = true })
        notice?.let { SettingSummary(it, Modifier.padding(horizontal = 16.dp)) }
        SettingsSectionHeader(stringResource(R.string.sync_folders))
        SettingSummary(stringResource(R.string.sync_folders_help), Modifier.padding(horizontal = 16.dp, vertical = 8.dp))
        SettingItem(stringResource(R.string.lan_files_access), summary = stringResource(if (mtimeAllowed) R.string.lan_files_access_allowed else R.string.lan_files_access_needed), modifier = Modifier.testTag("lan_files_access"), onClick = {
            context.startActivity(Intent(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION, Uri.parse("package:${context.packageName}")))
        })
        SettingItem(stringResource(R.string.lan_choose_roots), summary = stringResource(if (paired) R.string.lan_manual else R.string.sync_pair_first), modifier = Modifier.testTag("lan_choose_roots"), enabled = paired && !busy && !status.running, onClick = {
            if (!busy && !status.running) { choosingRoots = true; scope.launch { refreshRoots() } }
        })
        if (busy) LinearProgressIndicator(Modifier.fillMaxWidth().padding(16.dp))
        for (m in mappings) {
            key(m.getString("key")) {
                val selected = m.getJSONArray("selection").let { a -> List(a.length()) { a.getString(it).ifEmpty { "/" } }.joinToString(", ") }
                val current = LanMappingTargets.isCurrent(m)
                SettingItem(m.getString("name"), summary = (if (current) targetLabel(Uri.parse(m.getString("treeUri"))) else m.getString("relative") + "\n" + stringResource(R.string.lan_mapping_reselect)) + "\n" + selected, enabled = !status.running, onClick = { editing = m })
                SwitchRow(title = stringResource(R.string.lan_enable), summary = stringResource(R.string.lan_pause_keep),
                    checked = current && m.optBoolean("enabled", true), enabled = current,
                    modifier = Modifier.testTag("lan_mapping_enabled_${m.getString("rootId")}"),
                    onChange = { runCatching { lan.setEnabled(m.getString("rootId"), it, m.getString("peerId")) }.onFailure { e -> error = e.message ?: e.javaClass.simpleName } })
                if (current) {
                    val direction = m.optString("direction", FileReconciliation.DIRECTION_SEND_RECEIVE)
                    FlowRow(Modifier.fillMaxWidth().padding(horizontal = 16.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        FilterChip(
                            selected = direction == FileReconciliation.DIRECTION_SEND_RECEIVE,
                            enabled = !status.running,
                            onClick = { runCatching { lan.setDirection(m.getString("rootId"), FileReconciliation.DIRECTION_SEND_RECEIVE, m.getString("peerId")) }.onFailure { e -> error = e.message ?: e.javaClass.simpleName } },
                            label = { Text(stringResource(R.string.sync_direction_send_receive)) },
                            modifier = Modifier.testTag("lan_dir_send_receive_${m.getString("rootId")}"),
                        )
                        FilterChip(
                            selected = direction == FileReconciliation.DIRECTION_SEND_ONLY,
                            enabled = !status.running,
                            onClick = { runCatching { lan.setDirection(m.getString("rootId"), FileReconciliation.DIRECTION_SEND_ONLY, m.getString("peerId")) }.onFailure { e -> error = e.message ?: e.javaClass.simpleName } },
                            label = { Text(stringResource(R.string.sync_direction_send_only)) },
                            modifier = Modifier.testTag("lan_dir_send_only_${m.getString("rootId")}"),
                        )
                        FilterChip(
                            selected = direction == FileReconciliation.DIRECTION_RECEIVE_ONLY,
                            enabled = !status.running,
                            onClick = { runCatching { lan.setDirection(m.getString("rootId"), FileReconciliation.DIRECTION_RECEIVE_ONLY, m.getString("peerId")) }.onFailure { e -> error = e.message ?: e.javaClass.simpleName } },
                            label = { Text(stringResource(R.string.sync_direction_receive_only)) },
                            modifier = Modifier.testTag("lan_dir_receive_only_${m.getString("rootId")}"),
                        )
                    }
                }
                FlowRow(Modifier.fillMaxWidth().padding(horizontal = 16.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    OutlinedButton(enabled = !status.running, onClick = { forget = m }) { Text(stringResource(R.string.lan_forget)) }
                }
            }
        }
        SettingsSectionHeader(stringResource(R.string.sync_automation))
        SettingSummary(stringResource(R.string.sync_audio_reuse_help), Modifier.padding(horizontal = 16.dp, vertical = 8.dp))
        SettingSummary(stringResource(R.string.sync_incremental_help), Modifier.padding(horizontal = 16.dp, vertical = 8.dp))
        SwitchRow(stringResource(R.string.sync_wifi_only), network.wifiOnly,
            lan.networkPolicy::setWifiOnly, summary = stringResource(R.string.sync_wifi_only_summary),
            modifier = Modifier.testTag("sync_wifi_only"))
        val excludedSummary = when {
            network.excludedWifis.isEmpty() -> stringResource(R.string.sync_excluded_wifis_empty)
            network.excludedWifis.size <= 2 -> stringResource(R.string.sync_excluded_wifis_summary_few, network.excludedWifis.joinToString(", "))
            else -> stringResource(R.string.sync_excluded_wifis_summary_many, network.excludedWifis.size, network.excludedWifis.take(2).joinToString(", "))
        }
        SettingItem(
            title = stringResource(R.string.sync_excluded_wifis),
            summary = excludedSummary,
            modifier = Modifier.testTag("sync_excluded_wifis"),
            onClick = { managingExcludedWifis = true },
        )
        if (network.excludedWifis.isNotEmpty() && !wifiLocationGranted) {
            Text(
                stringResource(R.string.sync_excluded_wifis_permission_warning),
                color = MaterialTheme.colorScheme.error,
                style = MaterialTheme.typography.bodySmall,
                modifier = Modifier.padding(horizontal = 16.dp, vertical = 4.dp),
            )
        }
        SettingSummary(stringResource(if(schedule.cancelled) R.string.lan_auto_cancelled else R.string.lan_auto_help), Modifier.padding(horizontal = 16.dp, vertical = 8.dp).testTag("lan_auto_status"))
        val blockedWifi = network.blockedWifiSsid
        val selectedLiveRoute = liveRoutes[selectedPeer]
        val scheduleSummary = when {
            !blockedWifi.isNullOrBlank() -> stringResource(R.string.sync_wifi_excluded_waiting, blockedWifi)
            network.waitingForWifi -> stringResource(R.string.sync_wifi_waiting)
            status.running && !status.quiet -> stringResource(R.string.settings_group_sync_running)
            !paired -> stringResource(R.string.sync_pair_first)
            !enabledMappings -> stringResource(R.string.sync_no_enabled_folders)
            schedule.cancelled -> stringResource(R.string.sync_cancelled)
            schedule.state=="waiting_for_background" -> stringResource(R.string.lan_background_waiting)
            schedule.backoffUntil > nowMs -> stringResource(retryWaitingStringRes(selectedLiveRoute))
            schedule.watchFailed -> stringResource(R.string.sync_watch_limited)
            schedule.foreground && schedule.watchDirectories > 0 -> stringResource(R.string.sync_watching)
            else -> stringResource(R.string.sync_waiting)
        }
        SettingSummary(scheduleSummary, Modifier.padding(horizontal = 16.dp, vertical = 8.dp).testTag("lan_schedule"))
        if (schedule.lastSuccess > 0) SettingSummary(stringResource(R.string.sync_last_success,
            java.text.DateFormat.getDateTimeInstance().format(java.util.Date(schedule.lastSuccess))), Modifier.padding(horizontal = 16.dp, vertical = 8.dp))
        FlowRow(Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 8.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Button(enabled = paired && !busy && !status.running && enabledMappings, onClick = { lan.start(selectedPeer) }, modifier = Modifier.testTag("lan_start")) { Text(stringResource(R.string.lan_start)) }
            OutlinedButton(enabled = paired && !busy && !status.running && enabledMappings, onClick = { lan.refresh(selectedPeer) }, modifier = Modifier.testTag("lan_refresh")) { Text(stringResource(R.string.sync_refresh_external)) }
            OutlinedButton(enabled = status.running || (paired && enabledMappings && !schedule.cancelled), onClick = { lan.cancel(selectedPeer) }, modifier = Modifier.testTag("lan_cancel")) { Text(stringResource(R.string.cancel)) }
        }
        if (status.running && !status.quiet) LinearProgressIndicator(Modifier.fillMaxWidth().padding(horizontal = 16.dp).testTag("lan_progress"))
        if (!status.quiet && status.text.isNotBlank()) SettingSummary(status.text, Modifier.padding(horizontal = 16.dp, vertical = 8.dp).testTag("lan_status"))
        if(!status.quiet && status.fileProcessed>0) SettingSummary(stringResource(R.string.lan_file_summary,status.fileProcessed,status.fileActions.values.sum(),status.fileConflicts.size,status.fileDeferredCount),Modifier.padding(16.dp))
        if(status.lastReusedFiles>0) SettingSummary(stringResource(R.string.sync_audio_reused,status.lastReusedFiles,java.text.NumberFormat.getIntegerInstance().format(status.lastReusedBytes)),Modifier.padding(horizontal = 16.dp, vertical = 8.dp).testTag("lan_audio_reused"))
        for(conflict in status.fileConflicts.take(20)) SyncConflictCard(conflict) { lan.resolveConflict(conflict.getString("id"),it) }
        if (status.total > 0) Text(stringResource(R.string.sync_transfer_progress,status.done / 1024,status.total / 1024), Modifier.padding(horizontal = 16.dp))
        if (status.precisionNs > 0) Text(stringResource(R.string.lan_precision_summary, stringResource(when (status.precisionNs) {
            1_000L -> R.string.lan_microsecond; 1_000_000L -> R.string.lan_millisecond; 1_000_000_000L -> R.string.lan_second; else -> R.string.lan_two_seconds
        })), modifier = Modifier.padding(horizontal = 16.dp), style = MaterialTheme.typography.bodySmall)
        if (mappings.isNotEmpty() || status.timeDetails.isNotEmpty()) OutlinedButton(onClick = { details = !details }) { Text(stringResource(if (details) R.string.lan_hide_details else R.string.lan_details)) }
        if (details) {
            for (m in mappings) Text("${m.getString("name")}\n${m.getString("rootId")}\n${m.getString("treeUri")}\n${m.getString("relative")}", Modifier.padding(horizontal = 16.dp), style = MaterialTheme.typography.bodySmall)
            for (detail in status.timeDetails) Text(detail, Modifier.padding(horizontal = 16.dp), style = MaterialTheme.typography.bodySmall)
        }
        for (problem in status.problems.take(20)) Text(problem, color = MaterialTheme.colorScheme.error, modifier = Modifier.padding(horizontal = 16.dp))
    }
    if (pairing) AlertDialog(modifier = Modifier.semantics { testTagsAsResourceId = true }, onDismissRequest = { if (!busy) { pairing = false; invitation = "" } }, title = { Text(stringResource(R.string.lan_pair)) },
        text = { Column { Text(stringResource(R.string.lan_invite_hint)); OutlinedTextField(invitation, { invitation = it }, label = { Text(stringResource(R.string.sync_invitation)) }, enabled = !busy, keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri, autoCorrectEnabled = false), modifier = Modifier.testTag("lan_invitation")) } },
        confirmButton = { TextButton(enabled = !busy && invitation.isNotBlank(), onClick = {
            try { candidate = LanInvitation.parse(invitation); pairing = false } catch (_: Exception) { invitation = ""; error = resources.getString(R.string.lan_invalid_invitation) }
        }) { Text(stringResource(R.string.lan_continue)) } }, dismissButton = { TextButton(enabled = !busy, onClick = { pairing = false; invitation = "" }) { Text(stringResource(R.string.cancel)) } })
    if (scanning) LanQrScanner(onResult = { raw ->
        scanning = false
        try { candidate = LanInvitation.parse(raw); invitation = raw }
        catch (_: Exception) { invitation = ""; error = resources.getString(R.string.lan_invalid_invitation) }
    }, onCancel = { scanning = false; notice = resources.getString(R.string.lan_scan_cancelled) },
        onFailure = { scanning = false; error = resources.getString(R.string.lan_camera_error) })
    if (cameraDenied) AlertDialog(onDismissRequest = { cameraDenied = false }, title = { Text(stringResource(R.string.lan_scan)) },
        text = { Text(stringResource(R.string.lan_camera_denied)) },
        confirmButton = { TextButton(onClick = { cameraDenied = false; context.startActivity(Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:${context.packageName}"))) }) { Text(stringResource(R.string.lan_open_settings)) } },
        dismissButton = { TextButton(onClick = { cameraDenied = false; pairing = true }) { Text(stringResource(R.string.lan_pair_manual)) } })
    candidate?.let { pc -> AlertDialog(onDismissRequest = { if (!busy) { candidate = null; invitation = "" } },
        title = { Text(stringResource(R.string.lan_pair)) }, text = { Column {
            Text(stringResource(R.string.lan_confirm_pc, pc.endpoint))
            if (busy) LinearProgressIndicator(Modifier.fillMaxWidth())
        } }, confirmButton = { TextButton(enabled = !busy, onClick = { scope.launch {
            busy = true
            var connected = false
            try { lan.pair(invitation); invitation = ""; candidate = null; notice = null; connected = true }
            catch (e: CancellationException) { throw e }
            catch (e: Exception) { invitation = ""; candidate = null; error = resources.getString(pairingError(e)) }
            finally { busy = false }
            if (connected) { roots = null; choosingRoots = true; refreshRoots() }
        } }) { Text(stringResource(R.string.lan_connect)) } },
        dismissButton = { TextButton(enabled = !busy, onClick = { candidate = null; invitation = "" }) { Text(stringResource(R.string.cancel)) } }) }
    if (choosingRoots) AlertDialog(modifier = Modifier.semantics { testTagsAsResourceId = true }, onDismissRequest = { if (!busy) choosingRoots = false }, title = { Text(stringResource(R.string.lan_choose_roots)) },
        text = { Column(Modifier.heightIn(max = 350.dp).verticalScroll(rememberScrollState())) {
            if (busy) LinearProgressIndicator(Modifier.fillMaxWidth().testTag("lan_roots_loading"))
            rootsError?.let { Text(it, color = MaterialTheme.colorScheme.error, modifier = Modifier.testTag("lan_roots_error")) }
            if (!busy && rootsError == null && roots?.isEmpty() == true) Text(stringResource(R.string.lan_no_roots), Modifier.testTag("lan_no_roots"))
            val list = roots.orEmpty()
            for (root in list) SettingItem(
                title = root.optString("name") + if (list.count { it.optString("name") == root.optString("name") } > 1) " · " + root.getString("rootId").take(8) else "",
                summary = if (!root.optBoolean("available")) stringResource(R.string.lan_offline) else null,
                enabled = !busy && rootsError == null,
                onClick = { editing = mappings.firstOrNull { it.getString("rootId") == root.getString("rootId") } ?: root; choosingRoots = false })
        } }, confirmButton = { TextButton(enabled = !busy && !status.running, onClick = { scope.launch { refreshRoots() } }, modifier = Modifier.testTag("lan_refresh_roots")) { Text(stringResource(R.string.lan_refresh_roots)) } },
        dismissButton = { TextButton(enabled = !busy, onClick = { choosingRoots = false }) { Text(stringResource(R.string.cancel)) } })
    editing?.let { root -> LanMappingDialog(lan, root, onDismiss = { editing = null }, onError = { error = it }) }
    forget?.let { m -> AlertDialog(onDismissRequest = { forget = null }, title = { Text(stringResource(R.string.lan_forget)) }, text = { Text(stringResource(R.string.lan_forget_confirm)) },
        confirmButton = { TextButton(onClick = { runCatching { lan.forget(m.getString("rootId"), m.getString("peerId")) }.onFailure { e -> error = e.message ?: e.javaClass.simpleName }; forget = null }) { Text(stringResource(R.string.confirm)) } },
        dismissButton = { TextButton(onClick = { forget = null }) { Text(stringResource(R.string.cancel)) } }) }
    forgetPeer?.let { peer -> AlertDialog(onDismissRequest={ forgetPeer=null },title={ Text(stringResource(R.string.sync_peer_forget)) },
        text={ Text(stringResource(R.string.sync_peer_forget_help)) },confirmButton={ TextButton(onClick={ runCatching { lan.forgetPeer(peer.getString("peerId")) }.onFailure { e -> error = e.message ?: e.javaClass.simpleName }; forgetPeer=null }) { Text(stringResource(R.string.confirm)) } },
        dismissButton={ TextButton(onClick={ forgetPeer=null }) { Text(stringResource(R.string.cancel)) } }) }
    if (managingExcludedWifis) {
        LanExcludedWifiDialog(
            lan = lan,
            excludedWifis = network.excludedWifis,
            onDismiss = {
                managingExcludedWifis = false
                wifiLocationGranted = WifiSyncHelper.hasWifiSsidPermission(context)
            },
        )
    }
    error?.let { message -> AlertDialog(onDismissRequest = { error = null }, title = { Text(stringResource(R.string.lan_issues)) }, text = { Text(message) },
        confirmButton = { TextButton(onClick = { error = null }) { Text(stringResource(R.string.confirm)) } }) }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun LanExcludedWifiDialog(
    lan: LanSyncService,
    excludedWifis: List<String>,
    onDismiss: () -> Unit,
) {
    val context = LocalContext.current
    var manualInput by remember { mutableStateOf("") }
    var hasFineLocation by remember { mutableStateOf(WifiSyncHelper.hasWifiSsidPermission(context)) }
    var hasBgLocation by remember { mutableStateOf(WifiSyncHelper.hasBackgroundWifiPermission(context)) }
    var locationEnabled by remember { mutableStateOf(WifiSyncHelper.isLocationServiceEnabled(context)) }
    var candidates by remember { mutableStateOf<List<WifiCandidate>>(emptyList()) }

    fun reloadCandidates(triggerScan: Boolean) {
        hasFineLocation = WifiSyncHelper.hasWifiSsidPermission(context)
        hasBgLocation = WifiSyncHelper.hasBackgroundWifiPermission(context)
        locationEnabled = WifiSyncHelper.isLocationServiceEnabled(context)
        candidates = lan.networkPolicy.availableWifiCandidates(triggerScan = triggerScan)
    }

    val locationPermission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        hasFineLocation = granted || WifiSyncHelper.hasWifiSsidPermission(context)
        reloadCandidates(triggerScan = true)
    }

    LifecycleResumeEffect(Unit) {
        reloadCandidates(triggerScan = true)
        onPauseOrDispose {}
    }

    DisposableEffect(context) {
        reloadCandidates(triggerScan = true)
        val receiver = object : BroadcastReceiver() {
            override fun onReceive(ctx: Context?, intent: Intent?) {
                reloadCandidates(triggerScan = false)
            }
        }
        val filter = IntentFilter(WifiManager.SCAN_RESULTS_AVAILABLE_ACTION)
        runCatching {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                context.registerReceiver(receiver, filter, Context.RECEIVER_NOT_EXPORTED)
            } else {
                @Suppress("DEPRECATION")
                context.registerReceiver(receiver, filter)
            }
        }
        onDispose { runCatching { context.unregisterReceiver(receiver) } }
    }

    AlertDialog(
        modifier = Modifier.semantics { testTagsAsResourceId = true },
        onDismissRequest = onDismiss,
        title = { Text(stringResource(R.string.sync_excluded_wifis)) },
        text = {
            Column(
                modifier = Modifier.fillMaxWidth().heightIn(max = 460.dp).verticalScroll(rememberScrollState()),
                verticalArrangement = Arrangement.spacedBy(10.dp),
            ) {
                Text(
                    stringResource(R.string.sync_excluded_wifis_help),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically,
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    OutlinedTextField(
                        value = manualInput,
                        onValueChange = { manualInput = it },
                        placeholder = { Text(stringResource(R.string.sync_excluded_wifis_input_hint)) },
                        singleLine = true,
                        modifier = Modifier.weight(1f).testTag("sync_excluded_wifi_input"),
                    )
                    OutlinedButton(
                        enabled = manualInput.isNotBlank(),
                        onClick = {
                            val normalized = normalizeWifiSsid(manualInput)
                            if (normalized != null) {
                                lan.networkPolicy.addExcludedWifi(normalized)
                                manualInput = ""
                            }
                        },
                        modifier = Modifier.testTag("sync_excluded_wifi_add"),
                    ) { Text(stringResource(R.string.sync_excluded_wifis_add)) }
                }

                if (excludedWifis.isNotEmpty()) {
                    Text(stringResource(R.string.sync_excluded_wifis_selected), style = MaterialTheme.typography.labelMedium)
                    FlowRow(
                        modifier = Modifier.fillMaxWidth(),
                        horizontalArrangement = Arrangement.spacedBy(6.dp),
                        verticalArrangement = Arrangement.spacedBy(4.dp),
                    ) {
                        for (ssid in excludedWifis) {
                            InputChip(
                                selected = true,
                                onClick = { lan.networkPolicy.removeExcludedWifi(ssid) },
                                label = { Text("$ssid  ×", maxLines = 1, overflow = TextOverflow.Ellipsis) },
                                modifier = Modifier.testTag("sync_excluded_wifi_chip_$ssid"),
                            )
                        }
                    }
                }

                HorizontalDivider()
                Row(
                    modifier = Modifier.fillMaxWidth(),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Text(
                        stringResource(R.string.sync_excluded_wifis_available),
                        style = MaterialTheme.typography.labelMedium,
                        modifier = Modifier.weight(1f),
                    )
                    TextButton(
                        onClick = {
                            if (!hasFineLocation) {
                                locationPermission.launch(Manifest.permission.ACCESS_FINE_LOCATION)
                            } else {
                                reloadCandidates(triggerScan = true)
                            }
                        },
                        modifier = Modifier.testTag("sync_excluded_wifi_refresh"),
                    ) { Text(stringResource(R.string.sync_excluded_wifis_refresh)) }
                }

                if (!hasFineLocation) {
                    Surface(
                        color = MaterialTheme.colorScheme.secondaryContainer,
                        shape = MaterialTheme.shapes.small,
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Column(Modifier.padding(10.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                            Text(
                                stringResource(R.string.sync_excluded_wifis_no_permission),
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSecondaryContainer,
                            )
                            TextButton(
                                onClick = { locationPermission.launch(Manifest.permission.ACCESS_FINE_LOCATION) },
                                modifier = Modifier.testTag("sync_excluded_wifi_grant_location"),
                            ) { Text(stringResource(R.string.sync_excluded_wifis_grant_permission)) }
                        }
                    }
                } else if (!locationEnabled) {
                    Surface(
                        color = MaterialTheme.colorScheme.secondaryContainer,
                        shape = MaterialTheme.shapes.small,
                        modifier = Modifier.fillMaxWidth(),
                    ) {
                        Row(
                            Modifier.fillMaxWidth().padding(10.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Text(
                                stringResource(R.string.sync_excluded_wifis_location_off),
                                style = MaterialTheme.typography.bodySmall,
                                color = MaterialTheme.colorScheme.onSecondaryContainer,
                                modifier = Modifier.weight(1f),
                            )
                            TextButton(onClick = { WifiSyncHelper.openLocationSettings(context) }) {
                                Text(stringResource(R.string.sync_excluded_wifis_open_location))
                            }
                        }
                    }
                } else if (excludedWifis.isNotEmpty() && !hasBgLocation && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    Row(
                        modifier = Modifier.fillMaxWidth(),
                        verticalAlignment = Alignment.CenterVertically,
                    ) {
                        Text(
                            stringResource(R.string.sync_excluded_wifis_bg_permission_hint),
                            style = MaterialTheme.typography.labelSmall,
                            color = MaterialTheme.colorScheme.onSurfaceVariant,
                            modifier = Modifier.weight(1f),
                        )
                        TextButton(onClick = { WifiSyncHelper.openAppPermissionSettings(context) }) {
                            Text(stringResource(R.string.sync_excluded_wifis_open_settings))
                        }
                    }
                }

                if (candidates.isEmpty()) {
                    Text(
                        stringResource(R.string.sync_excluded_wifis_none_found),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                } else {
                    for (candidate in candidates) {
                        val excluded = isWifiSsidExcluded(candidate.ssid, excludedWifis)
                        val sourceLabel = stringResource(
                            when (candidate.source) {
                                WifiCandidateSource.CURRENT -> R.string.sync_wifi_source_current
                                WifiCandidateSource.NEARBY -> R.string.sync_wifi_source_nearby
                                WifiCandidateSource.SAVED -> R.string.sync_wifi_source_saved
                                WifiCandidateSource.KNOWN -> R.string.sync_wifi_source_known
                            },
                        )
                        Row(
                            modifier = Modifier
                                .fillMaxWidth()
                                .toggleable(value = excluded, onValueChange = { lan.networkPolicy.toggleExcludedWifi(candidate.ssid) })
                                .padding(vertical = 4.dp)
                                .testTag("sync_wifi_candidate_${candidate.ssid}"),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Checkbox(checked = excluded, onCheckedChange = null)
                            Column(Modifier.weight(1f).padding(start = 8.dp)) {
                                Text(candidate.ssid, maxLines = 1, overflow = TextOverflow.Ellipsis)
                                Text(
                                    sourceLabel,
                                    style = MaterialTheme.typography.labelSmall,
                                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                                )
                            }
                        }
                    }
                }
            }
        },
        confirmButton = {
            TextButton(onClick = onDismiss, modifier = Modifier.testTag("sync_excluded_wifi_done")) {
                Text(stringResource(R.string.sync_excluded_wifis_done))
            }
        },
    )
}

@Composable
private fun fileChangeLabel(value: String)=stringResource(when(value) {
    "modified"->R.string.lan_change_modified;"deleted"->R.string.lan_change_deleted;"created"->R.string.lan_change_created
    "unchanged"->R.string.lan_change_unchanged;"untracked_present"->R.string.lan_change_initial;"absent"->R.string.lan_change_absent
    else->R.string.lan_change_unknown
})

@Composable
private fun LanMappingDialog(lan: LanSyncService, root: JSONObject, onDismiss: () -> Unit, onError: (String) -> Unit) {
    val status by lan.status.collectAsStateWithLifecycle()
    val schedule by lan.schedule.collectAsStateWithLifecycle()
    val syncing = status.running || schedule.running
    val scope = rememberCoroutineScope()
    val context = LocalContext.current
    val resources = LocalResources.current
    var path by remember { mutableStateOf("") }
    var children by remember { mutableStateOf<List<String>>(emptyList()) }
    var selection by remember { mutableStateOf(root.optJSONArray("selection")?.let { a -> List(a.length()) { a.getString(it) }.toSet() } ?: emptySet()) }
    var target by remember { mutableStateOf(root.optString("treeUri").takeIf { LanMappingTargets.isCurrent(root) && it.isNotEmpty() }?.let(Uri::parse)) }
    var busy by remember { mutableStateOf(false) }
    var estimate by remember { mutableStateOf<String?>(null) }
    val picker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { if (it != null) target = it }
    val audioPermission = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.READ_MEDIA_AUDIO else Manifest.permission.READ_EXTERNAL_STORAGE
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed -> if (allowed) picker.launch(target) else onError(resources.getString(R.string.permission_needed)) }
    val peerId=root.optString("peerId").ifEmpty { lan.store.selectedPeerId() }
    LaunchedEffect(path,peerId) { busy = true; try { children = lan.directories(root.getString("rootId"), path,peerId) } catch (e: CancellationException) { throw e } catch (e: Exception) { onError(e.message.orEmpty()) } finally { busy = false } }
    fun select(value: String) {
        selection = if (value in selection) selection - value else selection.filterNot { value.isEmpty() || it.startsWith("$value/") || it.isEmpty() || value.startsWith("$it/") }.toSet() + value
        estimate = null
    }
    AlertDialog(modifier = Modifier.semantics { testTagsAsResourceId = true }, onDismissRequest = { if (!busy) onDismiss() }, title = { Text(root.getString("name")) },
        text = { Column(Modifier.heightIn(max = 490.dp).verticalScroll(rememberScrollState())) {
            SettingSummary(stringResource(R.string.lan_folders_hint))
            SettingCheckbox(title = stringResource(R.string.lan_whole_root), checked = "" in selection, onChange = { select("") }, enabled = !busy)
            Text("/${path}")
            if (path.isNotEmpty()) TextButton(onClick = { path = path.substringBeforeLast('/', "") }, enabled = !busy) { Text("← ..") }
            for (child in children) {
                val rel = if (path.isEmpty()) child else "$path/$child"
                Row(Modifier.fillMaxWidth(), verticalAlignment = androidx.compose.ui.Alignment.CenterVertically) {
                    Checkbox(checked = selection.any { it.isEmpty() || rel == it || rel.startsWith("$it/") }, onCheckedChange = { select(rel) }, enabled = !busy)
                    SettingItem(title = child, enabled = !busy, modifier = Modifier.weight(1f), onClick = { path = rel })
                }
            }
            Text(selection.joinToString("\n") { it.ifEmpty { "/" } })
            OutlinedButton(enabled = !busy && selection.isNotEmpty(), onClick = { scope.launch {
                busy = true; try { val plan = lan.estimate(root.getString("rootId"), selection,peerId); estimate = resources.getString(R.string.lan_estimate_format, plan.getInt("total"), plan.getLong("bytes")) }
                catch (e: CancellationException) { throw e }
                catch (e: Exception) { onError(e.message.orEmpty()) } finally { busy = false }
            } }) { Text(stringResource(R.string.lan_estimate)) }
            estimate?.let { Text(it) }
            SettingItem(title = stringResource(R.string.lan_target), summary = target?.let(::targetLabel), enabled = !busy, onClick = {
                if (ContextCompat.checkSelfPermission(context, audioPermission) == PackageManager.PERMISSION_GRANTED) picker.launch(target) else permission.launch(audioPermission)
            }, modifier = Modifier.testTag("lan_pick_target"))
            target?.let { SettingSummary(stringResource(R.string.lan_target_direct, targetLabel(it))) }
            if (syncing) SettingSummary(stringResource(R.string.lan_mapping_busy), Modifier.testTag("lan_mapping_busy"))
            if (busy) LinearProgressIndicator(Modifier.fillMaxWidth())
        } },
        confirmButton = { TextButton(enabled = !busy && !syncing && selection.isNotEmpty() && target != null, modifier = Modifier.testTag("lan_save_mapping"), onClick = { scope.launch {
            busy = true
            try { lan.saveMapping(root, selection, target!!); onDismiss() }
            catch (e: CancellationException) { throw e }
            catch (e: LanMappingBusyException) { onError(resources.getString(R.string.lan_mapping_busy)) }
            catch (e: Exception) { onError(e.message.orEmpty()) }
            finally { busy = false }
        } }) { Text(stringResource(R.string.save)) } }, dismissButton = { TextButton(enabled = !busy, onClick = onDismiss) { Text(stringResource(R.string.cancel)) } })
}

private fun targetLabel(uri: Uri): String = runCatching {
    val id = DocumentsContract.getTreeDocumentId(uri)
    val volume = id.substringBefore(':')
    val path = id.substringAfter(':', "").trimEnd('/')
    if (path.isNotEmpty()) path else volume
}.getOrDefault(uri.lastPathSegment.orEmpty())

@Composable
private fun PeerConnectionStatusCard(
    peer: JSONObject,
    liveRoute: LanConnectionRoute?,
    enabled: Boolean,
    onRecheck: () -> Unit,
    modifier: Modifier = Modifier,
) {
    val routeSummary = remember(peer.toString()) { LanPeerRoute.describe(peer) }
    val name = peer.optString("name", peer.optString("host"))
    val (badgeText, badgeContainer, badgeContent, headline) = when (liveRoute) {
        is LanConnectionRoute.Connected -> if (liveRoute.viaLan) {
            Quadruple(
                stringResource(R.string.sync_route_lan),
                MaterialTheme.colorScheme.primaryContainer,
                MaterialTheme.colorScheme.onPrimaryContainer,
                stringResource(R.string.sync_connected_lan, liveRoute.endpoint),
            )
        } else {
            Quadruple(
                stringResource(R.string.sync_route_external),
                MaterialTheme.colorScheme.tertiaryContainer,
                MaterialTheme.colorScheme.onTertiaryContainer,
                stringResource(R.string.sync_connected_external, liveRoute.endpoint),
            )
        }
        LanConnectionRoute.Checking -> Quadruple(
            stringResource(R.string.sync_route_checking),
            MaterialTheme.colorScheme.surfaceVariant,
            MaterialTheme.colorScheme.onSurfaceVariant,
            stringResource(R.string.sync_checking_connection),
        )
        is LanConnectionRoute.Offline -> Quadruple(
            stringResource(R.string.sync_route_offline),
            MaterialTheme.colorScheme.errorContainer,
            MaterialTheme.colorScheme.onErrorContainer,
            if (!liveRoute.reason.isNullOrBlank()) stringResource(R.string.sync_offline_with_reason, liveRoute.reason)
            else stringResource(R.string.sync_route_offline),
        )
        null -> when (routeSummary.lastViaLan) {
            true -> Quadruple(
                stringResource(R.string.sync_route_lan),
                MaterialTheme.colorScheme.primaryContainer,
                MaterialTheme.colorScheme.onPrimaryContainer,
                stringResource(R.string.sync_last_route_lan, routeSummary.lastEndpoint.orEmpty()),
            )
            false -> Quadruple(
                stringResource(R.string.sync_route_external),
                MaterialTheme.colorScheme.tertiaryContainer,
                MaterialTheme.colorScheme.onTertiaryContainer,
                stringResource(R.string.sync_last_route_external, routeSummary.lastEndpoint.orEmpty()),
            )
            null -> Quadruple(
                stringResource(R.string.sync_route_checking),
                MaterialTheme.colorScheme.surfaceVariant,
                MaterialTheme.colorScheme.onSurfaceVariant,
                stringResource(R.string.lan_paired_identity, name, formatPeerEndpoints(peer, null)),
            )
        }
    }

    val lanText = if (routeSummary.lanEndpoints.isEmpty()) stringResource(R.string.sync_address_none)
        else routeSummary.lanEndpoints.joinToString("、")
    val extText = routeSummary.externalEndpoint ?: stringResource(R.string.sync_address_unconfigured)

    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(12.dp),
        tonalElevation = 1.dp,
    ) {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            Row(
                Modifier.fillMaxWidth(),
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                Surface(
                    shape = RoundedCornerShape(999.dp),
                    color = badgeContainer,
                    modifier = Modifier.testTag("lan_connection_route_badge"),
                ) {
                    Text(
                        badgeText,
                        color = badgeContent,
                        style = MaterialTheme.typography.labelMedium,
                        modifier = Modifier.padding(horizontal = 10.dp, vertical = 3.dp),
                    )
                }
                Text(
                    name,
                    style = MaterialTheme.typography.titleSmall,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f),
                )
                TextButton(
                    enabled = enabled && liveRoute !is LanConnectionRoute.Checking,
                    onClick = onRecheck,
                    contentPadding = PaddingValues(horizontal = 8.dp, vertical = 0.dp),
                    modifier = Modifier.testTag("lan_recheck_connection"),
                ) {
                    Text(stringResource(R.string.sync_recheck_connection))
                }
            }
            Text(
                headline,
                style = MaterialTheme.typography.bodyMedium,
                modifier = Modifier.testTag("lan_connection_status"),
            )
            Text(
                stringResource(R.string.sync_lan_addresses, lanText),
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.testTag("lan_addresses_text"),
            )
            Text(
                stringResource(R.string.sync_external_address, extText),
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
                modifier = Modifier.testTag("external_address_text"),
            )
        }
    }
}

private data class Quadruple<A, B, C, D>(val first: A, val second: B, val third: C, val fourth: D)

@Composable
private fun formatPeerEndpoints(peer: JSONObject, liveRoute: LanConnectionRoute? = null): String {
    if (liveRoute is LanConnectionRoute.Connected) {
        return stringResource(
            if (liveRoute.viaLan) R.string.sync_connected_lan else R.string.sync_connected_external,
            liveRoute.endpoint,
        )
    }
    val summary = LanPeerRoute.describe(peer)
    if (summary.lastViaLan != null && !summary.lastEndpoint.isNullOrEmpty()) {
        return stringResource(
            if (summary.lastViaLan) R.string.sync_last_route_lan else R.string.sync_last_route_external,
            summary.lastEndpoint,
        )
    }
    val lanText = summary.lanEndpoints.firstOrNull()
    val extText = summary.externalEndpoint
    return when {
        lanText != null && extText != null -> stringResource(R.string.sync_endpoint_lan_and_external, lanText, extText)
        lanText != null -> lanText
        extText != null -> extText
        else -> "${peer.optString("host")}:${peer.optInt("port")}"
    }
}

private fun pairingError(e: Exception): Int = when {
    e is LanRemoteException -> if (e.code == "invitation_rejected" || e.code == "unauthorized" || e.message?.startsWith("Authorization denied") == true) R.string.lan_invitation_rejected else R.string.lan_pair_refused
    e is javax.net.ssl.SSLException || e is java.security.cert.CertificateException -> R.string.lan_pair_certificate
    e is java.io.IOException -> R.string.lan_pair_network
    e.message == "Remove existing mappings before pairing another PC" -> R.string.lan_pair_mappings
    e.message == "Cancel sync first" -> R.string.lan_pair_busy
    else -> R.string.lan_invalid_invitation
}

internal fun retryWaitingStringRes(liveRoute: LanConnectionRoute?): Int =
    if (liveRoute is LanConnectionRoute.Connected) R.string.sync_retry_waiting_connected else R.string.sync_retry_waiting

internal fun peerRowSummaryRes(
    peer: JSONObject,
    selectedPeerId: String,
    liveRoute: LanConnectionRoute?,
    nowMs: Long = System.currentTimeMillis(),
): Int {
    val state = peer.optJSONObject("schedule")
    return when {
        state?.optBoolean("cancelled") == true -> R.string.sync_cancelled
        LanPeerSettings.isPeerInBackoff(peer, nowMs) -> retryWaitingStringRes(liveRoute)
        peer.optString("peerId") == selectedPeerId -> R.string.sync_peer_selected
        else -> R.string.sync_peer_select
    }
}
