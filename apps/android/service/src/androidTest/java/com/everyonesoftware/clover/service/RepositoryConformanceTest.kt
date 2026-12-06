package com.everyonesoftware.clover.service

import androidx.test.platform.app.InstrumentationRegistry
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File
import java.io.ByteArrayInputStream
import java.util.UUID
import java.util.zip.GZIPInputStream
import android.util.Base64

class RepositoryConformanceTest {
    @Test fun runsSharedRepositoryVectors() {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val app = instrumentation.targetContext
        val fixture = instrumentation.context.assets.open("repository/repository-vectors.json").bufferedReader()
            .use { JSONObject(it.readText()) }
        val actors = fixture.getJSONObject("actors")
        val vectors = fixture.getJSONArray("cases")
        assertTrue(vectors.length() > 0)
        for (index in 0 until vectors.length()) {
            val vector = vectors.getJSONObject(index)
            val root = File(app.cacheDir, "repository-conformance-${UUID.randomUUID()}")
            check(root.mkdir())
            val variables = mutableMapOf("root" to root.absolutePath)
            try {
                var engine = RepositoryEngine(root, app)
                val steps = vector.getJSONArray("steps")
                for (stepIndex in 0 until steps.length()) {
                    val step = steps.getJSONObject(stepIndex)
                    val where = "${vector.getString("name")} step ${stepIndex + 1}"
                    when {
                        step.has("seed") -> {
                            val files = step.getJSONObject("seed")
                            for (name in files.keys()) {
                                val file = fixtureFile(root, File(root, name).path)
                                check(!file.exists())
                                file.parentFile?.mkdirs()
                                val bytes = Base64.decode(files.getString(name), Base64.DEFAULT)
                                GZIPInputStream(ByteArrayInputStream(bytes)).use { input ->
                                    file.outputStream().use { output -> input.copyTo(output) }
                                }
                            }
                        }
                        step.has("write") -> fixtureFile(root, expand(step.getString("write"), variables) as String)
                            .writeText(step.getString("text"))
                        step.has("file") -> assertEquals(where, step.getString("text"),
                            fixtureFile(root, expand(step.getString("file"), variables) as String).readText())
                        step.has("different") -> {
                            val pair = expand(step.getJSONArray("different"), variables) as JSONArray
                            assertNotEquals(where, pair.get(0), pair.get(1))
                        }
                        step.optBoolean("reopen") -> engine = RepositoryEngine(root, app)
                        else -> {
                            val op = step.getString("op")
                            val args = expand(step.getJSONObject("args"), variables)
                            val command = JSONObject().put("op", op).put("args", args)
                            val actor = actors.getJSONObject(step.optString("actor", "owner"))
                            repeat(step.optInt("repeat", 1)) {
                                val response = engine.execute(actor.toString(), command.toString())
                                val actual = JSONObject(response)
                                subset(actual, expand(step.getJSONObject("expect"), variables), "$where ($op)")
                                if (step.has("maxBytes")) assertTrue("$where: response exceeds UTF-8 budget",
                                    response.toByteArray(Charsets.UTF_8).size <= step.getInt("maxBytes"))
                                step.optJSONObject("length")?.let { limit ->
                                    val count = actual.getJSONObject("result").getJSONArray(limit.getString("field")).length()
                                    assertTrue("$where: item count is $count", count in limit.getInt("min")..limit.getInt("max"))
                                }
                                step.optJSONObject("capture")?.let { capture ->
                                    for (key in capture.keys()) {
                                        val path = capture.getString(key)
                                        val value = path.split('.').fold(actual as Any) { record, segment ->
                                            (record as JSONObject).get(segment)
                                        }
                                        assertTrue("$where: missing $path", value is String && value.isNotEmpty())
                                        variables[key] = value as String
                                    }
                                }
                            }
                        }
                    }
                }
            } finally { check(root.deleteRecursively()) }
        }
    }

    private fun fixtureFile(root: File, value: String): File = File(value).canonicalFile.also {
        check(it.path.startsWith(root.canonicalPath + File.separator)) { "Fixture escaped its repository" }
    }

    private fun expand(value: Any, variables: Map<String, String>): Any = when (value) {
        is JSONObject -> value.optJSONArray("\$repeat")?.let { it.getString(0).repeat(it.getInt(1)) }
            ?: JSONObject().also { result -> for (key in value.keys()) result.put(key, expand(value.get(key), variables)) }
        is JSONArray -> JSONArray().also { result -> for (i in 0 until value.length()) result.put(expand(value.get(i), variables)) }
        is String -> if (value.startsWith('$')) {
            val parts = value.drop(1).split('/', limit = 2)
            val base = variables.getValue(parts.first())
            if (parts.size == 1) base else File(base, parts[1]).path
        } else value
        else -> value
    }

    private fun subset(actual: Any, expected: Any, where: String) {
        when (expected) {
            is JSONObject -> {
                assertTrue(where, actual is JSONObject)
                val record = actual as JSONObject
                for (key in expected.keys()) {
                    assertTrue("$where.$key missing", record.has(key))
                    subset(record.get(key), expected.get(key), "$where.$key")
                }
            }
            is JSONArray -> {
                assertTrue(where, actual is JSONArray)
                val items = actual as JSONArray
                assertEquals(where, expected.length(), items.length())
                for (i in 0 until expected.length()) subset(items.get(i), expected.get(i), "$where[$i]")
            }
            is Number -> {
                assertTrue(where, actual is Number)
                assertEquals(where, expected.toString(), actual.toString())
            }
            else -> assertEquals(where, expected, actual)
        }
    }
}
