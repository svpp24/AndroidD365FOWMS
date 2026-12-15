package com.d365fo.mobileops.presentation.modules.cyclecounting

import com.d365fo.mobileops.presentation.common.focus.FocusDimens
import androidx.compose.material.icons.filled.Inventory2
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.heightIn
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.hilt.navigation.compose.hiltViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import com.d365fo.mobileops.data.local.dao.ItemDao
import com.d365fo.mobileops.data.repository.SkuSyncRepository
import com.d365fo.mobileops.util.Formatters
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import java.text.NumberFormat
import javax.inject.Inject

/** What the device holds of D365FO's item master - what counting offline looks items up in. */
data class ItemMasterCounts(val items: Int, val barcodes: Int, val syncedAt: Long?, val fullAt: Long? = null)

@HiltViewModel
class ItemMasterViewModel @Inject constructor(
    private val itemDao: ItemDao,
    private val skuSync: SkuSyncRepository,
) : ViewModel() {
    private val _counts = MutableStateFlow<ItemMasterCounts?>(null)
    val counts = _counts.asStateFlow()

    /** The running item sync - manual or nightly - for the sync animation; null when idle. */
    val progress = skuSync.progress

    init { reload() }

    /** Counts again - after a manual sync finishes. */
    fun reload() {
        viewModelScope.launch {
            _counts.value = ItemMasterCounts(
                items = runCatching { itemDao.itemCount() }.getOrDefault(0),
                barcodes = runCatching { itemDao.barcodeCount() }.getOrDefault(0),
                syncedAt = skuSync.lastSummary()?.finishedAt,
                fullAt = skuSync.lastFullAt(),
            )
        }
    }
}

/**
 * The card's quieter second action: a navy text link, then the app's own confirmation (as Sign
 * out). A full re-sync is heavy - every item, barcode and variant again - so it is asked for.
 */
@Composable
private fun FullResyncAction(onFullSync: () -> Unit, enabled: Boolean) {
    var confirm by androidx.compose.runtime.remember { androidx.compose.runtime.mutableStateOf(false) }
    Text(
        "Full re-sync",
        style = com.d365fo.mobileops.presentation.common.theme.FocusType.rowDetail.copy(fontWeight = FontWeight.Bold),
        color = if (enabled) com.d365fo.mobileops.presentation.common.theme.FocusColors.navy
        else com.d365fo.mobileops.presentation.common.theme.FocusColors.iconMuted,
        modifier = Modifier
            .padding(top = 4.dp)
            .heightIn(min = 48.dp)
            .clickable(enabled = enabled, role = androidx.compose.ui.semantics.Role.Button) { confirm = true }
            .padding(vertical = 12.dp),
    )
    if (confirm) {
        com.d365fo.mobileops.presentation.common.components.AlertDialog(
            onDismissRequest = { confirm = false },
            title = { Text("Full re-sync?") },
            text = { Text("The whole item list again. Use Wi-Fi.") },
            confirmButton = {
                com.d365fo.mobileops.presentation.common.components.DialogButtonRow(
                    dismiss = {
                        com.d365fo.mobileops.presentation.common.components.CancelOutlinedButton(
                            onClick = { confirm = false },
                            modifier = Modifier.weight(1f).heightIn(min = 48.dp),
                        ) { Text("Cancel") }
                    },
                    confirm = {
                        com.d365fo.mobileops.presentation.common.focus.FocusButton(
                            "Re-sync all",
                            onClick = { confirm = false; onFullSync() },
                            primary = true,
                            modifier = Modifier.weight(1f),
                        )
                    },
                )
            },
        )
    }
}

/**
 * Settings > My warehouse and sign-in > Offline use: the item data on the device as a row - what
 * the last sync brought, or "Syncing… n of N" while it runs - with a refresh button and the
 * Full re-sync action (user, 15 Nov 2026).
 */
@Composable
fun ItemDataRow(
    syncing: Boolean,
    onSync: () -> Unit,
    onFullSync: () -> Unit,
    viewModel: ItemMasterViewModel = hiltViewModel(),
) {
    val progress by viewModel.progress.collectAsStateWithLifecycle()
    val busy = syncing || progress != null
    androidx.compose.runtime.LaunchedEffect(busy) { if (!busy) viewModel.reload() }
    val counts by viewModel.counts.collectAsStateWithLifecycle()
    val n = NumberFormat.getIntegerInstance()
    val c = counts
    val p = progress
    val subtitle = when {
        busy && p != null && p.total > 0 -> "Syncing… ${n.format(p.done)} of ${n.format(p.total)}"
        busy -> "Syncing…"
        c == null || c.items == 0 -> "Not on this device - sync now."
        else -> "${n.format(c.items)} items · ${n.format(c.barcodes)} barcodes" +
            (c.syncedAt?.let { " · " + Formatters.clockTime(it) } ?: "")
    }
    com.d365fo.mobileops.presentation.common.focus.FocusListRow(
        title = "Item data",
        icon = androidx.compose.material.icons.Icons.Filled.Inventory2,
        state = if (c != null && c.items == 0 && !busy) com.d365fo.mobileops.presentation.common.focus.RowState.Warn else com.d365fo.mobileops.presentation.common.focus.RowState.Plain,
        subtitle = subtitle,
        trailing = {
            androidx.compose.material3.IconButton(onClick = onSync, enabled = !busy) {
                androidx.compose.material3.Icon(
                    androidx.compose.material.icons.Icons.Filled.Refresh,
                    contentDescription = "Sync item data now",
                    tint = if (busy) com.d365fo.mobileops.presentation.common.theme.FocusColors.iconMuted else com.d365fo.mobileops.presentation.common.theme.FocusColors.navy,
                )
            }
        },
    )
    androidx.compose.foundation.layout.Box(Modifier.padding(horizontal = FocusDimens.side)) {
        FullResyncAction(onFullSync, enabled = !busy)
    }
}
