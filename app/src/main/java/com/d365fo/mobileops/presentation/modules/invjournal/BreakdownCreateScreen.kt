package com.d365fo.mobileops.presentation.modules.invjournal

import com.d365fo.mobileops.presentation.common.focus.isWideLayout
import com.d365fo.mobileops.presentation.common.focus.FocusDimens
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.List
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
import com.d365fo.mobileops.data.repository.BreakdownFormula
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
import com.d365fo.mobileops.presentation.common.focus.TaskIcons
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusType
import com.d365fo.mobileops.presentation.modules.ordercreate.BusyLine
import com.d365fo.mobileops.presentation.modules.ordercreate.CreatedOrderCard
import com.d365fo.mobileops.presentation.modules.ordercreate.DiscardDialog
import com.d365fo.mobileops.presentation.modules.ordercreate.ListCaption
import com.d365fo.mobileops.presentation.modules.ordercreate.NumberDialog
import com.d365fo.mobileops.presentation.modules.ordercreate.OrderMenuItem
import com.d365fo.mobileops.presentation.modules.ordercreate.OrderToolsMenu
import com.d365fo.mobileops.presentation.modules.ordercreate.savedTask
import com.d365fo.mobileops.presentation.modules.stepflow.bandOf

/**
 * Breakdown - see [BreakdownCreateViewModel]: the warehouse and a note, then the formula (tap it
 * or scan what goes in), the weight in and each product's weight out. Hold to create; a
 * supervisor posts the batch order's journals.
 */
@Composable
fun BreakdownCreateScreen(onBack: () -> Unit, viewModel: BreakdownCreateViewModel = hiltViewModel()) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    val breakdowns by viewModel.breakdowns.collectAsStateWithLifecycle()
    var confirmDiscard by remember { mutableStateOf(false) }
    var filter by rememberSaveable { mutableStateOf("") }
    val draft = state.draft
    val title = "Breakdown"

    BreakdownDialogs(state, viewModel)
    if (confirmDiscard) {
        DiscardDialog(what = "breakdown", lines = draft.lines.size, onKeep = { confirmDiscard = false }, onDiscard = { confirmDiscard = false; viewModel.discard() })
    }

    if (!state.started) {
        val submitted = state.submittedId?.let { id -> breakdowns.firstOrNull { it.id == id } }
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
                                placeholder = "Warehouse the breakdown is done in",
                                onPick = viewModel::pickWarehouse,
                            )
                            Text("NOTE", style = FocusType.caption, color = FocusColors.caption)
                            OutlinedTextField(
                                value = draft.note,
                                onValueChange = viewModel::setNote,
                                singleLine = true,
                                label = { Text("Shown on the batch order (optional)") },
                                modifier = Modifier.fillMaxWidth(),
                            )
                        }
                    }
                } else {
                    item(key = "saved") { FocusTaskBox(savedTask(submitted, "Breakdown"), Modifier.padding(horizontal = FocusDimens.side, vertical = 8.dp)) }
                }
                val shown = if (submitted != null) listOf(submitted) else breakdowns.take(3)
                if (shown.isNotEmpty()) {
                    item(key = "caption") { ListCaption("Your breakdowns", "Newest") }
                    items(shown, key = { it.id }) { CreatedOrderCard(it) }
                }
            }
        }
        return
    }

    val formula = state.formula
    // Side by side: what goes in on the left, what comes out on the right.
    val beside = isWideLayout() && formula != null
    FocusScreen(
        title = title,
        onBack = onBack,
        sideFirst = true,
        sidePane = if (beside && formula != null) { {
            LazyColumn(Modifier.fillMaxWidth()) { goingIn(formula, draft.warehouseId, state.inputQty) { viewModel.weigh(WeighTarget.Input) } }
        } } else {
            null
        },
        band = state.error?.takeIf { state.weighing == null }?.let { bandOf(BandKind.Bad, it) }
            ?: if (formula != null && state.unbalanced) bandOf(BandKind.Warn, balanceText(state.totalOut, state.inputQty ?: 0.0, formula.inputUnit)) else null,
        topBarTrailing = {
            OrderToolsMenu(
                listOfNotNull(
                    OrderMenuItem("Reload formulas", Icons.Default.Refresh, viewModel::loadFormulas),
                    OrderMenuItem("Change formula", Icons.AutoMirrored.Filled.List, viewModel::changeFormula).takeIf { formula != null },
                    OrderMenuItem("Change warehouse", Icons.Default.Warehouse, viewModel::changeWarehouse).takeIf { draft.formulaItemId.isBlank() },
                    OrderMenuItem("Discard breakdown", Icons.Default.Delete, { confirmDiscard = true }).takeIf { draft.formulaItemId.isNotBlank() },
                ),
            )
        },
        actions = if (!state.canCreate) null else { {
            HoldToConfirmButton("Create", onConfirm = viewModel::create, enabled = !state.busy, modifier = Modifier.weight(1f))
        } },
    ) {
        BusyLine(state.busy || state.loadingFormulas)
        LazyColumn(modifier = Modifier.weight(1f).fillMaxWidth()) {
            if (formula == null) {
                // -- Step 2: the formula -------------------------------------------------------------
                val shown = state.formulas.orEmpty().filter { f ->
                    filter.isBlank() || listOf(f.itemId, f.name, f.bomId, f.inputItemId, f.inputItemName).any { it.contains(filter.trim(), ignoreCase = true) }
                }
                item(key = "task") { ListTaskBox("Choose the formula or scan what goes in", TaskIcons.Pick, step = true) }
                item(key = "caption") { ListCaption("Breakdown formulas · ${draft.warehouseId}", state.formulas?.size?.toString()) }
                item(key = "filter") {
                    FocusSearchField(value = filter, onValueChange = { filter = it }, placeholder = "Formula or item", modifier = Modifier.padding(horizontal = FocusDimens.side, vertical = 6.dp))
                }
                when {
                    state.formulas == null && state.loadingFormulas -> item(key = "loading") { Note("Loading the formulas…") }
                    state.formulas == null -> item(key = "none") { Note("The formulas are not loaded. Reload them from the menu when online.") }
                    shown.isEmpty() -> item(key = "empty") { Note(if (filter.isBlank()) "No active approved breakdown formula." else "No formula matches \"$filter\".") }
                    else -> items(shown, key = { "f-" + it.itemId }) { f ->
                        FocusListRow(
                            title = f.bomId,
                            titleIsCode = true,
                            subtitle = listOf(f.name, "${f.inputItemId} in → ${f.outputs.size} products out").filter { it.isNotBlank() }.joinToString("\n"),
                            chevron = true,
                            onClick = { viewModel.chooseFormula(f) },
                        )
                    }
                }
            } else {
                // -- Step 3: the weights in and out --------------------------------------------------
                if (!beside) goingIn(formula, draft.warehouseId, state.inputQty) { viewModel.weigh(WeighTarget.Input) }
                item(key = "out-caption") { ListCaption("Coming out", "${qtyText(state.totalOut)} of ${qtyText(state.inputQty ?: 0.0)} ${formula.inputUnit}") }
                items(formula.outputs, key = { "o-" + it.itemId }) { o ->
                    val share = "${qtyText(o.perInput * 100)}% planned"
                    FocusListRow(
                        title = o.itemId,
                        titleIsCode = true,
                        subtitle = listOf(o.itemName, if (o.byProduct) "By-product · $share" else "Co-product · $share",
                            if (state.weighed(o)) "Weighed" else "Planned - tap to weigh").filter { it.isNotBlank() }.joinToString("\n"),
                        count = "${qtyText(state.outQty(o))} ${o.unit}",
                        chevron = true,
                        onClick = { viewModel.weigh(WeighTarget.Output(o)) },
                    )
                }
                item(key = "note") { Note("Products not weighed are sent at their planned share. D365FO makes a batch order and leaves its journals for a supervisor to post.") }
            }
        }
    }
}

/** The formula's input and its weight. */
private fun androidx.compose.foundation.lazy.LazyListScope.goingIn(formula: BreakdownFormula, warehouseId: String, inputQty: Double?, onWeigh: () -> Unit) {
    item(key = "in-caption") { ListCaption("Going in · ${formula.bomId}", warehouseId) }
    item(key = "in") {
        FocusListRow(
            title = formula.inputItemId,
            titleIsCode = true,
            subtitle = formula.inputItemName,
            count = inputQty?.let { "${qtyText(it)} ${formula.inputUnit}" } ?: "Weigh",
            countColor = if (inputQty == null) FocusColors.caption else FocusColors.muted,
            chevron = true,
            onClick = onWeigh,
        )
    }
}

@Composable
private fun Note(text: String) =
    Text(text, style = FocusType.rowDetail, color = FocusColors.muted, modifier = Modifier.padding(horizontal = FocusDimens.side, vertical = 12.dp))

private fun balanceText(out: Double, input: Double, unit: String): String =
    if (out < input) "${qtyText(input - out)} $unit less comes out than goes in - check the weights"
    else "${qtyText(out - input)} $unit more comes out than goes in - check the weights"

@Composable
private fun BreakdownDialogs(state: BreakdownState, viewModel: BreakdownCreateViewModel) {
    val formula: BreakdownFormula = state.formula ?: return
    when (val target = state.weighing) {
        null -> Unit
        WeighTarget.Input -> NumberDialog(
            title = "Weight going in (${formula.inputUnit})",
            subtitle = listOf(formula.inputItemId, formula.inputItemName).filter { it.isNotBlank() }.joinToString(" · "),
            initial = state.inputQty,
            rules = null,
            confirmLabel = "Save",
            onConfirm = viewModel::setWeight,
            onDismiss = { viewModel.weigh(null) },
        )
        is WeighTarget.Output -> NumberDialog(
            title = "Weight coming out (${target.output.unit})",
            subtitle = listOf(target.output.itemId, target.output.itemName, "Planned ${qtyText(state.planned(target.output))}")
                .filter { it.isNotBlank() }.joinToString(" · "),
            initial = state.outQty(target.output),
            rules = null,
            confirmLabel = "Save",
            onConfirm = viewModel::setWeight,
            onDismiss = { viewModel.weigh(null) },
            extraLabel = "Use planned".takeIf { state.weighed(target.output) },
            onExtra = { viewModel.usePlanned(target.output) }.takeIf { state.weighed(target.output) },
        )
    }
}
