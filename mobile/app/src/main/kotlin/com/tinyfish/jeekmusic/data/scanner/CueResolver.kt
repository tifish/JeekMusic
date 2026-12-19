package com.tinyfish.jeekmusic.data.scanner

import android.util.Log
import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.library.DocumentTree
import javax.inject.Inject

data class ResolvedCue(val sheet: CueSheet, val file: CueFile)

/**
 * 为整轨文件找到对应的 CUE（需求 CUE-1、CUE-5、CUE-8，docs/design.md §4.6）。
 */
class CueResolver internal constructor(
    private val listDirectory: (LibraryFolderEntity, String) -> DocumentTree.ListResult,
    private val readDocument: (LibraryFolderEntity, String) -> ByteArray?,
    private val readDocumentLimited: (LibraryFolderEntity, String, Int) -> ByteArray?,
) {
    @Inject constructor(tree: DocumentTree) : this(
        listDirectory = tree::listDetailed,
        readDocument = tree::read,
        readDocumentLimited = tree::readLimited,
    )

    fun isCueAudio(fileName: String): Boolean =
        fileName.substringAfterLast('.', "").lowercase() in CUE_AUDIO

    /**
     * 检查所有支持的整轨音频格式（见 [SupportedFormats.CUE_AUDIO_EXTENSIONS]），且有效时长至少 5 分钟（有内嵌 cuesheet 时不限时长）。
     * MediaStore 偶发对无 SEEKTABLE / 前置大封面的整轨 FLAC 或非 MediaStore 发现的格式返回 durationMs <= 0：
     * - 预筛选阶段（[fallbackDurationMs] == null）允许 durationMs <= 0 进入重检；
     * - 读取标签后优先回退到 [fallbackDurationMs]，若仍缺失但文件体积达到整轨阈值则放行检查外部 .cue。
     */
    fun isCandidate(audio: MediaStoreAudio, fallbackDurationMs: Long? = null): Boolean {
        if (!isCueAudio(audio.fileName)) return false
        val durationMs = effectiveDurationMs(audio, fallbackDurationMs)
        return when {
            durationMs >= MIN_DURATION_MS -> true
            fallbackDurationMs == null && durationMs <= 0L -> true
            durationMs <= 0L && audio.size >= MIN_UNKNOWN_DURATION_BYTES -> true
            else -> false
        }
    }

    /**
     * @param directoryCache 同一次扫描中按目录缓存的子文件列表
     * @param tagsDurationMs TagLib 读出的时长（MediaStore durationMs <= 0 时的回退值）
     */
    fun resolve(
        folder: LibraryFolderEntity,
        audio: MediaStoreAudio,
        embeddedCue: String?,
        directoryCache: MutableMap<String, List<DocumentTree.Child>>,
        explicitCuePaths: List<String> = emptyList(),
        tagsDurationMs: Long? = null,
    ): ResolvedCue? {
        if (!isCueAudio(audio.fileName)) return null

        // 1. 内嵌 cuesheet
        embeddedCue?.takeIf { it.isNotBlank() }?.let { text ->
            val sheet = CueParser.parse(text)
            pick(sheet, audio.fileName, single = true)?.let { return it }
        }
        // LAN manifests bind a CUE to its exact root-relative dependency, including sibling folders.
        // This binding is persisted locally and reused by ordinary scans; supports CUE-5 same-stem fallback.
        for (cuePath in explicitCuePaths) {
            if (!cuePath.startsWith(folder.relativePath, ignoreCase = true)) continue
            val cueDir = cuePath.substringBeforeLast('/', "")
            val id = com.tinyfish.jeekmusic.data.library.childDocumentId(
                DocumentTree.directoryDocumentId(folder, if (cueDir.isEmpty()) "" else "$cueDir/"),
                cuePath.substringAfterLast('/'),
            )
            val text = readDocumentLimited(folder, id, 2_000_000)?.let(CharsetDetector::decode) ?: continue
            val sheet = CueParser.parse(text)
            if (sheet.isPerTrack) continue
            val wanted = audio.relativePath + audio.fileName
            val wantedDir = audio.relativePath.trimEnd('/')
            val wantedStem = audio.fileName.substringBeforeLast('.')
            val resolvedFiles = sheet.files.mapNotNull { file ->
                val normalized = normalizeRelativePath(cueDir, file.name) ?: return@mapNotNull null
                if (!normalized.startsWith(folder.relativePath, ignoreCase = true)) return@mapNotNull null
                file to normalized
            }
            val file = resolvedFiles.singleOrNull { (_, normalized) -> normalized.equals(wanted, ignoreCase = true) }?.first
                ?: resolvedFiles.singleOrNull { (_, normalized) ->
                    val depDir = normalized.substringBeforeLast('/', "")
                    val depName = normalized.substringAfterLast('/')
                    depDir.equals(wantedDir, ignoreCase = true) &&
                        depName.substringBeforeLast('.', depName).equals(wantedStem, ignoreCase = true)
                }?.first
            if (file != null && file.tracks.size >= 2) return ResolvedCue(sheet, file)
        }
        val effectiveDurationMs = effectiveDurationMs(audio, tagsDurationMs)
        if (effectiveDurationMs < MIN_DURATION_MS && !(effectiveDurationMs <= 0L && audio.size >= MIN_UNKNOWN_DURATION_BYTES)) return null

        // 2. 外部 .cue
        val children = directoryCache.getOrPut("${folder.id}:${audio.relativePath}") {
            when (val listed = listDirectory(folder, audio.relativePath)) {
                is DocumentTree.ListResult.Ok -> listed.children
                DocumentTree.ListResult.NotFound -> emptyList()
                DocumentTree.ListResult.Failed -> {
                    runCatching { Log.w(TAG, "Failed to list directory for CUE lookup: ${audio.volumeName}:${audio.relativePath}") }
                    emptyList()
                }
            }
        }
        val cues = children.filter { !it.isDirectory && it.name.endsWith(".cue", ignoreCase = true) }
        if (cues.isEmpty()) return null
        val stem = audio.fileName.substringBeforeLast('.')
        val images = children.count { !it.isDirectory && isCueAudio(it.name) }

        val byName = cues.firstOrNull { it.name.equals(audio.fileName + ".cue", ignoreCase = true) }
            ?: cues.firstOrNull { it.name.substringBeforeLast('.').equals(stem, ignoreCase = true) }
        if (byName != null) read(folder, byName)?.let { sheet -> pick(sheet, audio.fileName, single = true)?.let { return it } }

        // c. 任意 CUE 中 FILE 的文件名去掉扩展名后与音频同名（CUE 里写 .wav、实际是 .flac）
        // d. 目录中只有一个 CUE 和一个整轨文件时直接配对
        for (cue in cues) {
            if (cue == byName) continue
            val sheet = read(folder, cue) ?: continue
            pick(sheet, audio.fileName, single = cues.size == 1 && images == 1)?.let { return it }
        }
        return null
    }

    private fun read(folder: LibraryFolderEntity, cue: DocumentTree.Child): CueSheet? {
        val bytes = readDocument(folder, cue.documentId)
        if (bytes == null) {
            runCatching { Log.w(TAG, "Failed to read CUE document: ${cue.documentId}") }
            return null
        }
        return CueParser.parse(CharsetDetector.decode(bytes))
    }

    /** 在 CUE 中找到与音频文件对应的 FILE 段；[single] 为 true 时，只有一个 FILE 段也算匹配。 */
    private fun pick(sheet: CueSheet, fileName: String, single: Boolean): ResolvedCue? {
        if (sheet.isPerTrack) return null
        val stem = fileName.substringBeforeLast('.')
        val file = sheet.files.firstOrNull { it.name.substringAfterLast('/').substringAfterLast('\\').equals(fileName, ignoreCase = true) }
            ?: sheet.files.firstOrNull { it.name.substringAfterLast('/').substringAfterLast('\\').substringBeforeLast('.').equals(stem, ignoreCase = true) }
            ?: sheet.files.singleOrNull()?.takeIf { single }
            ?: return null
        return if (file.tracks.size >= 2) ResolvedCue(sheet, file) else null
    }

    private fun normalizeRelativePath(baseDir: String, rawRef: String): String? {
        val cleaned = rawRef.replace('\\', '/')
        if (cleaned.startsWith('/') || cleaned.contains(':')) return null
        val parts = mutableListOf<String>()
        for (part in (if (baseDir.isEmpty()) cleaned else "$baseDir/$cleaned").split('/')) {
            when (part) {
                "", "." -> Unit
                ".." -> if (parts.isEmpty()) return null else parts.removeAt(parts.lastIndex)
                else -> parts += part
            }
        }
        return parts.joinToString("/").takeIf { it.isNotEmpty() }
    }

    private fun effectiveDurationMs(audio: MediaStoreAudio, fallbackDurationMs: Long?): Long =
        audio.durationMs.takeIf { it > 0L } ?: fallbackDurationMs?.takeIf { it > 0L } ?: 0L

    companion object {
        private const val TAG = "CueResolver"
        private val CUE_AUDIO = SupportedFormats.CUE_AUDIO_EXTENSIONS
        private const val MIN_DURATION_MS = 5 * 60_000L
        private const val MIN_UNKNOWN_DURATION_BYTES = 20L * 1024 * 1024
    }
}
