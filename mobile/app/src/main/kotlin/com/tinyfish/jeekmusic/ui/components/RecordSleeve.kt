package com.tinyfish.jeekmusic.ui.components

import androidx.compose.foundation.Canvas
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.size
import androidx.compose.material3.MaterialTheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawWithCache
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.unit.dp

internal val Mint = Color(0xFF86F4CE)
internal val Ink = Color(0xFF073B31)

@Composable
internal fun WaveMark() {
    val background = MaterialTheme.colorScheme.primary
    val foreground = MaterialTheme.colorScheme.onPrimary
    Canvas(Modifier.size(32.dp)) {
        val unit = size.width / 32
        drawRoundRect(background, cornerRadius = CornerRadius(11 * unit))
        listOf(2, 6, 9, 4, 2).forEachIndexed { i, h ->
            val x = (8 + 4 * i) * unit
            drawLine(foreground, Offset(x, (16 - h) * unit), Offset(x, (16 + h) * unit), 2.4f * unit, StrokeCap.Round)
        }
    }
}

/** Draw once per size, with fewer grooves at thumbnail scale. The parent clips the sleeve. */
@Composable
internal fun RecordSleeve(modifier: Modifier, centered: Boolean = false, seed: Int = 0) {
    Box(
        modifier.drawWithCache {
            val small = size.minDimension < 90.dp.toPx()
            val radius = size.minDimension * if (centered) 0.42f else 0.77f
            val hub = Offset(if (centered) size.width / 2 else size.width - radius * 0.82f, size.height / 2)
            val palette = (seed and Int.MAX_VALUE) % 5
            val field = when (palette) {
                1 -> listOf(Color(0xFF343055), Color(0xFF9787DE))
                2 -> listOf(Color(0xFF772D30), Color(0xFFFFAE79))
                3 -> listOf(Color(0xFF153555), Color(0xFF73BCE1))
                4 -> listOf(Color(0xFF532C51), Color(0xFFE18BA4))
                else -> listOf(Color(0xFF0B302F), Color(0xFF10534B), Color(0xFF16826D))
            }
            val sleeve = Brush.linearGradient(field)
            val edge = Offset(radius, radius * 0.65f)
            val vinyl = Brush.linearGradient(
                listOf(Color(0xFF060F19), Color(0xFF34555B), Color(0xFF07191F), Color(0xFF08171E), Color(0xFF315157), Color(0xFF07171C)),
                hub - edge, hub + edge,
            )
            val line = Stroke(if (small) 0.5.dp.toPx() else 0.8.dp.toPx())
            onDrawBehind {
                drawRect(sleeve)
                if (!small) {
                    for (i in 1..9) {
                        drawCircle(Color(0x40B3FFE2), radius * (1 + 0.09f * i + 0.01f * i * i), hub, style = line)
                    }
                }
                drawCircle(vinyl, radius, hub)
                drawCircle(Color(0x8ED4EAE0), radius, hub, style = line)
                for (i in 9..23 step if (small) 4 else 1) {
                    drawCircle(Color(0x38C4FFF3), radius * i / 24, hub, style = line)
                }
                drawCircle(if (palette == 0) Mint else Color(0xFFFFECD3), radius * 0.32f, hub)
                drawCircle(Ink, radius * 0.055f, hub)
            }
        },
    )
}
