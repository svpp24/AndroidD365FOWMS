package com.d365fo.mobileops.presentation.modules.invjournal

import com.d365fo.mobileops.presentation.common.focus.FocusDimens
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ListAlt
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.Warehouse
import androidx.compose.material.icons.outlined.QrCodeScanner
import androidx.compose.material3.HorizontalDivider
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
import com.d365fo.mobileops.data.repository.DraftLine
import com.d365fo.mobileops.presentation.common.components.DropdownField
import com.d365fo.mobileops.presentation.common.components.DropdownOption
import com.d365fo.mobileops.presentation.common.components.OutlinedTextField
import com.d365fo.mobileops.presentation.common.focus.BandKind
import com.d365fo.mobileops.presentation.common.focus.FocusButton
import com.d365fo.mobileops.presentation.common.focus.FocusCaption
import com.d365fo.mobileops.presentation.common.focus.FocusCenter
import com.d365fo.mobileops.presentation.common.focus.FocusChip
import com.d365fo.mobileops.presentation.common.focus.FocusScreen
import com.d365fo.mobileops.presentation.common.focus.FocusTask
import com.d365fo.mobileops.presentation.common.focus.FocusTaskBox
import com.d365fo.mobileops.presentation.common.focus.HoldToConfirmButton
import com.d365fo.mobileops.presentation.common.focus.ListTaskBox
import com.d365fo.mobileops.presentation.common.focus.ScanPillField
import com.d365fo.mobileops.presentation.common.focus.TabletMode
import com.d365fo.mobileops.presentation.common.focus.TaskIcons
import com.d365fo.mobileops.presentation.common.focus.tabletMode
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusType
import com.d365fo.mobileops.presentation.modules.ordercreate.BusyLine
import com.d365fo.mobileops.presentation.modules.ordercreate.CreatedOrderCard
import com.d365fo.mobileops.presentation.modules.ordercreate.DiscardDialog
import com.d365fo.mobileops.presentation.modules.ordercreate.LastAddedCenter
import com.d365fo.mobileops.presentation.modules.ordercreate.ListCaption
import com.d365fo.mobileops.presentation.modules.ordercreate.NumberDialog
import com.d365fo.mobileops.presentation.modules.ordercreate.OrderLineCard
import com.d365fo.mobileops.presentation.modules.ordercreate.OrderLinesScreen
import com.d365fo.mobileops.presentation.modules.ordercreate.OrderMenuItem
import com.d365fo.mobileops.presentation.modules.ordercreate.OrderToolsMenu
import com.d365fo.mobileops.presentation.modules.ordercreate.RemoveLineDialog
import com.d365fo.mobileops.presentation.modules.ordercreate.StockPickerPage
import com.d365fo.mobileops.presentation.modules.ordercreate.VariantPickerDialog
import com.d365fo.mobileops.presentation.modules.ordercreate.rememberLastAdded
import com.d365fo.mobileops.presentation.modules.ordercreate.savedTask
import com.d365fo.mobileops.presentation.modules.stepflow.bandOf

/**
 * Inventory adjustment - see [AdjustmentCreateViewModel]: the warehouse and a note, then scan
 * items; each line says Add stock or Remove stock. Hold to create; a supervisor posts it.
 */
@Composable
fun AdjustmentCreateScreen(onBack: () -> Unit, viewModel: AdjustmentCreateViewModel = hiltViewModel()) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    val journals by viewModel.journals.collectAsStateWithLifecycle()
    var showLines by rememberSaveable { mutableStateOf(false) }
    var confirmDiscard by remember { mutableStateOf(false) }
    val draft = state.draft
    val lastAdded = rememberLastAdded(draft.lines)
    val title = "Inventory adjustment"

    AdjustmentDialogs(state, viewModel)
    if (confirmDiscard) {
        DiscardDialog(what = "adjustment", lines = draft.lines.size, onKeep = { confirmDiscard = false }, onDiscard = { confirmDiscard = false; viewModel.discard() })
    }

    if (showLines && state.started && draft.lines.isNotEmpty()) {
        OrderLinesScreen(
            title = "Adjustment lines",
            lines = draft.lines,
            showPrice = false,
            currency = "",
            footer = adjustmentSize(draft.lines),
            onLine = { viewModel.editLine(it) },
            onClose = { showLines = false },
            onRemove = { viewModel.removeLine(it) },
            // No - / + here: on a removal line they would read backwards. Tap the line to change it.
            onChangeQty = null,
        )
        return
    }

    state.pending?.takeIf { it.choosingStock && it.stock != null }?.let { pending ->
        StockPickerPage(title = title, item = pending.item, rows = pending.stock.orEmpty(), onPick = viewModel::pickStock, onDismiss = viewModel::cancelPending)
        return
    }

    if (!state.started) {
        // -- Step 1: warehouse and note, the journal just saved and the latest made here --------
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
                                placeholder = "Warehouse to adjust",
                                onPick = viewModel::pickWarehouse,
                            )
                            Text("NOTE", style = FocusType.caption, color = FocusColors.caption)
                            OutlinedTextField(
                                value = draft.note,
                                onValueChange = viewModel::setNote,
                                singleLine = true,
                                label = { Text("Why - shown on the journal (optional)") },
                                modifier = Modifier.fillMaxWidth(),
                            )
                        }
                    }
                } else {
                    item(key = "saved") { FocusTaskBox(savedTask(submitted, "Adjustment"), Modifier.padding(horizontal = FocusDimens.side, vertical = 8.dp)) }
                }
                val shown = if (submitted != null) listOf(submitted) else journals.take(3)
                if (shown.isNotEmpty()) {
                    item(key = "caption") { ListCaption("Your adjustments", "Newest") }
                    items(shown, key = { it.id }) { CreatedOrderCard(it) }
                }
            }
        }
        return
    }

    // -- Step 2: lines ---------------------------------------------------------------------------
    FocusScreen(
        title = title,
        onBack = onBack,
        sidePane = {
            FocusCaption("Lines · ${draft.lines.size}", modifier = Modifier.padding(start = FocusDimens.side, end = FocusDimens.side, top = 14.dp, bottom = 6.dp))
            HorizontalDivider(color = FocusColors.divider)
            var confirming by remember { mutableStateOf<DraftLine?>(null) }
            confirming?.let { line -> RemoveLineDialog(line, onRemove = { confirming = null; viewModel.removeLine(line) }, onKeep = { confirming = null }) }
            if (draft.lines.isEmpty()) {
                Text("Scanned items show here.", style = FocusType.rowDetail, color = FocusColors.muted, modifier = Modifier.padding(com.d365fo.mobileops.presentation.common.focus.FocusDimens.side))
            }
            LazyColumn {
                items(draft.lines.size) { i ->
                    val line = draft.lines[draft.lines.size - 1 - i]
                    OrderLineCard(line, showPrice = false, currency = "", onRemove = { confirming = line }) { viewModel.editLine(line) }
                }
            }
        },
        band = state.error?.takeIf { state.pending == null }?.let { bandOf(BandKind.Bad, it) },
        scanPill = { ScanPillField(label = "Scan an item to adjust", enabled = !state.busy) },
        topBarTrailing = {
            OrderToolsMenu(
                listOfNotNull(
                    OrderMenuItem("Change warehouse", Icons.Default.Warehouse, viewModel::changeWarehouse).takeIf { draft.lines.isEmpty() },
                    OrderMenuItem("Discard adjustment", Icons.Default.Delete, { confirmDiscard = true }).takeIf { draft.lines.isNotEmpty() },
                ),
            )
        },
        actions = if (draft.lines.isEmpty()) null else { {
            if (tabletMode() == TabletMode.Phone) FocusButton("Lines", onClick = { showLines = true }, icon = Icons.AutoMirrored.Filled.ListAlt, modifier = Modifier.weight(1f))
            HoldToConfirmButton("Create", onConfirm = viewModel::create, enabled = !state.busy, modifier = Modifier.weight(1f))
        } },
    ) {
        BusyLine(state.busy)
        if (lastAdded == null) {
            FocusCenter(
                task = FocusTask("Scan an item", "to add or remove stock", Icons.Outlined.QrCodeScanner),
                caption = "New adjustment",
                code = draft.warehouseId,
                unitLine = draft.note.ifBlank { null },
            )
        } else {
            LastAddedCenter(lastAdded, onTap = { viewModel.editLine(lastAdded) }, size = adjustmentSize(draft.lines))
        }
    }
}

/** "2 lines · 3 added · 5 removed" - what the journal does, in the line units. */
private fun adjustmentSize(lines: List<DraftLine>): String? {
    if (lines.isEmpty()) return null
    val added = lines.filter { it.qty > 0 }.sumOf { it.qty }
    val removed = lines.filter { it.qty < 0 }.sumOf { -it.qty }
    return listOfNotNull(
        if (lines.size == 1) "1 line" else "${lines.size} lines",
        added.takeIf { it > 0 }?.let { "${com.d365fo.mobileops.domain.order.qtyText(it)} added" },
        removed.takeIf { it > 0 }?.let { "${com.d365fo.mobileops.domain.order.qtyText(it)} removed" },
    ).joinToString(" · ")
}

@Composable
private fun AdjustmentDialogs(state: AdjustmentState, viewModel: AdjustmentCreateViewModel) {
    state.choosingVariant?.let { item -> VariantPickerDialog(item = item, onPick = viewModel::pickVariant, onDismiss = viewModel::cancelPending) }
    val pending = state.pending
    if (pending != null && state.enteringQty && !pending.choosingStock) {
        NumberDialog(
            title = "Quantity",
            subtitle = listOf(
                pending.item.itemId,
                pending.item.itemName,
                pending.variant.label,
                pending.pick?.label.orEmpty(),
                pending.unit.ifBlank { pending.item.inventUnit },
            ).filter { it.isNotBlank() }.joinToString(" · "),
            initial = if (pending.pick?.serialId?.isNotBlank() == true) 1.0 else null,
            rules = viewModel.quantityRules(pending),
            confirmLabel = "Add line",
            onConfirm = viewModel::addLine,
            onDismiss = viewModel::cancelPending,
            top = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    // The direction is chosen, never typed as a sign (plan, 14 Dec 2026).
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.fillMaxWidth()) {
                        FocusChip("Add stock", selected = pending.add == true, onClick = { viewModel.setDirection(true) }, modifier = Modifier.weight(1f))
                        FocusChip("Remove stock", selected = pending.add == false, onClick = { viewModel.setDirection(false) }, modifier = Modifier.weight(1f))
                    }
                    state.error?.let { Text(it, style = FocusType.rowDetail, color = FocusColors.badText) }
                    if (pending.units.size > 1 && pending.pick?.serialId.isNullOrBlank()) {
                        com.d365fo.mobileops.presentation.common.components.UnitChips(
                            units = pending.units,
                            lineUnit = pending.item.inventUnit,
                            selected = pending.unit.ifBlank { pending.item.inventUnit },
                            onSelect = viewModel::setUnit,
                        )
                    }
                }
            },
        )
    }
    state.editing?.let { line ->
        NumberDialog(
            title = if (line.qty < 0) "Quantity to remove" else "Quantity to add",
            subtitle = listOf(line.itemId, line.variant.label).filter { it.isNotBlank() }.joinToString(" · "),
            initial = kotlin.math.abs(line.qty),
            rules = null,
            confirmLabel = "Save",
            onConfirm = { viewModel.changeQuantity(line, it) },
            onDismiss = { viewModel.editLine(null) },
            onRemove = { viewModel.removeLine(line) },
        )
    }
}
