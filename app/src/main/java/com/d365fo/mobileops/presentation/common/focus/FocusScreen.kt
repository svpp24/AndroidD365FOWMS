package com.d365fo.mobileops.presentation.common.focus

import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.BoxScope
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.RowScope
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusShapes
import com.d365fo.mobileops.presentation.common.theme.FocusType

/**
 * Every flow screen of the Focus design (brief section 6), top to bottom: [FlowTopBar], the
 * [ResultBand], the [ScanPill], the screen's [content] (normally a [FocusCenter], or a list on a
 * Lines screen) filling what is left, then the [RemainingLine] and the [ActionRow].
 *
 * The scan bar sits at the top, under the step it belongs to (user, 7 Dec 2026: "current step label
 * at top, then the scan field"): a step box in [content] takes it through [LocalScanPillSlot];
 * with none on screen it goes straight under the band.
 *
 * [overlay] is drawn over everything - the [QuantityPadSheet]. While it shows, the screen behind is
 * dimmed, as in the mock-ups.
 */
@Composable
fun FocusScreen(
    title: String,
    onBack: (() -> Unit)?,
    modifier: Modifier = Modifier,
    counter: String? = null,
    /** 0..1 when the document has a known total; null hides the line. */
    progress: Float? = null,
    band: BandState? = null,
    remaining: String? = null,
    scanPill: (@Composable () -> Unit)? = null,
    actions: (@Composable RowScope.() -> Unit)? = null,
    overlay: (@Composable BoxScope.() -> Unit)? = null,
    /** After the counter on the top bar - a flow's tools menu. */
    topBarTrailing: (@Composable RowScope.() -> Unit)? = null,
    /**
     * On a tablet (see [isWideLayout]) the flow's lines on the left, the scan and its result on
     * the right (user, 16 Nov 2026). Ignored on a phone, where Lines opens its own screen.
     */
    sidePane: (@Composable ColumnScope.() -> Unit)? = null,
    /** [sidePane] comes before the content (what goes in, the locations): left on a short screen too. */
    sideFirst: Boolean = false,
    content: @Composable ColumnScope.() -> Unit,
) {
    val latestPill by androidx.compose.runtime.rememberUpdatedState(scanPill)
    val movablePill = androidx.compose.runtime.remember { androidx.compose.runtime.movableContentOf { latestPill?.invoke() } }
    val slot = androidx.compose.runtime.remember { ScanPillSlot(movablePill) }
    val mode = tabletMode()
    val side = sidePane?.takeIf { mode != TabletMode.Phone }
    Box(
        modifier = modifier
            .fillMaxSize()
            .background(FocusColors.page),
    ) {
        Column(
            modifier = Modifier
                .fillMaxSize()
                .alpha(if (overlay != null) 0.3f else 1f),
        ) {
            FlowTopBar(title = title, onBack = onBack, counter = counter, trailing = topBarTrailing)
            // No progress line under the title (user, 17 Nov 2026) - the counter says it.
            val main: @Composable ColumnScope.() -> Unit = {
                band?.let {
                    if (it.autoHideMs != null) TimedResultBand(it, modifier = Modifier.padding(top = 16.dp))
                    else ResultBand(it, modifier = Modifier.padding(top = 16.dp))
                }
                if (scanPill != null && slot.owner == null) {
                    Box(Modifier.padding(start = FocusDimens.side, end = FocusDimens.side, top = 16.dp)) { movablePill() }
                }
                androidx.compose.runtime.CompositionLocalProvider(LocalScanPillSlot provides slot.takeIf { scanPill != null }) {
                    Column(
                        modifier = Modifier
                            .weight(1f)
                            .fillMaxWidth(),
                        content = content,
                    )
                }
            }
            val foot: @Composable ColumnScope.() -> Unit = {
                remaining?.let { RemainingLine(it) }
                if (actions != null) ActionRow(content = actions) else Spacer(Modifier.height(20.dp))
            }
            if (side != null && mode == TabletMode.Short) {
                // Little height (a vehicle mount): the scan on the left, its lines on the right.
                TwoPane(modifier = Modifier.weight(1f), leftShare = 0.46f, left = if (sideFirst) side else main, right = if (sideFirst) main else side)
                if (actions != null || remaining != null) foot()
            } else if (side != null && mode == TabletMode.Landscape) {
                // The buttons run the full width under both panes (mock, user 15 Dec 2026).
                TwoPane(modifier = Modifier.weight(1f), left = side, right = main)
                if (actions != null || remaining != null) foot()
            } else if (side != null) {
                // Portrait tablet: the scan on top, the lines below.
                Column(Modifier.weight(0.58f).fillMaxWidth()) { main(); foot() }
                Box(Modifier.fillMaxWidth().height(1.dp).background(FocusColors.divider))
                Column(Modifier.weight(0.42f).fillMaxWidth(), content = side)
            } else if (mode == TabletMode.Landscape && !LocalInPane.current) {
                // One list or form: in the middle, not stretched across the tablet.
                Column(
                    Modifier
                        .weight(1f)
                        .widthIn(max = ONE_PANE_MAX)
                        .fillMaxWidth()
                        .align(Alignment.CenterHorizontally),
                ) { main(); foot() }
            } else {
                main()
                foot()
            }
        }
        overlay?.invoke(this)
    }
}

/**
 * The flow top bar: back arrow (48dp target, 56dp tall bar), the title and a right-aligned
 * counter ("1 / 2", "BIN-A1", "7 / 18"). A long title wraps; the bar grows.
 */
@Composable
fun FlowTopBar(
    title: String,
    onBack: (() -> Unit)?,
    modifier: Modifier = Modifier,
    counter: String? = null,
    trailing: (@Composable RowScope.() -> Unit)? = null,
) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        modifier = modifier
            .fillMaxWidth()
            // Carbon header: navy, a 3dp teal edge under it (the scheme's header line), white text and icons.
            .background(FocusColors.navy)
            .bottomEdge(FocusColors.headerLine, if (LocalInPane.current) 4.dp else 3.dp)
            .heightIn(min = FocusDimens.topBar + if (LocalInPane.current) 12.dp else 0.dp)
            .padding(start = 8.dp, end = 8.dp, bottom = 3.dp),
    ) {
        if (onBack != null) {
            IconButton(onClick = onBack, modifier = Modifier.size(48.dp)) {
                Icon(
                    Icons.AutoMirrored.Filled.ArrowBack,
                    contentDescription = "Back",
                    tint = FocusColors.onBar,
                    modifier = Modifier.size(26.dp),
                )
            }
        } else {
            // The title starts where the rows under it do (the bar is padded 8 dp itself).
            Spacer(Modifier.size(FocusDimens.side - 8.dp))
        }
        Text(
            title.breakAfterHyphens(),
            style = FocusType.topBarTitle,
            color = FocusColors.onBar,
            modifier = Modifier
                .weight(1f)
                .padding(vertical = 8.dp)
                .semantics { heading() },
        )
        counter?.let {
            Text(
                it,
                style = FocusType.topBarCounter,
                color = FocusColors.onBar,
                textAlign = TextAlign.End,
                modifier = Modifier.padding(start = 8.dp, end = 12.dp),
            )
        }
        trailing?.let { t ->
            androidx.compose.runtime.CompositionLocalProvider(androidx.compose.material3.LocalContentColor provides FocusColors.onBar) { t(this) }
        }
    }
}

/** 6dp, rounded, navy on the divider colour - only when the document has a known total. */
@Composable
fun ProgressLine(progress: Float, modifier: Modifier = Modifier) {
    val fraction = progress.coerceIn(0f, 1f)
    Box(
        modifier = modifier
            .padding(horizontal = FocusDimens.side)
            .fillMaxWidth()
            .height(6.dp)
            .clip(FocusShapes.pill)
            .background(FocusColors.divider),
    ) {
        if (fraction > 0f) {
            Box(
                Modifier
                    .fillMaxHeight()
                    .fillMaxWidth(fraction)
                    .clip(FocusShapes.pill)
                    .background(FocusColors.navy),
            )
        }
    }
}

/** "1 line left", "11 bins left", "1 bin sent" - never names an item or a bin. */
@Composable
fun RemainingLine(text: String, modifier: Modifier = Modifier) {
    Text(
        text,
        style = FocusType.remaining,
        color = FocusColors.muted,
        textAlign = TextAlign.Center,
        modifier = modifier
            .fillMaxWidth()
            .padding(horizontal = FocusDimens.side)
            .padding(bottom = 4.dp),
    )
}

/** Up to two 64dp buttons, 16dp apart, 20dp from the edges - safe option left, action right. */
@Composable
fun ActionRow(modifier: Modifier = Modifier, content: @Composable RowScope.() -> Unit) {
    // Every button in the row as tall as the tallest (user, 18 Nov 2026: "buttons are uneven in
    // size" - a wrapped Hold to post return beside a one-line Lines).
    androidx.compose.runtime.CompositionLocalProvider(LocalInActionRow provides true) {
        Row(
            horizontalArrangement = Arrangement.spacedBy(16.dp),
            verticalAlignment = Alignment.Top,
            modifier = modifier
                .fillMaxWidth()
                .height(androidx.compose.foundation.layout.IntrinsicSize.Min)
                .padding(horizontal = FocusDimens.side, vertical = if (tabletMode() == TabletMode.Short) 8.dp else 16.dp),
            content = content,
        )
    }
}

/** True inside [ActionRow]: its buttons fill the row's height. */
val LocalInActionRow = androidx.compose.runtime.staticCompositionLocalOf { false }
