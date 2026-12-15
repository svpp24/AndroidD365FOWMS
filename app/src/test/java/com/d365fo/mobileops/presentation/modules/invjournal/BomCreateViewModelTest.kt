package com.d365fo.mobileops.presentation.modules.invjournal

import com.d365fo.mobileops.data.local.entity.OrderKind
import com.d365fo.mobileops.data.repository.BomKit
import com.d365fo.mobileops.data.repository.BomPart
import com.d365fo.mobileops.data.repository.ItemUnitRepository
import com.d365fo.mobileops.data.repository.JournalDraft
import com.d365fo.mobileops.data.repository.OrderCreationRepository
import com.d365fo.mobileops.data.repository.OrderItem
import com.d365fo.mobileops.data.repository.OrderVariant
import com.d365fo.mobileops.data.repository.StockRow
import com.d365fo.mobileops.data.repository.WorkerSessionRepository
import com.d365fo.mobileops.data.sync.SyncStatusProvider
import com.d365fo.mobileops.presentation.common.scan.HidScannerBridge
import com.d365fo.mobileops.util.AppFailure
import com.d365fo.mobileops.util.NetworkResult
import io.mockk.coEvery
import io.mockk.coVerify
import io.mockk.every
import io.mockk.mockk
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.flowOf
import kotlinx.coroutines.test.UnconfinedTestDispatcher
import kotlinx.coroutines.test.resetMain
import kotlinx.coroutines.test.setMain
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test

/** A BOM journal's item made from ingredients chosen on the handheld (user, 15 Dec 2026), and its odd cases. */
@OptIn(ExperimentalCoroutinesApi::class)
class BomCreateViewModelTest {
    private val repository = mockk<OrderCreationRepository>(relaxed = true)
    private var workerOnline = true

    private fun item(id: String, variants: List<OrderVariant> = emptyList()) = OrderItem(
        id, "$id name", "Pcs", "Pcs", false, variants.isNotEmpty(), false, false, false, false, 0.0, 0.0, 0.0, 0.0, variants, null,
    )

    private fun start(saved: JournalDraft = JournalDraft("CHFT")): BomCreateViewModel {
        coEvery { repository.loadJournalDraft(any(), any()) } returns saved
        every { repository.observeOrders(any()) } returns flowOf(emptyList())
        coEvery { repository.bomKits() } returns NetworkResult.Success(listOf(BomKit("KIT", "Kit", "B1", listOf(BomPart("P1", "Part", 2.0)))))
        coEvery { repository.findItem(any(), any(), any()) } answers {
            when (val code = firstArg<String>()) {
                "NOPE" -> NetworkResult.Error(AppFailure.Validation("NOPE is not an item"))
                "SIZED" -> NetworkResult.Success(item(code, listOf(OrderVariant(sizeId = "S"), OrderVariant(sizeId = "L"))))
                else -> NetworkResult.Success(item(code))
            }
        }
        coEvery { repository.stock(any(), any(), any(), any()) } returns NetworkResult.Success(listOf(StockRow("", "", 5.0, "A-01"), StockRow("B7", "", 9.0, "B-01")))
        coEvery { repository.submitJournal(any(), any(), any()) } returns "id"
        val sessions = mockk<WorkerSessionRepository>(relaxed = true) { every { session } returns MutableStateFlow(null) }
        val bridge = mockk<HidScannerBridge>(relaxed = true) { every { scans } returns MutableSharedFlow() }
        val status = mockk<SyncStatusProvider>(relaxed = true) { every { this@mockk.status } returns flowOf(mockk(relaxed = true) { every { fullyOnline } answers { workerOnline } }) }
        val units = mockk<ItemUnitRepository>(relaxed = true)
        coEvery { units.unitsFor(any(), any(), any()) } returns emptyList()
        return BomCreateViewModel(repository, sessions, bridge, mockk(relaxed = true), units, status).also { it.start() }
    }

    @Before fun main() = Dispatchers.setMain(UnconfinedTestDispatcher())
    @After fun reset() = Dispatchers.resetMain()

    @Test
    fun `any item is made from scanned ingredients, sent below 0 after it`() {
        val vm = start()
        vm.onCode("FG")
        assertFalse("the item made does not ask where it comes from", vm.state.value.pending!!.choosingStock)
        vm.addPending(10.0)
        assertEquals("FG", vm.state.value.open!!.itemId)
        assertFalse("no ingredients yet", vm.state.value.ready)
        vm.create()
        coVerify(exactly = 0) { repository.submitJournal(any(), any(), any()) }

        vm.onCode("RM")
        assertTrue(vm.state.value.pending!!.choosingStock)
        vm.pickStock(StockRow("B7", "", 9.0, "B-01"))
        vm.addPending(2.5)
        vm.open(null)
        vm.onCode("KIT")
        vm.addLine(3.0)
        val draft = vm.state.value.draft
        assertEquals(listOf("FG" to 10.0, "RM" to -2.5, "KIT" to 3.0), draft.sentLines.map { it.itemId to it.qty })
        assertEquals("B-01" to "B7", draft.sentLines[1].let { it.locationId to it.batchId })
        assertTrue(vm.state.value.ready)
        vm.create()
        coVerify(exactly = 1) { repository.submitJournal(OrderKind.BOM_JOURNAL, any(), draft) }
    }

    @Test
    fun `an item is never its own ingredient, another variant of it may be`() {
        val vm = start()
        vm.onCode("FG")
        vm.addPending(1.0)
        vm.onCode("FG")
        assertNull(vm.state.value.pending)
        assertEquals("FG can't be an ingredient of itself", vm.state.value.error)
        vm.removeLine(vm.state.value.open!!)
        assertNull("removing the item closes its page", vm.state.value.open)

        vm.onCode("SIZED")
        vm.pickVariant(OrderVariant(sizeId = "L"))
        vm.addPending(1.0)
        vm.onCode("SIZED")
        vm.pickVariant(OrderVariant(sizeId = "S"))
        assertNotNull(vm.state.value.pending)
    }

    @Test
    fun `a kit can be made with other ingredients than its bill of materials`() {
        val vm = start()
        vm.onCode("KIT")
        assertEquals("KIT", vm.state.value.choosing!!.itemId)
        vm.ownInsteadOfKit()
        vm.addPending(4.0)
        val made = vm.state.value.open!!
        assertTrue(made.own)
        assertTrue("its bill of materials is not shown as its ingredients", made.components.isEmpty())
        assertFalse("sent without ingredients it would be made from the bill of materials", vm.state.value.ready)
    }

    @Test
    fun `an unknown code, nothing entered, scans while a question is open, and offline`() {
        val vm = start()
        vm.onCode("NOPE")
        assertEquals("NOPE is not an item", vm.state.value.error)
        vm.onCode("FG")
        vm.onCode("RM")
        assertEquals("the open question stays", "FG", vm.state.value.pending!!.item.itemId)
        vm.addPending(0.0)
        assertTrue(vm.state.value.draft.lines.isEmpty())
        vm.addPending(1.0)
        workerOnline = false
        vm.onCode("RM")
        assertNull("no stock is asked offline", vm.state.value.pending!!.stock)
        vm.addPending(2.0)
        val part = vm.state.value.open!!.ingredients.single()
        vm.changePart(part, 3.0)
        assertEquals(3.0, vm.state.value.open!!.ingredients.single().qty, 0.0)
        vm.removePart(part)
        assertFalse(vm.state.value.ready)
        assertEquals("the item stays", 1, vm.state.value.draft.lines.size)
    }
}
