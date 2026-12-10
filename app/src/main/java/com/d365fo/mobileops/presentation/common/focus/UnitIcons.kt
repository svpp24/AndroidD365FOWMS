package com.d365fo.mobileops.presentation.common.focus

import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.SolidColor
import androidx.compose.ui.graphics.StrokeCap
import androidx.compose.ui.graphics.StrokeJoin
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.graphics.vector.addPathNodes
import androidx.compose.ui.unit.dp

/**
 * The picture on a unit card of the count pad (user, 10 Dec 2026; mock docs/mocks/count-pad-unit-icons.html).
 * The card always shows the unit's own name from D365FO; only the picture is chosen:
 *  1. a known name (ea, Nos, PCS, Pkt, BX, CTN, PLT...), ignoring case, dots, dashes and spaces;
 *  2. a weight, volume or length unit (kg, GMS, L, ml, m...);
 *  3. otherwise by how many inventory units it holds, so bigger units always look bigger.
 */
enum class UnitPicture { Single, Pair, Pack, Strip, Inner, Box, Tray, Case, Carton, Bundle, Layer, Pallet, Weight, Volume, Length, Free }

object UnitIcons {
    private val names: Map<String, UnitPicture> = buildMap {
        fun put(p: UnitPicture, vararg n: String) = n.forEach { put(it, p) }
        put(UnitPicture.Single, "ea", "each", "pcs", "pc", "piece", "pieces", "nos", "no", "unit", "units", "u", "1x1", "btl", "bottle", "can", "tin", "jar", "sachet")
        put(UnitPicture.Pair, "pr", "pair", "pairs", "2pk")
        put(UnitPicture.Pack, "pk", "pack", "pkt", "packet", "1x6", "6pk", "multipack", "shrink")
        put(UnitPicture.Strip, "strip", "blister", "bls", "card")
        put(UnitPicture.Inner, "inner", "inn", "ip")
        put(UnitPicture.Box, "bx", "box", "boxes")
        put(UnitPicture.Tray, "tray", "tr", "tra")
        put(UnitPicture.Case, "cs", "case", "cases")
        put(UnitPicture.Carton, "ctn", "crt", "carton", "cartons", "outer")
        put(UnitPicture.Bundle, "bdl", "bundle", "bale", "roll")
        put(UnitPicture.Layer, "layer", "lyr", "tier")
        put(UnitPicture.Pallet, "plt", "pal", "pallet", "skid")
        put(UnitPicture.Free, "foc", "free")
        put(UnitPicture.Weight, "kg", "kgs", "g", "gm", "gms", "gram", "grams", "mg", "lb", "lbs", "ton", "t")
        put(UnitPicture.Volume, "l", "ltr", "litre", "liter", "ml", "cl", "gal")
        put(UnitPicture.Length, "m", "mtr", "meter", "metre", "cm", "mm", "ft", "in", "yd")
    }

    /** The picture for [unit]: [factor] is how many inventory units one holds (null when unknown). */
    fun pictureOf(unit: String, factor: Double?, isInventoryUnit: Boolean): UnitPicture {
        names[unit.lowercase().replace(Regex("[\\s._\\-]"), "")]?.let { return it }
        if (isInventoryUnit || factor == null || factor == 1.0) return UnitPicture.Single
        return when {
            factor < 12 -> UnitPicture.Pack
            factor < 100 -> UnitPicture.Box
            factor < 1000 -> UnitPicture.Carton
            else -> UnitPicture.Pallet
        }
    }

    private val paths = mapOf(
        UnitPicture.Single to "M9,3h8v18h-8z",
        UnitPicture.Pair to "M5,4h7v16h-7z M14,4h7v16h-7z",
        UnitPicture.Pack to "M2,6h6v14h-6z M10,6h6v14h-6z M18,6h6v14h-6z",
        UnitPicture.Strip to "M2,8h22v9h-22z M5,12.5a2,2 0 1,0 4,0a2,2 0 1,0 -4,0 M11,12.5a2,2 0 1,0 4,0a2,2 0 1,0 -4,0 M17,12.5a2,2 0 1,0 4,0a2,2 0 1,0 -4,0",
        UnitPicture.Inner to "M3,5h20v15h-20z M9,5v15 M17,5v15",
        UnitPicture.Box to "M3,7h20v14h-20z M3,7l4,-4h12l4,4",
        UnitPicture.Tray to "M2,12h22v8h-22z M6,12V7 M11,12V7 M16,12V7 M21,12V7",
        UnitPicture.Case to "M2,6h22v15h-22z M2,11h22 M13,6v15",
        UnitPicture.Carton to "M2,4h22v17h-22z M2,9h22 M8,4v5 M18,4v5",
        UnitPicture.Bundle to "M4,6h18 M4,12h18 M4,18h18 M9,3v18 M17,3v18",
        UnitPicture.Layer to "M2,14h22v6h-22z M2,7h22v6h-22z",
        UnitPicture.Pallet to "M3,4h20v12h-20z M1,18h24 M4,18v3 M13,18v3 M22,18v3",
        UnitPicture.Weight to "M6,20h14l-2,-11H8z M10.5,6a2.5,2.5 0 1,0 5,0a2.5,2.5 0 1,0 -5,0",
        UnitPicture.Volume to "M8,3h10 M9,3v5l-3,5v8h14v-8l-3,-5V3",
        UnitPicture.Length to "M2,9h22v7h-22z M6,9v3 M10,9v4 M14,9v3 M18,9v4 M22,9v3",
        UnitPicture.Free to "M3,9h20v12h-20z M3,13h20 M13,9v12 M13,9c-3,-5 -7,-3 -5,0 M13,9c3,-5 7,-3 5,0",
    )

    private val cache = mutableMapOf<UnitPicture, ImageVector>()

    /** Line drawing on a 26 x 24 grid, black: tinted by the Icon that shows it. */
    fun vector(p: UnitPicture): ImageVector = cache.getOrPut(p) {
        ImageVector.Builder(name = "unit_${p.name}", defaultWidth = 26.dp, defaultHeight = 24.dp, viewportWidth = 26f, viewportHeight = 24f)
            .addPath(
                pathData = addPathNodes(paths.getValue(p)),
                fill = null,
                stroke = SolidColor(Color.Black),
                strokeLineWidth = 1.8f,
                strokeLineCap = StrokeCap.Butt,
                strokeLineJoin = StrokeJoin.Miter,
            )
            .build()
    }
}
