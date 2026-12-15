package com.d365fo.mobileops.presentation.common.focus

import androidx.compose.ui.unit.Dp
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.padding
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.unit.dp
import com.d365fo.mobileops.presentation.common.theme.FocusColors

/** How the app lays out on this screen (user, 16 Nov 2026; every standard size 15 Dec 2026). */
enum class TabletMode { Phone, Landscape, Portrait, Short }

/**
 * The layout for a space of [width] x [height] dp (mock app-any-screen-size.html). It goes by the
 * space, not the device: side by side when wide, stacked on an upright tablet, else one pane.
 */
fun layoutFor(width: Int, height: Int): TabletMode = when {
    width > height && width >= SHORT_FROM_DP && height < SHORT_BELOW_DP -> TabletMode.Short
    width > height && width >= SHORT_FROM_DP && (width >= TWO_PANE_FROM_DP || height < WIDE_FROM_DP) -> TabletMode.Landscape
    width >= WIDE_FROM_DP && height >= WIDE_FROM_DP -> TabletMode.Portrait
    else -> TabletMode.Phone
}

/** Text and size tokens for a space. [text] is on top of the worker's own text size. */
data class ScreenFit(
    val text: Float = 1f,
    val side: Dp = 20.dp,
    val topBar: Dp = 56.dp,
    val row: Dp = 60.dp,
    val button: Dp = 64.dp,
    /** Smallest thing to tap: never under 48 dp, for gloves. */
    val touch: Dp = 56.dp,
)

fun fitFor(width: Int, height: Int): ScreenFit = when {
    layoutFor(width, height) == TabletMode.Short -> ScreenFit(text = 0.92f, side = 16.dp, topBar = 44.dp, row = 52.dp, button = 48.dp, touch = 48.dp)
    width < COMPACT_BELOW_DP -> ScreenFit(text = 0.88f, side = 12.dp, topBar = 48.dp, row = 52.dp, button = 52.dp, touch = 52.dp)
    layoutFor(width, height) == TabletMode.Portrait || width >= TWO_PANE_FROM_DP ->
        ScreenFit(text = 1.1f, side = 28.dp, topBar = 64.dp, row = 68.dp)
    else -> ScreenFit()
}

/**
 * Whether the app may turn with the device (user, 15 Dec 2026: tablets and vehicle mounts only). A
 * tablet is 600 dp or more on its short side; a vehicle mount stands sideways when not rotated. A
 * handheld stays upright, so the screen doesn't flip while its worker scans.
 */
fun mayRotate(widthPx: Int, heightPx: Int, density: Float, quarterTurned: Boolean): Boolean {
    val naturallyWide = if (quarterTurned) heightPx > widthPx else widthPx > heightPx
    return naturallyWide || minOf(widthPx, heightPx) / density >= WIDE_FROM_DP
}

@Composable
fun tabletMode(): TabletMode {
    val c = LocalConfiguration.current
    return layoutFor(c.screenWidthDp, c.screenHeightDp)
}

/** Two panes side by side. */
@Composable
fun isWideLayout(): Boolean = tabletMode().let { it == TabletMode.Landscape || it == TabletMode.Short }

const val COMPACT_BELOW_DP = 360
const val SHORT_FROM_DP = 480
const val SHORT_BELOW_DP = 480
const val WIDE_FROM_DP = 600
const val TWO_PANE_FROM_DP = 840

/** A single list or form is no wider than this on a landscape tablet, in the middle. */
val ONE_PANE_MAX = 720.dp

/** True inside [TwoPane]: a screen there fills its pane, and its top bar is as tall as Home's beside it. */
val LocalInPane = androidx.compose.runtime.staticCompositionLocalOf { false }

/** The share of the width the left pane takes. */
const val LEFT_PANE_SHARE = 0.4f

/** Two panes with a hairline between them: [left] (a list, a menu) and [right] (what is open). */
@Composable
fun TwoPane(
    modifier: Modifier = Modifier,
    leftShare: Float = LEFT_PANE_SHARE,
    left: @Composable ColumnScope.() -> Unit,
    right: @Composable ColumnScope.() -> Unit,
) {
    androidx.compose.runtime.CompositionLocalProvider(LocalInPane provides true) {
        Row(modifier = modifier.fillMaxSize().background(FocusColors.page)) {
            Column(Modifier.weight(leftShare).fillMaxHeight(), content = left)
            Box(Modifier.width(1.dp).fillMaxHeight().background(FocusColors.divider))
            Column(Modifier.weight(1f - leftShare).fillMaxHeight(), content = right)
        }
    }
}

/** One line in a flow's left pane: the item code, its name, how many. */
data class SideLine(val code: String, val name: String, val count: String)

/** A flow's lines for the left pane: a caption, then a row per line (newest first). */
@Composable
fun SideLines(caption: String, lines: List<SideLine>, empty: String) {
    FocusCaption(caption, modifier = Modifier.padding(start = FocusDimens.side, end = FocusDimens.side, top = 14.dp, bottom = 6.dp))
    androidx.compose.material3.HorizontalDivider(color = FocusColors.divider)
    if (lines.isEmpty()) {
        androidx.compose.material3.Text(
            empty,
            style = com.d365fo.mobileops.presentation.common.theme.FocusType.rowDetail,
            color = FocusColors.muted,
            modifier = Modifier.padding(FocusDimens.side),
        )
        return
    }
    androidx.compose.foundation.lazy.LazyColumn {
        items(lines.size) { i ->
            val line = lines[i]
            FocusListRow(title = line.code, titleIsCode = true, state = RowState.Done, subtitle = line.name, count = line.count)
        }
    }
}
