package com.teamsfast.core.model

import java.time.Instant

enum class MessageKind { Message, SystemEvent, Unknown }

enum class MessageState {
    /** Confirmed by Microsoft Graph. */
    Sent,

    /** Optimistic local message, request in flight. */
    Pending,

    /** Send failed; the user may retry or discard. */
    Failed,
}

/** [displayName]: the reacting user's name when Graph sent one (it usually does not). [reactionName]/[contentUrl]: custom reactions only. */
data class MessageReaction(
    val reactionType: String,
    val userId: String?,
    val displayName: String?,
    val createdAt: Instant?,
    val reactionName: String? = null,
    val contentUrl: String? = null,
)

data class MessageMention(val id: Int, val text: String, val userId: String?)

data class MessageAttachment(
    val id: String?,
    val contentType: String?,
    val contentUrl: String?,
    val name: String?,
    val content: String?,
    val thumbnailUrl: String?,
)

/** One chat message. Data-class equality compares every visible and stored field (lists by content), so `==` is the desktop `ContentEquals`. */
data class ChatMessage(
    /** Graph message id, or `local:{clientId}` for optimistic messages. */
    val id: String,
    val chatId: String,
    val clientId: String? = null,
    val kind: MessageKind = MessageKind.Message,
    val state: MessageState = MessageState.Sent,
    val replyToId: String? = null,
    val fromUserId: String? = null,
    val fromDisplayName: String? = null,
    val createdAt: Instant,
    val lastModifiedAt: Instant = createdAt,
    val lastEditedAt: Instant? = null,
    val deletedAt: Instant? = null,
    val bodyContentType: String = "html",
    val bodyContent: String = "",
    val reactions: List<MessageReaction> = emptyList(),
    val mentions: List<MessageMention> = emptyList(),
    val attachments: List<MessageAttachment> = emptyList(),
    val errorMessage: String? = null,
) {
    val isDeleted: Boolean get() = deletedAt != null
    val isLocal: Boolean get() = id.startsWith(LOCAL_PREFIX)

    fun isFrom(userId: String?): Boolean = !userId.isNullOrEmpty() && fromUserId.equals(userId, ignoreCase = true)

    companion object {
        const val LOCAL_PREFIX = "local:"
        fun localId(clientId: String) = LOCAL_PREFIX + clientId
    }
}

/** Graph `presence` (availability e.g. Available, Busy, DoNotDisturb, Away, Offline). */
data class PresenceInfo(val userId: String, val availability: String, val activity: String)

/** A person found by the new-chat search. */
data class PersonResult(val id: String, val displayName: String, val mail: String?, val jobTitle: String?)

/** Per-chat sync bookkeeping stored next to the chat row. */
data class ChatSyncState(val cursor: Instant?, val hasMoreHistory: Boolean, val oldestLoaded: Instant?)
