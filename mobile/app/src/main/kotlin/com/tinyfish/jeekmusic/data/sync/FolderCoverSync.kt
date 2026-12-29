package com.tinyfish.jeekmusic.data.sync

import android.content.Context
import android.graphics.BitmapFactory
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.stringPreferencesKey as pref
import androidx.room.withTransaction
import com.tinyfish.jeekmusic.data.cover.CoverStore
import com.tinyfish.jeekmusic.data.cover.folderCovers
import com.tinyfish.jeekmusic.data.db.JeekDatabase
import com.tinyfish.jeekmusic.util.StreamingIo
import java.io.File
import java.io.IOException
import java.security.MessageDigest
import java.util.Base64
import kotlinx.coroutines.flow.first
import org.json.JSONArray
import org.json.JSONObject

/** Paths include a trailing slash, except the shared root. A partial replica also
 * displays its ancestors, but never projects a sibling outside its selection. */
internal class FolderArtMapping(mapping: JSONObject) {
    val root = mapping.getString("rootId")
    val collection = mapping.optString("collectionId").ifEmpty { root }
    val local = mapping.getString("volume") + ":" + mapping.getString("relative")
    val shared = GroupUserData.FOLDER_COVER_PREFIX + "collection:$collection/"
    private val selection = mapping.getJSONArray("selection").let { a ->
        List(a.length()) { a.getString(it).trimEnd('/') }.map { if (it.isEmpty()) "" else "$it/" }
    }
    fun includes(path: String) = selection.any { path.startsWith(it) || it.startsWith(path) }
    fun selected(path: String) = selection.any { path.startsWith(it) }
    fun resolve(key: String): String? {
        if (!key.startsWith(shared) || !GroupUserData.validFolderKey(key)) return null
        return key.removePrefix(shared).takeIf(::includes)?.let { local + it }
    }
}

internal class FolderCoverSync(
    private val context: Context,
    private val db: JeekDatabase,
    private val lan: LanSyncStore,
    private val covers: CoverStore,
) {
    private val store get() = context.folderCovers
    private val images get() = File(context.filesDir, "folder-covers")
    private val digestFormat = Regex("[a-f0-9]{64}")
    private fun mappings(peer: String? = null) = lan.mappings().filter {
        LanMappingTargets.isCurrent(it) && it.optBoolean("enabled", true) &&
            (peer == null || it.optString("peerId").ifEmpty { lan.primaryPeerId() } == peer)
    }.map(::FolderArtMapping)

    private fun sha(bytes: ByteArray) = MessageDigest.getInstance("SHA-256").digest(bytes)
        .joinToString("") { "%02x".format(it) }

    // Only locally generated lowercase digests become filenames. Never open a remote path.
    private fun save(bytes: ByteArray): String? {
        val hash = sha(bytes)
        val file = File(images, "mesh-$hash")
        if (file.isFile) return hash
        val info = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(bytes, 0, bytes.size, info)
        if (info.outWidth !in 1..512 || info.outHeight !in 1..512) return null
        val tmp = File.createTempFile("incoming-", ".tmp", images.apply { mkdirs() })
        try {
            StreamingIo.writeFileBytes(tmp, bytes)
            if (!tmp.renameTo(file) && !file.isFile) throw IOException("Cannot save folder thumbnail")
        } finally { tmp.delete() }
        return hash
    }

    // Capture only locally edited choices (including pre-upgrade ones). Imported
    // thumbnails must never be recompressed and published as fresh local edits.
    inner class Frame(private val before: Preferences, private val routes: List<FolderArtMapping>) {
        val seeds = mutableMapOf<String, GroupSeed>()
        private val unresolved = mutableSetOf<String>()

        suspend fun capture(trackKeys: Set<String>) {
            for (map in routes) {
                val names = before.asMap().keys.map { it.name.removePrefix("edit:") }
                    .filter { it.startsWith(map.local) }.distinct()
                for (name in names) {
                    val relative = name.removePrefix(map.local)
                    val key = map.shared + relative
                    if (!map.includes(relative) || !GroupUserData.validFolderKey(key) || before[pref("applied:$name")] != null) continue
                    val choice = before[pref(name)]
                    if (choice == null) {
                        if (before[pref("edit:$name")] != null) seeds[key] = GroupSeed(null)
                        continue
                    }
                    val track = if (choice.startsWith(name)) choice.removePrefix(name) else ""
                    val file = when {
                        choice.startsWith("image:cover-") && '/' !in choice -> File(images, choice.removePrefix("image:"))
                        track.isNotEmpty() && GroupUserData.isCoverReference(key.removePrefix(GroupUserData.FOLDER_COVER_PREFIX) + track) ->
                            if (choice in trackKeys) db.trackDao().byTrackKey(choice)?.let { covers.cachedFile(it, false) } else null
                        else -> null
                    }
                    val bytes = try { file?.let { StreamingIo.readFileBytesLimited(it, 300_000) } } catch (_: IOException) { null }
                    if (bytes == null) { unresolved += name; continue }
                    val value = JSONObject().put("track", track).put("image", Base64.getEncoder().encodeToString(bytes))
                    seeds[key] = GroupSeed(GroupUserData.canonical(value), file!!.lastModified())
                }
            }
        }

        // Reconcile only committed winners. A crash before the DataStore write is
        // repaired on the next capture, even if the peer cursor has already advanced.
        suspend fun publish(replica: MeshReplica) {
            if (routes.isEmpty()) return
            val changes = mutableListOf<Triple<String, String, String?>>()
            db.withTransaction {
                replica.folderRegisters { row ->
                    for (name in routes.mapNotNull { it.resolve(row.key) }.distinct()) {
                        val version = row.key + ":" + row.cursor
                        if (name in unresolved || before[pref("applied:$name")] == version) continue
                        changes += Triple(name, version, GroupSyncContract.readMutation(JSONObject(row.value)).payload)
                    }
                }
            }
            if (changes.isEmpty()) return
            val obsolete = mutableListOf<File>()
            store.edit { prefs ->
                for ((name, version, payload) in changes) {
                    if (prefs[pref("edit:$name")] != before[pref("edit:$name")]) continue
                    val old = prefs[pref(name)]
                    if (payload == null) {
                        prefs.remove(pref(name))
                        prefs.remove(pref("preview:$name"))
                    } else {
                        val value = JSONObject(payload)
                        val decoded = runCatching { Base64.getDecoder().decode(value.getString("image")) }.getOrNull() ?: continue
                        val hash = save(decoded) ?: continue
                        val track = value.getString("track")
                        prefs[pref(name)] = if (track.isEmpty()) "shared-image" else name + track
                        prefs[pref("preview:$name")] = hash
                    }
                    prefs[pref("applied:$name")] = version
                    prefs.remove(pref("edit:$name"))
                    if (old != null && old.startsWith("image:cover-") && '/' !in old) obsolete += File(images, old.removePrefix("image:"))
                }
            }
            obsolete.forEach { it.delete() }
        }
    }

    suspend fun frame(trackKeys: Set<String>) = Frame(store.data.first(), mappings()).also { it.capture(trackKeys) }

    suspend fun refreshAutomatic(peer: String, client: LanProtocol) {
        val routes = mappings(peer)
        if (routes.isEmpty()) return
        val tracks = db.trackDao().allVolumePaths()
        for (map in routes) {
            val paths = mutableSetOf("")
            for (song in tracks) {
                if (!song.trackKey.startsWith(map.local)) continue
                val directory = song.volumeName + ":" + song.relativePath
                if (!directory.startsWith(map.local)) continue
                var path = directory.removePrefix(map.local)
                if (!map.selected(path)) continue
                while (path.isNotEmpty() && paths.add(path)) {
                    path = path.dropLast(1).substringBeforeLast('/', "").let { if (it.isEmpty()) "" else "$it/" }
                }
            }
            val prefs = store.data.first()
            val automatic = paths.filter { GroupUserData.validFolderKey(map.shared + it) && prefs[pref(map.local + it)] == null }
            for (batch in automatic.chunked(16)) {
                val items = JSONArray()
                for (path in batch) {
                    val hash = prefs[pref("preview:" + map.local + path)]?.takeIf { File(images, "mesh-$it").isFile }
                    items.put(JSONObject().put("path", path).put("hash", hash.orEmpty()))
                }
                val reply = client.call("mesh_folder_art", JSONObject().put("meshSyncProtocol", 1)
                    .put("rootId", map.root).put("collectionId", map.collection).put("items", items))
                val results = reply.getJSONArray("items")
                val data = reply.getJSONObject("images")
                store.edit { current ->
                    for (i in 0 until results.length()) {
                        val result = results.getJSONObject(i)
                        val path = result.getString("path")
                        val name = map.local + path
                        if (path !in batch || current[pref(name)] != null) continue
                        val hash = result.getString("hash")
                        val preview = pref("preview:$name")
                        if (hash.isEmpty()) current.remove(preview)
                        else if (digestFormat.matches(hash) && (hash != current[preview] || !File(images, "mesh-$hash").isFile)) {
                            val encoded = data.optString(hash)
                            if (encoded.length !in 4..400000) continue
                            val bytes = runCatching { Base64.getDecoder().decode(encoded) }.getOrNull() ?: continue
                            if (sha(bytes) == hash && save(bytes) != null) current[preview] = hash
                        }
                    }
                }
            }
        }
        // All mesh files are created inside a serialized edit. Never unlink a
        // thumbnail still in use by another directory (or a local picker file).
        store.edit { prefs ->
            val used = prefs.asMap().filterKeys { it.name.startsWith("preview:") }.values.toHashSet()
            images.listFiles()?.forEach { file ->
                val hash = file.name.removePrefix("mesh-")
                if (file.name.startsWith("mesh-") && digestFormat.matches(hash) && hash !in used) file.delete()
            }
        }
    }
}
