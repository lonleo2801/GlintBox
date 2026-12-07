package com.glintbox.android.ui.theme

import android.app.Activity
import android.os.Build
import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.material3.dynamicDarkColorScheme
import androidx.compose.material3.dynamicLightColorScheme
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalView
import androidx.core.view.WindowCompat
import com.glintbox.android.model.AppThemePreference

data class GlintSemanticColors(
    val success: Color,
    val warning: Color,
    val danger: Color,
    val info: Color
)

val LocalGlintColors = staticCompositionLocalOf {
    GlintSemanticColors(
        success = Color(0xFF10B981),
        warning = Color(0xFFF59E0B),
        danger = Color(0xFFF43F5E),
        info = Color(0xFF38BDF8)
    )
}

private val BrandDarkColorScheme = darkColorScheme(
    primary = Color(0xFF6B73FF),
    onPrimary = Color(0xFFFFFFFF),
    primaryContainer = Color(0xFF232C6D),
    onPrimaryContainer = Color(0xFFE0E2FF),
    secondary = Color(0xFF38BDF8),
    onSecondary = Color(0xFF002638),
    secondaryContainer = Color(0xFF112A48),
    onSecondaryContainer = Color(0xFFC5EBFF),
    tertiary = Color(0xFF10B981),
    onTertiary = Color(0xFF00291B),
    background = Color(0xFF070A13),
    onBackground = Color(0xFFEEF2FF),
    surface = Color(0xFF0F162B),
    onSurface = Color(0xFFEEF2FF),
    surfaceVariant = Color(0xFF172242),
    onSurfaceVariant = Color(0xFF9FB2D9),
    outline = Color(0xFF2F4073),
    error = Color(0xFFF43F5E),
    onError = Color(0xFFFFFFFF)
)

private val BrandLightColorScheme = lightColorScheme(
    primary = Color(0xFF4F46E5),
    onPrimary = Color(0xFFFFFFFF),
    primaryContainer = Color(0xFFE0E7FF),
    onPrimaryContainer = Color(0xFF1E1B4B),
    secondary = Color(0xFF0284C7),
    onSecondary = Color(0xFFFFFFFF),
    secondaryContainer = Color(0xFFE0F2FE),
    onSecondaryContainer = Color(0xFF082F49),
    tertiary = Color(0xFF059669),
    onTertiary = Color(0xFFFFFFFF),
    background = Color(0xFFE8EFF8),
    onBackground = Color(0xFF0F172A),
    surface = Color(0xFFFFFFFF),
    onSurface = Color(0xFF0F172A),
    surfaceVariant = Color(0xFFDDE7F5),
    onSurfaceVariant = Color(0xFF475569),
    outline = Color(0xFF9FB4D1),
    error = Color(0xFFE11D48),
    onError = Color(0xFFFFFFFF)
)

@Composable
fun GlintBoxTheme(
    themePreference: AppThemePreference = AppThemePreference.SYSTEM,
    useDynamicColor: Boolean = true,
    content: @Composable () -> Unit
) {
    val darkTheme = when (themePreference) {
        AppThemePreference.SYSTEM -> isSystemInDarkTheme()
        AppThemePreference.DARK -> true
        AppThemePreference.LIGHT -> false
    }

    val context = LocalContext.current
    val colorScheme = when {
        useDynamicColor && Build.VERSION.SDK_INT >= Build.VERSION_CODES.S -> {
            if (darkTheme) dynamicDarkColorScheme(context) else dynamicLightColorScheme(context)
        }
        darkTheme -> BrandDarkColorScheme
        else -> BrandLightColorScheme
    }

    val semanticColors = if (darkTheme) {
        GlintSemanticColors(
            success = Color(0xFF10B981),
            warning = Color(0xFFF59E0B),
            danger = Color(0xFFF43F5E),
            info = Color(0xFF38BDF8)
        )
    } else {
        GlintSemanticColors(
            success = Color(0xFF059669),
            warning = Color(0xFFD97706),
            danger = Color(0xFFE11D48),
            info = Color(0xFF0284C7)
        )
    }

    val view = LocalView.current
    if (!view.isInEditMode) {
        SideEffect {
            val window = (view.context as? Activity)?.window
            if (window != null) {
                WindowCompat.getInsetsController(window, view).isAppearanceLightStatusBars = !darkTheme
            }
        }
    }

    CompositionLocalProvider(LocalGlintColors provides semanticColors) {
        MaterialTheme(
            colorScheme = colorScheme,
            content = content
        )
    }
}
