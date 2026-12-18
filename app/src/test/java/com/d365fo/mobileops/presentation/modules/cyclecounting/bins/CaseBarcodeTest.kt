package com.d365fo.mobileops.presentation.modules.cyclecounting.bins

import com.d365fo.mobileops.domain.model.ItemUnit
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import java.math.BigDecimal

/** Part E2 (18 Dec 2026): case barcodes count boxes × pack + loose, in the inventory unit, never guessed. */
class CaseBarcodeTest {
    private val units = listOf(ItemUnit("PCS", BigDecimal.ONE, 0), ItemUnit("BOX", BigDecimal("12"), 0))

    @Test
    fun a_barcode_in_the_inventory_unit_is_its_own_quantity() {
        assertEquals(BigDecimal("6"), packInInventory(BigDecimal("6"), "", "PCS", emptyList()))
        assertEquals(BigDecimal("6"), packInInventory(BigDecimal("6"), "pcs", "PCS", emptyList()))
    }

    @Test
    fun a_barcode_in_another_unit_is_converted_with_the_items_conversion() {
        assertEquals(0, BigDecimal("24").compareTo(packInInventory(BigDecimal("2"), "BOX", "PCS", units)))
    }

    @Test
    fun a_unit_with_no_conversion_is_refused() {
        assertNull(packInInventory(BigDecimal.ONE, "PALLET", "PCS", units))
    }

    @Test
    fun boxes_times_pack_plus_loose() {
        assertEquals(0, BigDecimal("29").compareTo(packTotal(BigDecimal("2"), BigDecimal("12"), BigDecimal("5"))))
    }
}
