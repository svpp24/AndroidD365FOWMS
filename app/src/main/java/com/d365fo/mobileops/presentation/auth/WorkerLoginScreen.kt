package com.d365fo.mobileops.presentation.auth

import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.automirrored.filled.ArrowForward

import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import com.d365fo.mobileops.presentation.common.components.SquareButton as Button
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.MaterialTheme
import com.d365fo.mobileops.presentation.common.components.SquareOutlinedButton as OutlinedButton
import com.d365fo.mobileops.presentation.common.components.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.ui.layout.onGloballyPositioned
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.draw.drawWithContent
import androidx.compose.ui.draw.shadow
import androidx.compose.foundation.layout.offset
import androidx.compose.ui.graphics.drawscope.DrawScope
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.runtime.remember
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.focusRequester
import androidx.compose.ui.platform.LocalSoftwareKeyboardController
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.res.stringResource
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.unit.dp
import androidx.hilt.navigation.compose.hiltViewModel
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.d365fo.mobileops.R
import com.d365fo.mobileops.presentation.common.components.ErrorBanner
import com.d365fo.mobileops.data.security.OfflineSignIn
import com.d365fo.mobileops.presentation.common.theme.WarehouseDimens
import com.d365fo.mobileops.presentation.common.theme.WarehouseStatusColors
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.CloudOff
import androidx.compose.material3.Icon
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.isImeVisible
import androidx.compose.ui.draw.clip
import com.d365fo.mobileops.presentation.common.focus.BandKind
import com.d365fo.mobileops.presentation.common.focus.BandState
import com.d365fo.mobileops.presentation.common.focus.FocusButton
import com.d365fo.mobileops.presentation.common.focus.FocusDimens
import com.d365fo.mobileops.presentation.common.focus.FocusMenu
import com.d365fo.mobileops.presentation.common.focus.FocusMenuItem
import com.d365fo.mobileops.presentation.common.focus.HamburgerButton
import com.d365fo.mobileops.presentation.common.focus.ResultBand
import com.d365fo.mobileops.presentation.common.theme.FocusColors
import com.d365fo.mobileops.presentation.common.theme.FocusShapes
import com.d365fo.mobileops.presentation.common.theme.FocusType

/**
 * Worker sign-in.
 *
 * This is the *second* identity the app carries. The device has already authenticated to D365FO
 * with a service principal by the time anyone sees this screen — that proved the app may talk to
 * the system, and nothing more. Every device shares it, so without this screen every posted
 * receipt would show the same CreatedBy and a GRN could never say who received the pallet.
 *
 * Kept to two fields and one button. A worker signs in at the start of a shift, often in gloves,
 * and anything else on this screen is something to get wrong at 6am.
 */
@Composable
fun WorkerLoginScreen(
    onOpenSettings: () -> Unit,
    offline: Boolean = false,
    viewModel: WorkerLoginViewModel = hiltViewModel(),
) {
    val state by viewModel.state.collectAsStateWithLifecycle()
    val signOutNotice by viewModel.signOutNotice.collectAsStateWithLifecycle()
    val passwordFocus = remember { FocusRequester() }
    val userNameFocus = remember { FocusRequester() }
    val keyboardController = LocalSoftwareKeyboardController.current

    // hide() after requestFocus() - see the identical note and the live testing on the step-flow
    // screens. App-wide consistency: the cursor sits in the field the moment the screen opens,
    // but the keyboard only comes up on an explicit tap, the same as every other auto-focused
    // field in this app now. Simply not calling show() was tried first and was not enough - this
    // device's own IME brings itself up on any focus change regardless of what the app requests.
    // The last worker's name is filled in (feedback, 10 Oct): straight to the PIN then - focused
    // and with its keyboard up, as that is the one thing left to do.
    LaunchedEffect(Unit) {
        if (viewModel.prefill()) {
            runCatching { passwordFocus.requestFocus() }
            keyboardController?.show()
        } else {
            runCatching { userNameFocus.requestFocus() }
            keyboardController?.hide()
        }
    }
    // A sign-in attempt disables the PIN field, which drops its focus; after a refused one the
    // focus did not come back - with a hardware keyboard it went to the menu button (grey ring),
    // and the worker had to tap the field to try again (23 Nov 2026). Back to the PIN then.
    var wasBusy by remember { mutableStateOf(false) }
    LaunchedEffect(state.busy) {
        if (wasBusy && !state.busy) runCatching { passwordFocus.requestFocus() }
        wasBusy = state.busy
    }
    // The fields and Sign in are at the bottom. The PIN is focused before the keyboard is up, so
    // nothing brought it into view once the keyboard took its room: it sat behind the keyboard
    // and the PIN was typed unseen. Scroll to the bottom whenever the keyboard shows.
    val scroll = rememberScrollState()
    @OptIn(androidx.compose.foundation.layout.ExperimentalLayoutApi::class)
    val keyboardUp = androidx.compose.foundation.layout.WindowInsets.isImeVisible
    // ...but never past the top of the User field: with a long notice above (a sign-out reason)
    // the room left over the keyboard can't hold all of User, PIN and Sign in, and scrolling to
    // the very bottom slid User up under the notice out of reach (2 Dec 2026). User and PIN
    // come first then; Sign in is also the keyboard's done key.
    var fieldsTop by remember { mutableStateOf(Int.MAX_VALUE) }
    val contentCoords = remember { object { var value: androidx.compose.ui.layout.LayoutCoordinates? = null } }
    LaunchedEffect(keyboardUp, scroll.maxValue, fieldsTop) {
        if (keyboardUp) scroll.animateScrollTo(minOf(scroll.maxValue, fieldsTop))
    }
    // hide() alone still lost the race on this device (keyboard up on every arrival, seen in
    // release builds), so the field is read-only until tapped, as the counting scan box is.
    var typing by remember { mutableStateOf(false) }
    val userNameInteraction = remember { androidx.compose.foundation.interaction.MutableInteractionSource() }
    LaunchedEffect(userNameInteraction) {
        userNameInteraction.interactions.collect {
            if (it is androidx.compose.foundation.interaction.PressInteraction.Release && !typing) {
                typing = true
                keyboardController?.show()
            }
        }
    }

    // Focus design (brief section 6): a hamburger with Connection settings; the logo, name and
    // "Version x · Online" centred; the two 60dp fields and the orange Sign in at the bottom.
    // Scrollable, so the keyboard opening never clips the logo or the button.
    var menuOpen by remember { mutableStateOf(false) }
    var showOffline by remember { mutableStateOf(false) }
    // Only once "offline" has lasted a few seconds: the network and D365FO checks at start
    // and on resume can report a blip, which flashed this notice for a second (feedback).
    LaunchedEffect(offline) {
        if (offline) {
            kotlinx.coroutines.delay(3_000)
            showOffline = true
        } else {
            showOffline = false
        }
    }
    // Sign-in look (user, 2 Dec 2026), shared with the portal: a navy dot grid with a teal glow behind
    // a white card, the app's logo on a rounded white tile over the card's top edge.
    Column(
        modifier = Modifier
            .fillMaxSize()
            .background(FocusColors.navy)
            .drawBehind { drawDotGrid() }
            .imePadding(),
        horizontalAlignment = Alignment.CenterHorizontally,
    ) {
        // The menu and the reason the last attempt failed stay put above the scrolling part: with
        // the keyboard up the screen scrolls to its fields, and "wrong PIN" must not scroll away.
        Row(
            horizontalArrangement = Arrangement.End,
            modifier = Modifier
                .fillMaxWidth()
                .padding(top = 4.dp, end = 8.dp),
        ) {
            HamburgerButton(open = menuOpen, onClick = { menuOpen = !menuOpen }, onDark = true)
        }
        FocusMenu(
            open = menuOpen,
            onDismiss = { menuOpen = false },
            items = listOf(FocusMenuItem(Icons.Filled.Settings, "Connection settings") { menuOpen = false; onOpenSettings() }),
        )
        // Why the last attempt failed comes first, before anything else on the screen.
        val problem = state.error ?: signOutNotice
        problem?.let { ResultBand(BandState(BandKind.Bad, it), modifier = Modifier.padding(bottom = 8.dp)) }
      androidx.compose.foundation.layout.BoxWithConstraints(modifier = Modifier.weight(1f).fillMaxWidth()) {
        Column(
            modifier = Modifier
                .fillMaxWidth()
                .verticalScroll(scroll)
                .onGloballyPositioned { contentCoords.value = it }
                .heightIn(min = maxHeight),
            horizontalAlignment = Alignment.CenterHorizontally,
        ) {
            if (showOffline) {
                ResultBand(
                    BandState(BandKind.Warn, "Offline", "Signed in here in the last ${OfflineSignIn.VALID_DAYS} days? You can still sign in."),
                    modifier = Modifier.padding(bottom = 8.dp),
                )
            }

            androidx.compose.foundation.layout.Spacer(Modifier.weight(1f))
            androidx.compose.foundation.layout.Box(
                modifier = Modifier
                    .fillMaxWidth()
                    .padding(start = FocusDimens.side, end = FocusDimens.side, top = 60.dp, bottom = 20.dp),
            ) {
                Column(
                    horizontalAlignment = Alignment.CenterHorizontally,
                    modifier = Modifier
                        .fillMaxWidth()
                        .shadow(16.dp, RoundedCornerShape(8.dp))
                        .clip(RoundedCornerShape(8.dp))
                        .background(FocusColors.surface)
                        .drawWithContent {
                            drawContent()
                            drawRect(FocusColors.teal, topLeft = androidx.compose.ui.geometry.Offset(0f, size.height - 4.dp.toPx()), size = androidx.compose.ui.geometry.Size(size.width, 4.dp.toPx()))
                        }
                        .padding(start = 16.dp, end = 16.dp, top = 60.dp, bottom = 20.dp),
                ) {
                    // No copyright line (user, 11 Nov).
                    Text(
                        text = "Inventory hub",
                        style = FocusType.panelTitle,
                        color = FocusColors.navy,
                    )
                    Row(
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(6.dp),
                        modifier = Modifier.padding(top = 4.dp),
                    ) {
                        Text(com.d365fo.mobileops.util.AppVersion.short + " ·", style = FocusType.rowDetail, color = FocusColors.muted)
                        androidx.compose.foundation.layout.Box(
                            Modifier
                                .size(10.dp)
                                .clip(androidx.compose.foundation.shape.CircleShape)
                                .background(if (offline) FocusColors.caption else FocusColors.okIcon),
                        )
                        Text(
                            if (offline) "Offline" else "Online",
                            style = FocusType.rowDetail,
                            color = if (offline) FocusColors.muted else FocusColors.okText,
                        )
                    }
                    Column(
                        verticalArrangement = Arrangement.spacedBy(12.dp),
                        modifier = Modifier
                            .fillMaxWidth()
                            .onGloballyPositioned { c -> contentCoords.value?.let { fieldsTop = it.localPositionOf(c, androidx.compose.ui.geometry.Offset.Zero).y.toInt() - 24 } }
                            .padding(top = 20.dp),
                    ) {
                        OutlinedTextField(
                            value = state.userName,
                            onValueChange = viewModel::onUserNameChange,
                            label = { Text("User") },
                            singleLine = true,
                            enabled = !state.busy,
                            readOnly = !typing,
                            interactionSource = userNameInteraction,
                            shape = FocusShapes.button,
                            colors = focusFieldColors(),
                            textStyle = FocusType.fieldValue,
                            keyboardOptions = KeyboardOptions(
                                autoCorrectEnabled = false,
                                imeAction = ImeAction.Next,
                            ),
                            keyboardActions = KeyboardActions(
                                onNext = { runCatching { passwordFocus.requestFocus() } },
                            ),
                            modifier = Modifier
                                .fillMaxWidth()
                                .heightIn(min = 60.dp)
                                .focusRequester(userNameFocus),
                        )
                        // A password (user, 6 Dec 2026: passwords replace PINs), on the full keyboard; a PIN still
                        // signs in once, then SetPasswordScreen asks for a password.
                        // The ViewModel keeps it (and clears it after a failed sign-in), so the field's
                        // state follows it - see rememberSyncedTextFieldState.
                        com.d365fo.mobileops.presentation.common.components.PinField(
                            state = com.d365fo.mobileops.presentation.common.components.rememberSyncedTextFieldState(
                                state.password,
                                viewModel::onPasswordChange,
                            ),
                            label = "Password",
                            digitsOnly = false,
                            keyboardType = androidx.compose.ui.text.input.KeyboardType.Password,
                            enabled = !state.busy,
                            onDone = viewModel::signIn,
                            shape = FocusShapes.button,
                            colors = focusFieldColors(),
                            textStyle = FocusType.fieldValue,
                            modifier = Modifier
                                .fillMaxWidth()
                                .heightIn(min = 60.dp)
                                .focusRequester(passwordFocus),
                        )
                        FocusButton(
                            text = if (state.busy) "Signing in" else "Sign in",
                            onClick = viewModel::signIn,
                            primary = true,
                            enabled = !state.busy && state.userName.isNotBlank() && state.password.isNotBlank(),
                            modifier = Modifier
                                .fillMaxWidth()
                                .padding(top = 4.dp),
                        )
                    }
                }
                // The launcher artwork on a rounded white tile, half over the card (res/drawable-nodpi/ic_app_logo.png).
                androidx.compose.foundation.layout.Box(
                    contentAlignment = Alignment.Center,
                    modifier = Modifier
                        .align(Alignment.TopCenter)
                        .offset(y = (-48).dp)
                        .size(width = 112.dp, height = 96.dp)
                        .shadow(10.dp, RoundedCornerShape(22.dp))
                        .background(FocusColors.surface, RoundedCornerShape(22.dp)),
                ) {
                    Image(
                        painter = painterResource(id = R.drawable.ic_app_logo),
                        contentDescription = null,
                        modifier = Modifier.width(84.dp),
                    )
                }
            }
        }
      }
    }
}

/** The Focus field: light grey, a divider-grey border, orange when typing in it. */
@Composable
internal fun focusFieldColors() = androidx.compose.material3.OutlinedTextFieldDefaults.colors(
    // Light grey on the white sign-in card, as the portal's fields.
    focusedContainerColor = FocusColors.page,
    unfocusedContainerColor = FocusColors.page,
    disabledContainerColor = FocusColors.page,
    focusedBorderColor = FocusColors.actionTint,
    unfocusedBorderColor = FocusColors.iconMuted,
    focusedLabelColor = FocusColors.actionTint,
    unfocusedLabelColor = FocusColors.caption,
    focusedTextColor = FocusColors.ink,
    unfocusedTextColor = FocusColors.ink,
)

/**
 * The sign-in background shared with the portal: a fine dot grid that fades out towards the edges
 * over a teal glow in the middle of the navy page.
 */
private fun DrawScope.drawDotGrid() {
    val centre = androidx.compose.ui.geometry.Offset(size.width / 2, size.height / 2)
    val reach = maxOf(size.width, size.height) * 0.6f
    drawRect(Brush.radialGradient(listOf(Color(0x6B00A5A4), Color(0x0000A5A4)), centre, reach))
    val step = 22.dp.toPx()
    val dot = 1.2.dp.toPx()
    var y = step / 2
    while (y < size.height) {
        var x = step / 2
        while (x < size.width) {
            val d = ((x - centre.x) * (x - centre.x) + (y - centre.y) * (y - centre.y)) / (reach * reach)
            val alpha = (0.55f * (1f - d * 1.4f)).coerceIn(0f, 0.55f)
            if (alpha > 0f) drawCircle(Color(0xFF7FA6C9).copy(alpha = alpha), dot, androidx.compose.ui.geometry.Offset(x, y))
            x += step
        }
        y += step
    }
}
