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
import com.tinyfish.jeekmusic.data.db.FolderWithCount
import com.tinyfish.jeekmusic.ui.components.libraryPathLabel
import androidx.compose.foundation.shape.RoundedCornerShape
import com.tinyfish.jeekmusic.data.sync.FileReconciliation
import com.tinyfish.jeekmusic.data.sync.LanConnectionRoute
import com.tinyfish.jeekmusic.data.sync.LanMappingTargets
import com.tinyfish.jeekmusic.data.sync.LanMappingBusyException
import com.tinyfish.jeekmusic.data.sync.LanPeerRoute
import com.tinyfish.jeekmusic.data.sync.LanPeerSettings
import com.tinyfish.jeekmusic.data.sync.LanSyncService
import com.tinyfish.jeekmusic.data.sync.MeshDeviceItem
import com.tinyfish.jeekmusic.data.sync.MeshFolderCatalog
import com.tinyfish.jeekmusic.data.sync.MeshFolderItem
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
fun LanSyncSettings(lan: LanSyncService, libraryFolders: List<FolderWithCount> = emptyList()) {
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
    var localDeviceId by remember { mutableStateOf("") }
    var localDeviceName by remember { mutableStateOf(Build.MODEL) }
    LaunchedEffect(revision, storeRevision, resumeCount) {
        val (id, name) = runCatching { lan.localDeviceIdentity() }.getOrDefault("" to Build.MODEL)
        localDeviceId = id
        localDeviceName = name
    }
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
    val allMappings = remember(revision, storeRevision) { lan.store.mappings() }
    val meshDevices = remember(revision, storeRevision, localDeviceId, localDeviceName) {
        lan.meshDevices(localDeviceId, localDeviceName)
    }
    val meshFolders = remember(revision, storeRevision, localDeviceId, localDeviceName) {
        lan.meshFolders(localDeviceId, localDeviceName)
    }
    val nonSelfDevices = remember(meshDevices) { meshDevices.filterNot { it.isSelf } }
    val paired = peers.isNotEmpty()
    val enabledMappings = allMappings.any { LanMappingTargets.isCurrent(it) && it.optBoolean("enabled", true) }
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
    LaunchedEffect(peers.map { it.optString("peerId") }, network.wifiOnly, network.wifiConnected, network.blockedWifiSsid, localNetworkGranted, resumeCount) {
        for (peer in peers) {
            val id = peer.optString("peerId")
            if (id.isNotEmpty()) {
                lan.probeConnection(id, showChecking = liveRoutes[id] == null)
            }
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
    var creatingFolder by remember { mutableStateOf(false) }
    var pendingBindFolderName by remember { mutableStateOf<String?>(null) }
    var pendingClearFolder by remember { mutableStateOf<MeshFolderItem?>(null) }
    var pendingRevokeDevice by remember { mutableStateOf<MeshDeviceItem?>(null) }
    var bulkCleaningDevices by remember { mutableStateOf(false) }
    var error by remember { mutableStateOf<String?>(null) }
    var busy by remember { mutableStateOf(false) }
    var details by rememberSaveable { mutableStateOf(false) }

    val audioPermission = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.READ_MEDIA_AUDIO else Manifest.permission.READ_EXTERNAL_STORAGE
    val folderPicker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
        val folderName = pendingBindFolderName
        pendingBindFolderName = null
        if (uri != null && !folderName.isNullOrBlank()) {
            scope.launch {
                busy = true
                try {
                    lan.bindLocalFolder(folderName, uri)
                } catch (e: CancellationException) {
                    throw e
                } catch (_: LanMappingBusyException) {
                    error = resources.getString(R.string.lan_mapping_busy)
                } catch (e: Exception) {
                    error = e.message ?: e.javaClass.simpleName
                } finally {
                    busy = false
                }
            }
        }
    }
    val audioPermissionLauncher = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        if (allowed) {
            folderPicker.launch(null)
        } else {
            pendingBindFolderName = null
            error = resources.getString(R.string.permission_needed)
        }
    }
    fun launchFolderPicker(folderName: String) {
        pendingBindFolderName = folderName
        if (ContextCompat.checkSelfPermission(context, audioPermission) == PackageManager.PERMISSION_GRANTED) {
            folderPicker.launch(null)
        } else {
            audioPermissionLauncher.launch(audioPermission)
        }
    }

    Column(Modifier.fillMaxWidth()) {
        // ── 1. 连接与配对 ──
        SettingsSectionHeader(stringResource(R.string.sync_connection))
        SettingSummary(stringResource(R.string.lan_intro), Modifier.padding(horizontal = 16.dp, vertical = 8.dp))
        if (!paired) {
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
        if (paired) {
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

        // ── 2. Mesh 网络设备 ──
        SettingsSectionHeader(stringResource(R.string.mesh_devices_section))
        SettingSummary(stringResource(R.string.mesh_devices_intro), Modifier.padding(horizontal = 16.dp, vertical = 6.dp))
        if (nonSelfDevices.size >= 2) {
            FlowRow(
                Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 4.dp),
                horizontalArrangement = Arrangement.spacedBy(8.dp),
            ) {
                OutlinedButton(
                    enabled = !busy && !status.running,
                    onClick = { bulkCleaningDevices = true },
                    modifier = Modifier.testTag("mesh_devices_bulk_cleanup"),
                ) {
                    Text(stringResource(R.string.mesh_devices_bulk_cleanup, nonSelfDevices.size))
                }
            }
        }
        for (device in meshDevices) {
            key(device.deviceId) {
                val peerLiveRoute = if (device.peerId.isNotEmpty()) liveRoutes[device.peerId] else null
                MeshDeviceCard(
                    device = device,
                    liveRoute = peerLiveRoute,
                    nowMs = nowMs,
                    enabled = !busy && !status.running,
                    onRecheck = if (device.peerId.isNotEmpty()) {
                        { scope.launch { lan.probeConnection(device.peerId, showChecking = true) } }
                    } else null,
                    onRevoke = if (!device.isSelf) {
                        { pendingRevokeDevice = device }
                    } else null,
                    modifier = Modifier
                        .padding(horizontal = 16.dp, vertical = 6.dp)
                        .testTag(if (device.isSelf) "mesh_device_self" else "mesh_device_${device.deviceId}"),
                )
            }
        }

        // ── 3. 本机文件夹同步与 Mesh 同步目录 ──
        if (libraryFolders.isNotEmpty()) {
            SettingsSectionHeader(stringResource(R.string.local_folders_sync_section))
            SettingSummary(stringResource(R.string.local_folders_sync_intro), Modifier.padding(horizontal = 16.dp, vertical = 6.dp))
            for ((libFolder, _) in libraryFolders) {
                key("lib_${libFolder.id}") {
                    val localMatch = remember(libFolder, revision, storeRevision) {
                        lan.localFolderForLibrary(libFolder)
                    }
                    val syncEnabled = localMatch?.optBoolean("enabled", true) == true
                    val meshName = localMatch?.optString("name")?.takeIf { it.isNotBlank() }
                        ?: MeshFolderCatalog.deriveLocalFolderName(libFolder.relativePath, libFolder.displayName)
                    val pathText = libraryPathLabel(libFolder.relativePath).ifEmpty { "/" }
                    val subtitle = if (syncEnabled) {
                        stringResource(R.string.local_folder_sync_on_summary, pathText, meshName)
                    } else {
                        stringResource(R.string.local_folder_sync_off_summary, pathText)
                    }
                    SwitchRow(
                        title = libFolder.displayName,
                        checked = syncEnabled,
                        onChange = { checked ->
                            scope.launch {
                                busy = true
                                error = null
                                try {
                                    lan.setLibraryFolderSyncEnabled(libFolder, checked)
                                } catch (e: CancellationException) {
                                    throw e
                                } catch (e: Exception) {
                                    error = e.message ?: e.javaClass.simpleName
                                } finally {
                                    busy = false
                                }
                            }
                        },
                        summary = subtitle,
                        enabled = !busy && !status.running,
                        modifier = Modifier.testTag("sync_local_folder_${libFolder.id}"),
                    )
                }
            }
        }

        SettingsSectionHeader(stringResource(R.string.sync_folders))
        SettingSummary(stringResource(R.string.mesh_folders_intro), Modifier.padding(horizontal = 16.dp, vertical = 6.dp))
        SettingItem(stringResource(R.string.lan_files_access), summary = stringResource(if (mtimeAllowed) R.string.lan_files_access_allowed else R.string.lan_files_access_needed), modifier = Modifier.testTag("lan_files_access"), onClick = {
            context.startActivity(Intent(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION, Uri.parse("package:${context.packageName}")))
        })
        FlowRow(
            Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 6.dp),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            Button(
                enabled = !busy && !status.running,
                onClick = { creatingFolder = true },
                modifier = Modifier.testTag("mesh_folder_new"),
            ) {
                Text(stringResource(R.string.mesh_folder_new))
            }
        }
        if (busy) LinearProgressIndicator(Modifier.fillMaxWidth().padding(16.dp))
        if (meshFolders.isEmpty()) {
            SettingSummary(
                stringResource(R.string.mesh_folders_empty),
                Modifier.padding(horizontal = 16.dp, vertical = 8.dp).testTag("mesh_folders_empty"),
            )
        }
        for (folder in meshFolders) {
            key(folder.collectionId) {
                MeshFolderCard(
                    folder = folder,
                    enabled = !busy && !status.running,
                    onPickPath = { launchFolderPicker(folder.name) },
                    onClearPath = { pendingClearFolder = folder },
                    onToggleSync = if (folder.localFolder != null) {
                        { nextEnabled ->
                            scope.launch {
                                busy = true
                                error = null
                                try {
                                    lan.setLocalFolderSyncEnabled(folder.collectionId, nextEnabled)
                                } catch (e: CancellationException) {
                                    throw e
                                } catch (e: Exception) {
                                    error = e.message ?: e.javaClass.simpleName
                                } finally {
                                    busy = false
                                }
                            }
                        }
                    } else null,
                    onDirectionChange = { dir ->
                        runCatching { lan.setLocalFolderDirection(folder.collectionId, dir) }
                            .onFailure { e -> error = e.message ?: e.javaClass.simpleName }
                    },
                    modifier = Modifier
                        .padding(horizontal = 16.dp, vertical = 6.dp)
                        .testTag("mesh_folder_${folder.collectionId}"),
                )
            }
        }

        // ── 4. 同步策略与状态 ──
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
            Button(enabled = paired && !busy && !status.running && enabledMappings, onClick = { lan.start() }, modifier = Modifier.testTag("lan_start")) { Text(stringResource(R.string.lan_start)) }
            OutlinedButton(enabled = paired && !busy && !status.running && enabledMappings, onClick = { lan.refresh() }, modifier = Modifier.testTag("lan_refresh")) { Text(stringResource(R.string.sync_refresh_external)) }
            OutlinedButton(enabled = status.running || (paired && enabledMappings && !schedule.cancelled), onClick = { lan.cancel() }, modifier = Modifier.testTag("lan_cancel")) { Text(stringResource(R.string.cancel)) }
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
        if (allMappings.isNotEmpty() || status.timeDetails.isNotEmpty()) OutlinedButton(
            onClick = { details = !details },
            modifier = Modifier.padding(horizontal = 16.dp),
        ) { Text(stringResource(if (details) R.string.lan_hide_details else R.string.lan_details)) }
        if (details) {
            for (m in allMappings) Text("${m.optString("name")} (${m.optString("collectionId")})\n${m.optString("rootId")}\n${m.optString("treeUri")}\n${m.optString("relative")}", Modifier.padding(horizontal = 16.dp), style = MaterialTheme.typography.bodySmall)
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
            try { lan.pair(invitation); invitation = ""; candidate = null; notice = null }
            catch (e: CancellationException) { throw e }
            catch (e: Exception) { invitation = ""; candidate = null; error = resources.getString(pairingError(e)) }
            finally { busy = false }
        } }) { Text(stringResource(R.string.lan_connect)) } },
        dismissButton = { TextButton(enabled = !busy, onClick = { candidate = null; invitation = "" }) { Text(stringResource(R.string.cancel)) } }) }

    if (creatingFolder) {
        NewMeshFolderDialog(
            lan = lan,
            onDismiss = { creatingFolder = false },
            onError = { error = it },
        )
    }

    pendingClearFolder?.let { folder ->
        AlertDialog(
            onDismissRequest = { pendingClearFolder = null },
            title = { Text(stringResource(R.string.mesh_folder_clear_title)) },
            text = { Text(stringResource(R.string.mesh_folder_clear_confirm, folder.name)) },
            confirmButton = {
                TextButton(onClick = {
                    val cid = folder.collectionId
                    pendingClearFolder = null
                    scope.launch {
                        busy = true
                        try { lan.clearLocalFolder(cid) }
                        catch (e: CancellationException) { throw e }
                        catch (_: LanMappingBusyException) { error = resources.getString(R.string.lan_mapping_busy) }
                        catch (e: Exception) { error = e.message ?: e.javaClass.simpleName }
                        finally { busy = false }
                    }
                }) { Text(stringResource(R.string.confirm)) }
            },
            dismissButton = { TextButton(onClick = { pendingClearFolder = null }) { Text(stringResource(R.string.cancel)) } },
        )
    }

    pendingRevokeDevice?.let { device ->
        AlertDialog(
            onDismissRequest = { pendingRevokeDevice = null },
            title = { Text(stringResource(R.string.mesh_device_revoke_title)) },
            text = { Text(stringResource(R.string.mesh_device_revoke_confirm, device.name, device.shortId)) },
            confirmButton = {
                TextButton(onClick = {
                    val id = device.deviceId
                    pendingRevokeDevice = null
                    scope.launch {
                        busy = true
                        try { lan.revokeDevices(listOf(id)) }
                        catch (e: CancellationException) { throw e }
                        catch (e: Exception) { error = e.message ?: e.javaClass.simpleName }
                        finally { busy = false }
                    }
                }) { Text(stringResource(R.string.mesh_device_revoke)) }
            },
            dismissButton = { TextButton(onClick = { pendingRevokeDevice = null }) { Text(stringResource(R.string.cancel)) } },
        )
    }

    if (bulkCleaningDevices) {
        BulkRevokeDevicesDialog(
            devices = nonSelfDevices,
            nowMs = nowMs,
            onDismiss = { bulkCleaningDevices = false },
            onConfirm = { ids ->
                bulkCleaningDevices = false
                scope.launch {
                    busy = true
                    try { lan.revokeDevices(ids) }
                    catch (e: CancellationException) { throw e }
                    catch (e: Exception) { error = e.message ?: e.javaClass.simpleName }
                    finally { busy = false }
                }
            },
        )
    }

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
private fun formatLastActive(updatedAtMs: Long, nowMs: Long): String {
    if (updatedAtMs <= 0L) return stringResource(R.string.mesh_device_last_active_unknown)
    val diff = (nowMs - updatedAtMs).coerceAtLeast(0L)
    return when {
        diff < 60_000L -> stringResource(R.string.mesh_device_last_active_just_now)
        diff < 3_600_000L -> stringResource(R.string.mesh_device_last_active_minutes, (diff / 60_000L).toInt())
        diff < 86_400_000L -> stringResource(R.string.mesh_device_last_active_hours, (diff / 3_600_000L).toInt())
        else -> java.text.DateFormat.getDateTimeInstance(java.text.DateFormat.SHORT, java.text.DateFormat.SHORT).format(java.util.Date(updatedAtMs))
    }
}

@Composable
private fun SmallTagChip(
    text: String,
    containerColor: androidx.compose.ui.graphics.Color = MaterialTheme.colorScheme.surfaceVariant,
    contentColor: androidx.compose.ui.graphics.Color = MaterialTheme.colorScheme.onSurfaceVariant,
) {
    Surface(shape = RoundedCornerShape(999.dp), color = containerColor) {
        Text(
            text = text,
            color = contentColor,
            style = MaterialTheme.typography.labelSmall,
            modifier = Modifier.padding(horizontal = 8.dp, vertical = 2.dp),
        )
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun MeshDeviceCard(
    device: MeshDeviceItem,
    liveRoute: LanConnectionRoute?,
    nowMs: Long,
    enabled: Boolean,
    onRecheck: (() -> Unit)?,
    onRevoke: (() -> Unit)?,
    modifier: Modifier = Modifier,
) {
    Surface(
        modifier = modifier.fillMaxWidth(),
        shape = RoundedCornerShape(12.dp),
        tonalElevation = 1.dp,
    ) {
        Column(Modifier.padding(12.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            FlowRow(
                Modifier.fillMaxWidth(),
                horizontalArrangement = Arrangement.spacedBy(6.dp),
                verticalArrangement = Arrangement.spacedBy(4.dp),
            ) {
                Text(
                    device.name,
                    style = MaterialTheme.typography.titleSmall,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
                SmallTagChip(if (device.platform == "android") "Android" else "Windows")
                if (device.isSelf) {
                    SmallTagChip(
                        text = stringResource(R.string.mesh_device_self_badge),
                        containerColor = MaterialTheme.colorScheme.primaryContainer,
                        contentColor = MaterialTheme.colorScheme.onPrimaryContainer,
                    )
                }
                if (device.isDuplicateName) {
                    SmallTagChip(
                        text = stringResource(R.string.mesh_device_id_label, device.shortId),
                        containerColor = MaterialTheme.colorScheme.secondaryContainer,
                        contentColor = MaterialTheme.colorScheme.onSecondaryContainer,
                    )
                }
                if (liveRoute is LanConnectionRoute.Connected) {
                    SmallTagChip(
                        text = stringResource(if (liveRoute.viaLan) R.string.sync_route_lan else R.string.sync_route_external),
                        containerColor = if (liveRoute.viaLan) MaterialTheme.colorScheme.primaryContainer else MaterialTheme.colorScheme.tertiaryContainer,
                        contentColor = if (liveRoute.viaLan) MaterialTheme.colorScheme.onPrimaryContainer else MaterialTheme.colorScheme.onTertiaryContainer,
                    )
                } else if (liveRoute is LanConnectionRoute.Offline) {
                    SmallTagChip(
                        text = stringResource(R.string.sync_route_offline),
                        containerColor = MaterialTheme.colorScheme.errorContainer,
                        contentColor = MaterialTheme.colorScheme.onErrorContainer,
                    )
                }
            }

            val metaParts = buildList {
                add(stringResource(R.string.mesh_device_id_label, device.shortId))
                if (device.peer != null) {
                    add(formatPeerEndpoints(device.peer, liveRoute))
                }
                if (!device.isSelf) {
                    val authLabel = when {
                        device.source == "mesh" && device.introducedBy.isNotEmpty() -> stringResource(R.string.sync_peer_mesh_by, device.introducedBy)
                        device.source == "mesh" -> stringResource(R.string.sync_peer_mesh_auto)
                        else -> stringResource(R.string.sync_peer_direct_paired)
                    }
                    add(authLabel)
                    add(stringResource(R.string.mesh_device_last_active, formatLastActive(device.updatedAt, nowMs)))
                }
            }
            Text(
                metaParts.joinToString(" · "),
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )

            if (device.folders.isEmpty()) {
                Text(
                    stringResource(R.string.mesh_device_no_folders),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
            } else {
                FlowRow(
                    Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                    verticalArrangement = Arrangement.spacedBy(4.dp),
                ) {
                    for (tag in device.folders) {
                        SmallTagChip(
                            text = if (tag.available) tag.name else "${tag.name} (${stringResource(R.string.lan_offline)})",
                        )
                    }
                }
            }

            if (onRecheck != null || onRevoke != null) {
                FlowRow(
                    Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    if (onRecheck != null) {
                        OutlinedButton(
                            enabled = enabled && liveRoute !is LanConnectionRoute.Checking,
                            onClick = onRecheck,
                        ) {
                            Text(stringResource(R.string.sync_recheck_connection))
                        }
                    }
                    if (onRevoke != null) {
                        OutlinedButton(
                            enabled = enabled,
                            onClick = onRevoke,
                            colors = ButtonDefaults.outlinedButtonColors(contentColor = MaterialTheme.colorScheme.error),
                            modifier = Modifier.testTag("mesh_device_revoke_${device.deviceId}"),
                        ) {
                            Text(stringResource(R.string.mesh_device_revoke))
                        }
                    }
                }
            }
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun MeshFolderCard(
    folder: MeshFolderItem,
    enabled: Boolean,
    onPickPath: () -> Unit,
    onClearPath: () -> Unit,
    onToggleSync: ((Boolean) -> Unit)? = null,
    onDirectionChange: (String) -> Unit,
    modifier: Modifier = Modifier,
) {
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
                Text(
                    folder.name,
                    style = MaterialTheme.typography.titleSmall,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                    modifier = Modifier.weight(1f),
                )
                if (folder.conflictCount > 0) {
                    SmallTagChip(
                        text = stringResource(R.string.mesh_folder_conflict_badge, folder.conflictCount),
                        containerColor = MaterialTheme.colorScheme.errorContainer,
                        contentColor = MaterialTheme.colorScheme.onErrorContainer,
                    )
                } else if (folder.localBound) {
                    SmallTagChip(
                        text = stringResource(R.string.mesh_folder_bound_badge),
                        containerColor = MaterialTheme.colorScheme.primaryContainer,
                        contentColor = MaterialTheme.colorScheme.onPrimaryContainer,
                    )
                } else if (folder.localFolder != null) {
                    SmallTagChip(text = stringResource(R.string.mesh_folder_disabled_badge))
                } else {
                    SmallTagChip(text = stringResource(R.string.mesh_folder_unassigned_badge))
                }
                if (onToggleSync != null) {
                    Switch(
                        checked = folder.enabled,
                        enabled = enabled,
                        onCheckedChange = onToggleSync,
                        modifier = Modifier.testTag("mesh_folder_toggle_${folder.collectionId}"),
                    )
                }
            }

            if (folder.devices.isNotEmpty()) {
                FlowRow(
                    Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(6.dp),
                    verticalArrangement = Arrangement.spacedBy(4.dp),
                ) {
                    Text(
                        stringResource(R.string.mesh_folder_bound_devices),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    for (dev in folder.devices) {
                        val label = if (dev.isSelf) stringResource(R.string.mesh_device_self_badge) else dev.deviceName
                        SmallTagChip(if (dev.available) label else "$label (${stringResource(R.string.lan_offline)})")
                    }
                }
            }

            val localUri = folder.localFolder?.optString("treeUri").orEmpty()
            Text(
                text = when {
                    folder.localBound && localUri.isNotEmpty() ->
                        stringResource(R.string.mesh_folder_local_path, targetLabel(Uri.parse(localUri)))
                    folder.localFolder != null && localUri.isNotEmpty() ->
                        stringResource(R.string.mesh_folder_local_path_disabled, targetLabel(Uri.parse(localUri)))
                    else ->
                        stringResource(R.string.mesh_folder_local_path_unset)
                },
                style = MaterialTheme.typography.bodySmall,
                color = MaterialTheme.colorScheme.onSurfaceVariant,
            )

            if (folder.localBound) {
                FlowRow(
                    Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    FilterChip(
                        selected = folder.direction == FileReconciliation.DIRECTION_SEND_RECEIVE,
                        enabled = enabled,
                        onClick = { onDirectionChange(FileReconciliation.DIRECTION_SEND_RECEIVE) },
                        label = { Text(stringResource(R.string.sync_direction_send_receive)) },
                    )
                    FilterChip(
                        selected = folder.direction == FileReconciliation.DIRECTION_SEND_ONLY,
                        enabled = enabled,
                        onClick = { onDirectionChange(FileReconciliation.DIRECTION_SEND_ONLY) },
                        label = { Text(stringResource(R.string.sync_direction_send_only)) },
                    )
                    FilterChip(
                        selected = folder.direction == FileReconciliation.DIRECTION_RECEIVE_ONLY,
                        enabled = enabled,
                        onClick = { onDirectionChange(FileReconciliation.DIRECTION_RECEIVE_ONLY) },
                        label = { Text(stringResource(R.string.sync_direction_receive_only)) },
                    )
                }
                FlowRow(
                    Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    OutlinedButton(
                        enabled = enabled,
                        onClick = onPickPath,
                        modifier = Modifier.testTag("mesh_folder_change_${folder.collectionId}"),
                    ) {
                        Text(stringResource(R.string.mesh_folder_change_path))
                    }
                    OutlinedButton(
                        enabled = enabled,
                        onClick = onClearPath,
                        colors = ButtonDefaults.outlinedButtonColors(contentColor = MaterialTheme.colorScheme.error),
                        modifier = Modifier.testTag("mesh_folder_clear_${folder.collectionId}"),
                    ) {
                        Text(stringResource(R.string.mesh_folder_clear_path))
                    }
                }
            } else if (folder.localFolder != null) {
                FlowRow(
                    Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    OutlinedButton(
                        enabled = enabled,
                        onClick = onPickPath,
                        modifier = Modifier.testTag("mesh_folder_change_${folder.collectionId}"),
                    ) {
                        Text(stringResource(R.string.mesh_folder_change_path))
                    }
                    OutlinedButton(
                        enabled = enabled,
                        onClick = onClearPath,
                        colors = ButtonDefaults.outlinedButtonColors(contentColor = MaterialTheme.colorScheme.error),
                        modifier = Modifier.testTag("mesh_folder_clear_${folder.collectionId}"),
                    ) {
                        Text(stringResource(R.string.mesh_folder_clear_path))
                    }
                }
            } else {
                FlowRow(
                    Modifier.fillMaxWidth(),
                    horizontalArrangement = Arrangement.spacedBy(8.dp),
                ) {
                    Button(
                        enabled = enabled,
                        onClick = onPickPath,
                        modifier = Modifier.testTag("mesh_folder_bind_${folder.collectionId}"),
                    ) {
                        Text(stringResource(R.string.mesh_folder_pick_path))
                    }
                }
            }
        }
    }
}

@Composable
private fun NewMeshFolderDialog(
    lan: LanSyncService,
    onDismiss: () -> Unit,
    onError: (String) -> Unit,
) {
    val scope = rememberCoroutineScope()
    val context = LocalContext.current
    val resources = LocalResources.current
    var name by remember { mutableStateOf("") }
    var target by remember { mutableStateOf<Uri?>(null) }
    var busy by remember { mutableStateOf(false) }
    val audioPermission = if (Build.VERSION.SDK_INT >= 33) Manifest.permission.READ_MEDIA_AUDIO else Manifest.permission.READ_EXTERNAL_STORAGE
    val picker = rememberLauncherForActivityResult(ActivityResultContracts.OpenDocumentTree()) { uri ->
        if (uri != null) {
            target = uri
            if (name.isBlank()) {
                val label = targetLabel(uri)
                name = MeshFolderCatalog.deriveLocalFolderName(label, label)
            }
        }
    }
    val permission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { allowed ->
        if (allowed) picker.launch(target) else onError(resources.getString(R.string.permission_needed))
    }

    AlertDialog(
        modifier = Modifier.semantics { testTagsAsResourceId = true },
        onDismissRequest = { if (!busy) onDismiss() },
        title = { Text(stringResource(R.string.mesh_folder_new_title)) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                OutlinedTextField(
                    value = name,
                    onValueChange = { name = it },
                    label = { Text(stringResource(R.string.mesh_folder_name_label)) },
                    singleLine = true,
                    enabled = !busy,
                    modifier = Modifier.fillMaxWidth().testTag("mesh_new_folder_name"),
                )
                OutlinedButton(
                    enabled = !busy,
                    onClick = {
                        if (ContextCompat.checkSelfPermission(context, audioPermission) == PackageManager.PERMISSION_GRANTED) {
                            picker.launch(target)
                        } else {
                            permission.launch(audioPermission)
                        }
                    },
                    modifier = Modifier.testTag("mesh_new_folder_pick"),
                ) {
                    Text(stringResource(R.string.mesh_folder_pick_path))
                }
                target?.let {
                    Text(
                        stringResource(R.string.mesh_folder_local_path, targetLabel(it)),
                        style = MaterialTheme.typography.bodySmall,
                        color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                }
                if (busy) LinearProgressIndicator(Modifier.fillMaxWidth())
            }
        },
        confirmButton = {
            TextButton(
                enabled = !busy && target != null && MeshFolderCatalog.tryNormalizeName(name) != null,
                modifier = Modifier.testTag("mesh_new_folder_save"),
                onClick = {
                    scope.launch {
                        busy = true
                        try {
                            lan.bindLocalFolder(name, target!!)
                            onDismiss()
                        } catch (e: CancellationException) {
                            throw e
                        } catch (_: LanMappingBusyException) {
                            onError(resources.getString(R.string.lan_mapping_busy))
                        } catch (e: Exception) {
                            onError(e.message ?: e.javaClass.simpleName)
                        } finally {
                            busy = false
                        }
                    }
                },
            ) {
                Text(stringResource(R.string.mesh_folder_save_and_sync))
            }
        },
        dismissButton = {
            TextButton(enabled = !busy, onClick = onDismiss) {
                Text(stringResource(R.string.cancel))
            }
        },
    )
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun BulkRevokeDevicesDialog(
    devices: List<MeshDeviceItem>,
    nowMs: Long,
    onDismiss: () -> Unit,
    onConfirm: (List<String>) -> Unit,
) {
    var selected by remember { mutableStateOf(emptySet<String>()) }
    AlertDialog(
        modifier = Modifier.semantics { testTagsAsResourceId = true },
        onDismissRequest = onDismiss,
        title = { Text(stringResource(R.string.mesh_devices_bulk_cleanup_title)) },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                Text(
                    stringResource(R.string.mesh_devices_bulk_cleanup_hint),
                    style = MaterialTheme.typography.bodySmall,
                    color = MaterialTheme.colorScheme.onSurfaceVariant,
                )
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    TextButton(onClick = { selected = devices.map { it.deviceId }.toSet() }) {
                        Text(stringResource(R.string.mesh_devices_bulk_select_all))
                    }
                    TextButton(onClick = { selected = devices.filter { it.folders.isEmpty() }.map { it.deviceId }.toSet() }) {
                        Text(stringResource(R.string.mesh_devices_bulk_select_unbound))
                    }
                    TextButton(onClick = { selected = emptySet() }) {
                        Text(stringResource(R.string.mesh_devices_bulk_clear))
                    }
                }
                Column(
                    Modifier.heightIn(max = 320.dp).verticalScroll(rememberScrollState()),
                    verticalArrangement = Arrangement.spacedBy(4.dp),
                ) {
                    for (dev in devices) {
                        val checked = dev.deviceId in selected
                        val meta = "${if (dev.platform == "android") "Android" else "Windows"} · " +
                            "${stringResource(R.string.mesh_device_id_label, dev.shortId)} · " +
                            "${stringResource(R.string.mesh_device_last_active, formatLastActive(dev.updatedAt, nowMs))} · " +
                            stringResource(R.string.mesh_device_folder_count, dev.folders.size)
                        Row(
                            Modifier
                                .fillMaxWidth()
                                .toggleable(value = checked, onValueChange = {
                                    selected = if (it) selected + dev.deviceId else selected - dev.deviceId
                                })
                                .padding(vertical = 4.dp),
                            verticalAlignment = Alignment.CenterVertically,
                        ) {
                            Checkbox(checked = checked, onCheckedChange = null)
                            Column(Modifier.padding(start = 8.dp).weight(1f)) {
                                Text(dev.name, style = MaterialTheme.typography.bodyMedium, maxLines = 1, overflow = TextOverflow.Ellipsis)
                                Text(meta, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                            }
                        }
                    }
                }
            }
        },
        confirmButton = {
            TextButton(
                enabled = selected.isNotEmpty(),
                onClick = { onConfirm(selected.toList()) },
                colors = ButtonDefaults.textButtonColors(contentColor = MaterialTheme.colorScheme.error),
            ) {
                Text(stringResource(R.string.mesh_devices_bulk_confirm, selected.size))
            }
        },
        dismissButton = {
            TextButton(onClick = onDismiss) { Text(stringResource(R.string.cancel)) }
        },
    )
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
