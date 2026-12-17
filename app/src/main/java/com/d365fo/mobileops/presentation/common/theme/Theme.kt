package com.d365fo.mobileops.presentation.common.theme

import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Shapes
import androidx.compose.material3.Typography
import androidx.compose.material3.lightColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.runtime.SideEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.lerp
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.d365fo.mobileops.data.security.DisplayScale

/**
 * A fixed light industrial identity, not a light/dark pair.
 *
 * Replaces the earlier Fluent Design (D365FO desktop lookalike) palette on request - a
 * deliberate visual break, not a tweak of the same design. The reference mockup this is built
 * from ships both a dark and a light palette (the same layout, same fonts, two colour sets); this
 * is the light one. Rendered the same regardless of the device's system theme, for the same
 * reason dynamic colour was always rejected here: a warehouse fleet has to look identical screen
 * to screen, so a supervisor's device matches a picker's and status colours cannot be recoloured
 * by a system setting. See [D365MobileTheme] - there is deliberately no `darkTheme` parameter to
 * branch on any more.
 */

/**
 * The light industrial palette - the mockup's own `@media (prefers-color-scheme: light)` /
 * `[data-theme="light"]` values, carried over as flat colours. The "dim" tints there are CSS
 * `rgba(accent, 10-12%)` over a white surface; translated to flat colours by blending at the
 * same alpha over white, since Compose colour roles here are drawn as solid fills, not overlays.
 */
// The Focus design (docs/ui-redesign-brief.md section 5, 10 Nov): slate text on a near-white page,
// navy brand, orange action, and fixed ok/bad/warn/info bands. The base colours below are the
// Focus tokens, so every screen picks the new look up through the Material roles and
// [WarehouseStatusColors]; [FocusColors] names each token for the Focus components.
// Carbon (user, 1 Dec 2026: mocks app-carbon-look / app-carbon-all-screens): grey 10 page,
// white layers, grey 100 text, square corners.
private val Bg = Color(0xFFF4F4F4) // page
private val Surface = Color(0xFFFFFFFF) // surface
// The number-pad keys and quiet tiles in the Focus mock-ups.
private val Surface2 = Color(0xFFF4F4F4)
// Field outlines and card edges: slate, a step darker than the divider so an input still reads as
// one under warehouse lighting (the divider alone, #E2E8F0, all but disappears on the page).
private val Border = Color(0xFF8D8D8D)
private val Green = Color(0xFF24A148) // okIcon
private val GreenDim = Color(0xFFDEFBE6) // okBg
private val Amber = Color(0xFF8E6A00) // warnIcon
private val AmberDim = Color(0xFFFFF8E1) // warnBg
private val Red = Color(0xFFDA1E28) // badIcon
private val RedDim = Color(0xFFFFF1F1) // badBg
private val Text1 = Color(0xFF161616) // ink
private val Text2 = Color(0xFF393939) // inkSoft
private val Text3 = Color(0xFF525252) // muted

/**
 * The one thing a worker can personalise: which accent colour reads as "this app" to them.
 * Everything else - status colours (green=ok, amber=warning, red=error), backgrounds, square
 * shapes - stays fixed regardless, for the same fleet-consistency reason the class doc above
 * gives for not branching on system dark mode: a supervisor's screen and a picker's screen still
 * have to agree on what "blocked" or "posted" looks like. Accent is the one role that's purely
 * identity, not meaning, so it's the one exposed as a choice.
 *
 * BLUE's own tone was retuned to match a reference WMS app's own brand blue directly - its
 * primary CTA colour (`rgb(41,175,232)`) and link colour (`rgb(2,116,190)`), read straight off
 * its live site rather than approximated from a screenshot. `accent` takes the darker of the
 * two (better contrast for text/icons on white); `accentDim` is the lighter one blended to
 * roughly 10% over white, the same "flat colour standing in for a translucent tint" technique
 * this file's own class doc already uses for every other dim token.
 */
enum class ColorPalette(
    val label: String,
    val accent: Color,
    val accentDim: Color,
    /**
     * A real second hue for a two-tone gradient identity - null for every flat entry below,
     * which instead gets an auto-generated light-to-full sweep of its own single [accent] (see
     * [WarehouseStatusColors.accentGradient]). Set only by the dedicated gradient entries at the
     * end of this list, so picking one of *those* is the one way to get a genuinely two-coloured
     * identity rather than one colour faded toward white.
     */
    val gradientStart: Color? = null,
) {
    /** Deep indigo-navy, the 20 Oct restyle's identity (navy text and outlined buttons on grey). */
    /** Navy on pale blue - the Focus design's brand colour and the default (10 Nov). */
    INDUSTRIAL("Industrial", Color(0xFF1E3A8A), Color(0xFFDBEAFE)),
    INDIGO("Indigo", Color(0xFF232A7C), Color(0xFFE1E0F6)),
    /** Deep petrol - the app's own identity from 21 Oct, so it isn't a copy of the reference app. */
    PETROL("Petrol", Color(0xFF0B5563), Color(0xFFDCEBEE)),
    MICROSOFT("Microsoft blue", Color(0xFF0078D4), Color(0xFFEFF6FC)),
    BLUE("Blue", Color(0xFF0274BE), Color(0xFFEAF7FD)),
    GREEN("Green", Color(0xFF15803D), Color(0xFFE1F3E8)),
    AMBER("Amber", Color(0xFFB45309), Color(0xFFF8EADC)),
    PURPLE("Purple", Color(0xFF7C3AED), Color(0xFFEEE5FC)),

    // Added from D365 Finance & Operations' own "User options > Visual > Color theme" picker -
    // approximated by eye from a screenshot, not pixel-sampled/colour-picked the way BLUE's own
    // tone above was read straight off a live site. Close enough for an accent choice; nudge any
    // of these if one reads off once seen live. Named distinctly from the four above (SKY/PINE
    // rather than reusing "Blue"/"Green") since they're visually close but not the same tone -
    // this app's own BLUE and GREEN are tuned to a different reference and kept as-is, not
    // replaced. The picker's black/white "high contrast" swatch isn't included here - it's an
    // accessibility mode, not a colour, and doesn't fit a single-accent-Color model.
    SKY("Sky", Color(0xFF3B82C4), Color(0xFFEBF3F9)),
    MAROON("Maroon", Color(0xFF9B2242), Color(0xFFF5E9EC)),
    ORCHID("Orchid", Color(0xFFA83FAE), Color(0xFFF6ECF7)),
    SIENNA("Sienna", Color(0xFFC1501E), Color(0xFFF9EEE8)),
    PINE("Pine", Color(0xFF1E8A1E), Color(0xFFE8F3E8)),
    NAVY("Navy", Color(0xFF1B2A47), Color(0xFFE8EAEC)),
    PLUM("Plum", Color(0xFF452659), Color(0xFFECE9EE)),
    COBALT("Cobalt", Color(0xFF1D7FE0), Color(0xFFE8F2FB)),
    OLIVE("Olive", Color(0xFF7C8C1E), Color(0xFFF2F4E8)),
    MAGENTA("Magenta", Color(0xFFBE1FAE), Color(0xFFF8E8F7)),
    TEAL("Teal", Color(0xFF048C8C), Color(0xFFE6F3F3)),
    STEEL("Steel", Color(0xFF08566B), Color(0xFFE6EEF0)),
    WINE("Wine", Color(0xFF7A1022), Color(0xFFF2E7E9)),
    ESPRESSO("Espresso", Color(0xFF2E0C0C), Color(0xFFEAE6E6)),

    // Dedicated gradient identities - a real second hue via [gradientStart], not one accent faded
    // toward white the way every flat entry above gets automatically. `accent` on each of these
    // is still a real, solid, white-contrasting colour in its own right (used everywhere a single
    // flat fill is needed - status bar tint, a plain icon tint, etc.); `gradientStart` only comes
    // into play on the surfaces that already draw [WarehouseStatusColors.accentGradient] (hero
    // cards, tile arrow bars). Picked as light-start -> accent-end sweeps in the same direction
    // every flat entry's auto-gradient already runs, so nothing about *where* the gradient goes
    // changes, only how many real hues are in it.
    SUNSET("Sunset", Color(0xFFD6266B), Color(0xFFFCEAF1), Color(0xFFF4A340)),
    OCEAN("Ocean", Color(0xFF0C6FA8), Color(0xFFE7F3FA), Color(0xFF23C2B7)),
    DUSK("Dusk", Color(0xFF3A2A66), Color(0xFFECE8F5), Color(0xFF8A5FC4)),
    FOREST("Forest", Color(0xFF0B4F3C), Color(0xFFE6F2ED), Color(0xFF6FBE63)),
    ;

}

/**
 * A darker shade of [ColorPalette.accent], scaled toward black rather than looked up from a
 * second per-palette colour - so every flat [ColorPalette] entry gets a
 * matching dark variant for free, instead of needing an `accentDark` hand-tuned alongside each
 * `accent`/`accentDim` pair the way the picker screenshot's own colours already were.
 */
private fun Color.darken(factor: Float = 0.72f): Color = copy(
    red = red * factor,
    green = green * factor,
    blue = blue * factor,
)

/**
 * The "dim" tints (badge backgrounds behind a status colour) aren't part of Material3's own
 * ColorScheme shape, so they're exposed separately rather than forced into a role that doesn't
 * fit (`primaryContainer` etc. carry their own contrast contract Material components assume).
 * Call sites building a status chip/badge reach for [WarehouseStatusColors] directly.
 *
 * [accent]/[accentDim] are `mutableStateOf`-backed, not plain `val`s, so [D365MobileTheme] can
 * update them when the worker's chosen [ColorPalette] changes and every composable already
 * reading `WarehouseStatusColors.accent` (there is no `CompositionLocal` plumbed through this
 * app for it - it predates the palette picker) recomposes, the same as reading any other Compose
 * `State` during composition.
 */
object WarehouseStatusColors {
    var accent by mutableStateOf(ColorPalette.INDUSTRIAL.accent)
        internal set
    var accentDim by mutableStateOf(ColorPalette.INDUSTRIAL.accentDim)
        internal set
    /** The top and bottom bars' fill - a shade darker than [accent] so the chrome framing a
     * screen reads as distinct from the accent-filled tiles/buttons inside it, rather than the
     * whole screen bleeding into one flat colour top to bottom. */
    var accentDark by mutableStateOf(ColorPalette.INDUSTRIAL.accent.darken())
        internal set
    /** [ColorPalette.gradientStart] of whichever palette is active - a real second hue for a
     *  dedicated gradient entry, or null for a flat one (in which case [accentGradient] falls
     *  back to fading [accent] toward white, as it always did). */
    var accentGradientStart by mutableStateOf<Color?>(null)
        internal set
    /** Light-to-full accent sweep, top-left to bottom-right - the hero cards' and tile arrow
     * bars' fill. Two real hues for a gradient palette ([accentGradientStart]); one colour faded
     * toward white for a flat one - either way it follows the chosen palette like everything
     * else. */
    val accentGradient: Brush
        get() = Brush.linearGradient(listOf(accentGradientStart ?: lerp(accent, Color.White, 0.30f), accent))
    /**
     * The "not available" tile bar - deliberately not palette-derived like [accentGradient].
     * A greyed-out card reads as "unavailable" precisely because it steps outside whichever
     * palette is active; tinting it toward the chosen accent would make it look like a dim
     * version of an enabled tile instead. Shared by both reasons a tile can be unusable - not
     * built yet, and blocked by an admin - see HomeScreen's ModuleTileCard.
     */
    val mutedGradient: Brush = Brush.linearGradient(listOf(Color(0xFFB8C0CC), Color(0xFF8E98A6)))
    val green = Green
    val greenDim = GreenDim
    val amber = Amber
    val amberDim = AmberDim
    val red = Red
    val redDim = RedDim
    val border = Border
    val surface2 = Surface2
    val text1 = Text1
    val text2 = Text2
    val text3 = Text3
    /** Hairlines between rows and under bars (Harbour design). */
    val overlay = FocusColors.divider
}

private fun industrialColors(palette: ColorPalette, colours: ColourScheme) = lightColorScheme(
    primary = if (colours == ColourScheme.A) palette.accent else colours.link,
    onPrimary = Color.White,
    secondary = Green,
    onSecondary = Color.White,
    tertiary = Amber,
    onTertiary = Color.White,
    error = Red,
    onError = Color.White,
    background = colours.page,
    onBackground = colours.ink,
    surface = colours.surface,
    onSurface = colours.ink,
    surfaceVariant = Surface2,
    onSurfaceVariant = Text2,
    // Material draws cards, dialogs, menus and switch tracks from the surfaceContainer roles,
    // and selected filter chips from secondaryContainer. Left unset they fall back to
    // Material's stock lavender-grey, which made every list card look disabled. White here,
    // like the Home tiles, with the border doing the separating.
    surfaceContainerLowest = Surface,
    surfaceContainerLow = Surface,
    surfaceContainer = Surface,
    surfaceContainerHigh = Surface,
    surfaceContainerHighest = Surface,
    primaryContainer = if (colours == ColourScheme.A) palette.accentDim else colours.linkDim,
    onPrimaryContainer = if (colours == ColourScheme.A) palette.accent else colours.link,
    secondaryContainer = if (colours == ColourScheme.A) palette.accentDim else colours.linkDim,
    onSecondaryContainer = if (colours == ColourScheme.A) palette.accent else colours.link,
    tertiaryContainer = AmberDim,
    onTertiaryContainer = FocusColors.warnText,
    errorContainer = RedDim,
    onErrorContainer = FocusColors.badText,
    outline = Border,
    outlineVariant = FocusColors.divider,
)

/**
 * Scaled up from the mockup's own on-image sizes (that reference render several phone screens
 * at once inside a webpage, so its type is compressed for that layout) to what an actual device
 * needs - read under sodium lighting, through a scratched screen protector, often at arm's
 * length. The mockup's *relative* hierarchy and letter-spacing character carry over; the
 * absolute sizes do not. Item numbers, quantities and order numbers stay large - those are what
 * a wrong reading actually costs.
 *
 * Roboto throughout ([FontFamily.Default] resolves to it on Android without bundling anything -
 * it already ships with the OS), but not one uniform weight any more. Light (300) was tried
 * everywhere on explicit request and then partly reverted: this app's own founding reason for
 * its type choices is legibility at arm's length, through a scratched screen protector, under
 * dock/sodium lighting - conditions where thin strokes lose first. Display/headline/title roles
 * (read as headers and at-a-glance numbers, often a size or a bold override away from needing
 * the extra weight anyway) keep a light-ish Medium; body copy (paragraphs, descriptions - the
 * text most likely to actually be read start to finish in bad light) goes back to Normal; label
 * roles (small text: codes, chips, timestamps) get Medium too since small-and-thin is the worst
 * combination of the three.
 *
 * Takes [scale] rather than being a fixed `val` so the Settings "Appearance" size picker
 * (see [DisplayScale]) can grow every size at once - called fresh from [D365MobileTheme] on
 * every recomposition, the same as [industrialColors] already is for the accent colour.
 * Letter-spacing is left unscaled: it's already small and isn't what "text size" means here.
 */
/**
 * IBM Plex Sans (Carbon, user 1 Dec 2026): Regular, Medium and SemiBold from IBM's own release
 * (github.com/IBM/plex), res/font/ibm_plex_sans_*.ttf, SIL Open Font License
 * (assets/licenses/IBMPlex-OFL.txt). Bold and heavier fall back to SemiBold - Carbon goes no heavier.
 */
private val AppFont: FontFamily = FontFamily(
    androidx.compose.ui.text.font.Font(com.d365fo.mobileops.R.font.ibm_plex_sans_regular, FontWeight.Normal),
    androidx.compose.ui.text.font.Font(com.d365fo.mobileops.R.font.ibm_plex_sans_medium, FontWeight.Medium),
    androidx.compose.ui.text.font.Font(com.d365fo.mobileops.R.font.ibm_plex_sans_semibold, FontWeight.SemiBold),
    androidx.compose.ui.text.font.Font(com.d365fo.mobileops.R.font.ibm_plex_sans_semibold, FontWeight.Bold),
    androidx.compose.ui.text.font.Font(com.d365fo.mobileops.R.font.ibm_plex_sans_semibold, FontWeight.ExtraBold),
)

/** Every style in [AppFont] - the roles [warehouseTypography] leaves at Material's defaults too. */
private fun Typography.withFont(font: FontFamily) = Typography(
    displayLarge = displayLarge.copy(fontFamily = font), displayMedium = displayMedium.copy(fontFamily = font),
    displaySmall = displaySmall.copy(fontFamily = font), headlineLarge = headlineLarge.copy(fontFamily = font),
    headlineMedium = headlineMedium.copy(fontFamily = font), headlineSmall = headlineSmall.copy(fontFamily = font),
    titleLarge = titleLarge.copy(fontFamily = font), titleMedium = titleMedium.copy(fontFamily = font),
    titleSmall = titleSmall.copy(fontFamily = font), bodyLarge = bodyLarge.copy(fontFamily = font),
    bodyMedium = bodyMedium.copy(fontFamily = font), bodySmall = bodySmall.copy(fontFamily = font),
    labelLarge = labelLarge.copy(fontFamily = font), labelMedium = labelMedium.copy(fontFamily = font),
    labelSmall = labelSmall.copy(fontFamily = font),
)

private fun warehouseTypography(scale: Float) = Typography(
    displaySmall = TextStyle(
        fontFamily = AppFont, fontWeight = FontWeight.Medium,
        fontSize = 34.sp * scale, lineHeight = 38.sp * scale, letterSpacing = 0.3.sp,
    ),
    headlineMedium = TextStyle(
        fontFamily = AppFont, fontWeight = FontWeight.Medium,
        fontSize = 27.sp * scale, lineHeight = 32.sp * scale, letterSpacing = 0.3.sp,
    ),
    headlineSmall = TextStyle(
        fontFamily = AppFont, fontWeight = FontWeight.Medium,
        fontSize = 23.sp * scale, lineHeight = 28.sp * scale, letterSpacing = 0.2.sp,
    ),
    titleLarge = TextStyle(
        fontFamily = AppFont, fontWeight = FontWeight.Medium,
        fontSize = 20.sp * scale, lineHeight = 25.sp * scale, letterSpacing = 0.2.sp,
    ),
    titleMedium = TextStyle(
        fontFamily = AppFont, fontWeight = FontWeight.Medium,
        fontSize = 17.sp * scale, lineHeight = 22.sp * scale, letterSpacing = 0.2.sp,
    ),
    bodyLarge = TextStyle(
        fontFamily = AppFont, fontWeight = FontWeight.Normal,
        fontSize = 16.sp * scale, lineHeight = 22.sp * scale,
    ),
    bodyMedium = TextStyle(
        fontFamily = AppFont, fontWeight = FontWeight.Normal,
        fontSize = 14.sp * scale, lineHeight = 19.sp * scale,
    ),
    labelLarge = TextStyle(
        fontFamily = AppFont, fontWeight = FontWeight.Medium,
        fontSize = 13.sp * scale, lineHeight = 17.sp * scale, letterSpacing = 0.4.sp,
    ),
    labelMedium = TextStyle(
        fontFamily = AppFont, fontWeight = FontWeight.Medium,
        fontSize = 11.sp * scale, lineHeight = 15.sp * scale, letterSpacing = 0.3.sp,
    ),
    labelSmall = TextStyle(
        fontFamily = AppFont, fontWeight = FontWeight.Medium,
        fontSize = 10.sp * scale, lineHeight = 13.sp * scale, letterSpacing = 0.6.sp,
    ),
)

/**
 * Softly rounded (8-20dp), replacing the square-everywhere set this app used to carry, on
 * request: the layout it was restyled to match (white cards, rounded inputs, pill-ish buttons)
 * is rounded throughout. Every unshaped component (Card, OutlinedTextField, dialogs) reaches for
 * one of these five tokens; buttons and hand-built surfaces use [WarehouseDimens.CardCorner]
 * instead, which is kept in step with `medium` here.
 */
// Carbon: square corners everywhere (user, 1 Dec 2026).
private val AppShapes = Shapes(
    extraSmall = RoundedCornerShape(0.dp),
    small = RoundedCornerShape(0.dp),
    medium = RoundedCornerShape(0.dp),
    large = RoundedCornerShape(0.dp),
    extraLarge = RoundedCornerShape(0.dp),
)

/** Unscaled bases for [WarehouseDimens.MinTouchTarget]/[WarehouseDimens.StepperButton] - see
 * [D365MobileTheme]'s `SideEffect`, which multiplies these by the worker's chosen [DisplayScale]. */
private val BaseMinTouchTarget = 56.dp
private val BaseStepperButton = 64.dp

object WarehouseDimens {
    /**
     * Minimum interactive size. Sized for a gloved fingertip, not a bare one.
     *
     * `mutableStateOf`-backed, not a plain `val` - same reason as
     * [WarehouseStatusColors.accent]: [D365MobileTheme] updates this when the worker's chosen
     * [DisplayScale] changes, and every composable already reading `WarehouseDimens.MinTouchTarget`
     * recomposes, without needing a `CompositionLocal` plumbed through the app for it. Never goes
     * below [BaseMinTouchTarget] - [DisplayScale] only ever scales up from 100%, so this floor
     * can't be shrunk out from under a gloved fingertip by the setting meant to help reach it.
     */
    var MinTouchTarget by mutableStateOf(BaseMinTouchTarget)
        internal set
    val ScreenPadding = 16.dp
    val ItemSpacing = 12.dp
    /** Card/button corner - see [AppShapes]. Kept as its own token: call sites that build a
     * shape by hand (`RoundedCornerShape(WarehouseDimens.CardCorner)`, for a `Box`/custom-drawn
     * surface Material's own `Shapes` slots never reach, and the button wrappers) all follow it. */
    val CardCorner = 0.dp

    /** Same `mutableStateOf` treatment as [MinTouchTarget], and the same reason. */
    var StepperButton by mutableStateOf(BaseStepperButton)
        internal set

    /**
     * Chrome, not content - shrunk below Material3's own defaults (64dp / 80dp) on the same
     * "5,000-line scale" reasoning as the rest of this redesign: every dp the top bar and bottom
     * nav take is a dp the scan box, the line list or the matched-line card doesn't get, on a
     * screen an operator is staring at all shift. [TopBarHeight] is passed straight to
     * `TopAppBar`'s own `expandedHeight` param. [BottomBarHeight] matches [MinTouchTarget] rather
     * than Material3's 80dp `NavigationBar` default - still a full gloved-fingertip target, just
     * without the extra padding around it - because the bottom bar is rebuilt by hand in
     * [com.d365fo.mobileops.presentation.common.AppBottomBar] rather than using `NavigationBar`,
     * whose own container only takes a *minimum* height (`defaultMinSize`), not a settable one.
     */
    val TopBarHeight = 52.dp
    /** A `get()`, not a one-time copy of [MinTouchTarget] - [MinTouchTarget] itself changes live
     * with [DisplayScale], and a plain `val` here would have frozen at whatever it was on first
     * read instead of tracking it. */
    val BottomBarHeight: Dp get() = MinTouchTarget
}

@Composable
fun D365MobileTheme(
    palette: ColorPalette = ColorPalette.INDUSTRIAL,
    scale: DisplayScale = DisplayScale.STANDARD,
    colours: ColourScheme = ColourScheme.A,
    content: @Composable () -> Unit,
) {
    // The space the app has (any standard screen size, 15 Dec 2026): text and sizes follow it.
    val space = androidx.compose.ui.platform.LocalConfiguration.current
    val fit = com.d365fo.mobileops.presentation.common.focus.fitFor(space.screenWidthDp, space.screenHeightDp)
    val textScale = scale.factor * fit.text
    // Sizes are set before anything below reads them, so the first frame after the screen turns (or
    // the app opens) already has them - from a SideEffect it was drawn at the old size first.
    com.d365fo.mobileops.presentation.common.focus.FocusDimens.fit = fit
    WarehouseDimens.MinTouchTarget = fit.touch * scale.factor
    WarehouseDimens.StepperButton = BaseStepperButton * scale.factor
    FocusType.scale = textScale
    // Colours: SideEffect, not a plain assignment in the composable body directly: this runs after every
    // successful (re)composition rather than during composition itself, which is where Compose
    // expects a side effect that writes shared/global state (as opposed to a Composable-scoped
    // remember) to live - see the official guidance on SideEffect for publishing Compose state
    // to non-Compose code. WarehouseStatusColors/WarehouseDimens are read all over this app as
    // plain objects, not through this composable's own scope, so this is what keeps them in sync
    // with [palette].
    // The scheme's colours, before anything below reads them (as the sizes above): links and Material's primary are the
    // scheme's link colour - in A the same navy as [ColorPalette.INDUSTRIAL].
    FocusColors.apply {
        page = colours.page; surface = colours.surface; ink = colours.ink; muted = colours.muted; divider = colours.divider
        navy = colours.header; headerLine = colours.headerLine; link = colours.link; teal = colours.scan; tealBg = colours.scanBg
        action = colours.action; onAction = colours.onAction; actionTint = colours.actionTint
        chip = colours.chip; onChip = colours.onChip
    }
    SideEffect {
        WarehouseStatusColors.accent = if (colours == ColourScheme.A) palette.accent else colours.link
        WarehouseStatusColors.accentDim = if (colours == ColourScheme.A) palette.accentDim else colours.linkDim
        WarehouseStatusColors.accentDark = palette.accent.darken()
        WarehouseStatusColors.accentGradientStart = palette.gradientStart
    }

    MaterialTheme(
        colorScheme = industrialColors(palette, colours),
        typography = warehouseTypography(textScale).withFont(AppFont),
        shapes = AppShapes,
        content = content,
    )
}

/**
 * Colour schemes (user, 18 Dec 2026; docs/colour-schemes-plan.md): each worker picks one in Settings > Colours, kept
 * on the device. A is today's look and the default. Only the brand colours change - and, for M1 to W2, the page greys;
 * status colours, the logo and the Home wallpaper stay. [actionTint]: the main button's colour where it is a line, an
 * icon or text on white (amber and lime are unreadable there), so the scan line's colour in L and M5.
 */
enum class ColourScheme(
    val label: String,
    val description: String,
    val header: Color, val headerLine: Color,
    val action: Color, val onAction: Color, val actionTint: Color,
    val link: Color, val linkDim: Color,
    val scan: Color, val scanBg: Color,
    /** The warehouse code on the Home header. */
    val chip: Color, val onChip: Color,
    val page: Color = Color(0xFFF4F4F4), val surface: Color = Color(0xFFFFFFFF), val divider: Color = Color(0xFFE0E0E0),
    val ink: Color = Color(0xFF161616), val muted: Color = Color(0xFF525252),
) {
    A("Harbour", "Navy, teal and orange: the colours both apps use now",
        Color(0xFF00203E), Color(0xFF00A5A4), Color(0xFFEA6A12), Color(0xFFFFFFFF), Color(0xFFEA6A12),
        Color(0xFF1E3A8A), Color(0xFFDBEAFE), Color(0xFF00A5A4), Color(0xFFE8F7F7), Color(0xFFFF6800), Color(0xFFFFFFFF)),
    L("Amber", "Black text on amber, like warehouse signs",
        Color(0xFF1F2A37), Color(0xFFF1B434), Color(0xFFF1B434), Color(0xFF161616), Color(0xFFC98A00),
        Color(0xFF1F4E79), Color(0xFFDCE6F0), Color(0xFFC98A00), Color(0xFFFEF7E6), Color(0xFFF1B434), Color(0xFF161616)),
    LN("Amber navy", "Your navy with amber",
        Color(0xFF00203E), Color(0xFFFFC233), Color(0xFFFFC233), Color(0xFF161616), Color(0xFFC98A00),
        Color(0xFF1E3A8A), Color(0xFFDBEAFE), Color(0xFFC98A00), Color(0xFFFFF8E6), Color(0xFFFFC233), Color(0xFF161616)),
    M1("Ember", "Deep navy and bright orange, easier to read",
        Color(0xFF0B1B33), Color(0xFFFF7A1A), Color(0xFFFF7A1A), Color(0xFF161616), Color(0xFFE8640A),
        Color(0xFF1D4ED8), Color(0xFFDBE4FB), Color(0xFFFF7A1A), Color(0xFFFFF4EB), Color(0xFFFF7A1A), Color(0xFF161616),
        Color(0xFFF8FAFC), Color(0xFFFFFFFF), Color(0xFFE2E8F0), Color(0xFF0F172A), Color(0xFF475569)),
    M1T("Ember teal", "Deep navy, your teal line and bright orange",
        Color(0xFF0B1B33), Color(0xFF14B8A6), Color(0xFFFF7A1A), Color(0xFF161616), Color(0xFFE8640A),
        Color(0xFF0F5E73), Color(0xFFDDEFF2), Color(0xFF14B8A6), Color(0xFFE6F7F5), Color(0xFFFF7A1A), Color(0xFF161616),
        Color(0xFFF8FAFC), Color(0xFFFFFFFF), Color(0xFFE2E8F0), Color(0xFF0F172A), Color(0xFF475569)),
    M5("Citrus", "Near-black and lime, bold and modern",
        Color(0xFF14181B), Color(0xFFB7F34D), Color(0xFFB7F34D), Color(0xFF161616), Color(0xFF7CB518),
        Color(0xFF14181B), Color(0xFFE4E7DF), Color(0xFF7CB518), Color(0xFFF4FCE3), Color(0xFFB7F34D), Color(0xFF161616),
        Color(0xFFF9FAF7), Color(0xFFFFFFFF), Color(0xFFE4E7DF), Color(0xFF14181B), Color(0xFF4B5458)),
    M5N("Citrus navy", "Your navy with lime",
        Color(0xFF00203E), Color(0xFFB7F34D), Color(0xFFB7F34D), Color(0xFF161616), Color(0xFF7CB518),
        Color(0xFF1E3A8A), Color(0xFFDBEAFE), Color(0xFF7CB518), Color(0xFFF4FCE3), Color(0xFFB7F34D), Color(0xFF161616)),
    W1("Ocean", "Navy and blue, warning colours kept for problems",
        Color(0xFF00203E), Color(0xFF0B5CAD), Color(0xFF0B5CAD), Color(0xFFFFFFFF), Color(0xFF0B5CAD),
        Color(0xFF0B5CAD), Color(0xFFE6F0FA), Color(0xFF0B5CAD), Color(0xFFE6F0FA), Color(0xFF0B5CAD), Color(0xFFFFFFFF),
        Color(0xFFF4F5F7), Color(0xFFFFFFFF), Color(0xFFD9DEE4), Color(0xFF16202B), Color(0xFF4F5B67)),
    W2("Sky", "Light blues, calm and familiar",
        Color(0xFF0F548C), Color(0xFF479EF5), Color(0xFF0F6CBD), Color(0xFFFFFFFF), Color(0xFF0F6CBD),
        Color(0xFF115EA3), Color(0xFFEBF3FC), Color(0xFF0F6CBD), Color(0xFFEBF3FC), Color(0xFF0F548C), Color(0xFFFFFFFF),
        Color(0xFFFAFAFA), Color(0xFFFFFFFF), Color(0xFFE0E0E0), Color(0xFF242424), Color(0xFF616161)),
}

/**
 * The Focus design's colour tokens (docs/ui-redesign-brief.md section 5). Focus components read
 * these by name - nothing in a screen hard-codes a colour. Fixed, not palette-driven: a status
 * band means the same thing on every device.
 *
 * [padKey], [iconMuted] and [scrim] are not in the brief's table; they are the number-pad key,
 * the chevron / open-line circle and the menu backdrop of the Focus mock-ups.
 */
object FocusColors {
    // Carbon tokens (user, 1 Dec 2026): app-carbon-look.html / app-carbon-all-screens.html. The ones a [ColourScheme]
    // changes are State, set by [D365MobileTheme], so every screen reading them follows the worker's choice.
    var page by mutableStateOf(ColourScheme.A.page)
        internal set
    var surface by mutableStateOf(ColourScheme.A.surface)
        internal set
    var ink by mutableStateOf(ColourScheme.A.ink)
        internal set
    val inkSoft = Color(0xFF393939)
    var muted by mutableStateOf(ColourScheme.A.muted)
        internal set
    val caption = Color(0xFF6F6F6F)
    var divider by mutableStateOf(ColourScheme.A.divider)
        internal set
    /** The header and On-hand panel: Carbon's deep navy in A, the scheme's header colour otherwise. */
    var navy by mutableStateOf(ColourScheme.A.header)
        internal set
    /** The header's bottom edge. */
    var headerLine by mutableStateOf(ColourScheme.A.headerLine)
        internal set
    val navyDim = Color(0xFFEDF5FF)
    val navyText = Color(0xFFA8C4DD)
    /** Links and secondary buttons. */
    var link by mutableStateOf(ColourScheme.A.link)
        internal set
    /** The scan field's underline, the task box's edge, the selected tab (the header's edge is [headerLine]). */
    var teal by mutableStateOf(ColourScheme.A.scan)
        internal set
    var tealBg by mutableStateOf(ColourScheme.A.scanBg)
        internal set
    /** Text and icons on the navy header. */
    val onBar = Color(0xFFFFFFFF)
    val barSub = Color(0xFFA8B8C8)
    var action by mutableStateOf(ColourScheme.A.action)
        internal set
    /** Text and icons on [action]: black on the L, M1 and M5 schemes. */
    var onAction by mutableStateOf(ColourScheme.A.onAction)
        internal set
    /** [action] as a line, icon or text on white. */
    var actionTint by mutableStateOf(ColourScheme.A.actionTint)
        internal set
    /** The warehouse code chip on the Home header, and its text. */
    var chip by mutableStateOf(ColourScheme.A.chip)
        internal set
    var onChip by mutableStateOf(ColourScheme.A.onChip)
        internal set
    /** The task box (FocusTask): white, with the teal edge, and its detail line. */
    val taskBg = Color(0xFFFFFFFF)
    val taskText = Color(0xFF525252)

    val okBg = Color(0xFFDEFBE6)
    val okIcon = Color(0xFF24A148)
    val okText = Color(0xFF0E6027)
    val badBg = Color(0xFFFFF1F1)
    val badIcon = Color(0xFFDA1E28)
    val badText = Color(0xFFA2191F)
    val warnBg = Color(0xFFFFF8E1)
    val warnIcon = Color(0xFF8E6A00)
    val warnEdge = Color(0xFFF1C21B)
    val warnText = Color(0xFF684E00)
    val infoBg = Color(0xFFEFF6FF)
    val infoIcon = Color(0xFF1E3A8A)
    val infoText = Color(0xFF1E3A8A)

    val availableQty = Color(0xFF198038)

    val padKey = Color(0xFFF4F4F4)
    val iconMuted = Color(0xFF8D8D8D)
    val scrim = Color(0xFF161616).copy(alpha = 0.5f)
}

/**
 * IBM Plex Mono (Carbon, user 1 Dec 2026) for item codes, document numbers, bin codes, counts and
 * quantities - res/font/ibm_plex_mono_*.ttf, SIL Open Font License (assets/licenses/IBMPlex-OFL.txt).
 * Everything else is IBM Plex Sans.
 */
val CodeFont: FontFamily = FontFamily(
    androidx.compose.ui.text.font.Font(com.d365fo.mobileops.R.font.ibm_plex_mono_regular, FontWeight.Normal),
    androidx.compose.ui.text.font.Font(com.d365fo.mobileops.R.font.ibm_plex_mono_semibold, FontWeight.SemiBold),
    androidx.compose.ui.text.font.Font(com.d365fo.mobileops.R.font.ibm_plex_mono_semibold, FontWeight.Bold),
)

/**
 * The Focus type scale (brief section 5), in sp and multiplied by the worker's [DisplayScale] -
 * [D365MobileTheme] sets [scale]. Captions are drawn upper-case by the component that shows them.
 * The sizes past the brief's list (pill, remaining line, Home rows, panel title, number pad,
 * menu items) are the Focus mock-ups'.
 */
object FocusType {
    var scale by mutableStateOf(1f)
        internal set

    private fun nunito(size: Float, weight: FontWeight, line: Float = 1.25f, spacing: Float = 0f) = TextStyle(
        fontFamily = AppFont,
        fontWeight = weight,
        fontSize = (size * scale).sp,
        lineHeight = (size * line * scale).sp,
        letterSpacing = spacing.sp,
    )

    private fun code(size: Float, weight: FontWeight = FontWeight.SemiBold) = TextStyle(
        fontFamily = CodeFont,
        fontWeight = weight,
        fontSize = (size * scale).sp,
        // Leading-none, as the mock-ups: a 96sp number with normal leading pushes everything apart.
        lineHeight = (size * scale).sp,
    )

    val topBarTitle get() = nunito(18f, FontWeight.SemiBold)
    val topBarCounter get() = nunito(17f, FontWeight.SemiBold)
    val bandTitle get() = nunito(19f, FontWeight.SemiBold, line = 1.2f)
    /** The task box's words - the biggest text on a flow screen (FocusTask). */
    val taskTitle get() = nunito(24f, FontWeight.SemiBold, line = 1.2f)
    val bandDetail get() = nunito(14f, FontWeight.Normal, line = 1.3f)
    val caption get() = nunito(14f, FontWeight.Normal, spacing = 1.4f)
    val code get() = code(36f)
    val description get() = nunito(19f, FontWeight.Normal)
    val bigQuantity get() = code(72f)
    val unitLine get() = nunito(15f, FontWeight.SemiBold)
    val rowTitle get() = nunito(19f, FontWeight.SemiBold)
    val rowCode get() = code(20f)
    val rowCount get() = code(24f)
    val rowDetail get() = nunito(14f, FontWeight.Normal)
    /** A row's right-hand value when it is a word ("Ship", "Picked") rather than a number. */
    val rowWord get() = nunito(16f, FontWeight.Normal)
    val button get() = nunito(18f, FontWeight.Medium)
    val pill get() = nunito(17f, FontWeight.Normal)
    val remaining get() = nunito(17f, FontWeight.SemiBold)
    val homeRow get() = nunito(20f, FontWeight.SemiBold)
    val panelTitle get() = nunito(24f, FontWeight.SemiBold)
    val panelSubtitle get() = nunito(15f, FontWeight.Normal)
    val menuItem get() = nunito(19f, FontWeight.SemiBold)
    val holdHint get() = nunito(13f, FontWeight.Normal)
    val padNumber get() = code(60f)
    val padKey get() = nunito(22f, FontWeight.SemiBold)
    val fieldValue get() = nunito(20f, FontWeight.SemiBold)
}

/** The Focus shapes (brief section 5): buttons and bands 16dp, Home panel 24dp, the scan pill
 *  fully rounded, bottom sheets 24dp at the top. */
object FocusShapes {
    // Carbon: square (user, 1 Dec 2026).
    val button = RoundedCornerShape(0.dp)
    val band = RoundedCornerShape(0.dp)
    val panel = RoundedCornerShape(0.dp)
    val pill = RoundedCornerShape(0.dp)
    val sheet = RoundedCornerShape(0.dp)
}