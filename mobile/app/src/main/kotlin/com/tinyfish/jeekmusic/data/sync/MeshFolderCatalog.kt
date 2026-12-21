package com.tinyfish.jeekmusic.data.sync

import org.json.JSONArray
import org.json.JSONObject
import java.security.MessageDigest
import java.text.Normalizer
import java.util.Locale

/**
 * Pure cross-platform Mesh folder-name identity, catalog sanitization, LWW merge, and aggregation.
 * Folders in a Mesh network are matched purely by normalized logical name -> deterministic collectionId
 * ("fn_" + first 32 lowercase hex chars of SHA-256(UTF8(NFC(trimmed).lowercase(Locale.ROOT)))).
 * Never carries local filesystem paths, drive letters, volume IDs, or Android SAF URIs.
 */
object MeshFolderCatalog {
    const val PROTOCOL_VERSION = 1
    const val MAX_NAME_LENGTH = 128
    const val MAX_FOLDERS_PER_DEVICE = 64
    const val MAX_CATALOG_DEVICES = 64
    const val MAX_FUTURE_SKEW_MS = 300_000L

    private const val FORBIDDEN_CHARS = "/\\:<>\"|?*"
    private val NAMED_COLLECTION_REGEX = Regex("^fn_[0-9a-f]{32}$")
    private val ROOT_ID_REGEX = Regex("^[0-9a-f]{32}$")
    private val DEVICE_ID_REGEX = Regex("^[a-zA-Z0-9_-]{8,64}$")

    data class DeviceBinding(
        val deviceId: String,
        val deviceName: String,
        val platform: String,
        val rootId: String,
        val available: Boolean,
        val isSelf: Boolean,
    )

    data class AggregatedFolder(
        val collectionId: String,
        val name: String,
        val localBound: Boolean,
        val localAvailable: Boolean,
        val localRootId: String,
        val devices: List<DeviceBinding>,
    )

    fun tryNormalizeName(raw: String?): String? {
        if (raw.isNullOrBlank()) return null
        val trimmed = raw.trim()
        if (trimmed.isEmpty() || trimmed.length > MAX_NAME_LENGTH) return null
        if (trimmed == "." || trimmed == ".." || trimmed.endsWith('.')) return null
        var i = 0
        while (i < trimmed.length) {
            val c = trimmed[i++]
            if (c < ' ' || c == '\u007f') return null
            if (c in FORBIDDEN_CHARS) return null
            if (c.isHighSurrogate()) {
                if (i >= trimmed.length || !trimmed[i++].isLowSurrogate()) return null
            } else if (c.isLowSurrogate()) {
                return null
            }
        }
        val normalized = Normalizer.normalize(trimmed, Normalizer.Form.NFC)
        return normalized.takeIf { it.length in 1..MAX_NAME_LENGTH }
    }

    fun validateName(raw: String?): String =
        tryNormalizeName(raw) ?: throw GroupSyncException("invalid_folder_name")

    fun deriveLocalFolderName(rootPath: String?, fallbackDisplayName: String? = null): String {
        if (!rootPath.isNullOrBlank()) {
            val trimmed = rootPath.trim().trimEnd('\\', '/')
            if (trimmed.length == 2 && trimmed[0] in 'a'..'z' || (trimmed.length == 2 && trimmed[0] in 'A'..'Z')) {
                if (trimmed[1] == ':') return "Drive_${trimmed[0].uppercaseChar()}"
            }
            val sep = maxOf(trimmed.lastIndexOf('\\'), trimmed.lastIndexOf('/'))
            val leaf = if (sep >= 0) trimmed.substring(sep + 1) else trimmed
            tryNormalizeName(leaf)?.let { return it }
            tryNormalizeName(sanitizeFallbackName(leaf))?.let { return it }
        }
        tryNormalizeName(fallbackDisplayName)?.let { return it }
        tryNormalizeName(sanitizeFallbackName(fallbackDisplayName.orEmpty()))?.let { return it }
        return "Music"
    }

    private fun sanitizeFallbackName(raw: String): String {
        val sb = StringBuilder(raw.length)
        for (c in raw.trim()) {
            if (c < ' ' || c == '\u007f') continue
            sb.append(if (c in FORBIDDEN_CHARS) '_' else c)
        }
        var result = sb.toString().trim().trimEnd('.')
        if (result.length > MAX_NAME_LENGTH) {
            result = result.substring(0, MAX_NAME_LENGTH).trim().trimEnd('.')
        }
        return result
    }

    fun normalizeKey(displayName: String): String {
        val valid = validateName(displayName)
        return Normalizer.normalize(valid, Normalizer.Form.NFC).lowercase(Locale.ROOT)
    }

    fun collectionIdForName(displayName: String): String {
        val key = normalizeKey(displayName)
        val digest = MessageDigest.getInstance("SHA-256").digest(key.toByteArray(Charsets.UTF_8))
        val hex = digest.joinToString("") { "%02x".format(it) }
        return "fn_${hex.substring(0, 32)}"
    }

    fun isNamedCollectionId(value: String?): Boolean =
        value != null && NAMED_COLLECTION_REGEX.matches(value)

    fun isValidRootId(value: String?): Boolean =
        value != null && ROOT_ID_REGEX.matches(value)

    private fun isValidDeviceId(value: String?): Boolean =
        value != null && DEVICE_ID_REGEX.matches(value)

    /**
     * Strictly allowlists only logical fields (name, collectionId, rootId, available).
     * Drops any local path, drive letter, volume ID, or SAF URI fields.
     */
    fun sanitizeDeviceFolders(raw: JSONObject, maxAllowedMs: Long): JSONObject {
        var updatedAt = raw.optLong("updatedAt", 0L)
        if (updatedAt < 0L) updatedAt = 0L
        if (updatedAt > maxAllowedMs) updatedAt = maxAllowedMs

        val seen = HashSet<String>()
        val cleanFolders = JSONArray()
        val arr = raw.optJSONArray("folders")
        if (arr != null) {
            for (i in 0 until arr.length()) {
                if (cleanFolders.length() >= MAX_FOLDERS_PER_DEVICE) break
                val item = arr.optJSONObject(i) ?: continue
                val name = tryNormalizeName(item.optString("name")) ?: continue
                val collectionId = collectionIdForName(name)
                if (!seen.add(collectionId)) continue
                val rawRoot = item.optString("rootId")
                val rootId = if (isValidRootId(rawRoot)) rawRoot else ""
                val available = if (item.has("available")) item.optBoolean("available", true) else true
                cleanFolders.put(
                    JSONObject()
                        .put("name", name)
                        .put("collectionId", collectionId)
                        .put("rootId", rootId)
                        .put("available", available),
                )
            }
        }
        return JSONObject()
            .put("updatedAt", updatedAt)
            .put("folders", cleanFolders)
    }

    fun mergeCatalog(
        localCatalog: JSONObject?,
        remoteCatalog: JSONObject?,
        revoked: JSONObject?,
        localDeviceId: String,
        nowMs: Long,
    ): JSONObject {
        val maxAllowedMs = nowMs + MAX_FUTURE_SKEW_MS
        val merged = JSONObject()

        fun isRevoked(deviceId: String): Boolean {
            if (revoked == null || deviceId == localDeviceId) return false
            return revoked.optLong(deviceId, 0L) > 0L
        }

        if (localCatalog != null) {
            val keys = localCatalog.keys()
            while (keys.hasNext()) {
                val deviceId = keys.next()
                if (!isValidDeviceId(deviceId) || isRevoked(deviceId)) continue
                val obj = localCatalog.optJSONObject(deviceId) ?: continue
                merged.put(deviceId, sanitizeDeviceFolders(obj, maxAllowedMs))
            }
        }

        if (remoteCatalog != null) {
            val keys = remoteCatalog.keys()
            while (keys.hasNext()) {
                val deviceId = keys.next()
                if (!isValidDeviceId(deviceId) || deviceId == localDeviceId || isRevoked(deviceId)) continue
                val raw = remoteCatalog.optJSONObject(deviceId) ?: continue
                val incoming = sanitizeDeviceFolders(raw, maxAllowedMs)
                val incomingTs = incoming.optLong("updatedAt", 0L)
                val existing = merged.optJSONObject(deviceId)
                if (existing != null) {
                    val oldTs = existing.optLong("updatedAt", 0L)
                    if (incomingTs > oldTs) {
                        merged.put(deviceId, incoming)
                    }
                } else if (merged.length() < MAX_CATALOG_DEVICES) {
                    merged.put(deviceId, incoming)
                }
            }
        }

        return merged
    }

    /**
     * Aggregates all logical folders across non-revoked devices in the Mesh.
     * Automatically omits any folder with 0 bound devices (no ghost entries).
     */
    fun aggregateFolders(
        catalog: JSONObject?,
        directory: JSONObject?,
        localDeviceId: String,
        localDeviceName: String = "",
        localPlatform: String = "android",
    ): List<AggregatedFolder> {
        if (catalog == null || catalog.length() == 0) return emptyList()

        data class Acc(
            var displayName: String,
            var nameUpdatedAt: Long,
            var nameFromSelf: Boolean,
            val devices: MutableList<DeviceBinding>,
        )

        val byCollection = LinkedHashMap<String, Acc>()
        val keys = catalog.keys()
        while (keys.hasNext()) {
            val deviceId = keys.next()
            if (!isValidDeviceId(deviceId)) continue
            val deviceEntry = catalog.optJSONObject(deviceId) ?: continue
            val updatedAt = deviceEntry.optLong("updatedAt", 0L)
            val folders = deviceEntry.optJSONArray("folders") ?: continue
            if (folders.length() == 0) continue

            val isSelf = deviceId == localDeviceId
            val dirEntry = directory?.optJSONObject(deviceId)
            val deviceName = when {
                isSelf && localDeviceName.isNotBlank() -> localDeviceName
                else -> dirEntry?.optString("name").orEmpty().ifBlank { deviceId.take(8) }
            }
            val platform = if (isSelf) {
                localPlatform
            } else {
                dirEntry?.optString("platform").orEmpty().takeIf { it == "android" || it == "windows" } ?: "windows"
            }

            for (i in 0 until folders.length()) {
                val item = folders.optJSONObject(i) ?: continue
                val name = tryNormalizeName(item.optString("name")) ?: continue
                val collectionId = collectionIdForName(name)
                val rawRoot = item.optString("rootId")
                val rootId = if (isValidRootId(rawRoot)) rawRoot else ""
                val available = if (item.has("available")) item.optBoolean("available", true) else true

                val binding = DeviceBinding(deviceId, deviceName, platform, rootId, available, isSelf)
                val acc = byCollection[collectionId]
                if (acc == null) {
                    byCollection[collectionId] = Acc(name, updatedAt, isSelf, mutableListOf(binding))
                } else {
                    acc.devices.add(binding)
                    val chooseIncomingName = (isSelf && !acc.nameFromSelf) ||
                        (!acc.nameFromSelf && (updatedAt > acc.nameUpdatedAt ||
                            (updatedAt == acc.nameUpdatedAt && name < acc.displayName)))
                    if (chooseIncomingName) {
                        acc.displayName = name
                        acc.nameUpdatedAt = updatedAt
                        acc.nameFromSelf = isSelf
                    }
                }
            }
        }

        return byCollection.entries
            .filter { it.value.devices.isNotEmpty() }
            .map { (collectionId, acc) ->
                val sortedDevices = acc.devices.sortedWith(
                    compareByDescending<DeviceBinding> { it.isSelf }
                        .thenBy(String.CASE_INSENSITIVE_ORDER) { it.deviceName }
                        .thenBy { it.deviceId },
                )
                val selfBinding = sortedDevices.firstOrNull { it.isSelf }
                AggregatedFolder(
                    collectionId = collectionId,
                    name = acc.displayName,
                    localBound = selfBinding != null,
                    localAvailable = selfBinding?.available ?: false,
                    localRootId = selfBinding?.rootId.orEmpty(),
                    devices = sortedDevices,
                )
            }
            .sortedWith(
                compareByDescending<AggregatedFolder> { it.localBound }
                    .thenBy(String.CASE_INSENSITIVE_ORDER) { it.name }
                    .thenBy { it.collectionId },
            )
    }
}
