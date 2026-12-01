package com.d365fo.mobileops.presentation.common.tour

import androidx.compose.runtime.compositionLocalOf
import androidx.compose.runtime.mutableStateMapOf
import androidx.compose.ui.Modifier
import androidx.compose.ui.composed
import androidx.compose.ui.geometry.Rect
import androidx.compose.ui.layout.boundsInWindow
import androidx.compose.ui.layout.onGloballyPositioned

/*
 * The app tour and the start-up tour are gone (user, 1 Dec 2026: the screens explain themselves).
 * Only the position marks stay: Home and the bars still tag their elements, and nothing reads them.
 */

/** Where each marked element sits in the window, keyed by id - filled in by [tourTarget]. */
class TourTargets {
    val rects = mutableStateMapOf<String, Rect>()
}

/** Provided around the signed-in app (AppNavGraph); null elsewhere, and [tourTarget] does nothing then. */
val LocalTourTargets = compositionLocalOf<TourTargets?> { null }

/** Records this element's place in the window (see [TourTargets]). */
fun Modifier.tourTarget(id: String): Modifier = composed {
    val targets = LocalTourTargets.current ?: return@composed this
    onGloballyPositioned { targets.rects[id] = it.boundsInWindow() }
}
