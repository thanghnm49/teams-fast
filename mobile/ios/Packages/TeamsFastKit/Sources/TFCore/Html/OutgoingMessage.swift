import Foundation

/// A user mention inside composer text: the exact text span `@{DisplayName}` starting at `start`.
/// `start` and `length` are UTF-16 offsets into the (trimmed) text, the unit `NSString` uses.
public struct ComposerMention: Equatable, Hashable, Sendable {
    public let start: Int
    public let length: Int
    public let userId: String
    public let displayName: String

    public init(start: Int, length: Int, userId: String, displayName: String) {
        self.start = start
        self.length = length
        self.userId = userId
        self.displayName = displayName
    }
}

/// Reference to a message being replied to. Chats have no reply API, so the reply is rendered as a quote (see GRAPH_API_MATRIX.md).
public struct ReplyQuote: Equatable, Hashable, Sendable {
    public let messageId: String
    public let senderName: String
    public let previewText: String

    public init(messageId: String, senderName: String, previewText: String) {
        self.messageId = messageId
        self.senderName = senderName
        self.previewText = previewText
    }
}

public struct OutgoingMention: Equatable, Hashable, Sendable {
    public let id: Int
    public let mentionText: String
    public let userId: String
    public let displayName: String

    public init(id: Int, mentionText: String, userId: String, displayName: String) {
        self.id = id
        self.mentionText = mentionText
        self.userId = userId
        self.displayName = displayName
    }
}

public struct OutgoingMessage: Equatable, Sendable {
    public let html: String
    public let mentions: [OutgoingMention]

    public init(html: String, mentions: [OutgoingMention]) {
        self.html = html
        self.mentions = mentions
    }
}

/// Builds Graph chatMessage HTML from composer plain text. All user text is HTML-encoded (port of OutgoingMessageBuilder).
public enum OutgoingMessageBuilder {
    public static func build(_ text: String, mentions: [ComposerMention] = [], reply: ReplyQuote? = nil) -> OutgoingMessage {
        let normalized = HtmlText.trimmed(text.replacingOccurrences(of: "\r\n", with: "\n"))
        let ns = normalized as NSString
        var html = ""
        var outgoing: [OutgoingMention] = []

        if let reply {
            let preview = (reply.previewText as NSString).length > 200
                ? (reply.previewText as NSString).substring(to: 200) + "\u{2026}"
                : reply.previewText
            html += "<blockquote><strong>" + HtmlText.htmlEncode(reply.senderName) + "</strong><br>"
            html += HtmlText.htmlEncode(preview).replacingOccurrences(of: "\n", with: "<br>") + "</blockquote>"
        }

        let ordered = mentions
            .filter { $0.start >= 0 && $0.length > 0 && $0.start + $0.length <= ns.length }
            .sorted { $0.start < $1.start }

        html += "<p>"
        var position = 0
        for mention in ordered {
            if mention.start < position { continue } // overlapping, ignore
            html += encodeSegment(ns.substring(with: NSRange(location: position, length: mention.start - position)))
            let id = outgoing.count
            html += "<at id=\"\(id)\">" + HtmlText.htmlEncode(mention.displayName) + "</at>"
            outgoing.append(OutgoingMention(id: id, mentionText: mention.displayName, userId: mention.userId, displayName: mention.displayName))
            position = mention.start + mention.length
        }
        html += encodeSegment(ns.substring(from: position))
        html += "</p>"
        return OutgoingMessage(html: html, mentions: outgoing)
    }

    /// Text with URLs turned into links and newlines into `<br>`.
    private static func encodeSegment(_ segment: String) -> String {
        let ns = segment as NSString
        var output = ""
        var position = 0
        for url in UrlPolicy.findUrls(segment) {
            output += encodeLines(ns.substring(with: NSRange(location: position, length: url.index - position)))
            output += "<a href=\"" + HtmlText.htmlEncode(url.uri.absoluteString) + "\">" + HtmlText.htmlEncode(url.text) + "</a>"
            position = url.index + (url.text as NSString).length
        }
        output += encodeLines(ns.substring(from: position))
        return output
    }

    private static func encodeLines(_ text: String) -> String {
        HtmlText.htmlEncode(text).replacingOccurrences(of: "\n", with: "<br>")
    }
}
