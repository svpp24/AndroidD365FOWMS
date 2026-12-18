package com.d365fo.mobileops.presentation.modules.invjournal

import com.d365fo.mobileops.presentation.common.focus.tabletMode
import com.d365fo.mobileops.presentation.common.focus.TabletMode
import com.d365fo.mobileops.presentation.common.focus.FocusDimens
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Warehouse
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.hilt.navigation.compose.hiltViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.d365fo.mobileops.data.repository.BomKit
import com.d365fo.mobileops.data.repository.DraftLine
import com.d365fo.mobileops.domain.order.qtyText
import com.d365fo.mobileops.presentation.common.components.DropdownField
import com.d365fo.mobileops.presentation.common.components.DropdownOption
import com.d365fo.mobileops.presentation.common.components.OutlinedTextField
import com.d365fo.mobileops.presentation.common.focus.BandKind
import com.d365fo.mobileops.presentation.common.focus.FocusButton
import com.d365fo.mobileops.presentation.common.focus.FocusListRow
import com.d365fo.mobileops.presentation.common.focus.FocusScreen
import com.d365fo.mobileops.presentation.common.focus.FocusSearchField
import com.d365fo.mobileops.presentation.common.focus.FocusTaskBox
import com.d365fo.mobileops.presentation.common.focus.HoldToConfirmButton
import com.d365fo.mobileops.presentation.common.focus.ListTaskBox
import com.d365fo.mobileops.presentation.common.focus.RowState
import com.d365fo.mobileops.presentation.common.focus.ScanPillField
import com.d365fo.mobileops.presentation.common.focus.TaskIcons
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusType
import com.d365fo.mobileops.presentation.modules.ordercreate.BusyLine
import com.d365fo.mobileops.presentation.modules.ordercreate.CreatedOrderCard
import com.d365fo.mobileops.presentation.modules.ordercreate.DiscardDialog
import com.d365fo.mobileops.presentation.modules.ordercreate.ListCaption
import com.d365fo.mobileops.presentation.modules.ordercreate.NumberDialog
import com.d365fo.mobileops.presentation.modules.ordercreate.OrderLineCard
import com.d365fo.mobileops.presentation.modules.ordercreate.OrderMenuItem
import com.d365fo.mobileops.presentation.modules.ordercreate.OrderToolsMenu
import com.d365fo.mobileops.presentation.modules.ordercreate.RemoveLineDialog
import com.d365fo.mobileops.presentation.modules.ordercreate.StockPickerPage
import com.d365fo.mobileops.presentation.modules.ordercreate.VariantPickerDialog
import com.d365fo.mobileops.presentation.modules.ordercreate.savedTask
import com.d365fo.mobileops.presentation.modules.stepflow.bandOf

/**
 * Assemble kit - see [BomCreateViewModel]: the warehouse and a note, then the kits made (tap one
 * in the list or scan it) and how many. Hold to create; a supervisor posts the BOM journal.
 */
@Composable
fun BomCreateScreen(onBack: () -> Unit, viewModel: BomCreateViewModel = hiltViewModel()) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    val journals by viewModel.journals.collectAsStateWithLifecycle()
    var confirmDiscard by remember { mutableStateOf(false) }
    var filter by rememberSaveable { mutableStateOf("") }
    val draft = state.draft
    val title = "Assemble kit"

    BomDialogs(state, viewModel)
    if (confirmDiscard) {
        DiscardDialog(what = "kit assembly", lines = draft.lines.size, onKeep = { confirmDiscard = false }, onDiscard = { confirmDiscard = false; viewModel.discard() })
    }

    if (!state.started) {
        val submitted = state.submittedId?.let { id -> journals.firstOrNull { it.id == id } }
        FocusScreen(
            title = title,
            onBack = onBack,
            band = state.error?.let { bandOf(BandKind.Bad, it) },
            actions = if (submitted != null) { {
                FocusButton("Start another", onClick = viewModel::dismissResult, primary = true, modifier = Modifier.weight(1f))
            } } else { {
                FocusButton("Start", onClick = viewModel::start, primary = true, enabled = draft.warehouseId.isNotBlank(), modifier = Modifier.weight(1f))
            } },
        ) {
            LazyColumn(modifier = Modifier.weight(1f).fillMaxWidth()) {
                if (submitted == null) {
                    item(key = "task") { ListTaskBox("Choose the warehouse", TaskIcons.Place, step = true) }
                    item(key = "setup") {
                        Column(verticalArrangement = Arrangement.spacedBy(6.dp), modifier = Modifier.fillMaxWidth().padding(horizontal = FocusDimens.side, vertical = 8.dp)) {
                            Text("WAREHOUSE", style = FocusType.caption, color = FocusColors.caption)
                            DropdownField(
                                options = state.warehouses.map { DropdownOption(it.warehouseId, it.label) },
                                selectedId = draft.warehouseId,
                                placeholder = "Warehouse the kits are made in",
                                onPick = viewModel::pickWarehouse,
                            )
                            Text("NOTE", style = FocusType.caption, color = FocusColors.caption)
                            OutlinedTextField(
                                value = draft.note,
                                onValueChange = viewModel::setNote,
                                singleLine = true,
                                label = { Text("Shown on the journal (optional)") },
                                modifier = Modifier.fillMaxWidth(),
                            )
                        }
                    }
                } else {
                    item(key = "saved") { FocusTaskBox(savedTask(submitted, "Kit assembly"), Modifier.padding(horizontal = FocusDimens.side, vertical = 8.dp)) }
                }
                val shown = if (submitted != null) listOf(submitted) else journals.take(3)
                if (shown.isNotEmpty()) {
                    item(key = "caption") { ListCaption("Your kit assemblies", "Newest") }
                    items(shown, key = { it.id }) { CreatedOrderCard(it) }
                }
            }
        }
        return
    }

    state.pending?.takeIf { it.choosingStock && it.stock != null }?.let { pending ->
        StockPickerPage(title = "Ingredients", item = pending.item, rows = pending.stock.orEmpty(), onPick = viewModel::pickStock, onDismiss = viewModel::cancelPending)
        return
    }
    state.open?.let { made ->
        IngredientsPage(made, state, viewModel)
        return
    }

    // -- Step 2: the kits made, then the kits to choose from -------------------------------------
    val kits = state.kits.orEmpty().filter { k ->
        filter.isBlank() || k.itemId.contains(filter.trim(), ignoreCase = true) || k.itemName.contains(filter.trim(), ignoreCase = true)
    }
    var confirming by remember { mutableStateOf<DraftLine?>(null) }
    confirming?.let { line -> RemoveLineDialog(line, onRemove = { confirming = null; viewModel.removeLine(line) }, onKeep = { confirming = null }) }
    val onePane = tabletMode() == TabletMode.Phone
    FocusScreen(
        title = title,
        onBack = onBack,
        // With the room for it, the kits to make show beside (or under) the kits to choose from.
        sidePane = {
            ListCaption("Kits to make · ${draft.warehouseId}", draft.note.ifBlank { null })
            if (draft.lines.isEmpty()) Note("The kits you add show here, with their ingredients.")
            LazyColumn(Modifier.weight(1f).fillMaxWidth()) { madeLines(draft.lines, state.kits, onRemove = { confirming = it }, onEdit = viewModel::editLine, onOpen = viewModel::open) }
        },
        band = state.error?.takeIf { state.choosing == null }?.let { bandOf(BandKind.Bad, it) },
        scanPill = { ScanPillField(label = "Scan the item to make", enabled = !state.busy) },
        topBarTrailing = {
            OrderToolsMenu(
                listOfNotNull(
                    OrderMenuItem("Reload kits", Icons.Default.Refresh, viewModel::loadKits),
                    OrderMenuItem("Change warehouse", Icons.Default.Warehouse, viewModel::changeWarehouse).takeIf { draft.lines.isEmpty() },
                    OrderMenuItem("Discard kit assembly", Icons.Default.Delete, { confirmDiscard = true }).takeIf { draft.lines.isNotEmpty() },
                ),
            )
        },
        actions = if (draft.lines.isEmpty()) null else { {
            HoldToConfirmButton("Create", onConfirm = viewModel::create, enabled = !state.busy && state.ready, modifier = Modifier.weight(1f))
        } },
    ) {
        BusyLine(state.busy || state.loadingKits)
        LazyColumn(modifier = Modifier.weight(1f).fillMaxWidth()) {
            if (draft.lines.isNotEmpty() && onePane) {
                item(key = "made-caption") { ListCaption("Kits to make · ${draft.warehouseId}", draft.note.ifBlank { null }) }
                madeLines(draft.lines, state.kits, onRemove = { confirming = it }, onEdit = viewModel::editLine, onOpen = viewModel::open)
            } else {
                item(key = "task") { ListTaskBox("Choose a kit, or scan any item and add its ingredients", TaskIcons.Pick, step = true) }
            }
            item(key = "kits-caption") { ListCaption("Kits with a bill of materials or formula", state.kits?.size?.toString()) }
            item(key = "filter") {
                FocusSearchField(value = filter, onValueChange = { filter = it }, placeholder = "Kit number or name", modifier = Modifier.padding(horizontal = FocusDimens.side, vertical = 6.dp))
            }
            when {
                state.kits == null && state.loadingKits -> item(key = "loading") { Note("Loading the kits…") }
                state.kits == null -> item(key = "none") { Note("The kits are not loaded. Reload them from the menu when online.") }
                kits.isEmpty() -> item(key = "empty") { Note(if (filter.isBlank()) "No item has an active approved bill of materials or formula." else "No kit matches \"$filter\".") }
                else -> items(kits, key = { "k-" + it.itemId }) { kit ->
                    FocusListRow(
                        title = kit.itemId,
                        titleIsCode = true,
                        subtitle = listOf(kit.itemName, componentsText(kit)).filter { it.isNotBlank() }.joinToString("\n"),
                        chevron = true,
                        onClick = { viewModel.choose(kit) },
                    )
                }
            }
        }
    }
}

/** The kits to make, each with its ingredients for the quantity made. */
private fun androidx.compose.foundation.lazy.LazyListScope.madeLines(
    lines: List<DraftLine>,
    kits: List<BomKit>?,
    onRemove: (DraftLine) -> Unit,
    onEdit: (DraftLine) -> Unit,
    onOpen: (DraftLine) -> Unit,
) {
    lines.forEach { line ->
        item(key = "l-" + line.id) {
            OrderLineCard(line, showPrice = false, currency = "", onRemove = { onRemove(line) }) { onEdit(line) }
        }
        // Its ingredients for the quantity made; a draft saved before they were kept takes them from the list.
        if (line.own) {
            item(key = "p-" + line.id) {
                Column(Modifier.padding(start = 24.dp)) {
                    line.ingredients.forEach { PartRow(it) { onOpen(line) } }
                    FocusListRow(
                        title = if (line.ingredients.isEmpty()) "Add its ingredients" else "Change the ingredients",
                        subtitle = if (line.ingredients.isEmpty()) "The journal can't be created without them" else null,
                        state = if (line.ingredients.isEmpty()) RowState.Warn else RowState.Plain,
                        chevron = true,
                        onClick = { onOpen(line) },
                    )
                }
            }
            return@forEach
        }
        val parts = line.components.ifEmpty { kits?.firstOrNull { it.itemId.equals(line.itemId, ignoreCase = true) }?.components.orEmpty() }
        if (parts.isNotEmpty()) {
            item(key = "p-" + line.id) {
                Column(Modifier.padding(start = 24.dp)) {
                    parts.forEach { part ->
                        FocusListRow(
                            title = part.itemId,
                            titleIsCode = true,
                            subtitle = listOf(part.itemName, "Ingredient").filter { it.isNotBlank() }.joinToString(" · "),
                            count = "${partQtyText(part.qty * line.qty)} ${part.unit}".trim(),
                        )
                    }
                }
            }
        }
    }
}

/** An ingredient chosen here, with where it is taken from. */
@Composable
private fun PartRow(part: DraftLine, onRemove: (() -> Unit)? = null, onClick: () -> Unit) = OrderLineCard(part, showPrice = false, currency = "", onRemove = onRemove, onClick = onClick)

/** What one item is made from: scan an ingredient, where it is taken from and how much of it in all. */
@Composable
private fun IngredientsPage(made: DraftLine, state: BomState, viewModel: BomCreateViewModel) {
    var removing by remember { mutableStateOf<DraftLine?>(null) }
    removing?.let { part -> RemoveLineDialog(part, onRemove = { removing = null; viewModel.removePart(part) }, onKeep = { removing = null }) }
    androidx.activity.compose.BackHandler { viewModel.open(null) }
    FocusScreen(
        title = "Ingredients",
        onBack = { viewModel.open(null) },
        band = state.error?.let { bandOf(BandKind.Bad, it) },
        scanPill = { ScanPillField(label = "Scan an ingredient", enabled = !state.busy) },
        actions = if (made.ingredients.isEmpty()) null else { {
            FocusButton("Done", onClick = { viewModel.open(null) }, primary = true, enabled = !state.busy, modifier = Modifier.weight(1f))
        } },
    ) {
        BusyLine(state.busy)
        LazyColumn(modifier = Modifier.weight(1f).fillMaxWidth()) {
            item(key = "task") { ListTaskBox(if (made.ingredients.isEmpty()) "Scan an ingredient" else "Scan the next ingredient", TaskIcons.Pick, step = true) }
            item(key = "made-caption") { ListCaption("Item to make", null) }
            item(key = "made") { OrderLineCard(made, showPrice = false, currency = "") { viewModel.editLine(made) } }
            item(key = "parts-caption") { ListCaption("Ingredients for all ${qtyText(made.qty)} ${made.unitId}".trim(), made.ingredients.size.toString(), info = "Enter what is used in all, not for one.") }
            if (made.ingredients.isEmpty()) item(key = "none") { Note("The ingredients you scan show here.") }
            items(made.ingredients, key = { it.id }) { part -> PartRow(part, onRemove = { removing = part }) { viewModel.editPart(part) } }
        }
    }
}

@Composable
private fun Note(text: String) =
    Text(text, style = FocusType.rowDetail, color = FocusColors.muted, modifier = Modifier.padding(horizontal = FocusDimens.side, vertical = 12.dp))

/** An ingredient's quantity to 4 decimals, as the portal shows it: a formula's yield makes long ones. */
internal fun partQtyText(qty: Double): String = qtyText(kotlin.math.round(qty * 10_000) / 10_000)

/** "Uses 2 × CHP-1001, 1 × CHP-1002" - what one kit takes. */
private fun componentsText(kit: BomKit): String =
    if (kit.components.isEmpty()) "" else "Uses " + kit.components.joinToString(", ") { "${partQtyText(it.qty)} ${it.unit.ifBlank { "×" }} ${it.itemId}" }

@Composable
private fun BomDialogs(state: BomState, viewModel: BomCreateViewModel) {
    state.choosing?.let { kit ->
        NumberDialog(
            title = "Kits to make",
            subtitle = listOf(kit.itemId, kit.itemName, componentsText(kit)).filter { it.isNotBlank() }.joinToString(" · "),
            initial = null,
            rules = null,
            confirmLabel = "Add line",
            onConfirm = viewModel::addLine,
            onDismiss = { viewModel.choose(null) },
            extraLabel = "Use other ingredients",
            onExtra = viewModel::ownInsteadOfKit,
        )
    }
    state.choosingVariant?.let { item -> VariantPickerDialog(item = item, onPick = viewModel::pickVariant, onDismiss = viewModel::cancelPending) }
    state.pending?.takeIf { !it.choosingStock }?.let { pending ->
        NumberDialog(
            title = if (state.open == null) "Quantity made" else "Quantity used",
            subtitle = listOf(
                pending.item.itemId, pending.item.itemName, pending.variant.label, pending.pick?.label.orEmpty(),
                pending.unit.ifBlank { pending.item.inventUnit },
                state.open?.let { "for all ${qtyText(it.qty)} ${it.unitId} of ${it.itemId}" }.orEmpty(),
            ).filter { it.isNotBlank() }.joinToString(" · "),
            initial = if (pending.pick?.serialId?.isNotBlank() == true) 1.0 else null,
            rules = null,
            confirmLabel = if (state.open == null) "Next" else "Add ingredient",
            onConfirm = viewModel::addPending,
            onDismiss = viewModel::cancelPending,
            top = if (pending.units.size > 1 && pending.pick?.serialId.isNullOrBlank()) ({
                com.d365fo.mobileops.presentation.common.components.UnitChips(
                    units = pending.units, lineUnit = pending.item.inventUnit, selected = pending.unit.ifBlank { pending.item.inventUnit }, onSelect = viewModel::setUnit,
                )
            }) else null,
        )
    }
    state.editingPart?.let { part ->
        NumberDialog(
            title = "Quantity used",
            subtitle = listOf(part.itemId, part.itemName, part.variant.label, part.unitId).filter { it.isNotBlank() }.joinToString(" · "),
            initial = part.qty,
            rules = null,
            confirmLabel = "Save",
            onConfirm = { viewModel.changePart(part, it) },
            onDismiss = { viewModel.editPart(null) },
            onRemove = { viewModel.removePart(part) },
        )
    }
    state.editing?.let { line ->
        NumberDialog(
            title = if (line.own) "Quantity made" else "Kits to make",
            subtitle = listOf(line.itemId, line.itemName, if (line.own) "the ingredients stay as entered" else "").filter { it.isNotBlank() }.joinToString(" · "),
            initial = line.qty,
            rules = null,
            confirmLabel = "Save",
            onConfirm = { viewModel.changeQuantity(line, it) },
            onDismiss = { viewModel.editLine(null) },
            onRemove = { viewModel.removeLine(line) },
        )
    }
}
