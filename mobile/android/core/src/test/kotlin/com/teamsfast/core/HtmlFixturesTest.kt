package com.teamsfast.core

import com.teamsfast.core.html.AttachmentRefBlock
import com.teamsfast.core.html.CodeBlock
import com.teamsfast.core.html.HeadingBlock
import com.teamsfast.core.html.ImageInline
import com.teamsfast.core.html.LineBreakInline
import com.teamsfast.core.html.LinkInline
import com.teamsfast.core.html.ListBlock
import com.teamsfast.core.html.MentionInline
import com.teamsfast.core.html.MessageBlock
import com.teamsfast.core.html.MessageDocument
import com.teamsfast.core.html.MessageInline
import com.teamsfast.core.html.MessageSanitizer
import com.teamsfast.core.html.ParagraphBlock
import com.teamsfast.core.html.QuoteBlock
import com.teamsfast.core.html.RuleBlock
import com.teamsfast.core.html.TableBlock
import com.teamsfast.core.html.TextInline
import com.teamsfast.core.html.TextStyle
import com.teamsfast.core.html.UrlPolicy
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.put
import org.junit.Assert.assertEquals
import org.junit.Test
import org.junit.runner.RunWith
import org.junit.runners.Parameterized

private fun inlineJson(i: MessageInline): JsonElement = when (i) {
    is TextInline -> buildJsonObject { put("type", "text"); put("text", i.text); put("style", JsonArray(TextStyle.names(i.style).map(::JsonPrimitive))) }
    is LinkInline -> buildJsonObject { put("type", "link"); put("text", i.text); put("url", i.target.text); put("style", JsonArray(TextStyle.names(i.style).map(::JsonPrimitive))) }
    is MentionInline -> buildJsonObject { put("type", "mention"); put("id", i.id); put("text", i.text) }
    LineBreakInline -> buildJsonObject { put("type", "lineBreak") }
    is ImageInline -> buildJsonObject {
        put("type", "image"); put("src", i.source.text); put("alt", jstr(i.alt))
        put("width", i.width?.let(::JsonPrimitive) ?: JsonNull); put("height", i.height?.let(::JsonPrimitive) ?: JsonNull)
        put("requiresAuthentication", i.requiresAuthentication)
    }
}

private fun inlines(list: List<MessageInline>) = JsonArray(list.map(::inlineJson))

private fun blockJson(b: MessageBlock): JsonElement = when (b) {
    is ParagraphBlock -> buildJsonObject { put("type", "paragraph"); put("inlines", inlines(b.inlines)) }
    is HeadingBlock -> buildJsonObject { put("type", "heading"); put("level", b.level); put("inlines", inlines(b.inlines)) }
    is QuoteBlock -> buildJsonObject { put("type", "quote"); put("blocks", JsonArray(b.blocks.map(::blockJson))) }
    is CodeBlock -> buildJsonObject { put("type", "code"); put("text", b.text) }
    is ListBlock -> buildJsonObject {
        put("type", "list"); put("ordered", b.ordered)
        put("items", JsonArray(b.items.map { item -> JsonArray(item.map(::blockJson)) }))
    }
    is TableBlock -> buildJsonObject { put("type", "table"); put("rows", JsonArray(b.rows.map { row -> JsonArray(row.map(::inlines)) })) }
    RuleBlock -> buildJsonObject { put("type", "rule") }
    is AttachmentRefBlock -> buildJsonObject { put("type", "attachment"); put("id", b.attachmentId) }
}

fun documentJson(doc: MessageDocument): JsonObject = buildJsonObject {
    put("blocks", JsonArray(doc.blocks.map(::blockJson)))
    put("plainText", doc.toPlainText())
}

/** Every case of mobile/fixtures/sanitizer.json. */
@RunWith(Parameterized::class)
class SanitizerFixtureTest(private val case: FixtureCase) {
    companion object {
        @JvmStatic
        @Parameterized.Parameters(name = "{0}")
        fun cases(): List<FixtureCase> = Fixtures.cases("sanitizer")
    }

    @Test
    fun matches_desktop_output() {
        val doc = MessageSanitizer.sanitize(case.input["content"].str(), case.input["contentType"].str())
        assertEquals(case.name, case.expected, documentJson(doc))
    }
}

/** Every case of mobile/fixtures/url-policy.json. */
@RunWith(Parameterized::class)
class UrlPolicyFixtureTest(private val case: FixtureCase) {
    companion object {
        @JvmStatic
        @Parameterized.Parameters(name = "{0}")
        fun cases(): List<FixtureCase> = Fixtures.cases("url-policy")
    }

    @Test
    fun matches_desktop_output() {
        val input = case.input
        val actual: JsonObject = when (val fn = input["function"].str()) {
            "safeLink" -> {
                val uri = UrlPolicy.tryGetSafeLink(input["href"].str())
                buildJsonObject { put("safe", uri != null); put("uri", jstr(uri?.text)) }
            }
            "imageSource" -> {
                val src = UrlPolicy.tryGetImageSource(input["src"].str())
                buildJsonObject {
                    put("ok", src != null); put("uri", jstr(src?.uri?.text)); put("requiresAuthentication", src?.requiresAuthentication ?: false)
                }
            }
            "findUrls" -> buildJsonObject {
                put(
                    "matches",
                    JsonArray(
                        UrlPolicy.findUrls(input["text"].str()!!).map {
                            buildJsonObject { put("index", it.index); put("text", it.text); put("uri", it.uri.text) }
                        },
                    ),
                )
            }
            "sanitizeFileName" -> buildJsonObject { put("result", UrlPolicy.sanitizeFileName(input["name"].str())) }
            else -> error("unknown function $fn")
        }
        assertEquals(case.name, case.expected, actual)
    }
}
