package com.tinyfish.jeekmusic.ui.settings

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.selectableGroup
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.luminance
import androidx.compose.ui.platform.testTag
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import com.tinyfish.jeekmusic.R
import com.tinyfish.jeekmusic.data.settings.ThemeColor
import com.tinyfish.jeekmusic.ui.theme.accent

@Composable
internal fun ThemeColorPicker(selected: ThemeColor, onSelect: (ThemeColor) -> Unit) {
    val colors = MaterialTheme.colorScheme
    val dark = colors.surface.luminance() < 0.5f
    val shape = MaterialTheme.shapes.medium
    Column(
        Modifier.fillMaxWidth().padding(horizontal = 16.dp).selectableGroup(),
        verticalArrangement = Arrangement.spacedBy(10.dp),
    ) {
        ThemeColor.entries.chunked(3).forEach { row ->
            Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                row.forEach { color ->
                    val active = selected == color
                    val accent = color.accent(dark)
                    Column(
                        Modifier.weight(1f).clip(shape)
                            .background(if (active) accent.copy(alpha = 0.1f) else colors.surfaceContainerLow)
                            .then(if (active) Modifier.border(1.5.dp, accent, shape) else Modifier)
                            .testTag("theme_color_${color.name}")
                            .selectable(active, role = Role.RadioButton, onClick = { onSelect(color) })
                            .padding(vertical = 12.dp),
                        horizontalAlignment = Alignment.CenterHorizontally,
                        verticalArrangement = Arrangement.spacedBy(6.dp),
                    ) {
                        Box(Modifier.size(32.dp).background(accent, CircleShape), contentAlignment = Alignment.Center) {
                            if (active) Text("✓", color = if (dark) Color.Black else Color.White, fontWeight = FontWeight.Bold)
                        }
                        Text(
                            stringResource(when (color) {
                                ThemeColor.PINE -> R.string.theme_pine
                                ThemeColor.OCEAN -> R.string.theme_ocean
                                ThemeColor.IRIS -> R.string.theme_iris
                                ThemeColor.ROSE -> R.string.theme_rose
                                ThemeColor.AMBER -> R.string.theme_amber
                                ThemeColor.GRAPHITE -> R.string.theme_graphite
                            }),
                            style = MaterialTheme.typography.labelLarge,
                            color = if (active) accent else colors.onSurface,
                        )
                    }
                }
            }
        }
    }
}
