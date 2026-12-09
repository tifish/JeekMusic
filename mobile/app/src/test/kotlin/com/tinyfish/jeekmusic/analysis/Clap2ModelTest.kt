package com.tinyfish.jeekmusic.analysis

import com.tinyfish.jeekmusic.data.db.TrackFeaturesEntity
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.io.File
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.sin

class Clap2ModelTest {
    @Test fun extractPatchesMatchesOpenClipGoldenFixtures() {
        val dir = File(System.getProperty("jeek.testcases") ?: "../shared/testcases")
        val root = JSONObject(File(dir, "clap2-mel.json").readText())
        val cases = root.getJSONArray("cases")
        for (ci in 0 until cases.length()) {
            val c = cases.getJSONObject(ci)
            val length = c.getInt("length")
            val expectedValid = c.getInt("validPatches")
            val wav = FloatArray(length) { i ->
                val t = i / 32000.0
                (0.5 * sin(2 * PI * 440.0 * t) + 0.25 * sin(2 * PI * 1760.0 * t) + 0.1 * cos(2 * PI * 95.0 * t)).toFloat()
            }
            val patch = Clap2Model.extractPatches(wav)
            assertEquals(expectedValid, patch.validPatches)
            assertEquals(Clap2Model.MAX_PATCHES * Clap2Model.PATCH_DIM, patch.patches.size)
            assertEquals(expectedValid, patch.patchValid.count { it })
            val cps = c.getJSONArray("checkpoints")
            for (j in 0 until cps.length()) {
                val cp = cps.getJSONObject(j)
                val pi = cp.getInt("patch")
                val coord = cp.getJSONArray("coord")
                assertEquals(coord.getLong(0), patch.patchCoord[pi * 2])
                assertEquals(coord.getLong(1), patch.patchCoord[pi * 2 + 1])
                assertTrue(patch.patchValid[pi])
                val first8 = cp.getJSONArray("first8")
                for (k in 0 until 8) {
                    assertTrue(abs(patch.patches[pi * Clap2Model.PATCH_DIM + k] - first8.getDouble(k)) <= 0.05)
                }
                var sum = 0.0
                for (k in 0 until Clap2Model.PATCH_DIM) sum += patch.patches[pi * Clap2Model.PATCH_DIM + k]
                assertTrue("patch=$pi actualSum=$sum expected=${cp.getDouble("sum")}", abs(sum - cp.getDouble("sum")) <= 3.0)
            }
        }
    }

    @Test fun v7ClassifierAppliesCalibratedThresholdsAndExcludesCalmWhenSport() {
        fun ev(vocal: Double, classical: Double, calm: Double, sport: Double): AnalysisEvidence {
            val m = ModelScores(vocal, classical, calm, sport, 0.0)
            val segs = listOf(
                SegmentEvidence(0, 10000, false, 320000, 1, 1, m, listOf(m), null),
                SegmentEvidence(20000, 30000, false, 320000, 1, 1, m, listOf(m), null),
                SegmentEvidence(40000, 50000, false, 320000, 1, 1, m, listOf(m), null),
            )
            return AnalysisEvidence(segs, emptyList(), true, null, 280, contract = 7)
        }

        val calmVocal = ev(-0.01, -0.05, 0.06, -0.04)
        val f1 = TrackFeaturesEntity("k1", "1:1", 7, 80.0, 2.0, -14.0, 3.0, 2.0, 1000.0, 0.2, 0L, false,
            -0.01, -0.05, 0.06, -0.04, 0.0, calmVocal.toJson(), 1)
        val t1 = TagClassifier.classify(f1, Sensitivity.NORMAL)
        assertEquals(Tag.VOCAL, t1[TagDimension.VOICE])
        assertEquals(Tag.NON_CLASSICAL, t1[TagDimension.GENRE])
        assertEquals(Tag.NON_SPORT, t1[TagDimension.MOOD])
        assertEquals(Tag.CALM, t1[TagDimension.CALMNESS])

        val sportAndCalm = ev(-0.06, 0.05, 0.04, 0.04)
        val f2 = TrackFeaturesEntity("k2", "1:1", 7, 130.0, 5.0, -8.0, 2.0, 4.0, 2000.0, 0.3, 0L, false,
            -0.06, 0.05, 0.04, 0.04, 0.0, sportAndCalm.toJson(), 1)
        val t2 = TagClassifier.classify(f2, Sensitivity.NORMAL)
        assertEquals(Tag.INSTRUMENTAL, t2[TagDimension.VOICE])
        assertEquals(Tag.CLASSICAL, t2[TagDimension.GENRE])
        assertEquals(Tag.SPORT, t2[TagDimension.MOOD])
        assertEquals(Tag.NON_CALM, t2[TagDimension.CALMNESS])

        val parsed = AnalysisEvidence.parse(calmVocal.toJson())
        assertNotNull(parsed)
        assertEquals(7, parsed!!.contract)
        assertTrue(parsed.complete)
        assertTrue(parsed.reasons().isEmpty())
    }
}
