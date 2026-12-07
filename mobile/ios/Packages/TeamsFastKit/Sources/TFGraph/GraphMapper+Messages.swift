import Foundation
import TFCore

extension GraphMapper {
    static func toReaction(_ r: GraphChatMessageReaction) -> MessageReaction {
        let custom = (r.reactionType ?? "").lowercased() == ReactionKeys.customType || !(r.reactionContentUrl ?? "").isEmpty
        return MessageReaction(
            reactionType: custom ? ReactionKeys.customType : ReactionSummary.normalizeReaction(r.reactionType ?? ""),
            userId: r.user?.user?.id,
            displayName: r.user?.user?.displayName,
            createdAt: r.createdDateTime.map(ChatMessage.round),
            reactionName: custom ? nilIfBlank(r.displayName) : nil,
            contentUrl: custom ? nilIfBlank(r.reactionContentUrl) : nil)
    }

    /// Maps a Graph chat message. All dates are rounded to the millisecond (the cache's precision) so a cached copy compares equal.
    public static func toMessage(_ m: GraphChatMessage, chatId: String) -> ChatMessage {
        let created = ChatMessage.round(m.createdDateTime ?? Date(timeIntervalSince1970: 0))
        let kind: MessageKind
        switch m.messageType {
        case "message": kind = .message
        case "systemEventMessage": kind = .systemEvent
        default: kind = .unknown
        }

        return ChatMessage(
            id: m.id,
            chatId: m.chatId ?? chatId,
            kind: kind,
            state: .sent,
            replyToId: m.replyToId,
            fromUserId: m.from?.user?.id,
            fromDisplayName: m.from?.user?.displayName ?? m.from?.application?.displayName ?? m.from?.device?.displayName,
            createdAt: created,
            lastModifiedAt: m.lastModifiedDateTime.map(ChatMessage.round) ?? created,
            lastEditedAt: m.lastEditedDateTime.map(ChatMessage.round),
            deletedAt: m.deletedDateTime.map(ChatMessage.round),
            bodyContentType: m.body?.contentType ?? "text",
            bodyContent: m.body?.content ?? "",
            reactions: (m.reactions ?? []).filter { !($0.reactionType ?? "").isEmpty }.map(toReaction),
            mentions: (m.mentions ?? []).map { MessageMention(id: $0.id, text: $0.mentionText ?? "", userId: $0.mentioned?.user?.id) },
            attachments: (m.attachments ?? []).map {
                MessageAttachment(id: $0.id, contentType: $0.contentType, contentUrl: $0.contentUrl, name: $0.name, content: $0.content, thumbnailUrl: $0.thumbnailUrl)
            })
    }

    public static func toPresence(_ p: GraphPresence) -> PresenceInfo? {
        guard let id = p.id else { return nil }
        return PresenceInfo(userId: id, availability: p.availability ?? "PresenceUnknown", activity: p.activity ?? "PresenceUnknown")
    }

    private static func nilIfBlank(_ text: String?) -> String? {
        guard let text, !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return nil }
        return text.trimmingCharacters(in: .whitespacesAndNewlines)
    }
}
