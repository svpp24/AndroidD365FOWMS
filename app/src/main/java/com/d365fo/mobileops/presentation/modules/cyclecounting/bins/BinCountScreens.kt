package com.d365fo.mobileops.presentation.modules.cyclecounting.bins

import com.d365fo.mobileops.presentation.common.focus.isWideLayout
import com.d365fo.mobileops.presentation.common.focus.tabletMode
import com.d365fo.mobileops.presentation.common.focus.TabletMode
import com.d365fo.mobileops.presentation.common.focus.FocusDimens
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ListAlt
import androidx.compose.material.icons.automirrored.filled.Undo
import androidx.compose.material.icons.filled.Inventory2
import androidx.compose.material.icons.filled.MoreVert
import androidx.compose.material.icons.filled.PhotoCamera
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Replay
import androidx.compose.material.icons.outlined.Dialpad
import androidx.compose.material.icons.outlined.Lock
import androidx.compose.material.icons.outlined.QrCodeScanner
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.compose.ui.layout.onSizeChanged
import androidx.hilt.navigation.compose.hiltViewModel
import androidx.lifecycle.SavedStateHandle
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import com.d365fo.mobileops.data.bincount.BinCount
import com.d365fo.mobileops.data.bincount.BinCountDetail
import com.d365fo.mobileops.data.bincount.BinCountRepository
import com.d365fo.mobileops.data.bincount.BinDraft
import com.d365fo.mobileops.data.bincount.BinDraftLine
import com.d365fo.mobileops.data.bincount.BinLineDto
import com.d365fo.mobileops.data.bincount.BinSubmission
import com.d365fo.mobileops.data.bincount.CountBin
import com.d365fo.mobileops.data.bincount.RecountBin
import com.d365fo.mobileops.data.repository.OrderCreationRepository
import com.d365fo.mobileops.data.repository.OrderItem
import com.d365fo.mobileops.data.repository.OrderVariant
import com.d365fo.mobileops.data.repository.WorkerSessionRepository
import com.d365fo.mobileops.data.sync.SyncStatusProvider
import com.d365fo.mobileops.domain.repository.OnDemandLookupRepository
import com.d365fo.mobileops.presentation.common.focus.BandKind
import com.d365fo.mobileops.presentation.common.focus.MessageSheet
import com.d365fo.mobileops.presentation.common.focus.BandState
import com.d365fo.mobileops.presentation.common.focus.DoneBar
import com.d365fo.mobileops.presentation.common.focus.FocusButton
import com.d365fo.mobileops.presentation.common.focus.FocusCaption
import com.d365fo.mobileops.presentation.common.focus.FocusCenter
import com.d365fo.mobileops.presentation.common.focus.FocusLineCard
import com.d365fo.mobileops.presentation.common.focus.FocusListRow
import com.d365fo.mobileops.presentation.common.focus.FocusScreen
import com.d365fo.mobileops.presentation.common.focus.FocusTask
import com.d365fo.mobileops.presentation.common.focus.HoldToConfirmButton
import com.d365fo.mobileops.presentation.common.focus.ListTaskBox
import com.d365fo.mobileops.presentation.common.focus.QuantityPadSheet
import com.d365fo.mobileops.presentation.common.focus.RowState
import com.d365fo.mobileops.presentation.common.focus.ScanPillField
import com.d365fo.mobileops.presentation.common.focus.TaskIcons
import com.d365fo.mobileops.presentation.common.scan.EpcTag
import com.d365fo.mobileops.presentation.common.scan.HidScannerBridge
import com.d365fo.mobileops.presentation.common.scan.ScanFeedback
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusType
import com.d365fo.mobileops.presentation.modules.ordercreate.VariantPickerDialog
import com.d365fo.mobileops.util.NetworkResult
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import java.util.UUID
import javax.inject.Inject

// =================================================================================================
// Bin counts made in the portal (plan phase 4): Counts (the store's counts) and Recount (bins the
// supervisor sent back), a count's bins, and counting one bin. Blind: no quantities or on-hand.
// =================================================================================================

data class BinCountListState(
    val recount: Boolean = false,
    val warehouseId: String? = null,
    val loading: Boolean = true,
    val counts: List<BinCount> = emptyList(),
    val recounts: List<RecountBin> = emptyList(),
    val error: String? = null,
    /** Not answered: the list is the device's saved copy. */
    val saved: Boolean = false,
    val outbox: List<BinSubmission> = emptyList(),
    /** Counts whose details are on the device (upper case): only these open (user, 10 Dec 2026). */
    val downloaded: Set<String> = emptySet(),
    /** Downloading the counts' details now. */
    val downloading: Boolean = false,
    /** A count tapped before it was downloaded. */
    val notReady: String? = null,
) {
    val waiting: Int get() = outbox.count { it.refused.isEmpty() }
    val refused: List<BinSubmission> get() = outbox.filter { it.refused.isNotEmpty() }
}

@HiltViewModel
class BinCountListViewModel @Inject constructor(
    private val repository: BinCountRepository,
    workerSession: WorkerSessionRepository,
    savedStateHandle: SavedStateHandle,
) : ViewModel() {
    private val warehouse = workerSession.session.value?.selected?.warehouseId
    private val _state = MutableStateFlow(
        BinCountListState(recount = savedStateHandle.get<String>("recount") == "1", warehouseId = warehouse),
    )
    val state = _state.asStateFlow()

    init {
        viewModelScope.launch { repository.outbox.collect { list -> _state.update { it.copy(outbox = list) } } }
        viewModelScope.launch { repository.downloaded.collect { set -> _state.update { it.copy(downloaded = set) } } }
    }

    /** Opens a count only once its details are on the device, so counting can go on offline. */
    fun open(countId: String, onCount: (String) -> Unit) {
        if (repository.isDownloaded(countId)) { _state.update { it.copy(notReady = null) }; onCount(countId) }
        else _state.update { it.copy(notReady = countId) }
    }

    private fun download(wh: String) {
        _state.update { it.copy(downloading = true) }
        viewModelScope.launch {
            runCatching { repository.downloadOpen(wh) }
            _state.update { it.copy(downloading = false, notReady = it.notReady?.takeUnless { id -> repository.isDownloaded(id) }) }
        }
    }

    fun refresh() {
        val wh = warehouse ?: return _state.update { it.copy(loading = false, error = "No warehouse is assigned to you.") }
        _state.update { it.copy(loading = true, error = null) }
        if (repository.outbox.value.any { it.refused.isEmpty() }) repository.sendSoon()
        viewModelScope.launch {
            if (_state.value.recount) {
                when (val r = repository.recounts(wh)) {
                    is NetworkResult.Success -> _state.update { it.copy(loading = false, recounts = r.data, saved = false) }
                    is NetworkResult.Error -> _state.update { it.copy(loading = false, error = r.failure.message) }
                    NetworkResult.Loading -> Unit
                }
            } else {
                when (val r = repository.counts(wh)) {
                    is NetworkResult.Success -> {
                        repository.noteDownloaded(r.data.map { it.countId })
                        _state.update { it.copy(loading = false, counts = r.data, saved = false) }
                        download(wh)
                    }
                    is NetworkResult.Error -> {
                        val cached = repository.cachedCounts(wh)
                        repository.noteDownloaded(cached.orEmpty().map { it.countId })
                        _state.update {
                            if (cached != null && r.failure.retryable) it.copy(loading = false, counts = cached, saved = true)
                            else it.copy(loading = false, error = r.failure.message)
                        }
                    }
                    NetworkResult.Loading -> Unit
                }
            }
        }
    }

    fun dismiss(submissionId: String) = repository.dismiss(submissionId)
}

/** Counts (the store's counts from the portal) or, with recount on, the bins to count again. */
@Composable
fun BinCountListScreen(
    onBack: () -> Unit,
    onCount: (countId: String) -> Unit,
    onBin: (countId: String, binId: String, location: String) -> Unit,
    viewModel: BinCountListViewModel = hiltViewModel(),
) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    LaunchedEffect(Unit) { viewModel.refresh() }
    val store = state.warehouseId.orEmpty()
    FocusScreen(
        title = if (state.recount) "Recount" else "Counts",
        onBack = onBack,
        counter = if (state.loading) null else (if (state.recount) state.recounts.size else state.counts.size).toString(),
        band = when {
            state.error != null -> BandState(BandKind.Bad, "Not loaded", state.error)
            state.notReady != null -> BandState(
                BandKind.Warn,
                "Not downloaded yet",
                if (state.saved) "${state.notReady} opens once this device is online and has downloaded it."
                else "${state.notReady} opens as soon as it has downloaded.",
            )
            state.loading -> BandState(BandKind.Info, "Loading", "Asking for the counts of $store")
            state.waiting > 0 -> BandState(BandKind.Info, "Waiting to send", placesText(state.waiting, state.outbox.filter { it.refused.isEmpty() }.all { it.name.isNotBlank() }) + " counted on this device")
            state.recount && state.recounts.isEmpty() -> BandState(BandKind.Info, "Nothing to recount", "Nothing was sent back in $store")
            !state.recount && state.counts.isEmpty() -> BandState(BandKind.Info, "Nothing to count", "No counts released for $store")
            else -> null
        },
        topBarTrailing = {
            IconButton(onClick = viewModel::refresh) { Icon(Icons.Default.Refresh, contentDescription = "Refresh", tint = FocusColors.onBar) }
        },
    ) {
        Column(Modifier.weight(1f).fillMaxWidth().verticalScroll(rememberScrollState())) {
            if (state.refused.isNotEmpty()) {
                FocusCaption("Not taken", Modifier.padding(start = 16.dp, top = 12.dp, bottom = 4.dp))
                state.refused.forEach { s ->
                    FocusListRow(
                        title = s.name.ifBlank { s.binId },
                        titleIsCode = true,
                        state = RowState.Warn,
                        subtitle = "${s.countId} · ${s.refused}",
                        count = "OK",
                        countColor = FocusColors.navy,
                        onClick = { viewModel.dismiss(s.submissionId) },
                    )
                }
            }
            if (state.recount) {
                ListTaskBox(
                    when {
                        state.recounts.isNotEmpty() && state.recounts.all { it.noBins } -> "Choose a location"
                        state.recounts.any { it.noBins } -> "Choose what to recount"
                        else -> "Choose a bin"
                    },
                    TaskIcons.Pick,
                )
                state.recounts.forEach { r ->
                    FocusListRow(
                        title = r.name,
                        titleIsCode = true,
                        icon = null,
                        state = RowState.Plain,
                        tag = "Recount" to com.d365fo.mobileops.presentation.common.focus.TagKind.Violet,
                        subtitle = listOfNotNull(
                            r.countId,
                            r.location.takeIf { it.isNotBlank() && !r.noBins },
                            r.description.takeIf { it.isNotBlank() },
                            r.recountItems.takeIf { it.isNotEmpty() }?.let { "Only ${it.joinToString(", ")}" },
                            r.recountAskedBy.takeIf { it.isNotBlank() }?.let { "Asked by $it" },
                        ).joinToString(" · "),
                        chevron = true,
                        // Recounted where it was counted (user, 3 Dec 2026: every bin is inside a location).
                        onClick = { onBin(r.countId, r.binId, r.location) },
                    )
                }
            } else {
                ListTaskBox("Choose a count", TaskIcons.Pick)
                state.counts.forEach { c ->
                    val ready = c.countId.uppercase() in state.downloaded
                    FocusListRow(
                        title = c.countId,
                        titleIsCode = true,
                        icon = null,
                        state = RowState.Plain,
                        subtitle = listOfNotNull(
                            c.typeLabel,
                            c.description.takeIf { it.isNotBlank() },
                            c.location.takeIf { it.isNotBlank() },
                            c.due.takeIf { it.isNotBlank() }?.let { "Due ${dueLabel(it)}" },
                        ).joinToString(" · "),
                        tag = when {
                            !ready && (state.downloading || state.loading) -> "Downloading…" to com.d365fo.mobileops.presentation.common.focus.TagKind.Info
                            !ready -> "Not downloaded" to com.d365fo.mobileops.presentation.common.focus.TagKind.Violet
                            c.toCount > 0 -> "${c.toCount} of ${c.bins} to count" to com.d365fo.mobileops.presentation.common.focus.TagKind.Info
                            else -> "Counted" to com.d365fo.mobileops.presentation.common.focus.TagKind.Ok
                        },
                        chevron = ready,
                        onClick = { viewModel.open(c.countId, onCount) },
                    )
                }
            }
        }
    }
}

// ---------------------------------------------------------------------------------------------
// A count's bins
// ---------------------------------------------------------------------------------------------

data class BinCountState(
    val countId: String = "",
    val detail: BinCountDetail? = null,
    val loading: Boolean = true,
    val error: String? = null,
    val saved: Boolean = false,
    val drafts: Map<String, Int> = emptyMap(),
    val waiting: Set<String> = emptySet(),
    val user: String = "",
    /** A bin scanned on the list: the screen opens it. */
    val open: String? = null,
    /** The location scanned (location step, user 1 Dec 2026): only its bins show. Blank until one is. */
    val location: String = "",
    /** Bins waiting to be sent -> the location they were counted in. */
    val waitingIn: Map<String, String> = emptyMap(),
    /** The bin opened last from this list: once it is closed, the next one is offered (part E4, 18 Dec 2026). */
    val lastOpened: String = "",
) {
    /** Counts shows first counts only (user, 19 Dec 2026: "recount should go to recount menu"): recount bins are left out. */
    private val bins: List<CountBin> get() = detail?.bins.orEmpty().filterNot { it.isRecount }
    val total: Int get() = bins.size
    /** A bin (a location without bins) sent back for a recount: scanned here, it opens as a recount. */
    fun recountOf(value: String): CountBin? = detail?.bins.orEmpty().firstOrNull {
        it.isRecount && (if (noBins) it.location.trim() else it.binId).equals(value, ignoreCase = true)
    }
    /** A count without bins (15 Dec 2026): a location is what is counted, so choosing one starts counting it. */
    val noBins: Boolean get() = detail?.count?.noBins == true
    fun nameOf(b: CountBin): String = detail?.count?.nameOf(b) ?: b.binId
    /** Without bins: what is counted in [loc]. */
    fun unitIn(loc: String): CountBin? = bins.firstOrNull { it.location.trim().equals(loc.trim(), ignoreCase = true) }
    /** The counter a scanned bin or location was given to, when it is not this worker's. */
    fun othersName(value: String): String? = detail?.others.orEmpty()
        .firstOrNull { (if (noBins) it.location.trim() else it.binId).equals(value, ignoreCase = true) }?.assignedTo
    val othersOpen: Boolean get() = detail?.others.orEmpty().any { it.open }
    fun localDone(b: CountBin): Boolean = b.binId.uppercase() in waiting
    /** This worker started it (a claim of their own): an orange bar. */
    fun mine(b: CountBin): Boolean = b.open && b.claimedBy.isNotBlank() && b.claimedBy.equals(user, ignoreCase = true)
    /** Another worker is counting it: locked until they finish or a supervisor releases it. */
    fun lockedBy(b: CountBin): String? = b.claimedBy.takeIf { it.isNotBlank() && !it.equals(user, ignoreCase = true) && b.open }
    val toCount: List<CountBin> get() = bins.filter { it.open && !localDone(it) }
    val done: List<CountBin> get() = bins.filterNot { it.open && !localDone(it) }

    private val binsHaveLocations: Boolean get() = bins.any { it.location.isNotBlank() }
    /**
     * The locations a worker scans before the bins: the bins' own locations, else the count's
     * location. None at all - no location step. A bin without a location shows in every location.
     */
    val locations: List<String> get() = bins.map { it.location.trim() }.filter { it.isNotBlank() }.distinctBy { it.uppercase() }
        .ifEmpty { listOfNotNull(detail?.count?.location?.trim()?.takeIf { it.isNotBlank() }) }
        .ifEmpty { detail?.storeLocations.orEmpty().map { it.trim() }.filter { it.isNotBlank() }.distinctBy { it.uppercase() } }
    fun inLocation(b: CountBin, loc: String = location): Boolean =
        !binsHaveLocations || b.location.isBlank() || b.location.trim().equals(loc, ignoreCase = true)
    fun toCountIn(loc: String): Int = toCount.count { inLocation(it, loc) }
    val toCountHere: List<CountBin> get() = toCount.filter { inLocation(it) }
    val doneHere: List<CountBin> get() = done.filter { inLocation(it) }
    /** "All locations" with the store's locations to choose from (the bins have none of their own). */
    val storeMode: Boolean get() = !binsHaveLocations && detail?.count?.location.isNullOrBlank() && detail?.storeLocations.orEmpty().isNotEmpty()
    /** Where a counted bin was counted: this device's copy waiting to be sent, else the middleware's. */
    fun countedIn(b: CountBin): String = waitingIn[b.binId.uppercase()]?.takeIf { it.isNotBlank() } ?: b.countedIn
    /** Every bin counted on an "All locations" count: the bins per location, a location with none says so. */
    val locationSummary: List<Pair<String, List<CountBin>>> get() =
        if (!storeMode || toCount.isNotEmpty()) emptyList()
        else locations.map { l -> l to done.filter { countedIn(it).trim().equals(l, ignoreCase = true) } }
    /**
     * After Close (part E4): the next bin to count - the next one in bin order in the same location, else the first of the next
     * location that has one - not counted, not locked by someone else (bins given to other counters are never in [bins]).
     * Recount bins stay under Recount. Null while the last bin is still open (Back without closing) or nothing is left.
     */
    val next: CountBin? get() {
        val last = detail?.bins.orEmpty().firstOrNull { it.binId.equals(lastOpened, ignoreCase = true) } ?: return null
        if (last.isRecount || (last.open && !localDone(last))) return null
        return nextAfter(last)
    }

    fun nextAfter(last: CountBin): CountBin? {
        val free = toCount.filter { lockedBy(it) == null && !it.binId.equals(last.binId, ignoreCase = true) }
        if (free.isEmpty()) return null
        fun loc(b: CountBin) = b.location.trim().uppercase()
        val here = free.filter { loc(it) == loc(last) }.sortedWith(compareBy(NaturalOrder) { it.binId })
        here.firstOrNull { NaturalOrder.compare(it.binId, last.binId) > 0 }?.let { return it }
        val order = locations.map { it.uppercase() }
        val at = order.indexOf(loc(last))
        val after = (order.drop(at + 1) + order.take(at + 1)).filter { it != loc(last) }
        for (l in after) free.filter { loc(it) == l }.minWithOrNull(compareBy(NaturalOrder) { it.binId })?.let { return it }
        return here.firstOrNull() ?: free.minWithOrNull(compareBy(NaturalOrder) { it.binId })
    }

    /** Scan a location first: none scanned yet, or the scanned one is counted and others are not. */
    val needsLocation: Boolean get() = locations.isNotEmpty() && toCount.isNotEmpty() && (noBins || location.isBlank() || toCountHere.isEmpty())
}

@HiltViewModel
class BinCountViewModel @Inject constructor(
    private val repository: BinCountRepository,
    private val scannerBridge: HidScannerBridge,
    private val scanFeedback: ScanFeedback,
    private val savedStateHandle: SavedStateHandle,
) : ViewModel() {
    private val countId: String = savedStateHandle.get<String>("countId").orEmpty()
    private val _state = MutableStateFlow(
        BinCountState(
            countId = countId, detail = repository.cachedCount(countId), user = repository.userName(),
            location = savedStateHandle.get<String>(KEY_LOCATION).orEmpty(),
        ),
    )
    val state = _state.asStateFlow()

    init {
        viewModelScope.launch {
            repository.outbox.collect { list ->
                _state.update { s ->
                    val mine = list.filter { it.countId.equals(countId, true) && it.refused.isEmpty() }
                    s.copy(waiting = mine.map { it.binId.uppercase() }.toSet(), waitingIn = mine.associate { it.binId.uppercase() to it.location })
                }
            }
        }
        viewModelScope.launch { scannerBridge.scans.collect { onScan(it.value) } }
    }

    fun onCameraDecoded(value: String) = scannerBridge.submitCameraScan(value)

    /** Scans reach every screen still open: this list takes them only while it is in front. */
    private var inFront = false
    fun setInFront(front: Boolean) { inFront = front }

    fun refresh() {
        _state.update { it.copy(loading = true, error = null, drafts = drafts(it.detail)) }
        viewModelScope.launch {
            when (val r = repository.count(countId)) {
                is NetworkResult.Success -> _state.update { it.copy(loading = false, detail = r.data, saved = false, drafts = drafts(r.data)) }
                is NetworkResult.Error -> _state.update {
                    if (it.detail != null && r.failure.retryable) it.copy(loading = false, saved = true) else it.copy(loading = false, error = r.failure.message)
                }
                NetworkResult.Loading -> Unit
            }
            autoPick()
        }
    }

    private var autoLocation = false
    private var autoBin = false

    /**
     * One location, or one bin to count there: chosen for the worker (user, 10 Dec 2026: "if it is one location or
     * one bin no for the user to choose it"). Once each per visit, so Back from the bin doesn't open it again.
     */
    private fun autoPick() {
        val s = _state.value
        if (s.detail == null) return
        if (!autoLocation && s.needsLocation && s.location.isBlank()) {
            val withBins = s.locations.filter { s.toCountIn(it) > 0 }
            if (withBins.size == 1) {
                autoLocation = true
                if (!s.noBins) setLocation(withBins.single())
                else s.unitIn(withBins.single())?.takeIf { s.lockedBy(it) == null }?.let { b -> _state.update { it.copy(error = null, open = b.binId) } }
            }
        }
        val now = _state.value
        if (!autoBin && !now.needsLocation) {
            val bin = now.toCountHere.singleOrNull()
            if (bin != null && now.lockedBy(bin) == null) { autoBin = true; _state.update { it.copy(error = null, open = bin.binId) } }
        }
    }

    private fun drafts(detail: BinCountDetail?): Map<String, Int> =
        detail?.let { d -> repository.draftLines(countId, d.bins.map { it.binId }).mapKeys { it.key.uppercase() } }.orEmpty()

    private fun onScan(raw: String) {
        if (!inFront) return
        val value = raw.trim().uppercase()
        val s = _state.value
        s.othersName(value)?.let { who ->
            scanFeedback.error()
            _state.update { it.copy(error = "$value is assigned to $who. Your supervisor can change that in the portal.") }
            return
        }
        // Sent back for a recount (user, 19 Dec 2026): it opens as a recount, as from Count > Recount.
        s.recountOf(value)?.let { r ->
            val lockedBy = r.claimedBy.takeIf { it.isNotBlank() && !it.equals(s.user, ignoreCase = true) }
            if (lockedBy != null) { scanFeedback.error(); _state.update { it.copy(error = lockedText(value, lockedBy)) } }
            else { scanFeedback.success(); _state.update { it.copy(error = null, open = r.binId) } }
            return
        }
        if (s.noBins) {
            val place = s.locations.firstOrNull { it.equals(value, ignoreCase = true) }
            if (place == null) { scanFeedback.error(); _state.update { it.copy(error = "$value is not a location of $countId.") } }
            else if (openPlace(place)) scanFeedback.success() else scanFeedback.warning()
            return
        }
        val bin = s.detail?.bins?.firstOrNull { it.binId.equals(value, ignoreCase = true) }
        val location = s.locations.firstOrNull { it.equals(value, ignoreCase = true) }
        // A location label: that location's bins show (also to move on to another location).
        if (location != null && bin == null) {
            scanFeedback.success()
            setLocation(location)
            return
        }
        when {
            s.needsLocation && bin != null -> { scanFeedback.error(); _state.update { it.copy(error = "Scan the location label first, then the bin.") } }
            s.needsLocation -> { scanFeedback.error(); _state.update { it.copy(error = "$value is not a location of $countId.") } }
            bin != null && !s.inLocation(bin) -> { scanFeedback.error(); _state.update { it.copy(error = "${bin.binId} is in ${bin.location.trim()}. Scan ${bin.location.trim()} first.") } }
            bin == null -> { scanFeedback.error(); _state.update { it.copy(error = "$value is not a bin of $countId.") } }
            !bin.open || s.localDone(bin) -> { scanFeedback.warning(); _state.update { it.copy(error = "${bin.binId} is counted. The supervisor sends it back if it needs a recount.") } }
            s.lockedBy(bin) != null -> { scanFeedback.error(); _state.update { it.copy(error = lockedText(bin.binId, s.lockedBy(bin)!!)) } }
            else -> { scanFeedback.success(); _state.update { it.copy(error = null, open = bin.binId) } }
        }
    }

    fun opened() = _state.update { it.copy(open = null) }

    /** A bin was opened from this list: remembered, so the next one can be offered once it is closed. */
    fun started(binId: String) = _state.update { it.copy(lastOpened = binId) }

    /** "Count next": its location first when the bins have locations, then the bin. */
    fun countNext() {
        val n = _state.value.next ?: return
        if (!_state.value.noBins && n.location.isNotBlank()) setLocation(n.location.trim())
        _state.update { it.copy(error = null, lastOpened = "", open = n.binId) }
    }

    /** "Back to bins": the offer goes away until another bin is closed. */
    fun skipNext() = _state.update { it.copy(lastOpened = "") }

    private fun setLocation(location: String) {
        savedStateHandle[KEY_LOCATION] = location
        _state.update { it.copy(location = location, error = null) }
    }

    /** Back on the bins of a location: to the location step again. */
    fun leaveLocation() = setLocation("")

    /** A tap on a location: the same as scanning its label. */
    fun chooseLocation(location: String) { if (_state.value.noBins) openPlace(location) else setLocation(location) }

    /** A count without bins: a location opens for counting straight away. False: it can't be counted now, and why is shown. */
    private fun openPlace(location: String): Boolean {
        val s = _state.value
        val b = s.unitIn(location) ?: return false
        val lockedBy = s.lockedBy(b)
        _state.update {
            when {
                !b.open || s.localDone(b) -> it.copy(error = "$location is counted. The supervisor sends it back if it needs a recount.")
                lockedBy != null -> it.copy(error = lockedText(location, lockedBy))
                else -> it.copy(error = null, open = b.binId)
            }
        }
        return _state.value.open != null
    }

    private companion object { const val KEY_LOCATION = "location" }

    fun showLocked(b: CountBin) = _state.update { it.copy(error = lockedText(it.nameOf(b), it.lockedBy(b).orEmpty())) }
}

@Composable
fun BinCountScreen(onBack: () -> Unit, onBin: (countId: String, binId: String, location: String) -> Unit, viewModel: BinCountViewModel = hiltViewModel()) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    // Read again each time the list is back in front: a bin just counted, or locked by someone else.
    androidx.lifecycle.compose.LifecycleResumeEffect(Unit) {
        viewModel.refresh()
        viewModel.setInFront(true)
        onPauseOrDispose { viewModel.setInFront(false) }
    }
    LaunchedEffect(state.open) { state.open?.let { viewModel.opened(); viewModel.started(it); val b = state.detail?.bins?.firstOrNull { b -> b.binId == it }; onBin(state.countId, it, if (state.noBins || b?.isRecount == true) b?.location.orEmpty() else state.location) } }
    val detail = state.detail
    val total = state.total
    val next = state.next
    // One location: chosen for the worker, so Back leaves the count rather than showing a list of one.
    val inLocation = state.location.isNotBlank() && !state.needsLocation && state.locations.count { state.toCountIn(it) > 0 || it.equals(state.location, true) } > 1
    androidx.activity.compose.BackHandler(enabled = inLocation) { viewModel.leaveLocation() }
    // Side by side (a tablet on its side): the locations stay on the left, the chosen one's bins on the right.
    val beside = isWideLayout() && !state.noBins && state.locations.size > 1 && state.toCount.isNotEmpty()
    // Boxes per row from the list's own width (a tablet's column is narrower than the screen).
    var listWidth by remember { mutableStateOf(0) }
    val cols = boxColumns(with(androidx.compose.ui.platform.LocalDensity.current) { listWidth.toDp() })
    FocusScreen(
        sideFirst = true,
        sidePane = if (beside) { {
            FocusCaption("Available locations", Modifier.padding(start = FocusDimens.side, top = 16.dp, bottom = 4.dp))
            LazyColumn(Modifier.fillMaxWidth()) {
                boxGrid("side-", state.locations.map { locationBox(state, it, viewModel::chooseLocation) }, 2)
            }
        } } else {
            null
        },
        title = state.countId,
        onBack = { if (inLocation) viewModel.leaveLocation() else onBack() },
        // After Close (part E4): the next one is offered; the list stays under it.
        actions = next?.let { n -> {
            FocusButton("Back to ${if (state.noBins) "locations" else "bins"}", onClick = viewModel::skipNext, modifier = Modifier.weight(1f))
            FocusButton("Count ${state.nameOf(n)}", onClick = viewModel::countNext, primary = true, modifier = Modifier.weight(1f))
        } },
        counter = if (detail == null) null else "${state.done.size}/$total",
        progress = if (total > 0) state.done.size.toFloat() / total else null,
        band = when {
            state.error != null -> BandState(BandKind.Bad, if (detail == null) "Not loaded" else "Check", state.error)
            next != null -> BandState(BandKind.Info, if (state.noBins) "Next location" else "Next bin",
                if (state.noBins || next.location.isBlank()) state.nameOf(next) else "${state.nameOf(next)} in ${next.location.trim()}")
            state.loading && detail == null -> BandState(BandKind.Info, "Loading", "Reading ${state.countId}")
            // The rest is assigned to other counters (15 Dec 2026).
            detail != null && total == 0 && state.othersOpen -> BandState(BandKind.Info, "Nothing for you here", "${state.countId} is assigned to other counters")
            detail != null && state.toCount.isEmpty() && state.othersOpen -> BandState(BandKind.Ok, "You are done here", "Other counters have the rest of ${state.countId}")
            detail != null && state.toCount.isEmpty() -> BandState(BandKind.Ok, if (state.noBins) "All locations counted" else "All bins counted", "The supervisor reviews ${state.countId}")
            state.needsLocation && state.location.isNotBlank() -> BandState(BandKind.Ok, "${state.location} counted", "Scan the next location")
            else -> null
        },
        scanPill = when {
            state.toCount.isEmpty() -> null
            state.needsLocation -> { { ScanPillField(label = "Scan a location") } }
            state.noBins -> null // the whole store: nothing to scan first
            else -> { { ScanPillField(label = "Scan a bin") } }
        },
        topBarTrailing = {
            IconButton(onClick = viewModel::refresh, modifier = Modifier.size(48.dp)) {
                Icon(Icons.Default.Refresh, contentDescription = "Refresh", tint = FocusColors.onBar)
            }
        },
    ) {
        if (state.loading && detail != null) LinearProgressIndicator(Modifier.fillMaxWidth().padding(horizontal = FocusDimens.side, vertical = 4.dp))
        // The step first, its scan bar under it, then what can be chosen (user, 7 Dec 2026).
        val choosingBin = !state.needsLocation && state.toCountHere.isNotEmpty()
        when {
            state.needsLocation && state.toCount.isNotEmpty() -> ListTaskBox("Scan a location", TaskIcons.Place, step = true)
            choosingBin -> ListTaskBox(if (state.noBins) "Choose where to count" else "Choose a bin", TaskIcons.Pick, step = true)
        }
        LazyColumn(Modifier.weight(1f).fillMaxWidth().onSizeChanged { listWidth = it.width }) {
            // No type/description line above the bins (user, 1 Dec 2026): the list says enough.
            if (state.needsLocation && !beside) {
                // Location step: scan the location label; its bins show next.
                item(key = "loc-caption") { FocusCaption("Available locations", Modifier.padding(start = 16.dp, top = 16.dp, bottom = 4.dp)) }
                boxGrid("loc-", state.locations.map { locationBox(state, it, viewModel::chooseLocation) }, cols)
            }
            if (inLocation && !beside) {
                item(key = "loc-here-caption") { FocusCaption("Selected location", Modifier.padding(start = 16.dp, top = 16.dp, bottom = 4.dp)) }
                item(key = "loc-here") {
                    FocusListRow(
                        title = state.location,
                        titleIsCode = true,
                        icon = TaskIcons.Place,
                        subtitle = "Location",
                        count = if (state.locations.size > 1) "Change" else null,
                        chevron = state.locations.size > 1,
                        onClick = if (state.locations.size > 1) viewModel::leaveLocation else null,
                    )
                }
            }
            if (!state.needsLocation && state.toCountHere.isNotEmpty()) {
                item(key = "bins-caption") { FocusCaption(if (state.noBins) "Whole store" else "Available bins", Modifier.padding(start = 16.dp, top = 16.dp, bottom = 4.dp)) }
                // Boxes with a status bar on top (user, 19 Dec 2026), like the portal's bin tiles.
                boxGrid("open-", state.toCountHere.map { b ->
                    val lines = state.drafts[b.binId.uppercase()] ?: 0
                    val lockedBy = state.lockedBy(b)
                    BoxSpec(
                        key = b.binId,
                        code = state.nameOf(b),
                        detail = listOfNotNull(
                            b.location.takeIf { it.isNotBlank() && !inLocation && !state.noBins },
                            b.description.takeIf { it.isNotBlank() },
                            lockedBy?.let { "Counting: $it" },
                            lines.takeIf { it > 0 }?.let { if (it == 1) "1 line here" else "$it lines here" },
                        ).joinToString(" · ").ifEmpty { null },
                        tag = if (lockedBy != null) "Locked" to com.d365fo.mobileops.presentation.common.focus.TagKind.Warn else null,
                        look = when {
                            lockedBy != null -> BoxLook.Locked
                            state.mine(b) -> BoxLook.Mine
                            else -> BoxLook.ToCount
                        },
                        onClick = { if (lockedBy != null) viewModel.showLocked(b) else { viewModel.started(b.binId); onBin(state.countId, b.binId, state.location) } },
                    )
                }, cols)
            }
            val summary = state.locationSummary
            if (summary.isNotEmpty()) {
                item(key = "loc-sum") { ListTaskBox("Locations", TaskIcons.Place) }
                items(summary, key = { "sum-" + it.first.uppercase() }) { (loc, bins) ->
                    FocusListRow(
                        title = loc,
                        titleIsCode = true,
                        state = if (bins.isEmpty()) RowState.Open else RowState.Done,
                        subtitle = bins.map { it.binId }.sortedWith(NaturalOrder).joinToString(" · ").ifEmpty { null },
                        tag = if (bins.isEmpty()) "No bins" to com.d365fo.mobileops.presentation.common.focus.TagKind.Neutral
                        else binsText(bins.size) to com.d365fo.mobileops.presentation.common.focus.TagKind.Ok,
                    )
                }
            }
            val counted = if (state.needsLocation || summary.isNotEmpty()) emptyList() else if (inLocation) state.doneHere else state.done
            if (counted.isNotEmpty()) {
                item(key = "done-caption") { FocusCaption("Counted", Modifier.padding(start = 16.dp, top = 16.dp, bottom = 4.dp)) }
                boxGrid("done-", counted.map { b ->
                    BoxSpec(
                        key = b.binId,
                        code = state.nameOf(b),
                        detail = b.location.takeIf { it.isNotBlank() && !inLocation && !state.noBins },
                        tag = when {
                            state.localDone(b) -> "Waiting to send" to com.d365fo.mobileops.presentation.common.focus.TagKind.Info
                            b.state == CountBin.EMPTY -> "Empty" to com.d365fo.mobileops.presentation.common.focus.TagKind.Teal
                            b.state == CountBin.ACCEPTED -> "Accepted" to com.d365fo.mobileops.presentation.common.focus.TagKind.Ok
                            else -> "Counted" to com.d365fo.mobileops.presentation.common.focus.TagKind.Ok
                        },
                        look = when {
                            state.localDone(b) -> BoxLook.Waiting
                            b.state == CountBin.EMPTY -> BoxLook.Empty
                            else -> BoxLook.Counted
                        },
                        onClick = null,
                    )
                }, cols)
            }
        }
    }
}

/** A location of a count without bins: it is counted itself, so its own state shows. */
private fun placeBox(state: BinCountState, loc: String, onChoose: (String) -> Unit): BoxSpec? {
    val b = state.unitIn(loc) ?: return null
    val lockedBy = state.lockedBy(b)
    val open = b.open && !state.localDone(b)
    val lines = state.drafts[b.binId.uppercase()] ?: 0
    return BoxSpec(
        key = loc.uppercase(),
        code = loc,
        detail = listOfNotNull(
            lockedBy?.let { "Counting: $it" },
            lines.takeIf { open && it > 0 }?.let { if (it == 1) "1 line here" else "$it lines here" },
        ).joinToString(" · ").ifEmpty { null },
        tag = when {
            lockedBy != null -> "Locked" to com.d365fo.mobileops.presentation.common.focus.TagKind.Warn
            state.localDone(b) -> "Waiting to send" to com.d365fo.mobileops.presentation.common.focus.TagKind.Info
            b.state == CountBin.EMPTY -> "Empty" to com.d365fo.mobileops.presentation.common.focus.TagKind.Teal
            !open -> "Counted" to com.d365fo.mobileops.presentation.common.focus.TagKind.Ok
            else -> null
        },
        look = when {
            lockedBy != null -> BoxLook.Locked
            state.localDone(b) -> BoxLook.Waiting
            b.state == CountBin.EMPTY -> BoxLook.Empty
            !open -> BoxLook.Counted
            state.mine(b) -> BoxLook.Mine
            else -> BoxLook.ToCount
        },
        onClick = if (open) { { onChoose(loc) } } else null,
    )
}

/** A location of the count: its bins still to count; the open one is orange. */
private fun locationBox(state: BinCountState, loc: String, onChoose: (String) -> Unit): BoxSpec {
    if (state.noBins) placeBox(state, loc, onChoose)?.let { return it }
    val left = state.toCountIn(loc)
    val current = !state.needsLocation && loc.equals(state.location, ignoreCase = true)
    val waiting = left == 0 && state.done.any { state.inLocation(it, loc) && state.localDone(it) }
    return BoxSpec(
        key = loc.uppercase(),
        code = loc,
        detail = listOfNotNull("Open".takeIf { current }, if (left == 0) null else binsText(left) + " to count").joinToString(" · ").ifEmpty { null },
        tag = when {
            left > 0 -> null
            waiting -> "Waiting to send" to com.d365fo.mobileops.presentation.common.focus.TagKind.Info
            else -> "Counted" to com.d365fo.mobileops.presentation.common.focus.TagKind.Ok
        },
        look = when {
            left > 0 && current -> BoxLook.Mine
            left > 0 -> BoxLook.ToCount
            waiting -> BoxLook.Waiting
            else -> BoxLook.Counted
        },
        onClick = if (left > 0) { { onChoose(loc) } } else null,
    )
}

// ---------------------------------------------------------------------------------------------
// Counting one bin
// ---------------------------------------------------------------------------------------------

data class BinCountBinState(
    val countId: String = "",
    val binId: String = "",
    val bin: CountBin? = null,
    val location: String = "",
    val lines: List<BinDraftLine> = emptyList(),
    val pending: PendingCount? = null,
    val busy: Boolean = false,
    val message: String? = null,
    val error: String? = null,
    /** What went wrong, in a few words: the heading over [error]. */
    val errorTitle: String = "Check",
    /** The lines saved so far came back from the middleware (8 Dec 2026): said until the next change. */
    val carried: String? = null,
    /** Submitted or marked empty: the screen closes. */
    val finished: Boolean = false,
    /** This bin can't be counted here: another worker holds it, it is counted, or it was released. */
    val blocked: String? = null,
    val blockedTitle: String = "",
    /**
     * Something was scanned in this bin, even if the lines were removed again (user, 1 Dec 2026):
     * the bin stays this worker's until they close it, it can no longer be marked empty, and only a
     * supervisor or admin releases it in the portal.
     */
    val scanned: Boolean = false,
    /** A cycle count: the menu offers Items in count. */
    val cycle: Boolean = false,
    /** A count without bins: the location's (or store's) name, shown instead of the bin. Blank in every other count. */
    val placeName: String = "",
    /** Scan each (part E1): every scan adds one and shows the running total; the pad is for corrections. */
    val scanEach: Boolean = false,
    /** What became of the RFID tags read in this visit; null until one is. */
    val tags: TagTally? = null,
) {
    val name: String get() = placeName.ifBlank { binId }
    val unit: String get() = if (placeName.isBlank()) "bin" else "location"
    val unitTitle: String get() = if (placeName.isBlank()) "Bin" else "Location"
    /** "A-01 › BIN-7", or the location alone in a count without bins. */
    val place: String get() = if (placeName.isNotBlank()) placeName else listOf(location, binId).filter { it.isNotBlank() }.joinToString(" › ").ifBlank { binId }
}

@HiltViewModel
class BinCountBinViewModel @Inject constructor(
    private val repository: BinCountRepository,
    private val items: OrderCreationRepository,
    private val lookup: OnDemandLookupRepository,
    private val scannerBridge: HidScannerBridge,
    private val scanFeedback: ScanFeedback,
    private val syncStatus: SyncStatusProvider,
    private val itemUnits: com.d365fo.mobileops.data.repository.ItemUnitRepository,
    workerSession: WorkerSessionRepository,
    savedStateHandle: SavedStateHandle,
) : ViewModel() {
    private val countId: String = savedStateHandle.get<String>("countId").orEmpty()
    private val binId: String = savedStateHandle.get<String>("binId").orEmpty()
    /** The location chosen on the count's list ("All locations": one of the store's). */
    private val chosenLocation: String = savedStateHandle.get<String>("location").orEmpty()
    private val warehouse = workerSession.session.value?.selected?.warehouseId.orEmpty()
    /** D365FO answers (items, batches): offline the device's item copy is used. */
    private var online = true

    private val saved = repository.draft(countId, binId)
    private val _state = MutableStateFlow(BinCountBinState(countId = countId, binId = binId, lines = saved?.lines.orEmpty(), scanned = !saved?.lines.isNullOrEmpty(), scanEach = repository.scanEach,
        placeName = repository.cachedCount(countId)?.let { d -> d.bins.firstOrNull { it.binId.equals(binId, true) }?.takeIf { d.count.noBins }?.let(d.count::nameOf) }.orEmpty()))
    val state = _state.asStateFlow()

    /** A cycle count's items (upper case): any other item is refused. Null for the other types. */
    private var cycleItems: Set<String>? = null

    /** The claim on this bin: blank until the middleware gave one (offline counting has none). */
    private var claimId: String = saved?.claimId.orEmpty()
    /** Tags read, in order; taken together while a lookup runs, so a reader at hundreds a second never waits. */
    private val tagsRead = kotlinx.coroutines.channels.Channel<List<String>>(kotlinx.coroutines.channels.Channel.UNLIMITED)
    /** GTIN to its line for one tag, or why its tags are not counted. Asked once per GTIN in this bin. */
    private val tagItems = mutableMapOf<String, TagItem>()
    private val tagsSkipped = mutableSetOf<String>()
    private var progressJob: kotlinx.coroutines.Job? = null

    init {
        viewModelScope.launch { syncStatus.status.collect { online = it.fullyOnline } }
        viewModelScope.launch {
            scannerBridge.scans.collect { scan ->
                val tags = EpcTag.split(scan.value)
                if (tags != null) tagsRead.trySend(tags) else onScan(scan.value)
            }
        }
        viewModelScope.launch { for (tags in tagsRead) countTags(tags) }
        viewModelScope.launch {
            // Read fresh when online: a recount asked since the copy was saved must show as one.
            online = runCatching { syncStatus.status.first().fullyOnline }.getOrDefault(true)
            val detail = (if (online) (repository.count(countId) as? NetworkResult.Success)?.data else null) ?: repository.cachedCount(countId)
            val bin = detail?.bins?.firstOrNull { it.binId.equals(binId, ignoreCase = true) }
            if (detail?.count?.type == "Cycle") cycleItems = detail.items.map { i -> i.trim().uppercase() }.toSet()
            _state.update {
                it.copy(
                    bin = bin,
                    placeName = if (detail?.count?.noBins == true && bin != null) detail.count.nameOf(bin) else it.placeName,
                    // A recount stays where the bin was counted last when nothing else says where it is.
                    location = bin?.location?.takeIf { l -> l.isNotBlank() } ?: detail?.count?.location?.takeIf { l -> l.isNotBlank() }
                        ?: chosenLocation.takeIf { l -> l.isNotBlank() } ?: bin?.countedIn.orEmpty(),
                    cycle = detail?.count?.type == "Cycle",
                    error = if (bin == null) "Bin $binId is not in the copy of $countId on this device. Open the count again online." else null,
                )
            }
            // The bin is this worker's while counting (user, 1 Dec 2026). Offline it can't be
            // claimed: counting goes on, and the middleware keeps the count when it arrives.
            if (bin != null && online) claim(bin.binId)
        }
    }

    private suspend fun claim(bin: String) {
        when (val r = repository.claim(countId, bin)) {
            is NetworkResult.Success -> {
                val earlier = claimId
                claimId = r.data.claimId
                if (r.data.scanned) _state.update { it.copy(scanned = true) }
                val here = _state.value.lines
                if (earlier.isNotBlank() && earlier != claimId && here.isNotEmpty()) {
                    // Released in the portal since these lines were counted - the supervisor decided about them.
                    released()
                } else if (r.data.lines.isNotEmpty() && (here.isEmpty() || r.data.otherDevice)) {
                    // Counted so far on another handheld, or on this one before it lost its copy (user, 8 Dec 2026):
                    // carry on from those lines, so what is sent next never has fewer than the middleware holds.
                    carryOn(r.data.lines, fromOtherDevice = r.data.otherDevice, replaced = here.size)
                } else if (here.isNotEmpty()) {
                    save(_state.value.lines)
                }
            }
            is NetworkResult.Error -> {
                val code = (r.failure as? com.d365fo.mobileops.util.AppFailure.BusinessRule)?.d365ErrorCode
                when (code) {
                    "BIN_LOCKED" -> block("${_state.value.unitTitle} locked", r.failure.message, keepLines = true)
                    "BIN_COUNTED" -> {
                        if (claimId.isNotBlank()) repository.dropDraft(countId, binId)
                        block("${_state.value.unitTitle} counted", r.failure.message)
                    }
                    "BIN_DELETED", "COUNT_CANCELLED" -> block("Not counted", r.failure.message)
                    else -> Unit // no answer: count on, it is sent when the connection is back
                }
            }
            NetworkResult.Loading -> Unit
        }
    }

    private fun block(title: String, message: String, keepLines: Boolean = false) {
        scanFeedback.error()
        _state.update { it.copy(blocked = message, blockedTitle = title, pending = null, lines = if (keepLines) it.lines else emptyList()) }
    }

    /** The supervisor released this bin: the lines here are not sent (the portal kept or deleted them). */
    private fun released() {
        repository.dropDraft(countId, binId)
        claimId = ""
        block("${_state.value.unitTitle} released", "${_state.value.unitTitle} ${_state.value.name} was released - by your supervisor in the portal, or after an hour with nothing counted. The lines on this handheld were not sent.")
    }

    /** The bin's lines as the middleware holds them become this handheld's, with item names from the device's item copy. */
    private suspend fun carryOn(saved: List<BinLineDto>, fromOtherDevice: Boolean, replaced: Int) {
        val names = mutableMapOf<String, String>()
        for (id in saved.map { it.itemId }.distinct()) {
            val found = runCatching { items.findItem(id, warehouse, offline = true) }.getOrNull()
            (found as? NetworkResult.Success)?.data?.itemName?.takeIf { it.isNotBlank() }?.let { names[id] = it }
        }
        val lines = saved.mapIndexed { i, l ->
            BinDraftLine(
                lineId = java.util.UUID.randomUUID().toString(), itemId = l.itemId, itemName = names[l.itemId].orEmpty(),
                configId = l.configId, sizeId = l.sizeId, colorId = l.colorId, styleId = l.styleId,
                batchId = l.batchId, serialId = l.serialId, quantity = l.quantity, unitId = l.unitId,
                countedAt = System.currentTimeMillis() - (saved.size - i),
            )
        }
        val location = saved.firstOrNull { it.locationId.isNotBlank() }?.locationId
        _state.update {
            it.copy(
                location = it.location.ifBlank { location.orEmpty() },
                scanned = true,
                carried = when {
                    !fromOtherDevice -> "${lines.size} line(s) counted earlier in this ${it.unit} are back."
                    replaced > 0 -> "This ${it.unit} was carried on on another handheld: its ${lines.size} line(s) are here now, in place of the $replaced on this one."
                    else -> "${lines.size} line(s) counted in this ${it.unit} on another handheld are here. Carry on counting."
                },
            )
        }
        repository.saveDraft(BinDraft(countId, binId, lines, claimId))
        _state.update { it.copy(lines = lines) }
    }

    /** The lines so far to the middleware, a moment after the last change - the supervisor sees them. */
    private fun sendProgress() {
        if (claimId.isBlank() || !online) return
        progressJob?.cancel()
        progressJob = viewModelScope.launch {
            kotlinx.coroutines.delay(PROGRESS_DELAY_MS)
            val s = _state.value
            val r = repository.saveProgress(countId, binId, claimId, s.lines, s.location)
            when (((r as? NetworkResult.Error)?.failure as? com.d365fo.mobileops.util.AppFailure.BusinessRule)?.d365ErrorCode) {
                "BIN_RELEASED" -> released()
                // Said at once, not when the worker closes it (user, 15 Dec 2026); the lines stay on the device, for a restore.
                "BIN_DELETED" -> block(
                    "${s.unitTitle} deleted",
                    "Your supervisor deleted ${s.unit} ${s.name} in the portal. Your lines are kept on this handheld in case it is restored.",
                    keepLines = true,
                )
            }
        }
    }

    override fun onCleared() {
        // Opened and left with nothing scanned: the bin is free for the others again. Once anything
        // was scanned, a supervisor or admin releases it in the portal (user, 1 Dec 2026).
        val s = _state.value
        if (!s.finished && !s.scanned && s.lines.isEmpty() && s.blocked == null) repository.releaseClaim(countId, binId, claimId)
        super.onCleared()
    }

    fun onCameraDecoded(value: String) = scannerBridge.submitCameraScan(value)

    fun dismissMessage() = _state.update { it.copy(message = null, error = null) }

    /** "Counted" was shown long enough. */
    fun doneShown() = _state.update { it.copy(message = null) }

    private fun onScan(raw: String) {
        val value = raw.trim()
        val s = _state.value
        if (value.isBlank() || s.bin == null || s.finished || s.busy || s.blocked != null) return
        val pending = s.pending
        when {
            pending != null && pending.needsSerial && !pending.needsVariant && !pending.needsBatch -> {
                scanFeedback.success(); _state.update { it.copy(pending = pending.copy(serialId = value)) }; addIfScanEach()
            }
            pending != null && pending.needsBatch && !pending.needsVariant -> setBatch(value)
            else -> scanItem(value)
        }
    }

    /** RFID (user, 20 Dec 2026): each tag is one item, or one case; a tag read again, or counted in another bin here, adds nothing. */
    private suspend fun countTags(first: List<String>) {
        val start = _state.value
        val bin = start.bin
        if (bin == null || start.finished || start.blocked != null) return
        val read = first.toMutableSet()
        while (true) read += tagsRead.tryReceive().getOrNull() ?: break
        val fresh = read - start.lines.flatMap { it.tags }.toSet() - tagsSkipped
        if (fresh.isEmpty()) return
        val elsewhere = repository.tagsElsewhere(countId, binId, repository.cachedCount(countId)?.bins.orEmpty().map { it.binId })
        var tally = (start.tags ?: TagTally()).copy(notLookedUp = false)
        val add = mutableListOf<BinDraftLine>()
        for ((gtin, tags) in fresh.groupBy { EpcTag.gtin(it) }) {
            val (other, here) = tags.partition { it in elsewhere }
            tagsSkipped += other
            tally = tally.copy(otherBin = tally.otherBin + other.size)
            if (here.isEmpty()) continue
            val item = if (gtin == null) TagItem.Unknown else tagItems[gtin] ?: tagItem(gtin).also { if (it !is TagItem.Later) tagItems[gtin] = it }
            // Not reached: not skipped, so the tags are looked up again the next time they are read.
            if (item !is TagItem.One && item !is TagItem.Later) tagsSkipped += here
            tally = when (item) {
                is TagItem.One -> {
                    add += item.line.copy(lineId = UUID.randomUUID().toString(), quantity = item.line.quantity * here.size, countedAt = System.currentTimeMillis(), tags = here)
                    tally.copy(counted = tally.counted + here.size)
                }
                TagItem.Unknown -> tally.copy(unknown = tally.unknown + here.size)
                TagItem.NotHere -> tally.copy(notInCount = tally.notInCount + here.size)
                is TagItem.ByHand -> tally.copy(byHand = tally.byHand + item.itemId)
                TagItem.Later -> tally.copy(notLookedUp = true)
            }
        }
        val now = _state.value
        if (now.finished || now.blocked != null) return
        _state.update { it.copy(tags = tally, error = null) }
        if (add.isEmpty()) return scanFeedback.error()
        var lines = now.lines
        for (one in add) lines = addScan(lines, one) ?: lines
        scanFeedback.success()
        save(lines)
    }

    private suspend fun tagItem(gtin: String): TagItem {
        val codes = EpcTag.barcodes(gtin)
        // The device's barcode copy first; D365FO is asked once, for the number as it is on the barcode (EAN-13 when it fits).
        var item: OrderItem? = null
        for (code in codes) {
            item = (items.findItem(code, warehouse, offline = true) as? NetworkResult.Success)?.data
            if (item != null) break
        }
        if (item == null) {
            if (!online) return TagItem.Later
            when (val live = items.findItem(codes.firstOrNull { it.length == 13 } ?: gtin, warehouse)) {
                is NetworkResult.Success -> item = live.data
                is NetworkResult.Error -> return if (live.failure.retryable) TagItem.Later else TagItem.Unknown
                NetworkResult.Loading -> return TagItem.Later
            }
        }
        val id = item.itemId.trim()
        val again = _state.value.bin?.takeIf { it.isRecount }?.recountItems.orEmpty()
        if (cycleItems?.contains(id.uppercase()) == false || (again.isNotEmpty() && again.none { it.equals(id, ignoreCase = true) })) return TagItem.NotHere
        val variant = item.scannedVariant ?: if (!item.hasProductDimensions) OrderVariant() else item.variants.singleOrNull()
        val pending = PendingCount(item = item, variant = variant)
        // A tag has no batch, and its serial is the label's, not D365FO's.
        if (pending.needsVariant || pending.needsBatch || pending.needsSerial) return TagItem.ByHand(id)
        val each = packOf(item, variant) ?: return TagItem.ByHand(id)
        val v = variant ?: OrderVariant()
        return TagItem.One(
            BinDraftLine(
                lineId = "", itemId = item.itemId, itemName = item.itemName, configId = v.configId, sizeId = v.sizeId, colorId = v.colorId, styleId = v.styleId,
                quantity = each.toDouble(), unitId = item.inventUnit,
            ),
        )
    }

    /** What one scan of the barcode is in the item's inventory unit (part E2); null when its unit has no conversion. */
    private suspend fun packOf(item: OrderItem, variant: OrderVariant?): java.math.BigDecimal? {
        val units = if (item.scannedUnit.isBlank() || item.scannedUnit.equals(item.inventUnit, true)) emptyList() else runCatching {
            val v = variant ?: OrderVariant()
            itemUnits.unitsFor(item.itemId, com.d365fo.mobileops.domain.model.ProductVariant(
                v.configId.ifBlank { null }, v.sizeId.ifBlank { null }, v.colorId.ifBlank { null }, v.styleId.ifBlank { null }), emptyList())
        }.getOrDefault(emptyList())
        return packInInventory(item.scannedQty, item.scannedUnit, item.inventUnit, units)
    }

    private fun scanItem(value: String) {
        _state.update { it.copy(busy = true, error = null, message = null) }
        viewModelScope.launch {
            when (val found = items.findItem(value, warehouse, offline = !online)) {
                is NetworkResult.Success -> {
                    val item = found.data
                    // A cycle count counts only its own items (user, 1 Dec 2026).
                    val only = cycleItems
                    if (only != null && item.itemId.trim().uppercase() !in only) {
                        scanFeedback.error()
                        _state.update { it.copy(busy = false, errorTitle = "Not in this count", error = "${item.itemId} ${item.itemName} is not one of the items of this cycle count. Don't count it.") }
                        return@launch
                    }
                    // One item sent back (19 Dec 2026): only it is counted again.
                    val again = _state.value.bin?.takeIf { it.isRecount }?.recountItems.orEmpty()
                    if (again.isNotEmpty() && again.none { it.equals(item.itemId.trim(), ignoreCase = true) }) {
                        scanFeedback.error()
                        _state.update { it.copy(busy = false, errorTitle = "Not in this recount", error = "${item.itemId} is not part of this recount. Count only ${again.joinToString(", ")}.") }
                        return@launch
                    }
                    val variant = item.scannedVariant ?: if (!item.hasProductDimensions) OrderVariant() else item.variants.singleOrNull()
                    // A case barcode (part E2): its quantity in the item's inventory unit, never guessed.
                    var pack: java.math.BigDecimal? = null
                    if (item.scannedQty.compareTo(java.math.BigDecimal.ONE) != 0 || (item.scannedUnit.isNotBlank() && !item.scannedUnit.equals(item.inventUnit, true))) {
                        pack = packOf(item, variant)
                        if (pack == null) {
                            scanFeedback.error()
                            _state.update { it.copy(busy = false, errorTitle = "Unit not known", error = "This barcode is ${qtyText(item.scannedQty.toDouble())} ${item.scannedUnit} of ${item.itemId}, and D365FO has no conversion from ${item.scannedUnit} to ${item.inventUnit} for it. Scan the item's own barcode, or ask for the conversion in D365FO.") }
                            return@launch
                        }
                        if (pack.compareTo(java.math.BigDecimal.ONE) == 0) pack = null
                    }
                    scanFeedback.success()
                    val label = if (pack == null) "" else "${item.scannedUnit.ifBlank { "Case" }} of ${pack.stripTrailingZeros().toPlainString()} ${item.inventUnit}".trim()
                    _state.update { it.copy(busy = false, pending = PendingCount(item = item, variant = variant, pack = pack, packLabel = label)) }
                    addIfScanEach()
                }
                is NetworkResult.Error -> { scanFeedback.error(); _state.update { it.copy(busy = false, errorTitle = "Check", error = found.failure.message) } }
                NetworkResult.Loading -> _state.update { it.copy(busy = false) }
            }
        }
    }

    /** A batch is checked against D365FO when online; offline it is taken as scanned. */
    private fun setBatch(value: String) {
        val pending = _state.value.pending ?: return
        fun accept() { scanFeedback.success(); _state.update { s -> s.copy(busy = false, error = null, pending = s.pending?.copy(batchId = value)) }; addIfScanEach() }
        if (!online) return accept()
        _state.update { it.copy(busy = true, error = null) }
        viewModelScope.launch {
            when (val r = lookup.isBatchRegistered(pending.item.itemId, value)) {
                is NetworkResult.Success -> if (r.data) accept() else {
                    scanFeedback.error(); _state.update { it.copy(busy = false, errorTitle = "Batch not found", error = "No batch $value of ${pending.item.itemId} in D365FO - not counted.") }
                }
                is NetworkResult.Error -> if (r.failure.retryable) accept() else {
                    scanFeedback.error(); _state.update { it.copy(busy = false, errorTitle = "Check", error = r.failure.message) }
                }
                NetworkResult.Loading -> _state.update { it.copy(busy = false) }
            }
        }
    }

    fun pickVariant(variant: OrderVariant) { _state.update { s -> s.copy(pending = s.pending?.copy(variant = variant)) }; addIfScanEach() }

    /** Pad or Scan each, remembered on this device. */
    fun setScanEach(on: Boolean) { repository.scanEach = on; _state.update { it.copy(scanEach = on) } }

    /** Scan each: once the item is known (variant, batch, serial), one is added to its line and the total shown. */
    private fun addIfScanEach() {
        val s = _state.value
        val p = s.pending ?: return
        if (!s.scanEach || p.needsVariant || p.needsBatch || p.needsSerial) return
        val v = p.variant ?: OrderVariant()
        val one = BinDraftLine(
            lineId = UUID.randomUUID().toString(), itemId = p.item.itemId, itemName = p.item.itemName,
            configId = v.configId, sizeId = v.sizeId, colorId = v.colorId, styleId = v.styleId,
            batchId = p.batchId, serialId = p.serialId, quantity = p.pack?.toDouble() ?: 1.0, unitId = p.item.inventUnit, countedAt = System.currentTimeMillis(),
        )
        val added = addScan(s.lines, one)
        if (added == null) {
            scanFeedback.error()
            _state.update { it.copy(pending = null, errorTitle = "Already counted", error = "Serial ${p.serialId} of ${p.item.itemId} is already counted here.") }
            return
        }
        save(added)
        _state.update {
            it.copy(pending = null, error = null, message = "${p.item.itemId} · ${if (p.pack != null) "+${qtyText(one.quantity)} (${p.packLabel}) · " else ""}${qtyText(added.first().quantity)} scanned")
        }
    }
    fun cancelPending() = _state.update { it.copy(pending = null) }

    /**
     * The item's units for the count pad (user, 10 Dec 2026: "units to choose ... case will be 6 pcs"): from
     * D365FO through the middleware, or the device's unit copy offline. The inventory unit is chosen to start with.
     */
    fun loadUnits() {
        val p = _state.value.pending ?: return
        if (p.unitsLoaded) return
        _state.update { s -> s.copy(pending = s.pending?.copy(unitsLoaded = true, unit = p.unit.ifBlank { p.item.inventUnit })) }
        viewModelScope.launch {
            val v = p.variant ?: OrderVariant()
            val list = runCatching {
                itemUnits.unitsFor(
                    p.item.itemId,
                    com.d365fo.mobileops.domain.model.ProductVariant(
                        v.configId.ifBlank { null }, v.sizeId.ifBlank { null }, v.colorId.ifBlank { null }, v.styleId.ifBlank { null },
                    ),
                    emptyList(),
                )
            }.getOrDefault(emptyList())
            _state.update { s ->
                val now = s.pending
                if (now == null || now.item.itemId != p.item.itemId) s else s.copy(pending = now.copy(units = list))
            }
        }
    }

    fun setUnit(unit: String) = _state.update { s -> s.copy(pending = s.pending?.copy(unit = unit)) }

    /** The typed number in the inventory unit, or null when it can't be converted. */
    fun inInventoryUnit(pending: PendingCount, text: String): java.math.BigDecimal? {
        val n = text.toBigDecimalOrNull() ?: return null
        val inv = pending.item.inventUnit
        if (pending.unit.isBlank() || pending.unit.equals(inv, ignoreCase = true) || inv.isBlank()) return n
        return com.d365fo.mobileops.domain.model.UnitConversion.parse(text, pending.units, pending.unit, inv).getOrNull()?.quantity
    }

    fun confirmQuantity(text: String) {
        val s = _state.value
        val pending = s.pending ?: return
        val qty = inInventoryUnit(pending, text)?.toDouble()?.takeIf { it >= 0 } ?: return
        val variant = pending.variant ?: OrderVariant()
        val line = BinDraftLine(
            lineId = UUID.randomUUID().toString(),
            itemId = pending.item.itemId,
            itemName = pending.item.itemName,
            configId = variant.configId, sizeId = variant.sizeId, colorId = variant.colorId, styleId = variant.styleId,
            batchId = pending.batchId, serialId = pending.serialId,
            quantity = qty, unitId = pending.item.inventUnit, countedAt = System.currentTimeMillis(),
        )
        save(listOf(line) + s.lines)
        val entered = text.toDoubleOrNull()
        val inUnit = pending.unit.isNotBlank() && !pending.unit.equals(pending.item.inventUnit, ignoreCase = true) && entered != null
        _state.update {
            it.copy(
                pending = null,
                message = if (inUnit) "${line.itemId} · ${qtyText(entered!!)} ${pending.unit} = ${qtyText(qty)} ${pending.item.inventUnit} counted"
                else "${line.itemId} · ${qtyText(qty)} counted",
            )
        }
    }

    fun setLineQuantity(line: BinDraftLine, quantity: Double) {
        if (quantity < 0) return
        save(_state.value.lines.map { if (it.lineId == line.lineId) it.copy(quantity = quantity) else it })
    }

    fun remove(line: BinDraftLine) = save(_state.value.lines.filterNot { it.lineId == line.lineId })

    private fun save(lines: List<BinDraftLine>) {
        _state.update { it.copy(lines = lines, scanned = it.scanned || lines.isNotEmpty(), carried = null) }
        repository.saveDraft(BinDraft(countId, binId, lines, claimId))
        sendProgress()
    }

    /** Submit bin, or Mark bin empty: into the outbox and sent (now, or once online). */
    fun finish(empty: Boolean) {
        val s = _state.value
        val bin = s.bin ?: return
        if (s.blocked != null) return
        if (!empty && s.lines.isEmpty()) return
        if (empty && (s.lines.isNotEmpty() || s.scanned)) return _state.update { it.copy(errorTitle = "${it.unitTitle} can't be marked empty", error = "Items were scanned here. Scan the items in this ${it.unit} and close it, or ask your supervisor to release it.") }
        progressJob?.cancel()
        repository.finish(countId, bin, warehouse, empty, s.lines, s.location, claimId, name = s.placeName)
        _state.update { it.copy(finished = true) }
    }
}

@Composable
fun BinCountBinScreen(onBack: () -> Unit, onItems: (countId: String) -> Unit = {}, viewModel: BinCountBinViewModel = hiltViewModel()) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    LaunchedEffect(state.finished) { if (state.finished) onBack() }
    var showLines by rememberSaveable { mutableStateOf(false) }
    var menuOpen by remember { mutableStateOf(false) }
    val pending = state.pending
    if (pending != null && pending.needsVariant) {
        VariantPickerDialog(item = pending.item, onPick = viewModel::pickVariant, onDismiss = viewModel::cancelPending)
    }
    if (showLines) {
        androidx.activity.compose.BackHandler { showLines = false }
        BinLines(state, onClose = { showLines = false }, onRemove = viewModel::remove, onSetQuantity = viewModel::setLineQuantity)
        return
    }
    val blocked = state.blocked
    if (blocked != null) {
        FocusScreen(
            title = state.name,
            onBack = onBack,
            actions = { FocusButton("Back", onClick = onBack, primary = true, modifier = Modifier.weight(1f)) },
        ) {
            FocusCenter(
                task = FocusTask(state.blockedTitle, null, Icons.Outlined.Lock, warn = true),
                caption = state.unitTitle,
                code = state.place,
                description = blocked,
            )
        }
        return
    }
    val bin = state.bin
    val recount = bin?.isRecount == true
    /** Sent back for these items only: the rest of the bin stays as counted. */
    val only = bin?.takeIf { recount }?.recountItems.orEmpty()
    val onlyText = only.joinToString(", ")
    val padOpen = pending != null && !pending.needsVariant && !pending.needsBatch && !pending.needsSerial
    val place = state.place
    val onePane = tabletMode() == TabletMode.Phone
    var typing by remember { mutableStateOf<BinDraftLine?>(null) }
    val last = state.lines.firstOrNull()
    val tags = state.tags
    /** The last message answered with OK: it comes back only when there is something new to say. */
    var read by remember { mutableStateOf<Any?>(null) }
    var tagsShown by remember { mutableStateOf<TagTally?>(null) }
    val noLines = state.scanned && state.lines.isEmpty() && pending == null
    val messageKey: Any? = when {
        state.error != null -> state.error
        tags?.left == true -> Triple(tags.unknown, tags.byHand, tags.notLookedUp)
        state.carried != null -> state.carried
        noLines -> "no lines"
        recount && state.lines.isEmpty() && pending == null -> "recount"
        else -> null
    }
    val message = when {
        messageKey == null || (state.error == null && messageKey == read) -> null
        state.error != null -> BandState(BandKind.Bad, state.errorTitle, state.error)
        tags?.left == true -> BandState(BandKind.Warn, "RFID", tags.text(state.unit))
        state.carried != null -> BandState(BandKind.Info, "Carried on", state.carried)
        noLines -> BandState(
            BandKind.Warn,
            "No lines",
            "Items were scanned here, so the ${state.unit} can't be marked empty. Scan its items and close it, or ask your supervisor to release it.",
        )
        else -> BandState(
            BandKind.Warn,
            "Recount",
            listOfNotNull(
                bin?.recountAskedBy?.takeIf { it.isNotBlank() }?.let { "Asked by $it" },
                if (only.isNotEmpty()) "count only $onlyText in this ${state.unit}" else "count the ${state.unit} again from the start",
            ).joinToString(" - "),
        )
    }
    FocusScreen(
        // With the room for it, the bin's lines show beside (or under) the scan.
        sidePane = {
            FocusCaption("Counted in this ${state.unit} · ${state.lines.size}", Modifier.padding(start = FocusDimens.side, top = 14.dp, bottom = 6.dp))
            if (state.lines.isEmpty()) {
                Text("Counted items show here.", style = FocusType.rowDetail, color = FocusColors.muted, modifier = Modifier.padding(FocusDimens.side))
            }
            BinLineList(state, onRemove = viewModel::remove, onSetQuantity = viewModel::setLineQuantity, onType = { typing = it }, modifier = Modifier.weight(1f))
        },
        title = state.name,
        onBack = onBack,
        counter = state.lines.size.takeIf { it > 0 }?.let { if (it == 1) "1 line" else "$it lines" },
        scanPill = if (bin != null) {
            {
                ScanPillField(
                    label = when {
                        pending?.needsBatch == true -> "Scan the batch number"
                        pending?.needsSerial == true -> "Scan the serial number"
                        state.scanEach -> "Scan each item: one per scan"
                        else -> "Scan an item to count"
                    },
                    enabled = !state.busy,
                )
            }
        } else {
            null
        },
        topBarTrailing = {
            Box {
                IconButton(onClick = { menuOpen = true }, modifier = Modifier.size(48.dp)) {
                    Icon(Icons.Default.MoreVert, contentDescription = "More", tint = FocusColors.onBar)
                }
                DropdownMenu(expanded = menuOpen, onDismissRequest = { menuOpen = false }) {
                    if (state.cycle) DropdownMenuItem(
                        text = { Text("Items in count") },
                        leadingIcon = { Icon(Icons.AutoMirrored.Filled.ListAlt, contentDescription = null) },
                        onClick = { menuOpen = false; onItems(state.countId) },
                        modifier = Modifier.heightIn(min = 56.dp),
                    )
                }
            }
        },
        actions = {
            when {
                bin == null -> FocusButton("Back", onClick = onBack, modifier = Modifier.weight(1f))
                pending != null && (pending.needsBatch || pending.needsSerial) ->
                    FocusButton("Undo", onClick = viewModel::cancelPending, icon = Icons.AutoMirrored.Filled.Undo, modifier = Modifier.weight(1f))
                state.lines.isEmpty() -> HoldToConfirmButton(
                    if (only.isNotEmpty()) (if (only.size == 1) "Item not here" else "Items not here") else "${state.unitTitle} is empty",
                    onConfirm = { viewModel.finish(empty = true) },
                    // Not once anything was scanned here (user, 1 Dec 2026).
                    enabled = !state.busy && !state.scanned,
                    modifier = Modifier.weight(1f),
                )
                else -> {
                    if (onePane) FocusButton("Lines", onClick = { showLines = true }, icon = Icons.AutoMirrored.Filled.ListAlt, enabled = !state.busy, modifier = Modifier.weight(1f))
                    HoldToConfirmButton(
                        if (recount) "Close recount" else "Close ${state.unit}",
                        onConfirm = { viewModel.finish(empty = false) },
                        enabled = !state.busy,
                        modifier = Modifier.weight(1f),
                    )
                }
            }
        },
        // A message is a sheet from the bottom (user, 20 Dec 2026): it moves nothing on the screen, and lies over the pad
        // so a number half typed stays.
        overlay = if (!padOpen && typing == null && message == null) null else { {
            if (padOpen) {
            LaunchedEffect(pending!!.item.itemId, pending.variant) { viewModel.loadUnits() }
            val inv = pending.item.inventUnit
            fun factor(u: String) = pending.units.firstOrNull { it.unitId.equals(u, ignoreCase = true) }?.factor?.stripTrailingZeros()
            QuantityPadSheet(
                pack = pending.pack,
                packLabel = pending.packLabel,
                units = if (pending.pack != null) emptyList() else (listOf(inv) + pending.units.map { it.unitId }).filter { it.isNotBlank() }.distinctBy { it.uppercase() },
                unit = pending.unit.ifBlank { inv },
                onUnit = viewModel::setUnit,
                inventoryUnit = inv,
                unitFactor = { u -> if (u.equals(inv, ignoreCase = true)) java.math.BigDecimal.ONE else factor(u) },
                math = { typed ->
                    val u = pending.unit.ifBlank { inv }
                    val f = factor(u)
                    if (typed.isEmpty() || u.equals(inv, ignoreCase = true) || f == null) null
                    else viewModel.inInventoryUnit(pending, typed)?.let { "$typed $u × ${f.toPlainString()} $inv = ${it.stripTrailingZeros().toPlainString()} $inv" }
                },
                initial = if (pending!!.item.serialActive || pending.pack != null) "1" else "",
                onSet = viewModel::confirmQuantity,
                onDismiss = viewModel::cancelPending,
                allowDecimal = true,
                voice = true,
                title = "Enter the count",
                subtitle = listOf(
                    pending.item.itemId,
                    listOfNotNull(
                        pending.item.itemName.takeIf { it.isNotBlank() && !it.equals(pending.item.itemId, true) },
                        pending.variant?.takeIf { pending.item.hasProductDimensions }?.label,
                        pending.batchId.takeIf { it.isNotBlank() }?.let { "Batch $it" },
                        pending.serialId.takeIf { it.isNotBlank() }?.let { "Serial $it" },
                        pending.item.inventUnit.takeIf { it.isNotBlank() },
                    ).joinToString(" · "),
                ),
            )
            } else {
                typing?.let { line -> LineQuantityPad(line, onSet = viewModel::setLineQuantity, onClose = { typing = null }) }
            }
            message?.let { m ->
                MessageSheet(m.kind, m.title, m.detail.orEmpty(), onOk = {
                    when {
                        state.error == null -> read = messageKey
                        bin == null -> onBack()
                        else -> viewModel.dismissMessage()
                    }
                })
            }
        } },
    ) {
        Box(Modifier.weight(1f).fillMaxWidth()) {
            Column(Modifier.fillMaxSize()) {
                // Pad or Scan each (part E1), remembered on this device.
                if (bin != null && pending == null) Row(Modifier.fillMaxWidth().padding(horizontal = FocusDimens.side, vertical = 8.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    com.d365fo.mobileops.presentation.common.focus.FocusChip("Pad", selected = !state.scanEach, onClick = { viewModel.setScanEach(false) }, modifier = Modifier.weight(1f))
                    com.d365fo.mobileops.presentation.common.focus.FocusChip("Scan each", selected = state.scanEach, onClick = { viewModel.setScanEach(true) }, modifier = Modifier.weight(1f))
                }
                when {
                    bin == null -> FocusCenter(caption = state.unitTitle, code = state.name, description = state.countId)
                    pending != null && !pending.needsVariant -> FocusCenter(
                        task = when {
                            pending.needsBatch -> FocusTask("Scan the batch", "on the box of ${pending.item.itemId}", Icons.Outlined.QrCodeScanner)
                            pending.needsSerial -> FocusTask("Scan the serial", "on ${pending.item.itemId}", Icons.Outlined.QrCodeScanner)
                            else -> FocusTask("Enter the count", "how many you see", Icons.Outlined.Dialpad)
                        },
                        caption = "Item",
                        code = pending.item.itemId,
                        description = listOfNotNull(
                            pending.item.itemName.takeIf { it.isNotBlank() && !it.equals(pending.item.itemId, ignoreCase = true) },
                            pending.variant?.takeIf { pending.item.hasProductDimensions }?.label,
                            pending.batchId.takeIf { it.isNotBlank() }?.let { "Batch $it" },
                        ).joinToString(" · ").ifEmpty { null },
                        unitLine = place,
                    )
                    last == null -> FocusCenter(
                        task = if (only.isNotEmpty()) FocusTask("Count only $onlyText in this ${state.unit}", "or hold the button if it is not here", Icons.Outlined.QrCodeScanner)
                        else FocusTask(if (recount) "Recount the ${state.unit}" else "Scan an item", "or hold the button if the ${state.unit} is empty", Icons.Outlined.QrCodeScanner),
                        caption = state.unitTitle,
                        code = place,
                        description = listOfNotNull(state.countId, bin.description.takeIf { it.isNotBlank() }).joinToString(" · "),
                    )
                    else -> FocusCenter(
                        task = FocusTask(if (only.isNotEmpty()) "Count only $onlyText in this ${state.unit}" else "Scan an item", null, Icons.Outlined.QrCodeScanner, done = true),
                        caption = "Last counted",
                        code = last.itemId,
                        description = listOfNotNull(
                            last.itemName.takeIf { it.isNotBlank() && !it.equals(last.itemId, ignoreCase = true) },
                            OrderVariant(last.configId, last.sizeId, last.colorId, last.styleId).takeIf { v -> v != OrderVariant() }?.label,
                            last.batchId.takeIf { it.isNotBlank() }?.let { "Batch $it" },
                            last.serialId.takeIf { it.isNotBlank() }?.let { "Serial $it" },
                        ).joinToString(" · ").ifEmpty { null },
                        quantity = qtyText(last.quantity),
                        unitLine = listOfNotNull(last.unitId.takeIf { it.isNotBlank() }, place.takeIf { it.isNotBlank() }).joinToString(" · "),
                    )
                }
            }
            // Over the content, so looking an item up moves nothing either.
            if (state.busy) LinearProgressIndicator(Modifier.align(Alignment.TopCenter).fillMaxWidth().padding(horizontal = FocusDimens.side))
            val done = state.message ?: tags?.takeIf { !it.left && it != tagsShown }?.text(state.unit)
            if (done != null) DoneBar(done, last?.countedAt, onShown = { viewModel.doneShown(); tagsShown = tags }, Modifier.align(Alignment.BottomCenter))
        }
    }
}

@Composable
private fun BinLines(
    state: BinCountBinState,
    onClose: () -> Unit,
    onRemove: (BinDraftLine) -> Unit,
    onSetQuantity: (BinDraftLine, Double) -> Unit,
) {
    var typing by remember { mutableStateOf<BinDraftLine?>(null) }
    FocusScreen(
        title = "Lines in ${state.name}",
        onBack = onClose,
        counter = state.lines.size.toString(),
        overlay = typing?.let { line -> { LineQuantityPad(line, onSet = onSetQuantity, onClose = { typing = null }) } },
    ) {
        BinLineList(state, onRemove, onSetQuantity, onType = { typing = it }, modifier = Modifier.weight(1f), task = true)
    }
}

/** A counted line's quantity, typed again. */
@Composable
private fun androidx.compose.foundation.layout.BoxScope.LineQuantityPad(line: BinDraftLine, onSet: (BinDraftLine, Double) -> Unit, onClose: () -> Unit) {
    QuantityPadSheet(
        initial = qtyText(line.quantity),
        onSet = { t -> onClose(); t.toDoubleOrNull()?.let { onSet(line, it) } },
        onDismiss = onClose,
        allowDecimal = true,
        voice = true,
        title = "Enter the count",
        subtitle = listOf(line.itemId, listOfNotNull(line.itemName.takeIf { it.isNotBlank() }, line.unitId.takeIf { it.isNotBlank() }).joinToString(" · ")),
    )
}

/** The bin's counted lines: change, type or remove each - its own screen on a phone, a pane on a tablet. */
@Composable
private fun BinLineList(
    state: BinCountBinState,
    onRemove: (BinDraftLine) -> Unit,
    onSetQuantity: (BinDraftLine, Double) -> Unit,
    onType: (BinDraftLine) -> Unit,
    modifier: Modifier = Modifier,
    task: Boolean = false,
) {
    var confirming by remember { mutableStateOf<BinDraftLine?>(null) }
    confirming?.let { line ->
        com.d365fo.mobileops.presentation.common.components.AlertDialog(
            onDismissRequest = { confirming = null },
            title = { Text("Remove this line?") },
            text = { Text("${line.itemId} · ${qtyText(line.quantity)} ${line.unitId}".trim()) },
            confirmButton = {
                com.d365fo.mobileops.presentation.common.components.DialogButtonRow(
                    dismiss = { com.d365fo.mobileops.presentation.common.components.CancelOutlinedButton(onClick = { confirming = null }, modifier = Modifier.weight(1f).heightIn(min = 56.dp)) { Text("Keep") } },
                    confirm = { com.d365fo.mobileops.presentation.common.components.CancelButton(onClick = { confirming = null; onRemove(line) }, modifier = Modifier.weight(1f).heightIn(min = 56.dp)) { Text("Remove") } },
                )
            },
        )
    }
    LazyColumn(modifier.fillMaxWidth()) {
        if (task) item(key = "task") { ListTaskBox("Check the lines", TaskIcons.Lines) }
        items(state.lines, key = { it.lineId }) { line ->
            val editable = line.serialId.isBlank()
            FocusLineCard(
                code = line.itemId,
                name = line.itemName,
                details = listOf(
                    listOfNotNull(
                        OrderVariant(line.configId, line.sizeId, line.colorId, line.styleId).takeIf { v -> v != OrderVariant() }?.label,
                        line.batchId.takeIf { it.isNotBlank() }?.let { "Batch $it" },
                        line.serialId.takeIf { it.isNotBlank() }?.let { "Serial $it" },
                    ).joinToString(" · "),
                ).filter { it.isNotBlank() },
                quantity = qtyText(line.quantity),
                unit = line.unitId,
                canMinus = editable,
                canPlus = editable,
                onMinus = if (editable) { { if (line.quantity <= 1.0) confirming = line else onSetQuantity(line, line.quantity - 1.0) } } else null,
                onPlus = if (editable) { { onSetQuantity(line, line.quantity + 1.0) } } else null,
                onQuantityTap = if (editable) { { onType(line) } } else null,
                onRemove = { confirming = line },
            )
        }
    }
}

private const val PROGRESS_DELAY_MS = 1_500L

private fun lockedText(bin: String, by: String) = "$bin is being counted by $by. Your supervisor can release it in the portal."

private fun binsText(n: Int) = if (n == 1) "1 bin" else "$n bins"
private fun placesText(n: Int, noBins: Boolean) = if (!noBins) binsText(n) else if (n == 1) "1 location" else "$n locations"
private fun qtyText(qty: Double): String = java.math.BigDecimal.valueOf(qty).stripTrailingZeros().toPlainString()

/** "2026-12-01T16:00:00.0000000+00:00" in the device's time zone: "1 Dec 20:00". */
internal fun dueLabel(iso: String): String = runCatching {
    java.time.format.DateTimeFormatter.ofPattern("d MMM HH:mm").withZone(java.time.ZoneId.systemDefault())
        .format(java.time.OffsetDateTime.parse(iso).toInstant())
}.getOrDefault(iso)

/** An item scanned that still needs its variant, batch or serial before it is counted. */
data class PendingCount(
    val item: OrderItem,
    val variant: OrderVariant? = null,
    val batchId: String = "",
    val serialId: String = "",
    /** The item's units with their factor to the inventory unit; the inventory unit is factor 1. */
    val units: List<com.d365fo.mobileops.domain.model.ItemUnit> = emptyList(),
    /** The unit being counted in; blank is the inventory unit. */
    val unit: String = "",
    val unitsLoaded: Boolean = false,
    /** A case barcode (part E2): how many inventory units one scan of it is, and what it said ("BOX of 12"). Null: one item. */
    val pack: java.math.BigDecimal? = null,
    val packLabel: String = "",
) {
    val needsVariant: Boolean get() = item.hasProductDimensions && variant == null
    val needsBatch: Boolean get() = item.batchActive && batchId.isBlank()
    val needsSerial: Boolean get() = item.serialActive && serialId.isBlank()
}

/**
 * Scan each (part E1): one more of an item on its line (same item, product dimensions and batch), which moves to the top;
 * a new line when there is none. A serial counted twice: null (refused). The lines' quantities stay in the inventory unit.
 */
internal fun addScan(lines: List<BinDraftLine>, one: BinDraftLine): List<BinDraftLine>? {
    fun same(a: BinDraftLine) = a.itemId.equals(one.itemId, true) && a.configId == one.configId && a.sizeId == one.sizeId &&
        a.colorId == one.colorId && a.styleId == one.styleId && a.batchId.equals(one.batchId, true)
    if (one.serialId.isNotBlank()) return if (lines.any { same(it) && it.serialId.equals(one.serialId, true) }) null else listOf(one) + lines
    val had = lines.firstOrNull { same(it) && it.serialId.isBlank() } ?: return listOf(one) + lines
    return listOf(had.copy(quantity = had.quantity + one.quantity, countedAt = one.countedAt, tags = had.tags + one.tags)) + lines.filterNot { it.lineId == had.lineId }
}

/** An RFID tag's item, as the count can take it. */
internal sealed interface TagItem {
    /** One tag's line: an item, or a case in inventory units. */
    data class One(val line: BinDraftLine) : TagItem
    /** It needs a batch, serial, variant or unit conversion a tag cannot say. */
    data class ByHand(val itemId: String) : TagItem
    data object Unknown : TagItem
    data object NotHere : TagItem
    data object Later : TagItem
}

/** The tags read in a bin, and those not counted, with why. */
data class TagTally(
    val counted: Int = 0,
    val otherBin: Int = 0,
    val unknown: Int = 0,
    val notInCount: Int = 0,
    val byHand: Set<String> = emptySet(),
    val notLookedUp: Boolean = false,
) {
    /** Something is left for the worker to do. */
    val left: Boolean get() = unknown > 0 || byHand.isNotEmpty() || notLookedUp

    val countedText: String get() = if (counted == 1) "1 tag counted" else "$counted tags counted"

    fun text(unit: String): String = listOfNotNull(
        countedText,
        "$otherBin already counted in another $unit".takeIf { otherBin > 0 },
        "$notInCount not in this count".takeIf { notInCount > 0 },
        "$unknown not known, count those by hand".takeIf { unknown > 0 },
        "scan ${byHand.joinToString(", ")} by hand".takeIf { byHand.isNotEmpty() },
        "some items could not be looked up, read them again".takeIf { notLookedUp },
    ).joinToString(" · ")
}

/**
 * A case barcode's quantity in the item's inventory unit (part E2): [qty] of [unit], converted with the item's own
 * unit conversion ([units]: factor to the inventory unit). Null when the unit has no conversion - refused, never guessed.
 */
internal fun packInInventory(qty: java.math.BigDecimal, unit: String, inventUnit: String, units: List<com.d365fo.mobileops.domain.model.ItemUnit>): java.math.BigDecimal? {
    if (unit.isBlank() || inventUnit.isBlank() || unit.equals(inventUnit, ignoreCase = true)) return qty
    val f = units.firstOrNull { it.unitId.equals(unit, ignoreCase = true) }?.factor?.takeIf { it.signum() > 0 } ?: return null
    return qty.multiply(f).stripTrailingZeros()
}

/** "2 BOX × 12 + 5 loose = 29 PCS" (part E2): boxes and loose items in the inventory unit. */
internal fun packTotal(boxes: java.math.BigDecimal, pack: java.math.BigDecimal, loose: java.math.BigDecimal): java.math.BigDecimal =
    boxes.multiply(pack).add(loose).stripTrailingZeros()
