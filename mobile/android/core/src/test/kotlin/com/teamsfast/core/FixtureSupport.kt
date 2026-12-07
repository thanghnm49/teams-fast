package com.teamsfast.core

import java.io.File
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.doubleOrNull
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive

/** One case of a shared test vector file (mobile/fixtures). */
class FixtureCase(val name: String, val input: JsonObject, val expected: JsonObject) {
    override fun toString(): String = name
}

object Fixtures {
    private val dir = File(System.getProperty("teamsfast.fixturesDir") ?: error("teamsfast.fixturesDir is not set"))

    fun cases(area: String): List<FixtureCase> {
        val root = Json.parseToJsonElement(File(dir, "$area.json").readText(Charsets.UTF_8)).jsonObject
        return root.getValue("cases").jsonArray.map {
            val o = it.jsonObject
            FixtureCase(o.getValue("name").jsonPrimitive.content, o.getValue("input").jsonObject, o.getValue("expected").jsonObject)
        }
    }
}

fun JsonElement?.str(): String? = if (this == null || this is JsonNull) null else jsonPrimitive.contentOrNull
fun JsonElement?.int(): Int? = if (this == null || this is JsonNull) null else jsonPrimitive.intOrNull
fun JsonElement?.bool(): Boolean? = if (this == null || this is JsonNull) null else jsonPrimitive.booleanOrNull
fun JsonElement?.dbl(): Double? = if (this == null || this is JsonNull) null else jsonPrimitive.doubleOrNull
fun JsonElement?.arr(): JsonArray = if (this == null || this is JsonNull) JsonArray(emptyList()) else jsonArray
fun JsonElement?.obj(): JsonObject = this!!.jsonObject
fun jstr(s: String?): JsonElement = if (s == null) JsonNull else JsonPrimitive(s)
