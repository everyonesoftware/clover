package com.everyonesoftware.clover.service

import android.util.JsonReader
import android.util.JsonToken
import org.json.JSONArray
import org.json.JSONObject
import java.io.IOException
import java.io.StringReader

internal class RepositoryError(val code: String, message: String) : Exception(message)

internal fun repositoryFail(code: String, message: String): Nothing = throw RepositoryError(code, message)

internal fun repositoryObject(vararg fields: Pair<String, Any>): JSONObject = JSONObject().apply {
    fields.forEach { (key, value) -> put(key, value) }
}

internal fun JSONObject.requiredText(key: String): String = (opt(key) as? String)?.takeIf { it.isNotEmpty() }
    ?: repositoryFail("InvalidArgument", "$key must be a nonempty string")

internal fun JSONObject.checkRevision(actual: Long) {
    val expected = (opt("expectedRevision") as? Long)?.takeIf { it > 0 }
        ?: repositoryFail("InvalidArgument", "expectedRevision must be a positive integer")
    if (actual != expected) repositoryFail("RevisionConflict", "revision is stale")
}

// Android JSONObject's parser accepts JavaScript extensions and coerces some values.
// Read strict JSON tokens, keeping integer revisions distinct from floating-point numbers.
internal fun repositoryParse(text: String): Any? = try {
    text.checkStringLexemes()
    // A surrounding array lets the framework's strict reader accept any JSON root value.
    JsonReader(StringReader("[$text]")).use { reader ->
        reader.beginArray()
        val value = reader.repositoryValue(0)
        reader.endArray()
        check(reader.peek() == JsonToken.END_DOCUMENT)
        value
    }
} catch (_: IOException) {
    null
} catch (_: IllegalStateException) {
    null
} catch (_: org.json.JSONException) {
    null
} catch (_: IllegalArgumentException) {
    null
}

// Even in strict mode Android's JsonReader accepts raw controls and unknown
// escapes inside strings. Preflight those lexemes before reading the structure.
private fun String.checkStringLexemes() {
    var quoted = false
    var index = 0
    while (index < length) {
        val char = this[index++]
        when {
            char == '"' -> quoted = !quoted
            quoted && char == '\\' -> {
                check(index < length)
                when (this[index++]) {
                    '"', '\\', '/', 'b', 'f', 'n', 'r', 't' -> Unit
                    'u' -> repeat(4) {
                        check(index < length && this[index++] in "0123456789abcdefABCDEF")
                    }
                    else -> error("Invalid JSON escape")
                }
            }
            quoted -> check(char >= ' ')
        }
    }
    check(!quoted)
}

private fun JsonReader.repositoryValue(depth: Int): Any {
    check(depth < 128)
    return when (peek()) {
        JsonToken.BEGIN_OBJECT -> JSONObject().apply {
            beginObject()
            while (hasNext()) put(nextName().validUnicode(), repositoryValue(depth + 1))
            endObject()
        }
        JsonToken.BEGIN_ARRAY -> JSONArray().apply {
            beginArray()
            while (hasNext()) put(repositoryValue(depth + 1))
            endArray()
        }
        JsonToken.NULL -> { nextNull(); JSONObject.NULL }
        JsonToken.STRING -> nextString().validUnicode()
        JsonToken.BOOLEAN -> nextBoolean()
        JsonToken.NUMBER -> nextString().let { it.toLongOrNull() ?: it.toDouble().also { value -> check(value.isFinite()) } }
        else -> error("Expected a JSON value")
    }
}

private fun String.validUnicode(): String {
    var index = 0
    while (index < length) {
        val char = this[index++]
        if (char.isHighSurrogate()) check(index < length && this[index++].isLowSurrogate())
        else check(!char.isLowSurrogate())
    }
    return this
}

// Use the same minimal escaping as the old engine, notably no escaping of '/'.
// The listing budget is computed with the exact serializer used for its response.
internal fun repositoryEncode(value: Any): String = buildString { appendJson(value) }

private fun StringBuilder.appendJson(value: Any) {
    when (value) {
        is JSONObject -> {
            append('{')
            val keys = value.keys()
            while (keys.hasNext()) {
                val key = keys.next()
                appendJson(key); append(':'); appendJson(value.get(key))
                if (keys.hasNext()) append(',')
            }
            append('}')
        }
        is JSONArray -> {
            append('[')
            for (index in 0 until value.length()) {
                if (index != 0) append(',')
                appendJson(value.get(index))
            }
            append(']')
        }
        is String -> {
            append('"')
            for (char in value) when (char) {
                '"' -> append("\\\"")
                '\\' -> append("\\\\")
                '\b' -> append("\\b")
                '\u000c' -> append("\\f")
                '\n' -> append("\\n")
                '\r' -> append("\\r")
                '\t' -> append("\\t")
                in '\u0000'..'\u001f' -> append("\\u00").append(char.code.toString(16).padStart(2, '0'))
                else -> append(char)
            }
            append('"')
        }
        is Number, is Boolean -> append(value)
        JSONObject.NULL -> append("null")
        else -> error("Unexpected repository JSON value")
    }
}

internal fun repositorySuccess(result: JSONObject): JSONObject = repositoryObject("ok" to true, "result" to result)

internal fun repositoryList(field: String, records: Sequence<JSONObject>): JSONObject {
    val entries = JSONArray()
    val page = repositoryObject(field to entries, "hasMore" to false)
    // false is one byte longer than true, as in the schema-1 engine.
    var remaining = 400 * 1024 - repositoryEncode(repositorySuccess(page)).toByteArray(Charsets.UTF_8).size
    for (record in records) {
        val separator = if (entries.length() == 0) 0 else 1
        val size = repositoryEncode(record).toByteArray(Charsets.UTF_8).size + separator
        if (entries.length() == 500 || size > remaining) return page.put("hasMore", true)
        entries.put(record)
        remaining -= size
    }
    return page
}
