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
)

/**
 * Assemble kit (14 Dec 2026): the warehouse and a note, then the kits made - picked from the list
 * of items with an active approved BOM, or scanned - and how many. D365FO makes a BOM journal
 * that uses the components when it is posted; a supervisor posts it from the portal. The kit
 * list needs the middleware (it asks D365FO); the journal itself is saved offline like an order.
 */
@HiltViewModel
class BomCreateViewModel @Inject constructor(
    private val repository: OrderCreationRepository,
    private val sessions: WorkerSessionRepository,
    private val scannerBridge: HidScannerBridge,
    private val scanFeedback: com.d365fo.mobileops.presentation.common.scan.ScanFeedback,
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

    /** A scanned kit opens its quantity; an item without an active BOM is said, not added. */
    fun onCode(code: String) {
        val s = _state.value
        if (!s.started || s.busy || s.choosing != null) return
        val kits = s.kits
        if (kits == null) {
            _state.update { it.copy(error = "The kit list is not loaded yet") }
            scanFeedback.error()
            return
        }
        viewModelScope.launch {
            _state.update { it.copy(busy = true, error = null) }
            val direct = kits.firstOrNull { it.itemId.equals(code.trim(), ignoreCase = true) }
            val itemId = direct?.itemId
                ?: (repository.findItem(code, s.draft.warehouseId) as? NetworkResult.Success)?.data?.itemId
            val kit = kits.firstOrNull { it.itemId.equals(itemId, ignoreCase = true) }
            _state.update {
                when {
                    kit != null -> it.copy(busy = false, choosing = kit)
                    itemId != null -> it.copy(busy = false, error = "$itemId has no active approved bill of materials or formula")
                    else -> it.copy(busy = false, error = "$code is not an item")
                }
            }
            if (_state.value.error != null) scanFeedback.error() else scanFeedback.success()
        }
    }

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
        _state.update { it.copy(editing = null) }
        updateDraft { d -> d.copy(lines = d.lines.filterNot { it.id == line.id }) }
    }

    fun create() {
        val draft = _state.value.draft
        if (draft.lines.isEmpty() || _state.value.busy) return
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
