package com.tinyfish.jeekmusic.playback

import android.media.AudioDeviceInfo
import android.media.AudioTrack
import androidx.annotation.OptIn
import androidx.media3.common.util.Log as Media3Log
import androidx.media3.common.util.UnstableApi
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

@OptIn(UnstableApi::class)
class AudioTrackProbeTest {

    @Test
    fun formatSnapshotIncludesHeadAndExtrapolatedTimestamp() {
        val text = AudioTrackProbe.formatSnapshot(
            AudioTrackProbe.AudioTrackSnapshot(
                device = AudioTrackProbe.formatDeviceType(AudioDeviceInfo.TYPE_BLUETOOTH_A2DP),
                encoding = 9,
                sampleRate = 44_100,
                offload = true,
                playState = AudioTrack.PLAYSTATE_PLAYING,
                headFrames = 44_100L * 62L,
                hasTimestamp = true,
                timestampFrames = 44_100L * 10L,
                timestampNanoTime = 100_000_000_000L,
                nowNanoTime = 101_000_000_000L,
                underrunCount = 2,
                configBufferBytes = 2_000_000,
                bufferSizeFrames = 262_144,
                bufferCapacityFrames = 262_144,
            ),
        )
        assertEquals(
            "dev=BT_A2DP enc=9 sr=44100 offload=true play=playing head=62000ms(2734200) " +
                "ts=10000ms(frame=441000,age=1000ms,est=11000ms) underrun=2 buf=2000000B(262144/262144f)",
            text,
        )
    }

    @Test
    fun formatSnapshotHandlesMissingTimestampAndZeroSampleRate() {
        val text = AudioTrackProbe.formatSnapshot(
            AudioTrackProbe.AudioTrackSnapshot(
                device = AudioTrackProbe.formatDeviceType(AudioDeviceInfo.TYPE_BUILTIN_SPEAKER),
                encoding = 2,
                sampleRate = 0,
                offload = false,
                playState = AudioTrack.PLAYSTATE_PAUSED,
                headFrames = 1234L,
                hasTimestamp = false,
                timestampFrames = -1L,
                timestampNanoTime = -1L,
                nowNanoTime = 0L,
                underrunCount = 0,
                configBufferBytes = 16_384,
                bufferSizeFrames = 4096,
                bufferCapacityFrames = 8192,
            ),
        )
        assertEquals(
            "dev=SPEAKER enc=2 sr=0 offload=false play=paused head=-1ms(1234) ts=none underrun=0 buf=16384B(4096/8192f)",
            text,
        )
    }

    @Test
    fun snapshotAndRouteWithoutActiveTrackAreSafe() {
        val probe = AudioTrackProbe()
        assertEquals("track=none", probe.snapshot())
        assertEquals("none", probe.routedDeviceSummary())
    }

    @Test
    fun media3LogBridgeForwardsAllAndRecordsThrottledAudioWarnings() {
        val forwarded = mutableListOf<String>()
        val recorded = mutableListOf<String>()
        var nowMs = 1_000L
        val delegate = object : Media3Log.Logger {
            override fun d(tag: String, message: String, throwable: Throwable?) { forwarded += "d:$tag:$message" }
            override fun i(tag: String, message: String, throwable: Throwable?) { forwarded += "i:$tag:$message" }
            override fun w(tag: String, message: String, throwable: Throwable?) { forwarded += "w:$tag:$message" }
            override fun e(tag: String, message: String, throwable: Throwable?) { forwarded += "e:$tag:$message" }
        }
        val bridge = Media3AudioLogBridge(
            delegate = delegate,
            snapshotProvider = { "dev=BT_A2DP head=62000ms" },
            onRecord = { recorded += it },
            clockMs = { nowMs },
            throttleMs = 5_000L,
        )

        bridge.d("AudioTrackAudioOutput", "debug noise", null)
        bridge.i("AudioTrackAudioOutput", "info noise", null)
        bridge.w("SomeOtherTag", "unrelated warning", null)
        assertEquals(3, forwarded.size)
        assertTrue(recorded.isEmpty())

        bridge.w("AudioTrackAudioOutput", "Spurious audio timestamp (frame position mismatch): 441000, 100, 101, 2734200, 3000000", null)
        assertEquals(1, recorded.size)
        assertEquals(
            "media3 AudioTrackAudioOutput: Spurious audio timestamp (frame position mismatch): 441000, 100, 101, 2734200, 3000000 | dev=BT_A2DP head=62000ms",
            recorded[0],
        )

        // 同类告警在节流窗口内不重复刷屏
        nowMs = 3_000L
        bridge.w("AudioTrackAudioOutput", "Spurious audio timestamp (frame position mismatch): 485100, 102, 103, 2800000, 3100000", null)
        assertEquals(1, recorded.size)

        // 不同类型的音频告警仍会立即记录
        bridge.w("AudioTrackAudioOutput", "Ignoring impossibly large audio latency: 9999999", null)
        assertEquals(2, recorded.size)

        // 超过节流窗口后再次记录
        nowMs = 6_500L
        bridge.w("AudioTrackAudioOutput", "Spurious audio timestamp (frame position mismatch): 529200, 106, 107, 2900000, 3200000", null)
        assertEquals(3, recorded.size)
    }

    @Test
    fun shouldRecordMatchesExpectedTagsAndMessages() {
        assertTrue(Media3AudioLogBridge.shouldRecord("AudioTrackAudioOutput", "anything"))
        assertTrue(Media3AudioLogBridge.shouldRecord("DefaultAudioSink", "anything"))
        assertTrue(Media3AudioLogBridge.shouldRecord("AudioTrackPositionTracker", "anything"))
        assertTrue(Media3AudioLogBridge.shouldRecord("CustomTag", "Spurious audio timestamp (system clock mismatch): 1"))
        assertFalse(Media3AudioLogBridge.shouldRecord("ExoPlayerImpl", "normal warning"))
    }

    @Test
    fun detectsReal32BitWraparoundMismatchFromDeviceLog() {
        val realDeviceLine =
            "Spurious audio timestamp (frame position mismatch): 6570, 23932298295, 23932298045, 97391716694, 731520"
        val parsed = Media3AudioLogBridge.parseFramePositionMismatch(realDeviceLine)!!
        assertEquals(6570L, parsed.timestampPositionFrames)
        assertEquals(97_391_716_694L, parsed.playbackPositionUs)
        assertEquals(731_520L, parsed.writtenFrames)
        assertTrue(Media3AudioLogBridge.isWraparoundMismatch(realDeviceLine, 44_100))

        // 普通的 6 秒时间戳偏差不应误判为 32 位回绕
        val ordinaryMismatch =
            "Spurious audio timestamp (frame position mismatch): 441000, 10000000, 10000000, 16000000, 882000"
        assertFalse(Media3AudioLogBridge.isWraparoundMismatch(ordinaryMismatch, 44_100))
    }

    @Test
    fun media3LogBridgeNotifiesWraparoundCallbackEvenWhenLogThrottled() {
        val wraparoundHits = mutableListOf<String>()
        var nowMs = 1_000L
        val noopDelegate = object : Media3Log.Logger {
            override fun d(tag: String, message: String, throwable: Throwable?) = Unit
            override fun i(tag: String, message: String, throwable: Throwable?) = Unit
            override fun w(tag: String, message: String, throwable: Throwable?) = Unit
            override fun e(tag: String, message: String, throwable: Throwable?) = Unit
        }
        val bridge = Media3AudioLogBridge(
            delegate = noopDelegate,
            snapshotProvider = { "dev=BT_A2DP" },
            sampleRateProvider = { 44_100 },
            onRecord = {},
            onWraparoundDetected = { wraparoundHits += it },
            clockMs = { nowMs },
            throttleMs = 5_000L,
        )

        bridge.w("AudioTrackAudioOutput", "Spurious audio timestamp (frame position mismatch): 441000, 10000000, 10000000, 16000000, 882000", null)
        assertTrue(wraparoundHits.isEmpty())

        nowMs = 1_100L
        bridge.w("AudioTrackAudioOutput", "Spurious audio timestamp (frame position mismatch): 6570, 23932298295, 23932298045, 97391548662, 731520", null)
        assertEquals(1, wraparoundHits.size)
    }
}
