package com.tinyfish.jeekmusic.playback

import androidx.media3.common.MediaItem
import androidx.media3.common.Player
import androidx.media3.common.TrackSelectionParameters
import com.tinyfish.jeekmusic.data.settings.LowPowerMode
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.lang.reflect.Proxy

class OffloadControllerTest {

    @Test
    fun manualReEnableFromOffClearsDisabledForSession() {
        val fake = FakePlayer()
        val logs = mutableListOf<String>()
        val controller = OffloadController(
            context = null,
            player = fake.player,
            logEvent = logs::add,
            initialScreenOn = true,
        )

        // 切到 ALWAYS 并开启 offload
        controller.mode = LowPowerMode.ALWAYS
        assertTrue(controller.enabled)

        // 播放中检测到异常：disableForSession() 立即关闭 offload，随后设置落盘为 OFF
        fake.playing = true
        controller.disableForSession()
        assertFalse(controller.enabled)
        controller.mode = LowPowerMode.OFF
        assertFalse(controller.enabled)

        // 用户在同一进程内手动重新切回 ALWAYS：暂停态应立即恢复请求 offload
        fake.playing = false
        controller.mode = LowPowerMode.ALWAYS
        assertTrue(controller.enabled)
    }

    @Test
    fun repeatedSameModeEmissionDoesNotClearDisabledForSession() {
        val fake = FakePlayer()
        val controller = OffloadController(
            context = null,
            player = fake.player,
            logEvent = {},
            initialScreenOn = true,
        )

        controller.mode = LowPowerMode.ALWAYS
        assertTrue(controller.enabled)

        controller.disableForSession()
        assertFalse(controller.enabled)

        // DataStore 尚未写入 OFF 前若发出了无关设置变更，再次赋相同值 ALWAYS 不应解除禁用
        controller.mode = LowPowerMode.ALWAYS
        assertFalse(controller.enabled)
    }

    @Test
    fun clippedCueItemDisablesOffloadAndNormalItemRestoresIt() {
        val fake = FakePlayer()
        val logs = mutableListOf<String>()
        val controller = OffloadController(
            context = null,
            player = fake.player,
            logEvent = logs::add,
            initialScreenOn = true,
        )
        controller.mode = LowPowerMode.ALWAYS
        assertTrue(controller.enabled)

        val cueItem = MediaItem.Builder()
            .setMediaId("track:1")
            .setClippingConfiguration(
                MediaItem.ClippingConfiguration.Builder()
                    .setStartPositionMs(34_426L)
                    .setEndPositionMs(576_426L)
                    .build(),
            )
            .build()
        fake.currentItem = cueItem
        fake.playing = true
        controller.onMediaItemChanged(cueItem)
        assertFalse(controller.enabled)
        assertTrue(logs.any { "cue clipped" in it })

        // 切回普通整首曲目后应恢复 offload
        val normalItem = MediaItem.Builder().setMediaId("track:2").build()
        fake.currentItem = normalItem
        controller.onMediaItemChanged(normalItem)
        assertTrue(controller.enabled)
    }

    @Test
    fun ffmpegFormatItemDisablesOffloadAndNativeFormatRestoresIt() {
        val fake = FakePlayer()
        val logs = mutableListOf<String>()
        val ffmpegIds = setOf("track:10", "track:11")
        val controller = OffloadController(
            context = null,
            player = fake.player,
            logEvent = logs::add,
            initialScreenOn = true,
            isFfmpeg = { item -> item?.mediaId in ffmpegIds },
        )
        controller.mode = LowPowerMode.ALWAYS
        assertTrue(controller.enabled)

        val apeItem = MediaItem.Builder().setMediaId("track:10").build()
        fake.currentItem = apeItem
        fake.playing = true
        controller.onMediaItemChanged(apeItem)
        assertFalse(controller.enabled)
        assertTrue(logs.any { "ffmpeg" in it })

        val alacItem = MediaItem.Builder().setMediaId("track:11").build()
        fake.currentItem = alacItem
        controller.onMediaItemChanged(alacItem)
        assertFalse(controller.enabled)

        val flacItem = MediaItem.Builder().setMediaId("track:12").build()
        fake.currentItem = flacItem
        controller.onMediaItemChanged(flacItem)
        assertTrue(controller.enabled)
    }

    private class FakePlayer {
        var playing = false
        var currentItem: MediaItem? = null
        var params: TrackSelectionParameters = TrackSelectionParameters.DEFAULT
        private val listeners = mutableListOf<Player.Listener>()
        fun dispatchMediaItemTransition(item: MediaItem?) {
            listeners.forEach { it.onMediaItemTransition(item, Player.MEDIA_ITEM_TRANSITION_REASON_AUTO) }
        }
        val player: Player = Proxy.newProxyInstance(
            Player::class.java.classLoader,
            arrayOf(Player::class.java),
        ) { _, method, args ->
            when (method.name) {
                "getTrackSelectionParameters" -> params
                "setTrackSelectionParameters" -> { params = args!![0] as TrackSelectionParameters; null }
                "getCurrentMediaItem" -> currentItem
                "isPlaying" -> playing
                "addListener" -> { listeners += args!![0] as Player.Listener; null }
                "removeListener" -> { listeners -= args!![0] as Player.Listener; null }
                else -> error("Unexpected player call: ${method.name}")
            }
        } as Player
    }
}
