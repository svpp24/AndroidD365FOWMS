package com.d365fo.mobileops.presentation.modules.invjournal

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.d365fo.mobileops.data.local.entity.CreatedOrderEntity
import com.d365fo.mobileops.data.local.entity.OrderKind
import com.d365fo.mobileops.data.repository.AssignedWarehouse
import com.d365fo.mobileops.data.repository.DraftLine
import com.d365fo.mobileops.data.repository.JournalDraft
import com.d365fo.mobileops.data.repository.OrderCreationRepository
import com.d365fo.mobileops.data.repository.OrderItem
import com.d365fo.mobileops.data.repository.OrderVariant
import com.d365fo.mobileops.data.repository.StockRow
import com.d365fo.mobileops.data.repository.WorkerSessionRepository
import com.d365fo.mobileops.data.sync.SyncStatusProvider
import com.d365fo.mobileops.domain.order.QuantityRules
import com.d365fo.mobileops.presentation.common.scan.HidScannerBridge
import com.d365fo.mobileops.util.NetworkResult
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import java.math.BigDecimal
import java.math.RoundingMode
import javax.inject.Inject

/** An adjustment line waiting for its stock row, direction and quantity. */
data class PendingAdjustment(
    val item: OrderItem,
    val variant: OrderVariant = OrderVariant(),
    /** Stock at the warehouse per location, batch and serial - null offline. */
    val stock: List<StockRow>? = null,
    val pick: StockRow? = null,
    val choosingStock: Boolean = false,
    /** True = add stock (found), false = remove stock (lost), null = not chosen yet. */
    val add: Boolean? = null,
    /** The unit the quantity is typed in; blank = the inventory unit. */
    val unit: String = "",
    val units: List<com.d365fo.mobileops.domain.model.ItemUnit> = emptyList(),
)

/** [entered] in the unit chosen, as the inventory unit holds it. */
internal fun PendingAdjustment.inInventoryUnit(entered: Double): Double {
    val decimals = units.firstOrNull { it.unitId.equals(item.inventUnit, ignoreCase = true) }?.decimals ?: 6
    return BigDecimal.valueOf(entered).multiply(factor()).setScale(decimals.coerceAtLeast(0), RoundingMode.HALF_UP).toDouble()
}

internal fun PendingAdjustment.factor(): BigDecimal {
    if (unit.isBlank() || unit.equals(item.inventUnit, ignoreCase = true)) return BigDecimal.ONE
    return units.firstOrNull { it.unitId.equals(unit, ignoreCase = true) }?.factor ?: BigDecimal.ONE
}

internal suspend fun com.d365fo.mobileops.data.repository.ItemUnitRepository.unitsOf(pending: PendingAdjustment): List<com.d365fo.mobileops.domain.model.ItemUnit> {
    val v = pending.variant
    return runCatching {
        unitsFor(
            pending.item.itemId,
            com.d365fo.mobileops.domain.model.ProductVariant(
                v.configId.ifBlank { null }, v.sizeId.ifBlank { null }, v.colorId.ifBlank { null }, v.styleId.ifBlank { null },
            ),
            emptyList(),
        )
    }.getOrDefault(emptyList())
}

data class AdjustmentState(
    val draft: JournalDraft = JournalDraft(),
    val warehouses: List<AssignedWarehouse> = emptyList(),
    /** False while the warehouse and note are being chosen. */
    val started: Boolean = false,
    val busy: Boolean = false,
    val error: String? = null,
    val choosingVariant: OrderItem? = null,
    val pending: PendingAdjustment? = null,
    val enteringQty: Boolean = false,
    val editing: DraftLine? = null,
    val submittedId: String? = null,
)

/**
 * Inventory adjustment (14 Dec 2026): the warehouse and a note, then scan items - each one taken
 * off (lost, damaged) or added (found) at a location. D365FO makes an inventory adjustment
 * journal and sets the cost; a supervisor posts it from the portal. Online, the stock per location
 * is shown and a removal above it is refused here; offline D365FO checks it when it is sent.
 */
@HiltViewModel
class AdjustmentCreateViewModel @Inject constructor(
    private val repository: OrderCreationRepository,
    private val sessions: WorkerSessionRepository,
    private val scannerBridge: HidScannerBridge,
    private val scanFeedback: com.d365fo.mobileops.presentation.common.scan.ScanFeedback,
    private val itemUnits: com.d365fo.mobileops.data.repository.ItemUnitRepository,
    syncStatusProvider: SyncStatusProvider,
) : ViewModel() {

    private val _state = MutableStateFlow(AdjustmentState())
    val state: StateFlow<AdjustmentState> = _state.asStateFlow()

    val online: StateFlow<Boolean> = syncStatusProvider.status.map { it.fullyOnline }
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), false)

    val journals: StateFlow<List<CreatedOrderEntity>> = repository.observeOrders(OrderKind.ADJUSTMENT)
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), emptyList())

    private val userName: String get() = sessions.session.value?.userName.orEmpty()

    init {
        viewModelScope.launch {
            val session = sessions.session.value
            val saved = repository.loadJournalDraft(OrderKind.ADJUSTMENT, userName)
            val draft = saved ?: JournalDraft(warehouseId = session?.selected?.warehouseId.orEmpty())
            _state.update {
                it.copy(draft = draft, warehouses = session?.warehouses.orEmpty(), started = draft.lines.isNotEmpty() && draft.warehouseId.isNotBlank())
            }
        }
        viewModelScope.launch { scannerBridge.scans.collect { onCode(it.value) } }
        // A new quantity step: the item's units for the unit chips.
        viewModelScope.launch {
            var lastKey: String? = null
            state.collect { st ->
                val p = st.pending
                val key = p?.takeIf { st.enteringQty }?.let { it.item.itemId + "|" + it.variant }
                if (key != null && key != lastKey && p.units.isEmpty()) loadUnits(p)
                lastKey = key
            }
        }
    }

    // -- Warehouse and note ----------------------------------------------------------------------

    fun pickWarehouse(warehouseId: String) = updateDraft { it.copy(warehouseId = warehouseId) }

    fun setNote(note: String) = updateDraft { it.copy(note = note.take(60)) }

    fun start() {
        if (_state.value.draft.warehouseId.isBlank()) return
        _state.update { it.copy(started = true) }
    }

    fun changeWarehouse() {
        if (_state.value.draft.lines.isEmpty()) _state.update { it.copy(started = false) }
    }

    // -- Lines -----------------------------------------------------------------------------------

    fun onCode(code: String) {
        val s = _state.value
        if (!s.started || s.busy || s.pending != null || s.choosingVariant != null) return
        viewModelScope.launch {
            _state.update { it.copy(busy = true, error = null) }
            when (val result = repository.findItem(code, _state.value.draft.warehouseId)) {
                is NetworkResult.Success -> {
                    val item = result.data
                    val scanned = item.scannedVariant
                    when {
                        !item.hasProductDimensions -> withVariant(item, OrderVariant())
                        scanned != null -> withVariant(item, scanned)
                        item.variants.isEmpty() -> _state.update { it.copy(busy = false, error = "${item.itemId} has no released variants") }
                        item.variants.size == 1 -> withVariant(item, item.variants.single())
                        else -> _state.update { it.copy(busy = false, choosingVariant = item) }
                    }
                }
                is NetworkResult.Error -> _state.update {
                    it.copy(busy = false, error = if (!online.value) "$code not saved - look it up online once." else result.failure.message)
                }
                NetworkResult.Loading -> Unit
            }
            if (_state.value.error != null) scanFeedback.error() else scanFeedback.success()
        }
    }

    fun pickVariant(variant: OrderVariant) {
        val item = _state.value.choosingVariant ?: return
        _state.update { it.copy(choosingVariant = null, busy = true) }
        viewModelScope.launch { withVariant(item, variant) }
    }

    /** Asks what is at the warehouse per location (online); a choice when there is more than one place. */
    private suspend fun withVariant(item: OrderItem, variant: OrderVariant) {
        val warehouse = _state.value.draft.warehouseId
        val stock = if (online.value) {
            (repository.stock(item.itemId, variant, warehouse, byLocation = true) as? NetworkResult.Success)?.data
        } else {
            null
        }
        val pending = PendingAdjustment(item, variant, stock)
        _state.update {
            when {
                stock != null && stock.size > 1 -> it.copy(busy = false, pending = pending.copy(choosingStock = true))
                else -> it.copy(busy = false, pending = pending.copy(pick = stock?.singleOrNull()), enteringQty = true)
            }
        }
    }

    fun pickStock(row: StockRow?) {
        val pending = _state.value.pending ?: return
        _state.update { it.copy(pending = pending.copy(pick = row, choosingStock = false), enteringQty = true) }
    }

    fun setDirection(add: Boolean) = _state.update { s -> s.copy(pending = s.pending?.copy(add = add), error = null) }

    fun setUnit(unit: String) = _state.update { s -> s.copy(pending = s.pending?.copy(unit = unit)) }

    fun cancelPending() = _state.update { it.copy(choosingVariant = null, pending = null, enteringQty = false) }

    private fun loadUnits(pending: PendingAdjustment) {
        viewModelScope.launch {
            val units = itemUnits.unitsOf(pending)
            _state.update { s ->
                val p = s.pending
                if (p == null || p.item.itemId != pending.item.itemId) s else s.copy(pending = p.copy(units = units))
            }
        }
    }

    /** What may be taken off: the stock at the place picked (or all of it), less what is already on the journal. */
    fun quantityRules(pending: PendingAdjustment): QuantityRules? {
        if (pending.add != false || pending.item.negativePhysical) return null
        val available = pending.pick?.available ?: pending.stock?.sumOf { it.available } ?: return null
        val alreadyOff = _state.value.draft.lines
            .filter { it.qty < 0 && it.itemId == pending.item.itemId && it.variant == pending.variant && samePlace(it, pending.pick) }
            .sumOf { -it.qty }
        val factor = pending.factor().toDouble().takeIf { it > 0 } ?: 1.0
        return QuantityRules(available = (available - alreadyOff).coerceAtLeast(0.0) / factor)
    }

    private fun samePlace(line: DraftLine, pick: StockRow?): Boolean =
        pick == null || (line.locationId == pick.locationId && line.batchId == pick.batchId && line.serialId == pick.serialId)

    fun addLine(entered: Double) {
        val pending = _state.value.pending ?: return
        val add = pending.add
        if (add == null) {
            _state.update { it.copy(error = "Choose Add stock or Remove stock") }
            return
        }
        if (entered <= 0) return
        val qty = pending.inInventoryUnit(entered)
        val line = DraftLine(
            itemId = pending.item.itemId,
            itemName = pending.item.itemName,
            variant = pending.variant,
            qty = if (add) qty else -qty,
            unitId = pending.item.inventUnit,
            batchId = pending.pick?.batchId.orEmpty(),
            serialId = pending.pick?.serialId.orEmpty(),
            locationId = pending.pick?.locationId.orEmpty(),
        )
        _state.update { it.copy(pending = null, enteringQty = false, error = null) }
        updateDraft { d -> d.copy(lines = d.lines + line) }
    }

    fun editLine(line: DraftLine?) = _state.update { it.copy(editing = line) }

    /** A new quantity for [line], typed without the sign - the line keeps its direction. */
    fun changeQuantity(line: DraftLine, qty: Double) {
        _state.update { it.copy(editing = null) }
        if (qty <= 0) return
        updateDraft { d -> d.copy(lines = d.lines.map { if (it.id == line.id) it.copy(qty = if (line.qty < 0) -qty else qty) else it }) }
    }

    fun removeLine(line: DraftLine) {
        _state.update { it.copy(editing = null) }
        updateDraft { d -> d.copy(lines = d.lines.filterNot { it.id == line.id }) }
    }

    // -- Create ----------------------------------------------------------------------------------

    fun create() {
        val draft = _state.value.draft
        if (draft.lines.isEmpty() || _state.value.busy) return
        viewModelScope.launch {
            _state.update { it.copy(busy = true, error = null) }
            val id = repository.submitJournal(OrderKind.ADJUSTMENT, userName, draft)
            _state.update { AdjustmentState(draft = JournalDraft(warehouseId = draft.warehouseId), warehouses = it.warehouses, submittedId = id) }
        }
    }

    fun discard() {
        viewModelScope.launch {
            repository.discardDraft(OrderKind.ADJUSTMENT, userName)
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
            if (draft.lines.isEmpty()) repository.discardDraft(OrderKind.ADJUSTMENT, userName)
            else repository.saveJournalDraft(OrderKind.ADJUSTMENT, userName, draft)
        }
    }
}
