package com.tinyfish.jeekmusic.data.scanner

import android.content.Context
import android.net.Uri
import android.os.ParcelFileDescriptor
import com.tinyfish.jeekmusic.data.db.FolderDao
import com.tinyfish.jeekmusic.data.db.LibraryFolderEntity
import com.tinyfish.jeekmusic.data.db.TrackEntity
import com.tinyfish.jeekmusic.data.library.DocumentTree
import dagger.hilt.android.qualifiers.ApplicationContext
import java.io.File
import java.io.FileInputStream
import java.io.InputStream
import java.util.concurrent.ConcurrentHashMap
import javax.inject.Inject
import javax.inject.Singleton

/**
 * 统一解析音频文件的可读 URI：
 * - MediaStore 已索引（mediaStoreId > 0）→ MediaStore content:// URI
 * - MediaStore 未索引（mediaStoreId <= 0，如 .ape / .wv / .tak / .mpc）→ SAF tree document URI（回退本地 File URI）
 */
@Singleton
class AudioUriResolver @Inject constructor(
    @param:ApplicationContext private val context: Context,
    private val folderDao: FolderDao,
    private val tree: DocumentTree,
) {
    private val folders = ConcurrentHashMap<Long, LibraryFolderEntity>()

    fun updateFolders(list: List<LibraryFolderEntity>) {
        folders.clear()
        for (folder in list) {
            folders[folder.id] = folder
        }
    }

    suspend fun warmUp() {
        updateFolders(folderDao.all())
    }

    suspend fun resolve(track: TrackEntity): Uri {
        if (track.mediaStoreId > 0L) {
            return MediaStoreSource.contentUri(track.volumeName, track.mediaStoreId)
        }
        val folder = folders[track.folderId] ?: folderDao.byId(track.folderId)?.also { folders[it.id] = it }
        return resolveNonMediaStore(folder, track.volumeName, track.relativePath, track.fileName)
    }

    fun resolveSync(track: TrackEntity): Uri {
        if (track.mediaStoreId > 0L) {
            return MediaStoreSource.contentUri(track.volumeName, track.mediaStoreId)
        }
        val folder = folders[track.folderId]
        return resolveNonMediaStore(folder, track.volumeName, track.relativePath, track.fileName)
    }

    fun resolve(audio: MediaStoreAudio, folder: LibraryFolderEntity?): Uri {
        if (audio.mediaStoreId > 0L) {
            return MediaStoreSource.contentUri(audio.volumeName, audio.mediaStoreId)
        }
        if (folder != null) folders[folder.id] = folder
        return resolveNonMediaStore(folder, audio.volumeName, audio.relativePath, audio.fileName)
    }

    private fun resolveNonMediaStore(
        folder: LibraryFolderEntity?,
        volumeName: String,
        relativePath: String,
        fileName: String,
    ): Uri {
        if (folder != null) {
            return tree.documentUri(folder, DocumentTree.fileDocumentId(folder, relativePath, fileName))
        }
        tree.resolveLocalFile(volumeName, relativePath, fileName)?.let { return Uri.fromFile(it) }
        return MediaStoreSource.contentUri(volumeName, 0L)
    }

    fun openFileDescriptor(uri: Uri): ParcelFileDescriptor? {
        if (uri.scheme == "file") {
            val path = uri.path ?: return null
            return runCatching { ParcelFileDescriptor.open(File(path), ParcelFileDescriptor.MODE_READ_ONLY) }.getOrNull()
        }
        val opened = runCatching { context.contentResolver.openFileDescriptor(uri, "r") }.getOrNull()
        if (opened != null) return opened
        return openLocalFileFallback(uri)
    }

    suspend fun openFileDescriptor(track: TrackEntity): ParcelFileDescriptor? {
        val uri = resolve(track)
        return openFileDescriptor(uri)
            ?: tree.resolveLocalFile(track.volumeName, track.relativePath, track.fileName)?.let { file ->
                runCatching { ParcelFileDescriptor.open(file, ParcelFileDescriptor.MODE_READ_ONLY) }.getOrNull()
            }
    }

    fun openFileDescriptorSync(track: TrackEntity): ParcelFileDescriptor? {
        val uri = resolveSync(track)
        return openFileDescriptor(uri)
            ?: tree.resolveLocalFile(track.volumeName, track.relativePath, track.fileName)?.let { file ->
                runCatching { ParcelFileDescriptor.open(file, ParcelFileDescriptor.MODE_READ_ONLY) }.getOrNull()
            }
    }

    suspend fun openInputStream(track: TrackEntity): InputStream? {
        val uri = resolve(track)
        if (uri.scheme == "file") {
            val path = uri.path ?: return null
            return runCatching { FileInputStream(File(path)) }.getOrNull()
        }
        val stream = runCatching { context.contentResolver.openInputStream(uri) }.getOrNull()
        if (stream != null) return stream
        return tree.resolveLocalFile(track.volumeName, track.relativePath, track.fileName)?.let { file ->
            runCatching { FileInputStream(file) }.getOrNull()
        }
    }

    private fun openLocalFileFallback(uri: Uri): ParcelFileDescriptor? {
        if (uri.authority != "com.android.externalstorage.documents") return null
        val docId = runCatching { android.provider.DocumentsContract.getDocumentId(uri) }.getOrNull() ?: return null
        val path = SafPaths.fromTreeDocumentId(docId) ?: return null
        val rel = path.relativePath.trimEnd('/')
        val dir = rel.substringBeforeLast('/', "").let { if (it.isEmpty()) "" else "$it/" }
        val name = rel.substringAfterLast('/')
        val file = tree.resolveLocalFile(path.volumeName, dir, name) ?: return null
        return runCatching { ParcelFileDescriptor.open(file, ParcelFileDescriptor.MODE_READ_ONLY) }.getOrNull()
    }
}
