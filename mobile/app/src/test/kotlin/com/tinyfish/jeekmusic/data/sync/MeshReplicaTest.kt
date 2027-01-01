package com.tinyfish.jeekmusic.data.sync

import com.tinyfish.jeekmusic.SharedCases
import com.tinyfish.jeekmusic.objects
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class MeshReplicaTest {
    private class MemoryRows : GroupRows {
        private val rows = mutableMapOf<Pair<String, String>, GroupRow>()
        override fun read(kind: String, key: String) = rows[kind to key]?.value
        override fun put(kind: String, key: String, value: String, cursor: Long) { rows[kind to key] = GroupRow(key, value, cursor) }
        override fun delete(kind: String, key: String) { rows.remove(kind to key) }
        override fun page(kind: String, after: Long, through: Long, limit: Int) =
            rows.filter { it.key.first == kind && it.value.cursor > after && it.value.cursor <= through }
                .values.sortedWith(compareBy({ it.cursor }, { it.key })).take(limit)
        override fun scan(kind: String, afterKey: String, limit: Int) =
            rows.filter { it.key.first == kind && it.key.second > afterKey }.values.sortedBy { it.key }.take(limit)
        override fun count(kind: String) = rows.count { it.key.first == kind }.toLong()
    }

    private fun syncPair(a: MeshReplica, b: MeshReplica) {
        val infoB = b.info()
        val idB = infoB.getString("deviceId")
        val incB = infoB.getString("incarnation")
        val cursor = a.readPeerCursor(idB)
        var pullSeq = if (cursor.remoteIncarnation == incB) cursor.pullSeq else 0L
        var pushSeq = if (cursor.remoteIncarnation == incB) cursor.pushSeq else 0L

        while (true) {
            val page = b.pullPage(pullSeq)
            val arr = page.getJSONArray("rows")
            val list = List(arr.length()) { GroupSyncContract.readMutation(arr.getJSONObject(it).getJSONObject("mutation")) }
            if (list.isNotEmpty()) a.mergeIncoming(list)
            pullSeq = page.getLong("next")
            if (!page.getBoolean("hasMore")) break
        }
        while (true) {
            val page = a.pullPage(pushSeq)
            val arr = page.getJSONArray("rows")
            val list = List(arr.length()) { GroupSyncContract.readMutation(arr.getJSONObject(it).getJSONObject("mutation")) }
            if (list.isNotEmpty()) b.mergeIncoming(list)
            pushSeq = page.getLong("next")
            if (!page.getBoolean("hasMore")) break
        }
        a.savePeerCursor(idB, incB, pullSeq, pushSeq)
    }

    @Test
    fun folderArtUsesCurrentMappingAndKeepsMissingTracksAndResets() {
        val map = FolderArtMapping(JSONObject("""{"rootId":"pc","collectionId":"shared","volume":"primary","relative":"Music/Phone/","selection":["A/Live"]}"""))
        val prefix = "folder-cover:collection:shared/"
        assertEquals("primary:Music/Phone/", map.resolve(prefix))
        assertEquals("primary:Music/Phone/A/", map.resolve(prefix + "A/"))
        assertEquals("primary:Music/Phone/A/Live/CD/", map.resolve(prefix + "A/Live/CD/"))
        assertNull(map.resolve(prefix + "B/Live/"))
        assertNull(map.resolve(prefix + "A/Live2/"))
        assertNull(map.resolve(prefix + "A/Live/../"))
        assertNull(map.resolve("folder-cover:collection:other/A/Live/"))
        val pc = MeshReplica(MemoryRows()) { 1000L }
        val phone = MeshReplica(MemoryRows()) { 2000L }
        pc.ensureInitialized("pc")
        phone.ensureInitialized("phone")
        val payload = """{"image":"YWJj","track":"B/曲.mp3#02"}"""
        pc.capture(mapOf(prefix to GroupSeed(payload)))
        phone.capture(emptyMap())
        syncPair(phone, pc)
        phone.projected(emptyMap(), phone.pendingApply())
        val seen = mutableListOf<GroupRow>()
        phone.folderRegisters { seen += it }
        assertEquals(payload, GroupSyncContract.readMutation(JSONObject(seen.single().value)).payload)
        val legacy = phone.pullPage(0, includeFolderCovers = false)
        assertEquals(0, legacy.getJSONArray("rows").length())
        assertEquals(1L, legacy.getLong("next"))
        phone.capture(mapOf(prefix to GroupSeed(null)))
        syncPair(phone, pc)
        assertNull(pc.pendingApply().single().payload)
    }

    @Test
    fun coverWaitsForMappingAndResetSurvivesMigration() {
        val reference = "collection:shared/专辑/音乐.flac#02"
        val key = "artist-cover:歌手"
        val pc = MeshReplica(MemoryRows()) { 1000L }
        val rows = MemoryRows()
        val phone = MeshReplica(rows) { 2000L }
        pc.ensureInitialized("pc-a")
        phone.ensureInitialized("phone")
        val covers = ArtistCoverChoices(rows)
        covers.migrate(mapOf("private" to "local"))
        fun projection(mapped: Boolean) = mutableMapOf<String, GroupSeed>().also { seeds ->
            val references = mutableMapOf("local" to "device:phone/local:song")
            if (mapped) references["phone-track"] = reference
            covers.project(seeds, references) { if (mapped && it == reference) "phone-track" else null }
        }
        assertTrue(projection(false).isEmpty())
        pc.capture(mapOf(key to GroupSeed(GroupUserData.canonical(reference))))
        syncPair(pc, phone)
        val pending = phone.pendingApply()
        val choice = pending.single()
        assertEquals(choice.payload, GroupUserData.flatten(GroupUserData.materialize(pending, 1)).getValue(key).payload)
        covers.apply(choice) { null }
        assertEquals("foreign:$reference", rows.read(ArtistCoverChoices.KIND, key))
        phone.projected(projection(false), pending)
        val head = phone.info().getLong("head")
        phone.capture(projection(true))
        assertEquals("phone-track", rows.read(ArtistCoverChoices.KIND, key))
        phone.capture(projection(false))
        assertEquals(head, phone.info().getLong("head"))

        covers.set("歌手", null)
        phone.capture(projection(false))
        syncPair(pc, phone)
        assertNull(pc.pendingApply().single().payload)
        covers.migrate(mapOf("歌手" to "stale"))
        assertEquals("", rows.read(ArtistCoverChoices.KIND, key))
        assertEquals("local", rows.read(ArtistCoverChoices.KIND, "artist-cover:private"))
    }

    @Test
    fun replayUsesMarkersAndAppliesLargeCachesAlongsideArtistCoversInBoundedPages() {
        val rows = MemoryRows()
        val mesh = MeshReplica(rows) { 1000L }
        mesh.ensureInitialized("phone")
        val payload = GroupUserData.canonical(JSONObject().put("analyzer_version", 7).put("size", 1)
            .put("duration_ms", 2).put("start_ms", 0).put("features", JSONObject().put("data", "a".repeat(360_000))))
        val keys = (1..3).map { GroupUserData.tupleKey("features", "collection:music/$it.mp3", "7:1:2:0") }
        mesh.capture(keys.associateWith { GroupSeed(payload) })
        mesh.reapplyCaches()
        for (key in keys) assertEquals("", rows.read("apply:mesh", key))
        val cover = GroupMutation("mesh", 1, "artist-cover:周深", GroupVersion(GroupClock(10, 0), "pc", "inc", 1),
            GroupUserData.canonical("collection:music/1.mp3"))
        mesh.mergeIncoming(listOf(cover))
        val first = mesh.pendingApply()
        assertEquals(3, first.size)
        assertEquals(cover, first.first())
        assertEquals(payload, first[1].payload)
        mesh.projected(emptyMap(), first)
        assertEquals(payload, mesh.pendingApply().single().payload)
    }

    @Test
    fun legacyPagesAdvancePastCoversAndIngressRejectsLocalPaths() {
        val mesh = MeshReplica(MemoryRows()) { 1000L }
        mesh.ensureInitialized("phone")
        mesh.capture(mapOf("artist-cover:" to GroupSeed(null), "offset:x" to GroupSeed("42")))
        val legacy = mesh.pullPage(0, 1, includeArtistCovers = false)
        assertEquals(0, legacy.getJSONArray("rows").length())
        assertTrue(legacy.getBoolean("hasMore"))
        assertEquals(1, mesh.pullPage(legacy.getLong("next"), includeArtistCovers = false).getJSONArray("rows").length())
        assertEquals(2, mesh.pullPage(0).getJSONArray("rows").length())
        for (path in listOf("device:x/local:song", "collection:abc/../song", "collection:C:/music/song")) {
            val bad = GroupMutation("mesh", 1, "artist-cover:abc", GroupVersion(GroupClock(1, 0), "pc", "inc", 1),
                GroupUserData.canonical(path))
            assertThrows(GroupSyncException::class.java) { mesh.mergeIncoming(listOf(bad)) }
        }
    }

    @Test
    fun triangleMeshConvergesQuietlyAndMigratesLegacyGroup() {
        var clock = 1000L
        val rowsA = MemoryRows()
        rowsA.put(
            "meta",
            "active",
            JSONObject()
                .put("groupId", "legacy1")
                .put("incarnation", "inc-a")
                .put("nextOrigin", 1)
                .put("clockMs", 777)
                .put("clockCounter", 0)
                .put("seeded", true)
                .toString(),
        )
        val legacyMutation = GroupMutation(
            "legacy1",
            1,
            "offset:collection:c1/s.flac",
            GroupVersion(GroupClock(777, 0), "phone-a", "inc-a", 1),
            "15",
        )
        rowsA.put("register:legacy1", legacyMutation.key, GroupSyncContract.writeMutation(legacyMutation).toString(), 1)
        rowsA.put("projection:legacy1", legacyMutation.key, JSONObject().put("payload", "15").toString())

        val a = MeshReplica(rowsA) { clock += 10; clock }
        val b = MeshReplica(MemoryRows()) { clock += 10; clock }
        val c = MeshReplica(MemoryRows()) { clock += 10; clock }
        a.ensureInitialized("phone-a")
        b.ensureInitialized("pc-b", "inc-b")
        c.ensureInitialized("pc-c", "inc-c")

        b.capture(mapOf(GroupUserData.tupleKey("tag", "collection:c1/s.flac", "MOOD") to GroupSeed("\"CALM\"", 888)))

        syncPair(a, b)
        syncPair(b, c)
        syncPair(c, a)

        val headA = a.info().getLong("head")
        val headB = b.info().getLong("head")
        val headC = c.info().getLong("head")
        syncPair(a, b); syncPair(b, c); syncPair(c, a)
        assertEquals(headA, a.info().getLong("head"))
        assertEquals(headB, b.info().getLong("head"))
        assertEquals(headC, c.info().getLong("head"))

        val rowsC = c.pullPage(0).getJSONArray("rows")
        assertEquals(2, rowsC.length())
        val offsetMutation = List(rowsC.length()) { GroupSyncContract.readMutation(rowsC.getJSONObject(it).getJSONObject("mutation")) }
            .single { it.key == "offset:collection:c1/s.flac" }
        assertEquals(777L, offsetMutation.version.clock.physicalMs)
        assertEquals("15", offsetMutation.payload)
    }

    @Test
    fun bindingCopiesHistoryWithoutMakingItANewEditOrDeletingItsSource() {
        val rows = MemoryRows()
        val replica = MeshReplica(rows) { 9000L }
        replica.ensureInitialized("phone-a", "inc-a")
        val source = GroupUserData.tupleKey("tag", "device:phone-a/local:song", "MOOD")
        val target = GroupUserData.tupleKey("tag", "collection:shared/song.flac", "MOOD")
        replica.capture(mapOf(source to GroupSeed("\"SPORT\"", 10), target to GroupSeed("\"NON_SPORT\"", 30)))
        val actual = mapOf(target to GroupSeed("\"SPORT\"", 10))
        replica.rebindReferences({ if (it == "device:phone-a/local:song") "collection:shared/song.flac" else it }, actual)
        replica.capture(actual)
        assertEquals("\"NON_SPORT\"", replica.pendingApply().single { it.key == target }.payload)
        assertNotNull(rows.read("register:mesh", source))
        assertNull(rows.read("projection:mesh", source))
    }

    @Test
    fun sharedBusinessIngressAndFingerprintsMatchCrossPlatformVectors() {
        val business = SharedCases.load("sync-group-business.json")
        for (row in business.getJSONArray("invalid").objects()) {
            val mutation = GroupMutation(MeshReplica.MESH_GROUP_ID, 1, row.getString("key"), GroupVersion(GroupClock(1, 0), "pc-a", "inc-a", 1), row.getString("payload"))
            assertThrows(Exception::class.java) { GroupUserData.materialize(listOf(mutation), 2) }
        }
        val seeds = GroupUserData.flatten(business.getJSONObject("cacheState"))
        assertEquals(3, seeds.size)
        val mutations = seeds.entries.mapIndexed { index, entry ->
            GroupMutation(MeshReplica.MESH_GROUP_ID, 1, entry.key, GroupVersion(GroupClock(entry.value.editedAtMs, 0), "pc-a", "inc-a", index + 1L), entry.value.payload)
        }
        val actual = GroupUserData.flatten(GroupUserData.materialize(mutations, 500))
        assertEquals(seeds.mapValues { it.value.payload }, actual.mapValues { it.value.payload })
        assertTrue(seeds.keys.none(GroupUserData::deletesWhenMissing))

        val transcript = SharedCases.load("sync-group-transcript.json")
        for (row in transcript.getJSONArray("fingerprints").objects()) {
            assertEquals(row.getString("expected"), MeshReplica.fingerprint(GroupSyncContract.readMutation(row.getJSONObject("mutation"))))
        }
    }

    @Test
    fun canonicalValuesUseUtf16TupleLengthsAndExcludeLegacyTimestamps() {
        val reference = "collection:music/曲目🎵.flac"
        val state = JSONObject("""{"playlists":[{"uid":"list-a","name":"<test>/曲目🎵","items":[],"updated_at":1}],"tag_overrides":{}}""")
        state.getJSONObject("tag_overrides").put(reference, JSONObject().put("MOOD", JSONObject().put("value", "SPORT").put("updated_at", 1)))
        val seeds = GroupUserData.flatten(state)
        assertTrue(seeds.containsKey(GroupUserData.tupleKey("tag", reference, "MOOD")))
        assertFalse(seeds.getValue("playlist:list-a").payload!!.contains("updated_at"))
        val mutations = seeds.entries.mapIndexed { index, entry ->
            GroupMutation(MeshReplica.MESH_GROUP_ID, 1, entry.key, GroupVersion(GroupClock(1, 0), "pc-a", "inc-a", index + 1L), entry.value.payload)
        }
        val restored = GroupUserData.flatten(GroupUserData.materialize(mutations, 200))
        assertEquals(seeds.mapValues { it.value.payload }, restored.mapValues { it.value.payload })
    }

    @Test
    fun unchangedCaptureUsesSingleScanWithoutPerKeyProjectionReads() {
        var projectionReads = 0
        val rows = object : GroupRows {
            private val backing = MemoryRows()
            override fun read(kind: String, key: String): String? {
                if (kind.startsWith("projection:")) projectionReads++
                return backing.read(kind, key)
            }
            override fun put(kind: String, key: String, value: String, cursor: Long) = backing.put(kind, key, value, cursor)
            override fun delete(kind: String, key: String) = backing.delete(kind, key)
            override fun page(kind: String, after: Long, through: Long, limit: Int) = backing.page(kind, after, through, limit)
            override fun scan(kind: String, afterKey: String, limit: Int) = backing.scan(kind, afterKey, limit)
            override fun count(kind: String) = backing.count(kind)
        }
        val replica = MeshReplica(rows) { 9000L }
        replica.ensureInitialized("phone-a", "inc-a")
        val seeds = (0 until 500).associate { i -> "offset:song-${i.toString().padStart(4, '0')}" to GroupSeed(i.toString(), i.toLong()) }.toMutableMap()
        replica.capture(seeds)
        assertEquals(500L, replica.info().getLong("head"))

        projectionReads = 0
        replica.capture(seeds)
        assertEquals(0, projectionReads)
        assertEquals(500L, replica.info().getLong("head"))

        seeds["offset:song-0010"] = GroupSeed("9999", 2000L)
        seeds.remove("offset:song-0020")
        replica.capture(seeds)
        assertEquals(0, projectionReads)
        assertEquals(502L, replica.info().getLong("head"))
        var writes = 0
        val countingRows = object : GroupRows {
            private val backing = MemoryRows()
            override fun read(kind: String, key: String) = backing.read(kind, key)
            override fun put(kind: String, key: String, value: String, cursor: Long) {
                writes++
                backing.put(kind, key, value, cursor)
            }
            override fun delete(kind: String, key: String) {
                writes++
                backing.delete(kind, key)
            }
            override fun page(kind: String, after: Long, through: Long, limit: Int) = backing.page(kind, after, through, limit)
            override fun scan(kind: String, afterKey: String, limit: Int) = backing.scan(kind, afterKey, limit)
            override fun count(kind: String) = backing.count(kind)
        }
        val steady = MeshReplica(countingRows) { 9000L }
        assertTrue(steady.needsCachePreparation())
        steady.ensureInitialized("phone-a", "inc-a")
        steady.prepareCacheStorage()
        assertFalse(steady.needsCachePreparation())
        val featureKey = GroupUserData.tupleKey("features", "collection:c1/s.flac", "7:1:2:0")
        val featureSeeds = mapOf(
            featureKey to GroupSeed("""{"analyzer_version":7,"duration_ms":2,"features":{},"size":1,"start_ms":0}""", 10L),
            "offset:collection:c1/s.flac" to GroupSeed("15", 10L),
        )
        steady.capture(featureSeeds)
        writes = 0
        steady.capture(featureSeeds)
        assertEquals("No-op steady-state capture must perform zero writes", 0, writes)
    }

    @Test
    fun cacheTrackMatchesToleratesWholeFileVbrDurationDriftWhileProtectingCueSubtracks() {
        assertTrue(SyncService.cacheTrackMatches(8_078_104L, 336_509L, 0L, isCue = false, 8_078_104L, 403_805L, 0L))
        assertFalse(SyncService.cacheTrackMatches(8_078_104L, 336_509L, 0L, isCue = false, 8_078_105L, 336_509L, 0L))
        assertFalse(SyncService.cacheTrackMatches(8_078_104L, 336_509L, 0L, isCue = false, 8_078_104L, 336_509L, 426L))

        assertTrue(SyncService.cacheTrackMatches(334_579_648L, 542_000L, 34_426L, isCue = true, 334_579_648L, 542_800L, 34_426L))
        assertFalse(SyncService.cacheTrackMatches(334_579_648L, 542_000L, 34_426L, isCue = true, 334_579_648L, 544_000L, 34_426L))
        assertFalse(SyncService.cacheTrackMatches(334_579_648L, 542_000L, 34_426L, isCue = true, 334_579_648L, 542_000L, 34_500L))
    }

    @Test
    fun materializeCacheBatchSeparatesMultiRegisterLanguageMutationsAndKeepsMatchingFeatures() {
        val pc = MeshReplica(MemoryRows()) { 1000L }
        val phone = MeshReplica(MemoryRows()) { 2000L }
        pc.ensureInitialized("pc")
        phone.ensureInitialized("phone")

        val refAuto4 = "collection:c1/multi-auto.mp3"
        val refBoth4 = "collection:c1/multi-both.mp3"
        fun langPayload(source: String, lang: String, conf: Double?, size: Long, durationMs: Long): String =
            GroupUserData.canonical(
                JSONObject()
                    .put("source", source)
                    .put("state", "known")
                    .put("languages", org.json.JSONArray().put(lang))
                    .put("confidence", conf ?: JSONObject.NULL)
                    .put("size", size)
                    .put("duration_ms", durationMs)
                    .put("start_ms", 0L),
            )

        fun featurePayload(size: Long, durationMs: Long, bpm: Double): String =
            GroupUserData.canonical(
                JSONObject()
                    .put("analyzer_version", 7)
                    .put("size", size)
                    .put("duration_ms", durationMs)
                    .put("start_ms", 0L)
                    .put("features", JSONObject().put("bpm", bpm)),
            )

        // Four AUTO language registers for the same track (2 sizes x 2 cross-platform MP3 durations),
        // plus 2 AUTO + 2 MANUAL registers for another track, and 2 feature registers (current + stale size).
        pc.capture(
            mapOf(
                GroupUserData.tupleKey("language", refAuto4, "AUTO:6729935:167758:0") to GroupSeed(langPayload("AUTO", "zh", 0.98, 6729935L, 167758L), 100L),
                GroupUserData.tupleKey("language", refAuto4, "AUTO:6729935:167784:0") to GroupSeed(langPayload("AUTO", "zh", 0.95, 6729935L, 167784L), 101L),
                GroupUserData.tupleKey("language", refAuto4, "AUTO:6730026:167758:0") to GroupSeed(langPayload("AUTO", "en", 0.90, 6730026L, 167758L), 102L),
                GroupUserData.tupleKey("language", refAuto4, "AUTO:6730026:167784:0") to GroupSeed(langPayload("AUTO", "en", 0.89, 6730026L, 167784L), 103L),
                GroupUserData.tupleKey("language", refBoth4, "AUTO:8048326:193968:0") to GroupSeed(langPayload("AUTO", "zh", 0.96, 8048326L, 193968L), 104L),
                GroupUserData.tupleKey("language", refBoth4, "AUTO:8048326:193992:0") to GroupSeed(langPayload("AUTO", "zh", 0.94, 8048326L, 193992L), 105L),
                GroupUserData.tupleKey("language", refBoth4, "MANUAL:8048326:193968:0") to GroupSeed(langPayload("MANUAL", "zh", null, 8048326L, 193968L), 106L),
                GroupUserData.tupleKey("language", refBoth4, "MANUAL:8048326:193992:0") to GroupSeed(langPayload("MANUAL", "zh", null, 8048326L, 193992L), 107L),
                GroupUserData.tupleKey("features", refAuto4, "7:6729935:167784:0") to GroupSeed(featurePayload(6729935L, 167784L, 128.0), 108L),
                GroupUserData.tupleKey("features", refAuto4, "7:6730026:167758:0") to GroupSeed(featurePayload(6730026L, 167758L, 90.0), 109L),
            ),
        )
        phone.capture(emptyMap())
        syncPair(phone, pc)
        val pending = phone.pendingApply()
        assertEquals(10, pending.size)

        // Confirm the legacy merged materialization would violate single-envelope LanguageExchange bounds (>2 rows).
        val merged = GroupUserData.materialize(pending, 5000L).getJSONObject("vocal_languages")
        val legacyError = assertThrows(IllegalArgumentException::class.java) {
            LanguageExchange.parseRows(merged.getJSONObject("items").getJSONArray(refAuto4))
        }
        assertEquals("Invalid vocal-language records", legacyError.message)

        // Confirm single-envelope duplicate source validation still rejects malformed single envelopes.
        val dupRows = org.json.JSONArray()
            .put(JSONObject(langPayload("AUTO", "zh", 0.9, 6729935L, 167758L)).put("updated_at", 5000L))
            .put(JSONObject(langPayload("AUTO", "en", 0.9, 6729935L, 167784L)).put("updated_at", 5000L))
        val dupError = assertThrows(IllegalArgumentException::class.java) { LanguageExchange.parseRows(dupRows) }
        assertEquals("Duplicate vocal-language source", dupError.message)

        // Materializing per mutation keeps every language envelope valid (1 row each) and prevents stale features
        // from overwriting the current-size feature entry.
        val batch = SyncService.materializeCacheBatch(pending, 5000L) { ref, size, durationMs, startMs ->
            when (ref) {
                refAuto4 -> SyncService.cacheTrackMatches(6729935L, 167758L, 0L, isCue = false, size, durationMs, startMs)
                refBoth4 -> SyncService.cacheTrackMatches(8048326L, 193968L, 0L, isCue = false, size, durationMs, startMs)
                else -> false
            }
        }
        assertEquals(8, batch.languageInputs.size)
        for (input in batch.languageInputs) {
            val items = LanguageExchange.validateEnvelope(input)
            assertEquals(1, items.length())
            val key = items.keys().next()
            assertEquals(1, LanguageExchange.parseRows(items.getJSONArray(key)).size)
        }
        val matchedFeature = batch.featuresByVersion.getValue(7).getJSONObject(refAuto4)
        assertEquals(6729935L, matchedFeature.getLong("size"))
        assertEquals(128.0, matchedFeature.getJSONObject("features").getDouble("bpm"), 0.001)
    }

    @Test
    fun forgetCollectionProjectionPreventsTombstonesWhenDisablingFolderSync() {
        val cidRock = MeshFolderCatalog.collectionIdForName("Rock")
        val cidJazz = MeshFolderCatalog.collectionIdForName("Jazz")
        val refRock = "collection:$cidRock/song.flac"
        val refJazz = "collection:$cidJazz/tune.flac"
        val tagRock = GroupUserData.tupleKey("tag", refRock, "MOOD")
        val offsetRock = "offset:$refRock"
        val coverRock = "${GroupUserData.FOLDER_COVER_PREFIX}collection:$cidRock/"
        val tagJazz = GroupUserData.tupleKey("tag", refJazz, "MOOD")

        assertTrue(GroupUserData.keyReferencesCollection(tagRock, cidRock))
        assertTrue(GroupUserData.keyReferencesCollection(offsetRock, cidRock))
        assertTrue(GroupUserData.keyReferencesCollection(coverRock, cidRock))
        assertFalse(GroupUserData.keyReferencesCollection(tagJazz, cidRock))
        assertFalse(GroupUserData.keyReferencesCollection("playlist:p1", cidRock))

        val replica = MeshReplica(MemoryRows()) { 10_000L }
        replica.ensureInitialized("phone-a", "inc-a")
        replica.capture(
            mapOf(
                tagRock to GroupSeed("\"SPORT\"", 100L),
                offsetRock to GroupSeed("250", 100L),
                tagJazz to GroupSeed("\"CALM\"", 100L),
            ),
        )
        val headBefore = replica.info().getLong("head")
        assertEquals(3L, headBefore)

        // Disable local sync for Rock: forget projection, then capture without Rock's keys.
        val forgotten = replica.forgetCollectionProjection(cidRock)
        assertEquals(2, forgotten)
        replica.capture(mapOf(tagJazz to GroupSeed("\"CALM\"", 100L)))

        // Zero tombstones emitted for Rock.
        assertEquals(headBefore, replica.info().getLong("head"))

        // Genuine deletion in still-synced Jazz still emits a tombstone.
        replica.capture(emptyMap())
        assertEquals(headBefore + 1, replica.info().getLong("head"))
        val rows = replica.pullPage(headBefore).getJSONArray("rows")
        assertEquals(1, rows.length())
        val mutation = rows.getJSONObject(0).getJSONObject("mutation")
        assertEquals(tagJazz, mutation.getString("key"))
        assertTrue(mutation.isNull("payload"))
    }
}
