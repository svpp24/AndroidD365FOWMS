package com.d365fo.mobileops.presentation.modules.cyclecounting.bins

import com.d365fo.mobileops.data.bincount.BinCount
import com.d365fo.mobileops.data.bincount.BinCountDetail
import com.d365fo.mobileops.data.bincount.CountBin
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

/** Part E4 (18 Dec 2026): after Close the next bin is offered. */
class NextBinTest {
    private fun bin(id: String, loc: String, state: String = CountBin.NOT_STARTED, claimedBy: String = "") =
        CountBin(binId = id, location = loc, state = state, claimedBy = claimedBy)

    private fun state(vararg bins: CountBin, last: String, waiting: Set<String> = emptySet()) = BinCountState(
        countId = "S1-C-0001", user = "AISHA", lastOpened = last, waiting = waiting,
        detail = BinCountDetail(count = BinCount(countId = "S1-C-0001"), bins = bins.toList()),
    )

    @Test
    fun the_next_bin_in_the_same_location_comes_first_in_bin_order() {
        val s = state(bin("A-10", "A"), bin("A-2", "A", CountBin.COUNTED), bin("A-3", "A"), bin("B-1", "B"), last = "A-2")
        assertEquals("A-3", s.next?.binId) // natural order: A-3 before A-10
    }

    @Test
    fun locked_and_counted_bins_are_skipped_then_the_next_location() {
        val s = state(
            bin("A-1", "A"), bin("A-2", "A", claimedBy = "BEN"), bin("A-3", "A", CountBin.COUNTED), bin("B-1", "B", CountBin.ACCEPTED), bin("C-1", "C"),
            last = "A-1", waiting = setOf("A-1"),
        )
        assertEquals("C-1", s.next?.binId)
    }

    @Test
    fun nothing_is_offered_after_back_without_closing_or_after_the_last_bin() {
        assertNull(state(bin("A-1", "A"), bin("A-2", "A"), last = "A-1").next)        // A-1 still open: Back, not Close
        assertNull(state(bin("A-1", "A", CountBin.COUNTED), bin("A-2", "A", CountBin.EMPTY), last = "A-1").next)
    }

    @Test
    fun earlier_bins_of_the_location_come_round_again_and_recounts_are_never_offered() {
        val s = state(bin("A-1", "A"), bin("A-2", "A", CountBin.RECOUNT), bin("A-3", "A", CountBin.COUNTED), last = "A-3")
        assertEquals("A-1", s.next?.binId)
    }
}
