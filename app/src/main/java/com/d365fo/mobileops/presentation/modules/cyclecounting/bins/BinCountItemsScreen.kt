package com.d365fo.mobileops.presentation.modules.cyclecounting.bins

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.filled.KeyboardArrowDown
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.hilt.navigation.compose.hiltViewModel
import androidx.lifecycle.SavedStateHandle
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import com.d365fo.mobileops.data.bincount.BinCountRepository
import com.d365fo.mobileops.data.local.dao.ItemDao
import com.d365fo.mobileops.data.sync.SyncStatusProvider
import com.d365fo.mobileops.presentation.common.focus.BandKind
import com.d365fo.mobileops.presentation.common.focus.BandState
import com.d365fo.mobileops.presentation.common.focus.FocusCaption
import com.d365fo.mobileops.presentation.common.focus.FocusChip
import com.d365fo.mobileops.presentation.common.focus.FocusListRow
import com.d365fo.mobileops.presentation.common.focus.FocusScreen
import com.d365fo.mobileops.presentation.common.focus.FocusSearchField
import com.d365fo.mobileops.presentation.common.focus.RowState
import com.d365fo.mobileops.presentation.common.focus.TagKind
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusType
import com.d365fo.mobileops.util.NetworkResult
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import javax.inject.Inject

// ---------------------------------------------------------------------------------------------
// Items in count (user, 3 Dec 2026): a read-only enquiry over a cycle count's items, opened from
// the bin screen's menu. Only what the signed-in worker counted - never on-hand, never anybody
// else's lines - so counting stays blind.
// ---------------------------------------------------------------------------------------------

/** One item of the count with what this worker counted of it, per bin. */
data class CountItemRow(
    val itemId: String,
    val name: String,
    val category: String,
    val unit: String,
    val barcodes: List<String>,
    /** Bin -> quantity and unit, as this worker counted them. Empty: not counted by them. */
    val bins: List<Triple<String, Double, String>>,
    /** A count without bins: [bins] are its locations. */
    val byLocation: Boolean = false,
) {
    val counted: Boolean get() = bins.isNotEmpty()
    /** "16 Pcs" - per unit when the lines used more than one. */
    val total: String get() = bins.groupBy { it.third }.entries.joinToString(" + ") { (u, l) -> qty(l.sumOf { it.second }) + (if (u.isBlank()) "" else " $u") }
    fun matches(q: String): Boolean = q.isBlank() || listOf(itemId, name, category).any { it.contains(q, ignoreCase = true) } ||
        barcodes.any { it.contains(q, ignoreCase = true) }
}

internal fun qty(v: Double): String = if (v == Math.floor(v)) v.toLong().toString() else "%.3f".format(v).trimEnd('0').trimEnd('.')

enum class ItemsView { Category, Item }
enum class ItemsFilter(val label: String) { All("All"), NotCounted("Not counted"), Counted("Counted") }

data class BinCountItemsState(
    val countId: String = "",
    val loading: Boolean = true,
    val rows: List<CountItemRow> = emptyList(),
    /** The middleware could not be read: only this device's lines are shown. */
    val deviceOnly: Boolean = false,
    val error: String? = null,
    val view: ItemsView = ItemsView.Category,
    val filter: ItemsFilter = ItemsFilter.All,
    val query: String = "",
    /** Categories opened; a search opens all that match. */
    val open: Set<String> = emptySet(),
    val selected: String? = null,
) {
    val countedCount: Int get() = rows.count { it.counted }
    val shown: List<CountItemRow> get() = rows.filter {
        it.matches(query.trim()) && when (filter) {
            ItemsFilter.All -> true
            ItemsFilter.Counted -> it.counted
            ItemsFilter.NotCounted -> !it.counted
        }
    }
}

@HiltViewModel
class BinCountItemsViewModel @Inject constructor(
    private val repository: BinCountRepository,
    private val itemDao: ItemDao,
    private val syncStatus: SyncStatusProvider,
    savedStateHandle: SavedStateHandle,
) : ViewModel() {
    private val countId: String = savedStateHandle.get<String>("countId").orEmpty()
    private val _state = MutableStateFlow(BinCountItemsState(countId = countId))
    val state = _state.asStateFlow()

    init { load() }

    fun load() {
        _state.update { it.copy(loading = true, error = null) }
        viewModelScope.launch {
            val online = runCatching { syncStatus.status.first().fullyOnline }.getOrDefault(true)
            val detail = (if (online) (repository.count(countId) as? NetworkResult.Success)?.data else null) ?: repository.cachedCount(countId)
            if (detail == null) {
                _state.update { it.copy(loading = false, error = "$countId is not on this device. Open the count online first.") }
                return@launch
            }
            val ids = detail.items.map { it.trim() }.filter { it.isNotEmpty() }.distinctBy { it.uppercase() }
            val (mine, fromServer) = if (online) repository.myCounted(countId, detail.bins.map { it.binId })
            else repository.myCounted(countId, detail.bins.map { it.binId }).let { it.first to false }
            val items = ids.chunked(500).flatMap { itemDao.itemsByIds(it) }.associateBy { it.itemId.uppercase() }
            val barcodes = ids.chunked(500).flatMap { itemDao.barcodesOfItems(it) }.groupBy({ it.itemId.uppercase() }, { it.barcode })
            val names = if (detail.count.noBins) detail.bins.associate { it.binId.uppercase() to detail.count.nameOf(it) } else emptyMap()
            val byItem = mine.groupBy { it.itemId.uppercase() }
            val rows = ids.map { id ->
                val key = id.uppercase()
                val item = items[key]
                CountItemRow(
                    itemId = item?.itemId ?: id,
                    name = item?.itemName.orEmpty(),
                    category = item?.category?.takeIf { it.isNotBlank() } ?: NO_CATEGORY,
                    unit = item?.inventoryUnit.orEmpty(),
                    barcodes = barcodes[key].orEmpty(),
                    bins = byItem[key].orEmpty()
                        .groupBy { it.binId.uppercase() to it.unitId.uppercase() }
                        .map { (_, l) -> Triple(names[l.first().binId.uppercase()] ?: l.first().binId, l.sumOf { it.quantity }, l.first().unitId) }
                        .sortedWith(compareBy(NaturalOrder) { it.first }),
                    byLocation = detail.count.noBins,
                )
            }.sortedWith(compareBy(NaturalOrder) { it.itemId })
            _state.update { it.copy(loading = false, rows = rows, deviceOnly = !fromServer) }
        }
    }

    fun setView(v: ItemsView) = _state.update { it.copy(view = v) }
    fun setFilter(f: ItemsFilter) = _state.update { it.copy(filter = f) }
    fun setQuery(q: String) = _state.update { it.copy(query = q) }
    fun toggle(category: String) = _state.update { it.copy(open = if (category in it.open) it.open - category else it.open + category) }
    fun select(itemId: String) = _state.update { it.copy(selected = if (it.selected == itemId) null else itemId) }

    companion object { const val NO_CATEGORY = "No category" }
}

/** Item numbers in natural order: CHP-2 before CHP-10. */
internal object NaturalOrder : Comparator<String> {
    private val parts = Regex("\\d+|\\D+")
    override fun compare(a: String, b: String): Int {
        val x = parts.findAll(a.uppercase()).map { it.value }.toList()
        val y = parts.findAll(b.uppercase()).map { it.value }.toList()
        for (i in 0 until minOf(x.size, y.size)) {
            val p = x[i]; val q = y[i]
            val c = if (p[0].isDigit() && q[0].isDigit()) p.trimStart('0').length.compareTo(q.trimStart('0').length).takeIf { it != 0 } ?: p.trimStart('0').compareTo(q.trimStart('0'))
            else p.compareTo(q)
            if (c != 0) return c
        }
        return x.size.compareTo(y.size)
    }
}

@Composable
fun BinCountItemsScreen(onBack: () -> Unit, viewModel: BinCountItemsViewModel = hiltViewModel()) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    val total = state.rows.size
    FocusScreen(
        title = "Items in count",
        onBack = onBack,
        counter = if (total > 0) "${state.countedCount}/$total" else null,
        progress = if (total > 0) state.countedCount.toFloat() / total else null,
        band = when {
            state.error != null -> BandState(BandKind.Bad, "Not loaded", state.error)
            state.loading && state.rows.isEmpty() -> BandState(BandKind.Info, "Loading", "Reading the items of ${state.countId}")
            else -> null
        },
    ) {
        Column(Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
            FocusCaption("${state.countId} · Your counts only")
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                FocusChip("By category", state.view == ItemsView.Category, { viewModel.setView(ItemsView.Category) }, Modifier.weight(1f))
                FocusChip("By item", state.view == ItemsView.Item, { viewModel.setView(ItemsView.Item) }, Modifier.weight(1f))
            }
            FocusSearchField(state.query, viewModel::setQuery, "Search item, name or barcode", camera = com.d365fo.mobileops.data.sync.CameraField.ITEM)
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                ItemsFilter.entries.forEach { f -> FocusChip(f.label, state.filter == f, { viewModel.setFilter(f) }) }
            }
            Text("Items you counted ${state.countedCount} of $total", style = FocusType.unitLine, color = FocusColors.ink)
        }
        val shown = state.shown
        LazyColumn(Modifier.weight(1f).fillMaxWidth()) {
            if (!state.loading && shown.isEmpty() && state.error == null) {
                item(key = "none") {
                    Text(
                        if (total == 0) "This count has no items." else "No item matches.",
                        style = FocusType.rowWord, color = FocusColors.muted, textAlign = TextAlign.Center,
                        modifier = Modifier.fillMaxWidth().padding(24.dp),
                    )
                }
            }
            if (state.view == ItemsView.Category) {
                val all = state.rows.groupBy { it.category }
                val groups = shown.groupBy { it.category }.toSortedMap(compareBy<String> { it == BinCountItemsViewModel.NO_CATEGORY }.thenBy { it.lowercase() })
                groups.forEach { (cat, list) ->
                    val inCat = all[cat].orEmpty()
                    val open = cat in state.open || state.query.isNotBlank()
                    item(key = "cat-$cat") {
                        CategoryHeader(cat, inCat.count { it.counted }, inCat.size, open) { viewModel.toggle(cat) }
                    }
                    if (open) items(list, key = { "c-$cat-" + it.itemId }) { r ->
                        ItemRow(r, showCategory = false, selected = state.selected == r.itemId) { viewModel.select(r.itemId) }
                    }
                }
            } else {
                items(shown, key = { "i-" + it.itemId }) { r ->
                    ItemRow(r, showCategory = true, selected = state.selected == r.itemId) { viewModel.select(r.itemId) }
                }
            }
        }
    }
}

@Composable
private fun CategoryHeader(name: String, done: Int, total: Int, open: Boolean, onClick: () -> Unit) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(10.dp),
        modifier = Modifier
            .fillMaxWidth()
            .background(FocusColors.page)
            .clickable(role = Role.Button, onClick = onClick)
            .heightIn(min = 56.dp)
            .padding(horizontal = 16.dp, vertical = 8.dp),
    ) {
        Icon(
            if (open) Icons.Default.KeyboardArrowDown else Icons.AutoMirrored.Filled.KeyboardArrowRight,
            contentDescription = if (open) "Collapse" else "Expand", tint = FocusColors.inkSoft, modifier = Modifier.size(24.dp),
        )
        Text(
            name + if (done == total && total > 0) " ✓" else "",
            style = FocusType.unitLine, color = FocusColors.ink, modifier = Modifier.weight(1f),
        )
        Column(horizontalAlignment = Alignment.End) {
            Text("$done of $total", style = FocusType.rowDetail, color = FocusColors.muted)
            Box(Modifier.padding(top = 4.dp).width(80.dp).height(4.dp).background(FocusColors.divider)) {
                Box(Modifier.fillMaxHeight().fillMaxWidth(if (total == 0) 0f else done.toFloat() / total).background(FocusColors.teal))
            }
        }
    }
}

@Composable
private fun ItemRow(r: CountItemRow, showCategory: Boolean, selected: Boolean, onClick: () -> Unit) {
    Column(Modifier.fillMaxWidth().background(if (selected) FocusColors.navyDim else FocusColors.surface)) {
        FocusListRow(
            title = r.itemId,
            titleIsCode = true,
            state = RowState.Plain,
            subtitle = listOfNotNull(
                r.name.takeIf { it.isNotBlank() },
                r.barcodes.firstOrNull(),
                r.category.takeIf { showCategory },
            ).joinToString(" · ").ifEmpty { null },
            tag = if (r.counted) r.total to TagKind.Ok else "Not counted" to TagKind.Neutral,
            onClick = onClick,
        )
        if (selected) ItemDetail(r)
    }
}

@Composable
private fun ItemDetail(r: CountItemRow) {
    Column(Modifier.fillMaxWidth().padding(start = 16.dp, end = 16.dp, bottom = 14.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
        DetailLine("Category", r.category)
        if (r.unit.isNotBlank()) DetailLine("Unit", r.unit)
        if (r.barcodes.isNotEmpty()) DetailLine("Barcodes", r.barcodes.joinToString("\n"), code = true)
        if (r.bins.isEmpty()) {
            Text(if (r.byLocation) "You have not counted it in any location." else "You have not counted it in any bin.", style = FocusType.rowDetail, color = FocusColors.muted)
        } else {
            Column(Modifier.fillMaxWidth().padding(top = 4.dp)) {
                Row(Modifier.fillMaxWidth().background(FocusColors.divider).padding(horizontal = 8.dp, vertical = 6.dp)) {
                    Text(if (r.byLocation) "Your location" else "Your bin", style = FocusType.unitLine, color = FocusColors.ink, modifier = Modifier.weight(1f))
                    Text("Counted", style = FocusType.unitLine, color = FocusColors.ink)
                }
                r.bins.forEach { (bin, q, u) ->
                    Row(Modifier.fillMaxWidth().padding(horizontal = 8.dp, vertical = 6.dp)) {
                        Text(bin, style = FocusType.rowDetail, color = FocusColors.ink, softWrap = r.byLocation, modifier = Modifier.weight(1f))
                        Text(qty(q) + if (u.isBlank()) "" else " $u", style = FocusType.rowDetail, color = FocusColors.ink)
                    }
                }
            }
        }
    }
}

@Composable
private fun DetailLine(label: String, value: String, code: Boolean = false) {
    Row(horizontalArrangement = Arrangement.spacedBy(14.dp)) {
        Text(label, style = FocusType.rowDetail, color = FocusColors.muted, modifier = Modifier.width(80.dp))
        Text(value, style = FocusType.rowDetail, color = FocusColors.ink, softWrap = !code, modifier = Modifier.weight(1f))
    }
}
