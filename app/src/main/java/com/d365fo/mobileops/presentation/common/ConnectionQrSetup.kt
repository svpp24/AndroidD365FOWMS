package com.d365fo.mobileops.presentation.common

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxWidth
import com.d365fo.mobileops.presentation.common.components.AlertDialog
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.hilt.navigation.compose.hiltViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import com.d365fo.mobileops.data.security.ConnectionSettings
import com.d365fo.mobileops.data.security.DeviceSetup
import com.d365fo.mobileops.data.security.DeviceSetupQr
import com.d365fo.mobileops.presentation.common.scan.CameraScannerSheet
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import javax.inject.Inject

sealed interface ConnectionQrState {
    data object Idle : ConnectionQrState
    data object Scanning : ConnectionQrState
    data object Applying : ConnectionQrState
    data class Done(val message: String) : ConnectionQrState
    data class Failed(val message: String) : ConnectionQrState
    /** The code points somewhere new, and work on this device hasn't reached D365FO yet. */
    data class UnsentDeviceSetup(val description: String, val raw: String) : ConnectionQrState
}

/**
 * Applies a scanned device setup code (see [DeviceSetupQr] and [DeviceSetup]): the device
 * registers its own key with the customer's middleware, saves the connection (wiping local data
 * when it points the device somewhere new - order and item data from two environments must never
 * mix) and proves it with a middleware session. The device never talks to D365FO directly.
 */
@HiltViewModel
class ConnectionQrViewModel @Inject constructor(
    private val connectionSettings: ConnectionSettings,
    private val unsentWork: com.d365fo.mobileops.data.sync.UnsentWork,
    private val deviceSetup: DeviceSetup,
) : ViewModel() {

    private val _state = MutableStateFlow<ConnectionQrState>(ConnectionQrState.Idle)
    val state: StateFlow<ConnectionQrState> = _state.asStateFlow()

    fun startScan() {
        _state.value = ConnectionQrState.Scanning
    }

    fun dismiss() {
        _state.value = ConnectionQrState.Idle
    }

    fun onScanned(raw: String) {
        if (!DeviceSetupQr.isDeviceSetupQr(raw)) {
            _state.value = ConnectionQrState.Failed("Not a device setup code.")
            return
        }
        setUpDevice(raw, discardConfirmed = false)
    }

    /** The worker chose to delete the unsent work and set the device up with the new code anyway. */
    fun deleteUnsentAndSetUp(raw: String) = setUpDevice(raw, discardConfirmed = true)

    private fun setUpDevice(raw: String, discardConfirmed: Boolean) {
        _state.value = ConnectionQrState.Applying
        viewModelScope.launch {
            val read = DeviceSetupQr.read(raw)
            if (read is DeviceSetupQr.Result.Invalid) {
                _state.value = ConnectionQrState.Failed(read.reason)
                return@launch
            }
            read as DeviceSetupQr.Result.Ready
            if (!discardConfirmed && connectionSettings.wouldChangeTarget(read.config)) {
                val unsent = unsentWork.summary()
                if (!unsent.isEmpty) {
                    _state.value = ConnectionQrState.UnsentDeviceSetup(unsent.describe(), raw)
                    return@launch
                }
            }
            _state.value = when (val result = deviceSetup.setUp(read)) {
                is DeviceSetup.Result.Ready -> ConnectionQrState.Done(result.message)
                is DeviceSetup.Result.Failed -> ConnectionQrState.Failed(result.message)
            }
        }
    }
}

/**
 * The "Scan device setup code" flow: camera, then the result. Camera only - a hardware scanner's
 * keyboard path upper-cases what it reads, which would corrupt the case-sensitive code.
 */
@Composable
fun ConnectionQrSetup(
    modifier: Modifier = Modifier,
    /** Called once a scanned code is saved and signed in - e.g. to re-check the session. */
    onConnected: () -> Unit = {},
    viewModel: ConnectionQrViewModel = hiltViewModel(),
) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    // In a bottom row the button is as tall as the one beside it (equal buttons, 18 Nov 2026), and
    // the result is not shown inside the half-width row: there it squeezed the button and wrapped
    // the message a few letters a line. Success goes to the screen's own band (onConnected);
    // a failure shows as a dialog.
    val inRow = com.d365fo.mobileops.presentation.common.focus.LocalInActionRow.current
    androidx.compose.runtime.LaunchedEffect(state) {
        if (state is ConnectionQrState.Done) {
            onConnected()
            if (inRow) viewModel.dismiss()
        }
    }

    Column(modifier = modifier.fillMaxWidth().then(if (inRow) Modifier.fillMaxHeight() else Modifier), verticalArrangement = Arrangement.spacedBy(8.dp)) {
        com.d365fo.mobileops.presentation.common.focus.FocusButton(
            text = if (state is ConnectionQrState.Applying) "Setting up…" else "Scan device setup code",
            onClick = viewModel::startScan,
            primary = true,
            modifier = Modifier.fillMaxWidth(),
        )
        if (!inRow) {
            when (val s = state) {
                is ConnectionQrState.Done -> com.d365fo.mobileops.presentation.common.components.SuccessBanner(s.message, viewModel::dismiss)
                is ConnectionQrState.Failed -> com.d365fo.mobileops.presentation.common.components.ErrorBanner(s.message, onDismiss = viewModel::dismiss)
                else -> Unit
            }
        }
    }
    val failed = state as? ConnectionQrState.Failed
    if (inRow && failed != null) {
        AlertDialog(
            onDismissRequest = viewModel::dismiss,
            title = { Text("Device setup code") },
            text = { Text(failed.message) },
            confirmButton = { androidx.compose.material3.TextButton(onClick = viewModel::dismiss) { Text("OK") } },
        )
    }

    when (val s = state) {
        ConnectionQrState.Scanning -> CameraScannerSheet(
            onDecoded = viewModel::onScanned,
            onDismiss = viewModel::dismiss,
            task = "Scan the device setup code",
            field = com.d365fo.mobileops.data.sync.CameraField.SETUP,
        )
        is ConnectionQrState.UnsentDeviceSetup -> com.d365fo.mobileops.presentation.common.components.UnsentWorkDialog(
            description = s.description,
            onKeep = viewModel::dismiss,
            onDelete = { viewModel.deleteUnsentAndSetUp(s.raw) },
        )
        else -> Unit
    }
}
