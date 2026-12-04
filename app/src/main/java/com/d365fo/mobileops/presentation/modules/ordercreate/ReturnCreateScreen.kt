package com.d365fo.mobileops.presentation.modules.ordercreate

import androidx.compose.material.icons.outlined.QrCodeScanner
import com.d365fo.mobileops.presentation.common.focus.FocusTask
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ListAlt
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.Description
import androidx.compose.material.icons.filled.EditNote
import androidx.compose.material.icons.filled.PhotoCamera
import androidx.compose.material.icons.filled.Store
import com.d365fo.mobileops.presentation.common.components.AlertDialog
import androidx.compose.material3.MaterialTheme
import com.d365fo.mobileops.presentation.common.components.OutlinedTextField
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
import com.d365fo.mobileops.presentation.common.focus.BandKind
import com.d365fo.mobileops.presentation.common.focus.BandState
import com.d365fo.mobileops.presentation.common.focus.FocusButton
import com.d365fo.mobileops.presentation.common.focus.FocusCenter
import com.d365fo.mobileops.presentation.common.focus.FocusListRow
import com.d365fo.mobileops.presentation.common.focus.FocusScreen
import com.d365fo.mobileops.presentation.common.focus.HoldToConfirmButton
import com.d365fo.mobileops.presentation.common.focus.ScanPillField
import com.d365fo.mobileops.presentation.common.scan.CameraScannerSheet
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusType
import com.d365fo.mobileops.presentation.common.theme.WarehouseDimens
import com.d365fo.mobileops.presentation.modules.stepflow.bandOf

/**
 * Purchase return - see [ReturnCreateViewModel] - in the Focus design, on the existing steps:
 * the vendor (picked, or taken from the original PO scanned), the return reason and action,
 * items (stock and quantity asked as before), then Hold to post return - posting can't be undone.
 */
@Composable
fun ReturnCreateScreen(onBack: () -> Unit, viewModel: ReturnCreateViewModel = hiltViewModel()) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    val online by viewModel.online.collectAsStateWithLifecycle()
    val orders by viewModel.orders.collectAsStateWithLifecycle()
    var showCamera by remember { mutableStateOf(false) }
    var showLines by rememberSaveable { mutableStateOf(false) }
    var showReason by rememberSaveable { mutableStateOf(false) }
    var confirmDiscard by remember { mutableStateOf(false) }
    val draft = state.draft
    val lastAdded = rememberLastAdded(draft.lines)

    ReturnDialogs(state, viewModel)
    if (confirmDiscard) {
        DiscardDialog(what = "return", lines = draft.lines.size, onKeep = { confirmDiscard = false }, onDiscard = { confirmDiscard = false; viewModel.discard() })
    }
    if (showCamera) {
        CameraScannerSheet(onDecoded = { viewModel.onCameraDecoded(it); showCamera = false }, onDismiss = { showCamera = false }, field = com.d365fo.mobileops.data.sync.CameraField.ITEM)
    }

    if (showLines && draft.vendorAccount.isNotBlank() && draft.lines.isNotEmpty()) {
        OrderLinesScreen(
            title = "Return lines",
            lines = draft.lines,
            showPrice = false,
            currency = "",
            footer = orderSize(draft.lines),
            onLine = { viewModel.editLine(it) },
            onClose = { showLines = false },
            onRemove = { viewModel.removeLine(it) },
            onChangeQty = { line, qty -> viewModel.changeQuantity(line, qty) },
            capAtAvailable = true,
        )
        return
    }

    // "Choose the stock" as a page (user, 17 Nov 2026).
    state.pending?.takeIf { it.choosingStock && it.stock != null }?.let { pending ->
        StockPickerPage(
            title = "Return to vendor",
            item = pending.item,
            rows = pending.stock.orEmpty(),
            onPick = viewModel::pickStock,
            onDismiss = viewModel::cancelPending,
            allowAny = false,
        )
        return
    }

    if (draft.vendorAccount.isBlank()) {
        // -- Step 1: the vendor - picked, or taken from the original PO scanned ---------------
        val submitted = state.submittedId?.let { id -> orders.firstOrNull { it.id == id } }
        FocusScreen(
            title = "Return to vendor",
            onBack = onBack,
            band = state.error?.let { bandOf(BandKind.Bad, it) },
            scanPill = { ScanPillField(label = "Scan an item to return", enabled = !state.busy) },
            actions = if (submitted == null) null else { {
                FocusButton("Start another return", onClick = viewModel::dismissResult, modifier = Modifier.weight(1f))
            } },
        ) {
            BusyLine(state.busy)
            LazyColumn(modifier = Modifier.weight(1f).fillMaxWidth()) {
                // Keyed so the field keeps focus when the rows above go away as typing starts.
                if (submitted != null) {
                    // The saved return: its task box and card, no vendor search (user, 17 Nov 2026).
                    item(key = "saved-task") {
                        com.d365fo.mobileops.presentation.common.focus.FocusTaskBox(
                            savedTask(submitted, "Return"),
                            Modifier.padding(horizontal = 20.dp, vertical = 8.dp),
                        )
                    }
                    item(key = "orders-caption") { ListCaption("Your returns", "Newest") }
                    item(key = "submitted") { CreatedOrderCard(submitted) }
                    return@LazyColumn
                }
                item(key = "task") { com.d365fo.mobileops.presentation.common.focus.ListTaskBox("Choose the vendor", com.d365fo.mobileops.presentation.common.focus.TaskIcons.Vendor) }
                item(key = "vendor-search") {
                    TapToTypeField(
                        state.vendorQuery, viewModel::onVendorQuery, "Type to search vendor",
                        modifier = Modifier.padding(horizontal = 20.dp, vertical = 8.dp),
                    )
                }
                if (orders.isNotEmpty() && state.vendorQuery.isBlank()) {
                    item(key = "orders-caption") { ListCaption("Your returns", "Newest") }
                    items(orders.take(3), key = { it.id }) { order -> CreatedOrderCard(order) }
                }
                item(key = "vendor-caption") {
                    ListCaption(
                        "Vendors" + (if (state.vendorCount > 0) " · ${state.vendorCount}" else ""),
                        trailing = if (state.vendorCount == 0) (if (online) "Getting vendors…" else "No vendors yet - connect once") else null,
                    )
                }
                items(state.vendors, key = { it.accountNum }) { vendor ->
                    FocusListRow(
                        title = vendor.name,
                        subtitle = vendor.accountNum,
                        icon = Icons.Default.Store,
                        chevron = true,
                        onClick = { viewModel.pickVendor(vendor) },
                    )
                }
            }
        }
        return
    }

    // -- Step 2: reason and action, then lines -------------------------------------------------
    val hasReasons = state.reasons.isNotEmpty() || state.actions.isNotEmpty()
    val reasonUnset = (state.reasons.isNotEmpty() && draft.reasonCode.isBlank()) || (state.actions.isNotEmpty() && draft.actionCode.isBlank())
    // The reason step: until a reason and action are chosen, or when changed from the menu.
    val choosingReason = hasReasons && (showReason || (draft.lines.isEmpty() && reasonUnset))
    val reasonLabel = state.reasons.firstOrNull { it.code == draft.reasonCode }?.label
    FocusScreen(
        title = "Return to vendor",
        onBack = onBack,
        sidePane = {
            com.d365fo.mobileops.presentation.common.focus.FocusCaption(
                "Lines · ${draft.lines.size}",
                modifier = Modifier.padding(start = 20.dp, end = 20.dp, top = 14.dp, bottom = 6.dp),
            )
            androidx.compose.material3.HorizontalDivider(color = com.d365fo.mobileops.presentation.common.theme.FocusColors.divider)
            var confirming by androidx.compose.runtime.remember { androidx.compose.runtime.mutableStateOf<com.d365fo.mobileops.data.repository.DraftLine?>(null) }
            confirming?.let { line -> RemoveLineDialog(line, onRemove = { confirming = null; viewModel.removeLine(line) }, onKeep = { confirming = null }) }
            if (draft.lines.isEmpty()) {
                Text("Scanned items show here.", style = com.d365fo.mobileops.presentation.common.theme.FocusType.rowDetail, color = com.d365fo.mobileops.presentation.common.theme.FocusColors.muted, modifier = Modifier.padding(20.dp))
            }
            androidx.compose.foundation.lazy.LazyColumn {
                items(draft.lines.size) { i ->
                    val line = draft.lines[draft.lines.size - 1 - i]
                    OrderLineCard(line, showPrice = false, currency = "", onRemove = { confirming = line }) { viewModel.editLine(line) }
                }
            }
        },
        band = returnBand(state, lastAdded, reasonLabel, online),
        // Scans work on the reason step too (any order): an item scanned there is added.
        scanPill = { ScanPillField(label = "Scan an item to return", enabled = !state.busy) },
        topBarTrailing = {
            OrderToolsMenu(
                listOfNotNull(
                    OrderMenuItem("Camera scan", Icons.Default.PhotoCamera, { showCamera = true }, enabled = !state.busy),
                    OrderMenuItem("Change reason", Icons.Default.EditNote, { showReason = true }).takeIf { hasReasons && !choosingReason },
                    OrderMenuItem(if (draft.rmaNumber.isBlank()) "Add vendor RMA" else "Change RMA", Icons.Default.Description, { viewModel.editRma(true) }),
                    OrderMenuItem("Change vendor", Icons.Default.Store, viewModel::changeVendor).takeIf { draft.lines.isEmpty() },
                    OrderMenuItem("Discard return", Icons.Default.Delete, { confirmDiscard = true }),
                ),
            )
        },
        actions = {
            if (choosingReason) {
                FocusButton(
                    "Done",
                    onClick = { showReason = false },
                    primary = true,
                    enabled = !reasonUnset,
                    modifier = Modifier.weight(1f),
                )
            } else {
                if (draft.lines.isNotEmpty()) {
                    // A tablet shows the lines beside or under the scan, so no Lines button there.
                    if (com.d365fo.mobileops.presentation.common.focus.tabletMode() == com.d365fo.mobileops.presentation.common.focus.TabletMode.Phone) FocusButton("Lines", onClick = { showLines = true }, icon = Icons.AutoMirrored.Filled.ListAlt, modifier = Modifier.weight(1f))
                }
                HoldToConfirmButton(
                    "Post return",
                    onConfirm = viewModel::create,
                    enabled = !state.busy && draft.lines.isNotEmpty() && state.missing == null,
                    modifier = Modifier.weight(1f),
                )
            }
        },
    ) {
        BusyLine(state.busy)
        when {
            choosingReason -> ReasonChoice(state, viewModel, draft.vendorAccount, draft.vendorName)
            lastAdded != null -> LastAddedCenter(lastAdded, onTap = { viewModel.editLine(lastAdded) }, size = orderSize(draft.lines))
            else -> FocusCenter(
                task = FocusTask("Scan an item", "to add it to the return", androidx.compose.material.icons.Icons.Outlined.QrCodeScanner),
                caption = "New return",
                code = draft.vendorAccount,
                description = draft.vendorName.takeIf { it.isNotBlank() },
                unitLine = listOfNotNull(
                    "From ${draft.warehouseId}",
                    reasonLabel,
                    state.actions.firstOrNull { it.code == draft.actionCode }?.label,
                    draft.rmaNumber.takeIf { it.isNotBlank() }?.let { "RMA $it" },
                ).joinToString(" · "),
            )
        }
    }
}

/**
 * What went wrong, else what still stops the post (said as what is missing, not as an
 * instruction), else what the last scan added, else the return itself.
 */
internal fun returnBand(
    state: ReturnCreateState,
    lastAdded: com.d365fo.mobileops.data.repository.DraftLine?,
    reasonLabel: String?,
    online: Boolean,
): BandState? {
    val draft = state.draft
    state.error?.let { return bandOf(BandKind.Bad, it) }
    if (draft.lines.isNotEmpty()) {
        when {
            state.reasons.isNotEmpty() && draft.reasonCode.isBlank() -> return BandState(BandKind.Warn, "No return reason", "nothing posted")
            state.actions.isNotEmpty() && draft.actionCode.isBlank() -> return BandState(BandKind.Warn, "No return action", "nothing posted")
        }
    }
    // No "Added" or "New return" bars (user, 17 Nov 2026): the task box and card say it.
    return if (state.reasons.isEmpty() && !online) BandState(BandKind.Warn, "Reasons load when online", null) else null
}

/** The return reason and action: D365FO's own setup, any length - dropdowns, as before. */
@Composable
private fun ColumnScope.ReasonChoice(state: ReturnCreateState, viewModel: ReturnCreateViewModel, vendorAccount: String, vendorName: String) {
    Column(
        verticalArrangement = Arrangement.spacedBy(6.dp),
        modifier = Modifier.weight(1f).fillMaxWidth().verticalScroll(rememberScrollState()).padding(horizontal = 20.dp, vertical = 8.dp),
    ) {
        // The task box and the return's vendor, instead of the blue "New return" bar (17 Nov 2026).
        com.d365fo.mobileops.presentation.common.focus.FocusTaskBox(
            com.d365fo.mobileops.presentation.common.focus.FocusTask("Choose the reason", icon = com.d365fo.mobileops.presentation.common.focus.TaskIcons.Reason),
        )
        // One line, so both dropdowns stay in view above the scan box.
        Text(
            listOf(vendorAccount, vendorName).filter { it.isNotBlank() }.joinToString(" · "),
            style = FocusType.rowDetail,
            color = FocusColors.inkSoft,
            textAlign = androidx.compose.ui.text.style.TextAlign.Center,
            modifier = Modifier.fillMaxWidth().padding(top = 2.dp, bottom = 6.dp),
        )
        if (state.reasons.isNotEmpty()) {
            Text("RETURN REASON", style = FocusType.caption, color = FocusColors.caption)
            com.d365fo.mobileops.presentation.common.components.DropdownField(
                options = state.reasons.map { com.d365fo.mobileops.presentation.common.components.DropdownOption(it.code, it.label) },
                selectedId = state.draft.reasonCode,
                placeholder = "Reason",
                onPick = viewModel::pickReason,
            )
        }
        if (state.actions.isNotEmpty()) {
            Text("RETURN ACTION", style = FocusType.caption, color = FocusColors.caption, modifier = Modifier.padding(top = 12.dp))
            com.d365fo.mobileops.presentation.common.components.DropdownField(
                options = state.actions.map { com.d365fo.mobileops.presentation.common.components.DropdownOption(it.code, it.label) },
                selectedId = state.draft.actionCode,
                placeholder = "Action",
                onPick = viewModel::pickAction,
            )
        }
    }
}

/** The variant, stock, quantity and RMA steps - unchanged, with the same checks as before. */
@Composable
private fun ReturnDialogs(state: ReturnCreateState, viewModel: ReturnCreateViewModel) {
    val draft = state.draft
    state.choosingVariant?.let { item ->
        VariantPickerDialog(item = item, onPick = viewModel::pickVariant, onDismiss = viewModel::cancelPending)
    }
    state.pending?.let { pending ->
        if (pending.choosingStock && pending.stock != null) {
            // Shown as StockPickerPage by the screen.
        } else if (state.enteringQty) {
            NumberDialog(
                title = "Quantity",
                subtitle = listOf(pending.item.itemId, pending.item.itemName, pending.variant?.label.orEmpty(), pending.pick?.label.orEmpty(), pending.item.inventUnit)
                    .filter { it.isNotBlank() }.joinToString(" · "),
                initial = if (pending.pick?.serialId?.isNotBlank() == true) 1.0 else null,
                rules = viewModel.quantityRules(pending),
                confirmLabel = "Add line",
                onConfirm = viewModel::addLine,
                onDismiss = viewModel::cancelPending,
            )
        }
    }
    state.editing?.let { line ->
        NumberDialog(
            title = "Quantity",
            subtitle = listOf(line.itemId, line.variant.label, line.locationId.takeIf { it.isNotBlank() }?.let { "Location $it" }.orEmpty())
                .filter { it.isNotBlank() }.joinToString(" · "),
            initial = line.qty,
            rules = line.available?.let {
                com.d365fo.mobileops.domain.order.QuantityRules(
                    available = it,
                    availableWhere = line.locationId.takeIf { b -> b.isNotBlank() }?.let { b -> "at location $b" } ?: "to return",
                )
            },
            confirmLabel = "Save",
            onConfirm = { viewModel.changeQuantity(line, it) },
            onDismiss = { viewModel.editLine(null) },
            onRemove = { viewModel.removeLine(line) },
        )
    }
    if (state.editingRma) {
        var value by remember { mutableStateOf(draft.rmaNumber) }
        AlertDialog(
            onDismissRequest = { viewModel.editRma(false) },
            title = { Text("Vendor's RMA number") },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    Text("Optional.", style = MaterialTheme.typography.bodyMedium)
                    OutlinedTextField(value = value, onValueChange = { value = it.take(10) }, singleLine = true, label = { Text("RMA number (up to 10)") })
                }
            },
            confirmButton = {
                com.d365fo.mobileops.presentation.common.components.DialogButtonRow(
                    dismiss = { com.d365fo.mobileops.presentation.common.components.CancelOutlinedButton(onClick = { viewModel.editRma(false) }, modifier = Modifier.weight(1f).heightIn(min = WarehouseDimens.MinTouchTarget)) { Text("Cancel") } },
                    confirm = { com.d365fo.mobileops.presentation.common.components.ConfirmButton(onClick = { viewModel.setRma(value) }, modifier = Modifier.weight(1f).heightIn(min = WarehouseDimens.MinTouchTarget)) { Text("Save") } },
                )
            },
        )
    }
}
