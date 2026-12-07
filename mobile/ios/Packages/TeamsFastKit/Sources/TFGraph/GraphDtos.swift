import Foundation

/// Graph collection envelope. `nextLink` is Graph's `@odata.nextLink`.
public struct GraphCollection<T: Decodable & Sendable>: Decodable, Sendable {
    public var value: [T]
    public var nextLink: String?

    enum CodingKeys: String, CodingKey {
        case value
        case nextLink = "@odata.nextLink"
    }

    public init(value: [T], nextLink: String? = nil) {
        self.value = value
        self.nextLink = nextLink
    }

    public init(from decoder: Decoder) throws {
        let container = try decoder.container(keyedBy: CodingKeys.self)
        value = try container.decodeIfPresent([T].self, forKey: .value) ?? []
        nextLink = try container.decodeIfPresent(String.self, forKey: .nextLink)
    }
}

/// One page of a collection (port of GraphPage).
public struct GraphPage<T: Sendable>: Sendable {
    public let items: [T]
    public let nextLink: String?

    public init(items: [T], nextLink: String?) {
        self.items = items
        self.nextLink = nextLink
    }
}

public struct GraphUser: Codable, Sendable, Equatable {
    public var id: String
    public var displayName: String?
    public var mail: String?
    public var userPrincipalName: String?
    public var jobTitle: String?

    public init(id: String, displayName: String? = nil, mail: String? = nil, userPrincipalName: String? = nil, jobTitle: String? = nil) {
        self.id = id
        self.displayName = displayName
        self.mail = mail
        self.userPrincipalName = userPrincipalName
        self.jobTitle = jobTitle
    }
}

public struct GraphIdentity: Codable, Sendable, Equatable {
    public var id: String?
    public var displayName: String?
    public var userIdentityType: String?
    public var tenantId: String?
}

public struct GraphIdentitySet: Codable, Sendable, Equatable {
    public var user: GraphIdentity?
    public var application: GraphIdentity?
    public var device: GraphIdentity?
}

public struct GraphItemBody: Codable, Sendable, Equatable {
    public var contentType: String?
    public var content: String?
}

public struct GraphChatViewpoint: Codable, Sendable, Equatable {
    public var isHidden: Bool?
    public var lastMessageReadDateTime: Date?
}

public struct GraphChatMessageInfo: Codable, Sendable, Equatable {
    public var id: String?
    public var createdDateTime: Date?
    public var isDeleted: Bool?
    public var messageType: String?
    public var body: GraphItemBody?
    public var from: GraphIdentitySet?
}

public struct GraphOnlineMeetingInfo: Codable, Sendable, Equatable {
    public var calendarEventId: String?
    public var joinWebUrl: String?
}

public struct GraphConversationMember: Codable, Sendable, Equatable {
    public var id: String?
    public var displayName: String?
    public var userId: String?
    public var email: String?
    public var tenantId: String?
    public var roles: [String]?
}

public struct GraphChat: Codable, Sendable, Equatable {
    public var id: String
    public var topic: String?
    public var chatType: String?
    public var createdDateTime: Date?
    public var lastUpdatedDateTime: Date?
    public var tenantId: String?
    public var webUrl: String?
    public var viewpoint: GraphChatViewpoint?
    public var lastMessagePreview: GraphChatMessageInfo?
    public var onlineMeetingInfo: GraphOnlineMeetingInfo?
    public var members: [GraphConversationMember]?

    public init(
        id: String,
        topic: String? = nil,
        chatType: String? = nil,
        lastUpdatedDateTime: Date? = nil,
        webUrl: String? = nil,
        viewpoint: GraphChatViewpoint? = nil,
        lastMessagePreview: GraphChatMessageInfo? = nil,
        members: [GraphConversationMember]? = nil
    ) {
        self.id = id
        self.topic = topic
        self.chatType = chatType
        self.lastUpdatedDateTime = lastUpdatedDateTime
        self.webUrl = webUrl
        self.viewpoint = viewpoint
        self.lastMessagePreview = lastMessagePreview
        self.members = members
    }
}

/// Graph's `{ "error": { "code", "message" } }` body.
struct GraphErrorEnvelope: Decodable {
    struct Body: Decodable {
        var code: String?
        var message: String?
    }

    var error: Body?
}

/// Date handling for Graph payloads (ISO 8601, with or without fractional seconds, up to 7 digits).
public enum GraphDate {
    public static func parse(_ text: String) -> Date? {
        var base = text
        var fraction = 0.0
        if let dot = text.firstIndex(of: ".") {
            var end = text.index(after: dot)
            while end < text.endIndex, text[end].isASCII, text[end].isNumber {
                end = text.index(after: end)
            }
            let digits = String(text[text.index(after: dot)..<end])
            if !digits.isEmpty {
                fraction = Double("0." + digits) ?? 0
            }
            base = String(text[..<dot]) + String(text[end...])
        }

        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime]
        if let date = formatter.date(from: base) {
            return date.addingTimeInterval(fraction)
        }
        if let date = formatter.date(from: base + "Z") {
            return date.addingTimeInterval(fraction)
        }
        return nil
    }
}

enum GraphJSON {
    static func makeDecoder() -> JSONDecoder {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .custom { decoder in
            let container = try decoder.singleValueContainer()
            let text = try container.decode(String.self)
            guard let date = GraphDate.parse(text) else {
                throw DecodingError.dataCorruptedError(in: container, debugDescription: "Unrecognized date")
            }
            return date
        }
        return decoder
    }
}
