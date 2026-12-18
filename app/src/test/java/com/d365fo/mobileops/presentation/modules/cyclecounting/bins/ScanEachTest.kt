package com.d365fo.mobileops.presentation.modules.cyclecounting.bins

import com.d365fo.mobileops.data.bincount.BinDraftLine
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/** Part E1 (18 Dec 2026): Scan each adds one per scan to the item's line and keeps the running total. */
class ScanEachTest {
    private var n = 0
    private fun one(item: String, batch: String = "", serial: String = "", size: String = "") =
        BinDraftLine(lineId = "L${n++}", itemId = item, batchId = batch, serialId = serial, sizeId = size, quantity = 1.0)

    @Test
    fun each_scan_adds_one_to_the_items_line_which_moves_to_the_top() {
        var lines = emptyList<BinDraftLine>()
        for (x in listOf(one("A"), one("B"), one("A"), one("A"))) lines = addScan(lines, x)!!
        assertEquals(listOf("A" to 3.0, "B" to 1.0), lines.map { it.itemId to it.quantity })
    }

    @Test
    fun another_batch_or_size_is_its_own_line() {
        var lines = emptyList<BinDraftLine>()
        for (x in listOf(one("A", batch = "B1"), one("A", batch = "B2"), one("A", size = "L"), one("A", batch = "b1"))) lines = addScan(lines, x)!!
        assertEquals(3, lines.size)
        assertEquals(2.0, lines.first().quantity, 0.0)
    }

    @Test
    fun a_serial_counted_twice_is_refused() {
        val lines = addScan(emptyList(), one("S", serial = "123"))!!
        assertEquals(2, addScan(lines, one("S", serial = "124"))!!.size)
        assertNull(addScan(lines, one("S", serial = "123")))
    }
}
