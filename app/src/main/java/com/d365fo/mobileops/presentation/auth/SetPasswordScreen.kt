package com.d365fo.mobileops.presentation.auth

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.hilt.navigation.compose.hiltViewModel
import androidx.lifecycle.ViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewModelScope
import com.d365fo.mobileops.data.repository.WorkerSessionRepository
import com.d365fo.mobileops.presentation.common.components.PinField
import com.d365fo.mobileops.presentation.common.components.rememberSyncedTextFieldState
import com.d365fo.mobileops.presentation.common.focus.FocusButton
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusShapes
import com.d365fo.mobileops.presentation.common.theme.FocusType
import com.d365fo.mobileops.util.NetworkResult
import dagger.hilt.android.lifecycle.HiltViewModel
import javax.inject.Inject
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch

/**
 * Passwords replace PINs (user, 6 Dec 2026): after signing in with a PIN, a password short of the rule, or a
 * password an admin set to be changed, the worker sets a new password before anything else. The middleware's
 * rule: at least 8 characters, with at least one letter and one digit. Needs a connection.
 */
@Composable
fun SetPasswordScreen(onSignOut: () -> Unit, viewModel: SetPasswordViewModel = hiltViewModel()) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    val colors = FocusColors
    Column(
        verticalArrangement = Arrangement.spacedBy(12.dp),
        modifier = Modifier
            .fillMaxSize()
            .background(colors.page)
            .imePadding()
            .verticalScroll(rememberScrollState())
            .padding(20.dp),
    ) {
        androidx.compose.foundation.layout.Row(verticalAlignment = androidx.compose.ui.Alignment.CenterVertically) {
            Text("Set your password", style = FocusType.panelTitle, color = colors.ink, modifier = Modifier.weight(1f, fill = false).semantics { heading() })
            com.d365fo.mobileops.presentation.common.focus.InfoIcon("Passwords replace PINs. From now on you sign in with this password, on the handhelds and in the portal.", title = "Set your password")
        }
        Field(state.current, viewModel::onCurrent, "Current password or PIN", state.busy, ImeAction.Next)
        Field(state.new, viewModel::onNew, "New password", state.busy, ImeAction.Next)
        Field(state.again, viewModel::onAgain, "New password again", state.busy, ImeAction.Done, viewModel::save)
        Text(PASSWORD_RULE, style = FocusType.rowDetail, color = colors.muted)
        state.error?.let { Text(it, style = FocusType.rowDetail, color = colors.badIcon) }
        FocusButton(
            text = if (state.busy) "Saving" else "Set password",
            onClick = viewModel::save,
            primary = true,
            enabled = !state.busy && state.current.isNotEmpty() && state.new.isNotEmpty() && state.again.isNotEmpty(),
            modifier = Modifier.fillMaxWidth(),
        )
        FocusButton("Not you? Sign out", onClick = onSignOut, contentColor = colors.badIcon, modifier = Modifier.fillMaxWidth())
    }
}

@Composable
private fun Field(value: String, onChange: (String) -> Unit, label: String, busy: Boolean, ime: ImeAction, onDone: (() -> Unit)? = null) =
    PinField(
        state = rememberSyncedTextFieldState(value, onChange),
        label = label,
        digitsOnly = false,
        keyboardType = KeyboardType.Password,
        imeAction = ime,
        onDone = onDone,
        enabled = !busy,
        shape = FocusShapes.button,
        colors = focusFieldColors(),
        textStyle = FocusType.fieldValue,
        modifier = Modifier.fillMaxWidth().heightIn(min = 60.dp),
    )

const val PASSWORD_RULE = "At least 8 characters, with at least one letter and one digit."

/** The middleware's rule (UserDirectory.PasswordProblem), checked here first so the screen can say so at once. */
fun passwordProblem(p: String): String? = when {
    p.length < 8 || p.none(Char::isLetter) || p.none(Char::isDigit) -> "The password must be at least 8 characters, with at least one letter and one digit."
    p.length > 128 -> "The password must be at most 128 characters."
    else -> null
}

data class SetPasswordState(val current: String = "", val new: String = "", val again: String = "", val busy: Boolean = false, val error: String? = null)

@HiltViewModel
class SetPasswordViewModel @Inject constructor(private val sessions: WorkerSessionRepository) : ViewModel() {
    private val _state = MutableStateFlow(SetPasswordState())
    val state = _state.asStateFlow()

    fun onCurrent(v: String) = _state.update { it.copy(current = v, error = null) }
    fun onNew(v: String) = _state.update { it.copy(new = v, error = null) }
    fun onAgain(v: String) = _state.update { it.copy(again = v, error = null) }

    fun save() {
        val s = _state.value
        if (s.busy) return
        val problem = passwordProblem(s.new)
            ?: if (s.new != s.again) "The two new passwords are not the same."
            else if (s.new == s.current) "The new password must be different from the current one."
            else null
        if (problem != null) { _state.update { it.copy(error = problem) }; return }
        _state.update { it.copy(busy = true, error = null) }
        viewModelScope.launch {
            when (val r = sessions.changePassword(s.current, s.new)) {
                // The session's flag is cleared: AppRoot moves on. Nothing typed is kept.
                is NetworkResult.Success -> _state.value = SetPasswordState()
                is NetworkResult.Error -> _state.update { it.copy(busy = false, current = "", error = r.failure.message) }
                NetworkResult.Loading -> _state.update { it.copy(busy = false) }
            }
        }
    }
}
