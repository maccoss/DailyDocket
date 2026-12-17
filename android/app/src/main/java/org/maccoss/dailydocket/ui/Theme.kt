package org.maccoss.dailydocket.ui

import android.os.Build
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.dynamicDarkColorScheme
import androidx.compose.material3.dynamicLightColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import org.maccoss.dailydocket.data.TodoRules

/** The brand's blue when the phone has no wallpaper colors to offer. */
private val brandLight = lightColorScheme(primary = Color(0xFF3F6FE8), secondary = Color(0xFF14A9A0))
private val brandDark = darkColorScheme(primary = Color(0xFF8CAEFF), secondary = Color(0xFF34D9B4))

@Composable
fun DocketTheme(content: @Composable () -> Unit) {
    val dark = isSystemInDarkTheme()
    val context = LocalContext.current
    val colors = when {
        Build.VERSION.SDK_INT >= Build.VERSION_CODES.S -> if (dark) dynamicDarkColorScheme(context) else dynamicLightColorScheme(context)
        dark -> brandDark
        else -> brandLight
    }
    MaterialTheme(colorScheme = colors, content = content)
}

/** The desktop's tag palette, foreground and background, in the same order, so a tag has one color everywhere. */
private val tagPalette = listOf(
    0xFF0E7C86 to 0xFFDDF0F2, 0xFF4A54C4 to 0xFFE5E7FA, 0xFF8E3B9E to 0xFFF4E4F7, 0xFFBE2E5B to 0xFFFBE2EA, 0xFF8A5A07 to 0xFFFAEDD6,
    0xFF2C7A3F to 0xFFE0F1E4, 0xFF1F63B8 to 0xFFE1ECFB, 0xFF7A5230 to 0xFFF1E8DF, 0xFF4A5C6B to 0xFFE7ECF0, 0xFFB0357F to 0xFFFAE3F1,
)

fun tagColors(tag: String): Pair<Color, Color> {
    val (fg, bg) = tagPalette[TodoRules.tagHue(tag)]
    return Color(fg) to Color(bg)
}
