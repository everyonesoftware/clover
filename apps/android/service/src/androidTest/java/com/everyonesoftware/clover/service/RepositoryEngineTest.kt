package com.everyonesoftware.clover.service

import android.database.sqlite.SQLiteDatabase
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

@RunWith(AndroidJUnit4::class)
class RepositoryEngineTest {
    private val context = InstrumentationRegistry.getInstrumentation().targetContext
    private val capabilities = arrayOf("readDiagnostics", "readItems", "createItems", "createVersions", "manageAccess", "modifyItems", "manageCollections")

    private fun inRepository(test: (File) -> Unit) {
        val root = File(context.cacheDir, "repository-${UUID.randomUUID()}").apply { assertTrue(mkdir()) }
        try { test(root) } finally { root.deleteRecursively() }
    }

    private fun call(root: File, op: String, args: JSONObject = JSONObject(), principal: String = "owner", caps: Array<String> = capabilities): JSONObject =
        JSONObject(RepositoryEngine(root, context).execute(
            json("principalId" to principal, "capabilities" to JSONArray(caps)), json("op" to op, "args" to args)))

    private fun json(vararg entries: Pair<String, Any>): String = objectOf(*entries).toString()
    private fun objectOf(vararg entries: Pair<String, Any>): JSONObject = JSONObject().apply { entries.forEach { (key, value) -> put(key, value) } }
    private fun result(response: JSONObject): JSONObject {
        assertTrue(response.toString(), response.getBoolean("ok"))
        return response.getJSONObject("result")
    }
    private fun error(code: String, response: JSONObject) {
        assertFalse(response.toString(), response.getBoolean("ok"))
        assertEquals(code, response.getJSONObject("error").getString("code"))
    }
    private fun importArgs(source: File, name: String = "sample") =
        objectOf("name" to name, "contentType" to "application/octet-stream", "sourcePath" to source.absolutePath)

    @Test fun rejectsNonJsonEscapesAndRawControlsBeforeOpeningRepository() = inRepository { root ->
        val engine = RepositoryEngine(root, context)
        val actor = json("principalId" to "owner", "capabilities" to JSONArray(capabilities))
        for (text in listOf("bad\\q", "bad\tcontrol")) {
            error("InvalidArgument", JSONObject(engine.execute(actor, """{"op":"health","args":{"ignored":"$text"}}""")))
            assertFalse(File(root, "metadata.sqlite3").exists())
        }
    }

    @Test fun currentPolicyControlsHistoricalReadsAndCollectionMembership() = inRepository { root ->
        val source = File(root, "source").apply { writeText("original") }
        val item = result(call(root, "createItem", importArgs(source)))
        val itemId = item.getString("id")
        val oldVersion = objectOf("versionId" to item.getString("currentVersionId"))
        val itemArgs = objectOf("itemId" to itemId)
        val collection = result(call(root, "createCollection", objectOf("name" to "shared"), "reader"))
        val collectionArgs = objectOf("collectionId" to collection.getString("id"))
        val membership = objectOf("collectionId" to collection.getString("id"), "itemId" to itemId, "expectedRevision" to 1)
        error("PermissionDenied", call(root, "readVersion", oldVersion, "reader"))
        error("PermissionDenied", call(root, "addToCollection", membership, "reader"))
        val grant = objectOf("itemId" to itemId, "expectedRevision" to 1, "readers" to JSONArray(listOf("reader", "z", "reader")))
        val policy = result(call(root, "setAccessPolicy", grant))
        assertEquals("[\"reader\",\"z\"]", policy.getJSONArray("readers").toString())
        val read = result(call(root, "readVersion", oldVersion, "reader"))
        assertEquals("original", File(read.getString("path")).readText())
        assertEquals(1L, result(call(root, "getItem", itemArgs, "reader")).getLong("revision"))
        assertEquals(2L, result(call(root, "addToCollection", membership, "reader")).getLong("revision"))
        assertEquals(1, result(call(root, "listCollectionItems", collectionArgs, "reader")).getJSONArray("items").length())
        error("PermissionDenied", call(root, "getItem", itemArgs, "reader", emptyArray()))
        source.writeText("next")
        result(call(root, "createVersion", objectOf("itemId" to itemId, "expectedRevision" to 1, "sourcePath" to source.absolutePath)))
        result(call(root, "setAccessPolicy", objectOf("itemId" to itemId, "expectedRevision" to 2, "readers" to JSONArray())))
        error("PermissionDenied", call(root, "readVersion", oldVersion, "reader"))
        assertEquals(0, result(call(root, "listItems", principal = "reader")).getJSONArray("items").length())
        assertEquals(0, result(call(root, "listCollectionItems", collectionArgs, "reader")).getJSONArray("items").length())
        assertEquals("original", File(result(call(root, "readVersion", oldVersion)).getString("path")).readText())
        SQLiteDatabase.openDatabase(File(root, "metadata.sqlite3").path, null, SQLiteDatabase.OPEN_READONLY).use { db ->
            db.rawQuery("SELECT revision FROM audit ORDER BY revision", null).use { audit ->
                assertEquals(2, audit.count)
                assertTrue(audit.moveToFirst()); assertEquals(2L, audit.getLong(0))
                assertTrue(audit.moveToNext()); assertEquals(3L, audit.getLong(0))
            }
        }
    }

    @Test fun failedIngestAndCorruptDedupNeverPublishMetadata() = inRepository { root ->
        val source = File(root, "source")
        val before = result(call(root, "health"))
        error("IoError", call(root, "createItem", importArgs(source)))
        assertEquals(before.toString(), result(call(root, "health")).toString())
        source.writeText("original")
        val item = result(call(root, "createItem", importArgs(source)))
        val blob = File(root, "blobs/${item.getJSONObject("attributes").getString("sha256")}")
        assertEquals("original", blob.readText())
        blob.writeText("tampered")
        error("IntegrityError", call(root, "readVersion", objectOf("versionId" to item.getString("currentVersionId"))))
        error("IntegrityError", call(root, "createItem", importArgs(source)))
        assertEquals("tampered", blob.readText())
        assertTrue(File(root, "staging").listFiles()!!.isEmpty())
        val after = result(call(root, "health"))
        assertEquals(1L, after.getLong("itemCount")); assertEquals(1L, after.getLong("versionCount"))
        assertEquals(before.getString("deviceId"), after.getString("deviceId"))
        assertEquals(before.getString("dataStoreId"), after.getString("dataStoreId"))
    }

    @Test fun independentConnectionsSerializeCompetingRevisions() = inRepository { root ->
        val source = File(root, "source").apply { writeText("version") }
        val item = result(call(root, "createItem", importArgs(source)))
        val pool = Executors.newFixedThreadPool(2)
        val start = CountDownLatch(1)
        try {
            val requests = (1..2).map {
                pool.submit<JSONObject> {
                    assertTrue(start.await(5, TimeUnit.SECONDS))
                    call(root, "renameItem", objectOf("itemId" to item.getString("id"), "name" to "winner $it", "expectedRevision" to 1))
                }
            }
            start.countDown()
            val (accepted, rejected) = requests.map { it.get(15, TimeUnit.SECONDS) }.partition { it.getBoolean("ok") }
            assertEquals(1, accepted.size); assertEquals(1, rejected.size)
            error("RevisionConflict", rejected.single())
            val saved = result(call(root, "getItem", objectOf("itemId" to item.getString("id"))))
            assertEquals(result(accepted.single()).toString(), saved.toString())
            assertEquals(2L, saved.getLong("revision"))
        } finally { pool.shutdownNow() }
    }

    @Test fun failedMetadataCommitKeepsOnlyUnreferencedVerifiedBlob() = inRepository { root ->
        val source = File(root, "source").apply { writeText("published before failure") }
        val before = result(call(root, "health"))
        val dbFile = File(root, "metadata.sqlite3")
        fun sql(statement: String): Unit = SQLiteDatabase.openDatabase(dbFile.path, null, SQLiteDatabase.OPEN_READWRITE).use {
            it.execSQL(statement)
        }
        // Fail after the actual blob rename and the first two real metadata writes.
        sql("CREATE TRIGGER reject_version BEFORE INSERT ON versions BEGIN SELECT RAISE(ABORT,'fixture rejection'); END")
        error("InternalError", call(root, "createItem", importArgs(source)))
        assertEquals(before.toString(), result(call(root, "health")).toString())
        assertEquals(0, result(call(root, "listItems")).getJSONArray("items").length())
        SQLiteDatabase.openDatabase(dbFile.path, null, SQLiteDatabase.OPEN_READONLY).use { db ->
            db.rawQuery("SELECT COUNT(*) FROM policies", null).use { rows ->
                assertTrue(rows.moveToFirst()); assertEquals(0L, rows.getLong(0))
            }
        }
        val orphan = File(root, "blobs").listFiles()!!.single()
        assertEquals(source.readText(), orphan.readText())
        assertTrue(File(root, "staging").listFiles()!!.isEmpty())
        sql("DROP TRIGGER reject_version")
        val item = result(call(root, "createItem", importArgs(source)))
        assertEquals(orphan.name, item.getJSONObject("attributes").getString("sha256"))
        assertEquals(orphan, File(root, "blobs").listFiles()!!.single())
    }

    @Test fun listingBudgetAndRecordCapApplyOnlyAfterPolicyFiltering() = inRepository { root ->
        val source = File(root, "source").apply { writeText("shared fixture content") }
        val item = result(call(root, "createItem", importArgs(source)))
        val hash = item.getJSONObject("attributes").getString("sha256")
        SQLiteDatabase.openDatabase(File(root, "metadata.sqlite3").path, null, SQLiteDatabase.OPEN_READWRITE).use { db ->
            db.beginTransaction()
            try {
                db.execSQL("INSERT INTO policies VALUES ('hidden','owner',1,'[]'), ('shared','owner',1,'[\"reader\"]')")
                for (index in 0 until 1_112) {
                    val id = index.toString().padStart(4, '0')
                    val visible = index >= 550
                    val name = if (index < 1_052) "short" else "🙂é\\/".repeat(100)
                    val time = if (visible) "2001-01-01T00:00:00.000Z" else "2000-01-01T00:00:00.000Z"
                    db.execSQL("INSERT INTO items VALUES (?,?,'text/plain',1,?,?,?,?)", arrayOf(id, name, "v$id", if (visible) "shared" else "hidden", time, time))
                    db.execSQL("INSERT INTO versions VALUES (?,?,?,1,?)", arrayOf("v$id", id, hash, time))
                }
                db.setTransactionSuccessful()
            } finally { db.endTransaction() }
        }
        val first = result(call(root, "listItems", principal = "reader"))
        val records = first.getJSONArray("items")
        assertEquals(500, records.length())
        assertEquals("0550", records.getJSONObject(0).getString("id"))
        assertEquals("1049", records.getJSONObject(499).getString("id"))
        assertTrue(first.getBoolean("hasMore"))
        SQLiteDatabase.openDatabase(File(root, "metadata.sqlite3").path, null, SQLiteDatabase.OPEN_READWRITE).use { db ->
            db.execSQL("UPDATE items SET name=? WHERE policy_id='shared'", arrayOf("🙂é\\/".repeat(100)))
        }
        val response = call(root, "listItems", principal = "reader")
        val bounded = result(response)
        assertTrue(bounded.getBoolean("hasMore"))
        assertTrue(bounded.getJSONArray("items").length() in 1..499)
        // The fixture's org.json re-encoding may add slash escapes (unlike the engine).
        val raw = RepositoryEngine(root, context).execute(json("principalId" to "reader", "capabilities" to JSONArray(capabilities)), json("op" to "listItems", "args" to JSONObject()))
        assertTrue(raw.toByteArray().size in (398 * 1024)..(400 * 1024))
    }
}
