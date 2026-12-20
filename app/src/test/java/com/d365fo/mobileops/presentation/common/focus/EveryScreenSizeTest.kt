package com.d365fo.mobileops.presentation.common.focus

import android.app.Application
import android.content.ComponentName
import android.graphics.Bitmap
import android.graphics.Canvas
import android.os.Looper
import android.view.View
import android.view.ViewGroup
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.compose.runtime.Composable
import androidx.compose.ui.node.RootForTest
import androidx.compose.ui.semantics.SemanticsActions
import androidx.compose.ui.semantics.SemanticsNode
import androidx.compose.ui.semantics.SemanticsProperties
import androidx.compose.ui.semantics.getAllSemanticsNodes
import androidx.compose.ui.semantics.getOrNull
import androidx.compose.ui.text.TextLayoutResult
import com.d365fo.mobileops.data.bincount.BinCount
import com.d365fo.mobileops.data.bincount.BinCountDetail
import com.d365fo.mobileops.data.bincount.BinDraftLine
import com.d365fo.mobileops.data.bincount.CountBin
import com.d365fo.mobileops.data.repository.BomKit
import com.d365fo.mobileops.data.repository.BomPart
import com.d365fo.mobileops.data.repository.BreakdownFormula
import com.d365fo.mobileops.data.repository.BreakdownOutput
import com.d365fo.mobileops.data.repository.DraftLine
import com.d365fo.mobileops.data.repository.JournalDraft
import com.d365fo.mobileops.presentation.common.FocusHomeSample
import com.d365fo.mobileops.presentation.common.theme.D365MobileTheme
import com.d365fo.mobileops.presentation.modules.cyclecounting.bins.BinCountBinScreen
import com.d365fo.mobileops.presentation.modules.cyclecounting.bins.BinCountBinState
import com.d365fo.mobileops.presentation.modules.cyclecounting.bins.BinCountBinViewModel
import com.d365fo.mobileops.presentation.modules.cyclecounting.bins.BinCountScreen
import com.d365fo.mobileops.presentation.modules.cyclecounting.bins.BinCountState
import com.d365fo.mobileops.presentation.modules.cyclecounting.bins.BinCountViewModel
import com.d365fo.mobileops.presentation.modules.invjournal.BomCreateScreen
import com.d365fo.mobileops.presentation.modules.invjournal.BomCreateViewModel
import com.d365fo.mobileops.presentation.modules.invjournal.BomState
import com.d365fo.mobileops.presentation.modules.invjournal.BreakdownCreateScreen
import com.d365fo.mobileops.presentation.modules.invjournal.BreakdownCreateViewModel
import com.d365fo.mobileops.presentation.modules.invjournal.BreakdownState
import io.mockk.every
import io.mockk.mockk
import kotlinx.coroutines.flow.MutableStateFlow
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Robolectric
import org.robolectric.RobolectricTestRunner
import org.robolectric.RuntimeEnvironment
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import java.io.File
import java.time.Duration

/**
 * The real screens, drawn at every standard size of docs/mocks/app-any-screen-size.html: no text
 * cut off, nothing past the screen's edge, nothing to tap smaller than 48 dp. Each is saved to
 * app/build/screen-sizes as a picture.
 */
@RunWith(RobolectricTestRunner::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
@Config(sdk = [34], application = Application::class)
class EveryScreenSizeTest {

    private val sizes = listOf(320 to 427, 320 to 533, 360 to 740, 740 to 360, 600 to 960, 960 to 600, 1280 to 800)

    @Test
    fun home() = check("home") {
        if (isWideLayout()) {
            TwoPane(leftShare = if (tabletMode() == TabletMode.Short) 0.46f else 0.4f, left = { FocusHomeSample() }, right = {})
        } else {
            FocusHomeSample()
        }
    }

    @Test
    fun countingABin() {
        val lines = listOf(
            BinDraftLine("1", "CHP-BEV-COLA-330", "Cola 330 ml can, tray of 24", quantity = 12.0, unitId = "Pieces"),
            BinDraftLine("2", "FG-SAUS-BOEREWORS", "Boerewors traditional sausage", quantity = 3.25, unitId = "Kilograms", batchId = "B-261215"),
        )
        val vm = mockk<BinCountBinViewModel>(relaxed = true)
        every { vm.state } returns MutableStateFlow(
            BinCountBinState(countId = "CHFT-BL-0009", binId = "A-01-02", bin = CountBin("A-01-02", location = "SALES"), lines = lines, scanned = true),
        )
        check("bin") { BinCountBinScreen(onBack = {}, viewModel = vm) }
    }

    /** A message, a result or a lookup moves neither the scan field nor the buttons (user, 20 Dec 2026). */
    @Test
    fun countingABinNeverMovesTheScanFieldOrTheButtons() {
        val bin = CountBin("A-01-02", location = "SALES")
        val one = listOf(BinDraftLine("1", "CHP-BEV-COLA-330", "Cola 330 ml can, tray of 24", quantity = 12.0, unitId = "Pieces"))
        val open = BinCountBinState(countId = "CHFT-BL-0009", binId = "A-01-02", bin = bin, location = "SALES")
        val states = mapOf(
            "open" to open,
            "busy" to open.copy(busy = true),
            "nolines" to open.copy(scanned = true),
            "lines" to open.copy(lines = one, scanned = true),
            "counted" to open.copy(lines = one, scanned = true, message = "CHP-BEV-COLA-330 · 12 counted"),
            "wrong" to open.copy(lines = one, scanned = true, errorTitle = "Not in this count", error = "CHP-1001 Corn Flakes is not one of the items of this cycle count. Don't count it."),
            "recount" to open.copy(bin = bin.copy(state = CountBin.RECOUNT, recountAskedBy = "TEST")),
            "carried" to open.copy(lines = one, scanned = true, carried = "1 line(s) counted earlier in this bin are back."),
            "rfid" to open.copy(lines = one, scanned = true, tags = com.d365fo.mobileops.presentation.modules.cyclecounting.bins.TagTally(counted = 4, unknown = 1)),
        )
        for ((w, h) in listOf(360 to 568, 360 to 740)) {
            val places = states.mapValues { (name, state) ->
                val vm = mockk<BinCountBinViewModel>(relaxed = true)
                every { vm.state } returns MutableStateFlow(state)
                val found = mutableMapOf<String, Int>()
                val problems = draw("bin-$name", w, h, { BinCountBinScreen(onBack = {}, viewModel = vm) }) { nodes ->
                    for (n in nodes) {
                        val text = n.config.getOrNull(SemanticsProperties.Text)?.joinToString() ?: n.config.getOrNull(SemanticsProperties.ContentDescription)?.joinToString()
                        if (text == "Scan an item to count" || text == "Bin is empty" || text == "Close bin" || text == "Close recount") found[if (text.startsWith("Scan")) "scan" else "button"] = n.positionInRoot.y.toInt()
                    }
                }
                assertTrue(problems.joinToString("\n"), problems.isEmpty())
                found.toMap()
            }
            assertTrue("$w x $h: $places", places.values.toSet().size == 1 && places.values.first().size == 2)
        }
    }

    @Test
    fun aCountsLocations() {
        val bins = listOf("SALES", "BACKROOM", "COLDROOM").flatMap { loc -> (1..4).map { CountBin("${loc.take(1)}-01-0$it", location = loc, state = if (loc == "COLDROOM") "Counted" else "NotStarted") } }
        val detail = BinCountDetail(BinCount("CHFT-BL-0009", "CHFT", "Blind"), bins)
        for ((name, chosen) in listOf("locations" to "", "bins" to "BACKROOM")) {
            val vm = mockk<BinCountViewModel>(relaxed = true)
            every { vm.state } returns MutableStateFlow(BinCountState("CHFT-BL-0009", detail, loading = false, location = chosen))
            check(name) { BinCountScreen(onBack = {}, onBin = { _, _, _ -> }, viewModel = vm) }
        }
    }

    /** A count without bins (15 Dec 2026): locations only, no bin step and no "bin" on the counting screen. */
    @Test
    fun aCountWithoutBins() {
        val units = listOf(
            CountBin("SALES-ALL", location = "SALES", state = "NotStarted"), CountBin("BACKROOM-ALL", location = "BACKROOM", state = "Counting", claimedBy = "AISHA"),
            CountBin("COLDROOM-ALL", location = "COLDROOM", state = "RecountRequested", recountAskedBy = "SAHMED"), CountBin("RETURNS-ALL", location = "RETURNS", state = "Counted"),
        )
        val state = BinCountState("CHFT-BL-0010", BinCountDetail(BinCount("CHFT-BL-0010", "CHFT", "Blind", noBins = true), units), loading = false, user = "T01")
        org.junit.Assert.assertTrue(state.needsLocation)
        // COLDROOM is out for a recount: it shows under Count > Recount only (user, 19 Dec 2026).
        org.junit.Assert.assertEquals(listOf("SALES", "BACKROOM", "RETURNS"), state.locations)
        val list = mockk<BinCountViewModel>(relaxed = true)
        every { list.state } returns MutableStateFlow(state)
        check("no-bins-locations") { BinCountScreen(onBack = {}, onBin = { _, _, _ -> }, viewModel = list) }
        val vm = mockk<BinCountBinViewModel>(relaxed = true)
        val open = BinCountBinState(countId = "CHFT-BL-0010", binId = "SALES-ALL", bin = units[0], location = "SALES", placeName = "SALES")
        org.junit.Assert.assertEquals("SALES", open.place)
        every { vm.state } returns MutableStateFlow(open)
        check("no-bins-counting") { BinCountBinScreen(onBack = {}, viewModel = vm) }
    }

    @Test
    fun assembleKit() {
        val parts = listOf(BomPart("CHP-KIT-PART-1", "Gift box, printed", 1.0, "Pieces"), BomPart("CHP-KIT-PART-2", "Chocolate bar 80 g", 2.0, "Pieces"))
        val kits = listOf(BomKit("CHP-KIT-TEST", "Festive gift kit", "B-1", parts), BomKit("FG-SAUS-BOEREWORS", "Boerewors traditional sausage", "F-1", parts))
        val vm = mockk<BomCreateViewModel>(relaxed = true)
        every { vm.journals } returns MutableStateFlow(emptyList())
        every { vm.state } returns MutableStateFlow(
            BomState(
                JournalDraft("CHFT", lines = listOf(DraftLine(itemId = "CHP-KIT-TEST", itemName = "Festive gift kit", qty = 5.0, unitId = "Pieces", components = parts))),
                started = true, kits = kits,
            ),
        )
        check("kit") { BomCreateScreen(onBack = {}, viewModel = vm) }
    }

    /** An item made from ingredients chosen here: its line among the kits, and its ingredients page. */
    @Test
    fun ownIngredients() {
        val parts = listOf(
            DraftLine(itemId = "RM-BEEF-TRIM-80", itemName = "Beef trimmings 80/20, chilled", qty = 12.5, unitId = "Kilograms", locationId = "COLD-ROOM-01", batchId = "B-2026-12-0001"),
            DraftLine(itemId = "RM-SPICE", itemName = "Spice mix", qty = 0.35, unitId = "Kilograms"),
        )
        val made = DraftLine(id = "made", itemId = "FG-BURGER-TRADITIONAL", itemName = "Traditional beef burger 4 x 100 g", qty = 30.0, unitId = "Pieces", own = true, ingredients = parts)
        val none = DraftLine(id = "none", itemId = "FG-NEW", itemName = "New item", qty = 1.0, unitId = "Pieces", own = true)
        listOf("own-line" to null, "own-ingredients" to "made", "own-empty" to "none").forEach { (name, open) ->
            val vm = mockk<BomCreateViewModel>(relaxed = true)
            every { vm.journals } returns MutableStateFlow(emptyList())
            every { vm.state } returns MutableStateFlow(BomState(JournalDraft("CHFT", lines = listOf(made, none)), started = true, kits = emptyList(), openId = open))
            check(name) { BomCreateScreen(onBack = {}, viewModel = vm) }
        }
    }

    @Test
    fun breakdown() {
        val outputs = listOf("Forequarter" to 0.5, "Hindquarter" to 0.42, "Bones and trim" to 0.08)
            .mapIndexed { i, (name, share) -> BreakdownOutput("PLAN-OUT-$i", name, "Kilograms", byProduct = i == 2, perInput = share) }
        val formula = BreakdownFormula("PLAN-CARCASS", "Beef carcass breakdown", "F-2", "RM-CARCASS", "Beef carcass, grade A", "Kilograms", outputs)
        val vm = mockk<BreakdownCreateViewModel>(relaxed = true)
        every { vm.breakdowns } returns MutableStateFlow(emptyList())
        every { vm.state } returns MutableStateFlow(
            BreakdownState(
                JournalDraft("CHDC", lines = listOf(DraftLine(itemId = "RM-CARCASS", itemName = "Beef carcass", qty = 280.0, unitId = "Kilograms")), formulaItemId = "PLAN-CARCASS"),
                started = true, formulas = listOf(formula),
            ),
        )
        check("breakdown") { BreakdownCreateScreen(onBack = {}, viewModel = vm) }
    }

    private fun check(name: String, content: @Composable () -> Unit) {
        val problems = sizes.flatMap { (w, h) -> draw(name, w, h, content).map { "$name at ${w}x$h: $it" } }
        assertTrue(problems.joinToString("\n", prefix = "\n"), problems.isEmpty())
    }

    private fun draw(name: String, w: Int, h: Int, content: @Composable () -> Unit, look: (List<SemanticsNode>) -> Unit = {}): List<String> {
        RuntimeEnvironment.setQualifiers("w${w}dp-h${h}dp-${if (w > h) "land" else "port"}-mdpi")
        val app = RuntimeEnvironment.getApplication()
        shadowOf(app.packageManager).addActivityIfNotPresent(ComponentName(app, ComponentActivity::class.java))
        val controller = Robolectric.buildActivity(ComponentActivity::class.java).setup()
        val activity = controller.get()
        activity.setContent { D365MobileTheme { content() } }
        repeat(3) { shadowOf(Looper.getMainLooper()).idleFor(Duration.ofMillis(400)) }
        val root = activity.findViewById<ViewGroup>(android.R.id.content)
        root.measure(View.MeasureSpec.makeMeasureSpec(w, View.MeasureSpec.EXACTLY), View.MeasureSpec.makeMeasureSpec(h, View.MeasureSpec.EXACTLY))
        root.layout(0, 0, w, h)
        shadowOf(Looper.getMainLooper()).idleFor(Duration.ofMillis(400))
        val picture = Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888)
        root.draw(Canvas(picture))
        File("build/screen-sizes").apply { mkdirs() }.resolve("${name}_${w}x$h.png").outputStream().use { picture.compress(Bitmap.CompressFormat.PNG, 100, it) }
        val nodes = composeRoot(root)!!.semanticsOwner.getAllSemanticsNodes(mergingEnabled = false)
        assertTrue("$name drew nothing", nodes.any { it.config.getOrNull(SemanticsProperties.Text) != null })
        look(nodes)
        val problems = nodes.mapNotNull { problem(it, w) }
        controller.pause().stop().destroy()
        return problems
    }

    private fun problem(node: SemanticsNode, w: Int): String? {
        val label = node.config.getOrNull(SemanticsProperties.Text)?.joinToString() ?: node.config.getOrNull(SemanticsProperties.ContentDescription)?.joinToString() ?: "unnamed"
        val layouts = mutableListOf<TextLayoutResult>()
        node.config.getOrNull(SemanticsActions.GetTextLayoutResult)?.action?.invoke(layouts)
        val box = node.boundsInRoot
        val left = node.positionInRoot.x
        return when {
            layouts.any(::cutOff) -> "\"$label\" is cut off"
            box.width > 0 && (left < -1 || left + node.size.width > w + 1) -> "\"$label\" runs past the edge"
            // A row partly scrolled out of sight is still its full size: its own size counts, not what shows.
            node.config.getOrNull(SemanticsActions.OnClick) != null && node.config.getOrNull(SemanticsActions.SetText) == null &&
                box.height > 0 && maxOf(node.size.height.toFloat(), node.touchBoundsInRoot.height) < 47 -> "\"$label\" is only ${node.size.height} dp tall to tap"
            else -> null
        }
    }

    /** A line wider than its box, or lines that don't fit its height - by more than rounding. */
    private fun cutOff(text: TextLayoutResult): Boolean =
        text.multiParagraph.didExceedMaxLines ||
            (0 until text.lineCount).any { text.getLineRight(it) - text.getLineLeft(it) > text.size.width + 1 } ||
            text.getLineBottom(text.lineCount - 1) > text.size.height + 1

    private fun composeRoot(view: View): RootForTest? = when (view) {
        is RootForTest -> view
        is ViewGroup -> (0 until view.childCount).firstNotNullOfOrNull { composeRoot(view.getChildAt(it)) }
        else -> null
    }
}
