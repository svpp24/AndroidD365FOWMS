package com.d365fo.mobileops.presentation.auth

import androidx.lifecycle.ViewModel
import androidx.lifecycle.viewModelScope
import com.d365fo.mobileops.data.repository.WorkerContextRepositoryImpl
import com.d365fo.mobileops.data.security.ConnectionSettings
import com.d365fo.mobileops.data.security.MiddlewareGateway
import com.d365fo.mobileops.util.AppFailure
import com.d365fo.mobileops.util.NetworkResult
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.withContext
import dagger.hilt.android.lifecycle.HiltViewModel
import kotlinx.coroutines.CoroutineExceptionHandler
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.drop
import kotlinx.coroutines.launch
import timber.log.Timber
import javax.inject.Inject

/**
 * Whether the *device* may talk to D365FO at all.
 *
 * This gate is about the handheld, not the person. Every call goes through the customer's
 * middleware with a middleware session, and the device gets one as itself, signed with its
 * device key (set up with a device setup code). Only the *field* completeness of the connection
 * settings used to gate [SessionState.Ready] - confirmed live as a real gap: a device whose
 * fields are filled in but whose sign-in is refused still read as Ready, so the failure only
 * ever surfaced later, confusingly, at a worker's own sign-in attempt. [refresh] also checks
 * the session itself, so a device that cannot actually get one lands on
 * [NotConfiguredScreen]'s message instead.
 *
 * Who is holding the device is a separate question, asked by [WorkerLoginScreen] against
 * `HSMobileOpsUser`. That is the identity a posting is attributed to.
 */
sealed interface SessionState {
    /** Deciding — the configuration check is in flight. */
    data object Checking : SessionState

    /** No tenant configured yet. Nothing can reach D365FO until Settings is filled in. */
    data object NotConfigured : SessionState

    data class SignedOut(val reason: String? = null) : SessionState

    data class Ready(val displayName: String) : SessionState
}

@HiltViewModel
class SessionViewModel @Inject constructor(
    private val gateway: MiddlewareGateway,
    private val connectionSettings: ConnectionSettings,
    private val workerContextRepository: WorkerContextRepositoryImpl,
    private val ioDispatcher: CoroutineDispatcher,
    private val deactivation: com.d365fo.mobileops.data.security.DeviceDeactivation,
) : ViewModel() {

    private val handler = CoroutineExceptionHandler { _, t ->
        Timber.e(t, "session check failed")
        _state.value = SessionState.SignedOut(t.message)
    }

    private val _state = MutableStateFlow<SessionState>(SessionState.Checking)
    val state: StateFlow<SessionState> = _state.asStateFlow()

    init {
        refresh()
        // A connection saved on an unconfigured device moves it on at once, as reopening the
        // app did (30 Oct: first install sat on "Setting up…" with the connection already in
        // use). Only from NotConfigured - there is no live data or signed-in worker to disturb.
        // Deactivated in D365FO and wiped (DeviceDeactivation): straight to the start screen,
        // saying so - from any screen, mid-shift too.
        viewModelScope.launch {
            deactivation.deactivated.drop(1).collect { gone ->
                if (gone) _state.value = SessionState.SignedOut(deactivation.message())
            }
        }
        viewModelScope.launch {
            connectionSettings.tenant.drop(1).collect {
                if (_state.value is SessionState.NotConfigured) refresh()
            }
        }
    }

    /**
     * Decides the device gate, and starts warming the middleware session in the background.
     *
     * Fired here rather than left to the first call, so it overlaps however long the worker spends
     * typing a user name and password. Launched on its own coroutine, not awaited by the
     * [SessionState.Ready] decision - a slow session request must not delay the sign-in screen.
     *
     * A genuine **failure** does correct [_state] away from the optimistic Ready, to
     * [SessionState.SignedOut] with the real reason (a DEVICE_INACTIVE refusal also wipes the
     * device - see [MiddlewareGateway]). Safe to overwrite here because [refresh] is only ever
     * called right after launch or right after [signOut] - never mid-shift.
     */
    fun refresh() {
        viewModelScope.launch(handler) {
            // Off the main thread, all of it.
            //
            // The first call into settings is what forces SecureStore to build itself, and
            // that means Keystore key material and an encrypted file — tens to hundreds of
            // milliseconds on a handheld. Making SecureStore lazy moved that work later;
            // this is what moves it off the thread drawing the first frame.
            val ready = withContext(ioDispatcher) {
                if (!connectionSettings.canGoLive()) return@withContext null
                workerContextRepository.markServiceIdentity()
                workerContextRepository.current()
            }

            _state.value = if (ready == null && deactivation.wasDeactivated()) {
                // Not "not configured yet": say why, and what to ask for.
                Timber.i("device session: deactivated in D365FO")
                SessionState.SignedOut(deactivation.message())
            } else if (ready == null) {
                Timber.i("device session: not configured")
                SessionState.NotConfigured
            } else {
                Timber.i("device session: ready ('%s')", ready.displayName)
                SessionState.Ready(ready.displayName.ifBlank { "Service account" })
            }
        }

        if (connectionSettings.canGoLive()) {
            viewModelScope.launch(handler) {
                when (val result = gateway.session()) {
                    is NetworkResult.Error -> when (result.failure) {
                        // No connection is not a broken setup: stay on the sign-in screen, where
                        // offline sign-in works. The session is asked for again on the next call.
                        is AppFailure.Offline, is AppFailure.Transient ->
                            Timber.w("device session: offline, session not checked - %s", result.failure.message)
                        else -> {
                            Timber.w("device session: session check failed - %s", result.failure.message)
                            _state.value = SessionState.SignedOut(result.failure.message)
                        }
                    }
                    NetworkResult.Loading, is NetworkResult.Success -> Unit
                }
            }
        }
    }

    fun signOut() {
        Timber.i("device session: signing out")
        viewModelScope.launch(handler) {
            // Drops the middleware session too: the next person to pick the handheld up starts
            // from nothing, and refresh() right after re-proves the connection immediately.
            gateway.invalidate()
            refresh()
        }
    }
}
