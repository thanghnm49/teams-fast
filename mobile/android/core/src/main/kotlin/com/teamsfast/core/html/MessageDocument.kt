package com.teamsfast.core.html

/** Inline text styles, combined as bit flags. */
object TextStyle {
    const val NONE = 0
    const val BOLD = 1
    const val ITALIC = 2
    const val UNDERLINE = 4
    const val STRIKE = 8
    const val CODE = 16

    fun has(style: Int, flag: Int): Boolean = style and flag != 0

    /** Flag names in flag order (the fixture format). */
    fun names(style: Int): List<String> = buildList {
        if (has(style, BOLD)) add("bold")
        if (has(style, ITALIC)) add("italic")
        if (has(style, UNDERLINE)) add("underline")
        if (has(style, STRIKE)) add("strike")
        if (has(style, CODE)) add("code")
    }
}

sealed interface MessageInline

data class TextInline(val text: String, val style: Int) : MessageInline

/** [target] is the normalized absolute URL (http, https or mailto). */
data class LinkInline(val text: String, val target: SafeUri, val style: Int) : MessageInline

data class MentionInline(val id: Int, val text: String) : MessageInline

data object LineBreakInline : MessageInline

/** Image reference. [requiresAuthentication] is true for Graph hosted content. */
data class ImageInline(val source: SafeUri, val alt: String?, val width: Int?, val height: Int?, val requiresAuthentication: Boolean) : MessageInline

sealed interface MessageBlock

data class ParagraphBlock(val inlines: List<MessageInline>) : MessageBlock
data class HeadingBlock(val level: Int, val inlines: List<MessageInline>) : MessageBlock
data class QuoteBlock(val blocks: List<MessageBlock>) : MessageBlock
data class CodeBlock(val text: String) : MessageBlock
data class ListBlock(val ordered: Boolean, val items: List<List<MessageBlock>>) : MessageBlock
data class TableBlock(val rows: List<List<List<MessageInline>>>) : MessageBlock
data object RuleBlock : MessageBlock

/** Placeholder for `<attachment id="...">`; resolved against chatMessage.attachments by the renderer. */
data class AttachmentRefBlock(val attachmentId: String) : MessageBlock

/** Sanitized, renderer-agnostic message body. Contains only whitelisted constructs. */
data class MessageDocument(val blocks: List<MessageBlock>) {
    fun toPlainText(): String {
        val sb = StringBuilder()
        for (b in blocks) appendBlock(sb, b)
        return collapseBlankLines(sb.toString()).trim()
    }

    companion object {
        val EMPTY = MessageDocument(emptyList())

        private fun appendBlock(sb: StringBuilder, block: MessageBlock) {
            when (block) {
                is ParagraphBlock -> { appendInlines(sb, block.inlines); sb.append('\n') }
                is HeadingBlock -> { appendInlines(sb, block.inlines); sb.append('\n') }
                is QuoteBlock -> for (inner in block.blocks) { sb.append("> "); appendBlock(sb, inner) }
                is CodeBlock -> sb.append(block.text).append('\n')
                is ListBlock -> {
                    var n = 1
                    for (item in block.items) {
                        sb.append(if (block.ordered) "${n++}. " else "• ")
                        for (inner in item) appendBlock(sb, inner)
                    }
                }
                is TableBlock -> for (row in block.rows) {
                    sb.append(row.joinToString(" | ") { cell -> StringBuilder().also { appendInlines(it, cell) }.toString() })
                    sb.append('\n')
                }
                RuleBlock -> sb.append("—\n")
                is AttachmentRefBlock -> Unit
            }
        }

        private fun appendInlines(sb: StringBuilder, inlines: List<MessageInline>) {
            for (i in inlines) {
                when (i) {
                    is TextInline -> sb.append(i.text)
                    is LinkInline -> sb.append(i.text)
                    is MentionInline -> sb.append('@').append(i.text)
                    LineBreakInline -> sb.append('\n')
                    is ImageInline -> sb.append(if (i.alt.isNullOrBlank()) "[image]" else "[${i.alt}]")
                }
            }
        }

        private val blankLines = Regex("\n{3,}")
        private fun collapseBlankLines(s: String) = blankLines.replace(s, "\n\n")
    }
}
