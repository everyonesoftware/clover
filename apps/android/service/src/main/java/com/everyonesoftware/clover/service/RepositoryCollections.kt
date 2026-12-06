package com.everyonesoftware.clover.service

import android.database.Cursor
import org.json.JSONObject

private const val FIELDS = "id,name,revision,created"

private fun collectionRecord(row: Cursor): JSONObject = repositoryObject(
    "id" to row.getString(0), "name" to row.getString(1), "revision" to row.getLong(2), "createdAt" to row.getString(3))

private fun RepositoryStore.collection(actor: RepositoryActor, id: String): JSONObject =
    one("SELECT $FIELDS,owner FROM collections WHERE id=?", id) { row ->
        if (row.getString(4) != actor.principal) repositoryFail("PermissionDenied", "collection is private")
        collectionRecord(row)
    } ?: repositoryFail("NotFound", "collection not found")

internal fun RepositoryStore.collections(actor: RepositoryActor, op: String, args: JSONObject): JSONObject = when (op) {
    "createCollection" -> {
        actor.requireCapability("manageCollections")
        val id = repositoryId()
        write("INSERT INTO collections VALUES (?, ?, ?, 1, ?)", id, args.requiredText("name"), actor.principal, now())
        collection(actor, id)
    }
    "listCollections" -> {
        actor.requireCapability("readItems")
        query("SELECT $FIELDS FROM collections WHERE owner=? ORDER BY created,id LIMIT 501", actor.principal) { row ->
            repositoryList("collections", generateSequence { if (row.moveToNext()) collectionRecord(row) else null })
        }
    }
    "listCollectionItems" -> {
        actor.requireCapability("readItems")
        val id = args.requiredText("collectionId")
        collection(actor, id)
        visibleItems(actor, id)
    }
    "addToCollection", "removeFromCollection", "deleteCollection" -> {
        actor.requireCapability("manageCollections")
        val id = args.requiredText("collectionId")
        args.checkRevision(collection(actor, id).getLong("revision"))
        if (op == "deleteCollection") {
            write("DELETE FROM collections WHERE id=?", id)
            repositoryObject("deleted" to true)
        } else {
            val item = args.requiredText("itemId")
            if (op == "addToCollection") {
                actor.requireCapability("readItems")
                authorize(actor, item)
                write("INSERT OR IGNORE INTO memberships VALUES (?, ?)", id, item)
            } else {
                write("DELETE FROM memberships WHERE collection_id=? AND item_id=?", id, item)
            }
            write("UPDATE collections SET revision=revision+1 WHERE id=?", id)
            collection(actor, id)
        }
    }
    else -> repositoryFail("UnsupportedOperation", "operation not supported")
}
