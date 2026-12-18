package com.d365fo.mobileops.presentation.modules.cyclecounting.bins

import com.d365fo.mobileops.data.bincount.BinCount
import com.d365fo.mobileops.data.bincount.BinCountDetail
import com.d365fo.mobileops.data.bincount.CountBin
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/** Counts shows first counts only; recounts belong to Count > Recount (user, 19 Dec 2026). */
class CountsLeaveOutRecountsTest {
    private fun bin(id: String, state: String, loc: String = "SHELF") = CountBin(binId = id, location = loc, state = state)

    @Test
    fun recount_bins_are_not_listed_and_open_as_a_recount_when_scanned() {
        val s = BinCountState(
            countId = "S1-C-0001",
            detail = BinCountDetail(
                count = BinCount(countId = "S1-C-0001"),
                bins = listOf(bin("B1", CountBin.NOT_STARTED), bin("B2", CountBin.RECOUNT), bin("B3", CountBin.ACCEPTED), bin("B4", CountBin.RECOUNT, "BACK")),
            ),
        )
        assertEquals(listOf("B1"), s.toCount.map { it.binId })
        assertEquals(listOf("B3"), s.done.map { it.binId })
        assertEquals(2, s.total)
        assertEquals(listOf("SHELF"), s.locations) // BACK has only a recount bin
        assertEquals("B2", s.recountOf("b2")?.binId)
        assertNull(s.recountOf("B1"))
    }

    @Test
    fun without_bins_a_location_sent_back_opens_as_a_recount() {
        val s = BinCountState(
            countId = "S1-C-0002",
            detail = BinCountDetail(count = BinCount(countId = "S1-C-0002", noBins = true), bins = listOf(bin("U1", CountBin.COUNTED, "SHELF"), bin("U2", CountBin.RECOUNT, "BACK"))),
        )
        assertEquals("U2", s.recountOf("back")?.binId)
        assertEquals(emptyList<CountBin>(), s.toCount)
    }
}
