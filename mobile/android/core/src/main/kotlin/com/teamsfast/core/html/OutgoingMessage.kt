package com.teamsfast.core.html

/** A user mention inside composer text: the exact text span `@{DisplayName}` starting at [start]. */
data class ComposerMention(val start: Int, val length: Int, val userId: String, val displayName: String)

/** Reference to a message being replied to (rendered as a quote in the body; see GRAPH_API_MATRIX.md for the limitation). */
data class ReplyQuote(val messageId: String, val senderName: String, val previewText: String)

data class OutgoingMention(val id: Int, val mentionText: String, val userId: String, val displayName: String)

data class OutgoingMessage(val html: String, val mentions: List<OutgoingMention>)

/** Builds Graph chatMessage HTML from composer plain text. All user text is HTML-encoded. Port of the desktop `OutgoingMessageBuilder`. */
object OutgoingMessageBuilder {
    const val MAX_QUOTE_PREVIEW = 200

    fun build(text: String, mentions: List<ComposerMention>? = null, reply: ReplyQuote? = null): OutgoingMessage {
        val normalized = text.replace("\r\n", "\n").trim()
        val sb = StringBuilder()
        val outMentions = ArrayList<OutgoingMention>()

        if (reply != null) {
            val preview = if (reply.previewText.length > MAX_QUOTE_PREVIEW) reply.previewText.substring(0, MAX_QUOTE_PREVIEW) + "…" else reply.previewText
            sb.append("<blockquote><strong>")
                .append(encode(reply.senderName))
                .append("</strong><br>")
                .append(encode(preview).replace("\n", "<br>"))
                .append("</blockquote>")
        }

        val ordered = (mentions ?: emptyList())
            .filter { it.start >= 0 && it.length > 0 && it.start + it.length <= normalized.length }
            .sortedBy { it.start }

        sb.append("<p>")
        var pos = 0
        for (m in ordered) {
            if (m.start < pos) continue // overlapping, ignore
            appendText(sb, normalized.substring(pos, m.start))
            val id = outMentions.size
            sb.append("<at id=\"").append(id).append("\">").append(encode(m.displayName)).append("</at>")
            outMentions += OutgoingMention(id, m.displayName, m.userId, m.displayName)
            pos = m.start + m.length
        }
        appendText(sb, normalized.substring(pos))
        sb.append("</p>")
        return OutgoingMessage(sb.toString(), outMentions)
    }

    /**
     * Finds `@DisplayName` spans of the people picked in the composer. Longer names win over their prefixes; spans never overlap.
     * [picked] are (userId, displayName) pairs.
     */
    fun locateMentions(text: String, picked: List<Pair<String, String>>): List<ComposerMention> {
        val result = ArrayList<ComposerMention>()
        val candidates = picked.distinctBy { it.first.lowercase() }.sortedByDescending { it.second.length }
        for ((userId, name) in candidates) {
            if (name.isBlank()) continue
            val token = "@$name"
            var from = 0
            while (true) {
                val idx = text.indexOf(token, from, ignoreCase = false)
                if (idx < 0) break
                val end = idx + token.length
                if (result.none { idx < it.start + it.length && end > it.start }) {
                    result += ComposerMention(idx, token.length, userId, name)
                }
                from = end
            }
        }
        return result.sortedBy { it.start }
    }

    private fun appendText(sb: StringBuilder, segment: String) {
        var pos = 0
        for (url in UrlPolicy.findUrls(segment)) {
            appendEncoded(sb, segment.substring(pos, url.index))
            sb.append("<a href=\"").append(encode(url.uri.text)).append("\">").append(encode(url.text)).append("</a>")
            pos = url.index + url.text.length
        }
        appendEncoded(sb, segment.substring(pos))
    }

    private fun appendEncoded(sb: StringBuilder, s: String) {
        sb.append(encode(s).replace("\n", "<br>"))
    }

    fun encode(s: String): String {
        val sb = StringBuilder(s.length + 8)
        for (c in s) {
            when (c) {
                '<' -> sb.append("&lt;")
                '>' -> sb.append("&gt;")
                '&' -> sb.append("&amp;")
                '"' -> sb.append("&quot;")
                '\'' -> sb.append("&#39;")
                else -> sb.append(c)
            }
        }
        return sb.toString()
    }
}
