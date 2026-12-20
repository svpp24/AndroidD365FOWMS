package com.d365fo.mobileops.presentation.modules.cyclecounting

import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.verticalScroll
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Inventory2
import androidx.compose.material.icons.filled.Replay
import androidx.compose.material.icons.filled.Search
import androidx.compose.material.icons.filled.VisibilityOff
import androidx.compose.material.icons.filled.ReportProblem
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.KeyboardArrowRight
import androidx.compose.material.icons.filled.Autorenew
import androidx.compose.material.icons.filled.GridView
import androidx.compose.material.icons.filled.Insights
import androidx.compose.material.icons.filled.Storefront
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.hilt.navigation.compose.hiltViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import kotlinx.coroutines.launch
import androidx.lifecycle.viewModelScope
import com.d365fo.mobileops.presentation.common.components.AppTopBar
import com.d365fo.mobileops.presentation.common.theme.WarehouseDimens
import com.d365fo.mobileops.presentation.common.theme.WarehouseStatusColors

/** Inventory count: Counts and Recount - the bin counts made in the portal (1 Dec 2026). */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun CountingHubScreen(
    onBack: () -> Unit,
    /** Bin counts made in the portal: false = Counts, true = Recount (plan phase 4, 1 Dec 2026). */
    onBinCounts: (recount: Boolean) -> Unit = {},
    onAlreadyCounted: () -> Unit = {},
) {

    // The Count menu in the Focus design (brief section 9): one row per kind of count, its name only
    // (user, 13 Nov: no description under each).
    com.d365fo.mobileops.presentation.common.focus.FocusScreen(title = "Count", onBack = onBack) {
        androidx.compose.foundation.layout.Column(
            Modifier.weight(1f).verticalScroll(androidx.compose.foundation.rememberScrollState()),
        ) {
            // Counts released in the portal, and the bins the supervisor sent back (plan phase 4).
            // The old Hazard, Wall to wall and Blind menus (D365FO control center) are gone (1 Dec 2026):
            // every count is made in the portal - a hazard count by the outside system's API.
            com.d365fo.mobileops.presentation.common.focus.FocusListRow(
                title = "Counts",
                icon = Icons.Default.Inventory2, chevron = true,
                onClick = { onBinCounts(false) },
            )
            com.d365fo.mobileops.presentation.common.focus.FocusListRow(
                title = "Recount",
                icon = Icons.Default.Replay, chevron = true,
                onClick = { onBinCounts(true) },
            )
            com.d365fo.mobileops.presentation.common.focus.FocusListRow(
                title = "Already counted?",
                icon = Icons.Default.Search, chevron = true,
                onClick = onAlreadyCounted,
            )
        }
    }
}

