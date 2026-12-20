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
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberUpdatedState
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.semantics.LiveRegionMode
import androidx.compose.ui.semantics.liveRegion
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.unit.dp
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusShapes
import com.d365fo.mobileops.presentation.common.theme.FocusType
import kotlinx.coroutines.delay

/** How long "counted" shows. */
private const val DONE_MS = 2_500L

/** "Counted", for a moment over the foot of the screen; [key] starts it again for the same words. */
@Composable
fun DoneBar(text: String, key: Any?, onShown: () -> Unit, modifier: Modifier = Modifier) {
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

/** A sheet on the dimmed screen, closed by its button or Back. The scanner keeps working under it. */
@Composable
private fun BoxScope.BottomSheet(edge: androidx.compose.ui.graphics.Color, onDismiss: () -> Unit, content: @Composable ColumnScope.() -> Unit) {
    BackHandler(onBack = onDismiss)
    Box(
        Modifier
            .matchParentSize()
            .clickable(interactionSource = remember { MutableInteractionSource() }, indication = null) {},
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
    BottomSheet(if (kind == BandKind.Warn) FocusColors.warnEdge else look.iconTint, onOk) {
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
