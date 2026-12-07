package com.teamsfast.core.html

/**
 * Converts Teams message HTML into a [MessageDocument] using a strict whitelist.
 * Scripts, styles, frames, forms, embedded objects, event handlers and unsafe URLs are discarded. Port of the desktop `MessageSanitizer`.
 */
object MessageSanitizer {
    private val droppedElements = setOf(
        "script", "style", "iframe", "frame", "frameset", "object", "embed", "applet", "form", "input", "button",
        "select", "option", "textarea", "svg", "math", "template", "noscript", "head", "title", "meta", "link", "base",
        "video", "audio", "source", "track", "canvas", "map", "area", "dialog", "portal", "systemeventmessage",
    )

    private val blockElements = setOf(
        "p", "div", "section", "article", "header", "footer", "main", "aside", "nav", "figure", "figcaption",
        "address", "center", "dl", "dt", "dd", "details", "summary", "body", "html",
    )

    fun sanitize(content: String?, contentType: String?): MessageDocument {
        if (content.isNullOrEmpty()) return MessageDocument.EMPTY
        if (!"html".equals(contentType, ignoreCase = true)) return fromPlainText(content)

        val root = HtmlTreeParser.parse(content)
        val builder = BlockBuilder()
        walk(root.children, TextStyle.NONE, builder, preformatted = false)
        builder.flush()
        return MessageDocument(builder.blocks)
    }

    fun toPlainText(content: String?, contentType: String?): String = sanitize(content, contentType).toPlainText()

    fun fromPlainText(text: String): MessageDocument {
        val blocks = ArrayList<MessageBlock>()
        for (para in text.replace("\r\n", "\n").split("\n\n")) {
            val inlines = ArrayList<MessageInline>()
            val lines = para.split('\n')
            for ((i, line) in lines.withIndex()) {
                if (i > 0) inlines += LineBreakInline
                addAutoLinkedText(inlines, line, TextStyle.NONE)
            }
            if (inlines.isNotEmpty()) blocks += ParagraphBlock(inlines)
        }
        return MessageDocument(blocks)
    }

    private class BlockBuilder {
        val blocks = ArrayList<MessageBlock>()
        var inlines = ArrayList<MessageInline>()

        fun flush() {
            val trimmed = trimInlines(inlines)
            if (trimmed.isNotEmpty()) blocks += ParagraphBlock(trimmed)
            inlines = ArrayList()
        }

        fun takeInlines(): List<MessageInline> {
            val r = trimInlines(inlines)
            inlines = ArrayList()
            return r
        }

        fun addText(raw: String, style: Int, preformatted: Boolean) {
            var text = raw
            if (!preformatted) {
                text = collapseWhitespace(text)
                if (text.isEmpty()) return

                // Avoid leading spaces at the start of a paragraph or after a line break.
                val last = inlines.lastOrNull()
                if (text[0] == ' ' && (last == null || last is LineBreakInline || (last is TextInline && last.text.endsWith(' ')))) {
                    text = text.trimStart(::isWs)
                    if (text.isEmpty()) return
                }
            }
            addAutoLinkedText(inlines, text, style)
        }
    }

    private fun isWs(c: Char) = c.isWhitespaceLike()

    private fun walk(nodes: List<HtmlNode>, style: Int, b: BlockBuilder, preformatted: Boolean) {
        for (node in nodes) {
            val tag = node.tag
            if (tag == null) {
                b.addText(node.text ?: "", style, preformatted)
                continue
            }
            if (tag in droppedElements) continue

            when (tag) {
                "br" -> b.inlines += LineBreakInline
                "b", "strong" -> walk(node.children, style or TextStyle.BOLD, b, preformatted)
                "i", "em", "cite", "dfn" -> walk(node.children, style or TextStyle.ITALIC, b, preformatted)
                "u", "ins" -> walk(node.children, style or TextStyle.UNDERLINE, b, preformatted)
                "s", "strike", "del" -> walk(node.children, style or TextStyle.STRIKE, b, preformatted)
                "code", "kbd", "samp", "tt" -> walk(node.children, style or TextStyle.CODE, b, preformatted)
                "a" -> {
                    val text = collapseWhitespace(node.innerText()).trim(::isWs)
                    val uri = UrlPolicy.tryGetSafeLink(node.attr("href"))
                    if (uri != null) {
                        b.inlines += LinkInline(text.ifEmpty { uri.text }, uri, style)
                    } else {
                        walk(node.children, style, b, preformatted)
                    }
                }
                "at" -> {
                    val id = node.attr("id")?.trim()?.toIntOrNull() ?: 0
                    val text = collapseWhitespace(node.innerText()).trim(::isWs)
                    if (text.isNotEmpty()) b.inlines += MentionInline(id, text)
                }
                "emoji" -> {
                    val alt = node.attr("alt")
                    if (!alt.isNullOrEmpty()) b.inlines += TextInline(alt, style) else walk(node.children, style, b, preformatted)
                }
                "img" -> {
                    val alt = node.attr("alt")
                    val src = UrlPolicy.tryGetImageSource(node.attr("src"))
                    if (src != null) {
                        b.inlines += ImageInline(src.uri, alt, parseDim(node.attr("width")), parseDim(node.attr("height")), src.requiresAuthentication)
                    } else if (!alt.isNullOrBlank()) {
                        b.inlines += TextInline(alt, style)
                    }
                }
                "h1", "h2", "h3", "h4", "h5", "h6" -> {
                    b.flush()
                    walk(node.children, style, b, preformatted)
                    val inl = b.takeInlines()
                    if (inl.isNotEmpty()) b.blocks += HeadingBlock(tag[1] - '0', inl)
                }
                "blockquote" -> {
                    b.flush()
                    val inner = BlockBuilder()
                    walk(node.children, style, inner, preformatted)
                    inner.flush()
                    if (inner.blocks.isNotEmpty()) b.blocks += QuoteBlock(inner.blocks)
                }
                "pre" -> {
                    b.flush()
                    val code = node.innerText().replace("\r\n", "\n").trim('\n')
                    if (code.isNotEmpty()) b.blocks += CodeBlock(code)
                }
                "ul", "ol" -> {
                    b.flush()
                    val items = ArrayList<List<MessageBlock>>()
                    for (li in node.children) {
                        val inner = BlockBuilder()
                        walk(if (li.tag == "li") li.children else listOf(li), style, inner, preformatted)
                        inner.flush()
                        if (inner.blocks.isNotEmpty()) items += inner.blocks
                    }
                    if (items.isNotEmpty()) b.blocks += ListBlock(tag == "ol", items)
                }
                "table" -> {
                    b.flush()
                    val rows = ArrayList<List<List<MessageInline>>>()
                    collectRows(node, style, rows)
                    if (rows.isNotEmpty()) b.blocks += TableBlock(rows)
                }
                "hr" -> {
                    b.flush()
                    b.blocks += RuleBlock
                }
                "attachment" -> {
                    b.flush()
                    val id = node.attr("id")
                    if (!id.isNullOrBlank()) b.blocks += AttachmentRefBlock(id)
                }
                "li" -> {
                    b.flush()
                    walk(node.children, style, b, preformatted)
                    b.flush()
                }
                else -> if (tag in blockElements) {
                    b.flush()
                    walk(node.children, style, b, preformatted)
                    b.flush()
                } else {
                    // span, font, unknown inline tags: unwrap, keep text.
                    walk(node.children, style, b, preformatted)
                }
            }
        }
    }

    private fun collectRows(node: HtmlNode, style: Int, rows: MutableList<List<List<MessageInline>>>) {
        for (child in node.children) {
            if (child.tag == "tr") {
                val cells = ArrayList<List<MessageInline>>()
                for (cell in child.children.filter { it.tag == "td" || it.tag == "th" }) {
                    val inner = BlockBuilder()
                    walk(cell.children, if (cell.tag == "th") style or TextStyle.BOLD else style, inner, false)
                    inner.flush()
                    val inl = ArrayList<MessageInline>()
                    for (blk in inner.blocks.filterIsInstance<ParagraphBlock>()) {
                        if (inl.isNotEmpty()) inl += LineBreakInline
                        inl += blk.inlines
                    }
                    cells += inl
                }
                if (cells.isNotEmpty() && rows.size < 200) rows += cells
            } else if (child.tag == "thead" || child.tag == "tbody" || child.tag == "tfoot") {
                collectRows(child, style, rows)
            }
        }
    }

    private fun parseDim(v: String?): Int? {
        val n = v?.replace("px", "", ignoreCase = true)?.toIntOrNull() ?: return null
        return if (n > 0 && n < 10000) n else null
    }

    private fun collapseWhitespace(s: String): String {
        val sb = StringBuilder(s.length)
        var ws = false
        for (ch in s) {
            if (ch.isWhitespaceLike() && ch != ' ') {
                if (!ws) sb.append(' ')
                ws = true
            } else {
                sb.append(ch)
                ws = false
            }
        }
        return sb.toString()
    }

    private fun isBlank(i: MessageInline) = i is LineBreakInline || (i is TextInline && i.text.isBlankLike())

    private fun String.isBlankLike() = all(::isWs)

    private fun trimInlines(inlines: List<MessageInline>): List<MessageInline> {
        var start = 0
        var end = inlines.size
        while (start < end && isBlank(inlines[start])) start++
        while (end > start && isBlank(inlines[end - 1])) end--
        val result = ArrayList(inlines.subList(start, end))
        val last = result.lastOrNull()
        if (last is TextInline) result[result.lastIndex] = last.copy(text = last.text.trimEnd(::isWs))
        return result
    }

    private fun addAutoLinkedText(inlines: MutableList<MessageInline>, text: String, style: Int) {
        var pos = 0
        for (match in UrlPolicy.findUrls(text)) {
            if (match.index > pos) inlines += TextInline(text.substring(pos, match.index), style)
            inlines += LinkInline(match.text, match.uri, style)
            pos = match.index + match.text.length
        }
        if (pos < text.length) inlines += TextInline(text.substring(pos), style)
    }
}
