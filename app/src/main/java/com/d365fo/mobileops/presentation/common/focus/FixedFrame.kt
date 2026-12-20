package com.d365fo.mobileops.presentation.common.focus

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.MoreHoriz
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusShapes
import com.d365fo.mobileops.presentation.common.theme.FocusType
import kotlinx.coroutines.delay

/**
 * The fixed layout (user, 20 Dec 2026, version E of docs/mocks/handheld-fixed-layout-variations.html): the
 * question with its scan field, one line for where the worker is, the details, the buttons - each always in its
 * own place. A message never moves them: what needs an answer is a [MessageSheet] from the bottom, "counted" a
 * [DoneBar] just above the buttons, and what lasts takes the place of the line under the scan field.
 */
@Composable
fun ColumnScope.FixedFrame(
    question: String,
    place: PlaceLine,
    field: @Composable () -> Unit,
    busy: Boolean = false,
    /** Shown over the foot of the details for a moment; [doneKey] starts it again for the same words. */
    done: String? = null,
    doneKey: Any? = null,
    onDoneShown: () -> Unit = {},
    details: @Composable ColumnScope.() -> Unit,
) {
    Column(Modifier.fillMaxWidth().background(FocusColors.surface)) {
        Text(
            question.breakAfterHyphens(),
            style = FocusType.rowTitle,
            color = FocusColors.ink,
            modifier = Modifier
                .padding(start = FocusDimens.side, end = FocusDimens.side, top = 10.dp, bottom = 6.dp)
                .semantics { liveRegion = LiveRegionMode.Polite; heading() },
        )
        Box(Modifier.padding(horizontal = FocusDimens.side)) { field() }
        // Its room is always there, so looking an item up moves nothing.
        Box(Modifier.fillMaxWidth().padding(top = 4.dp).height(4.dp)) {
            if (busy) LinearProgressIndicator(Modifier.fillMaxWidth(), color = FocusColors.action, trackColor = FocusColors.divider)
        }
    }
    PlaceRow(place)
    Box(Modifier.weight(1f).fillMaxWidth()) {
        Column(
            Modifier
                .fillMaxWidth()
                .verticalScroll(rememberScrollState())
                .padding(horizontal = FocusDimens.side, vertical = 12.dp),
            content = details,
        )
        if (done != null) DoneBar(done, doneKey, onDoneShown, Modifier.align(Alignment.BottomCenter))
    }
}

/** The line under the scan field: where the worker is, or ([kind] set) what lasts, such as a recount. [onMore] opens the full text. */
data class PlaceLine(val title: String, val detail: String = "", val kind: BandKind? = null, val onMore: (() -> Unit)? = null)

@Composable
private fun PlaceRow(line: PlaceLine) {
    val look = line.kind?.look()
    val ink = look?.text ?: FocusColors.ink
    Row(
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(12.dp),
        modifier = Modifier
            .fillMaxWidth()
            .background(look?.bg ?: FocusColors.page)
            .then(if (look != null) Modifier.leftEdge(if (line.kind == BandKind.Warn) FocusColors.warnEdge else look.iconTint, 4.dp) else Modifier)
            .then(line.onMore?.let { Modifier.clickable(role = Role.Button, onClickLabel = "Read more", onClick = it) } ?: Modifier)
            .heightIn(min = 56.dp)
            .padding(horizontal = FocusDimens.side, vertical = 4.dp),
    ) {
        if (look != null) Icon(look.icon, contentDescription = look.label, tint = look.iconTint, modifier = Modifier.size(26.dp))
        Column(Modifier.weight(1f)) {
            Text(line.title.breakAfterHyphens(), style = FocusType.unitLine, color = ink)
            if (line.detail.isNotBlank()) Text(line.detail.breakAfterHyphens(), style = FocusType.rowDetail, color = look?.text ?: FocusColors.muted)
        }
        if (line.onMore != null) Icon(Icons.AutoMirrored.Filled.KeyboardArrowRight, contentDescription = null, tint = ink)
    }
    Box(Modifier.fillMaxWidth().height(1.dp).background(FocusColors.divider))
}

/** What is known so far, one row each; blank ones are left out and [big] is the number that matters. */
@Composable
fun DetailRows(rows: List<Pair<String, String>>, big: Pair<String, String>? = null) {
    val shown = rows.filter { it.second.isNotBlank() }
    Column(Modifier.fillMaxWidth().background(FocusColors.surface).border(1.dp, FocusColors.divider).padding(horizontal = 12.dp)) {
        (shown.map { it to false } + listOfNotNull(big?.let { it to true })).forEachIndexed { i, (row, isBig) ->
            if (i > 0) Box(Modifier.fillMaxWidth().height(1.dp).background(FocusColors.divider))
            Row(
                verticalAlignment = Alignment.CenterVertically,
                horizontalArrangement = Arrangement.spacedBy(12.dp),
                modifier = Modifier.fillMaxWidth().padding(vertical = 7.dp),
            ) {
                Text(row.first, style = FocusType.rowDetail, color = FocusColors.muted)
                Text(
                    row.second.breakAfterHyphens(),
                    style = if (isBig) FocusType.rowCount else FocusType.unitLine,
                    color = if (isBig) FocusColors.navy else FocusColors.ink,
                    textAlign = TextAlign.End,
                    modifier = Modifier.weight(1f),
                )
            }
        }
    }
}

/** How long "counted" shows. */
private const val DONE_MS = 2_500L

@Composable
private fun DoneBar(text: String, key: Any?, onShown: () -> Unit, modifier: Modifier) {
    val latest by rememberUpdatedState(onShown)
    LaunchedEffect(text, key) { delay(DONE_MS); latest() }
    Row(
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(12.dp),
        modifier = modifier
            .padding(horizontal = FocusDimens.side, vertical = 6.dp)
            .fillMaxWidth()
            .background(FocusColors.okBg)
            .border(1.dp, FocusColors.okIcon)
            .heightIn(min = 48.dp)
            .semantics { liveRegion = LiveRegionMode.Polite }
            .padding(horizontal = 14.dp, vertical = 6.dp),
    ) {
        Icon(Icons.Filled.CheckCircle, contentDescription = "Done", tint = FocusColors.okIcon, modifier = Modifier.size(26.dp))
        Text(text.breakAfterHyphens(), style = FocusType.remaining, color = FocusColors.okText, modifier = Modifier.weight(1f))
    }
}

/** A sheet on the dimmed screen. The scanner keeps working under it. */
@Composable
private fun BoxScope.BottomSheet(edge: androidx.compose.ui.graphics.Color, onDismiss: () -> Unit, tapOutsideCloses: Boolean, content: @Composable ColumnScope.() -> Unit) {
    BackHandler(onBack = onDismiss)
    Box(
        Modifier
            .matchParentSize()
            .clickable(interactionSource = remember { MutableInteractionSource() }, indication = null) { if (tapOutsideCloses) onDismiss() },
    )
    Column(
        Modifier
            .align(Alignment.BottomCenter)
            .widthIn(max = 560.dp)
            .fillMaxWidth()
            .shadow(16.dp, FocusShapes.sheet)
            .clip(FocusShapes.sheet)
            .background(FocusColors.surface)
            .topEdge(edge, 6.dp)
            .clickable(interactionSource = remember { MutableInteractionSource() }, indication = null) {},
        content = content,
    )
}

/**
 * What the worker has to read: from the bottom, over the buttons, so nothing is closed or posted before it is
 * answered. OK or Back closes it; so does the next scan, because the flow clears its message then.
 */
@Composable
fun BoxScope.MessageSheet(kind: BandKind, title: String, text: String, onOk: () -> Unit) {
    val look = kind.look()
    BottomSheet(if (kind == BandKind.Warn) FocusColors.warnEdge else look.iconTint, onOk, tapOutsideCloses = false) {
        Column(
            Modifier
                .weight(1f, fill = false)
                .verticalScroll(rememberScrollState())
                .heightIn(min = 150.dp)
                .semantics { liveRegion = LiveRegionMode.Assertive }
                .padding(start = FocusDimens.side, end = FocusDimens.side, top = 22.dp, bottom = 12.dp),
        ) {
            Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
                Icon(look.icon, contentDescription = look.label, tint = look.iconTint, modifier = Modifier.size(30.dp))
                Text(title, style = FocusType.homeRow, color = look.text, modifier = Modifier.weight(1f))
            }
            Text(text.breakAfterHyphens(), style = FocusType.pill, color = FocusColors.ink, modifier = Modifier.padding(top = 12.dp))
        }
        FocusButton("OK", onClick = onOk, primary = true, modifier = Modifier.fillMaxWidth().padding(start = FocusDimens.side, end = FocusDimens.side, bottom = 16.dp))
    }
}

/** The "..." at the left of the buttons: everything that is not the next step. */
@Composable
fun MoreButton(onClick: () -> Unit, enabled: Boolean = true) {
    val inRow = LocalInActionRow.current
    Box(
        contentAlignment = Alignment.Center,
        modifier = Modifier
            .width(80.dp)
            .then(if (inRow) Modifier.fillMaxHeight() else Modifier)
            .heightIn(min = FocusDimens.button)
            .alpha(if (enabled) 1f else 0.45f)
            .clip(FocusShapes.button)
            .background(FocusColors.surface)
            .border(1.dp, FocusColors.link, FocusShapes.button)
            .clickable(enabled = enabled, role = Role.Button, onClick = guardedClick(onClick)),
    ) { Icon(Icons.Filled.MoreHoriz, contentDescription = "More actions", tint = FocusColors.link, modifier = Modifier.size(30.dp)) }
}

/** The actions behind [MoreButton]. */
@Composable
fun BoxScope.ActionsSheet(onDismiss: () -> Unit, content: @Composable ColumnScope.() -> Unit) {
    BottomSheet(FocusColors.teal, onDismiss, tapOutsideCloses = true) {
        Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(start = FocusDimens.side, top = 6.dp, end = 4.dp)) {
            Text("Actions", style = FocusType.rowTitle, color = FocusColors.navy, modifier = Modifier.weight(1f).semantics { heading() })
            IconButton(onClick = onDismiss, modifier = Modifier.size(48.dp)) { Icon(Icons.Filled.Close, contentDescription = "Close", tint = FocusColors.ink) }
        }
        Column(Modifier.weight(1f, fill = false).verticalScroll(rememberScrollState()).padding(bottom = 12.dp), content = content)
    }
}

/** One action: a tap ([onClick]), or a choice on the right ([trailing]). */
@Composable
fun ActionSheetRow(icon: ImageVector, title: String, detail: String? = null, onClick: (() -> Unit)? = null, trailing: (@Composable () -> Unit)? = null) {
    Box(Modifier.fillMaxWidth().height(1.dp).background(FocusColors.divider))
    Row(
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(14.dp),
        modifier = Modifier
            .fillMaxWidth()
            .then(onClick?.let { Modifier.clickable(role = Role.Button, onClick = it) } ?: Modifier)
            .heightIn(min = 60.dp)
            .padding(horizontal = FocusDimens.side, vertical = 8.dp),
    ) {
        Icon(icon, contentDescription = null, tint = FocusColors.navy, modifier = Modifier.size(26.dp))
        Column(Modifier.weight(1f)) {
            Text(title, style = FocusType.homeRow, color = FocusColors.ink)
            detail?.let { Text(it, style = FocusType.rowDetail, color = FocusColors.muted) }
        }
        trailing?.invoke()
    }
}
