package com.teamsfast.core.text

import com.teamsfast.core.html.MessageDocument
import com.teamsfast.core.html.MessageSanitizer
import com.teamsfast.core.html.QuoteBlock

/** Single-line plain text for chat list previews and notifications, built on the sanitizer (reply quotes are skipped). */
object PlainText {
    private val spaces = Regex("""\s+""")

    fun fromBody(content: String?, contentType: String?): String {
        if (content.isNullOrEmpty()) return ""
        val doc = MessageSanitizer.sanitize(content, contentType)
        val withoutQuotes = MessageDocument(doc.blocks.filter { it !is QuoteBlock })
        val text = withoutQuotes.toPlainText().ifEmpty { doc.toPlainText() }
        return spaces.replace(text, " ").trim()
    }

    fun truncate(text: String, max: Int): String =
        if (text.length <= max) text else text.take(max - 1).trimEnd() + "…"
}
