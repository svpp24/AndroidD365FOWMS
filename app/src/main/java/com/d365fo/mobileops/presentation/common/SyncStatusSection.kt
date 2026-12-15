package com.d365fo.mobileops.presentation.common

import com.d365fo.mobileops.presentation.common.focus.FocusDimens
import androidx.compose.foundation.Canvas
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableLongStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.geometry.Offset
import androidx.compose.ui.geometry.Size
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.hilt.navigation.compose.hiltViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import com.d365fo.mobileops.data.repository.ManualSync
import com.d365fo.mobileops.data.sync.HandheldSyncPlan
import com.d365fo.mobileops.data.sync.HandheldSyncTimes
import com.d365fo.mobileops.data.sync.KindRow
import com.d365fo.mobileops.data.sync.MasterSyncState
import com.d365fo.mobileops.data.sync.SyncKind
import com.d365fo.mobileops.data.sync.SyncKindLog
import com.d365fo.mobileops.data.sync.SyncScheduler
import com.d365fo.mobileops.presentation.common.focus.topEdge
import com.d365fo.mobileops.presentation.common.components.LineIcons
import com.d365fo.mobileops.presentation.common.focus.FocusButton
import com.d365fo.mobileops.presentation.common.focus.FocusCaption
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusType
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId
import java.time.format.DateTimeFormatter
import java.util.Locale
import javax.inject.Inject

/** What the Sync screen shows - read when it opens and after each sync. */
data class SyncStatus(
    /** The kinds of data this device keeps (only those the worker's menus use), in order. */
    val rows: List<KindRow> = emptyList(),
    val loaded: Boolean = false,
)

/**
 * Settings > Sync (user, 3 Dec 2026): one row per kind of data the worker's menus use, with its last
 * and next sync; a row opens its own times and Sync / Full sync.
 */
@HiltViewModel
class SyncStatusViewModel @Inject constructor(
    private val times: HandheldSyncTimes,
    private val scheduler: SyncScheduler,
    log: SyncKindLog,
    plan: HandheldSyncPlan,
) : ViewModel() {
    private val _status = MutableStateFlow(SyncStatus())
    val status: StateFlow<SyncStatus> = _status.asStateFlow()
    val mastersSync: StateFlow<MasterSyncState> =
        scheduler.mastersSync.stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), MasterSyncState.Idle)
    val dataSyncing: StateFlow<Set<SyncKind>> =
        scheduler.dataSyncing.stateIn(viewModelScope, SharingStarted.WhileSubscribed(5_000), emptySet())

    init {
        viewModelScope.launch { log.changed.collect { refresh() } }
        viewModelScope.launch { plan.plan.collect { refresh() } }
    }

    fun refresh() {
        viewModelScope.launch { _status.update { SyncStatus(rows = runCatching { times.rows() }.getOrDefault(it.rows), loaded = true) } }
    }

    /** Sync changes / Full sync: items, and every other kind this device keeps. */
    fun syncNow(full: Boolean) {
        if (_status.value.rows.any { it.kind == SyncKind.ITEMS }) scheduler.syncMastersNow(if (full) ManualSync.FULL else ManualSync.CHANGES)
        if (_status.value.rows.any { it.kind != SyncKind.ITEMS }) scheduler.syncDataNow()
    }

    /** A row's own Sync / Full sync. */
    fun syncKind(kind: SyncKind, full: Boolean) {
        if (kind == SyncKind.ITEMS) scheduler.syncMastersNow(if (full) ManualSync.FULL else ManualSync.CHANGES)
        else scheduler.syncDataNow(kind)
    }

    companion object {
        /** "13:05" today, "15 Nov 13:05" another day. */
        fun whenText(ms: Long): String {
            val t = Instant.ofEpochMilli(ms).atZone(ZoneId.systemDefault())
            return if (t.toLocalDate() == LocalDate.now()) t.format(DateTimeFormatter.ofPattern("HH:mm"))
            else t.format(DateTimeFormatter.ofPattern("d MMM HH:mm", Locale.ENGLISH))
        }

        /** "3 Dec 10:30" - the sheet's full date and time. */
        fun dateTimeText(ms: Long): String =
            Instant.ofEpochMilli(ms).atZone(ZoneId.systemDefault()).format(DateTimeFormatter.ofPattern("d MMM HH:mm", Locale.ENGLISH))

        /** "1h 06m", "12m" - the time left on the ring. */
        fun leftText(ms: Long): String {
            val minutes = ((ms + 59_999) / 60_000).coerceAtLeast(1)
            return if (minutes >= 60) "${minutes / 60}h %02dm".format(minutes % 60) else "${minutes}m"
        }

        /** "every 15 min", "every 2 h", "every 6 h", "when asked". */
        fun everyText(minutes: Int): String = when {
            minutes <= 0 -> "when asked"
            minutes % 60 == 0 && minutes >= 60 -> if (minutes == 60) "every hour" else "every ${minutes / 60} h"
            else -> "every $minutes min"
        }

        fun countText(row: KindRow): String? {
            val n = row.rows ?: return null
            val noun = when (row.kind) {
                SyncKind.ITEMS -> "items"
                SyncKind.COUNTS -> if (n == 1) "count" else "counts"
                SyncKind.VENDORS -> if (n == 1) "vendor" else "vendors"
                SyncKind.PURCHASE_ORDERS -> if (n == 1) "order" else "orders"
                SyncKind.TRANSFERS -> if (n == 1) "order" else "orders"
            }
            return "%,d $noun".format(n)
        }
    }
}

private fun iconOf(kind: SyncKind): ImageVector = when (kind) {
    SyncKind.ITEMS -> LineIcons.Serial
    SyncKind.COUNTS -> LineIcons.Count
    SyncKind.VENDORS -> LineIcons.Store
    SyncKind.PURCHASE_ORDERS -> LineIcons.Receive
    SyncKind.TRANSFERS -> LineIcons.Ship
}

/**
 * Settings > Sync, approved mock v4 (user, 3 Dec 2026): a ring to the next sync due, one row per
 * kind of data the worker's menus use with its last and next time, and Sync changes / Full sync.
 * While syncing the ring counts the kinds done and the row being synced is tagged.
 */
@OptIn(androidx.compose.material3.ExperimentalMaterial3Api::class)
@Composable
internal fun SyncStatusSection(viewModel: SyncStatusViewModel = hiltViewModel()) {
    val status by viewModel.status.collectAsStateWithLifecycle()
    val masters by viewModel.mastersSync.collectAsStateWithLifecycle()
    val dataSyncing by viewModel.dataSyncing.collectAsStateWithLifecycle()
    val syncStatus = com.d365fo.mobileops.presentation.common.components.LocalSyncStatus.current
    val online = syncStatus?.fullyOnline != false
    val syncing: Set<SyncKind> = dataSyncing + if (masters is MasterSyncState.Running) setOf(SyncKind.ITEMS) else emptySet()
    val rows = status.rows
    val running = rows.any { it.kind in syncing }
    val waiting = syncStatus?.pendingCount ?: 0
    val refused = syncStatus?.failedCount ?: 0
    LaunchedEffect(running) { viewModel.refresh() }
    var now by remember { mutableLongStateOf(System.currentTimeMillis()) }
    LaunchedEffect(Unit) {
        while (true) {
            delay(30_000)
            now = System.currentTimeMillis()
        }
    }
    var open by remember { mutableStateOf<SyncKind?>(null) }
    // How many of the kinds asked for are done: the ring while syncing.
    var batch by remember { mutableStateOf(emptySet<SyncKind>()) }
    LaunchedEffect(syncing) { batch = if (syncing.isEmpty()) emptySet() else batch + syncing }

    Column(Modifier.fillMaxWidth()) {
        Row(
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.spacedBy(16.dp),
            modifier = Modifier
                .fillMaxWidth()
                .padding(horizontal = 16.dp, vertical = 12.dp)
                .background(FocusColors.surface, RoundedCornerShape(0.dp))
                .border(1.dp, FocusColors.divider, RoundedCornerShape(0.dp))
                .padding(14.dp),
        ) {
            val soonest = rows.mapNotNull { r -> r.nextAt?.let { r to it } }.minByOrNull { it.second }
            when {
                running -> {
                    val total = batch.size.coerceAtLeast(1)
                    val done = (batch - syncing).size
                    RingBox {
                        Ring(done.toFloat() / total, FocusColors.teal)
                        RingText("$done of $total", "syncing", FocusColors.navy)
                    }
                }
                !online -> RingBox {
                    Ring(0f)
                    RingText("Offline", null, FocusColors.muted)
                }
                soonest == null -> RingBox {
                    Ring(0f)
                    RingText(if (rows.all { it.lastAt == null }) "Not yet" else "On ask", null, FocusColors.muted)
                }
                else -> {
                    val (row, due) = soonest
                    val from = row.lastAt ?: now
                    val fraction = if (due > from) ((now - from).toFloat() / (due - from)).coerceIn(0f, 1f) else 1f
                    RingBox {
                        Ring(fraction)
                        if (due > now) RingText(SyncStatusViewModel.leftText(due - now), "to next", FocusColors.ink)
                        else RingText("Due", "when online", FocusColors.ink)
                    }
                }
            }
            Column(Modifier.weight(1f)) {
                when {
                    running -> {
                        Text("Syncing", style = FocusType.rowTitle, color = FocusColors.navy)
                        Detail(rows.filter { it.kind in syncing }.joinToString(", ") { it.kind.title } + "…")
                    }
                    !online -> {
                        Text("Waiting for connection", style = FocusType.rowTitle, color = FocusColors.ink)
                        Detail("Sync needs a connection.")
                    }
                    else -> {
                        val allGood = refused == 0 && waiting == 0 && rows.all { it.ok }
                        Text(if (allGood) "All synced" else "Synced", style = FocusType.rowTitle, color = FocusColors.ink)
                        when {
                            refused > 0 -> Detail("$refused refused - see Activity", FocusColors.badText)
                            waiting > 0 -> Detail("except $waiting ${if (waiting == 1) "posting" else "postings"} waiting", FocusColors.warnText)
                        }
                        Detail(
                            listOfNotNull(
                                rows.mapNotNull { it.lastAt }.maxOrNull()?.let { "Last " + SyncStatusViewModel.whenText(it) }
                                    ?: if (status.loaded) "Not synced yet" else null,
                                rows.firstOrNull { it.kind == SyncKind.ITEMS }?.nextFullAt?.let { "Full sync " + SyncStatusViewModel.whenText(it) },
                            ).joinToString("\n"),
                            top = 6.dp,
                        )
                    }
                }
            }
        }

        if (masters is MasterSyncState.Failed) {
            com.d365fo.mobileops.presentation.common.focus.ResultBand(
                com.d365fo.mobileops.presentation.common.focus.BandState(
                    com.d365fo.mobileops.presentation.common.focus.BandKind.Bad, "Item data not synced", (masters as MasterSyncState.Failed).reason,
                ),
            )
        }

        SyncCaption("On this device")
        rows.forEach { row ->
            KindRowView(row, syncing = row.kind in syncing, onClick = { open = row.kind })
        }

        Row(
            horizontalArrangement = Arrangement.spacedBy(12.dp),
            modifier = Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 16.dp),
        ) {
            FocusButton("Sync changes", onClick = { viewModel.syncNow(full = false) }, enabled = online && !running && rows.isNotEmpty(), modifier = Modifier.weight(1f))
            FocusButton("Full sync", onClick = { viewModel.syncNow(full = true) }, primary = true, enabled = online && !running && rows.isNotEmpty(), modifier = Modifier.weight(1f))
        }
    }

    open?.let { kind ->
        val row = rows.firstOrNull { it.kind == kind }
        if (row == null) {
            open = null
            return@let
        }
        androidx.compose.material3.ModalBottomSheet(
            onDismissRequest = { open = null },
            containerColor = FocusColors.surface,
            shape = androidx.compose.ui.graphics.RectangleShape,
            dragHandle = null,
            modifier = Modifier.topEdge(FocusColors.teal, 3.dp),
        ) {
            KindSheet(
                row = row,
                busy = row.kind in syncing,
                online = online,
                onSync = { full -> viewModel.syncKind(kind, full); open = null },
            )
        }
    }
}

@Composable
private fun KindSheet(row: KindRow, busy: Boolean, online: Boolean, onSync: (Boolean) -> Unit) {
    val s = row.setting
    Column(Modifier.fillMaxWidth().padding(horizontal = FocusDimens.side, vertical = 18.dp)) {
        Text(row.kind.title, style = FocusType.rowTitle.copy(fontSize = 20.sp), color = FocusColors.ink)
        SyncStatusViewModel.countText(row)?.let { Detail(it) }
        Column(Modifier.padding(top = 14.dp, bottom = 16.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
            SheetLine("Last sync", row.lastAt?.let(SyncStatusViewModel::dateTimeText) ?: "Not yet")
            SheetLine("Next sync", row.nextAt?.let(SyncStatusViewModel::dateTimeText) ?: "When asked")
            if (row.kind.hasFull) {
                SheetLine("Last full sync", row.lastFullAt?.let(SyncStatusViewModel::dateTimeText) ?: "Not yet")
                SheetLine(
                    "Next full sync",
                    row.nextFullAt?.let { SyncStatusViewModel.dateTimeText(it) + if (s.fullWifiCharging) ", Wi-Fi + charging" else "" } ?: "When asked",
                )
            }
            if (!row.ok && row.error != null) SheetLine("Last try", row.error, FocusColors.badText)
        }
        Row(horizontalArrangement = Arrangement.spacedBy(12.dp), modifier = Modifier.fillMaxWidth()) {
            FocusButton("Sync", onClick = { onSync(false) }, enabled = online && !busy, modifier = Modifier.weight(1f))
            if (row.kind.hasFull) FocusButton("Full sync", onClick = { onSync(true) }, primary = true, enabled = online && !busy, modifier = Modifier.weight(1f))
        }
    }
}

@Composable
private fun SheetLine(label: String, value: String, color: androidx.compose.ui.graphics.Color = FocusColors.ink) {
    Row(horizontalArrangement = Arrangement.spacedBy(14.dp), modifier = Modifier.fillMaxWidth()) {
        Text(label, style = FocusType.rowDetail, color = FocusColors.muted, modifier = Modifier.width(120.dp))
        Text(value, style = FocusType.rowDetail, color = color, modifier = Modifier.weight(1f))
    }
}

@Composable
private fun KindRowView(row: KindRow, syncing: Boolean, onClick: () -> Unit) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(12.dp),
        modifier = Modifier
            .fillMaxWidth()
            .background(FocusColors.surface)
            .clickable(onClick = onClick)
            .padding(horizontal = FocusDimens.side, vertical = 10.dp),
    ) {
        Icon(iconOf(row.kind), contentDescription = null, tint = FocusColors.navy, modifier = Modifier.size(20.dp))
        Column(Modifier.weight(1f)) {
            Text(row.kind.title, style = FocusType.rowTitle, color = FocusColors.ink)
            Text(
                listOfNotNull(SyncStatusViewModel.countText(row), SyncStatusViewModel.everyText(row.setting.minutes)).joinToString(" · "),
                style = FocusType.rowDetail, color = FocusColors.muted,
            )
            if (!row.ok && row.error != null && !syncing) Text(row.error, style = FocusType.rowDetail, color = FocusColors.badText)
        }
        if (syncing) {
            Text(
                "Syncing",
                style = FocusType.pill,
                color = FocusColors.warnText,
                modifier = Modifier.background(FocusColors.warnBg, RoundedCornerShape(0.dp)).padding(horizontal = 8.dp, vertical = 2.dp),
            )
        } else {
            Column(horizontalAlignment = Alignment.End) {
                Text(row.lastAt?.let(SyncStatusViewModel::whenText) ?: "Not yet", style = FocusType.rowDetail, color = FocusColors.ink)
                row.nextAt?.let { Text("next " + SyncStatusViewModel.whenText(it), style = FocusType.rowDetail, color = FocusColors.muted) }
            }
        }
        Icon(
            Icons.AutoMirrored.Filled.KeyboardArrowRight,
            contentDescription = null, tint = FocusColors.muted, modifier = Modifier.size(20.dp),
        )
    }
    HorizontalDivider(color = FocusColors.divider)
}

@Composable
private fun RingBox(content: @Composable () -> Unit) {
    Box(Modifier.size(92.dp), contentAlignment = Alignment.Center) { content() }
}

/** The 2-hour ring: track, and the part of the period gone by. */
@Composable
private fun Ring(fraction: Float, fill: androidx.compose.ui.graphics.Color = FocusColors.navy) {
    val track = FocusColors.navyDim
    Canvas(Modifier.size(92.dp)) {
        val w = 8.dp.toPx()
        val inset = w / 2
        val arcSize = Size(size.width - w, size.height - w)
        drawArc(track, 0f, 360f, false, Offset(inset, inset), arcSize, style = Stroke(w))
        if (fraction > 0f) drawArc(fill, -90f, 360f * fraction, false, Offset(inset, inset), arcSize, style = Stroke(w, cap = StrokeCap.Round))
    }
}

@Composable
private fun RingText(main: String, sub: String?, color: androidx.compose.ui.graphics.Color) {
    Column(horizontalAlignment = Alignment.CenterHorizontally) {
        Text(main, style = FocusType.rowTitle.copy(fontSize = 15.sp), color = color, textAlign = TextAlign.Center)
        if (sub != null) Text(sub, style = FocusType.rowDetail.copy(fontSize = 11.sp), color = FocusColors.muted, textAlign = TextAlign.Center)
    }
}

@Composable
private fun Detail(text: String, color: androidx.compose.ui.graphics.Color = FocusColors.muted, top: androidx.compose.ui.unit.Dp = 2.dp) {
    if (text.isNotBlank()) Text(text, style = FocusType.rowDetail, color = color, modifier = Modifier.padding(top = top))
}

@Composable
private fun SyncCaption(text: String) {
    FocusCaption(text, modifier = Modifier.padding(start = FocusDimens.side, end = FocusDimens.side, top = 14.dp, bottom = 6.dp))
    HorizontalDivider(color = FocusColors.divider)
}
