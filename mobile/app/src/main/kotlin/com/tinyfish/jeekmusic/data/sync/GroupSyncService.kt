package com.tinyfish.jeekmusic.data.sync

import android.os.Build
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import org.json.JSONArray
import org.json.JSONObject
import javax.inject.Inject
import javax.inject.Singleton

/**
 * Peer-to-peer mesh personal-data & directory gossip orchestrator on Android.
 * No sync groups, no coordinator: every sync-enabled PC exchanges mesh_gossip,
 * mesh_pull, and mesh_push directly with this phone's MeshReplica.
 */
@Singleton
class GroupSyncService @Inject constructor(
    private val sync: SyncService,
    private val store: LanSyncStore,
) {
    private val gate = Mutex()
    private val _status = MutableStateFlow(JSONObject().put("mode", "mesh").put("joined", true))
    val status = _status.asStateFlow()
    @Volatile private var transport: LanProtocol? = null

    suspend fun refresh(): JSONObject = sync.groupStatus().also { value ->
        val old = _status.value
        for (field in listOf("lastError", "lastSuccess")) {
            if (old.has(field)) value.put(field, old.get(field))
        }
        _status.value = value
    }

    fun cancel() { transport?.cancel() }

    /** Captures local library mutations BEFORE opening the network socket to avoid idle read timeouts. */
    internal suspend fun prepareLocal() = gate.withLock {
        refresh()
        sync.meshFrame { true }
    }

    internal suspend fun synchronizePeer(
        peerId: String,
        client: LanProtocol,
        capabilities: JSONObject,
        alreadyCaptured: Boolean = false,
    ) = gate.withLock {
        refresh()
        transport = client
        try {
            if (!alreadyCaptured) sync.meshFrame { true }

            val peerObj = store.connection(peerId)
            val remoteDeviceId = capabilities.optString("deviceId")
                .ifEmpty { peerObj.optString("remoteDeviceId") }
                .ifEmpty { peerId }
            val remoteName = peerObj.optString("name", peerId.take(8))

            // 1. Mesh directory, folder catalog & revocation gossip (discovers all devices and folders in the mesh).
            val localId = sync.lanDeviceId()
            val localName = sync.deviceName.ifBlank { Build.MODEL }
            store.upsertLocalFolderCatalog(localId)
            val meshId = store.meshIdentity().meshId
            val (directory, revoked, folderCatalog) = store.meshStateSnapshot()
            val selfEntry = JSONObject()
                .put("deviceId", localId)
                .put("name", localName)
                .put("platform", "android")
                .put("pin", "")
                .put("lanEndpoints", JSONArray())
                .put("updatedAt", System.currentTimeMillis())
            val gossipReply = client.call(
                "mesh_gossip",
                JSONObject()
                    .put("meshSyncProtocol", 1)
                    .put("meshFolderProtocol", MeshFolderCatalog.PROTOCOL_VERSION)
                    .put("meshId", meshId)
                    .put("self", selfEntry)
                    .put("directory", directory)
                    .put("revoked", revoked)
                    .put("folderCatalog", folderCatalog),
            )
            val remoteCatalog = gossipReply.optJSONObject("folderCatalog")
            store.mergeMeshDirectory(
                gossipReply.optJSONObject("directory"),
                gossipReply.optJSONObject("revoked"),
                localId,
                remoteName,
                remoteCatalog,
            )
            if (remoteCatalog?.optJSONObject(remoteDeviceId) == null) {
                runCatching {
                    val rootsArr = client.call("roots").optJSONArray("roots") ?: JSONArray()
                    val rootsList = List(rootsArr.length()) { rootsArr.getJSONObject(it) }
                    store.upsertFallbackRemoteFolderCatalog(remoteDeviceId, rootsList)
                }
            }

            // 2. Peer-to-peer CRDT pull & push using per-remoteDeviceId cursors.
            // Upgrade to the unfiltered stream independently of the legacy peer cursor.
            val covers = capabilities.optInt("artistCoverProtocol") == 1
            val folders = capabilities.optInt("folderCoverProtocol") == 1
            val folderPlayback = capabilities.optInt("folderPlaybackProtocol") == 1
            val cursorKey = when {
                folderPlayback -> "folder-playback-v1:$remoteDeviceId"
                folders -> "folder-cover-v1:$remoteDeviceId"
                covers -> "artist-cover-v1:$remoteDeviceId"
                else -> remoteDeviceId
            }
            val cursor = sync.meshProtocolStep { it.readPeerCursor(cursorKey) }
            var pullSeq = cursor.pullSeq
            var pushSeq = cursor.pushSeq
            var remoteIncarnation = cursor.remoteIncarnation

            var batches = 0
            while (batches++ < 200) {
                val pullArgs = JSONObject()
                    .put("meshSyncProtocol", 1)
                    .put("artistCoverProtocol", 1).put("folderCoverProtocol", 1).put("folderPlaybackProtocol", 1)
                    .put("afterSeq", pullSeq)
                    .put("limit", MeshReplica.PAGE_SIZE)
                if (batches == 1) pullArgs.put("refresh", true)
                var page = client.call("mesh_pull", pullArgs)
                val inc = page.optString("incarnation")
                if (inc.isNotEmpty() && remoteIncarnation.isNotEmpty() && inc != remoteIncarnation) {
                    remoteIncarnation = inc
                    pullSeq = 0L
                    pushSeq = 0L
                    page = client.call(
                        "mesh_pull",
                        JSONObject()
                            .put("meshSyncProtocol", 1)
                            .put("artistCoverProtocol", 1).put("folderCoverProtocol", 1).put("folderPlaybackProtocol", 1)
                            .put("afterSeq", 0L)
                            .put("limit", MeshReplica.PAGE_SIZE)
                            .put("refresh", true),
                    )
                } else if (inc.isNotEmpty()) {
                    remoteIncarnation = inc
                }
                val arr = page.optJSONArray("rows") ?: JSONArray()
                val incoming = List(arr.length()) { GroupSyncContract.readMutation(arr.getJSONObject(it).getJSONObject("mutation")) }
                if (incoming.isNotEmpty()) {
                    sync.meshReceiveStep(
                        captureLocal = incoming.any {
                            GroupUserData.isArtistCover(it.key) ||
                                GroupUserData.isFolderCover(it.key) ||
                                GroupUserData.isFolderPlayback(it.key)
                        },
                    ) {
                        it.mergeIncoming(incoming)
                    }
                }
                pullSeq = page.getLong("next")
                if (!page.optBoolean("hasMore")) break
            }

            batches = 0
            while (batches++ < 200) {
                val localPage = sync.meshProtocolStep { it.pullPage(pushSeq, MeshReplica.PAGE_SIZE, covers, folders, folderPlayback) }
                val rows = localPage.getJSONArray("rows")
                if (rows.length() == 0) {
                    pushSeq = localPage.getLong("next")
                    if (localPage.optBoolean("hasMore")) continue
                    break
                }
                val mutations = JSONArray()
                for (i in 0 until rows.length()) {
                    mutations.put(rows.getJSONObject(i).getJSONObject("mutation"))
                }
                val reply = client.call(
                    "mesh_push",
                    JSONObject()
                        .put("meshSyncProtocol", 1)
                        .put("mutations", mutations),
                )
                val inc = reply.optString("incarnation")
                if (inc.isNotEmpty()) remoteIncarnation = inc
                pushSeq = localPage.getLong("next")
                if (!localPage.optBoolean("hasMore")) break
            }

            val finalInc = remoteIncarnation
            val finalPull = pullSeq
            val finalPush = pushSeq
            sync.meshProtocolStep { it.savePeerCursor(cursorKey, finalInc, finalPull, finalPush) }
            if (folders) sync.folderArt.refreshAutomatic(peerId, client)
            _status.value = sync.groupStatus()
                .put("lastSuccess", System.currentTimeMillis())
                .put("lastError", "")
        } catch (exception: kotlinx.coroutines.CancellationException) {
            throw exception
        } catch (exception: Exception) {
            _status.value = sync.groupStatus().put(
                "lastError",
                when (exception) {
                    is GroupSyncException -> exception.code
                    is LanRemoteException -> exception.code
                    else -> "connection_failed"
                },
            )
            throw exception
        } finally {
            transport = null
        }
    }
}
