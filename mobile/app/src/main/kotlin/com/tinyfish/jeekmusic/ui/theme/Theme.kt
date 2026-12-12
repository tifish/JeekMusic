package com.tinyfish.jeekmusic.ui.theme

import androidx.activity.compose.LocalActivity
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.ColorScheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Shapes
import androidx.compose.material3.Typography
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.remember
import androidx.compose.ui.graphics.compositeOver
import com.tinyfish.jeekmusic.data.settings.ThemeColor
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalView
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.core.view.WindowCompat
import com.tinyfish.jeekmusic.data.settings.ThemeMode

private val JeekTypography = Typography(
    headlineSmall = TextStyle(
        fontWeight = FontWeight.SemiBold,
        fontSize = 26.sp,
        lineHeight = 33.sp,
        letterSpacing = (-0.2).sp,
    ),
    titleLarge = TextStyle(
        fontWeight = FontWeight.SemiBold,
        fontSize = 20.sp,
        lineHeight = 26.sp,
        letterSpacing = (-0.1).sp,
    ),
    titleMedium = TextStyle(
        fontWeight = FontWeight.SemiBold,
        fontSize = 16.sp,
        lineHeight = 22.sp,
        letterSpacing = 0.sp,
    ),
    titleSmall = TextStyle(
        fontWeight = FontWeight.SemiBold,
        fontSize = 13.5.sp,
        lineHeight = 18.sp,
        letterSpacing = 0.1.sp,
    ),
    bodyLarge = TextStyle(
        fontWeight = FontWeight.Normal,
        fontSize = 16.sp,
        lineHeight = 21.sp,
        letterSpacing = 0.1.sp,
    ),
    bodyMedium = TextStyle(
        fontWeight = FontWeight.Normal,
        fontSize = 14.sp,
        lineHeight = 20.sp,
        letterSpacing = 0.1.sp,
    ),
    bodySmall = TextStyle(
        fontWeight = FontWeight.Normal,
        fontSize = 13.sp,
        lineHeight = 17.sp,
        letterSpacing = 0.2.sp,
    ),
    labelLarge = TextStyle(
        fontWeight = FontWeight.Medium,
        fontSize = 13.5.sp,
        lineHeight = 18.sp,
        letterSpacing = 0.1.sp,
    ),
    labelMedium = TextStyle(
        fontWeight = FontWeight.Medium,
        fontSize = 12.sp,
        lineHeight = 16.sp,
        letterSpacing = 0.25.sp,
    ),
    labelSmall = TextStyle(
        fontWeight = FontWeight.Medium,
        fontSize = 11.5.sp,
        lineHeight = 15.sp,
        letterSpacing = 0.25.sp,
        fontFeatureSettings = "tnum",
    ),
)

private val JeekShapes = Shapes(
    extraSmall = RoundedCornerShape(6.dp),
    small = RoundedCornerShape(10.dp),
    medium = RoundedCornerShape(14.dp),
    large = RoundedCornerShape(20.dp),
    extraLarge = RoundedCornerShape(28.dp),
)

private val Day = lightColorScheme(
    primary = Color(0xFF006F5D), onPrimary = Color.White,
    primaryContainer = Color(0xFFBFF4E2), onPrimaryContainer = Color(0xFF004638),
    secondary = Color(0xFF385D73), onSecondary = Color.White,
    secondaryContainer = Color(0xFFD9E9F6), onSecondaryContainer = Color(0xFF173C54),
    tertiary = Color(0xFF8A551C), onTertiary = Color.White,
    tertiaryContainer = Color(0xFFFFE5C9), onTertiaryContainer = Color(0xFF643908),
    background = Color(0xFFF8FBFA), onBackground = Color(0xFF102421),
    surface = Color(0xFFF8FBFA), onSurface = Color(0xFF102421),
    surfaceVariant = Color(0xFFE1ECE8), onSurfaceVariant = Color(0xFF506761),
    surfaceContainerLowest = Color.White, surfaceContainerLow = Color(0xFFF1F6F4),
    surfaceContainer = Color(0xFFEBF2EF), surfaceContainerHigh = Color(0xFFE3EEEA),
    surfaceContainerHighest = Color(0xFFDCE9E5),
    outline = Color(0xFF687E77), outlineVariant = Color(0xFFCCDAD5),
    inverseSurface = Color(0xFF142F2C), inverseOnSurface = Color(0xFFF2FBF7),
    inversePrimary = Color(0xFF86F4CE), surfaceTint = Color(0xFF006F5D),
)

private val Night = darkColorScheme(
    primary = Color(0xFF67E3C0), onPrimary = Color(0xFF00382E),
    primaryContainer = Color(0xFF124D43), onPrimaryContainer = Color(0xFFAEF5DF),
    secondary = Color(0xFFADCEE8), onSecondary = Color(0xFF0B3448),
    secondaryContainer = Color(0xFF23475E), onSecondaryContainer = Color(0xFFD6EDFF),
    tertiary = Color(0xFFF8BD78), onTertiary = Color(0xFF472804),
    tertiaryContainer = Color(0xFF59391B), onTertiaryContainer = Color(0xFFFFE5C9),
    background = Color(0xFF0D1718), onBackground = Color(0xFFE9F4EF),
    surface = Color(0xFF0D1718), onSurface = Color(0xFFE9F4EF),
    surfaceVariant = Color(0xFF293C39), onSurfaceVariant = Color(0xFFAFC4BE),
    surfaceContainerLowest = Color(0xFF0A1112), surfaceContainerLow = Color(0xFF121F20),
    surfaceContainer = Color(0xFF182726), surfaceContainerHigh = Color(0xFF213331),
    surfaceContainerHighest = Color(0xFF2A403C),
    outline = Color(0xFF849F97), outlineVariant = Color(0xFF364C48),
    inverseSurface = Color(0xFFDFEEE9), inverseOnSurface = Color(0xFF102421),
    inversePrimary = Color(0xFF006F5D), surfaceTint = Color(0xFF67E3C0),
)

internal fun ThemeColor.accent(dark: Boolean): Color = when (this) {
    ThemeColor.PINE -> if (dark) Night.primary else Day.primary
    ThemeColor.OCEAN -> Color(if (dark) 0xFF90C8FF else 0xFF175EAB)
    ThemeColor.IRIS -> Color(if (dark) 0xFFC8ADFF else 0xFF7044B3)
    ThemeColor.ROSE -> Color(if (dark) 0xFFFFA9C1 else 0xFFA73360)
    ThemeColor.AMBER -> Color(if (dark) 0xFFFFBF79 else 0xFF98500B)
    ThemeColor.GRAPHITE -> Color(if (dark) 0xFFC1C9D3 else 0xFF445261)
}

// Tint neutral surfaces separately from the accent so pressed and selected states stay legible.
internal fun themeScheme(color: ThemeColor, dark: Boolean): ColorScheme {
    val base = if (dark) Night else Day
    if (color == ThemeColor.PINE) return base
    val accent = color.accent(dark)
    fun tint(light: Long, night: Long, opacity: Float) =
        accent.copy(alpha = opacity).compositeOver(Color(if (dark) night else light))
    val surface = tint(0xFFFFFFFF, 0xFF101114, 0.026f)
    val ink = tint(0xFF191A1D, 0xFFF6F6F7, 0.06f)
    val container = tint(0xFFFFFFFF, 0xFF14151A, 0.19f)
    val onContainer = tint(0xFF101116, 0xFFFFFFFF, 0.44f)
    return base.copy(
        primary = accent, onPrimary = if (dark) accent.copy(alpha = 0.12f).compositeOver(Color(0xFF0B0D11)) else Color.White,
        primaryContainer = container, onPrimaryContainer = onContainer,
        secondary = tint(0xFF46474D, 0xFFCCCCD0, 0.35f),
        onSecondary = if (dark) surface else Color.White,
        secondaryContainer = tint(0xFFF4F4F6, 0xFF28292F, 0.13f), onSecondaryContainer = ink,
        background = surface, surface = surface, onBackground = ink, onSurface = ink,
        surfaceVariant = tint(0xFFEAEAEC, 0xFF303136, 0.08f),
        onSurfaceVariant = tint(0xFF54555B, 0xFFBFC0C6, 0.12f),
        surfaceContainerLowest = if (dark) Color(0xFF0B0C0F) else Color.White,
        surfaceContainerLow = tint(0xFFFCFCFC, 0xFF15161A, 0.04f),
        surfaceContainer = tint(0xFFF9F9FA, 0xFF1B1C20, 0.06f),
        surfaceContainerHigh = tint(0xFFF6F6F7, 0xFF222327, 0.085f),
        surfaceContainerHighest = tint(0xFFF2F2F4, 0xFF2A2B30, 0.1f),
        outline = tint(0xFF75767B, 0xFF97989D, 0.1f),
        outlineVariant = tint(0xFFDDDEE1, 0xFF434449, 0.08f),
        inverseSurface = ink, inverseOnSurface = surface, inversePrimary = color.accent(!dark),
        surfaceTint = accent,
    )
}

@Composable
fun JeekTheme(
    themeMode: ThemeMode = ThemeMode.SYSTEM,
    themeColor: ThemeColor = ThemeColor.PINE,
    content: @Composable () -> Unit,
) {
    val dark = when (themeMode) {
        ThemeMode.SYSTEM -> isSystemInDarkTheme()
        ThemeMode.LIGHT -> false
        ThemeMode.DARK -> true
    }
    val colorScheme = remember(themeColor, dark) { themeScheme(themeColor, dark) }

    // 系统栏图标颜色跟随 App 的主题，而不是系统的深浅色模式
    val view = LocalView.current
    if (!view.isInEditMode) {
        val window = LocalActivity.current?.window
        SideEffect {
            if (window != null) {
                WindowCompat.getInsetsController(window, view).run {
                    isAppearanceLightStatusBars = !dark
                    isAppearanceLightNavigationBars = !dark
                }
            }
        }
    }
    MaterialTheme(
        colorScheme = colorScheme,
        typography = JeekTypography,
        shapes = JeekShapes,
        content = content,
    )
}
