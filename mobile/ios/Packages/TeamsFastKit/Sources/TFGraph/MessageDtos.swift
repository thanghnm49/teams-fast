import Foundation

// MARK: Responses

public struct GraphMentionedIdentitySet: Codable, Sendable, Equatable {
    public var user: GraphIdentity?
    public var application: GraphIdentity?
    public var conversation: GraphIdentity?

    public init(user: GraphIdentity? = nil, application: GraphIdentity? = nil, conversation: GraphIdentity? = nil) {
        self.user = user
        self.application = application
        self.conversation = conversation
    }
}

public struct GraphChatMessageMention: Codable, Sendable, Equatable {
    public var id: Int
    public var mentionText: String?
    public var mentioned: GraphMentionedIdentitySet?

    public init(id: Int, mentionText: String?, mentioned: GraphMentionedIdentitySet?) {
        self.id = id
        self.mentionText = mentionText
        self.mentioned = mentioned
    }
}

public struct GraphReactionIdentitySet: Codable, Sendable, Equatable {
    public var user: GraphIdentity?
}

public struct GraphChatMessageReaction: Codable, Sendable, Equatable {
    public var reactionType: String?
    public var displayName: String?
    /// Custom reactions only: the image of the reaction.
    public var reactionContentUrl: String?
    public var createdDateTime: Date?
    public var user: GraphReactionIdentitySet?
}

public struct GraphChatMessageAttachment: Codable, Sendable, Equatable {
    public var id: String?
    public var contentType: String?
    public var contentUrl: String?
    public var content: String?
    public var name: String?
    public var thumbnailUrl: String?
}

public struct GraphChatMessage: Codable, Sendable, Equatable {
    public var id: String
    public var replyToId: String?
    public var etag: String?
    public var messageType: String?
    public var createdDateTime: Date?
    public var lastModifiedDateTime: Date?
    public var lastEditedDateTime: Date?
    public var deletedDateTime: Date?
    public var chatId: String?
    public var subject: String?
    public var from: GraphIdentitySet?
    public var body: GraphItemBody?
    public var attachments: [GraphChatMessageAttachment]?
    public var mentions: [GraphChatMessageMention]?
    public var reactions: [GraphChatMessageReaction]?

    public init(
        id: String,
        replyToId: String? = nil,
        messageType: String? = "message",
        createdDateTime: Date? = nil,
        lastModifiedDateTime: Date? = nil,
        lastEditedDateTime: Date? = nil,
        deletedDateTime: Date? = nil,
        chatId: String? = nil,
        from: GraphIdentitySet? = nil,
        body: GraphItemBody? = nil,
        attachments: [GraphChatMessageAttachment]? = nil,
        mentions: [GraphChatMessageMention]? = nil,
        reactions: [GraphChatMessageReaction]? = nil
    ) {
        self.id = id
        self.replyToId = replyToId
        self.messageType = messageType
        self.createdDateTime = createdDateTime
        self.lastModifiedDateTime = lastModifiedDateTime
        self.lastEditedDateTime = lastEditedDateTime
        self.deletedDateTime = deletedDateTime
        self.chatId = chatId
        self.from = from
        self.body = body
        self.attachments = attachments
        self.mentions = mentions
        self.reactions = reactions
    }
}

public struct GraphPresence: Codable, Sendable, Equatable {
    public var id: String?
    public var availability: String?
    public var activity: String?

    public init(id: String?, availability: String?, activity: String?) {
        self.id = id
        self.availability = availability
        self.activity = activity
    }
}

// MARK: Requests (encoded with JSONEncoder; nil values are omitted)

struct SendMessageRequest: Encodable {
    var body: GraphItemBody
    var mentions: [GraphChatMessageMention]?
}

struct UpdateMessageRequest: Encodable {
    var body: GraphItemBody
    var mentions: [GraphChatMessageMention]
}

struct ReactionRequest: Encodable {
    var reactionType: String
}

struct TeamworkUserIdentity: Encodable {
    var id: String
    var tenantId: String?
}

struct MarkChatReadRequest: Encodable {
    var user: TeamworkUserIdentity
}

struct PresenceIdsRequest: Encodable {
    var ids: [String]
}

struct EmptyRequest: Encodable {}

struct CreateChatMember: Encodable {
    var odataType = "#microsoft.graph.aadUserConversationMember"
    var roles = ["owner"]
    var userBind: String

    enum CodingKeys: String, CodingKey {
        case odataType = "@odata.type"
        case roles
        case userBind = "user@odata.bind"
    }
}

struct CreateChatRequest: Encodable {
    var chatType: String
    var topic: String?
    var members: [CreateChatMember]
}
