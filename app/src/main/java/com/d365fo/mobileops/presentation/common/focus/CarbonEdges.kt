package com.d365fo.mobileops.presentation.common.focus

import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.unit.Dp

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
