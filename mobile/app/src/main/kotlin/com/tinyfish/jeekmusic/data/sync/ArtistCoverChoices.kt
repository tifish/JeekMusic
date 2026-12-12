package com.tinyfish.jeekmusic.data.sync

/** Local track keys stay in Room. Only shared collection references and explicit resets enter the mesh. */
internal class ArtistCoverChoices(private val rows: GroupRows) {
    companion object {
        const val KIND = "artist-cover"
        private const val FOREIGN = "foreign:"
    }

    fun migrate(legacy: Map<String, String>) {
        for ((artist, track) in legacy) {
            val key = GroupUserData.ARTIST_COVER_PREFIX + artist
            if (rows.read(KIND, key) == null) rows.put(KIND, key, track)
        }
    }

    fun set(artist: String, trackKey: String?) {
        rows.put(KIND, GroupUserData.ARTIST_COVER_PREFIX + artist, trackKey.orEmpty(), System.currentTimeMillis())
    }

    fun apply(mutation: GroupMutation, match: (String) -> String?) {
        val reference = mutation.payload?.let { GroupJson.parse(it) as String }
        val local = reference?.let { match(it) ?: FOREIGN + it }
        rows.put(KIND, mutation.key, local.orEmpty())
    }

    fun project(output: MutableMap<String, GroupSeed>, references: Map<String, String>, match: (String) -> String?) {
        var after = ""
        while (true) {
            val page = rows.scan(KIND, after)
            if (page.isEmpty()) return
            for (row in page) {
                after = row.key
                if (row.key.length > 4096 || row.key.any { it.isISOControl() }) continue
                if (row.value.isEmpty()) {
                    output[row.key] = GroupSeed(null, row.cursor)
                    continue
                }
                var key = row.value
                if (key.startsWith(FOREIGN)) {
                    val pending = key.removePrefix(FOREIGN)
                    val local = match(pending)
                    if (local == null) {
                        output[row.key] = GroupSeed(GroupUserData.canonical(pending))
                        continue
                    }
                    key = local
                    rows.put(KIND, row.key, key, row.cursor)
                }
                val reference = references[key] ?: continue
                if (GroupUserData.isCoverReference(reference)) {
                    output[row.key] = GroupSeed(GroupUserData.canonical(reference), row.cursor)
                }
            }
        }
    }
}
