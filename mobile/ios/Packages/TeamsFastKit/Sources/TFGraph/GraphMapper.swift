import Foundation
import TFCore

/// Maps Graph DTOs to domain models (port of GraphMapper.cs).
public enum GraphMapper {
    public static let maxPreviewLength = 160

    public static func toPerson(_ user: GraphUser) -> Person {
        Person(
            id: user.id,
            displayName: user.displayName ?? user.userPrincipalName ?? user.id,
            email: user.mail,
            userPrincipalName: user.userPrincipalName,
            jobTitle: user.jobTitle)
    }

    public static func toKind(_ chatType: String?) -> ChatKind {
        switch chatType {
        case "oneOnOne": return .oneOnOne
        case "group": return .group
        case "meeting": return .meeting
        default: return .unknown
        }
    }

    /// Merges a Graph chat into the chat already known locally. The last-message fields and `lastReadAt` never move backwards.
    public static func toChat(_ graph: GraphChat, existing: Chat? = nil) -> Chat {
        var preview = graph.lastMessagePreview
        if let previewAt = preview?.createdDateTime, let known = existing?.lastMessageAt, previewAt < known {
            // Graph's chat list lags behind a message the app already saw: never move the summary back in time.
            preview = nil
        }

        let members: [ChatMember] = (graph.members ?? []).map {
            ChatMember(userId: $0.userId, displayName: $0.displayName ?? $0.email ?? "Unknown", email: $0.email)
        }

        let previewText: String?
        if let preview {
            if preview.isDeleted == true {
                previewText = "This message has been deleted."
            } else {
                previewText = truncate(toPlainText(preview.body?.content, contentType: preview.body?.contentType), maxPreviewLength)
            }
        } else {
            previewText = existing?.lastMessagePreview
        }

        return Chat(
            id: graph.id,
            kind: toKind(graph.chatType),
            topic: graph.topic,
            webUrl: graph.webUrl,
            members: members.isEmpty ? (existing?.members ?? []) : members,
            lastMessageId: preview?.id ?? existing?.lastMessageId,
            lastMessageAt: preview?.createdDateTime ?? existing?.lastMessageAt ?? graph.lastUpdatedDateTime,
            lastMessagePreview: previewText,
            lastMessageFromId: preview == nil ? existing?.lastMessageFromId : preview?.from?.user?.id,
            lastMessageFromName: preview == nil
                ? existing?.lastMessageFromName
                : (preview?.from?.user?.displayName ?? preview?.from?.application?.displayName),
            lastReadAt: maxDate(graph.viewpoint?.lastMessageReadDateTime, existing?.lastReadAt),
            isHidden: graph.viewpoint?.isHidden ?? existing?.isHidden ?? false,
            meetingJoinUrl: graph.onlineMeetingInfo?.joinWebUrl ?? existing?.meetingJoinUrl)
    }

    /// The read marker only moves forward: the server's value can lag behind a mark made locally a moment ago.
    public static func maxDate(_ a: Date?, _ b: Date?) -> Date? {
        if let a, let b { return a >= b ? a : b }
        return a ?? b
    }

    static func truncate(_ text: String, _ max: Int) -> String {
        text.count <= max ? text : String(text.prefix(max)) + "\u{2026}"
    }

    /// Plain text of a message body for list previews: tags dropped, entities decoded, whitespace collapsed.
    /// (The full block/inline sanitizer comes with the message view in M2.)
    public static func toPlainText(_ content: String?, contentType: String?) -> String {
        guard let content, !content.isEmpty else { return "" }
        let text = contentType?.lowercased() == "html" ? stripHTML(content) : content
        return text.split(whereSeparator: { $0.isWhitespace }).joined(separator: " ")
    }

    private static func stripHTML(_ html: String) -> String {
        var output = ""
        let chars = Array(html)
        var i = 0
        while i < chars.count {
            let ch = chars[i]
            if ch == "<", i + 1 < chars.count, chars[i + 1].isLetter || chars[i + 1] == "/" || chars[i + 1] == "!" {
                // Skip to the closing '>'; a '<' without one is literal text.
                guard let close = chars[i...].firstIndex(of: ">") else {
                    output.append(ch)
                    i += 1
                    continue
                }
                let tag = String(chars[(i + 1)..<close]).lowercased()
                let name = tag.drop(while: { $0 == "/" }).prefix(while: { $0.isLetter || $0.isNumber })
                if ["br", "p", "div", "li", "tr", "blockquote", "h1", "h2", "h3", "h4", "h5", "h6"].contains(String(name)) {
                    output.append(" ")
                }
                i = close + 1
            } else if ch == "&", let end = chars[i...].prefix(12).firstIndex(of: ";") {
                let entity = String(chars[(i + 1)..<end])
                if let decoded = decodeEntity(entity) {
                    output.append(decoded)
                    i = end + 1
                } else {
                    output.append(ch)
                    i += 1
                }
            } else {
                output.append(ch)
                i += 1
            }
        }
        return output
    }

    private static func decodeEntity(_ entity: String) -> String? {
        switch entity {
        case "amp": return "&"
        case "lt": return "<"
        case "gt": return ">"
        case "quot": return "\""
        case "apos": return "'"
        case "nbsp": return " "
        default: break
        }
        if entity.hasPrefix("#") {
            let body = entity.dropFirst()
            let value: UInt32?
            if body.hasPrefix("x") || body.hasPrefix("X") {
                value = UInt32(body.dropFirst(), radix: 16)
            } else {
                value = UInt32(body, radix: 10)
            }
            if let value, let scalar = Unicode.Scalar(value) {
                return String(Character(scalar))
            }
        }
        return nil
    }
}
