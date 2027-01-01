package com.tinyfish.jeekmusic.ui.theme

import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Path
import android.graphics.Shader
import androidx.compose.material3.ColorScheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.compositeOver
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.graphics.nativeCanvas
import androidx.compose.ui.graphics.toArgb
import androidx.compose.ui.unit.dp

internal enum class MusicBackground { Library, MiniPlayer, NowPlaying }

// A solid highlight keeps its contrast even when a wave passes behind the row.
internal val ColorScheme.activeSurface: Color
    get() = primary.copy(alpha = 0.16f).compositeOver(surface)

// Subtle warm tint distinguishing a folder's last-played track from active playback and selection.
internal val ColorScheme.rememberedSurface: Color
    get() = tertiary.copy(alpha = 0.14f).compositeOver(surface)

internal fun ColorScheme.backgroundStops(background: MusicBackground): List<Color> {
    // Leave room for bright night accents without darkening controls or selected rows.
    val dark = surface.luminance() < 0.5f
    fun shade(color: Color, amount: Float) = Color.Black.copy(alpha = amount).compositeOver(color)
    val field = shade(surface, if (dark) 0.30f else 0.035f)
    fun tint(amount: Float) = primary.copy(alpha = amount).compositeOver(field)
    return when (background) {
        MusicBackground.Library -> listOf(tint(if (dark) 0.04f else 0.09f), field, tint(if (dark) 0.05f else 0.10f))
        MusicBackground.MiniPlayer -> {
            val edge = if (dark) surfaceContainerLow else shade(surfaceContainerHigh, 0.015f)
            listOf(edge, if (dark) surface else shade(surfaceContainerLow, 0.035f), edge)
        }
        MusicBackground.NowPlaying -> listOf(
            if (dark) tint(0.10f) else shade(primaryContainer, 0.015f),
            if (dark) surface else shade(surfaceContainerLow, 0.035f),
            field,
        )
    }
}

/** 按归一化纵向位置 [fraction]（0=顶部，1=底部）插值返回 NowPlaying 渐变背景色。 */
internal fun ColorScheme.nowPlayingColorAt(fraction: Float): Color {
    val stops = backgroundStops(MusicBackground.NowPlaying)
    val clamped = fraction.coerceIn(0f, 1f)
    return if (clamped <= 0.5f) {
        lerp(stops[0], stops[1], clamped * 2f)
    } else {
        lerp(stops[1], stops[2], (clamped - 0.5f) * 2f)
    }
}

// Keep the shader and the static path independent of playback progress and list scrolling.
@Composable
internal fun Modifier.musicBackground(background: MusicBackground): Modifier {
    val scheme = MaterialTheme.colorScheme
    return then(remember(scheme, background) {
        Modifier.drawWithCache {
            val w = size.width
            val h = size.height
            if (size.isEmpty()) return@drawWithCache onDrawBehind {}
            val endX = when (background) {
                MusicBackground.Library -> minOf(w, h) * 0.32f
                MusicBackground.MiniPlayer -> w
                MusicBackground.NowPlaying -> 0f
            }
            val stops = scheme.backgroundStops(background).map { it.toArgb() }.toIntArray()
            // One opaque gradient, dithered at final output instead of stacking translucent washes.
            val field = Paint(Paint.DITHER_FLAG).apply {
                shader = LinearGradient(0f, 0f, endX, h, stops, null, Shader.TileMode.CLAMP)
            }
            if (background != MusicBackground.Library) return@drawWithCache onDrawBehind {
                drawContext.canvas.nativeCanvas.drawRect(0f, 0f, w, h, field)
            }

            val waves = Path().apply {
                val amplitude = minOf(h * 0.12f, 96.dp.toPx())
                repeat(3) { i ->
                    val y = h * 0.79f + i * amplitude * 0.11f
                    moveTo(w * 0.14f, y)
                    cubicTo(w * 0.52f, y + amplitude, w * 0.68f, y - amplitude * (1.4f - i * 0.2f), w, y)
                }
            }
            val line = Paint(Paint.ANTI_ALIAS_FLAG or Paint.DITHER_FLAG).apply {
                style = Paint.Style.STROKE
                strokeWidth = 1.dp.toPx()
                shader = LinearGradient(
                    w * 0.14f, 0f, w, 0f,
                    scheme.primary.copy(alpha = 0f).toArgb(),
                    scheme.primary.copy(alpha = 0.055f).toArgb(),
                    Shader.TileMode.CLAMP,
                )
            }
            onDrawBehind {
                val canvas = drawContext.canvas.nativeCanvas
                canvas.drawRect(0f, 0f, w, h, field)
                canvas.drawPath(waves, line)
            }
        }
    })
}
