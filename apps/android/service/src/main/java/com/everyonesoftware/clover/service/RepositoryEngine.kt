package com.everyonesoftware.clover.service

import android.content.Context
import android.database.Cursor
import android.database.sqlite.SQLiteDatabase
import android.os.Build
import android.system.ErrnoException
import org.json.JSONObject
import java.io.File
import java.io.IOException
import java.util.UUID

/** Service-private operations. Only the Binder host supplies actors and source paths. */
internal class RepositoryEngine(private val root: File, private val context: Context) {
    fun execute(actorJson: String, commandJson: String): String = try {
        val actor = RepositoryActor.parse(actorJson)
        val parsed = repositoryParse(commandJson) ?: repositoryFail("InvalidArgument", "invalid command JSON")
        val command = parsed as? JSONObject ?: JSONObject()
        val op = command.requiredText("op")
        val args = command.optJSONObject("args") ?: repositoryFail("InvalidArgument", "args must be an object")
        repositoryEncode(repositorySuccess(withDatabase { dispatch(actor, op, args) }))
    } catch (error: RepositoryError) {
        failure(error.code, error)
    } catch (error: IOException) {
        failure("IoError", error)
    } catch (error: ErrnoException) {
        failure("IoError", error)
    } catch (error: Exception) {
        failure("InternalError", error)
    }

    private fun failure(code: String, error: Exception): String = repositoryEncode(repositoryObject(
        "ok" to false, "error" to repositoryObject("code" to code, "message" to (error.message ?: "repository operation failed"))))

    private fun withDatabase(operation: RepositoryStore.() -> JSONObject): JSONObject {
        RepositoryBlobs.prepare(root)
        val flags = SQLiteDatabase.CREATE_IF_NECESSARY or SQLiteDatabase.ENABLE_WRITE_AHEAD_LOGGING or SQLiteDatabase.NO_LOCALIZED_COLLATORS
        // The framework's default corruption handler deletes the database. Keep it for recovery.
        val dbFile = File(root, "metadata.sqlite3")
        val database = if (Build.VERSION.SDK_INT >= 28) {
            val params = SQLiteDatabase.OpenParams.Builder().setOpenFlags(flags).setErrorHandler { _ -> }
                .setSynchronousMode("FULL").build()
            SQLiteDatabase.openDatabase(dbFile, params)
        } else {
            SQLiteDatabase.openDatabase(dbFile.path, null, flags) { _ -> }
        }
        database.use {
            database.setForeignKeyConstraintsEnabled(true)
            database.compileStatement("PRAGMA busy_timeout=10000").use { check(it.simpleQueryForLong() == 10_000L) }
            if (Build.VERSION.SDK_INT < 28) database.execSQL("PRAGMA synchronous=FULL")
            if (database.version != SCHEMA_VERSION) {
                database.transaction {
                    when (version) {
                        SCHEMA_VERSION -> Unit // another opener already bootstrapped
                        0 -> initialize()
                        else -> repositoryFail("InternalError", "repository schema is newer than this core")
                    }
                }
            }
            return database.transaction { RepositoryStore(this, root).operation() }
        }
    }

    private fun SQLiteDatabase.initialize() {
        val sql = context.assets.open("repository/repository-schema.sql").bufferedReader().use { reader ->
            reader.lineSequence().filterNot { it.trimStart().startsWith("--") }.joinToString("\n")
        }
        // The shared schema contains plain CREATE statements, not triggers or quoted semicolons.
        sql.split(';').map(String::trim).filter(String::isNotEmpty).forEach { execSQL(it) }
        for (key in listOf("deviceId", "dataStoreId")) execSQL("INSERT OR IGNORE INTO identity(key,value) VALUES (?,?)", arrayOf(key, repositoryId()))
        version = SCHEMA_VERSION
    }

    private inline fun <T> SQLiteDatabase.transaction(block: SQLiteDatabase.() -> T): T {
        // BEGIN IMMEDIATE, including reads: policy, records and blob verification share one snapshot.
        beginTransactionNonExclusive()
        try {
            // Read back the actual transaction connection's durability/constraint settings.
            compileStatement("PRAGMA synchronous").use { check(it.simpleQueryForLong() == 2L) }
            compileStatement("PRAGMA foreign_keys").use { check(it.simpleQueryForLong() == 1L) }
            compileStatement("PRAGMA journal_mode").use { check(it.simpleQueryForString().equals("wal", ignoreCase = true)) }
            val result = block()
            setTransactionSuccessful()
            return result
        } finally { endTransaction() }
    }

    private companion object { const val SCHEMA_VERSION = 1 }
}

internal fun repositoryId(): String = UUID.randomUUID().toString()

internal class RepositoryActor private constructor(val principal: String, private val capabilities: Set<String>) {
    fun requireCapability(capability: String) {
        if (capability !in capabilities) repositoryFail("PermissionDenied", "missing capability")
    }

    companion object {
        fun parse(json: String): RepositoryActor {
            val value = repositoryParse(json) ?: repositoryFail("InvalidArgument", "invalid actor JSON")
            val actor = value as? JSONObject ?: JSONObject()
            val principal = actor.requiredText("principalId")
            val caps = actor.optJSONArray("capabilities") ?: repositoryFail("PermissionDenied", "missing capabilities")
            return RepositoryActor(principal, (0 until caps.length()).mapTo(mutableSetOf()) {
                caps.opt(it) as? String ?: repositoryFail("InvalidArgument", "invalid capability")
            })
        }
    }
}

/** All helpers operate on the caller's transaction; record reloads never escape its snapshot. */
internal class RepositoryStore(private val db: SQLiteDatabase, val root: File) {
    fun dispatch(actor: RepositoryActor, op: String, args: JSONObject): JSONObject = when (op) {
        "health" -> health(actor)
        "createItem" -> createItem(actor, args)
        "createVersion" -> createVersion(actor, args)
        "listVersions" -> listVersions(actor, args)
        "renameItem" -> renameItem(actor, args)
        "setAccessPolicy" -> setAccess(actor, args)
        "listItems" -> {
            actor.requireCapability("readItems")
            visibleItems(actor, null)
        }
        "getItem" -> {
            actor.requireCapability("readItems")
            val itemId = args.requiredText("itemId")
            authorize(actor, itemId)
            item(itemId)
        }
        "readVersion" -> readVersion(actor, args)
        "createCollection", "listCollections", "listCollectionItems", "addToCollection", "removeFromCollection", "deleteCollection" ->
            collections(actor, op, args)
        else -> repositoryFail("UnsupportedOperation", "operation not supported")
    }

    fun <T> query(sql: String, vararg args: String, read: (Cursor) -> T): T = db.rawQuery(sql, args).use(read)
    fun <T> one(sql: String, vararg args: String, read: (Cursor) -> T): T? = query(sql, *args) { if (it.moveToFirst()) read(it) else null }
    fun write(sql: String, vararg args: Any) { db.execSQL(sql, args) }
    fun now(): String = checkNotNull(one("SELECT strftime('%Y-%m-%dT%H:%M:%fZ','now')") { it.getString(0) })

    private fun health(actor: RepositoryActor): JSONObject {
        actor.requireCapability("readDiagnostics")
        fun identity(key: String) = checkNotNull(one("SELECT value FROM identity WHERE key=?", key) { it.getString(0) })
        return repositoryObject(
            "deviceId" to identity("deviceId"), "dataStoreId" to identity("dataStoreId"),
            "itemCount" to checkNotNull(one("SELECT COUNT(*) FROM items") { it.getLong(0) }),
            "versionCount" to checkNotNull(one("SELECT COUNT(*) FROM versions") { it.getLong(0) }), "status" to "healthy")
    }
}
