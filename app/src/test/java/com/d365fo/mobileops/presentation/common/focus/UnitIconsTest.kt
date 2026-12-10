package com.d365fo.mobileops.presentation.common.focus

import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Test

class UnitIconsTest {
    private fun p(unit: String, factor: Double?, inv: Boolean = false) = UnitIcons.pictureOf(unit, factor, inv)

    @Test
    fun `known names win, whatever the case or dots`() {
        assertEquals(UnitPicture.Single, p("ea", 1.0, inv = true))
        assertEquals(UnitPicture.Single, p("Nos", 1.0, inv = true))
        assertEquals(UnitPicture.Single, p("P.C.S", 1.0, inv = true))
        assertEquals(UnitPicture.Box, p("BX", 24.0))
        assertEquals(UnitPicture.Carton, p("CTN", 288.0))
        assertEquals(UnitPicture.Pallet, p("plt", 2400.0))
        assertEquals(UnitPicture.Weight, p("GMS", 0.001))
        assertEquals(UnitPicture.Free, p("FOC", 1.0))
    }

    @Test
    fun `unknown names get a picture by size`() {
        assertEquals(UnitPicture.Single, p("Stuk", 1.0, inv = true))
        assertEquals(UnitPicture.Pack, p("M+1", 2.0))
        assertEquals(UnitPicture.Box, p("Bag", 50.0))
        assertEquals(UnitPicture.Carton, p("Outerpack", 120.0))
        assertEquals(UnitPicture.Pallet, p("Load", 2000.0))
        assertEquals(UnitPicture.Single, p("InsUnit", null))
    }
}
