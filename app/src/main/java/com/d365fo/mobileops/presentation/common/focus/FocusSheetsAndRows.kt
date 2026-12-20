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
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.Backspace
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.Menu
import androidx.compose.material.icons.filled.Mic
import androidx.compose.material.icons.filled.RadioButtonUnchecked
import androidx.compose.material.icons.filled.Warning
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.shadow
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.window.Popup
import androidx.compose.ui.window.PopupProperties
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusShapes
import com.d365fo.mobileops.presentation.common.theme.FocusType
import com.d365fo.mobileops.presentation.common.theme.WarehouseDimens

/**
 * The number pad that changes the big number (brief section 4.5): a bottom sheet over the dimmed
 * screen - "QUANTITY", the number in navy, keys 1-9, delete, 0 and an orange Set. The first key
 * replaces the number shown rather than adding to it (typing 5 over 10 gives 5, not 105).
 * [allowDecimal] adds a "." key for units that take decimals - the mock-up's pad has none, and
 * today's quantity entry accepts them. Tapping the dimmed area or Back closes it unchanged.
 */
@Composable
fun BoxScope.QuantityPadSheet(
    initial: String,
    onSet: (String) -> Unit,
    onDismiss: () -> Unit,
    allowDecimal: Boolean = false,
    /** "Enter the count", with what is counted under it (user, 17 Nov 2026); null shows "QUANTITY". */
    title: String? = null,
    subtitle: List<String> = emptyList(),
    /** Units to count in (user, 10 Dec 2026): a row of cards that scrolls sideways (mock C1) when there is more than one. */
    units: List<String> = emptyList(),
    unit: String = "",
    onUnit: (String) -> Unit = {},
    /** The inventory unit: first card, and what the factors are in. */
    inventoryUnit: String = "",
    /** How many inventory units one [unit] holds; null when not known. */
    unitFactor: (String) -> java.math.BigDecimal? = { null },
    /** The sum for what is typed, e.g. "2 Case × 6 Pcs = 12 Pcs"; null shows nothing. */
    math: (String) -> String? = { null },
    /**
     * A case barcode was scanned (part E2, 18 Dec 2026): how many inventory units one case holds. The pad then has two
     * fields, boxes and loose items, and Set gives the total in the inventory unit ("2 × 12 + 5 loose = 29").
     */
    pack: java.math.BigDecimal? = null,
    /** "BOX of 12 PCS". */
    packLabel: String = "",
    /** A microphone to say the number (user, 20 Dec 2026): it only fills the pad, the worker still presses Set. */
    voice: Boolean = false,
) {
    var boxes by remember(initial) { mutableStateOf(initial) }
    var loose by remember(initial) { mutableStateOf("") }
    var onLoose by remember(initial) { mutableStateOf(false) }
    val entry = if (pack != null && onLoose) loose else boxes
    fun setEntry(v: String) { if (pack != null && onLoose) loose = v else boxes = v }
    var replaceNext by remember(initial) { mutableStateOf(initial.isNotEmpty()) }
    fun key(edit: (String) -> String) {
        val base = if (replaceNext) "" else entry
        replaceNext = false
        setEntry(edit(base).take(12))
    }
    fun total(): String {
        if (pack == null) return entry.trimEnd('.')
        val b = boxes.trimEnd('.').toBigDecimalOrNull() ?: java.math.BigDecimal.ZERO
        val l = loose.trimEnd('.').toBigDecimalOrNull() ?: java.math.BigDecimal.ZERO
        return b.multiply(pack).add(l).stripTrailingZeros().toPlainString()
    }
    BackHandler(onBack = onDismiss)
    // The dimmed screen behind: tap closes.
    Box(
        Modifier
            .matchParentSize()
            .clickable(interactionSource = remember { MutableInteractionSource() }, indication = null, onClick = onDismiss),
    )
    Column(
        modifier = Modifier
            .align(Alignment.BottomCenter)
            // In the middle of a tablet, its keys not stretched across it (15 Dec 2026).
            .widthIn(max = 560.dp)
            .fillMaxWidth()
            .shadow(16.dp, FocusShapes.sheet)
            .clip(FocusShapes.sheet)
            .background(FocusColors.surface)
            .topEdge(FocusColors.teal, 3.dp)
            // Taps inside the sheet must not reach the dimmed area behind it.
            .clickable(interactionSource = remember { MutableInteractionSource() }, indication = null) {}
            .padding(FocusDimens.side),
    ) {
        if (title == null) {
            FocusCaption("Quantity")
        } else {
            var notHeard by remember(initial) { mutableStateOf<String?>(null) }
            Row(verticalAlignment = Alignment.Top) {
                Column(Modifier.weight(1f)) {
                    Text(title, style = FocusType.rowTitle, color = FocusColors.navy)
                    subtitle.filter { it.isNotBlank() }.forEachIndexed { i, line ->
                        Text(line, style = FocusType.rowDetail, color = if (i == 0) FocusColors.ink else FocusColors.muted)
                    }
                }
                if (voice) SayQuantityButton { heard ->
                    val said = SpokenQuantity.parse(heard)
                    if (said == null || said.length > 12) {
                        notHeard = heard.firstOrNull().orEmpty()
                    } else {
                        notHeard = null
                        setEntry(said)
                        // The next key types a new number, as over any number shown.
                        replaceNext = true
                    }
                }
            }
            notHeard?.let { Text("Heard “$it”. Say one number, or type it.", style = FocusType.rowDetail, color = FocusColors.actionTint) }
        }
        if (units.size > 1) UnitCards(units, unit, onUnit, inventoryUnit, unitFactor)
        if (pack != null) {
            // Boxes and loose items, side by side; a tap picks which one the keys type into.
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.fillMaxWidth().padding(top = 8.dp)) {
                listOf(false to packLabel.ifBlank { "Boxes" }, true to "Loose $inventoryUnit".trim()).forEach { (isLoose, label) ->
                    val v = if (isLoose) loose else boxes
                    val on = onLoose == isLoose
                    Column(
                        horizontalAlignment = Alignment.End,
                        modifier = Modifier.weight(1f).clip(FocusShapes.pill)
                            .background(if (on) FocusColors.page else FocusColors.surface)
                            .topEdge(if (on) FocusColors.teal else FocusColors.divider, if (on) 3.dp else 1.dp)
                            .clickable(role = Role.Button) { onLoose = isLoose; replaceNext = v.isNotEmpty() }
                            .padding(horizontal = 12.dp, vertical = 8.dp),
                    ) {
                        Text(label, style = FocusType.rowDetail, color = FocusColors.muted, textAlign = TextAlign.End, modifier = Modifier.fillMaxWidth())
                        Text(v.ifEmpty { "0" }, style = FocusType.padNumber, color = if (v.isEmpty()) FocusColors.caption else FocusColors.navy, textAlign = TextAlign.End, modifier = Modifier.fillMaxWidth())
                    }
                }
            }
            Text(
                "${boxes.ifEmpty { "0" }} × ${pack.stripTrailingZeros().toPlainString()} + ${loose.ifEmpty { "0" }} loose = ${total()} $inventoryUnit".trim(),
                style = FocusType.rowDetail, color = FocusColors.navy, textAlign = TextAlign.End, modifier = Modifier.fillMaxWidth().padding(top = 4.dp),
            )
        } else {
            Text(
                entry.ifEmpty { "0" },
                style = FocusType.padNumber,
                color = if (entry.isEmpty()) FocusColors.caption else FocusColors.navy,
                textAlign = TextAlign.End,
                modifier = Modifier.fillMaxWidth(),
            )
            math(entry.trimEnd('.'))?.let { sum ->
                Text(sum, style = FocusType.rowDetail, color = FocusColors.navy, textAlign = TextAlign.End, modifier = Modifier.fillMaxWidth())
            }
        }
        val canSet = if (pack != null) total() != "0" || boxes.isNotEmpty() || loose.isNotEmpty() else entry.isNotEmpty() && entry.trimEnd('.').isNotEmpty()
        val rows = buildList {
            add(listOf("1", "2", "3"))
            add(listOf("4", "5", "6"))
            add(listOf("7", "8", "9"))
            add(if (allowDecimal) listOf(".", "0", "⌫") else listOf("⌫", "0", "Set"))
        }
        Column(verticalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.padding(top = 8.dp)) {
            rows.forEach { row ->
                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    row.forEach { k ->
                        PadKey(
                            label = k,
                            enabled = k != "Set" || canSet,
                            modifier = Modifier.weight(1f),
                            onClick = {
                                when (k) {
                                    "Set" -> onSet(total())
                                    "⌫" -> { replaceNext = false; setEntry(entry.dropLast(1)) }
                                    "." -> key { if (it.contains('.')) it else it.ifEmpty { "0" } + "." }
                                    else -> key { it + k }
                                }
                            },
                        )
                    }
                }
            }
            if (allowDecimal) {
                FocusButton(
                    text = "Set",
                    onClick = { onSet(total()) },
                    primary = true,
                    enabled = canSet,
                    modifier = Modifier.fillMaxWidth(),
                )
            }
        }
    }
}

/**
 * The units as cards in one row that scrolls sideways (user, 10 Dec 2026: option C1 of
 * docs/mocks/count-pad-unit-cards-10.html): the inventory unit first, then smallest to biggest, each with
 * its picture ([UnitIcons]), its own name and how many inventory units it holds. The chosen one is kept in view.
 */
@Composable
private fun UnitCards(
    units: List<String>,
    unit: String,
    onUnit: (String) -> Unit,
    inventoryUnit: String,
    unitFactor: (String) -> java.math.BigDecimal?,
) {
    val isInv = { u: String -> inventoryUnit.isNotBlank() && u.equals(inventoryUnit, ignoreCase = true) }
    val ordered = remember(units, inventoryUnit) {
        units.filter(isInv) + units.filterNot(isInv).sortedBy { unitFactor(it)?.toDouble() ?: Double.MAX_VALUE }
    }
    val listState = androidx.compose.foundation.lazy.rememberLazyListState()
    val chosen = ordered.indexOfFirst { it.equals(unit, ignoreCase = true) }
    LaunchedEffect(chosen) { if (chosen >= 0) listState.animateScrollToItem(chosen) }
    androidx.compose.foundation.lazy.LazyRow(
        state = listState,
        horizontalArrangement = Arrangement.spacedBy(6.dp),
        modifier = Modifier.fillMaxWidth().padding(top = 8.dp),
    ) {
        items(ordered.size) { i ->
            val u = ordered[i]
            val on = i == chosen
            val factor = unitFactor(u)?.stripTrailingZeros()
            val inv = isInv(u)
            val colour = if (on) FocusColors.actionTint else FocusColors.navy
            Column(
                horizontalAlignment = Alignment.CenterHorizontally,
                modifier = Modifier
                    .width(88.dp)
                    .border(2.dp, if (on) FocusColors.actionTint else FocusColors.divider)
                    .background(if (on) FocusColors.actionTint.copy(alpha = 0.07f) else FocusColors.surface)
                    .clickable(role = Role.Button) { onUnit(u) }
                    .padding(vertical = 8.dp, horizontal = 4.dp),
            ) {
                Icon(
                    UnitIcons.vector(UnitIcons.pictureOf(u, factor?.toDouble(), inv)),
                    contentDescription = null,
                    tint = colour,
                )
                Text(u, style = FocusType.rowTitle, color = FocusColors.ink, textAlign = TextAlign.Center)
                Text(
                    if (inv || factor == null) "1" else "${factor.toPlainString()} $inventoryUnit",
                    style = FocusType.rowDetail,
                    color = FocusColors.muted,
                    textAlign = TextAlign.Center,
                )
            }
        }
    }
}

/** Android's own speech dialog, so the app needs no microphone permission; not shown on a device without one. */
@Composable
private fun SayQuantityButton(onHeard: (List<String>) -> Unit) {
    val context = androidx.compose.ui.platform.LocalContext.current
    val ask = remember {
        // The numbers are read in English, as the app is.
        val language = java.util.Locale.getDefault().takeIf { it.language == "en" } ?: java.util.Locale.US
        android.content.Intent(android.speech.RecognizerIntent.ACTION_RECOGNIZE_SPEECH)
            .putExtra(android.speech.RecognizerIntent.EXTRA_LANGUAGE_MODEL, android.speech.RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
            .putExtra(android.speech.RecognizerIntent.EXTRA_LANGUAGE, language.toLanguageTag())
            .putExtra(android.speech.RecognizerIntent.EXTRA_PREFER_OFFLINE, true)
            .putExtra(android.speech.RecognizerIntent.EXTRA_MAX_RESULTS, 5)
            .putExtra(android.speech.RecognizerIntent.EXTRA_PROMPT, "Say the quantity")
    }
    val listen = androidx.activity.compose.rememberLauncherForActivityResult(androidx.activity.result.contract.ActivityResultContracts.StartActivityForResult()) { r ->
        r.data?.getStringArrayListExtra(android.speech.RecognizerIntent.EXTRA_RESULTS)?.takeIf { it.isNotEmpty() }?.let(onHeard)
    }
    var available by remember { mutableStateOf(ask.resolveActivity(context.packageManager) != null) }
    if (!available) return
    androidx.compose.material3.IconButton(
        onClick = { runCatching { listen.launch(ask) }.onFailure { available = false } },
        modifier = Modifier.size(WarehouseDimens.MinTouchTarget),
    ) { Icon(Icons.Filled.Mic, contentDescription = "Say the quantity", tint = FocusColors.actionTint) }
}

@Composable
private fun PadKey(label: String, enabled: Boolean, modifier: Modifier, onClick: () -> Unit) {
    val set = label == "Set"
    Box(
        contentAlignment = Alignment.Center,
        modifier = modifier
            .heightIn(min = WarehouseDimens.MinTouchTarget)
            .clip(RoundedCornerShape(0.dp))
            .background(if (set) FocusColors.action else FocusColors.padKey)
            .clickable(enabled = enabled, role = Role.Button, onClick = onClick),
    ) {
        if (label == "⌫") {
            Icon(Icons.AutoMirrored.Filled.Backspace, contentDescription = "Delete digit", tint = FocusColors.ink)
        } else {
            Text(
                label,
                style = FocusType.padKey,
                color = when {
                    set && !enabled -> FocusColors.onAction.copy(alpha = 0.6f)
                    set -> FocusColors.onAction
                    else -> FocusColors.ink
                },
            )
        }
    }
}

/** What a [FocusListRow] says about its line: done (green tick), open (grey circle), warn, or plain. */
enum class RowState { Done, Open, Warn, Plain }

/**
 * A list row (Lines screens, open counts, enquiries): an icon coloured by [state], the title (in
 * the code font when [titleIsCode]), an optional subtitle, an optional count on the right ("1/1",
 * "12", or a word) and an optional chevron. 60dp minimum, divider underneath. Nothing truncates.
 */
@Composable
fun FocusListRow(
    title: String,
    modifier: Modifier = Modifier,
    state: RowState = RowState.Plain,
    icon: ImageVector? = null,
    subtitle: String? = null,
    count: String? = null,
    countColor: Color = FocusColors.muted,
    titleIsCode: Boolean = false,
    chevron: Boolean = false,
    onClick: (() -> Unit)? = null,
    /** After the count - e.g. a line's remove button. */
    trailing: (@Composable () -> Unit)? = null,
    /** A Carbon tag on the right ("Locked", "Recount", "Counted") - shown instead of [count]. */
    tag: Pair<String, TagKind>? = null,
) {
    val (shownIcon, tint) = when (state) {
        RowState.Done -> (icon ?: Icons.Filled.CheckCircle) to FocusColors.okIcon
        RowState.Open -> (icon ?: Icons.Filled.RadioButtonUnchecked) to FocusColors.iconMuted
        RowState.Warn -> (icon ?: Icons.Filled.Warning) to FocusColors.warnIcon
        RowState.Plain -> icon to FocusColors.navy
    }
    // Carbon list: white rows on the grey page, a hairline between them.
    Column(modifier = modifier.fillMaxWidth().background(FocusColors.surface)) {
        Row(
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(12.dp),
            modifier = Modifier
                .fillMaxWidth()
                .then(if (onClick != null) Modifier.clickable(role = Role.Button, onClick = guardedClick(onClick)) else Modifier)
                .heightIn(min = FocusDimens.listRow)
                .padding(horizontal = FocusDimens.side, vertical = 10.dp),
        ) {
            shownIcon?.let { Icon(it, contentDescription = state.label(), tint = tint, modifier = Modifier.size(26.dp)) }
            Column(modifier = Modifier.weight(1f)) {
                // The tag sits on the title's line, the detail line runs the full width under both
                // (user, 1 Dec 2026: "arrange properly").
                Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text(
                        title.breakAfterHyphens(),
                        style = if (titleIsCode) FocusType.rowCode else FocusType.rowTitle,
                        color = FocusColors.ink,
                        modifier = Modifier.weight(1f),
                    )
                    tag?.let { (text, kind) -> FocusTag(text, kind) }
                }
                subtitle?.takeIf { it.isNotBlank() }?.let {
                    Text(it, style = FocusType.rowDetail, color = FocusColors.muted)
                }
            }
            if (tag == null) count?.takeIf { it.isNotBlank() }?.let {
                val numeric = it.matches(Regex("^[0-9/ .]+$"))
                // Words on the right wrap within a third of the row, so the code keeps its line
                // (Plex Mono is wider than the old condensed font).
                Text(
                    it,
                    style = if (numeric) FocusType.rowCount else FocusType.rowWord,
                    color = countColor,
                    textAlign = androidx.compose.ui.text.style.TextAlign.End,
                    modifier = if (numeric) Modifier else Modifier.widthIn(max = if (tabletMode() == TabletMode.Phone) 104.dp else 160.dp),
                )
            }
            if (chevron) {
                Icon(Icons.AutoMirrored.Filled.KeyboardArrowRight, contentDescription = null, tint = FocusColors.iconMuted, modifier = Modifier.size(22.dp))
            }
            trailing?.invoke()
        }
        HorizontalDivider(color = FocusColors.divider)
    }
}

private fun RowState.label(): String? = when (this) {
    RowState.Done -> "Done"
    RowState.Open -> "Open"
    RowState.Warn -> "Check"
    RowState.Plain -> null
}

/** One item of a [FocusMenu]: an icon, a label, and red for Sign out. */
data class FocusMenuItem(val icon: ImageVector, val label: String, val color: Color? = null, val onClick: () -> Unit)

/** The hamburger: navy lines; open, a navy square with a white X. 48dp. */
@Composable
/** [onDark]: on a dark bar - a white icon, and a light wash when open. */
fun HamburgerButton(open: Boolean, onClick: () -> Unit, modifier: Modifier = Modifier, onDark: Boolean = false) {
    Box(
        contentAlignment = Alignment.Center,
        modifier = modifier
            .size(48.dp)
            .clip(RoundedCornerShape(0.dp))
            .background(if (open) (if (onDark) Color.White.copy(alpha = 0.18f) else FocusColors.navy) else Color.Transparent)
            .clickable(role = Role.Button, onClickLabel = if (open) "Close menu" else "Open menu", onClick = guardedClick(onClick)),
    ) {
        Icon(
            if (open) Icons.Filled.Close else Icons.Filled.Menu,
            contentDescription = if (open) "Close menu" else "Menu",
            tint = if (open || onDark) FocusColors.surface else FocusColors.navy,
            modifier = Modifier.size(26.dp),
        )
    }
}

/**
 * The hamburger's dropdown: the screen dims, a 250dp white card under the top right corner lists
 * [items], 68dp each. Tapping outside or Back closes it. Place it at the root of the screen.
 */
@Composable
fun FocusMenu(open: Boolean, onDismiss: () -> Unit, items: List<FocusMenuItem>) {
    if (!open) return
    Popup(onDismissRequest = onDismiss, properties = PopupProperties(focusable = true)) {
        Box(
            Modifier
                .fillMaxSize()
                .background(FocusColors.scrim)
                .clickable(interactionSource = remember { MutableInteractionSource() }, indication = null, onClick = onDismiss),
        ) {
            Column(
                modifier = Modifier
                    .align(Alignment.TopEnd)
                    .padding(top = 60.dp, end = 16.dp)
                    .width(250.dp)
                    .shadow(8.dp, RoundedCornerShape(0.dp))
                    .clip(RoundedCornerShape(0.dp))
                    .background(FocusColors.surface),
            ) {
                items.forEachIndexed { i, item ->
                    if (i > 0) HorizontalDivider(color = FocusColors.divider)
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(16.dp),
                        modifier = Modifier
                            .fillMaxWidth()
                            .clickable(role = Role.Button) {
                                onDismiss()
                                item.onClick()
                            }
                            .heightIn(min = FocusDimens.menuItem)
                            .padding(horizontal = 16.dp),
                    ) {
                        Icon(item.icon, contentDescription = null, tint = item.color ?: FocusColors.navy, modifier = Modifier.size(26.dp))
                        Text(item.label, style = FocusType.menuItem, color = item.color ?: FocusColors.ink)
                    }
                }
            }
        }
    }
}

/**
 * Home's On-hand panel: a navy 24dp card - package icon, "On-hand", "How many, and where?" - and
 * the white scan pill "Scan or type item".
 */
@Composable
fun HomeOnHandPanel(modifier: Modifier = Modifier, icon: ImageVector, onSubmit: ((String) -> Unit)? = null) {
    Column(
        modifier = modifier
            .fillMaxWidth()
            // Rounded corners on this card only (user, 7 Dec 2026), the scan field inside too.
            .clip(androidx.compose.foundation.shape.RoundedCornerShape(12.dp))
            .background(FocusColors.navy)
            .padding(FocusDimens.side),
    ) {
        // Little height (a vehicle mount): one line of heading, so Home's rows have room under the card.
        val short = tabletMode() == TabletMode.Short
        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(12.dp)) {
            Icon(icon, contentDescription = null, tint = FocusColors.surface, modifier = Modifier.size(if (short) 24.dp else 40.dp))
            Column {
                Text("On-hand", style = if (short) FocusType.rowTitle else FocusType.panelTitle, color = FocusColors.surface)
                if (!short) Text("How many, and where?", style = FocusType.panelSubtitle, color = FocusColors.navyText)
            }
        }
        // Typing an item here is a scan: Home routes it to On-hand like a trigger scan.
        ScanPillField(label = "Scan an item", onPanel = true, onSubmit = onSubmit, modifier = Modifier.padding(top = if (short) 8.dp else 16.dp).clip(androidx.compose.foundation.shape.RoundedCornerShape(6.dp)))
    }
}

/**
 * A Home row: 64dp, icon, title, the count on the right in the code font (red for Activity's
 * failed sends), chevron, divider. No badges.
 */
@Composable
fun HomeRow(
    icon: ImageVector,
    title: String,
    onClick: () -> Unit,
    modifier: Modifier = Modifier,
    count: String? = null,
    countColor: Color = FocusColors.muted,
    iconColor: Color = FocusColors.navy,
) {
    // Carbon list: white rows on the grey page, a hairline between them.
    Column(modifier = modifier.fillMaxWidth().background(FocusColors.surface)) {
        Row(
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(16.dp),
            modifier = Modifier
                .fillMaxWidth()
                .clickable(role = Role.Button, onClick = guardedClick(onClick))
                .heightIn(min = FocusDimens.homeRow)
                .padding(horizontal = FocusDimens.side, vertical = 8.dp),
        ) {
            Icon(icon, contentDescription = null, tint = iconColor, modifier = Modifier.size(28.dp))
            Text(title, style = FocusType.homeRow, color = FocusColors.ink, modifier = Modifier.weight(1f))
            count?.takeIf { it.isNotBlank() }?.let { Text(it, style = FocusType.rowCount, color = countColor) }
            Icon(Icons.AutoMirrored.Filled.KeyboardArrowRight, contentDescription = null, tint = FocusColors.iconMuted, modifier = Modifier.size(22.dp))
        }
        HorizontalDivider(color = FocusColors.divider)
    }
}
