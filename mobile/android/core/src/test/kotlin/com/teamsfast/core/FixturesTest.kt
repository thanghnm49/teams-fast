package com.teamsfast.core

import java.io.File
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.int
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Loads every shared test vector in mobile/fixtures and checks its envelope. The ports of the logic
 * (sanitizer, URL policy, folder rules, ...) will assert the vectors' contents in later milestones.
 */
class FixturesTest {
    private val fixturesDir = File(
        System.getProperty("teamsfast.fixturesDir") ?: error("teamsfast.fixturesDir is not set"),
    )

    private fun files(): List<File> =
        fixturesDir.listFiles { f -> f.extension == "json" }.orEmpty().sortedBy { it.name }

    @Test
    fun fixtures_exist() {
        assertTrue("No fixtures in $fixturesDir", files().isNotEmpty())
    }

    @Test
    fun every_fixture_parses_and_has_cases() {
        for (file in files()) {
            val root = Json.parseToJsonElement(file.readText(Charsets.UTF_8)).jsonObject
            assertEquals(file.name, file.nameWithoutExtension, root.getValue("area").jsonPrimitive.content)
            assertEquals(file.name, 1, root.getValue("version").jsonPrimitive.int)
            val cases: JsonArray = root.getValue("cases").jsonArray
            assertFalse("${file.name} has no cases", cases.isEmpty())
            val names = HashSet<String>()
            for (case in cases) {
                val obj: JsonObject = case.jsonObject
                val name = obj.getValue("name").jsonPrimitive.content
                assertTrue("${file.name}: duplicate case name $name", names.add(name))
                assertTrue("${file.name}/$name: missing input", "input" in obj)
                assertTrue("${file.name}/$name: missing expected", "expected" in obj)
            }
        }
    }
}
