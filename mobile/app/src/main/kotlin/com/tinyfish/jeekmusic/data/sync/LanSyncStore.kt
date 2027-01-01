package com.tinyfish.jeekmusic.data.sync

import android.content.Context
import android.util.AtomicFile
import com.jeektools.sync.DiscoveredLanServer
import com.jeektools.sync.LanServerIdentity
import com.jeektools.sync.MeshTrust
import com.tinyfish.jeekmusic.util.AtomicFileCommit
import dagger.hilt.android.qualifiers.ApplicationContext
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.io.FileNotFoundException
import java.io.IOException
import javax.inject.Inject
import javax.inject.Singleton

sealed interface LanConnectionRoute {
    data object Checking : LanConnectionRoute
    data class Connected(val viaLan: Boolean, val host: String, val port: Int) : LanConnectionRoute {
        val endpoint: String get() = "$host:$port"
    }
    data class Offline(val reason: String? = null) : LanConnectionRoute
}

data class PeerRouteSummary(
    val lastViaLan: Boolean?,
    val lastEndpoint: String?,
    val lanEndpoints: List<String>,
    val externalEndpoint: String?,
)

internal object LanPeerRoute {
    fun describe(peer: JSONObject): PeerRouteSummary {
        val (lan, ext) = LanProtocol.candidatePlan(peer)
        val host = peer.optString("host").trim()
        val port = peer.optInt("port", 0)
        val activeEndpoint = if (host.isNotEmpty() && port in 1..65535) "$host:$port" else null
        val lastViaLan = when (peer.optString("lastRoute")) {
            "lan" -> true
            "external" -> false
            else -> if (activeEndpoint != null) LanDiscovery.isPrivateLanIp(host) else null
        }
        return PeerRouteSummary(
            lastViaLan = lastViaLan,
            lastEndpoint = activeEndpoint,
            lanEndpoints = lan.map { "${it.host}:${it.port}" },
            externalEndpoint = ext.firstOrNull()?.let { "${it.host}:${it.port}" },
        )
    }
}

internal object LanBindings {
    /** Replace one CUE's edges only; retain other sheets that still own an audio binding. */
    fun replace(bindings: JSONObject, cue: String, audio: List<String>): Set<String> {
        val affected = audio.toMutableSet()
        for (path in bindings.keys().asSequence().toList()) {
            val old = bindings.getJSONArray(path)
            val names = List(old.length()) { old.getString(it) }
            if (cue !in names) continue
            affected += path
            val kept = names.filterNot { it == cue }
            if (kept.isEmpty()) bindings.remove(path) else bindings.put(path, JSONArray(kept))
        }
        for (path in audio.distinct()) {
            val names = bindings.optJSONArray(path) ?: JSONArray().also { bindings.put(path, it) }
            names.put(cue)
        }
        return affected
    }
}

/** Device-local settings and credentials: never exported through user-data sync. */
@Singleton
class LanSyncStore @Inject constructor(@ApplicationContext context: Context, private val ledger: LanSyncLedger,private val fileDatabase: LanFileDatabase=LanFileDatabase(context)) {
    private val file = AtomicFile(File(context.filesDir, "lan-sync.json"))
    private var data: JSONObject
    private val _revision = MutableStateFlow(0L)
    val revision = _revision.asStateFlow()
    private val _liveRoutes = MutableStateFlow<Map<String, LanConnectionRoute>>(emptyMap())
    val liveRoutes = _liveRoutes.asStateFlow()
    init {
        val rawText = try { AtomicFileCommit.readUtf8(file) } catch (e: FileNotFoundException) {
            if (file.baseFile.exists() || File(file.baseFile.path + ".bak").exists() || File(file.baseFile.path + ".new").exists()) throw e
            null
        }
        val original = rawText?.let(::JSONObject) ?: JSONObject()
        val migrated = LanPeerSettings.migrate(original)
        val migratedText = migrated.toString()
        if (migratedText != original.toString()) {
            if (rawText != null && original.optInt("schemaVersion") < LanPeerSettings.VERSION) {
                val backup = AtomicFile(File(context.filesDir, "lan-sync-v1.json"))
                if (!backup.baseFile.exists()) writeFile(backup, rawText)
            }
            writeFile(file, migratedText)
        }
        data = migrated
    }
    private fun writeFile(target: AtomicFile, content: CharSequence) {
        AtomicFileCommit.writeUtf8AndVerify(target, content, "Sync settings commit verification failed")
    }
    @Synchronized fun read(): JSONObject = JSONObject(data.toString())
    @Synchronized fun update(acceptLegacyConnection: Boolean = true, change: (JSONObject) -> Unit) {
        val next = JSONObject(data.toString())
        val before = next.optJSONObject("connection")?.toString()
        change(next)
        if (acceptLegacyConnection && before != next.optJSONObject("connection")?.toString()) LanPeerSettings.importLegacyConnection(next)
        LanPeerSettings.normalize(next)
        writeFile(file, next.toString()); data = next
        _revision.update { it + 1 }
    }
    fun peers(): List<JSONObject> = LanPeerSettings.rows(read())
    fun syncEnabledPeers(): List<JSONObject> = peers().filter { LanPeerSettings.isSyncEnabled(it) }
    fun isPeerSyncEnabled(peerId: String): Boolean =
        peers().singleOrNull { it.getString("peerId") == peerId }?.let { LanPeerSettings.isSyncEnabled(it) } == true
    fun setPeerSyncEnabled(peerId: String, enabled: Boolean) = updatePeer(peerId) { peer ->
        peer.put("syncEnabled", enabled)
        peer.put("syncEnabledExplicit", true)
    }

    data class MeshIdentity(val meshId: String, val meshKey: String, val allKeys: List<String>)

    private fun ensureMeshObject(state: JSONObject): JSONObject {
        val mesh = state.optJSONObject("mesh") ?: JSONObject().also { state.put("mesh", it) }
        if (!MeshTrust.isValidHex32(mesh.optString("meshId"))) mesh.put("meshId", MeshTrust.generateIdHex())
        if (!MeshTrust.isValidHex64(mesh.optString("meshKey"))) mesh.put("meshKey", MeshTrust.generateKeyHex())
        if (mesh.optJSONArray("acceptedKeys") == null) mesh.put("acceptedKeys", JSONArray())
        if (mesh.optJSONObject("directory") == null) mesh.put("directory", JSONObject())
        if (mesh.optJSONObject("revoked") == null) mesh.put("revoked", JSONObject())
        if (mesh.optJSONObject("folderCatalog") == null) mesh.put("folderCatalog", JSONObject())
        return mesh
    }

    fun meshIdentity(): MeshIdentity {
        var result = MeshIdentity("", "", emptyList())
        update(false) { state ->
            val mesh = ensureMeshObject(state)
            val id = mesh.getString("meshId")
            val key = mesh.getString("meshKey")
            val keys = mutableListOf(key)
            val arr = mesh.getJSONArray("acceptedKeys")
            for (i in 0 until arr.length()) {
                val k = arr.optString(i)
                if (MeshTrust.isValidHex64(k) && k !in keys) keys += k
            }
            result = MeshIdentity(id, key, keys)
        }
        return result
    }

    fun adoptMeshKey(meshId: String, meshKey: String) {
        if (!MeshTrust.isValidHex32(meshId) || !MeshTrust.isValidHex64(meshKey)) return
        update(false) { state ->
            val mesh = ensureMeshObject(state)
            val oldKey = mesh.optString("meshKey")
            val accepted = mutableListOf<String>()
            mesh.optJSONArray("acceptedKeys")?.let { arr ->
                for (i in 0 until arr.length()) {
                    val k = arr.optString(i)
                    if (MeshTrust.isValidHex64(k)) accepted += k
                }
            }
            if (oldKey != meshKey) {
                if (MeshTrust.isValidHex64(oldKey) && oldKey !in accepted) accepted.add(0, oldKey)
                accepted.removeAll { it == meshKey }
                mesh.put("meshKey", meshKey)
                mesh.put("acceptedKeys", JSONArray(accepted.take(MeshTrust.MAX_ACCEPTED_KEYS)))
            }
            mesh.put("meshId", meshId)
        }
    }

    fun meshDirectorySnapshot(): Pair<JSONObject, JSONObject> {
        val state = read()
        val mesh = state.optJSONObject("mesh")
        val dir = mesh?.optJSONObject("directory")?.let { JSONObject(it.toString()) } ?: JSONObject()
        val rev = mesh?.optJSONObject("revoked")?.let { JSONObject(it.toString()) } ?: JSONObject()
        return dir to rev
    }

    fun meshStateSnapshot(): Triple<JSONObject, JSONObject, JSONObject> {
        val state = read()
        val mesh = state.optJSONObject("mesh")
        val dir = mesh?.optJSONObject("directory")?.let { JSONObject(it.toString()) } ?: JSONObject()
        val rev = mesh?.optJSONObject("revoked")?.let { JSONObject(it.toString()) } ?: JSONObject()
        val cat = mesh?.optJSONObject("folderCatalog")?.let { JSONObject(it.toString()) } ?: JSONObject()
        return Triple(dir, rev, cat)
    }

    fun meshFolderCatalogSnapshot(): JSONObject = meshStateSnapshot().third

    fun localFolders(): List<JSONObject> {
        val obj = read().optJSONObject("localFolders") ?: return emptyList()
        return buildList {
            val keys = obj.keys()
            while (keys.hasNext()) {
                val key = keys.next()
                obj.optJSONObject(key)?.let { add(JSONObject(it.toString())) }
            }
        }
    }

    fun saveLocalFolder(folder: JSONObject) = update(false) { state ->
        val obj = state.optJSONObject("localFolders") ?: JSONObject().also { state.put("localFolders", it) }
        obj.put(folder.getString("collectionId"), JSONObject(folder.toString()))
    }

    fun removeLocalFolder(collectionId: String) = update(false) { state ->
        state.optJSONObject("localFolders")?.remove(collectionId)
        val existingMappings = state.optJSONArray("mappings")
        if (existingMappings != null) {
            val kept = JSONArray()
            for (i in 0 until existingMappings.length()) {
                val m = existingMappings.getJSONObject(i)
                if (m.optString("collectionId") != collectionId) kept.put(m)
            }
            state.put("mappings", kept)
        }
    }

    fun setLocalFolderEnabled(collectionId: String, enabled: Boolean, nowMs: Long = System.currentTimeMillis()) = update(false) { state ->
        val folder = state.optJSONObject("localFolders")?.optJSONObject(collectionId) ?: return@update
        folder.put("enabled", enabled).put("updatedAt", nowMs)
        if (!enabled) {
            val existingMappings = state.optJSONArray("mappings")
            if (existingMappings != null) {
                val kept = JSONArray()
                for (i in 0 until existingMappings.length()) {
                    val m = existingMappings.getJSONObject(i)
                    if (m.optString("collectionId") != collectionId) kept.put(m)
                }
                state.put("mappings", kept)
            }
        }
    }

    fun upsertLocalFolderCatalog(localDeviceId: String, nowMs: Long = System.currentTimeMillis()): Boolean {
        if (!MeshTrust.isValidDeviceId(localDeviceId)) return false
        var changed = false
        update(false) { state ->
            val mesh = ensureMeshObject(state)
            val catalog = mesh.getJSONObject("folderCatalog")
            val foldersArr = JSONArray()
            val localObj = state.optJSONObject("localFolders")
            if (localObj != null) {
                val keys = localObj.keys()
                while (keys.hasNext()) {
                    val item = localObj.optJSONObject(keys.next()) ?: continue
                    if (!item.optBoolean("enabled", true)) continue
                    val name = MeshFolderCatalog.tryNormalizeName(item.optString("name")) ?: continue
                    foldersArr.put(
                        JSONObject()
                            .put("name", name)
                            .put("collectionId", MeshFolderCatalog.collectionIdForName(name))
                            .put("rootId", "")
                            .put("available", true),
                    )
                }
            }
            val candidate = MeshFolderCatalog.sanitizeDeviceFolders(
                JSONObject().put("updatedAt", nowMs).put("folders", foldersArr),
                nowMs + MeshFolderCatalog.MAX_FUTURE_SKEW_MS,
            )
            val existing = catalog.optJSONObject(localDeviceId)
            val sameFolders = existing != null &&
                existing.optJSONArray("folders")?.toString() == candidate.optJSONArray("folders")?.toString()
            if (!sameFolders) {
                val prevTs = existing?.optLong("updatedAt", 0L) ?: 0L
                candidate.put("updatedAt", maxOf(nowMs, prevTs + 1))
                catalog.put(localDeviceId, candidate)
                changed = true
            }
        }
        return changed
    }

    fun upsertFallbackRemoteFolderCatalog(
        remoteDeviceId: String,
        roots: List<JSONObject>,
        nowMs: Long = System.currentTimeMillis(),
    ): Boolean {
        if (!MeshTrust.isValidDeviceId(remoteDeviceId)) return false
        var changed = false
        update(false) { state ->
            val mesh = ensureMeshObject(state)
            if (mesh.getJSONObject("revoked").optLong(remoteDeviceId, 0L) > 0L) return@update
            val catalog = mesh.getJSONObject("folderCatalog")
            val foldersArr = JSONArray()
            for (r in roots) {
                if (r.optBoolean("revoked", false)) continue
                val name = MeshFolderCatalog.tryNormalizeName(r.optString("name")) ?: continue
                foldersArr.put(
                    JSONObject()
                        .put("name", name)
                        .put("collectionId", MeshFolderCatalog.collectionIdForName(name))
                        .put("rootId", r.optString("rootId"))
                        .put("available", r.optBoolean("available", true)),
                )
            }
            val candidate = MeshFolderCatalog.sanitizeDeviceFolders(
                JSONObject().put("updatedAt", nowMs).put("folders", foldersArr),
                nowMs + MeshFolderCatalog.MAX_FUTURE_SKEW_MS,
            )
            val existing = catalog.optJSONObject(remoteDeviceId)
            val sameFolders = existing != null &&
                existing.optJSONArray("folders")?.toString() == candidate.optJSONArray("folders")?.toString()
            if (!sameFolders) {
                val prevTs = existing?.optLong("updatedAt", 0L) ?: 0L
                candidate.put("updatedAt", maxOf(nowMs, prevTs + 1))
                catalog.put(remoteDeviceId, candidate)
                changed = true
            }
        }
        return changed
    }

    fun mergeMeshDirectory(
        remoteDirectory: JSONObject?,
        remoteRevoked: JSONObject?,
        localDeviceId: String,
        introducerName: String,
        remoteFolderCatalog: JSONObject? = null,
    ): List<String> {
        var revokedIds: List<String> = emptyList()
        val removedPeerIds = mutableSetOf<String>()
        update(false) { state ->
            val mesh = ensureMeshObject(state)
            val merged = MeshTrust.mergeDirectory(
                mesh.getJSONObject("directory"),
                mesh.getJSONObject("revoked"),
                remoteDirectory,
                remoteRevoked,
                localDeviceId,
                introducerName,
            )
            mesh.put("directory", merged.directory)
            mesh.put("revoked", merged.revoked)
            mesh.put(
                "folderCatalog",
                MeshFolderCatalog.mergeCatalog(
                    mesh.optJSONObject("folderCatalog"),
                    remoteFolderCatalog,
                    merged.revoked,
                    localDeviceId,
                    System.currentTimeMillis(),
                ),
            )
            revokedIds = merged.newlyRevokedDeviceIds

            val peersList = LanPeerSettings.rows(state).toMutableList()
            if (revokedIds.isNotEmpty()) {
                for (peer in peersList) {
                    if (peer.optString("remoteDeviceId") in revokedIds || peer.optString("peerId") in revokedIds) {
                        peer.optString("peerId").takeIf { it.isNotEmpty() }?.let(removedPeerIds::add)
                    }
                }
                peersList.removeAll { it.optString("remoteDeviceId") in revokedIds || it.optString("peerId") in revokedIds }
                if (removedPeerIds.isNotEmpty()) {
                    val existingMappings = state.optJSONArray("mappings")
                    if (existingMappings != null) {
                        val kept = JSONArray()
                        for (i in 0 until existingMappings.length()) {
                            val m = existingMappings.getJSONObject(i)
                            if (m.optString("peerId") !in removedPeerIds) kept.put(m)
                        }
                        state.put("mappings", kept)
                    }
                    if (state.optString("primaryPeerId") in removedPeerIds) state.put("primaryPeerId", "")
                }
            }
            for (discovered in merged.discoveredConnectablePeers) {
                val pin = discovered.optString("pin")
                val remoteId = discovered.optString("deviceId")
                if (!MeshTrust.isValidHex64(pin)) continue
                val existingIdx = peersList.indexOfFirst {
                    it.optString("pin").equals(pin, ignoreCase = true) ||
                        (remoteId.isNotEmpty() && it.optString("remoteDeviceId") == remoteId)
                }
                if (existingIdx < 0 && peersList.size >= LanPeerSettings.MAX_PEERS) continue
                val peer = if (existingIdx >= 0) JSONObject(peersList[existingIdx].toString()) else JSONObject()
                val isNew = existingIdx < 0
                peer.put("peerId", if (isNew) pin else peer.getString("peerId"))
                peer.put("pin", pin)
                peer.put("deviceId", localDeviceId)
                if (remoteId.isNotEmpty()) peer.put("remoteDeviceId", remoteId)
                val name = discovered.optString("name")
                if (name.isNotEmpty()) peer.put("name", name)
                peer.put("platform", discovered.optString("platform", "windows"))
                peer.put("authorized", true)
                if (isNew) {
                    peer.put("source", "mesh")
                    val by = discovered.optString("introducedBy").ifEmpty { introducerName }
                    if (by.isNotEmpty()) peer.put("introducedBy", by)
                    peer.put("syncEnabled", true)
                }
                val lanArr = discovered.optJSONArray("lanEndpoints")
                if (lanArr != null && lanArr.length() > 0) {
                    peer.put("lanEndpoints", JSONArray(lanArr.toString()))
                    if (peer.optString("host").isEmpty()) {
                        val first = lanArr.getJSONObject(0)
                        peer.put("host", first.getString("host")).put("port", first.getInt("port"))
                    }
                }
                discovered.optJSONObject("externalEndpoint")?.takeIf { MeshTrust.isValidEndpoint(it) }?.let { ext ->
                    peer.put("externalEndpoint", JSONObject(ext.toString()))
                    if (peer.optString("host").isEmpty()) {
                        peer.put("host", ext.getString("host")).put("port", ext.getInt("port"))
                    }
                }
                if (isNew) peersList.add(peer) else peersList[existingIdx] = peer
            }
            state.put("peers", JSONArray(peersList))
        }
        if (removedPeerIds.isNotEmpty()) {
            _liveRoutes.update { it - removedPeerIds }
        }
        return revokedIds
    }

    fun updatePeerAuth(
        peerId: String,
        token: String,
        remoteDeviceId: String?,
        name: String?,
        lanEndpoints: JSONArray?,
        externalEndpoint: JSONObject?,
    ) {
        updatePeer(peerId) { peer ->
            if (token.isNotEmpty()) peer.put("token", token)
            if (!remoteDeviceId.isNullOrEmpty()) peer.put("remoteDeviceId", remoteDeviceId)
            if (!name.isNullOrEmpty()) peer.put("name", name)
            if (lanEndpoints != null && lanEndpoints.length() > 0) peer.put("lanEndpoints", JSONArray(lanEndpoints.toString()))
            if (externalEndpoint != null && MeshTrust.isValidEndpoint(externalEndpoint)) {
                peer.put("externalEndpoint", JSONObject(externalEndpoint.toString()))
            }
            peer.put("authorized", true)
        }
    }

    fun recordRevocation(deviceId: String, timestampMs: Long = System.currentTimeMillis()) =
        revokeDevices(listOf(deviceId), localDeviceId = "", timestampMs = timestampMs)

    fun revokeDevices(
        deviceIds: Collection<String>,
        localDeviceId: String,
        timestampMs: Long = System.currentTimeMillis(),
    ): Set<String> {
        val removedPeerIds = mutableSetOf<String>()
        update(false) { state ->
            val mesh = ensureMeshObject(state)
            val dir = mesh.getJSONObject("directory")
            val rev = mesh.getJSONObject("revoked")
            val catalog = mesh.getJSONObject("folderCatalog")
            val peersList = LanPeerSettings.rows(state).toMutableList()
            for (raw in deviceIds) {
                val id = raw.trim()
                if (id.isEmpty() || id == localDeviceId) continue
                val existingUpdated = dir.optJSONObject(id)?.optLong("updatedAt", 0L) ?: 0L
                val effectiveTs = maxOf(timestampMs, existingUpdated + 1)
                if (MeshTrust.isValidDeviceId(id)) {
                    if (effectiveTs > rev.optLong(id, 0L)) rev.put(id, effectiveTs)
                }
                dir.remove(id)
                catalog.remove(id)
                for (peer in peersList) {
                    if (peer.optString("remoteDeviceId") == id || peer.optString("peerId") == id) {
                        peer.optString("peerId").takeIf { it.isNotEmpty() }?.let(removedPeerIds::add)
                    }
                }
                peersList.removeAll { it.optString("remoteDeviceId") == id || it.optString("peerId") == id }
            }
            if (removedPeerIds.isNotEmpty()) {
                val existingMappings = state.optJSONArray("mappings")
                if (existingMappings != null) {
                    val kept = JSONArray()
                    for (i in 0 until existingMappings.length()) {
                        val m = existingMappings.getJSONObject(i)
                        if (m.optString("peerId") !in removedPeerIds) kept.put(m)
                    }
                    state.put("mappings", kept)
                }
                if (state.optString("primaryPeerId") in removedPeerIds) state.put("primaryPeerId", "")
            }
            state.put("peers", JSONArray(peersList))
        }
        if (removedPeerIds.isNotEmpty()) {
            _liveRoutes.update { it - removedPeerIds }
        }
        return removedPeerIds
    }
    fun primaryPeerId(): String = read().optString("primaryPeerId")
    fun selectedPeerId(): String = read().optString("selectedPeerId")
    fun connection(peerId: String = selectedPeerId()): JSONObject = peers().single { it.getString("peerId") == peerId }
    fun connectionFor(mapping: JSONObject): JSONObject = connection(mapping.optString("peerId").ifEmpty { primaryPeerId() })
    fun addPeer(connection: JSONObject): String {
        var id = ""
        update(false) { id = LanPeerSettings.add(it, connection) }
        return id
    }
    fun selectPeer(peerId: String) = update(false) { state ->
        require(LanPeerSettings.rows(state).any { it.getString("peerId") == peerId })
        state.put("selectedPeerId", peerId)
    }
    fun updatePeer(peerId: String, change: (JSONObject) -> Unit) = update(false) { state ->
        change(LanPeerSettings.rows(state).single { it.getString("peerId") == peerId })
    }

    internal fun recordActiveEndpoint(peerId: String, host: String, port: Int, viaLan: Boolean) {
        if (peerId.isEmpty() || host.isEmpty() || port !in 1..65535) return
        _liveRoutes.update { it + (peerId to LanConnectionRoute.Connected(viaLan, host, port)) }
        runCatching {
            updatePeer(peerId) { peer ->
                peer.put("host", host).put("port", port)
                    .put("lastRoute", if (viaLan) "lan" else "external")
                    .put("lastConnectedAt", System.currentTimeMillis())
                if (viaLan && LanDiscovery.isPrivateLanIp(host)) {
                    val existing = LanProtocol.readLanEndpoints(peer)
                        .filterNot { it.host == host && it.port == port }
                    val merged = (listOf(LanDiscovery.Endpoint(host, port)) + existing).take(8)
                    peer.put("lanEndpoints", LanProtocol.encodeEndpoints(merged))
                } else if (!viaLan && !LanDiscovery.isPrivateLanIp(host) && !peer.has("externalEndpoint")) {
                    peer.put("externalEndpoint", JSONObject().put("host", host).put("port", port))
                }
            }
        }
    }

    internal fun recordConnectionChecking(peerId: String) {
        if (peerId.isEmpty()) return
        _liveRoutes.update { it + (peerId to LanConnectionRoute.Checking) }
    }

    internal fun recordConnectionOffline(peerId: String, reason: String?) {
        if (peerId.isEmpty()) return
        _liveRoutes.update { it + (peerId to LanConnectionRoute.Offline(reason)) }
    }

    internal fun recordAdvertisedEndpoints(
        peerId: String,
        lanEndpoints: List<LanDiscovery.Endpoint>,
        externalEndpoint: LanDiscovery.Endpoint?,
        hasExternalField: Boolean,
    ) {
        if (peerId.isEmpty()) return
        runCatching {
            updatePeer(peerId) { peer ->
                val validLan = lanEndpoints.filter { LanDiscovery.isPrivateLanIp(it.host) && it.port in 1..65535 }.distinct()
                if (validLan.isNotEmpty()) {
                    val currentHost = peer.optString("host")
                    val currentPort = peer.optInt("port", 0)
                    val ordered = if (validLan.any { it.host == currentHost && it.port == currentPort }) {
                        listOf(LanDiscovery.Endpoint(currentHost, currentPort)) +
                            validLan.filterNot { it.host == currentHost && it.port == currentPort }
                    } else validLan
                    peer.put("lanEndpoints", LanProtocol.encodeEndpoints(ordered.take(8)))
                }
                if (hasExternalField) {
                    if (externalEndpoint != null && externalEndpoint.host.isNotBlank() && externalEndpoint.port in 1..65535) {
                        peer.put("externalEndpoint", JSONObject().put("host", externalEndpoint.host).put("port", externalEndpoint.port))
                    } else {
                        peer.remove("externalEndpoint")
                    }
                }
            }
        }
    }

    internal fun endpointObserver(peerId: String, onChanged: (() -> Unit)? = null): LanProtocol.EndpointObserver =
        object : LanProtocol.EndpointObserver {
            override fun onConnected(host: String, port: Int, viaLan: Boolean) {
                recordActiveEndpoint(peerId, host, port, viaLan)
                onChanged?.invoke()
            }

            override fun onAdvertised(
                lanEndpoints: List<LanDiscovery.Endpoint>,
                externalEndpoint: LanDiscovery.Endpoint?,
                hasExternalField: Boolean,
            ) {
                recordAdvertisedEndpoints(peerId, lanEndpoints, externalEndpoint, hasExternalField)
                onChanged?.invoke()
            }
        }
    fun forgetPeer(peerId: String) {
        _liveRoutes.update { it - peerId }
        update(false) { state ->
            state.put("peers", JSONArray(LanPeerSettings.rows(state).filterNot { it.getString("peerId") == peerId }))
            state.put("mappings", JSONArray(mappings().filterNot { it.optString("peerId") == peerId }))
            if (state.optString("primaryPeerId") == peerId) state.put("primaryPeerId", "")
        }
    }
    @Synchronized fun reference(trackKey: String): String? {
        val mappings = data.optJSONArray("mappings") ?: return null
        for (i in 0 until mappings.length()) {
            val m = mappings.getJSONObject(i)
            if(!LanMappingTargets.isCurrent(m) || !m.optBoolean("enabled", true)) continue
            val prefix = m.optString("volume") + ":" + m.optString("relative")
            if (m.optString("relative").isNotEmpty() && trackKey.startsWith(prefix))
                return (if (m.optString("peerId") == data.optString("primaryPeerId")) "" else "peer:${m.optString("peerId")}/") +
                    "root:${m.getString("rootId")}/" + trackKey.removePrefix(prefix)
        }
        return null
    }
    @Synchronized fun isTrackInSyncedFolder(trackKey: String): Boolean {
        if (reference(trackKey) != null) return true
        val localObj = data.optJSONObject("localFolders") ?: return false
        val keys = localObj.keys()
        while (keys.hasNext()) {
            val item = localObj.optJSONObject(keys.next()) ?: continue
            if (!item.optBoolean("enabled", true)) continue
            val rel = item.optString("relative")
            val vol = item.optString("volume")
            if (rel.isNotEmpty() && trackKey.startsWith("$vol:$rel")) return true
        }
        return false
    }
    fun mappings(): List<JSONObject> = read().optJSONArray("mappings")?.let { a -> List(a.length()) { a.getJSONObject(it) } }.orEmpty()
    /** A rename transaction may temporarily remove the public name. Never infer a deletion. */
    fun pendingFileKeys(): Set<String> {
        // read() releases the ledger monitor before mappings() takes the settings monitor.
        // An unreadable ledger aborts the scan rather than inferring a deletion.
        val state=ledger.read()
        val current=mappings().filter { LanMappingTargets.isCurrent(it) }.flatMap { mapping -> fileDatabase.pendingPaths(mapping.getString("key")).map { mapping.getString("volume")+":"+mapping.getString("relative")+LanProtocol.relative(it) } }
        return (current+listOfNotNull(state.optJSONObject("pending"),state.optJSONObject("obsoletePending")).map { pending ->
            val mapping=pending.optJSONObject("mapping") ?: mappings().single { it.getString("key")==pending.getString("key") }
            mapping.getString("volume")+":"+mapping.getString("relative")+LanProtocol.relative(pending.getString("path"))
        }).toSet()
    }
    @Synchronized fun cues(fileKey: String): List<String> {
        val mappings = data.optJSONArray("mappings") ?: return emptyList()
        val found = linkedSetOf<String>()
        for (i in 0 until mappings.length()) {
            val m = mappings.getJSONObject(i)
            if(!LanMappingTargets.isCurrent(m)) continue
            val prefix = m.getString("volume") + ":" + m.getString("relative")
            if (!fileKey.startsWith(prefix, ignoreCase = true)) continue
            for (cue in fileDatabase.cues(m.getString("key"), fileKey.substring(prefix.length))) {
                found += m.getString("relative") + LanProtocol.relative(cue)
            }
        }
        return found.toList()
    }
    fun ignoredLanServers(): List<LanServerIdentity> {
        val arr = read().optJSONArray("ignoredLanServers") ?: return emptyList()
        return buildList {
            for (i in 0 until arr.length()) {
                val obj = arr.optJSONObject(i) ?: continue
                val sid = obj.optString("serverId").trim()
                val fp = obj.optString("fingerprint").trim()
                if (sid.isNotEmpty() || fp.isNotEmpty()) add(LanServerIdentity(sid, fp))
            }
        }
    }

    fun ignoreLanServer(server: DiscoveredLanServer) = update(false) { state ->
        val existing = state.optJSONArray("ignoredLanServers") ?: JSONArray()
        val kept = JSONArray()
        for (i in 0 until existing.length()) {
            val obj = existing.optJSONObject(i) ?: continue
            val identity = LanServerIdentity(obj.optString("serverId"), obj.optString("fingerprint"))
            if (!identity.matches(server.serverId, server.fingerprint)) kept.put(obj)
        }
        kept.put(
            JSONObject()
                .put("serverId", server.serverId)
                .put("fingerprint", server.fingerprint.lowercase())
                .put("name", server.name),
        )
        state.put("ignoredLanServers", kept)
    }

    fun clearIgnoredLanServers() = update(false) { state ->
        state.remove("ignoredLanServers")
    }

    fun saveMapping(mapping: JSONObject) = update { state ->
        if (!mapping.has("peerId") && state.optString("primaryPeerId").isNotEmpty()) mapping.put("peerId", state.getString("primaryPeerId"))
        val list = state.optJSONArray("mappings") ?: JSONArray()
        val index = (0 until list.length()).firstOrNull { LanPeerSettings.sameMapping(list.getJSONObject(it), mapping) }
        // Updating a switch or sync checkpoint must not move its folder under the user's finger.
        if (index == null) list.put(mapping) else list.put(index, mapping)
        state.put("mappings", list)
    }
}
