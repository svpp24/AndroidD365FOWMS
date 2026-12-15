package com.d365fo.mobileops.presentation.modules.invjournal

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.d365fo.mobileops.data.local.entity.CreatedOrderEntity
import com.d365fo.mobileops.data.local.entity.OrderKind
import com.d365fo.mobileops.data.repository.AssignedWarehouse
import com.d365fo.mobileops.data.repository.BomKit
import com.d365fo.mobileops.data.repository.DraftLine
import com.d365fo.mobileops.data.repository.JournalDraft
import com.d365fo.mobileops.data.repository.OrderCreationRepository
import com.d365fo.mobileops.data.repository.OrderItem
import com.d365fo.mobileops.data.repository.OrderVariant
import com.d365fo.mobileops.data.repository.StockRow
import com.d365fo.mobileops.data.repository.WorkerSessionRepository
import com.d365fo.mobileops.presentation.common.scan.HidScannerBridge
import com.d365fo.mobileops.util.NetworkResult
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import javax.inject.Inject

data class BomState(
    val draft: JournalDraft = JournalDraft(),
    val warehouses: List<AssignedWarehouse> = emptyList(),
    val started: Boolean = false,
    /** Kits with an active approved BOM, from D365FO through the middleware - null until known. */
    val kits: List<BomKit>? = null,
    val loadingKits: Boolean = false,
    val busy: Boolean = false,
    val error: String? = null,
    /** The kit whose quantity is being typed. */
    val choosing: BomKit? = null,
    val editing: DraftLine? = null,
    val submittedId: String? = null,
    /** The line whose ingredients are being chosen (an item made without a bill of materials). */
    val openId: String? = null,
    /** An item scanned, waiting for its variant, stock or quantity: the item made, or an ingredient while [openId] is set. */
    val choosingVariant: OrderItem? = null,
    val pending: PendingAdjustment? = null,
    /** The ingredient whose quantity is being changed. */
    val editingPart: DraftLine? = null,
) {
    val open: DraftLine? get() = draft.lines.firstOrNull { it.id == openId }
    /** Every item has its ingredients: the journal can be created. */
    val ready: Boolean get() = draft.lines.isNotEmpty() && draft.lines.none { it.own && it.ingredients.isEmpty() }
}

/**
 * Assemble kit (14 Dec 2026): the warehouse and a note, then the kits made - picked from the list
 * of items with an active approved BOM, or scanned - and how many. D365FO makes a BOM journal
 * that uses the components when it is posted; a supervisor posts it from the portal. An item
 * without a BOM, or a kit to be made otherwise, gets its ingredients here instead, one by one
 * (user, 15 Dec 2026: "add fg and ingredients individually not only system defined formulas"). The kit
 * list needs the middleware (it asks D365FO); the journal itself is saved offline like an order.
 */
@HiltViewModel
class BomCreateViewModel @Inject constructor(
    private val repository: OrderCreationRepository,
    private val sessions: WorkerSessionRepository,
    private val scannerBridge: HidScannerBridge,
    private val scanFeedback: com.d365fo.mobileops.presentation.common.scan.ScanFeedback,
    private val itemUnits: com.d365fo.mobileops.data.repository.ItemUnitRepository,
    private val syncStatusProvider: com.d365fo.mobileops.data.sync.SyncStatusProvider,
) : ViewModel() {

    private val _state = MutableStateFlow(BomState())
    val state: StateFlow<BomState> = _state.asStateFlow()

    val journals: StateFlow<List<CreatedOrderEntity>> = repository.observeOrders(OrderKind.BOM_JOURNAL)
        .stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), emptyList())

    private val userName: String get() = sessions.session.value?.userName.orEmpty()

    init {
        viewModelScope.launch {
            val session = sessions.session.value
            val saved = repository.loadJournalDraft(OrderKind.BOM_JOURNAL, userName)
            val draft = saved ?: JournalDraft(warehouseId = session?.selected?.warehouseId.orEmpty())
            _state.update {
                it.copy(draft = draft, warehouses = session?.warehouses.orEmpty(), started = draft.lines.isNotEmpty() && draft.warehouseId.isNotBlank())
            }
            if (_state.value.started) loadKits()
        }
        viewModelScope.launch { scannerBridge.scans.collect { onCode(it.value) } }
    }

    fun pickWarehouse(warehouseId: String) = updateDraft { it.copy(warehouseId = warehouseId) }

    fun setNote(note: String) = updateDraft { it.copy(note = note.take(60)) }

    fun start() {
        if (_state.value.draft.warehouseId.isBlank()) return
        _state.update { it.copy(started = true) }
        loadKits()
    }

    fun changeWarehouse() {
        if (_state.value.draft.lines.isEmpty()) _state.update { it.copy(started = false) }
    }

    fun loadKits() {
        if (_state.value.loadingKits) return
        viewModelScope.launch {
            _state.update { it.copy(loadingKits = true) }
            when (val result = repository.bomKits()) {
                is NetworkResult.Success -> _state.update { it.copy(loadingKits = false, kits = result.data) }
                is NetworkResult.Error -> _state.update { it.copy(loadingKits = false, error = "Kits not loaded: ${result.failure.message}") }
                NetworkResult.Loading -> Unit
            }
        }
    }

    /** A scanned kit opens its quantity; any other item is made from ingredients chosen here. On an item's page: an ingredient. */
    fun onCode(code: String) {
        val s = _state.value
        if (!s.started || s.busy || s.choosing != null || s.pending != null || s.choosingVariant != null || s.editing != null || s.editingPart != null) return
        if (s.openId != null) {
            lookUp(code)
            return
        }
        val kits = s.kits
        if (kits == null) {
            _state.update { it.copy(error = "The kit list is not loaded yet") }
            scanFeedback.error()
            return
        }
        viewModelScope.launch {
            _state.update { it.copy(busy = true, error = null) }
            val direct = kits.firstOrNull { it.itemId.equals(code.trim(), ignoreCase = true) }
            val found = if (direct == null) repository.findItem(code, s.draft.warehouseId) else null
            val item = (found as? NetworkResult.Success)?.data
            val kit = direct ?: kits.firstOrNull { it.itemId.equals(item?.itemId, ignoreCase = true) }
            when {
                kit != null -> _state.update { it.copy(busy = false, choosing = kit) }
                item != null -> withItem(item)
                else -> _state.update { it.copy(busy = false, error = (found as? NetworkResult.Error)?.failure?.message ?: "$code is not an item") }
            }
            if (_state.value.error != null) scanFeedback.error() else scanFeedback.success()
        }
    }

    // -- An item made from ingredients chosen here -------------------------------------------------

    /** The kit chosen, with other ingredients than its bill of materials. */
    fun ownInsteadOfKit() {
        val kit = _state.value.choosing ?: return
        _state.update { it.copy(choosing = null) }
        lookUp(kit.itemId)
    }

    private fun lookUp(code: String) {
        viewModelScope.launch {
            _state.update { it.copy(busy = true, error = null) }
            when (val found = repository.findItem(code, _state.value.draft.warehouseId)) {
                is NetworkResult.Success -> withItem(found.data)
                is NetworkResult.Error -> _state.update { it.copy(busy = false, error = found.failure.message) }
                NetworkResult.Loading -> Unit
            }
            if (_state.value.error != null) scanFeedback.error() else scanFeedback.success()
        }
    }

    private suspend fun withItem(item: OrderItem) {
        val scanned = item.scannedVariant
        when {
            !item.hasProductDimensions -> withVariant(item, OrderVariant())
            scanned != null -> withVariant(item, scanned)
            item.variants.isEmpty() -> _state.update { it.copy(busy = false, error = "${item.itemId} has no released variants") }
            item.variants.size == 1 -> withVariant(item, item.variants.single())
            else -> _state.update { it.copy(busy = false, choosingVariant = item) }
        }
    }

    fun pickVariant(variant: OrderVariant) {
        val item = _state.value.choosingVariant ?: return
        _state.update { it.copy(choosingVariant = null, busy = true) }
        viewModelScope.launch { withVariant(item, variant) }
    }

    /** The item made asks its quantity; an ingredient first where it is taken from, when there is more than one place. */
    private suspend fun withVariant(item: OrderItem, variant: OrderVariant) {
        val made = _state.value.open
        if (made != null && made.itemId.equals(item.itemId, ignoreCase = true) && made.variant == variant) {
            _state.update { it.copy(busy = false, error = "${item.itemId} can't be an ingredient of itself") }
            return
        }
        val stock = if (made != null && syncStatusProvider.status.first().fullyOnline) {
            (repository.stock(item.itemId, variant, _state.value.draft.warehouseId, byLocation = true) as? NetworkResult.Success)?.data
        } else {
            null
        }
        val pending = PendingAdjustment(item, variant, stock).let { it.copy(units = itemUnits.unitsOf(it)) }
        _state.update {
            it.copy(
                busy = false,
                pending = if (stock != null && stock.size > 1) pending.copy(choosingStock = true) else pending.copy(pick = stock?.singleOrNull()),
            )
        }
    }

    fun pickStock(row: StockRow?) = _state.update { s -> s.copy(pending = s.pending?.copy(pick = row, choosingStock = false)) }

    fun setUnit(unit: String) = _state.update { s -> s.copy(pending = s.pending?.copy(unit = unit)) }

    fun cancelPending() = _state.update { it.copy(choosingVariant = null, pending = null) }

    /** The quantity of the item made, which then opens for its ingredients, or of an ingredient of the open one. */
    fun addPending(entered: Double) {
        val s = _state.value
        val pending = s.pending ?: return
        val qty = pending.inInventoryUnit(entered)
        if (qty <= 0) return
        val line = DraftLine(
            itemId = pending.item.itemId, itemName = pending.item.itemName, variant = pending.variant, qty = qty, unitId = pending.item.inventUnit,
            batchId = pending.pick?.batchId.orEmpty(), serialId = pending.pick?.serialId.orEmpty(), locationId = pending.pick?.locationId.orEmpty(),
            own = s.openId == null,
        )
        _state.update { it.copy(pending = null, error = null, openId = it.openId ?: line.id) }
        if (line.own) updateDraft { d -> d.copy(lines = d.lines + line) } else changeParts { it + line }
    }

    /** Opens an item's ingredients; null closes the page. */
    fun open(line: DraftLine?) = _state.update { it.copy(openId = line?.id, error = null) }

    fun editPart(part: DraftLine?) = _state.update { it.copy(editingPart = part) }

    fun changePart(part: DraftLine, qty: Double) {
        _state.update { it.copy(editingPart = null) }
        if (qty > 0) changeParts { parts -> parts.map { if (it.id == part.id) it.copy(qty = qty) else it } }
    }

    fun removePart(part: DraftLine) {
        _state.update { it.copy(editingPart = null) }
        changeParts { parts -> parts.filterNot { it.id == part.id } }
    }

    private fun changeParts(change: (List<DraftLine>) -> List<DraftLine>) {
        val id = _state.value.openId ?: return
        updateDraft { d -> d.copy(lines = d.lines.map { if (it.id == id) it.copy(ingredients = change(it.ingredients)) else it }) }
    }

    // -- Lines -------------------------------------------------------------------------------------

    fun choose(kit: BomKit?) = _state.update { it.copy(choosing = kit, error = null) }

    fun addLine(qty: Double) {
        val kit = _state.value.choosing ?: return
        if (qty <= 0) return
        val line = DraftLine(itemId = kit.itemId, itemName = kit.itemName, qty = qty, unitId = "", components = kit.components)
        _state.update { it.copy(choosing = null) }
        updateDraft { d -> d.copy(lines = d.lines + line) }
    }

    fun editLine(line: DraftLine?) = _state.update { it.copy(editing = line) }

    fun changeQuantity(line: DraftLine, qty: Double) {
        _state.update { it.copy(editing = null) }
        if (qty <= 0) return
        updateDraft { d -> d.copy(lines = d.lines.map { if (it.id == line.id) it.copy(qty = qty) else it }) }
    }

    fun removeLine(line: DraftLine) {
        _state.update { it.copy(editing = null, openId = it.openId.takeIf { open -> open != line.id }) }
        updateDraft { d -> d.copy(lines = d.lines.filterNot { it.id == line.id }) }
    }

    fun create() {
        val draft = _state.value.draft
        if (!_state.value.ready || _state.value.busy) return
        viewModelScope.launch {
            _state.update { it.copy(busy = true, error = null) }
            val id = repository.submitJournal(OrderKind.BOM_JOURNAL, userName, draft)
            _state.update { BomState(draft = JournalDraft(warehouseId = draft.warehouseId), warehouses = it.warehouses, kits = it.kits, submittedId = id) }
        }
    }

    fun discard() {
        viewModelScope.launch {
            repository.discardDraft(OrderKind.BOM_JOURNAL, userName)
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
            if (draft.lines.isEmpty()) repository.discardDraft(OrderKind.BOM_JOURNAL, userName)
            else repository.saveJournalDraft(OrderKind.BOM_JOURNAL, userName, draft)
        }
    }
}
