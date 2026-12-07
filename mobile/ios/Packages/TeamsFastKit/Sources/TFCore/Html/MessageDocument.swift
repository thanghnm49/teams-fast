import Foundation

public struct TextStyle: OptionSet, Hashable, Sendable {
    public let rawValue: Int
    public init(rawValue: Int) { self.rawValue = rawValue }

    public static let bold = TextStyle(rawValue: 1)
    public static let italic = TextStyle(rawValue: 2)
    public static let underline = TextStyle(rawValue: 4)
    public static let strike = TextStyle(rawValue: 8)
    public static let code = TextStyle(rawValue: 16)

    /// Names in the order of the shared fixtures.
    public var names: [String] {
        var result: [String] = []
        if contains(.bold) { result.append("bold") }
        if contains(.italic) { result.append("italic") }
        if contains(.underline) { result.append("underline") }
        if contains(.strike) { result.append("strike") }
        if contains(.code) { result.append("code") }
        return result
    }
}

/// Image reference. `requiresAuthentication` is true for Graph hosted content (the download carries the token).
public struct ImageRef: Equatable, Hashable, Sendable {
    public var src: String
    public var alt: String?
    public var width: Int?
    public var height: Int?
    public var requiresAuthentication: Bool

    public init(src: String, alt: String?, width: Int?, height: Int?, requiresAuthentication: Bool) {
        self.src = src
        self.alt = alt
        self.width = width
        self.height = height
        self.requiresAuthentication = requiresAuthentication
    }
}

public enum MessageInline: Equatable, Hashable, Sendable {
    case text(String, TextStyle)
    case link(text: String, url: String, style: TextStyle)
    case mention(id: Int, text: String)
    case lineBreak
    case image(ImageRef)
}

public indirect enum MessageBlock: Equatable, Hashable, Sendable {
    case paragraph([MessageInline])
    case heading(level: Int, [MessageInline])
    case quote([MessageBlock])
    case code(String)
    case list(ordered: Bool, items: [[MessageBlock]])
    case table(rows: [[[MessageInline]]])
    case rule
    /// Placeholder for `<attachment id="...">`; resolved against the message's attachments by the renderer.
    case attachment(id: String)
}

/// Sanitized, renderer-agnostic message body. Contains only whitelisted constructs.
public struct MessageDocument: Equatable, Hashable, Sendable {
    public var blocks: [MessageBlock]

    public static let empty = MessageDocument(blocks: [])

    public init(blocks: [MessageBlock]) {
        self.blocks = blocks
    }

    public func toPlainText() -> String {
        var output = ""
        for block in blocks {
            Self.append(block, to: &output)
        }
        return HtmlText.trimmed(Self.collapseBlankLines(output))
    }

    private static func append(_ block: MessageBlock, to output: inout String) {
        switch block {
        case .paragraph(let inlines), .heading(_, let inlines):
            appendInlines(inlines, to: &output)
            output += "\n"
        case .quote(let blocks):
            for inner in blocks {
                output += "> "
                append(inner, to: &output)
            }
        case .code(let text):
            output += text + "\n"
        case .list(let ordered, let items):
            var number = 1
            for item in items {
                if ordered {
                    output += "\(number). "
                    number += 1
                } else {
                    output += "\u{2022} "
                }
                for inner in item {
                    append(inner, to: &output)
                }
            }
        case .table(let rows):
            for row in rows {
                let cells = row.map { cell -> String in
                    var text = ""
                    appendInlines(cell, to: &text)
                    return text
                }
                output += cells.joined(separator: " | ") + "\n"
            }
        case .rule:
            output += "\u{2014}\n"
        case .attachment:
            break
        }
    }

    private static func appendInlines(_ inlines: [MessageInline], to output: inout String) {
        for inline in inlines {
            switch inline {
            case .text(let text, _): output += text
            case .link(let text, _, _): output += text
            case .mention(_, let text): output += "@" + text
            case .lineBreak: output += "\n"
            case .image(let image):
                if let alt = image.alt, !HtmlText.isBlank(alt) {
                    output += "[\(alt)]"
                } else {
                    output += "[image]"
                }
            }
        }
    }

    /// Three or more newlines become two.
    private static func collapseBlankLines(_ text: String) -> String {
        var view = String.UnicodeScalarView()
        var run = 0
        for scalar in text.unicodeScalars {
            if scalar == "\n" {
                run += 1
                if run <= 2 { view.append(scalar) }
            } else {
                run = 0
                view.append(scalar)
            }
        }
        return String(view)
    }
}
