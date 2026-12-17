package com.d365fo.mobileops.presentation.common.focus

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.text.BasicTextField
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.text.input.TextFieldLineLimits
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Clear
import androidx.compose.material.icons.filled.Search
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.focus.onFocusChanged
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.platform.LocalFocusManager
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.unit.dp
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import com.d365fo.mobileops.data.sync.CameraField
import com.d365fo.mobileops.presentation.common.scan.CameraScannerSheet
import com.d365fo.mobileops.presentation.common.scan.TypeOrCameraSheet
import com.d365fo.mobileops.presentation.common.scan.rememberUseCamera
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusShapes
import com.d365fo.mobileops.presentation.common.theme.FocusType

/**
 * A list's search box in the Focus look (user, 13 Nov), the scan pill's shape: grey pill at rest,
 * white with the orange typing border while typing, a navy search glyph, a clear button once
 * something is typed. Filters as you type; Done just closes the keyboard.
 *
 * [camera]: a barcode or number search. With Settings › Camera › Use the camera on, a tap asks Type
 * it or Use camera, and a camera read becomes the search text.
 */
@Composable
fun FocusSearchField(
    value: String,
    onValueChange: (String) -> Unit,
    placeholder: String,
    modifier: Modifier = Modifier,
    camera: CameraField? = null,
) {
    var focused by remember { mutableStateOf(false) }
    val asks = camera != null && rememberUseCamera()
    var choosing by remember { mutableStateOf(false) }
    var scanning by remember { mutableStateOf(false) }
    val typeFocus = remember { FocusRequester() }
    if (choosing) TypeOrCameraSheet(
        title = placeholder,
        onType = { choosing = false; runCatching { typeFocus.requestFocus() } },
        onCamera = { choosing = false; scanning = true },
        onDismiss = { choosing = false },
    )
    if (scanning && camera != null) CameraScannerSheet(
        onDecoded = { scanning = false; onValueChange(it) },
        onDismiss = { scanning = false },
        task = placeholder,
        field = camera,
    )
    val focusManager = LocalFocusManager.current
    // The state-based field (Compose 1.13 deprecated the value-based one); callers still pass a
    // value - the list filters from their ViewModel.
    val state = com.d365fo.mobileops.presentation.common.components.rememberSyncedTextFieldState(value, onValueChange)
    val shell = if (focused) {
        Modifier.clip(FocusShapes.pill).background(FocusColors.surface).border(3.dp, FocusColors.actionTint, FocusShapes.pill)
    } else {
        Modifier.clip(FocusShapes.pill).background(FocusColors.surface).bottomEdge(FocusColors.iconMuted, 1.dp)
    }
    Row(
        verticalAlignment = Alignment.CenterVertically,
        horizontalArrangement = Arrangement.spacedBy(12.dp),
        modifier = modifier
            .fillMaxWidth()
            .heightIn(min = 56.dp)
            .then(shell)
            .padding(start = 16.dp, end = 4.dp),
    ) {
        Icon(Icons.Filled.Search, contentDescription = null, tint = FocusColors.navy, modifier = Modifier.size(24.dp))
        Box(Modifier.weight(1f).padding(vertical = 12.dp)) {
            if (state.text.isEmpty()) Text(placeholder, style = FocusType.pill, color = FocusColors.muted)
            BasicTextField(
                state = state,
                lineLimits = TextFieldLineLimits.SingleLine,
                textStyle = FocusType.pill.copy(color = FocusColors.ink),
                cursorBrush = SolidColor(FocusColors.actionTint),
                keyboardOptions = KeyboardOptions(imeAction = ImeAction.Done),
                onKeyboardAction = { focusManager.clearFocus() },
                modifier = Modifier.fillMaxWidth().focusRequester(typeFocus).onFocusChanged { focused = it.isFocused },
            )
            // Camera on: the tap asks first instead of opening the keyboard.
            if (asks && !focused) Box(
                Modifier.matchParentSize().clickable(interactionSource = remember { MutableInteractionSource() }, indication = null) { choosing = true },
            )
        }
        if (state.text.isNotEmpty()) {
            IconButton(onClick = { onValueChange("") }, modifier = Modifier.heightIn(min = 48.dp)) {
                Icon(Icons.Filled.Clear, contentDescription = "Clear search", tint = FocusColors.muted)
            }
        }
    }
}
