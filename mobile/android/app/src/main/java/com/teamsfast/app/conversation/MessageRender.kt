package com.teamsfast.app.conversation

import com.teamsfast.core.html.MessageDocument
import com.teamsfast.core.html.MessageSanitizer
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.MessageAttachment
import com.teamsfast.core.model.MessageKind
import com.teamsfast.core.model.PeopleDirectory
import com.teamsfast.core.model.ReactionChip
import com.teamsfast.core.model.ReactionSummary
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive

/** A quoted message (Teams `messageReference` attachment) shown above a reply. */
data class QuotedMessage(val sender: String?, val preview: String)

/**
 * Everything a message row shows that is expensive to compute: the sanitized document, its plain text, the quote, the other attachments
 * and the reaction chips. Immutable and Android-free, built off the main thread. [source] is the message it was built from.
 */
class MessageRender(
    val source: ChatMessage,
    val document: MessageDocument,
    val plainText: String,
    val quote: QuotedMessage?,
    val attachments: List<MessageAttachment>,
    val chips: List<ReactionChip>,
) {
    companion object {
        const val DELETED_TEXT = "This message has been deleted."
        const val SYSTEM_TEXT = "Chat event (members or settings changed)"

        fun build(m: ChatMessage, myUserId: String?, people: PeopleDirectory?): MessageRender {
            val chips = ReactionSummary.build(m.reactions, myUserId, people)
            return when {
                m.isDeleted -> MessageRender(m, MessageSanitizer.fromPlainText(DELETED_TEXT), "", null, emptyList(), emptyList())
                m.kind == MessageKind.SystemEvent -> {
                    val text = MessageSanitizer.toPlainText(m.bodyContent, m.bodyContentType).ifBlank { SYSTEM_TEXT }
                    val doc = MessageSanitizer.fromPlainText(text)
                    MessageRender(m, doc, doc.toPlainText(), null, emptyList(), emptyList())
                }
                else -> {
                    val doc = MessageSanitizer.sanitize(m.bodyContent, m.bodyContentType)
                    val quote = m.attachments.firstOrNull { it.contentType == "messageReference" }?.let(::parseQuote)
                    val others = m.attachments.filter { it.contentType != "messageReference" }
                    MessageRender(m, doc, doc.toPlainText(), quote, others, chips)
                }
            }
        }

        /** The content of a messageReference attachment is JSON with messagePreview and messageSender.user.displayName. */
        fun parseQuote(a: MessageAttachment): QuotedMessage? {
            val content = a.content ?: return QuotedMessage(null, "Quoted message")
            return try {
                val root: JsonObject = Json.parseToJsonElement(content).jsonObject
                val preview = root["messagePreview"]?.jsonPrimitive?.content?.trim().orEmpty()
                val sender = root["messageSender"]?.jsonObject?.get("user")?.let { (it as? JsonObject)?.get("displayName")?.jsonPrimitive?.content }
                QuotedMessage(sender, preview.ifEmpty { "Quoted message" })
            } catch (_: Exception) {
                QuotedMessage(null, "Quoted message")
            }
        }
    }
}
