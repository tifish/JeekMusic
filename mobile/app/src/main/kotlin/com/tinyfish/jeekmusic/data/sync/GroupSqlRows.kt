package com.tinyfish.jeekmusic.data.sync

import com.tinyfish.jeekmusic.data.db.JeekDatabase
import org.json.JSONObject

/** Raw operations participate in the caller's Room transaction; never use a second database connection. */
internal class GroupSqlRows(private val database: JeekDatabase) : GroupRows {
    private val db get()=database.openHelper.writableDatabase
    override fun read(kind: String,key: String): String? = db.query("SELECT value FROM sync_group_row WHERE kind=? AND `key`=?",arrayOf(kind,key)).use { if(it.moveToFirst())it.getString(0) else null }
    private fun quota(rowDelta: Long,byteDelta: Long) {
        var stored=read("quota","global")
        if(stored==null) {
            val actual=db.query("SELECT COUNT(*),COALESCE(SUM(length(CAST(value AS BLOB))+length(CAST(kind AS BLOB))+length(CAST(`key` AS BLOB))),0) FROM sync_group_row WHERE kind<>'quota'").use { it.moveToFirst();it.getLong(0) to it.getLong(1) }
            stored=JSONObject().put("rows",actual.first).put("bytes",actual.second).toString()
            db.execSQL("INSERT INTO sync_group_row(kind,`key`,value,cursor) VALUES('quota','global',?,0)",arrayOf(stored))
        }
        val quota=JSONObject(stored)
        val count=quota.getLong("rows")+rowDelta;val bytes=quota.getLong("bytes")+byteDelta
        if(count < 0 || bytes < 0)throw GroupSyncException("storage_accounting")
        db.execSQL("UPDATE sync_group_row SET value=? WHERE kind='quota' AND `key`='global'",arrayOf(JSONObject().put("rows",count).put("bytes",bytes).toString()))
    }
    override fun put(kind: String,key: String,value: String,cursor: Long) {
        val bytes=value.toByteArray(Charsets.UTF_8).size
        if(kind=="quota" || bytes>2_000_000)throw GroupSyncException("row_budget")
        val old=read(kind,key)
        quota(if(old==null)1 else 0,bytes.toLong()-(old?.toByteArray(Charsets.UTF_8)?.size ?: 0)+(if(old==null)kind.toByteArray(Charsets.UTF_8).size+key.toByteArray(Charsets.UTF_8).size else 0))
        db.execSQL("INSERT INTO sync_group_row(kind,`key`,value,cursor) VALUES(?,?,?,?) ON CONFLICT(kind,`key`) DO UPDATE SET value=excluded.value,cursor=excluded.cursor",arrayOf<Any>(kind,key,value,cursor))
    }
    override fun delete(kind: String,key: String) {
        check(kind!="quota")
        val old=read(kind,key) ?: return;quota(-1,-old.toByteArray(Charsets.UTF_8).size.toLong()-kind.toByteArray(Charsets.UTF_8).size-key.toByteArray(Charsets.UTF_8).size)
        db.execSQL("DELETE FROM sync_group_row WHERE kind=? AND `key`=?",arrayOf(kind,key))
    }
    private fun deleteRange(where: String, vararg args: String) {
        val totals = db.query(
            "SELECT COUNT(*),COALESCE(SUM(length(CAST(value AS BLOB))+length(CAST(kind AS BLOB))+length(CAST(`key` AS BLOB))),0) " +
                "FROM sync_group_row WHERE $where", args,
        ).use { it.moveToFirst(); it.getLong(0) to it.getLong(1) }
        if (totals.first == 0L) return
        quota(-totals.first, -totals.second)
        db.execSQL("DELETE FROM sync_group_row WHERE $where", args)
    }

    /** 只读预检是否存在待清理的旧组或旧版本特征缓存，避免常规冷启动无故开启写事务。 */
    internal fun hasRetiredCaches(): Boolean {
        val metaRaw = read("meta", "mesh") ?: return false
        val meta = JSONObject(metaRaw)
        read("meta", "active")?.let { raw ->
            val old = JSONObject(raw)
            val id = old.optString("groupId")
            if (id.isNotEmpty() && id != MeshReplica.MESH_GROUP_ID && old.optString("incarnation") == meta.getString("incarnation") &&
                canRetireGroup(id)
            ) return true
        }
        val kinds = "kind IN ('register:mesh','projection:mesh','apply:mesh')"
        db.query("SELECT DISTINCT `key` FROM sync_group_row WHERE $kinds AND `key` GLOB 'features:*'").use { cursor ->
            while (cursor.moveToNext()) {
                if (GroupUserData.isObsoleteAnalysis(cursor.getString(0))) return true
            }
        }
        return false
    }

    /** Runs in the initialization transaction, after mesh migration and before the first exchange. */
    internal fun pruneRetiredCaches() {
        val meta = JSONObject(checkNotNull(read("meta", "mesh")))
        read("meta", "active")?.let { raw ->
            val old = JSONObject(raw)
            val id = old.optString("groupId")
            if (id.isNotEmpty() && id != MeshReplica.MESH_GROUP_ID && old.optString("incarnation") == meta.getString("incarnation") &&
                canRetireGroup(id)
            ) {
                var after = ""
                while (true) {
                    val headers = scan("snapshot-header", after)
                    if (headers.isEmpty()) break
                    for (header in headers) {
                        after = header.key
                        if (JSONObject(header.value).optString("groupId") != id) continue
                        deleteRange("kind=?", "snapshot:${header.key}")
                        delete("snapshot-header", header.key)
                    }
                }
                for (name in listOf("register", "projection", "apply", "journal", "member", "snapshot-owner")) {
                    deleteRange("kind=?", "$name:$id")
                }
                deleteRange("kind>=? AND kind<?", "origin:$id:", "origin:$id:\uffff")
                delete("meta", "active")
            }
        }
        val kinds = "kind IN ('register:mesh','projection:mesh','apply:mesh')"
        val obsolete = mutableListOf<String>()
        db.query("SELECT DISTINCT `key` FROM sync_group_row WHERE $kinds AND `key` GLOB 'features:*'").use { cursor ->
            while (cursor.moveToNext()) {
                val key = cursor.getString(0)
                if (GroupUserData.isObsoleteAnalysis(key)) obsolete += key
            }
        }
        if (obsolete.isEmpty()) return
        for (batch in obsolete.chunked(200)) {
            deleteRange("$kinds AND `key` IN (" + batch.joinToString(",") { "?" } + ")", *batch.toTypedArray())
        }
        meta.put("registerCount", count("register:mesh"))
        meta.remove("cacheBytes") // Recount after bulk deletion in the startup transaction.
        put("meta", "mesh", meta.toString())
    }

    private fun canRetireGroup(id: String): Boolean {
        db.query("""
            SELECT old.`key` FROM sync_group_row AS old WHERE old.kind=?
            AND NOT EXISTS (SELECT 1 FROM sync_group_row AS live WHERE live.kind='register:mesh' AND live.`key`=old.`key`)
        """, arrayOf("register:$id")).use { cursor ->
            while (cursor.moveToNext()) if (!GroupUserData.isObsoleteAnalysis(cursor.getString(0))) return false
        }
        return true
    }

    private fun utf8ByteLength(s: String): Int {
        var count = 0
        var i = 0
        val len = s.length
        while (i < len) {
            val c = s[i].code
            when {
                c < 0x80 -> count += 1
                c < 0x800 -> count += 2
                c in 0xD800..0xDBFF && i + 1 < len && s[i + 1].code in 0xDC00..0xDFFF -> {
                    count += 4
                    i++
                }
                else -> count += 3
            }
            i++
        }
        return count
    }

    private fun readPage(sql: String,args: Array<Any>,limit: Int): List<GroupRow> {
        if(limit !in 1..201)throw GroupSyncException("batch_limit")
        val result=mutableListOf<GroupRow>();var bytes=0
        db.query(sql,args+limit).use { cursor -> while(cursor.moveToNext()) {
            val value=cursor.getString(1);val length=utf8ByteLength(value)
            if(result.isNotEmpty() && bytes+length>1_048_576)break
            result+=GroupRow(cursor.getString(0),value,cursor.getLong(2));bytes+=length
        } }
        return result
    }
    override fun page(kind: String,after: Long,through: Long,limit: Int)=readPage(
        "SELECT `key`,value,cursor FROM sync_group_row WHERE kind=? AND cursor>? AND cursor<=? ORDER BY cursor,`key` LIMIT ?",arrayOf(kind,after,through),limit)
    override fun scan(kind: String,afterKey: String,limit: Int)=readPage(
        "SELECT `key`,value,cursor FROM sync_group_row WHERE kind=? AND `key`>? ORDER BY `key` LIMIT ?",arrayOf(kind,afterKey),limit)
    override fun count(kind: String)=db.query("SELECT COUNT(*) FROM sync_group_row WHERE kind=?",arrayOf(kind)).use { it.moveToFirst();it.getLong(0) }
}
