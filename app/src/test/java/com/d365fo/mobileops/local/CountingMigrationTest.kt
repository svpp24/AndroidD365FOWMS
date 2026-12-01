package com.d365fo.mobileops.local

import android.app.Application
import android.content.Context
import android.os.Build
import androidx.room.Room
import androidx.sqlite.db.SupportSQLiteDatabase
import androidx.sqlite.db.SupportSQLiteOpenHelper
import androidx.sqlite.db.framework.FrameworkSQLiteOpenHelperFactory
import androidx.test.core.app.ApplicationProvider
import com.d365fo.mobileops.data.local.D365Database
import com.google.common.truth.Truth.assertThat
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.After
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File

/**
 * Migrations against real SQLite, from an old version up to the current one.
 *
 * Each old database is built from Room's own exported `<version>.json`, then opened with the real
 * migrations - so Room validates the migrated tables against the current entities exactly as it
 * would on a device, and a migration that drifts from the entities fails here. The counting
 * tables 7 -> 8 created are gone again after 28 -> 29 (journal counting removed, 1 Dec 2026).
 */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [Build.VERSION_CODES.UPSIDE_DOWN_CAKE], application = Application::class)
class CountingMigrationTest {

    private val context: Context = ApplicationProvider.getApplicationContext()

    @After
    fun tearDown() {
        context.deleteDatabase(DB)
    }

    /**
     * 7 -> 8: on-hand moves out of the counting line (blind counting), counts survive, and a
     * counting journal that was "POSTED" (counts imported) becomes SUBMITTED. The reference
     * table it moved to is dropped again by 28 -> 29.
     */
    @Test
    fun `7 to 8 moves on-hand off counting lines and keeps counts`() {
        createVersion(7) { db ->
            db.execSQL(
                "INSERT INTO invent_journal (journalId, type, journalNameId, serverJournalNumber, description, " +
                    "journalDate, siteId, warehouseId, workerId, deviceId, status, blindCount, " +
                    "varianceThresholdPercent, postedAt, countStartedAt, sync_state, local_modified_at, retry_count) " +
                    "VALUES ('CNT-1', 'COUNTING', 'Count', 'CNT-1', NULL, 0, NULL, 'WH1', 'w', 'd', 'POSTED', 0, " +
                    "NULL, 5, 1, 'SYNCED', 0, 0)",
            )
            db.execSQL(
                "INSERT INTO invent_journal_line (journalLineId, journalId, lineNumber, itemId, itemName, quantity, " +
                    "unitId, countedQuantity, expectedQuantity, siteId, warehouseId, locationId, batchId, serialId, " +
                    "inventDimId, varianceOverridden, markedCounted, capturedAt) " +
                    "VALUES ('CNT-1-1', 'CNT-1', 1, 'ITEM1', 'Item 1', '12', '', '9', '12', NULL, 'WH1', 'A-01', " +
                    "NULL, NULL, NULL, 0, 0, 0)",
            )
        }

        val room = Room.databaseBuilder(context, D365Database::class.java, DB)
            .addMigrations(*D365Database.MIGRATIONS)
            .allowMainThreadQueries()
            .build()
        try {
            val db = room.openHelper.writableDatabase
            db.query("SELECT quantity, expectedQuantity, countedQuantity FROM invent_journal_line").use { c ->
                assertThat(c.moveToFirst()).isTrue()
                assertThat(c.getString(0)).isEmpty()
                assertThat(c.isNull(1)).isTrue()
                assertThat(c.getString(2)).isEqualTo("9")
            }
            db.query("SELECT status, transferMode FROM invent_journal").use { c ->
                assertThat(c.moveToFirst()).isTrue()
                assertThat(c.getString(0)).isEqualTo("SUBMITTED")
                assertThat(c.getString(1)).isEqualTo("DMF")
            }
        } finally {
            room.close()
        }
    }

    /**
     * 26 -> 27 (performance plan, phase 6): the unused item and line indices are dropped, the
     * unique (parent, lineNumber) ones stay, and the rows are untouched.
     */
    @Test
    fun `26 to 27 drops the unused indices and keeps the rows`() {
        createVersion(26) { db ->
            db.execSQL("INSERT INTO purch_order (purchId, vendorAccount, vendorName, status, approved, modifiedAt, local_modified_at) VALUES ('PO-1', 'V1', 'Vendor', 'OPEN', 1, 0, 0)")
            db.execSQL(
                "INSERT INTO purch_line (lineId, purchId, lineNumber, itemId, itemName, purchaseUnit, inventoryUnit, " +
                    "unitConversionFactor, orderedQuantity, receivedQuantity, lineStatus, modifiedAt, warehouseId) " +
                    "VALUES ('PO-1-1', 'PO-1', 1, 'ITEM1', 'Item 1', 'ea', 'ea', '1', '5', '0', 'OPEN', 0, 'WH1')",
            )
        }

        val room = Room.databaseBuilder(context, D365Database::class.java, DB)
            .addMigrations(*D365Database.MIGRATIONS)
            .allowMainThreadQueries()
            .build()
        try {
            val db = room.openHelper.writableDatabase
            val indices = db.query("SELECT name FROM sqlite_master WHERE type = 'index' AND name LIKE 'index_%'").use { c ->
                buildList { while (c.moveToNext()) add(c.getString(0)) }
            }
            assertThat(indices).containsAtLeast(
                "index_purch_line_purchId_lineNumber", "index_invent_journal_line_journalId_lineNumber",
                "index_item_modifiedAt", "index_item_category_active",
            )
            assertThat(indices).containsNoneOf(
                "index_item_itemName", "index_item_active", "index_purch_line_purchId", "index_purch_line_itemId",
                "index_purch_line_warehouseId", "index_invent_journal_line_journalId", "index_invent_journal_line_itemId",
                "index_invent_journal_line_locationId", "index_transfer_line_transferId", "index_sales_line_salesId",
            )
            db.query("SELECT itemId FROM purch_line WHERE purchId = 'PO-1'").use { c ->
                assertThat(c.moveToFirst()).isTrue()
                assertThat(c.getString(0)).isEqualTo("ITEM1")
            }
        } finally {
            room.close()
        }
    }

    /**
     * 27 -> 28 (middleware v2): the freeze and dual-count columns and the attempt history go.
     * Every journal of every kind and its lines stay - rebuilding the journal table must not
     * cascade to its children. (Unexpected items and count submissions go with 28 -> 29.)
     */
    @Test
    fun `27 to 28 drops the freeze and dual count columns and keeps every journal and count`() {
        createVersion(27) { db ->
            db.execSQL(
                "INSERT INTO invent_journal (journalId, type, journalNameId, serverJournalNumber, description, " +
                    "journalDate, siteId, warehouseId, workerId, deviceId, status, blindCount, varianceThresholdPercent, " +
                    "postedAt, countStartedAt, transferMode, originType, passNumber, locationFirst, zeroStockCheck, " +
                    "countMode, recountOf, priority, toleranceInfo, abcClass, freezeState, snapshotAt, sync_state, " +
                    "local_modified_at, server_rec_id, etag, retry_count, last_error) VALUES " +
                    "('CNT-1', 'COUNTING', 'Count', 'CNT-1', 'Cycle', 10, NULL, 'WH1', 'w', 'd', 'PENDING_POST', 0, NULL, " +
                    "NULL, 5, 'DIRECT', 'SCHEDULED', 2, 1, 0, 'DOUBLE_BLIND', NULL, 3, 'tol', 'A', 'LOCATION_FROZEN', 7, " +
                    "'PENDING', 11, NULL, NULL, 0, NULL), " +
                    "('MOV-1', 'MOVEMENT', 'Move', NULL, NULL, 20, NULL, 'WH1', 'w', 'd', 'DRAFT', 0, NULL, " +
                    "NULL, NULL, 'DMF', 'SCHEDULED', 1, 0, 0, 'SINGLE', NULL, 0, NULL, NULL, 'NONE', NULL, " +
                    "'PENDING', 12, NULL, NULL, 0, NULL)",
            )
            db.execSQL(
                "INSERT INTO invent_journal_line (journalLineId, journalId, lineNumber, itemId, itemName, quantity, " +
                    "unitId, countedQuantity, siteId, warehouseId, locationId, batchId, serialId, inventDimId, " +
                    "varianceOverridden, markedCounted, capturedAt, recount, locationType, verifyOnly) VALUES " +
                    "('CNT-1-1', 'CNT-1', 1, 'ITEM1', 'Item 1', '', 'ea', '9', NULL, 'WH1', 'A-01', NULL, NULL, NULL, " +
                    "0, 0, 0, 0, 'PHYSICAL', 0), " +
                    "('MOV-1-1', 'MOV-1', 1, 'ITEM2', 'Item 2', '4', 'ea', NULL, NULL, 'WH1', 'A-02', NULL, NULL, NULL, " +
                    "0, 0, 0, 0, 'PHYSICAL', 0)",
            )
            db.execSQL(
                "INSERT INTO count_exception (clientId, journalId, itemId, locationId, quantity, capturedAt) " +
                    "VALUES ('EX-1', 'CNT-1', 'ITEM9', 'A-01', '2', 3)",
            )
            db.execSQL(
                "INSERT INTO count_line_attempt (journalLineId, attemptNo, journalId, countedBy, countedAt, quantity, " +
                    "markedOnly) VALUES ('CNT-1-1', 2, 'CNT-1', 'w', 4, '9', 0)",
            )
            db.execSQL(
                "INSERT INTO count_submission (journalId, submissionId, transferMode, state, error, message, " +
                    "executionId, percent, userId, deviceId, originType, passNumber, startedAt, submittedAt, updatedAt, " +
                    "attempts, countsDone, countsWarning, exceptionsOnly, resultNote, thirdCountNeeded) VALUES " +
                    "('CNT-1', 'sub-1', 'DIRECT', 'QUEUED', NULL, NULL, NULL, NULL, 'w', 'd', 'SCHEDULED', 2, 5, 6, 6, " +
                    "1, 0, NULL, 0, 'Sent for review', 1)",
            )
        }

        val room = Room.databaseBuilder(context, D365Database::class.java, DB)
            .addMigrations(*D365Database.MIGRATIONS)
            .allowMainThreadQueries()
            .build()
        try {
            val db = room.openHelper.writableDatabase
            fun columns(table: String) = db.query("PRAGMA table_info(`$table`)").use { c ->
                buildList { while (c.moveToNext()) add(c.getString(c.getColumnIndexOrThrow("name"))) }
            }
            assertThat(columns("invent_journal")).containsNoneOf("passNumber", "countMode", "freezeState", "snapshotAt")
            db.query("SELECT name FROM sqlite_master WHERE name = 'count_line_attempt'").use { c ->
                assertThat(c.count).isEqualTo(0)
            }
            db.query("SELECT journalId, status, transferMode, priority, abcClass, sync_state FROM invent_journal ORDER BY journalId").use { c ->
                assertThat(c.count).isEqualTo(2)
                c.moveToFirst()
                assertThat(c.getString(0)).isEqualTo("CNT-1")
                assertThat(c.getString(1)).isEqualTo("PENDING_POST")
                assertThat(c.getString(2)).isEqualTo("DIRECT")
                assertThat(c.getInt(3)).isEqualTo(3)
                assertThat(c.getString(4)).isEqualTo("A")
                assertThat(c.getString(5)).isEqualTo("PENDING")
                c.moveToNext()
                assertThat(c.getString(0)).isEqualTo("MOV-1")
            }
            db.query("SELECT journalLineId, countedQuantity FROM invent_journal_line ORDER BY journalLineId").use { c ->
                assertThat(c.count).isEqualTo(2)
                c.moveToFirst()
                assertThat(c.getString(1)).isEqualTo("9")
            }
            db.query("PRAGMA foreign_key_check").use { c -> assertThat(c.count).isEqualTo(0) }
        } finally {
            room.close()
        }
    }

    /**
     * 28 -> 29 (journal counting removed, 1 Dec 2026): the counting tables go; journals, their
     * lines and everything else stay.
     */
    @Test
    fun `28 to 29 drops the counting tables and keeps journals and their lines`() {
        createVersion(28) { db ->
            db.execSQL(
                "INSERT INTO invent_journal (journalId, type, journalNameId, serverJournalNumber, description, " +
                    "journalDate, siteId, warehouseId, workerId, deviceId, status, blindCount, varianceThresholdPercent, " +
                    "postedAt, countStartedAt, transferMode, originType, locationFirst, zeroStockCheck, recountOf, " +
                    "priority, toleranceInfo, abcClass, sync_state, local_modified_at, server_rec_id, etag, retry_count, " +
                    "last_error) VALUES ('CNT-1', 'COUNTING', 'Count', 'CNT-1', NULL, 10, NULL, 'WH1', 'w', 'd', " +
                    "'DRAFT', 0, NULL, NULL, 5, 'DMF', 'SCHEDULED', 0, 0, NULL, 0, NULL, NULL, 'PENDING', 11, NULL, " +
                    "NULL, 0, NULL)",
            )
            db.execSQL(
                "INSERT INTO invent_journal_line (journalLineId, journalId, lineNumber, itemId, itemName, quantity, " +
                    "unitId, countedQuantity, siteId, warehouseId, locationId, batchId, serialId, inventDimId, " +
                    "varianceOverridden, markedCounted, capturedAt, recount, locationType, verifyOnly) VALUES " +
                    "('CNT-1-1', 'CNT-1', 1, 'ITEM1', 'Item 1', '', 'ea', '9', NULL, 'WH1', 'A-01', NULL, NULL, NULL, " +
                    "0, 0, 0, 0, 'PHYSICAL', 0)",
            )
            db.execSQL(
                "INSERT INTO count_exception (clientId, journalId, itemId, locationId, quantity, capturedAt) " +
                    "VALUES ('EX-1', 'CNT-1', 'ITEM9', 'A-01', '2', 3)",
            )
            db.execSQL("INSERT INTO count_bin (warehouseId, binId, description) VALUES ('WH1', 'B1', NULL)")
        }

        val room = Room.databaseBuilder(context, D365Database::class.java, DB)
            .addMigrations(*D365Database.MIGRATIONS)
            .allowMainThreadQueries()
            .build()
        try {
            val db = room.openHelper.writableDatabase
            val tables = db.query("SELECT name FROM sqlite_master WHERE type = 'table'").use { c ->
                buildList { while (c.moveToNext()) add(c.getString(0)) }
            }
            assertThat(tables).containsNoneOf(
                "count_claim", "count_submission", "count_exception", "count_location_check",
                "count_bin", "count_line_bin", "counting_line_reference",
            )
            assertThat(tables).containsAtLeast("invent_journal", "invent_journal_line", "sync_queue")
            db.query("SELECT journalLineId, countedQuantity FROM invent_journal_line").use { c ->
                assertThat(c.moveToFirst()).isTrue()
                assertThat(c.getString(1)).isEqualTo("9")
            }
            db.query("PRAGMA foreign_key_check").use { c -> assertThat(c.count).isEqualTo(0) }
        } finally {
            room.close()
        }
    }

    /** Creates [DB] at [version] from the exported schema, then lets [seed] insert rows. */
    private fun createVersion(version: Int, seed: (SupportSQLiteDatabase) -> Unit) {
        val schema = Json.parseToJsonElement(File(SCHEMA_DIR, "$version.json").readText()).jsonObject["database"]!!.jsonObject
        val statements = buildList {
            schema["entities"]!!.jsonArray.forEach { entity ->
                val e = entity.jsonObject
                val table = e["tableName"]!!.jsonPrimitive.content
                add(e["createSql"]!!.jsonPrimitive.content.replace("\${TABLE_NAME}", table))
                e["indices"]?.jsonArray?.forEach { index ->
                    add(index.jsonObject["createSql"]!!.jsonPrimitive.content.replace("\${TABLE_NAME}", table))
                }
            }
            schema["setupQueries"]!!.jsonArray.forEach { add(it.jsonPrimitive.content) }
        }

        val helper = FrameworkSQLiteOpenHelperFactory().create(
            SupportSQLiteOpenHelper.Configuration.builder(context)
                .name(DB)
                .callback(object : SupportSQLiteOpenHelper.Callback(version) {
                    override fun onCreate(db: SupportSQLiteDatabase) = statements.forEach(db::execSQL)
                    override fun onUpgrade(db: SupportSQLiteDatabase, oldVersion: Int, newVersion: Int) = Unit
                })
                .build(),
        )
        helper.writableDatabase.use(seed)
        helper.close()
    }

    private companion object {
        const val DB = "counting-migration-test"
        val SCHEMA_DIR = File("schemas/com.d365fo.mobileops.data.local.D365Database")
    }
}
