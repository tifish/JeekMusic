package com.tinyfish.jeekmusic.data.library

import android.content.Context
import android.net.Uri
import android.os.Environment
import android.os.storage.StorageManager
import android.provider.DocumentsContract
import android.util.Log
import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.scanner.SafPaths
import dagger.hilt.android.qualifiers.ApplicationContext
import java.io.File
import javax.inject.Inject
import javax.inject.Singleton

/**
 * 通过用户授权的 SAF 树访问音乐目录中的非媒体文件：.cue、.lrc、封面图片、备份（docs/design.md §4.1）。
 * ExternalStorageProvider 的 documentId 基于路径，所以可以直接拼出子文件的 id，不用逐级查询。
 */
@Singleton
class DocumentTree @Inject constructor(
    @param:ApplicationContext private val context: Context,
    private val fileIndex: com.tinyfish.jeekmusic.data.scanner.LocalFileIndex = com.tinyfish.jeekmusic.data.scanner.LocalFileIndex(context),
) {
    data class Child(val documentId: String, val name: String, val isDirectory: Boolean)

    internal sealed interface ListResult {
        data class Ok(val children: List<Child>) : ListResult
        data object NotFound : ListResult
        data object Failed : ListResult
    }

    internal sealed interface ReadResult {
        data class Ok(val bytes: ByteArray) : ReadResult
        data object NotFound : ReadResult
        data object Failed : ReadResult
    }

    internal val resolver get() = context.contentResolver

    internal fun changed(documentId: String) {
        val path=com.tinyfish.jeekmusic.data.scanner.SafPaths.fromTreeDocumentId(documentId) ?: return
        val volume=context.getSystemService(android.os.storage.StorageManager::class.java).storageVolumes.singleOrNull { it.mediaStoreVolumeName==path.volumeName }?.directory ?: return
        fileIndex.changed(volume,path.relativePath.trimEnd('/'),android.os.FileObserver.CLOSE_WRITE)
    }

    fun list(folder: LibraryFolderEntity, relativePath: String): List<Child> =
        when (val result = listDetailed(folder, relativePath)) {
            is ListResult.Ok -> result.children
            ListResult.NotFound, ListResult.Failed -> emptyList()
        }

    internal fun listDetailed(folder: LibraryFolderEntity, relativePath: String): ListResult {
        val safResult = try {
            val treeUri = Uri.parse(folder.treeUri)
            val children = DocumentsContract.buildChildDocumentsUriUsingTree(treeUri, directoryDocumentId(folder, relativePath))
            val cursor = context.contentResolver.query(
                children,
                arrayOf(
                    DocumentsContract.Document.COLUMN_DOCUMENT_ID,
                    DocumentsContract.Document.COLUMN_DISPLAY_NAME,
                    DocumentsContract.Document.COLUMN_MIME_TYPE,
                ),
                null, null, null,
            )
            if (cursor == null) {
                logWarn("SAF list returned null cursor for ${folder.volumeName}:$relativePath")
                ListResult.Failed
            } else {
                cursor.use { c ->
                    ListResult.Ok(
                        buildList {
                            while (c.moveToNext()) {
                                add(Child(c.getString(0), c.getString(1), c.getString(2) == DocumentsContract.Document.MIME_TYPE_DIR))
                            }
                        },
                    )
                }
            }
        } catch (e: java.io.FileNotFoundException) {
            ListResult.NotFound
        } catch (e: IllegalArgumentException) {
            if (isMissingFileError(e)) ListResult.NotFound else {
                logWarn("SAF list failed for ${folder.volumeName}:$relativePath", e)
                ListResult.Failed
            }
        } catch (e: Throwable) {
            logWarn("SAF list failed for ${folder.volumeName}:$relativePath", e)
            ListResult.Failed
        }
        if (safResult is ListResult.Ok) return safResult
        val fallback = listViaFilesystemFallback(folder, relativePath)
        if (fallback is ListResult.Ok) {
            logWarn("SAF list ${if (safResult is ListResult.NotFound) "not found" else "failed"} for ${folder.volumeName}:$relativePath; recovered via File fallback (${fallback.children.size} items)")
            return fallback
        }
        return safResult
    }

    fun read(folder: LibraryFolderEntity, documentId: String): ByteArray? =
        when (val result = readDetailed(folder, documentId)) {
            is ReadResult.Ok -> result.bytes
            ReadResult.NotFound, ReadResult.Failed -> null
        }

    internal fun readDetailed(folder: LibraryFolderEntity, documentId: String): ReadResult {
        val safResult = try {
            val stream = context.contentResolver.openInputStream(documentUri(folder, documentId))
            if (stream == null) {
                logWarn("SAF read returned null stream for $documentId")
                ReadResult.Failed
            } else {
                ReadResult.Ok(stream.use { it.readBytes() })
            }
        } catch (e: java.io.FileNotFoundException) {
            ReadResult.NotFound
        } catch (e: IllegalArgumentException) {
            if (isMissingFileError(e)) ReadResult.NotFound else {
                logWarn("SAF read failed for $documentId", e)
                ReadResult.Failed
            }
        } catch (e: Throwable) {
            logWarn("SAF read failed for $documentId", e)
            ReadResult.Failed
        }
        if (safResult is ReadResult.Ok) return safResult
        val fallback = readViaFilesystemFallback(folder, documentId, maxBytes = null)
        if (fallback is ReadResult.Ok) {
            logWarn("SAF read ${if (safResult is ReadResult.NotFound) "not found" else "failed"} for $documentId; recovered via File fallback (${fallback.bytes.size} bytes)")
            return fallback
        }
        return safResult
    }

    private fun isMissingFileError(error: Throwable): Boolean {
        var cur: Throwable? = error
        while (cur != null) {
            if (cur is java.io.FileNotFoundException) return true
            val msg = cur.message
            if (msg != null && (msg.contains("Missing file") || msg.contains("FileNotFoundException"))) return true
            cur = cur.cause
        }
        return false
    }

    /** Bound allocation before reading a sync file from another device. */
    fun readLimited(folder: LibraryFolderEntity, documentId: String, maxBytes: Int): ByteArray? {
        val safBytes = try {
            context.contentResolver.openInputStream(documentUri(folder, documentId))?.use { input ->
                readStreamLimited(input, maxBytes)
            }
        } catch (e: Throwable) {
            logWarn("SAF readLimited failed for $documentId", e)
            null
        }
        if (safBytes != null) return safBytes
        return when (val fallback = readViaFilesystemFallback(folder, documentId, maxBytes)) {
            is ReadResult.Ok -> {
                logWarn("SAF readLimited unavailable for $documentId; recovered via File fallback (${fallback.bytes.size} bytes)")
                fallback.bytes
            }
            ReadResult.NotFound, ReadResult.Failed -> null
        }
    }

    private fun hasAllFilesAccess(): Boolean = runCatching { Environment.isExternalStorageManager() }.getOrDefault(false)

    private fun volumeDirectory(volumeName: String): File? = runCatching {
        context.getSystemService(StorageManager::class.java)
            ?.storageVolumes
            ?.singleOrNull { it.mediaStoreVolumeName == volumeName }
            ?.directory
    }.getOrNull()

    private fun listViaFilesystemFallback(folder: LibraryFolderEntity, relativePath: String): ListResult {
        if (!hasAllFilesAccess()) return ListResult.Failed
        val volumeRoot = volumeDirectory(folder.volumeName) ?: return ListResult.Failed
        return listFromDirectory(volumeRoot, folder, relativePath)
    }

    private fun readViaFilesystemFallback(folder: LibraryFolderEntity, documentId: String, maxBytes: Int?): ReadResult {
        if (!hasAllFilesAccess()) return ReadResult.Failed
        val path = SafPaths.fromTreeDocumentId(documentId) ?: return ReadResult.Failed
        val volumeRoot = volumeDirectory(path.volumeName) ?: return ReadResult.Failed
        return readFromDirectory(volumeRoot, path.relativePath.trimEnd('/'), maxBytes)
    }

    private fun logWarn(message: String, error: Throwable? = null) {
        runCatching { if (error != null) Log.w(TAG, message, error) else Log.w(TAG, message) }
    }

    fun documentUri(folder: LibraryFolderEntity, documentId: String): Uri =
        DocumentsContract.buildDocumentUriUsingTree(Uri.parse(folder.treeUri), documentId)

    companion object {
        private const val TAG = "DocumentTree"

        /** App 在每个音乐文件夹根下的目录：备份、在线封面、在线歌词。 */
        const val APP_DIR = ".jeekmusic"

        /** 音乐文件夹根下 `.jeekmusic/<name>/` 的相对路径，用于 [list]。 */
        fun appPath(folder: LibraryFolderEntity, name: String) = "${folder.relativePath}$APP_DIR/$name/"

        /** 歌曲所在目录在 SAF 树中的 documentId（前缀匹配兼容大小写差异，如 music/ 与 Music/）。 */
        fun directoryDocumentId(folder: LibraryFolderEntity, relativePath: String): String {
            val prefix = folder.relativePath
            val rest = when {
                prefix.isEmpty() -> relativePath
                relativePath.startsWith(prefix, ignoreCase = true) -> relativePath.substring(prefix.length)
                else -> relativePath
            }.trimEnd('/')
            return when {
                rest.isEmpty() -> folder.treeDocumentId
                folder.treeDocumentId.endsWith(":") -> folder.treeDocumentId + rest
                else -> "${folder.treeDocumentId.trimEnd('/')}/$rest"
            }
        }

        internal fun readStreamLimited(input: java.io.InputStream, maxBytes: Int): ByteArray? {
            val output = java.io.ByteArrayOutputStream()
            val buffer = ByteArray(16 * 1024)
            while (true) {
                val count = input.read(buffer)
                if (count < 0) break
                if (output.size() + count > maxBytes) return null
                output.write(buffer, 0, count)
            }
            return output.toByteArray()
        }

        /** 在已授所有文件访问权时，按路径逐级（大小写不敏感）定位真实文件/目录，并校验不逃逸卷根。 */
        internal fun resolveCaseInsensitiveFile(volumeRoot: File, relativePath: String): File? {
            val rootCanonical = runCatching { volumeRoot.canonicalFile }.getOrNull() ?: return null
            val trimmed = relativePath.trim('/')
            if (trimmed.isEmpty()) return rootCanonical
            val direct = File(rootCanonical, trimmed)
            val candidate = if (direct.exists()) {
                direct
            } else {
                var current = rootCanonical
                for (segment in trimmed.split('/')) {
                    if (segment.isEmpty() || segment == ".") continue
                    if (segment == "..") return null
                    val exact = File(current, segment)
                    current = when {
                        exact.exists() -> exact
                        else -> current.listFiles()?.firstOrNull { it.name.equals(segment, ignoreCase = true) } ?: return null
                    }
                }
                current
            }
            val canonical = runCatching { candidate.canonicalFile }.getOrNull() ?: return null
            val rootPrefix = rootCanonical.path.trimEnd(File.separatorChar) + File.separatorChar
            return if (canonical.path == rootCanonical.path || canonical.path.startsWith(rootPrefix)) canonical else null
        }

        internal fun listFromDirectory(volumeRoot: File, folder: LibraryFolderEntity, relativePath: String): ListResult {
            val dir = resolveCaseInsensitiveFile(volumeRoot, relativePath) ?: return ListResult.NotFound
            if (!dir.isDirectory) return ListResult.NotFound
            val files = dir.listFiles() ?: return ListResult.Failed
            val dirId = directoryDocumentId(folder, relativePath)
            return ListResult.Ok(files.map { child -> Child(childDocumentId(dirId, child.name), child.name, child.isDirectory) })
        }

        internal fun readFromDirectory(volumeRoot: File, relativePath: String, maxBytes: Int? = null): ReadResult {
            val file = resolveCaseInsensitiveFile(volumeRoot, relativePath) ?: return ReadResult.NotFound
            if (!file.isFile) return ReadResult.NotFound
            if (maxBytes != null && file.length() > maxBytes) return ReadResult.Failed
            return try {
                val bytes = if (maxBytes != null) {
                    file.inputStream().use { readStreamLimited(it, maxBytes) } ?: return ReadResult.Failed
                } else {
                    file.readBytes()
                }
                ReadResult.Ok(bytes)
            } catch (_: Throwable) {
                ReadResult.Failed
            }
        }
    }
}

/** 写入相关的操作单独放在扩展里：只有歌词、封面和备份会写音乐目录（需求 §4.2 文件安全）。 */
fun DocumentTree.findChild(folder: LibraryFolderEntity, parentDocumentId: String, name: String): DocumentTree.Child? =
    listById(folder, parentDocumentId).firstOrNull { it.name == name }

fun DocumentTree.listById(folder: LibraryFolderEntity, parentDocumentId: String): List<DocumentTree.Child> = runCatching {
    val children = DocumentsContract.buildChildDocumentsUriUsingTree(Uri.parse(folder.treeUri), parentDocumentId)
    resolver.query(
        children,
        arrayOf(
            DocumentsContract.Document.COLUMN_DOCUMENT_ID,
            DocumentsContract.Document.COLUMN_DISPLAY_NAME,
            DocumentsContract.Document.COLUMN_MIME_TYPE,
        ),
        null, null, null,
    )?.use { c ->
        buildList { while (c.moveToNext()) add(DocumentTree.Child(c.getString(0), c.getString(1), c.getString(2) == DocumentsContract.Document.MIME_TYPE_DIR)) }
    }.orEmpty()
}.getOrDefault(emptyList())

/** 新建文件或目录，返回新文档的 documentId 和实际文件名（DocumentsProvider 可能自动改名）。 */
fun DocumentTree.create(folder: LibraryFolderEntity, parentDocumentId: String, mimeType: String, name: String): DocumentTree.Child? = runCatching {
    val parent = documentUri(folder, parentDocumentId)
    val uri = DocumentsContract.createDocument(resolver, parent, mimeType, name) ?: return null
    val id = DocumentsContract.getDocumentId(uri)
    val actualName = resolver.query(uri, arrayOf(DocumentsContract.Document.COLUMN_DISPLAY_NAME), null, null, null)
        ?.use { if (it.moveToFirst()) it.getString(0) else null } ?: name
    DocumentTree.Child(id, actualName, mimeType == DocumentsContract.Document.MIME_TYPE_DIR)
}.getOrNull()

fun DocumentTree.write(folder: LibraryFolderEntity, documentId: String, bytes: ByteArray): Boolean = runCatching {
    changed(documentId)
    try { resolver.openOutputStream(documentUri(folder, documentId), "wt")?.use { it.write(bytes) } != null }
    finally { changed(documentId) }
}.getOrDefault(false)

fun DocumentTree.delete(folder: LibraryFolderEntity, documentId: String): Boolean =
    runCatching { changed(documentId);try { DocumentsContract.deleteDocument(resolver, documentUri(folder, documentId)) } finally { changed(documentId) } }.getOrDefault(false)

/** 音乐文件夹根下 `.jeekmusic/<name>/` 的 documentId，没有时创建；失败返回 null。 */
fun DocumentTree.appDirectory(folder: LibraryFolderEntity, name: String): String? {
    val app = findChild(folder, folder.treeDocumentId, DocumentTree.APP_DIR)
        ?: create(folder, folder.treeDocumentId, DocumentsContract.Document.MIME_TYPE_DIR, DocumentTree.APP_DIR)
        ?: return null
    val dir = findChild(folder, app.documentId, name)
        ?: create(folder, app.documentId, DocumentsContract.Document.MIME_TYPE_DIR, name)
        ?: return null
    return dir.documentId
}

/**
 * 写入文件，已存在时覆盖。新建时 mime 用 application/octet-stream：
 * 部分 DocumentsProvider 会按 mime 自作主张地改扩展名（比如给 .lrc 追加 .txt）。
 */
fun DocumentTree.writeFile(folder: LibraryFolderEntity, dirId: String, name: String, bytes: ByteArray): Boolean {
    findChild(folder, dirId, name)?.let { return write(folder, it.documentId, bytes) }
    val created = create(folder, dirId, "application/octet-stream", name) ?: return false
    if (created.name != name || !write(folder, created.documentId, bytes)) {
        delete(folder, created.documentId)
        return false
    }
    return true
}

/** 同一目录下文件的 documentId（ExternalStorageProvider 的 id 基于路径）。 */
fun childDocumentId(dirId: String, name: String) = if (dirId.endsWith(":")) dirId + name else "$dirId/$name"

fun DocumentTree.rename(folder: LibraryFolderEntity, documentId: String, newName: String): Boolean =
    runCatching {
        changed(documentId)
        val renamed=DocumentsContract.renameDocument(resolver, documentUri(folder, documentId), newName) ?: return@runCatching false
        changed(documentId);changed(DocumentsContract.getDocumentId(renamed));true
    }.getOrDefault(false)
