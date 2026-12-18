package com.d365fo.mobileops.presentation.common.scan

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CameraAlt
import androidx.compose.material.icons.filled.Keyboard
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Text
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.RectangleShape
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.platform.LocalInspectionMode
import androidx.compose.ui.unit.dp
import com.d365fo.mobileops.data.sync.CameraField
import com.d365fo.mobileops.data.sync.CameraScanSettings
import com.d365fo.mobileops.presentation.common.focus.FocusButton
import com.d365fo.mobileops.presentation.common.focus.topEdge
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusType

/** This handheld's camera-scan settings, or null in previews and tests without Hilt. */
@Composable
fun rememberCameraScanSettings(): CameraScanSettings? {
    val context = LocalContext.current
    val preview = LocalInspectionMode.current
    return remember(context, preview) {
        if (preview) null else runCatching {
            dagger.hilt.android.EntryPointAccessors.fromApplication(context.applicationContext, CameraScanEntryPoint::class.java).cameraScanSettings()
        }.getOrNull()
    }
}

/**
 * Settings › Camera › Use the camera (user, 7 Dec 2026, default off): on, tapping a scan field asks
 * Type it or Use camera - the only way to the camera, no screen has a camera button; off, a tap
 * opens the keyboard. Setup and licence QR codes use the camera either way.
 */
@Composable
fun rememberUseCamera(): Boolean {
    val settings = rememberCameraScanSettings() ?: return false
    val s by settings.current.collectAsState()
    return s.use
}

/** What a scan field's label asks for, for Confirm camera scans: an item barcode, or anything else. */
fun cameraFieldFor(label: String): CameraField =
    if (label.contains("item", ignoreCase = true) || label.contains("barcode", ignoreCase = true)) CameraField.ITEM else CameraField.OTHER

/** The popup a tapped scan field shows with the camera on (mock docs/mocks/scan-field-type-or-camera.html). */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun TypeOrCameraSheet(title: String, onType: () -> Unit, onCamera: () -> Unit, onDismiss: () -> Unit) {
    ModalBottomSheet(
        onDismissRequest = onDismiss,
        sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true),
        containerColor = FocusColors.surface,
        shape = RectangleShape,
        dragHandle = null,
        modifier = Modifier.topEdge(FocusColors.teal, 3.dp),
    ) {
        Column(Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 18.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Text(title, style = FocusType.rowTitle, color = FocusColors.ink, modifier = Modifier.weight(1f, fill = false))
                com.d365fo.mobileops.presentation.common.focus.InfoIcon("The handheld's scanner works here too.", title = title)
            }
            Choice(Icons.Filled.Keyboard, "Type it", "Keyboard", onType)
            Choice(Icons.Filled.CameraAlt, "Use camera", "Point the camera at the barcode", onCamera)
            FocusButton("Cancel", onClick = onDismiss, modifier = Modifier.fillMaxWidth())
        }
    }
}

@Composable
private fun Choice(icon: ImageVector, title: String, detail: String, onClick: () -> Unit) {
    Row(
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(14.dp),
        modifier = Modifier
            .fillMaxWidth()
            .heightIn(min = 64.dp)
            .border(1.dp, FocusColors.divider)
            .clickable(onClick = onClick)
            .padding(14.dp),
    ) {
        Box(Modifier.size(40.dp).background(FocusColors.navyDim), contentAlignment = Alignment.Center) {
            Icon(icon, contentDescription = null, tint = FocusColors.navy, modifier = Modifier.size(24.dp))
        }
        Column(Modifier.weight(1f)) {
            Text(title, style = FocusType.rowTitle, color = FocusColors.ink)
            Text(detail, style = FocusType.rowDetail, color = FocusColors.muted)
        }
    }
}
