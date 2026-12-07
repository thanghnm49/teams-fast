import Foundation

/// A signed-in account. `id` is the MSAL home account identifier (`<object id>.<tenant id>`).
public struct Account: Codable, Hashable, Identifiable, Sendable {
    public let id: String
    public let username: String
    public let displayName: String
    public let tenantId: String
    public let userId: String

    public init(id: String, username: String, displayName: String, tenantId: String, userId: String) {
        self.id = id
        self.username = username
        self.displayName = displayName
        self.tenantId = tenantId
        self.userId = userId
    }
}

/// A person from the directory (`GET /me`, people search later on).
public struct Person: Codable, Hashable, Identifiable, Sendable {
    public let id: String
    public let displayName: String
    public let email: String?
    public let userPrincipalName: String?
    public let jobTitle: String?

    public init(id: String, displayName: String, email: String? = nil, userPrincipalName: String? = nil, jobTitle: String? = nil) {
        self.id = id
        self.displayName = displayName
        self.email = email
        self.userPrincipalName = userPrincipalName
        self.jobTitle = jobTitle
    }
}

public enum ChatKind: String, Codable, Hashable, Sendable {
    case oneOnOne
    case group
    case meeting
    case unknown
}

public struct ChatMember: Codable, Hashable, Sendable {
    public let userId: String?
    public let displayName: String
    public let email: String?

    public init(userId: String?, displayName: String, email: String? = nil) {
        self.userId = userId
        self.displayName = displayName
        self.email = email
    }
}

/// Chat list entry (port of ChatSummary).
public struct Chat: Codable, Hashable, Identifiable, Sendable {
    public var id: String
    public var kind: ChatKind
    public var topic: String?
    public var webUrl: String?
    public var members: [ChatMember]
    public var lastMessageId: String?
    public var lastMessageAt: Date?
    public var lastMessagePreview: String?
    public var lastMessageFromId: String?
    public var lastMessageFromName: String?
    public var lastReadAt: Date?
    public var isHidden: Bool
    public var meetingJoinUrl: String?

    public init(
        id: String,
        kind: ChatKind = .unknown,
        topic: String? = nil,
        webUrl: String? = nil,
        members: [ChatMember] = [],
        lastMessageId: String? = nil,
        lastMessageAt: Date? = nil,
        lastMessagePreview: String? = nil,
        lastMessageFromId: String? = nil,
        lastMessageFromName: String? = nil,
        lastReadAt: Date? = nil,
        isHidden: Bool = false,
        meetingJoinUrl: String? = nil
    ) {
        self.id = id
        self.kind = kind
        self.topic = topic
        self.webUrl = webUrl
        self.members = members
        self.lastMessageId = lastMessageId
        self.lastMessageAt = lastMessageAt
        self.lastMessagePreview = lastMessagePreview
        self.lastMessageFromId = lastMessageFromId
        self.lastMessageFromName = lastMessageFromName
        self.lastReadAt = lastReadAt
        self.isHidden = isHidden
        self.meetingJoinUrl = meetingJoinUrl
    }

    /// Unread when the latest message is newer than the read marker and was not sent by the user.
    /// Derived from `chat.viewpoint.lastMessageReadDateTime` (Graph has no per-chat unread count).
    public func isUnread(myUserId: String?) -> Bool {
        guard let last = lastMessageAt else { return false }
        if let read = lastReadAt, last <= read { return false }
        return !Chat.sameId(lastMessageFromId, myUserId)
    }

    /// Human-readable title: the topic, else the other members' names.
    public func displayTitle(myUserId: String?) -> String {
        if let topic, !topic.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty {
            return topic
        }
        let names = otherMemberNames(myUserId: myUserId)
        if names.isEmpty {
            return kind == .oneOnOne ? "Chat" : "Group chat"
        }
        return Chat.summarize(names)
    }

    /// Names of the other participants, e.g. "An, Binh +3". Empty when the member list is unknown.
    public func membersSummary(myUserId: String?) -> String {
        Chat.summarize(otherMemberNames(myUserId: myUserId))
    }

    private func otherMemberNames(myUserId: String?) -> [String] {
        members
            .filter { !Chat.sameId($0.userId, myUserId) }
            .map(\.displayName)
            .filter { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty }
    }

    private static func summarize(_ names: [String]) -> String {
        if names.count <= 4 {
            return names.joined(separator: ", ")
        }
        return names.prefix(3).joined(separator: ", ") + " +\(names.count - 3)"
    }

    static func sameId(_ a: String?, _ b: String?) -> Bool {
        a?.lowercased() == b?.lowercased()
    }
}
