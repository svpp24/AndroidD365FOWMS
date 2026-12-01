package com.d365fo.mobileops.presentation.common.focus

import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.foundation.layout.padding

/*
 * Carbon's coloured edges (user, 1 Dec 2026: the app in the Carbon look): a note's left edge, the
 * task box's teal edge, the header's teal underline, a scan field's underline, a sheet's top edge.
 * Drawn behind the content, inside the element - no extra layout.
 */

fun Modifier.leftEdge(color: Color, width: Dp): Modifier = drawBehind {
    drawRect(color, size = Size(width.toPx(), size.height))
}

fun Modifier.bottomEdge(color: Color, width: Dp): Modifier = drawBehind {
    val w = width.toPx()
    drawRect(color, topLeft = Offset(0f, size.height - w), size = Size(size.width, w))
}

fun Modifier.topEdge(color: Color, width: Dp): Modifier = drawBehind {
    drawRect(color, size = Size(size.width, width.toPx()))
}

/** Carbon tag colours (app-carbon-all-screens.html `.t-*`). */
enum class TagKind(val bg: Color, val fg: Color) {
    Info(Color(0xFFDBEAFE), Color(0xFF1E3A8A)),
    Ok(Color(0xFFA7F0BA), Color(0xFF0E6027)),
    Warn(Color(0xFFFCF4D6), Color(0xFF8E6A00)),
    Violet(Color(0xFFE8DAFF), Color(0xFF6929C4)),
    Neutral(Color(0xFFE0E0E0), Color(0xFF393939)),
    Teal(Color(0xFF9EF0F0), Color(0xFF005D5D)),
    Error(Color(0xFFFFD7D9), Color(0xFFA2191F)),
}

/** A Carbon tag: a rounded label in its kind's colours - a row's state ("Locked", "Recount", "Counted"). */
@androidx.compose.runtime.Composable
fun FocusTag(text: String, kind: TagKind, modifier: Modifier = Modifier) {
    androidx.compose.material3.Text(
        text,
        style = com.d365fo.mobileops.presentation.common.theme.FocusType.rowDetail,
        color = kind.fg,
        modifier = modifier
            .drawBehind { drawRoundRect(kind.bg, cornerRadius = androidx.compose.ui.geometry.CornerRadius(size.height / 2f)) }
            .padding(horizontal = 12.dp, vertical = 4.dp),
    )
}
