package com.teamsfast.graph

import com.teamsfast.core.model.ChatKind
import com.teamsfast.core.model.ChatMember
import com.teamsfast.core.model.ChatMessage
import com.teamsfast.core.model.ChatSummary
import com.teamsfast.core.model.MessageAttachment
import com.teamsfast.core.model.MessageKind
import com.teamsfast.core.model.MessageMention
import com.teamsfast.core.model.MessageReaction
import com.teamsfast.core.model.MessageState
import com.teamsfast.core.model.PersonResult
import com.teamsfast.core.model.PresenceInfo
import com.teamsfast.core.model.ReactionKeys
import com.teamsfast.core.model.UserProfile
import com.teamsfast.core.text.PlainText
import com.teamsfast.graph.dto.GraphChat
import com.teamsfast.graph.dto.GraphChatMessage
import com.teamsfast.graph.dto.GraphChatMessageReaction
import com.teamsfast.graph.dto.GraphPresence
import com.teamsfast.graph.dto.GraphUser
import java.time.Instant
import java.time.OffsetDateTime

/** Maps Graph DTOs to domain models. Same rules as desktop `GraphMapper`. */
object GraphMapper {
    const val PREVIEW_MAX_CHARS = 160
    const val DELETED_PREVIEW = "This message has been deleted."

    fun toProfile(u: GraphUser): UserProfile =
        UserProfile(u.id, u.displayName ?: u.userPrincipalName ?: u.id, u.mail, u.userPrincipalName, u.jobTitle)

    fun toKind(chatType: String?): ChatKind = when (chatType) {
        "oneOnOne" -> ChatKind.OneOnOne
        "group" -> ChatKind.Group
        "meeting" -> ChatKind.Meeting
        else -> ChatKind.Unknown
    }

    fun parseTime(s: String?): Instant? =
        if (s.isNullOrBlank()) null else runCatching { OffsetDateTime.parse(s).toInstant() }.getOrNull()

    /** Merges the server's view of a chat into the locally known one; [existing] values never move backwards in time. */
    fun toChat(c: GraphChat, existing: ChatSummary? = null): ChatSummary {
        var preview = c.lastMessagePreview
        val previewAt = parseTime(preview?.createdDateTime)
        val known = existing?.lastMessageAt
        if (previewAt != null && known != null && previewAt.isBefore(known)) {
            // Graph's chat list lags behind a message the app already saw: never move the summary back in time.
            preview = null
        }

        val members = c.members?.map { ChatMember(it.userId, it.displayName ?: it.email ?: "Unknown", it.email) }

        return ChatSummary(
            id = c.id,
            kind = toKind(c.chatType),
            topic = c.topic,
            webUrl = c.webUrl,
            members = if (!members.isNullOrEmpty()) members else existing?.members ?: emptyList(),
            lastMessageId = preview?.id ?: existing?.lastMessageId,
            lastMessageAt = parseTime(preview?.createdDateTime) ?: existing?.lastMessageAt ?: parseTime(c.lastUpdatedDateTime),
            lastMessagePreview = when {
                preview == null -> existing?.lastMessagePreview
                preview.isDeleted == true -> DELETED_PREVIEW
                else -> PlainText.truncate(PlainText.fromBody(preview.body?.content, preview.body?.contentType), PREVIEW_MAX_CHARS)
            },
            lastMessageFromId = if (preview == null) existing?.lastMessageFromId else preview.from?.user?.id,
            lastMessageFromName = if (preview == null) {
                existing?.lastMessageFromName
            } else {
                preview.from?.user?.displayName ?: preview.from?.application?.displayName
            },
            lastReadAt = maxDate(parseTime(c.viewpoint?.lastMessageReadDateTime), existing?.lastReadAt),
            isHidden = c.viewpoint?.isHidden ?: existing?.isHidden ?: false,
            meetingJoinUrl = c.onlineMeetingInfo?.joinWebUrl ?: existing?.meetingJoinUrl,
        )
    }

    /**
     * The read marker only moves forward: the server's value can lag behind a mark made locally a moment ago, and a stale value
     * must not turn a chat the user just read back into an unread one.
     */
    fun maxDate(a: Instant?, b: Instant?): Instant? = if (a != null && b != null) (if (a >= b) a else b) else a ?: b

    // ---------------- Messages ----------------

    fun toReaction(r: GraphChatMessageReaction): MessageReaction {
        val custom = ReactionKeys.CUSTOM_TYPE.equals(r.reactionType, ignoreCase = true) || !r.reactionContentUrl.isNullOrEmpty()
        return MessageReaction(
            reactionType = if (custom) ReactionKeys.CUSTOM_TYPE else normalizeReaction(r.reactionType.orEmpty()),
            userId = r.user?.user?.id,
            displayName = r.user?.user?.displayName,
            createdAt = parseTime(r.createdDateTime),
            reactionName = if (custom) nullIfBlank(r.displayName) else null,
            contentUrl = if (custom) nullIfBlank(r.reactionContentUrl) else null,
        )
    }

    fun toMessage(m: GraphChatMessage, chatId: String): ChatMessage {
        val created = parseTime(m.createdDateTime) ?: Instant.EPOCH
        return ChatMessage(
            id = m.id,
            chatId = m.chatId ?: chatId,
            kind = when (m.messageType) {
                "message" -> MessageKind.Message
                "systemEventMessage" -> MessageKind.SystemEvent
                else -> MessageKind.Unknown
            },
            state = MessageState.Sent,
            replyToId = m.replyToId,
            fromUserId = m.from?.user?.id,
            fromDisplayName = m.from?.user?.displayName ?: m.from?.application?.displayName ?: m.from?.device?.displayName,
            createdAt = created,
            lastModifiedAt = parseTime(m.lastModifiedDateTime) ?: created,
            lastEditedAt = parseTime(m.lastEditedDateTime),
            deletedAt = parseTime(m.deletedDateTime),
            bodyContentType = m.body?.contentType ?: "text",
            bodyContent = m.body?.content ?: "",
            reactions = m.reactions.orEmpty().filter { !it.reactionType.isNullOrEmpty() }.map(::toReaction),
            mentions = m.mentions.orEmpty().map { MessageMention(it.id, it.mentionText ?: "", it.mentioned?.user?.id) },
            attachments = m.attachments.orEmpty().map { MessageAttachment(it.id, it.contentType, it.contentUrl, it.name, it.content, it.thumbnailUrl) },
        )
    }

    fun toPresence(p: GraphPresence): PresenceInfo? =
        p.id?.let { PresenceInfo(it, p.availability ?: "PresenceUnknown", p.activity ?: "PresenceUnknown") }

    fun toPerson(u: GraphUser): PersonResult =
        PersonResult(u.id, u.displayName ?: u.userPrincipalName ?: u.mail ?: u.id, u.mail ?: u.userPrincipalName, u.jobTitle)

    /** Legacy Teams reaction names (like, heart, laugh, surprised, sad, angry) mapped to the Unicode emoji used by setReaction. */
    fun normalizeReaction(reaction: String): String = when (reaction) {
        "like" -> "👍"
        "heart" -> "❤️"
        "laugh" -> "😆"
        "surprised" -> "😮"
        "sad" -> "😢"
        "angry" -> "😡"
        else -> reaction
    }

    private fun nullIfBlank(s: String?): String? = if (s.isNullOrBlank()) null else s.trim()
}
