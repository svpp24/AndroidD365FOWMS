package com.d365fo.mobileops.presentation.common.components

import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material3.LocalTextStyle
import androidx.compose.material3.TextField
import androidx.compose.material3.TextFieldColors
import androidx.compose.material3.TextFieldDefaults
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.RectangleShape
import androidx.compose.ui.graphics.Shape
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.input.VisualTransformation
import com.d365fo.mobileops.presentation.common.theme.FocusColors

/*
 * Text fields in the Carbon look (user, 1 Dec 2026: "wherever the theme is not applied, apply it"),
 * as the mock draws them (Inventory hub mocks/app-carbon-all-screens.html `.inp`): square, white,
 * no box - a 1dp grey line under it (#8D8D8D), 2dp teal (#00A5A4) while typing.
 *
 * [OutlinedTextField] here has Material's parameters, so a screen switches by importing this one in
 * place of androidx.compose.material3.OutlinedTextField. It is drawn with Material's filled
 * TextField, whose indicator line is exactly that underline. A screen that passes its own [colors]
 * keeps them (its container and line colours); the shape is always square.
 */

private val CarbonLine = Color(0xFF8D8D8D)
private val CarbonTeal = Color(0xFF00A5A4)

@Composable
fun carbonFieldColors(): TextFieldColors = TextFieldDefaults.colors(
    focusedContainerColor = FocusColors.surface,
    unfocusedContainerColor = FocusColors.surface,
    disabledContainerColor = FocusColors.page,
    errorContainerColor = FocusColors.surface,
    focusedIndicatorColor = CarbonTeal,
    unfocusedIndicatorColor = CarbonLine,
    disabledIndicatorColor = CarbonLine.copy(alpha = 0.5f),
    errorIndicatorColor = FocusColors.badIcon,
    focusedLabelColor = FocusColors.inkSoft,
    unfocusedLabelColor = FocusColors.inkSoft,
    focusedTextColor = FocusColors.ink,
    unfocusedTextColor = FocusColors.ink,
    cursorColor = FocusColors.ink,
    focusedPlaceholderColor = CarbonLine,
    unfocusedPlaceholderColor = CarbonLine,
)

@Composable
fun OutlinedTextField(
    value: String,
    onValueChange: (String) -> Unit,
    modifier: Modifier = Modifier,
    enabled: Boolean = true,
    readOnly: Boolean = false,
    textStyle: TextStyle = LocalTextStyle.current,
    label: @Composable (() -> Unit)? = null,
    placeholder: @Composable (() -> Unit)? = null,
    leadingIcon: @Composable (() -> Unit)? = null,
    trailingIcon: @Composable (() -> Unit)? = null,
    prefix: @Composable (() -> Unit)? = null,
    suffix: @Composable (() -> Unit)? = null,
    supportingText: @Composable (() -> Unit)? = null,
    isError: Boolean = false,
    visualTransformation: VisualTransformation = VisualTransformation.None,
    keyboardOptions: KeyboardOptions = KeyboardOptions.Default,
    keyboardActions: KeyboardActions = KeyboardActions.Default,
    singleLine: Boolean = false,
    maxLines: Int = if (singleLine) 1 else Int.MAX_VALUE,
    minLines: Int = 1,
    interactionSource: MutableInteractionSource? = null,
    @Suppress("UNUSED_PARAMETER") shape: Shape = RectangleShape,
    colors: TextFieldColors = carbonFieldColors(),
) = TextField(
    value = value,
    onValueChange = onValueChange,
    modifier = modifier,
    enabled = enabled,
    readOnly = readOnly,
    textStyle = textStyle,
    label = label,
    placeholder = placeholder,
    leadingIcon = leadingIcon,
    trailingIcon = trailingIcon,
    prefix = prefix,
    suffix = suffix,
    supportingText = supportingText,
    isError = isError,
    visualTransformation = visualTransformation,
    keyboardOptions = keyboardOptions,
    keyboardActions = keyboardActions,
    singleLine = singleLine,
    maxLines = maxLines,
    minLines = minLines,
    interactionSource = interactionSource,
    shape = RectangleShape,
    colors = colors,
)
