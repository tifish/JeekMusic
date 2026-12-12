package com.tinyfish.jeekmusic.data.cover

import android.content.Context
import android.graphics.Bitmap
import android.graphics.ImageDecoder
import android.net.Uri
import androidx.core.net.toUri
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import com.tinyfish.jeekmusic.data.db.FolderDao
import dagger.hilt.android.qualifiers.ApplicationContext
import java.io.File
import javax.inject.Inject
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.flow
import kotlinx.coroutines.withContext

internal val Context.folderCovers by preferencesDataStore(name = "folder_covers")

internal data class FolderChoice(val value: String?, val image: Uri?, val fallback: Uri?)

internal class FolderCoverStore @Inject constructor(
    @param:ApplicationContext private val context: Context,
    private val folders: FolderDao,
) {
    private val images get() = File(context.filesDir, "folder-covers")

    private suspend fun key(id: Long, path: String) =
        folders.byId(id)?.let { stringPreferencesKey(it.volumeName + ":" + path) }

    private fun imageFile(choice: String?): File? = choice?.takeIf { it.startsWith("image:") }
        ?.removePrefix("image:")?.takeIf { it.startsWith("cover-") && '/' !in it }
        ?.let { File(images, it) }

    fun observe(id: Long, path: String) = flow {
        val preference = key(id, path) ?: return@flow
        context.folderCovers.data.map { prefs ->
            val choice = prefs[preference]
            val hash = prefs[stringPreferencesKey("preview:" + preference.name)]
            val preview = hash?.let { File(images, "mesh-$it") }?.takeIf { it.isFile }?.toUri()
            FolderChoice(choice, if (choice == "shared-image") preview else imageFile(choice)?.takeIf { it.isFile }?.toUri(), preview)
        }.distinctUntilChanged().collect { emit(it) }
    }

    suspend fun select(id: Long, path: String, trackKey: String?, image: Uri?) = withContext(Dispatchers.IO) {
        val preference = requireNotNull(key(id, path))
        val thumbnail = image?.let { copyThumbnail(it) }
        var previous: String? = null
        try {
            context.folderCovers.edit {
                previous = it[preference]
                it[stringPreferencesKey("edit:" + preference.name)] = java.util.UUID.randomUUID().toString()
                it.remove(stringPreferencesKey("preview:" + preference.name))
                it.remove(stringPreferencesKey("applied:" + preference.name))
                when {
                    thumbnail != null -> it[preference] = "image:" + thumbnail.name
                    trackKey != null -> it[preference] = trackKey
                    else -> it.remove(preference)
                }
            }
        } catch (e: java.io.IOException) {
            thumbnail?.delete()
            throw e
        }
        imageFile(previous)?.delete()
        Unit
    }

    // 使用系统选择器的一次性读取权限，按目标大小解码（含 EXIF 方向），私有副本不依赖原图。
    private fun copyThumbnail(uri: Uri): File {
        val source = ImageDecoder.createSource(context.contentResolver, uri)
        val bitmap = ImageDecoder.decodeBitmap(source) { decoder, info, _ ->
            decoder.allocator = ImageDecoder.ALLOCATOR_SOFTWARE
            val width = info.size.width
            val height = info.size.height
            val ratio = 512.0 / maxOf(width, height)
            if (ratio < 1) decoder.setTargetSize(maxOf(1, (width * ratio).toInt()), maxOf(1, (height * ratio).toInt()))
        }
        val file = File.createTempFile("cover-", ".jpg", images.apply { mkdirs() })
        try {
            file.outputStream().use { check(bitmap.compress(Bitmap.CompressFormat.JPEG, 92, it)) }
            return file
        } catch (e: Exception) {
            file.delete()
            throw e
        } finally {
            bitmap.recycle()
        }
    }
}
