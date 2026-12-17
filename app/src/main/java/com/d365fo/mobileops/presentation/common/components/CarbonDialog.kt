package com.d365fo.mobileops.presentation.common.components

import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.IntrinsicSize
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.RowScope
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.width
import androidx.compose.material3.LocalContentColor
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ProvideTextStyle
import androidx.compose.runtime.Composable
import androidx.compose.runtime.CompositionLocalProvider
import androidx.compose.runtime.staticCompositionLocalOf
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.window.Dialog
import androidx.compose.ui.window.DialogProperties
import com.d365fo.mobileops.presentation.common.focus.topEdge
import com.d365fo.mobileops.presentation.common.theme.FocusColors

/*
 * Dialogs in the Carbon look (user, 1 Dec 2026: "dialogs are not following carbon theme"), as the
 * mock draws them (Inventory hub mocks/app-carbon-all-screens.html, .dim/.dlg/.dt/.acts):
 *   a white, square box over the dimmed screen, 16dp from the edges; the title 20sp regular; the
 *   text 14sp in the soft ink; the actions as two equal buttons across the bottom, 56dp tall, no
 *   gaps but a 1dp divider, labels on the left - Keep / Cancel (grey) left, the action right
 *   (orange, or red when it deletes or signs out).
 *
 * [AlertDialog] here has Material's parameters, so a screen switches by importing this one in
 * place of androidx.compose.material3.AlertDialog. Inside it, [DialogButtonRow] and the
 * Cancel / Confirm buttons draw as the footer (see [LocalInCarbonDialog]).
 */

/** True inside a Carbon dialog's footer: the dialog buttons draw as flat, full-height footer cells. */
val LocalInCarbonDialog = staticCompositionLocalOf { false }

@Composable
fun AlertDialog(
    onDismissRequest: () -> Unit,
    confirmButton: @Composable () -> Unit,
    modifier: Modifier = Modifier,
    dismissButton: (@Composable () -> Unit)? = null,
    icon: (@Composable () -> Unit)? = null,
    title: (@Composable () -> Unit)? = null,
    text: (@Composable () -> Unit)? = null,
    containerColor: Color = FocusColors.surface,
    properties: DialogProperties = DialogProperties(),
) {
    Dialog(
        onDismissRequest = onDismissRequest,
        properties = DialogProperties(
            dismissOnBackPress = properties.dismissOnBackPress,
            dismissOnClickOutside = properties.dismissOnClickOutside,
            securePolicy = properties.securePolicy,
            usePlatformDefaultWidth = false,
        ),
    ) {
        val maxHeight = (LocalConfiguration.current.screenHeightDp * 0.9f).dp
        Column(
            modifier
                .padding(horizontal = 16.dp)
                // Not stretched across a tablet (15 Dec 2026).
                .widthIn(max = 560.dp)
                .fillMaxWidth()
                .heightIn(max = maxHeight)
                .background(containerColor),
        ) {
            if (icon != null) {
                Box(Modifier.padding(start = 16.dp, top = 16.dp, end = 16.dp)) {
                    CompositionLocalProvider(LocalContentColor provides FocusColors.inkSoft) { icon() }
                }
            }
            if (title != null) {
                Box(Modifier.fillMaxWidth().padding(start = 16.dp, top = 18.dp, end = 16.dp, bottom = 6.dp)) {
                    ProvideTextStyle(
                        MaterialTheme.typography.titleLarge.copy(fontSize = 20.sp, lineHeight = 26.sp, fontWeight = FontWeight.Normal, color = FocusColors.ink, textAlign = TextAlign.Start),
                    ) { CompositionLocalProvider(LocalContentColor provides FocusColors.ink) { title() } }
                }
            }
            if (text != null) {
                // weight(fill = false): long content (a list, a form) scrolls inside its own slot and the actions stay on screen.
                Box(Modifier.weight(1f, fill = false).fillMaxWidth().padding(start = 16.dp, end = 16.dp, top = if (title == null) 16.dp else 0.dp, bottom = 14.dp)) {
                    ProvideTextStyle(
                        MaterialTheme.typography.bodyMedium.copy(fontSize = 14.sp, lineHeight = 20.sp, color = FocusColors.inkSoft),
                    ) { CompositionLocalProvider(LocalContentColor provides FocusColors.inkSoft) { text() } }
                }
            }
            CompositionLocalProvider(LocalInCarbonDialog provides true) {
                Row(
                    Modifier.fillMaxWidth().height(IntrinsicSize.Min).topEdge(FocusColors.divider, 1.dp).padding(top = 1.dp)
                        .background(FocusColors.divider),
                    horizontalArrangement = Arrangement.spacedBy(1.dp),
                ) {
                    if (dismissButton != null) Box(Modifier.weight(1f).fillMaxHeight()) { dismissButton() }
                    Box(Modifier.weight(1f).fillMaxHeight()) { confirmButton() }
                }
            }
        }
    }
}

/** The three kinds of footer button: grey Keep / Cancel, orange action, red destructive action. */
enum class DialogAction {
    Secondary, Primary, Danger;

    // Read each time, so they follow the colour scheme (an enum's constructor values are fixed at start).
    val container: Color get() = when (this) { Secondary -> FocusColors.page; Primary -> FocusColors.action; Danger -> FocusColors.badIcon }
    val content: Color get() = when (this) { Secondary -> FocusColors.ink; Primary -> FocusColors.onAction; Danger -> Color.White }
}

/** One footer cell of a Carbon dialog: flat, at least 56dp, the label on the left (mock `.acts .btn`). */
@Composable
internal fun CarbonDialogButton(
    onClick: () -> Unit,
    kind: DialogAction,
    modifier: Modifier = Modifier,
    enabled: Boolean = true,
    content: @Composable RowScope.() -> Unit,
) {
    val click = workerClick(onClick)
    Row(
        modifier
            .fillMaxHeight()
            .heightIn(min = 56.dp)
            .background(if (enabled) kind.container else kind.container.copy(alpha = 0.45f))
            .clickable(enabled = enabled, onClick = click)
            .padding(horizontal = 16.dp, vertical = 8.dp),
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.Start,
    ) {
        ProvideTextStyle(MaterialTheme.typography.bodyLarge.copy(fontSize = 15.sp, fontWeight = FontWeight.Normal, color = kind.content, textAlign = TextAlign.Start)) {
            CompositionLocalProvider(LocalContentColor provides kind.content) { content() }
        }
    }
}

/** The footer of a Carbon dialog when it is a [DialogButtonRow]: Keep / Cancel left, the action right, a 1dp divider between. */
@Composable
internal fun CarbonDialogRow(
    dismiss: (@Composable RowScope.() -> Unit)?,
    confirm: @Composable RowScope.() -> Unit,
) {
    Row(
        Modifier.fillMaxWidth().height(IntrinsicSize.Min).background(FocusColors.divider),
        horizontalArrangement = Arrangement.spacedBy(1.dp),
    ) {
        dismiss?.invoke(this)
        confirm()
    }
}

/** A 1dp divider, for a footer laid out by hand. */
@Composable
internal fun CarbonDialogDivider() = Box(Modifier.width(1.dp).fillMaxHeight().background(FocusColors.divider))
