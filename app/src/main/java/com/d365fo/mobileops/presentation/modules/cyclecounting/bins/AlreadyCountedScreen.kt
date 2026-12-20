package com.d365fo.mobileops.presentation.modules.cyclecounting.bins

import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.QrCodeScanner
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.hilt.navigation.compose.hiltViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import com.d365fo.mobileops.util.AppFailure
import com.d365fo.mobileops.data.bincount.BinCountRepository
import com.d365fo.mobileops.data.bincount.ItemSighting
import com.d365fo.mobileops.data.bincount.ItemSightings
import com.d365fo.mobileops.data.repository.OrderCreationRepository
import com.d365fo.mobileops.data.repository.WorkerSessionRepository
import com.d365fo.mobileops.data.sync.SyncStatusProvider
import com.d365fo.mobileops.presentation.common.focus.BandKind
import com.d365fo.mobileops.presentation.common.focus.BandState
import com.d365fo.mobileops.presentation.common.focus.FocusCaption
import com.d365fo.mobileops.presentation.common.focus.ListTaskBox
import com.d365fo.mobileops.presentation.common.focus.FocusDimens
import com.d365fo.mobileops.presentation.common.focus.FocusListRow
import com.d365fo.mobileops.presentation.common.focus.FocusScreen
import com.d365fo.mobileops.presentation.common.focus.ScanPillField
import com.d365fo.mobileops.presentation.common.focus.TagKind
import com.d365fo.mobileops.presentation.common.scan.HidScannerBridge
import com.d365fo.mobileops.presentation.common.scan.ScanFeedback
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusType
import com.d365fo.mobileops.util.NetworkResult
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import javax.inject.Inject

// "Already counted?" (idea G, 20 Dec 2026): scan an item to see where it was counted today, by whom and when, and which
// open cycle counts still want it. Never a quantity: counting stays blind.

data class AlreadyCountedState(
    val busy: Boolean = false,
    val itemId: String = "",
    val itemName: String = "",
    /** Null until an item was looked up. */
    val found: ItemSightings? = null,
    val error: String? = null,
)

@HiltViewModel
class AlreadyCountedViewModel @Inject constructor(
    private val repository: BinCountRepository,
    private val items: OrderCreationRepository,
    private val syncStatus: SyncStatusProvider,
    private val scanFeedback: ScanFeedback,
    private val bridge: HidScannerBridge,
    workerSession: WorkerSessionRepository,
) : ViewModel() {
    private val warehouse = workerSession.session.value?.selected?.warehouseId.orEmpty()
    private val _state = MutableStateFlow(AlreadyCountedState())
    val state = _state.asStateFlow()
    private var job: Job? = null

    init { viewModelScope.launch { bridge.scans.collect { look(it.value) } } }

    private fun look(raw: String) {
        val value = raw.trim()
        if (value.isBlank()) return
        // The last scan wins: the worker is looking at that item.
        job?.cancel()
        _state.value = AlreadyCountedState(busy = true)
        job = viewModelScope.launch {
            fun fail(text: String) {
                scanFeedback.error()
                _state.update { it.copy(busy = false, error = text) }
            }
            val online = runCatching { syncStatus.status.first().fullyOnline }.getOrDefault(true)
            // Which item it is comes from this device; D365FO is asked only for one it doesn't have.
            val here = (items.findItem(value, warehouse, offline = true) as? NetworkResult.Success)?.data
            val item = here ?: when (val r = items.findItem(value, warehouse, offline = !online)) {
                is NetworkResult.Success -> r.data
                is NetworkResult.Error -> return@launch fail(r.failure.message)
                NetworkResult.Loading -> return@launch fail("Scan it again.")
            }
            _state.update { it.copy(itemId = item.itemId, itemName = item.itemName.takeUnless { n -> n.equals(item.itemId, true) }.orEmpty()) }
            when (val r = repository.whereCounted(warehouse, item.itemId)) {
                is NetworkResult.Success -> {
                    scanFeedback.success()
                    _state.update { it.copy(busy = false, found = r.data) }
                }
                // A middleware older than this app does not have the call yet.
                is NetworkResult.Error -> fail(
                    if ((r.failure as? AppFailure.BusinessRule)?.httpCode == 404) "Not available yet. The middleware needs an update." else r.failure.message,
                )
                NetworkResult.Loading -> fail("Scan it again.")
            }
        }
    }
}

@Composable
fun AlreadyCountedScreen(onBack: () -> Unit, onCount: (countId: String) -> Unit, viewModel: AlreadyCountedViewModel = hiltViewModel()) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    val found = state.found
    FocusScreen(
        title = "Already counted?",
        onBack = onBack,
        band = when {
            state.error != null -> BandState(BandKind.Bad, "Check", state.error)
            found == null -> null
            found.counted.any { !it.inProgress } -> BandState(BandKind.Ok, "Counted today", null)
            found.counted.isNotEmpty() -> BandState(BandKind.Info, "Being counted now", null)
            else -> BandState(BandKind.Warn, "Not counted today", null)
        },
        scanPill = { ScanPillField(label = "Scan an item") },
    ) {
        if (state.busy) LinearProgressIndicator(Modifier.fillMaxWidth().padding(horizontal = FocusDimens.side, vertical = 4.dp))
        if (state.itemId.isBlank()) {
            ListTaskBox("Scan an item", Icons.Outlined.QrCodeScanner, step = true)
            return@FocusScreen
        }
        Column(Modifier.fillMaxWidth().padding(horizontal = FocusDimens.side, vertical = 12.dp)) {
            Text(state.itemId, style = FocusType.rowTitle, color = FocusColors.navy)
            if (state.itemName.isNotBlank()) Text(state.itemName, style = FocusType.rowDetail, color = FocusColors.ink)
        }
        LazyColumn(Modifier.weight(1f).fillMaxWidth()) {
            items(found?.counted.orEmpty()) { Sighting(it) }
            val toCount = found?.toCount.orEmpty()
            if (toCount.isNotEmpty()) {
                item { FocusCaption("Still to count", Modifier.padding(start = FocusDimens.side, top = 16.dp, bottom = 6.dp)) }
                items(toCount) { s -> FocusListRow(title = s.place, subtitle = s.countId, chevron = true, onClick = { onCount(s.countId) }) }
            }
        }
    }
}

@Composable
private fun Sighting(s: ItemSighting) {
    FocusListRow(
        title = s.place,
        subtitle = listOf(s.by, clock(s.at), s.countId).filter { it.isNotBlank() }.joinToString(" · "),
        tag = when {
            s.waiting -> "Waiting to send" to TagKind.Neutral
            s.inProgress -> "Counting" to TagKind.Neutral
            else -> "Counted" to TagKind.Ok
        },
    )
}

/** The handheld's own time, 24-hour. */
internal fun clock(iso: String?): String = runCatching {
    java.time.OffsetDateTime.parse(iso).atZoneSameInstant(java.time.ZoneId.systemDefault()).format(java.time.format.DateTimeFormatter.ofPattern("HH:mm"))
}.getOrDefault("")
