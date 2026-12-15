package com.d365fo.mobileops.presentation.modules.cyclecounting.bins

import androidx.lifecycle.SavedStateHandle
import com.d365fo.mobileops.data.bincount.BinCount
import com.d365fo.mobileops.data.bincount.BinCountDetail
import com.d365fo.mobileops.data.bincount.BinCountRepository
import com.d365fo.mobileops.data.bincount.CountBin
import com.d365fo.mobileops.data.bincount.OthersBin
import com.d365fo.mobileops.presentation.common.scan.HidScannerBridge
import com.d365fo.mobileops.util.NetworkResult
import io.mockk.coEvery
import io.mockk.every
import io.mockk.mockk
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.setMain
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Before
import org.junit.Test

/** Counts without bins, and bins given to another counter (user, 15 Dec 2026). */
@OptIn(ExperimentalCoroutinesApi::class)
class CountWithoutBinsTest {
    @Before fun setUp() = Dispatchers.setMain(UnconfinedTestDispatcher())
    @After fun tearDown() = Dispatchers.resetMain()

    private fun viewModel(detail: BinCountDetail): BinCountViewModel {
        val repository = mockk<BinCountRepository>(relaxed = true)
        every { repository.cachedCount(any()) } returns detail
        every { repository.userName() } returns "T01"
        every { repository.outbox } returns MutableStateFlow(emptyList())
        every { repository.draftLines(any(), any()) } returns emptyMap()
        coEvery { repository.count(any()) } returns NetworkResult.Success(detail)
        return BinCountViewModel(repository, HidScannerBridge(), mockk(relaxed = true), SavedStateHandle(mapOf("countId" to "C1")))
    }

    private fun count(noBins: Boolean = true) = BinCount("C1", "CHFT", "Blind", noBins = noBins)

    @Test
    fun `choosing a location opens it for counting`() {
        val vm = viewModel(BinCountDetail(count(), listOf(CountBin("A-ALL", "A", state = "NotStarted"), CountBin("B-ALL", "B", state = "Counting", claimedBy = "T02"), CountBin("C-ALL", "C", state = "Counted"))))
        vm.chooseLocation("B")
        assertNull(vm.state.value.open)
        assertEquals("B is being counted by T02. Your supervisor can release it in the portal.", vm.state.value.error)
        vm.chooseLocation("C")
        assertEquals("C is counted. The supervisor sends it back if it needs a recount.", vm.state.value.error)
        vm.chooseLocation("A")
        assertEquals("A-ALL", vm.state.value.open)
        assertNull(vm.state.value.error)
    }

    @Test
    fun `one location, or a store without any, opens by itself`() {
        for (unit in listOf(CountBin("A-ALL", "A", state = "NotStarted"), CountBin("CHFT-ALL", state = "NotStarted"))) {
            val vm = viewModel(BinCountDetail(count(), listOf(unit)))
            vm.refresh()
            assertEquals(unit.binId, vm.state.value.open)
            vm.opened()
            vm.refresh() // back from counting it: not opened again
            assertNull(vm.state.value.open)
        }
        assertEquals("CHFT", count().nameOf(CountBin("CHFT-ALL")))
    }

    @Test
    fun `another counter's bin is named, not offered`() {
        val state = viewModel(BinCountDetail(count(noBins = false), listOf(CountBin("F01", state = "Counted")), others = listOf(OthersBin("F02", "", "BEN", true)))).state.value
        assertEquals("BEN", state.othersName("f02"))
        assertNull(state.othersName("F01"))
        assertEquals(true, state.othersOpen && state.toCount.isEmpty())
    }
}
