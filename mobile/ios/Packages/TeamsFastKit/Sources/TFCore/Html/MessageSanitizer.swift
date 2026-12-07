import Foundation

/// Converts Teams message HTML into a `MessageDocument` using a strict whitelist (port of MessageSanitizer.cs).
/// Scripts, styles, frames, forms, embedded objects, event handlers and unsafe URLs are discarded.
public enum MessageSanitizer {
    private static let droppedElements: Set<String> = [
        "script", "style", "iframe", "frame", "frameset", "object", "embed", "applet", "form", "input", "button",
        "select", "option", "textarea", "svg", "math", "template", "noscript", "head", "title", "meta", "link", "base",
        "video", "audio", "source", "track", "canvas", "map", "area", "dialog", "portal", "systemeventmessage",
    ]

    private static let blockElements: Set<String> = [
        "p", "div", "section", "article", "header", "footer", "main", "aside", "nav", "figure", "figcaption",
        "address", "center", "dl", "dt", "dd", "details", "summary", "body", "html",
    ]

    public static func sanitize(_ content: String?, contentType: String?) -> MessageDocument {
        guard let content, !content.isEmpty else { return .empty }
        guard contentType?.lowercased() == "html" else { return fromPlainText(content) }

        let root = HtmlTreeParser.parse(content)
        let builder = BlockBuilder()
        walk(root.children, style: [], builder: builder, preformatted: false)
        builder.flush()
        return MessageDocument(blocks: builder.blocks)
    }

    public static func toPlainText(_ content: String?, contentType: String?) -> String {
        sanitize(content, contentType: contentType).toPlainText()
    }

    /// Plain text on one line, for chat list previews.
    public static func toPreviewText(_ content: String?, contentType: String?, maxLength: Int = 160) -> String {
        let flat = toPlainText(content, contentType: contentType)
            .split(whereSeparator: { $0.isWhitespace })
            .joined(separator: " ")
        return flat.count <= maxLength ? flat : String(flat.prefix(maxLength)) + "\u{2026}"
    }

    public static func fromPlainText(_ text: String) -> MessageDocument {
        var blocks: [MessageBlock] = []
        let normalized = text.replacingOccurrences(of: "\r\n", with: "\n")
        for paragraph in normalized.components(separatedBy: "\n\n") {
            var inlines: [MessageInline] = []
            let lines = paragraph.components(separatedBy: "\n")
            for (index, line) in lines.enumerated() {
                if index > 0 {
                    inlines.append(.lineBreak)
                }
                addAutoLinkedText(&inlines, line, style: [])
            }
            if !inlines.isEmpty {
                blocks.append(.paragraph(inlines))
            }
        }
        return MessageDocument(blocks: blocks)
    }

    // MARK: Builder

    private final class BlockBuilder {
        var blocks: [MessageBlock] = []
        var inlines: [MessageInline] = []

        func flush() {
            let trimmed = MessageSanitizer.trimInlines(inlines)
            if !trimmed.isEmpty {
                blocks.append(.paragraph(trimmed))
            }
            inlines = []
        }

        func takeInlines() -> [MessageInline] {
            let result = MessageSanitizer.trimInlines(inlines)
            inlines = []
            return result
        }

        func addText(_ original: String, style: TextStyle, preformatted: Bool) {
            var text = original
            if !preformatted {
                text = HtmlText.collapseWhitespace(text)
                if text.isEmpty { return }

                // Avoid leading spaces at the start of a paragraph or after a line break.
                if text.hasPrefix(" ") {
                    var leading = inlines.isEmpty
                    if let last = inlines.last {
                        switch last {
                        case .lineBreak: leading = true
                        case .text(let previous, _): leading = previous.hasSuffix(" ")
                        default: break
                        }
                    }
                    if leading {
                        text = HtmlText.trimStart(text)
                        if text.isEmpty { return }
                    }
                }
            }
            MessageSanitizer.addAutoLinkedText(&inlines, text, style: style)
        }
    }

    // MARK: Walk

    private static func walk(_ nodes: [HtmlNode], style: TextStyle, builder b: BlockBuilder, preformatted: Bool) {
        for node in nodes {
            guard let tag = node.tag else {
                b.addText(node.text ?? "", style: style, preformatted: preformatted)
                continue
            }
            if droppedElements.contains(tag) { continue }

            switch tag {
            case "br":
                b.inlines.append(.lineBreak)
            case "b", "strong":
                walk(node.children, style: style.union(.bold), builder: b, preformatted: preformatted)
            case "i", "em", "cite", "dfn":
                walk(node.children, style: style.union(.italic), builder: b, preformatted: preformatted)
            case "u", "ins":
                walk(node.children, style: style.union(.underline), builder: b, preformatted: preformatted)
            case "s", "strike", "del":
                walk(node.children, style: style.union(.strike), builder: b, preformatted: preformatted)
            case "code", "kbd", "samp", "tt":
                walk(node.children, style: style.union(.code), builder: b, preformatted: preformatted)
            case "a":
                let text = HtmlText.trimmed(HtmlText.collapseWhitespace(node.innerText()))
                if let uri = UrlPolicy.safeLink(node.attr("href")) {
                    b.inlines.append(.link(text: text.isEmpty ? uri.absoluteString : text, url: uri.absoluteString, style: style))
                } else {
                    walk(node.children, style: style, builder: b, preformatted: preformatted)
                }
            case "at":
                let id = Int(HtmlText.trimmed(node.attr("id") ?? "")) ?? 0
                let text = HtmlText.trimmed(HtmlText.collapseWhitespace(node.innerText()))
                if !text.isEmpty {
                    b.inlines.append(.mention(id: id, text: text))
                }
            case "emoji":
                if let alt = node.attr("alt"), !alt.isEmpty {
                    b.inlines.append(.text(alt, style))
                } else {
                    walk(node.children, style: style, builder: b, preformatted: preformatted)
                }
            case "img":
                let alt = node.attr("alt")
                if let source = UrlPolicy.imageSource(node.attr("src")) {
                    b.inlines.append(.image(ImageRef(
                        src: source.uri.absoluteString, alt: alt,
                        width: parseDimension(node.attr("width")), height: parseDimension(node.attr("height")),
                        requiresAuthentication: source.requiresAuthentication)))
                } else if let alt, !HtmlText.isBlank(alt) {
                    b.inlines.append(.text(alt, style))
                }
            case "h1", "h2", "h3", "h4", "h5", "h6":
                b.flush()
                walk(node.children, style: style, builder: b, preformatted: preformatted)
                let inlines = b.takeInlines()
                if !inlines.isEmpty {
                    b.blocks.append(.heading(level: Int(String(tag.dropFirst())) ?? 1, inlines))
                }
            case "blockquote":
                b.flush()
                let inner = BlockBuilder()
                walk(node.children, style: style, builder: inner, preformatted: preformatted)
                inner.flush()
                if !inner.blocks.isEmpty {
                    b.blocks.append(.quote(inner.blocks))
                }
            case "pre":
                b.flush()
                let code = HtmlText.trim(node.innerText().replacingOccurrences(of: "\r\n", with: "\n"), characters: ["\n"])
                if !code.isEmpty {
                    b.blocks.append(.code(code))
                }
            case "ul", "ol":
                b.flush()
                var items: [[MessageBlock]] = []
                for li in node.children {
                    let inner = BlockBuilder()
                    walk(li.tag == "li" ? li.children : [li], style: style, builder: inner, preformatted: preformatted)
                    inner.flush()
                    if !inner.blocks.isEmpty {
                        items.append(inner.blocks)
                    }
                }
                if !items.isEmpty {
                    b.blocks.append(.list(ordered: tag == "ol", items: items))
                }
            case "table":
                b.flush()
                var rows: [[[MessageInline]]] = []
                collectRows(node, style: style, rows: &rows)
                if !rows.isEmpty {
                    b.blocks.append(.table(rows: rows))
                }
            case "hr":
                b.flush()
                b.blocks.append(.rule)
            case "attachment":
                b.flush()
                if let id = node.attr("id"), !HtmlText.isBlank(id) {
                    b.blocks.append(.attachment(id: id))
                }
            case "li":
                b.flush()
                walk(node.children, style: style, builder: b, preformatted: preformatted)
                b.flush()
            default:
                if blockElements.contains(tag) {
                    b.flush()
                    walk(node.children, style: style, builder: b, preformatted: preformatted)
                    b.flush()
                } else {
                    // span, font, unknown inline tags: unwrap, keep text.
                    walk(node.children, style: style, builder: b, preformatted: preformatted)
                }
            }
        }
    }

    private static func collectRows(_ node: HtmlNode, style: TextStyle, rows: inout [[[MessageInline]]]) {
        for child in node.children {
            if child.tag == "tr" {
                var cells: [[MessageInline]] = []
                for cell in child.children where cell.tag == "td" || cell.tag == "th" {
                    let inner = BlockBuilder()
                    walk(cell.children, style: cell.tag == "th" ? style.union(.bold) : style, builder: inner, preformatted: false)
                    inner.flush()
                    var inlines: [MessageInline] = []
                    for block in inner.blocks {
                        if case .paragraph(let paragraph) = block {
                            if !inlines.isEmpty {
                                inlines.append(.lineBreak)
                            }
                            inlines.append(contentsOf: paragraph)
                        }
                    }
                    cells.append(inlines)
                }
                if !cells.isEmpty && rows.count < 200 {
                    rows.append(cells)
                }
            } else if child.tag == "thead" || child.tag == "tbody" || child.tag == "tfoot" {
                collectRows(child, style: style, rows: &rows)
            }
        }
    }

    private static func parseDimension(_ value: String?) -> Int? {
        guard let value else { return nil }
        let stripped = value.replacingOccurrences(of: "px", with: "", options: .caseInsensitive)
        guard let number = Int(HtmlText.trimmed(stripped)), number > 0, number < 10000 else { return nil }
        return number
    }

    private static func trimInlines(_ inlines: [MessageInline]) -> [MessageInline] {
        func isBlank(_ inline: MessageInline) -> Bool {
            switch inline {
            case .lineBreak: return true
            case .text(let text, _): return HtmlText.isBlank(text)
            default: return false
            }
        }

        var start = 0
        var end = inlines.count
        while start < end, isBlank(inlines[start]) { start += 1 }
        while end > start, isBlank(inlines[end - 1]) { end -= 1 }

        var result = Array(inlines[start..<end])
        if let last = result.last, case .text(let text, let style) = last {
            result[result.count - 1] = .text(HtmlText.trimEnd(text), style)
        }
        return result
    }

    /// Splits `text` into text and link inlines at the URLs found by `UrlPolicy` (indices are UTF-16 offsets).
    static func addAutoLinkedText(_ inlines: inout [MessageInline], _ text: String, style: TextStyle) {
        let ns = text as NSString
        var position = 0
        for match in UrlPolicy.findUrls(text) {
            if match.index > position {
                inlines.append(.text(ns.substring(with: NSRange(location: position, length: match.index - position)), style))
            }
            inlines.append(.link(text: match.text, url: match.uri.absoluteString, style: style))
            position = match.index + (match.text as NSString).length
        }
        if position < ns.length {
            inlines.append(.text(ns.substring(from: position), style))
        }
    }
}
