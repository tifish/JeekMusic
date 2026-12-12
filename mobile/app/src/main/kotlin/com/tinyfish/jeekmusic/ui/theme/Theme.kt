package com.tinyfish.jeekmusic.ui.theme

import androidx.activity.compose.LocalActivity
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Shapes
import androidx.compose.material3.Typography
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.SideEffect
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

@Composable
fun JeekTheme(
    themeMode: ThemeMode = ThemeMode.SYSTEM,
    content: @Composable () -> Unit,
) {
    val dark = when (themeMode) {
        ThemeMode.SYSTEM -> isSystemInDarkTheme()
        ThemeMode.LIGHT -> false
        ThemeMode.DARK -> true
    }
    val colorScheme = if (dark) Night else Day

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
