package com.everyonesoftware.clover.service

import android.database.Cursor
import org.json.JSONArray
import org.json.JSONObject
import java.io.File

private const val ITEM_FIELDS = "i.id,i.name,i.content_type,i.revision,i.current_version,i.policy_id,p.revision,i.created,i.modified,v.bytes,v.sha"
private const val ITEM_JOINS = "FROM items i JOIN policies p ON i.policy_id=p.id JOIN versions v ON v.id=i.current_version"
private const val VERSION_FIELDS = "id,item_id,sha,bytes,created"

internal fun RepositoryStore.item(id: String): JSONObject = one("SELECT $ITEM_FIELDS $ITEM_JOINS WHERE i.id=?", id, read = ::itemRecord)
    ?: repositoryFail("NotFound", "item not found")

private fun itemRecord(row: Cursor): JSONObject = repositoryObject(
    "id" to row.getString(0), "name" to row.getString(1), "contentType" to row.getString(2), "revision" to row.getLong(3),
    "currentVersionId" to row.getString(4), "accessPolicyId" to row.getString(5), "accessPolicyRevision" to row.getLong(6),
    "createdAt" to row.getString(7), "modifiedAt" to row.getString(8),
    "attributes" to repositoryObject("byteLength" to row.getLong(9), "sha256" to row.getString(10)), "properties" to JSONObject())

private fun versionRecord(row: Cursor): JSONObject = repositoryObject(
    "id" to row.getString(0), "itemId" to row.getString(1), "sha256" to row.getString(2),
    "byteLength" to row.getLong(3), "createdAt" to row.getString(4))

private fun includesReader(readers: JSONArray?, principal: String): Boolean =
    readers != null && (0 until readers.length()).any { readers.opt(it) == principal }

internal fun RepositoryStore.authorize(actor: RepositoryActor, id: String, write: Boolean = false): JSONObject {
    val policy = one("SELECT p.id,p.revision,p.owner,p.readers FROM policies p JOIN items i ON i.policy_id=p.id WHERE i.id=?", id) { row ->
        repositoryObject("id" to row.getString(0), "revision" to row.getLong(1), "ownerPrincipalId" to row.getString(2),
            "readers" to (repositoryParse(row.getString(3)) ?: JSONObject.NULL))
    } ?: repositoryFail("NotFound", "item not found")
    if (policy.getString("ownerPrincipalId") != actor.principal && (write || !includesReader(policy.optJSONArray("readers"), actor.principal))) {
        repositoryFail("PermissionDenied", "item policy denies access")
    }
    return policy
}

internal fun RepositoryStore.createItem(actor: RepositoryActor, args: JSONObject): JSONObject {
    actor.requireCapability("createItems")
    val name = args.requiredText("name")
    val type = args.requiredText("contentType")
    val content = RepositoryBlobs.ingest(root, File(args.requiredText("sourcePath")))
    val item = repositoryId()
    val version = repositoryId()
    val policy = repositoryId()
    val time = now()
    write("INSERT INTO policies VALUES (?, ?, 1, '[]')", policy, actor.principal)
    write("INSERT INTO items VALUES (?, ?, ?, 1, ?, ?, ?, ?)", item, name, type, version, policy, time, time)
    write("INSERT INTO versions VALUES (?, ?, ?, ?, ?)", version, item, content.sha, content.bytes, time)
    return item(item)
}

internal fun RepositoryStore.createVersion(actor: RepositoryActor, args: JSONObject): JSONObject {
    actor.requireCapability("createVersions")
    val item = args.requiredText("itemId")
    authorize(actor, item, write = true)
    args.checkRevision(item(item).getLong("revision"))
    val content = RepositoryBlobs.ingest(root, File(args.requiredText("sourcePath")))
    val version = repositoryId()
    val time = now()
    write("INSERT INTO versions VALUES (?, ?, ?, ?, ?)", version, item, content.sha, content.bytes, time)
    write("UPDATE items SET current_version=?,revision=revision+1,modified=? WHERE id=?", version, time, item)
    return item(item)
}

internal fun RepositoryStore.listVersions(actor: RepositoryActor, args: JSONObject): JSONObject {
    actor.requireCapability("readItems")
    val item = args.requiredText("itemId")
    authorize(actor, item)
    return query("SELECT $VERSION_FIELDS FROM versions WHERE item_id=? ORDER BY created,id LIMIT 501", item) { row ->
        repositoryList("versions", generateSequence { if (row.moveToNext()) versionRecord(row) else null })
    }
}

internal fun RepositoryStore.readVersion(actor: RepositoryActor, args: JSONObject): JSONObject {
    actor.requireCapability("readItems")
    val version = one("SELECT $VERSION_FIELDS FROM versions WHERE id=?", args.requiredText("versionId"), read = ::versionRecord)
        ?: repositoryFail("NotFound", "version not found")
    authorize(actor, version.getString("itemId"))
    val sha = version.getString("sha256")
    val bytes = version.getLong("byteLength")
    if (bytes < 0) repositoryFail("IntegrityError", "invalid length")
    val path = RepositoryBlobs.path(root, sha)
    RepositoryBlobs.verify(path, RepositoryBlobs.Content(sha, bytes))
    return repositoryObject("path" to path.path, "version" to version)
}

internal fun RepositoryStore.renameItem(actor: RepositoryActor, args: JSONObject): JSONObject {
    actor.requireCapability("modifyItems")
    val item = args.requiredText("itemId")
    authorize(actor, item, write = true)
    args.checkRevision(item(item).getLong("revision"))
    write("UPDATE items SET name=?,revision=revision+1,modified=? WHERE id=?", args.requiredText("name"), now(), item)
    return item(item)
}

internal fun RepositoryStore.setAccess(actor: RepositoryActor, args: JSONObject): JSONObject {
    actor.requireCapability("manageAccess")
    val policy = authorize(actor, args.requiredText("itemId"), write = true)
    val revision = policy.getLong("revision")
    args.checkRevision(revision)
    val values = args.optJSONArray("readers") ?: repositoryFail("InvalidArgument", "readers must be an array")
    // Rust's BTreeSet orders by UTF-8 (Unicode scalar order), not UTF-16 code units.
    val sorted = sortedSetOf<String>(::comparePrincipals)
    for (index in 0 until values.length()) {
        sorted.add((values.opt(index) as? String)?.takeIf { it.isNotEmpty() }
            ?: repositoryFail("InvalidArgument", "reader must be a nonempty principal"))
    }
    val readers = JSONArray(sorted)
    val readersJson = repositoryEncode(readers)
    val id = policy.getString("id")
    val next = revision + 1
    write("UPDATE policies SET revision=revision+1,readers=? WHERE id=?", readersJson, id)
    write("INSERT INTO audit VALUES (?, ?, ?, ?, ?, ?)", repositoryId(), id, actor.principal, next, readersJson, now())
    return policy.put("revision", next).put("readers", readers)
}

private data class Scan(val join: String, val criteria: String, val key: String, val parameters: List<String>)

internal fun RepositoryStore.visibleItems(actor: RepositoryActor, collection: String?): JSONObject = repositoryList("items", sequence {
    // Android 10 need not provide JSON1. Keyset-scan small SQL windows before the
    // response limit, since private rows must not occupy slots or set hasMore.
    var after: List<String>? = null
    while (true) {
        val (join, criteria, key, parameters) = if (collection == null) {
            val where = if (after == null) "" else "WHERE (i.created,i.id) > (?,?)"
            Scan("", where, "i.created,i.id", after.orEmpty())
        } else {
            val where = if (after == null) "" else " AND i.id > ?"
            Scan("JOIN memberships m ON m.item_id=i.id", "WHERE m.collection_id=?$where", "i.id", listOf(collection) + after.orEmpty())
        }
        val (count, last, records) = query("SELECT $ITEM_FIELDS,p.owner,p.readers $ITEM_JOINS $join $criteria ORDER BY $key LIMIT 32", *parameters.toTypedArray()) { row ->
            val visible = mutableListOf<JSONObject>()
            var count = 0
            var last: List<String>? = null
            while (row.moveToNext()) {
                count++
                last = if (collection == null) listOf(row.getString(7), row.getString(0)) else listOf(row.getString(0))
                if (row.getString(11) == actor.principal || includesReader(repositoryParse(row.getString(12)) as? JSONArray, actor.principal)) {
                    visible.add(itemRecord(row))
                }
            }
            Triple(count, last, visible)
        }
        yieldAll(records)
        if (count < 32) break
        after = checkNotNull(last)
    }
})

private fun comparePrincipals(left: String, right: String): Int {
    var a = 0
    var b = 0
    while (a < left.length && b < right.length) {
        val first = left.codePointAt(a)
        val second = right.codePointAt(b)
        if (first != second) return first.compareTo(second)
        a += Character.charCount(first)
        b += Character.charCount(second)
    }
    return (left.length - a).compareTo(right.length - b)
}
