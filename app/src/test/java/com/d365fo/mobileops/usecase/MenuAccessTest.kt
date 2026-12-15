package com.d365fo.mobileops.usecase

import com.d365fo.mobileops.domain.model.HandheldMenu
import com.d365fo.mobileops.domain.model.MenuDefinition
import com.d365fo.mobileops.domain.model.MenuEntry
import com.d365fo.mobileops.domain.model.WarehouseWorkflow
import com.d365fo.mobileops.domain.model.WarehouseWorkflow.ON_HAND
import com.d365fo.mobileops.domain.model.WarehouseWorkflow.PRICE_CHECK
import com.d365fo.mobileops.presentation.common.onHandShown
import com.d365fo.mobileops.presentation.common.visibleModules
import com.d365fo.mobileops.domain.model.WarehouseWorkflow.PO_CONFIRM
import com.d365fo.mobileops.domain.model.WarehouseWorkflow.PURCHASE_RETURN
import com.d365fo.mobileops.domain.model.WarehouseWorkflow.INVENTORY_ADJUSTMENT
import com.d365fo.mobileops.domain.model.WarehouseWorkflow.BOM_JOURNAL
import com.d365fo.mobileops.domain.model.WarehouseWorkflow.BREAKDOWN
import com.d365fo.mobileops.domain.model.WarehouseWorkflow.PO_CREATE
import com.d365fo.mobileops.domain.model.WarehouseWorkflow.PO_RECEIVING
import com.d365fo.mobileops.domain.model.WarehouseWorkflow.TO_CREATE
import com.d365fo.mobileops.domain.model.WarehouseWorkflow.TRANSFER_SHIP
import com.d365fo.mobileops.domain.model.blockedWorkflows
import com.google.common.truth.Truth.assertThat
import org.junit.jupiter.api.Test

/** Menu access (Mobile device users) as an allow list - see [blockedWorkflows]. */
class MenuAccessTest {

    @Test
    fun `a worker with no rows keeps every normal module, but not the order modules`() {
        val blocked = blockedWorkflows(allowed = emptySet(), hasRows = false)

        assertThat(blocked).containsExactly(PO_CREATE, TO_CREATE, PO_CONFIRM, PURCHASE_RETURN, INVENTORY_ADJUSTMENT, BOM_JOURNAL, BREAKDOWN)
    }

    @Test
    fun `the journal modules open only with an Allowed row`() {
        assertThat(blockedWorkflows(allowed = setOf(PO_RECEIVING), hasRows = true)).containsAtLeast(INVENTORY_ADJUSTMENT, BOM_JOURNAL, BREAKDOWN)

        val blocked = blockedWorkflows(allowed = setOf(INVENTORY_ADJUSTMENT, BOM_JOURNAL, BREAKDOWN), hasRows = true)

        assertThat(blocked).containsNoneOf(INVENTORY_ADJUSTMENT, BOM_JOURNAL, BREAKDOWN)
    }

    @Test
    fun `a worker with rows sees only what is allowed`() {
        // Worker 002 on the dev VM: Transfer - Ship and the three order modules allowed.
        val allowed = setOf(TRANSFER_SHIP, PO_CREATE, TO_CREATE, PO_CONFIRM)

        val blocked = blockedWorkflows(allowed = allowed, hasRows = true)

        assertThat(blocked).isEqualTo(WarehouseWorkflow.entries.toSet() - allowed - ON_HAND)
        assertThat(blocked).contains(PO_RECEIVING)
    }

    @Test
    fun `rows that are all not-allowed block everything but On-hand without its own row`() {
        val blocked = blockedWorkflows(allowed = emptySet(), hasRows = true)

        assertThat(blocked).isEqualTo(WarehouseWorkflow.entries.toSet() - ON_HAND)
    }

    @Test
    fun `On-hand is blocked only by a row saying not allowed`() {
        assertThat(blockedWorkflows(allowed = emptySet(), hasRows = false)).doesNotContain(ON_HAND)
        assertThat(blockedWorkflows(allowed = setOf(PO_RECEIVING), hasRows = true)).doesNotContain(ON_HAND)
        assertThat(blockedWorkflows(allowed = setOf(PO_RECEIVING), hasRows = true, denied = setOf(ON_HAND))).contains(ON_HAND)
    }

    private fun menuOf(vararg home: MenuEntry, sub: List<MenuEntry> = emptyList()) = HandheldMenu(
        rootId = "HOME",
        menus = mapOf(
            "HOME" to MenuDefinition("HOME", "Home", home.toList()),
            "SUB" to MenuDefinition("SUB", "Sub", sub),
        ),
    )

    @Test
    fun `On-hand shows with no menu, or when the menu has it, and never as a tile`() {
        val withIt = menuOf(MenuEntry.Module(ON_HAND), MenuEntry.Module(PRICE_CHECK))
        val inSub = menuOf(MenuEntry.Module(PRICE_CHECK), MenuEntry.SubMenu("SUB"), sub = listOf(MenuEntry.Module(ON_HAND)))
        val without = menuOf(MenuEntry.Module(PRICE_CHECK))

        assertThat(onHandShown(null, emptySet())).isTrue()
        assertThat(onHandShown(withIt, emptySet())).isTrue()
        assertThat(onHandShown(inSub, emptySet())).isTrue()
        assertThat(onHandShown(without, emptySet())).isFalse()
        assertThat(onHandShown(withIt, setOf(ON_HAND))).isFalse()
        assertThat(onHandShown(null, setOf(ON_HAND))).isFalse()
        // Not a Home row or Enquiry tile, and a sub-menu holding only On-hand is no dead folder.
        assertThat(visibleModules(withIt, emptySet()).map { it.workflow }).containsExactly(PRICE_CHECK)
        assertThat(visibleModules(inSub, emptySet()).map { it.workflow }).containsExactly(PRICE_CHECK)
        assertThat(visibleModules(null, emptySet()).map { it.workflow }).doesNotContain(ON_HAND)
    }

    @Test
    fun `an allowed order module shows for a worker with only that row`() {
        val blocked = blockedWorkflows(allowed = setOf(PO_CREATE), hasRows = true)

        assertThat(blocked).doesNotContain(PO_CREATE)
        assertThat(blocked).contains(TRANSFER_SHIP)
    }
}
