package com.d365fo.mobileops.presentation.modules.cyclecounting.bins

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyListScope
import androidx.compose.foundation.lazy.items
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clipToBounds
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.unit.dp
import com.d365fo.mobileops.presentation.common.focus.FocusDimens
import com.d365fo.mobileops.presentation.common.focus.FocusTag
import com.d365fo.mobileops.presentation.common.theme.FocusType
import com.d365fo.mobileops.presentation.common.focus.TagKind
import com.d365fo.mobileops.presentation.common.focus.breakAfterHyphens
import com.d365fo.mobileops.presentation.common.theme.FocusColors

/**
 * The state a box's top bar shows (user, 19 Dec 2026, mock handheld-bin-boxes.html; like the portal's bin tiles).
 * Status colours: the same in every colour scheme.
 */
enum class BoxLook(val bar: Color, val striped: Boolean = false) {
    ToCount(Color(0xFFA8A8A8)),
    Mine(Color(0xFFEA6A12)),
    Locked(Color(0xFFF1C21B), striped = true),
    Waiting(Color(0xFF0F62FE)),
    Counted(Color(0xFF24A148)),
    Empty(Color(0xFF009D9A)),
}

/** One box: the code (wraps, never cut off), a detail line and today's tag. */
data class BoxSpec(
    val key: String,
    val code: String,
    val detail: String?,
    val tag: Pair<String, TagKind>?,
    val look: BoxLook,
    val onClick: (() -> Unit)?,
)

/** Boxes per row for a list [width] wide: two on a handheld, more where there is room (unknown yet: two). */
fun boxColumns(width: androidx.compose.ui.unit.Dp): Int = (width.value / 170f).toInt().coerceIn(2, 6)

/** The boxes as rows of [cols], each row one lazy item. */
fun LazyListScope.boxGrid(prefix: String, boxes: List<BoxSpec>, cols: Int) {
    items(boxes.chunked(cols), key = { row -> prefix + row.first().key }) { row ->
        Row(
            Modifier.fillMaxWidth().padding(horizontal = FocusDimens.side, vertical = 4.dp),
            horizontalArrangement = Arrangement.spacedBy(8.dp),
        ) {
            row.forEach { BinBox(it, Modifier.weight(1f)) }
            repeat(cols - row.size) { Spacer(Modifier.weight(1f)) }
        }
    }
}

@Composable
fun BinBox(spec: BoxSpec, modifier: Modifier = Modifier) {
    Column(
        modifier
            .heightIn(min = 88.dp)
            .background(FocusColors.surface)
            .border(1.dp, FocusColors.divider)
            .clipToBounds()
            .then(if (spec.look.striped) Modifier.drawBehind {
                val step = 16.dp.toPx()
                var x = -size.height
                while (x < size.width) {
                    drawLine(Color(0xFFEFEFEF), Offset(x, size.height), Offset(x + size.height, 0f), strokeWidth = step / 2)
                    x += step
                }
            } else Modifier)
            .then(if (spec.onClick != null) Modifier.clickable(role = Role.Button, onClick = spec.onClick) else Modifier),
    ) {
        Box(Modifier.fillMaxWidth().height(5.dp).background(spec.look.bar))
        Column(Modifier.padding(horizontal = 10.dp, vertical = 8.dp), verticalArrangement = Arrangement.spacedBy(2.dp)) {
            Text(spec.code.breakAfterHyphens(), style = FocusType.rowCode, color = FocusColors.ink)
            spec.detail?.takeIf { it.isNotBlank() }?.let { Text(it, style = FocusType.rowDetail, color = FocusColors.muted) }
            spec.tag?.let { (text, kind) -> FocusTag(text, kind, Modifier.padding(top = 4.dp)) }
        }
    }
}
