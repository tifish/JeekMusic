package com.tinyfish.jeekmusic.update

import android.content.Context
import android.util.Base64
import com.jeektools.update.CustomUpdateBackend
import com.jeektools.update.UpdateFailure
import com.jeektools.update.UpdateInfo
import com.tinyfish.jeekmusic.data.sync.LanProtocol
import com.tinyfish.jeekmusic.data.sync.LanSyncStore
import com.tinyfish.jeekmusic.data.sync.SyncNetworkPolicy
import dagger.hilt.android.qualifiers.ApplicationContext
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.File
import java.io.IOException
import javax.inject.Inject
import javax.inject.Singleton

/**
 * Paired-PC update backend for JeekMusic Android.
 * Whenever the phone is paired with at least one PC, [isActive] is true so [com.jeektools.update.AppUpdater]
 * exclusively checks and downloads APK updates from the paired PC(s) over pinned-TLS [LanProtocol],
 * without querying CNB or GitHub directly.
 */
@Singleton
class PairedPcUpdateBackend @Inject constructor(
    @param:ApplicationContext private val context: Context,
    private val store: LanSyncStore,
    private val networkPolicy: SyncNetworkPolicy,
) : CustomUpdateBackend {

    override fun isActive(): Boolean = store.peers().isNotEmpty()

    override fun handles(info: UpdateInfo): Boolean = info.apkUrl.startsWith(SCHEME_PREFIX)

    private fun meshAuthFor(peerId: String): LanProtocol.MeshAuth {
        val identity = store.meshIdentity()
        return object : LanProtocol.MeshAuth {
            override val meshKey: String = identity.meshKey
            override val localName: String = android.os.Build.MODEL
            override fun onMeshAuthenticated(response: JSONObject) {
                store.updatePeerAuth(
                    peerId,
                    response.optString("token"),
                    response.optString("deviceId"),
                    response.optString("name"),
                    response.optJSONArray("lanEndpoints"),
                    response.optJSONObject("externalEndpoint"),
                )
            }
        }
    }

    override suspend fun fetchLatest(): UpdateInfo? = withContext(Dispatchers.IO) {
        val peers = orderedPeers()
        if (peers.isEmpty()) return@withContext null

        var best: UpdateInfo? = null
        var anyReachable = false
        var lastError: Exception? = null

        for (peer in peers) {
            currentCoroutineContext().ensureActive()
            val peerId = peer.optString("peerId")
            try {
                LanProtocol(peer, networkPolicy, store.endpointObserver(peerId), meshAuthFor(peerId), enforceWifiOnly = false).use { client ->
                    val caps = client.call("capabilities")
                    anyReachable = true
                    if (caps.optInt("appUpdateProtocol") < 1) return@use
                    val resp = client.call("app_release")
                    if (!resp.optBoolean("available")) return@use
                    val appId = resp.optString("applicationId")
                    val versionCode = resp.optLong("versionCode")
                    if (appId != context.packageName || versionCode <= 0L || versionCode > Int.MAX_VALUE) return@use
                    val size = resp.optLong("size")
                    val sha256 = resp.optString("sha256").takeIf { it.isNotBlank() }
                    val versionName = resp.optString("versionName").ifBlank { "v$versionCode" }
                    val notes = resp.optString("notes")
                    val candidate = UpdateInfo(
                        versionCode = versionCode.toInt(),
                        versionName = versionName,
                        notes = notes,
                        apkUrl = "$SCHEME_PREFIX$peerId/$versionCode",
                        sizeBytes = size,
                        sha256 = sha256,
                    )
                    if (best == null || candidate.versionCode > best.versionCode) {
                        best = candidate
                    }
                }
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (e: Exception) {
                lastError = e
            }
        }

        if (best != null) return@withContext best
        if (anyReachable) return@withContext null
        throw lastError ?: IOException("No paired PC reachable")
    }

    override suspend fun downloadTo(
        info: UpdateInfo,
        destination: File,
        automatic: Boolean,
        onProgress: (Float) -> Unit,
    ) = withContext(Dispatchers.IO) {
        val (peerId, expectedVersion) = parseApkUrl(info.apkUrl)
            ?: throw UpdateFailure("invalid_package")
        val peer = store.peers().firstOrNull { it.optString("peerId") == peerId }
            ?: throw IOException("Paired PC no longer configured")

        // When the user explicitly taps Install, allow downloading over any network that reaches the PC;
        // automatic background prefetch stays bounded by SyncNetworkPolicy / Wi-Fi constraints.
        LanProtocol(
            peer,
            networkPolicy,
            store.endpointObserver(peerId),
            meshAuthFor(peerId),
            enforceWifiOnly = shouldEnforceWifiOnlyForDownload(automatic),
        ).use { client ->
            destination.outputStream().use { output ->
                var offset = 0L
                val expectedSize = info.sizeBytes
                while (true) {
                    currentCoroutineContext().ensureActive()
                    val chunk = client.call(
                        "app_apk_read",
                        JSONObject()
                            .put("versionCode", expectedVersion)
                            .put("offset", offset)
                            .put("length", CHUNK_SIZE),
                    )
                    val encoded = chunk.optString("data")
                    val bytes = if (encoded.isEmpty()) ByteArray(0) else Base64.decode(encoded, Base64.DEFAULT)
                    if (bytes.isEmpty()) break
                    offset += bytes.size
                    if (expectedSize > 0 && offset > expectedSize) throw UpdateFailure("size_mismatch")
                    output.write(bytes)
                    val total = chunk.optLong("total", expectedSize).takeIf { it > 0 } ?: expectedSize.coerceAtLeast(1L)
                    onProgress((offset.toFloat() / total).coerceIn(0f, 1f))
                    if (offset >= total) break
                }
            }
        }
    }

    private fun orderedPeers(): List<JSONObject> {
        val all = store.peers()
        if (all.size <= 1) return all
        val preferredIds = listOf(store.selectedPeerId(), store.primaryPeerId()).filter { it.isNotEmpty() }
        return all.sortedBy { peer ->
            val idx = preferredIds.indexOf(peer.optString("peerId"))
            if (idx >= 0) idx else preferredIds.size
        }
    }

    internal companion object {
        internal const val SCHEME_PREFIX = "jeeklan-update://"
        private const val CHUNK_SIZE = 512 * 1024

        internal fun shouldEnforceWifiOnlyForDownload(automatic: Boolean): Boolean = automatic

        internal fun parseApkUrl(url: String): Pair<String, Long>? {
            if (!url.startsWith(SCHEME_PREFIX)) return null
            val rest = url.removePrefix(SCHEME_PREFIX)
            val slash = rest.indexOf('/')
            if (slash <= 0 || slash >= rest.lastIndex) return null
            val peerId = rest.substring(0, slash)
            val version = rest.substring(slash + 1).toLongOrNull() ?: return null
            return peerId to version
        }
    }
}
