package com.tinyfish.jeekmusic.data.sync

import android.content.Context
import android.util.AtomicFile
import com.tinyfish.jeekmusic.util.AtomicFileCommit
import dagger.hilt.android.qualifiers.ApplicationContext
import org.json.JSONObject
import java.io.File
import java.io.FileNotFoundException
import java.io.IOException
import javax.inject.Inject
import javax.inject.Singleton

internal class LanLedgerException(cause: Exception) : IOException("LAN recovery ledger was not committed; file replacement stopped", cause)

/** The sole disk entry point for lan-owned.json. AtomicFile itself is NOT thread-safe.
 * The service's coroutine gate owns mutations; scanners only receive detached snapshots.
 * No caller holds this monitor while scanning, awaiting coroutines, or taking the settings lock.
 */
@Singleton
class LanSyncLedger internal constructor(private val file: AtomicFile) {
    @Inject constructor(@ApplicationContext context: Context) : this(AtomicFile(File(context.filesDir, "lan-owned.json")))

    @Synchronized fun read(): JSONObject = try {
        JSONObject(AtomicFileCommit.readUtf8(file))
    } catch (e: FileNotFoundException) {
        if (file.baseFile.exists() || File(file.baseFile.path + ".new").exists() || File(file.baseFile.path + ".bak").exists()) throw e
        JSONObject()
    }

    @Synchronized internal fun write(value: JSONObject) {
        try {
            // finishWrite logs rename/close failures without throwing. Stream-write with SHA-256 and
            // verify committed base directly; openRead would delete an uncommitted .new file.
            AtomicFileCommit.writeUtf8AndVerify(file, value.toString(), "Recovery ledger commit verification failed")
        } catch (e: Exception) {
            throw LanLedgerException(e)
        }
    }
}
