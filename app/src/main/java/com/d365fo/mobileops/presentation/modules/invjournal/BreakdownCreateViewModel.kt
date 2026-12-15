package com.d365fo.mobileops.presentation.modules.invjournal

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.d365fo.mobileops.data.local.entity.CreatedOrderEntity
import com.d365fo.mobileops.data.local.entity.OrderKind
import com.d365fo.mobileops.data.repository.AssignedWarehouse
import com.d365fo.mobileops.data.repository.BreakdownFormula
import com.d365fo.mobileops.data.repository.BreakdownOutput
import com.d365fo.mobileops.data.repository.DraftLine
import com.d365fo.mobileops.data.repository.JournalDraft
import com.d365fo.mobileops.data.repository.OrderCreationRepository
import com.d365fo.mobileops.data.repository.WorkerSessionRepository
import com.d365fo.mobileops.presentation.common.scan.HidScannerBridge
import com.d365fo.mobileops.util.NetworkResult
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import javax.inject.Inject
import kotlin.math.abs
import kotlin.math.roundToLong

/** What the weight dialog is for: the input going in, or one product coming out. */
sealed interface WeighTarget {
    data object Input : WeighTarget
    data class Output(val output: BreakdownOutput) : WeighTarget
}

data class BreakdownState(
    val draft: JournalDraft = JournalDraft(),
    val warehouses: List<AssignedWarehouse> = emptyList(),
    val started: Boolean = false,
    /** Breakdown formulas from D365FO through the middleware - null until known. */
    val formulas: List<BreakdownFormula>? = null,
    val loadingFormulas: Boolean = false,
    val busy: Boolean = false,
    val error: String? = null,
    val weighing: WeighTarget? = null,
    val submittedId: String? = null,
) {
    val formula: BreakdownFormula? get() = formulas?.firstOrNull { it.itemId == draft.formulaItemId }

    /** The weight going in; null until entered. */
    val inputQty: Double? get() = formula?.let { f -> draft.lines.firstOrNull { it.itemId == f.inputItemId }?.qty }

    /** The formula's share of the weight in (3 decimals). */
    fun planned(output: BreakdownOutput): Double = ((inputQty ?: 0.0) * output.perInput * 1000).roundToLong() / 1000.0

    /** What was weighed for a product out, else its planned share - sent unless changed. */
    fun outQty(output: BreakdownOutput): Double = draft.lines.firstOrNull { it.itemId == output.itemId }?.qty ?: planned(output)

    fun weighed(output: BreakdownOutput): Boolean = draft.lines.any { it.itemId == output.itemId }

    val totalOut: Double get() = formula?.outputs?.sumOf { outQty(it) } ?: 0.0

    /** Out differs from in (shown, never blocking - bone dust and drip are real). */
    val unbalanced: Boolean get() = (inputQty ?: 0.0) > 0 && abs(totalOut - (inputQty ?: 0.0)) > 0.0005

    val canCreate: Boolean get() = formula != null && (inputQty ?: 0.0) > 0 && (formula?.outputs?.any { outQty(it) > 0 } == true)
}

/**
 * Breakdown (phase 4, user 14 Dec 2026: BOM covers beef carcass breakdown with co/by-products): the
 * warehouse and a note, then the breakdown formula (picked from the list, or by scanning what goes
 * in), the weight going in, and the weight of each product coming out - pre-filled with the
 * formula's share and corrected as it is weighed. D365FO makes a batch order on the formula with
 * its picking list and report as finished journals unposted; a supervisor posts them from the
 * portal. The formula list needs the middleware (it asks D365FO); the breakdown itself is saved
 * offline like an order.
 */
@HiltViewModel
class BreakdownCreateViewModel @Inject constructor(
    private val repository: OrderCreationRepository,
    private val sessions: WorkerSessionRepository,
    private val scannerBridge: HidScannerBridge,
    private val scanFeedback: com.d365fo.mobileops.presentation.common.scan.ScanFeedback,
) : ViewModel() {

    private val _state = MutableStateFlow(BreakdownState())
    val state: StateFlow<BreakdownState> = _state.asStateFlow()

    val breakdowns: StateFlow<List<CreatedOrderEntity>> = repository.observeOrders(OrderKind.BREAKDOWN)
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), emptyList())

    private val userName: String get() = sessions.session.value?.userName.orEmpty()

    init {
        viewModelScope.launch {
            val session = sessions.session.value
            val saved = repository.loadJournalDraft(OrderKind.BREAKDOWN, userName)
            val draft = saved ?: JournalDraft(warehouseId = session?.selected?.warehouseId.orEmpty())
            _state.update {
                it.copy(draft = draft, warehouses = session?.warehouses.orEmpty(), started = draft.formulaItemId.isNotBlank() && draft.warehouseId.isNotBlank())
            }
            if (_state.value.started) loadFormulas()
        }
        viewModelScope.launch { scannerBridge.scans.collect { onCode(it.value) } }
    }

    fun pickWarehouse(warehouseId: String) = updateDraft { it.copy(warehouseId = warehouseId) }

    fun setNote(note: String) = updateDraft { it.copy(note = note.take(60)) }

    fun start() {
        if (_state.value.draft.warehouseId.isBlank()) return
        _state.update { it.copy(started = true) }
        loadFormulas()
    }

    fun changeWarehouse() {
        if (_state.value.draft.formulaItemId.isBlank()) _state.update { it.copy(started = false) }
    }

    fun loadFormulas() {
        if (_state.value.loadingFormulas) return
        viewModelScope.launch {
            _state.update { it.copy(loadingFormulas = true) }
            when (val result = repository.breakdownFormulas()) {
                is NetworkResult.Success -> _state.update { it.copy(loadingFormulas = false, formulas = result.data) }
                is NetworkResult.Error -> _state.update { it.copy(loadingFormulas = false, error = "Formulas not loaded: ${result.failure.message}") }
                NetworkResult.Loading -> Unit
            }
        }
    }

    /** Choosing a formula starts with the weight going in. */
    fun chooseFormula(formula: BreakdownFormula) {
        updateDraft { it.copy(formulaItemId = formula.itemId, lines = emptyList()) }
        _state.update { it.copy(error = null, weighing = WeighTarget.Input) }
    }

    /** Back to the formula list - the weights entered are dropped. */
    fun changeFormula() {
        updateDraft { it.copy(formulaItemId = "", lines = emptyList()) }
    }

    /**
     * No formula yet: what goes in (or the formula's item) picks it. A formula chosen: the input or
     * a product out opens its weight; anything else is said, not added.
     */
    fun onCode(code: String) {
        val s = _state.value
        if (!s.started || s.busy || s.weighing != null) return
        val formulas = s.formulas
        if (formulas == null) {
            _state.update { it.copy(error = "The formula list is not loaded yet") }
            scanFeedback.error()
            return
        }
        viewModelScope.launch {
            _state.update { it.copy(busy = true, error = null) }
            val typed = code.trim()
            val known = (listOf(s.formula?.inputItemId) + s.formula?.outputs?.map { it.itemId }.orEmpty() +
                formulas.flatMap { listOf(it.itemId, it.inputItemId) }).filterNotNull()
            val itemId = known.firstOrNull { it.equals(typed, ignoreCase = true) }
                ?: (repository.findItem(code, s.draft.warehouseId) as? NetworkResult.Success)?.data?.itemId
            val formula = s.formula
            if (formula == null) {
                val matches = formulas.filter { it.inputItemId.equals(itemId, true) || it.itemId.equals(itemId, true) }
                _state.update { it.copy(busy = false) }
                when {
                    itemId == null -> _state.update { it.copy(error = "$code is not an item") }
                    matches.isEmpty() -> _state.update { it.copy(error = "No breakdown formula uses $itemId") }
                    matches.size > 1 -> _state.update { it.copy(error = "${matches.size} formulas use $itemId - choose one from the list") }
                    else -> chooseFormula(matches.single())
                }
            } else {
                val output = formula.outputs.firstOrNull { it.itemId.equals(itemId, true) }
                _state.update {
                    when {
                        itemId != null && formula.inputItemId.equals(itemId, true) -> it.copy(busy = false, weighing = WeighTarget.Input)
                        output != null -> it.copy(busy = false, weighing = WeighTarget.Output(output))
                        itemId != null -> it.copy(busy = false, error = "$itemId is not part of ${formula.bomId}")
                        else -> it.copy(busy = false, error = "$code is not an item")
                    }
                }
            }
            if (_state.value.error != null) scanFeedback.error() else scanFeedback.success()
        }
    }

    fun weigh(target: WeighTarget?) = _state.update { it.copy(weighing = target, error = null) }

    /** The weight for the dialog's target; 0 for a product out means none came out. */
    fun setWeight(qty: Double) {
        val s = _state.value
        val formula = s.formula ?: return
        val target = s.weighing ?: return
        _state.update { it.copy(weighing = null) }
        if (qty < 0) return
        val (itemId, itemName, unit) = when (target) {
            WeighTarget.Input -> Triple(formula.inputItemId, formula.inputItemName, formula.inputUnit)
            is WeighTarget.Output -> Triple(target.output.itemId, target.output.itemName, target.output.unit)
        }
        if (target == WeighTarget.Input && qty <= 0) return
        updateDraft { d ->
            val line = DraftLine(itemId = itemId, itemName = itemName, qty = qty, unitId = unit)
            d.copy(lines = d.lines.filterNot { it.itemId == itemId } + line)
        }
    }

    /** A product out back to its planned share. */
    fun usePlanned(output: BreakdownOutput) {
        _state.update { it.copy(weighing = null) }
        updateDraft { d -> d.copy(lines = d.lines.filterNot { it.itemId == output.itemId }) }
    }

    fun create() {
        val s = _state.value
        val formula = s.formula ?: return
        if (!s.canCreate || s.busy) return
        val lines = listOf(DraftLine(itemId = formula.inputItemId, itemName = formula.inputItemName, qty = s.inputQty ?: 0.0, unitId = formula.inputUnit)) +
            formula.outputs.filter { s.outQty(it) > 0 }.map { DraftLine(itemId = it.itemId, itemName = it.itemName, qty = s.outQty(it), unitId = it.unit) }
        viewModelScope.launch {
            _state.update { it.copy(busy = true, error = null) }
            val id = repository.submitJournal(OrderKind.BREAKDOWN, userName, s.draft.copy(lines = lines))
            repository.discardDraft(OrderKind.BREAKDOWN, userName)
            _state.update {
                BreakdownState(draft = JournalDraft(warehouseId = s.draft.warehouseId), warehouses = it.warehouses, formulas = it.formulas, submittedId = id)
            }
        }
    }

    fun discard() {
        viewModelScope.launch {
            repository.discardDraft(OrderKind.BREAKDOWN, userName)
            val warehouse = _state.value.draft.warehouseId
            _state.update { it.copy(draft = JournalDraft(warehouseId = warehouse), started = false, error = null) }
        }
    }

    fun dismissResult() = _state.update { it.copy(submittedId = null) }

    fun dismissError() = _state.update { it.copy(error = null) }

    private fun updateDraft(change: (JournalDraft) -> JournalDraft) {
        _state.update { it.copy(draft = change(it.draft)) }
        val draft = _state.value.draft
        viewModelScope.launch {
            if (draft.formulaItemId.isBlank() && draft.lines.isEmpty()) repository.discardDraft(OrderKind.BREAKDOWN, userName)
            else repository.saveJournalDraft(OrderKind.BREAKDOWN, userName, draft)
        }
    }
}
