package com.d365fo.mobileops.presentation.modules.ordercreate

import androidx.compose.material.icons.outlined.QrCodeScanner
import com.d365fo.mobileops.presentation.common.focus.FocusTask
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ListAlt
import androidx.compose.material.icons.filled.Delete
import androidx.compose.material.icons.filled.PhotoCamera
import androidx.compose.material.icons.filled.Store
import com.d365fo.mobileops.presentation.common.components.AlertDialog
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
import com.d365fo.mobileops.domain.order.amountText
import com.d365fo.mobileops.presentation.common.focus.BandKind
import com.d365fo.mobileops.presentation.common.focus.BandState
import com.d365fo.mobileops.presentation.common.focus.FocusButton
import com.d365fo.mobileops.presentation.common.focus.FocusCenter
import com.d365fo.mobileops.presentation.common.focus.FocusListRow
import com.d365fo.mobileops.presentation.common.focus.FocusScreen
import com.d365fo.mobileops.presentation.common.focus.HoldToConfirmButton
import com.d365fo.mobileops.presentation.common.focus.ScanPillField
import com.d365fo.mobileops.presentation.common.scan.CameraScannerSheet
import com.d365fo.mobileops.presentation.common.theme.WarehouseDimens
import com.d365fo.mobileops.presentation.modules.stepflow.bandOf
import com.d365fo.mobileops.util.Formatters

/**
 * PO creation - see [PoCreateViewModel] - in the Focus design (brief sections 6 and 9), on the
 * existing steps: choose the vendor, then scan items (each asks its quantity, with the item's
 * order rules), then hold to create. The band says what the last scan did, the centre shows the
 * last line added, and the order's lines open on demand.
 */
@Composable
fun PoCreateScreen(
    onBack: () -> Unit,
    /** Opens PO confirmation on a created order. */
    onConfirm: (String) -> Unit = {},
    viewModel: PoCreateViewModel = hiltViewModel(),
) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    val online by viewModel.online.collectAsStateWithLifecycle()
    val orders by viewModel.orders.collectAsStateWithLifecycle()
    val mayConfirm by viewModel.mayConfirm.collectAsStateWithLifecycle()
    val confirmedPurchIds by viewModel.confirmedPurchIds.collectAsStateWithLifecycle()
    /** "Confirm it now" on a created PO - for workers allowed to confirm, until it is confirmed. */
    // Creating a PO confirms it too (HSMobileOpsOrderCreateService::confirmCreated); the link
    // stays only for one that was created but could not be confirmed (needs approval first).
    fun confirmLabel(order: com.d365fo.mobileops.data.local.entity.CreatedOrderEntity) =
        if (mayConfirm && order.documentNumber !in confirmedPurchIds &&
            order.message?.startsWith("Created; not confirmed") == true
        ) "Confirm it now" else null
    var showCamera by remember { mutableStateOf(false) }
    var showLines by rememberSaveable { mutableStateOf(false) }
    var showItems by rememberSaveable { mutableStateOf(false) }
    var confirmDiscard by remember { mutableStateOf(false) }
    val draft = state.draft
    val lastAdded = rememberLastAdded(draft.lines)
    val busy = state.busy || state.pricing || state.refreshingVendors

    PoDialogs(state, viewModel, online)
    if (confirmDiscard) {
        DiscardDialog(what = "order", lines = draft.lines.size, onKeep = { confirmDiscard = false }, onDiscard = { confirmDiscard = false; viewModel.discard() })
    }
    if (showCamera) {
        CameraScannerSheet(onDecoded = { viewModel.onCameraDecoded(it); showCamera = false }, onDismiss = { showCamera = false }, field = com.d365fo.mobileops.data.sync.CameraField.ITEM)
    }
    val priced = draft.lines.isNotEmpty() && draft.lines.all { it.lineAmount != null }
    val total = if (priced) "Total ${amountText(draft.lines.sumOf { it.lineAmount ?: 0.0 })} ${draft.currencyCode}".trim() else null

    if (showLines && draft.vendorAccount.isNotBlank() && draft.lines.isNotEmpty()) {
        OrderLinesScreen(
            title = "PO lines",
            lines = draft.lines,
            showPrice = true,
            currency = draft.currencyCode,
            footer = total ?: "Priced by D365FO",
            onLine = { viewModel.editLine(it) },
            onClose = { showLines = false },
            onRemove = { viewModel.removeLine(it) },
            onChangeQty = { line, qty -> viewModel.changeQuantity(line, qty) },
        )
        return
    }

    if (showItems && draft.vendorAccount.isNotBlank()) {
        VendorItemsScreen(
            vendorName = draft.vendorName.ifBlank { draft.vendorAccount },
            state = state,
            inOrder = draft.lines.groupBy { it.itemId }.mapValues { (_, l) -> l.sumOf { it.qty } },
            lines = draft.lines,
            onChangeQty = { line, qty -> viewModel.changeQuantity(line, qty) },
            onRemoveLine = viewModel::removeLine,
            onEditLine = { viewModel.editLine(it) },
            onQuery = viewModel::onItemQuery,
            onRetry = viewModel::loadVendorItems,
            onPick = { showItems = false; viewModel.pickVendorItem(it) },
            // + on an item not on the order yet: its quantity opens, the list stays.
            onAdd = viewModel::pickVendorItem,
            onClose = { showItems = false },
        )
        return
    }

    if (draft.vendorAccount.isBlank()) {
        // -- Step 1: vendor, with the order just saved and the latest made here --------------
        val submitted = state.submittedId?.let { id -> orders.firstOrNull { it.id == id } }
        FocusScreen(
            title = "Create PO",
            onBack = onBack,
            band = state.error?.let { bandOf(BandKind.Bad, it) },
            actions = if (submitted == null) null else { {
                FocusButton("Start another order", onClick = viewModel::dismissResult, modifier = Modifier.weight(1f))
            } },
        ) {
            BusyLine(busy)
            LazyColumn(modifier = Modifier.weight(1f).fillMaxWidth()) {
                // Keyed: the rows above disappear with the first letter typed, and an unkeyed
                // field would be recomposed at a new index - losing focus and the next letters.
                if (submitted != null) {
                    // The saved order: its task box and card, no vendor search (user, 17 Nov 2026).
                    item(key = "saved-task") {
                        com.d365fo.mobileops.presentation.common.focus.FocusTaskBox(
                            savedTask(submitted, "Order"),
                            Modifier.padding(horizontal = 20.dp, vertical = 8.dp),
                        )
                    }
                    item(key = "orders-caption") { ListCaption("Your orders", "Newest") }
                    item(key = "submitted") {
                        CreatedOrderCard(submitted, actionLabel = confirmLabel(submitted), onAction = { submitted.documentNumber?.let(onConfirm) })
                    }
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
                    // The latest orders made here (they hide while searching).
                    item(key = "orders-caption") { ListCaption("Your orders", "Newest") }
                    items(orders.take(3), key = { it.id }) { order ->
                        CreatedOrderCard(order, actionLabel = confirmLabel(order), onAction = { order.documentNumber?.let(onConfirm) })
                    }
                }
                item(key = "vendor-caption") {
                    ListCaption(
                        "Vendors" + (if (state.vendorCount > 0) " · ${state.vendorCount}" else ""),
                        trailing = when {
                            state.vendorCount == 0 -> if (online) "Getting vendors…" else "No vendors yet - connect once"
                            online -> "Refresh" + (state.vendorsSavedAt?.let { " · ${Formatters.clockTime(it)}" } ?: "")
                            else -> state.vendorsSavedAt?.let { "Updated ${Formatters.clockTime(it)}" }
                        },
                        onTrailing = if (online && state.vendorCount > 0) ({ viewModel.refreshVendors(true) }) else null,
                    )
                }
                items(state.vendors, key = { it.accountNum }) { vendor ->
                    FocusListRow(
                        title = vendor.name,
                        subtitle = listOf(vendor.accountNum, vendor.currencyCode, vendor.paymentTerms).filter { it.isNotBlank() }.joinToString(" · "),
                        icon = Icons.Default.Store,
                        chevron = true,
                        onClick = { viewModel.pickVendor(vendor) },
                    )
                }
            }
        }
        return
    }

    // -- Step 2: lines ---------------------------------------------------------------------
    FocusScreen(
        title = "Create PO",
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
        band = poBand(state, lastAdded),
        scanPill = { ScanPillField(label = "Scan an item to order", enabled = !state.busy) },
        topBarTrailing = {
            OrderToolsMenu(
                listOfNotNull(
                    OrderMenuItem("Camera scan", Icons.Default.PhotoCamera, { showCamera = true }, enabled = !state.busy),
                    OrderMenuItem("Change vendor", Icons.Default.Store, viewModel::changeVendor).takeIf { draft.lines.isEmpty() },
                    OrderMenuItem("Discard order", Icons.Default.Delete, { confirmDiscard = true }),
                ),
            )
        },
        actions = {
            // The vendor's approved items, left of the create button (user, 16 Nov 2026).
            val phone = com.d365fo.mobileops.presentation.common.focus.tabletMode() == com.d365fo.mobileops.presentation.common.focus.TabletMode.Phone
            val itemCount = state.vendorItems?.size
            val three = phone && draft.lines.isNotEmpty()
            FocusButton(
                if (itemCount != null && (draft.lines.isEmpty() || !phone)) "Items · ${"%,d".format(itemCount)}" else "Items",
                onClick = {
                    if (state.vendorItems == null && !state.loadingVendorItems) viewModel.loadVendorItems()
                    showItems = true
                },
                icon = Icons.AutoMirrored.Filled.ListAlt,
                enabled = !state.busy,
                compact = three,
                modifier = Modifier.weight(1f),
            )
            if (draft.lines.isNotEmpty()) {
                // A tablet shows the lines beside or under the scan, so no Lines button there.
                if (com.d365fo.mobileops.presentation.common.focus.tabletMode() == com.d365fo.mobileops.presentation.common.focus.TabletMode.Phone) FocusButton("Lines", onClick = { showLines = true }, icon = Icons.AutoMirrored.Filled.ListAlt, compact = three, modifier = Modifier.weight(1f))
            }
            HoldToConfirmButton(
                "Create",
                onConfirm = viewModel::create,
                enabled = !state.busy && draft.lines.isNotEmpty(),
                compact = three,
                modifier = Modifier.weight(1f),
            )
        },
    ) {
        BusyLine(busy)
        if (lastAdded == null) {
            FocusCenter(
                task = FocusTask("Scan an item", "to add it to the order", androidx.compose.material.icons.Icons.Outlined.QrCodeScanner),
                caption = "New order",
                code = draft.vendorAccount,
                description = draft.vendorName.takeIf { it.isNotBlank() },
                unitLine = "To ${draft.warehouseId} · Delivery ${shortDate(draft.deliveryDate)}",
            )
        } else {
            LastAddedCenter(lastAdded, onTap = { viewModel.editLine(lastAdded) }, size = orderSize(draft.lines, total))
        }
    }
}

/** The band on the lines step: what went wrong, else what the last scan added, else the order. */
internal fun poBand(state: PoCreateState, lastAdded: com.d365fo.mobileops.data.repository.DraftLine?): BandState? {
    val draft = state.draft
    // No "Added" bar either: the green task box and the card say it (user, 17 Nov 2026).
    return state.error?.let { bandOf(BandKind.Bad, it) }
        // No "New order" bar: the card shows the vendor and warehouse. The task box says it now (user, 17 Nov 2026: remove the bar that only repeats the screen).
}

/** The quantity, price and variant steps - unchanged: the item's order rules are checked as before. */
@Composable
@OptIn(androidx.compose.foundation.layout.ExperimentalLayoutApi::class)
private fun PoDialogs(state: PoCreateState, viewModel: PoCreateViewModel, online: Boolean) {
    state.choosingVariant?.let { item ->
        VariantPickerDialog(item = item, onPick = viewModel::pickVariant, onDismiss = viewModel::cancelPending)
    }
    state.enteringQty?.let { pending ->
        NumberDialog(
            title = "Quantity",
            subtitle = listOf(pending.item.itemId, pending.item.itemName, pending.variant?.label.orEmpty(), pending.unit.ifBlank { pending.item.purchUnit }).filter { it.isNotBlank() }.joinToString(" · "),
            initial = pending.item.standardQty.takeIf { it > 0 && (pending.unit.isBlank() || pending.unit.equals(pending.item.purchUnit, true)) },
            rules = viewModel.quantityRulesFor(pending),
            confirmLabel = "Add line",
            onConfirm = viewModel::addLine,
            onDismiss = viewModel::cancelPending,
            // The unit to order in (user, 17 Nov 2026) - the purchase unit is chosen to start with.
            top = if (pending.units.size > 1) ({
                androidx.compose.foundation.layout.FlowRow(
                    horizontalArrangement = androidx.compose.foundation.layout.Arrangement.spacedBy(8.dp),
                    verticalArrangement = androidx.compose.foundation.layout.Arrangement.spacedBy(8.dp),
                    modifier = Modifier.fillMaxWidth().padding(top = 8.dp),
                ) {
                    pending.units.forEach { u ->
                        // "Box (12 Pcs)", as the other pads (user, 18 Nov 2026).
                        val inv = pending.item.inventUnit
                        val f = pending.factors[u.uppercase()]?.stripTrailingZeros()
                        com.d365fo.mobileops.presentation.common.focus.FocusChip(
                            if (f == null || u.equals(inv, true) || inv.isBlank() || f.compareTo(java.math.BigDecimal.ONE) == 0) u
                            else "$u (${f.toPlainString()} $inv)",
                            selected = u.equals(pending.unit, ignoreCase = true),
                            onClick = { viewModel.setUnit(u) },
                        )
                    }
                }
            }) else null,
        )
    }
    state.editing?.let { line ->
        NumberDialog(
            title = "Quantity",
            subtitle = listOf(line.itemId, line.variant.label).filter { it.isNotBlank() }.joinToString(" · "),
            initial = line.qty,
            rules = null,
            confirmLabel = "Save",
            onConfirm = { viewModel.changeQuantity(line, it) },
            onDismiss = { viewModel.editLine(null) },
            onRemove = { viewModel.removeLine(line) },
            // Supervisors only, and only online - offline there is no D365FO price to replace.
            extraLabel = if (viewModel.mayOverridePrice && online) "Set the price instead" else null,
            onExtra = { viewModel.editPrice(line) },
        )
    }
    state.editingPrice?.let { line ->
        NumberDialog(
            title = "${line.itemId} - price",
            subtitle = "Replaces D365FO's price on this line" + (line.price?.let { " (now ${amountText(it)})" } ?: ""),
            initial = line.price,
            rules = null,
            confirmLabel = "Use this price",
            onConfirm = { viewModel.overridePrice(line, it) },
            onDismiss = { viewModel.editPrice(null) },
        )
    }
}

/** "Discard this order?" - kept from before: it drops lines that were never sent. */
@Composable
internal fun DiscardDialog(what: String, lines: Int, onKeep: () -> Unit, onDiscard: () -> Unit) {
    AlertDialog(
        onDismissRequest = onKeep,
        title = { Text("Discard this $what?") },
        text = { Text("${linesText(lines)} · nothing was sent.") },
        confirmButton = {
            com.d365fo.mobileops.presentation.common.components.DialogButtonRow(
                dismiss = { com.d365fo.mobileops.presentation.common.components.CancelOutlinedButton(onClick = onKeep, modifier = Modifier.weight(1f).heightIn(min = WarehouseDimens.MinTouchTarget)) { Text("Keep") } },
                confirm = { com.d365fo.mobileops.presentation.common.components.CancelButton(onClick = onDiscard, modifier = Modifier.weight(1f).heightIn(min = WarehouseDimens.MinTouchTarget)) { Text("Discard") } },
            )
        },
    )
}
