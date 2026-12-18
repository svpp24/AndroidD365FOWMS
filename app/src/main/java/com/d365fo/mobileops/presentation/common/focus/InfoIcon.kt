package com.d365fo.mobileops.presentation.common.focus

import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.outlined.Info
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import com.d365fo.mobileops.presentation.common.components.AlertDialog
import com.d365fo.mobileops.presentation.common.components.ConfirmButton
import com.d365fo.mobileops.presentation.common.theme.FocusColors

/**
 * A small circled "i" placed right after a heading or label (user, 18 Dec 2026: "remove unnecessary
 * explanation. necessary explanations has to be come message on a info icon"). The screen shows
 * only the heading; a tap opens a Carbon dialog with [text] (wrapped, never cut short) and an OK.
 * 48dp touch target, the icon itself 20dp in the scheme's link colour.
 */
@Composable
fun InfoIcon(text: String, title: String? = null, modifier: Modifier = Modifier) {
    var open by rememberSaveable { mutableStateOf(false) }
    IconButton(onClick = { open = true }, modifier = modifier.size(48.dp)) {
        Icon(Icons.Outlined.Info, contentDescription = "More information", tint = FocusColors.link, modifier = Modifier.size(20.dp))
    }
    if (open) {
        AlertDialog(
            onDismissRequest = { open = false },
            title = title?.let { { Text(it) } },
            text = { Box(Modifier.verticalScroll(rememberScrollState())) { Text(text) } },
            confirmButton = { ConfirmButton(onClick = { open = false }, modifier = Modifier.fillMaxWidth()) { Text("OK") } },
        )
    }
}

/** An upper-case caption ([FocusCaption]) with an [InfoIcon] right after it. */
@Composable
fun InfoCaption(text: String, info: String, modifier: Modifier = Modifier, title: String? = null) {
    androidx.compose.foundation.layout.Row(modifier, verticalAlignment = androidx.compose.ui.Alignment.CenterVertically) {
        FocusCaption(text, modifier = Modifier.weight(1f, fill = false))
        InfoIcon(info, title = title ?: text)
    }
}
