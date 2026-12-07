import Foundation

public enum MessageKind: Int, Codable, Hashable, Sendable {
    case message = 0
    case systemEvent = 1
    case unknown = 2
}

public enum MessageState: Int, Codable, Hashable, Sendable {
    /// Confirmed by Microsoft Graph.
    case sent = 0
    /// Optimistic local message, request in flight.
    case pending = 1
    /// Send failed; the user may retry or discard.
    case failed = 2
}

/// `reactionName` and `contentUrl` are set for custom reactions only.
public struct MessageReaction: Codable, Hashable, Sendable {
    public var reactionType: String
    public var userId: String?
    public var displayName: String?
    public var createdAt: Date?
    public var reactionName: String?
    public var contentUrl: String?

    public init(reactionType: String, userId: String?, displayName: String? = nil, createdAt: Date? = nil, reactionName: String? = nil, contentUrl: String? = nil) {
        self.reactionType = reactionType
        self.userId = userId
        self.displayName = displayName
        self.createdAt = createdAt
        self.reactionName = reactionName
        self.contentUrl = contentUrl
    }
}

public struct MessageMention: Codable, Hashable, Sendable {
    public var id: Int
    public var text: String
    public var userId: String?

    public init(id: Int, text: String, userId: String?) {
        self.id = id
        self.text = text
        self.userId = userId
    }
}

public struct MessageAttachment: Codable, Hashable, Sendable {
    public var id: String?
    public var contentType: String?
    public var contentUrl: String?
    public var name: String?
    public var content: String?
    public var thumbnailUrl: String?

    public init(id: String? = nil, contentType: String? = nil, contentUrl: String? = nil, name: String? = nil, content: String? = nil, thumbnailUrl: String? = nil) {
        self.id = id
        self.contentType = contentType
        self.contentUrl = contentUrl
        self.name = name
        self.content = content
        self.thumbnailUrl = thumbnailUrl
    }
}

/// A chat message (port of ChatMessageItem). Inline images are references inside the body HTML (`<img src=".../hostedContents/id/$value">`).
public struct ChatMessage: Codable, Hashable, Identifiable, Sendable {
    /// Graph message id, or `local:{clientId}` for optimistic messages.
    public var id: String
    public var chatId: String
    public var clientId: String?
    public var kind: MessageKind
    public var state: MessageState
    public var replyToId: String?
    public var fromUserId: String?
    public var fromDisplayName: String?
    public var createdAt: Date
    public var lastModifiedAt: Date
    public var lastEditedAt: Date?
    public var deletedAt: Date?
    public var bodyContentType: String
    public var bodyContent: String
    public var reactions: [MessageReaction]
    public var mentions: [MessageMention]
    public var attachments: [MessageAttachment]
    public var errorMessage: String?

    public init(
        id: String,
        chatId: String,
        clientId: String? = nil,
        kind: MessageKind = .message,
        state: MessageState = .sent,
        replyToId: String? = nil,
        fromUserId: String? = nil,
        fromDisplayName: String? = nil,
        createdAt: Date,
        lastModifiedAt: Date? = nil,
        lastEditedAt: Date? = nil,
        deletedAt: Date? = nil,
        bodyContentType: String = "html",
        bodyContent: String = "",
        reactions: [MessageReaction] = [],
        mentions: [MessageMention] = [],
        attachments: [MessageAttachment] = [],
        errorMessage: String? = nil
    ) {
        self.id = id
        self.chatId = chatId
        self.clientId = clientId
        self.kind = kind
        self.state = state
        self.replyToId = replyToId
        self.fromUserId = fromUserId
        self.fromDisplayName = fromDisplayName
        self.createdAt = createdAt
        self.lastModifiedAt = lastModifiedAt ?? createdAt
        self.lastEditedAt = lastEditedAt
        self.deletedAt = deletedAt
        self.bodyContentType = bodyContentType
        self.bodyContent = bodyContent
        self.reactions = reactions
        self.mentions = mentions
        self.attachments = attachments
        self.errorMessage = errorMessage
    }

    public static let localPrefix = "local:"

    public static func localId(_ clientId: String) -> String { localPrefix + clientId }

    public var isLocal: Bool { id.hasPrefix(Self.localPrefix) }

    public var isDeleted: Bool { deletedAt != nil }

    /// The identity a list row keeps while an optimistic message becomes the server's copy.
    public var rowId: String { clientId ?? id }

    public func isFrom(_ userId: String?) -> Bool {
        guard let fromUserId, let userId, !fromUserId.isEmpty else { return false }
        return fromUserId.lowercased() == userId.lowercased()
    }

    /// True when nothing a reader can see or a store keeps would change if `other` replaced this message. Dates compare at the
    /// millisecond, the precision the cache keeps. Used to drop poll results that match what is already cached.
    public func contentEquals(_ other: ChatMessage?) -> Bool {
        guard let other else { return false }
        return id == other.id
            && chatId == other.chatId
            && clientId == other.clientId
            && kind == other.kind
            && state == other.state
            && replyToId == other.replyToId
            && fromUserId == other.fromUserId
            && fromDisplayName == other.fromDisplayName
            && Self.ms(createdAt) == Self.ms(other.createdAt)
            && Self.ms(lastModifiedAt) == Self.ms(other.lastModifiedAt)
            && Self.ms(lastEditedAt) == Self.ms(other.lastEditedAt)
            && Self.ms(deletedAt) == Self.ms(other.deletedAt)
            && errorMessage == other.errorMessage
            && bodyContentType == other.bodyContentType
            && bodyContent == other.bodyContent
            && reactions.map(Self.reactionKey) == other.reactions.map(Self.reactionKey)
            && mentions == other.mentions
            && attachments == other.attachments
    }

    static func ms(_ date: Date?) -> Int64? {
        date.map { Int64(($0.timeIntervalSince1970 * 1000).rounded()) }
    }

    private static func reactionKey(_ r: MessageReaction) -> String {
        [r.reactionType, r.userId ?? "", r.displayName ?? "", String(ms(r.createdAt) ?? -1), r.reactionName ?? "", r.contentUrl ?? ""]
            .joined(separator: "\u{1F}")
    }

    /// Dates rounded to the millisecond, so a message read back from the cache equals the one that was stored.
    public func millisecondPrecision() -> ChatMessage {
        var copy = self
        copy.createdAt = Self.round(createdAt)
        copy.lastModifiedAt = Self.round(lastModifiedAt)
        copy.lastEditedAt = lastEditedAt.map(Self.round)
        copy.deletedAt = deletedAt.map(Self.round)
        copy.reactions = reactions.map { r in
            var r = r
            r.createdAt = r.createdAt.map(Self.round)
            return r
        }
        return copy
    }

    public static func round(_ date: Date) -> Date {
        Date(timeIntervalSince1970: (date.timeIntervalSince1970 * 1000).rounded() / 1000)
    }
}

/// Presence of one user (`POST /communications/getPresencesByUserId`).
public struct PresenceInfo: Hashable, Sendable {
    public let userId: String
    public let availability: String
    public let activity: String

    public init(userId: String, availability: String, activity: String) {
        self.userId = userId
        self.availability = availability
        self.activity = activity
    }

    public enum Dot: String, Sendable {
        case available, busy, away, offline, unknown
    }

    /// What the colored dot shows.
    public var dot: Dot {
        switch availability {
        case "Available", "AvailableIdle": return .available
        case "Busy", "BusyIdle", "DoNotDisturb": return .busy
        case "Away", "BeRightBack": return .away
        case "Offline": return .offline
        default: return .unknown
        }
    }

    public var accessibleName: String {
        switch dot {
        case .available: return "Available"
        case .busy: return availability == "DoNotDisturb" ? "Do not disturb" : "Busy"
        case .away: return availability == "BeRightBack" ? "Be right back" : "Away"
        case .offline: return "Offline"
        case .unknown: return "Status unknown"
        }
    }
}
