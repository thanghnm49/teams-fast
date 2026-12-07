package com.teamsfast.core.model

import java.security.MessageDigest
import java.time.Instant

/** A signed-in account. [homeAccountId] is `<objectId>.<tenantId>` (MSAL home account id). */
data class AccountInfo(
    val homeAccountId: String,
    val tenantId: String,
    val userId: String,
    val username: String,
    val displayName: String? = null,
) {
    /** SHA-256 derived key (hex, 32 chars) used for per-account storage file names. Never contains the raw identifier. */
    val accountKey: String get() = computeKey(homeAccountId)

    companion object {
        fun computeKey(id: String): String {
            val hash = MessageDigest.getInstance("SHA-256").digest(id.toByteArray(Charsets.UTF_8))
            return hash.copyOf(16).joinToString("") { "%02x".format(it) }
        }
    }
}

/** Minimal user profile (`GET /me`). */
data class UserProfile(
    val id: String,
    val displayName: String,
    val mail: String?,
    val userPrincipalName: String?,
    val jobTitle: String?,
)

enum class ChatKind { Unknown, OneOnOne, Group, Meeting }

data class ChatMember(val userId: String?, val displayName: String, val email: String?)

data class ChatSummary(
    val id: String,
    val kind: ChatKind = ChatKind.Unknown,
    val topic: String? = null,
    val webUrl: String? = null,
    val members: List<ChatMember> = emptyList(),
    val lastMessageId: String? = null,
    val lastMessageAt: Instant? = null,
    val lastMessagePreview: String? = null,
    val lastMessageFromId: String? = null,
    val lastMessageFromName: String? = null,
    val lastReadAt: Instant? = null,
    val isHidden: Boolean = false,
    val meetingJoinUrl: String? = null,
) {
    /**
     * Unread when the latest message is newer than the user's read marker and was not sent by the user
     * (derived from `chat.viewpoint.lastMessageReadDateTime`).
     */
    fun isUnread(myUserId: String?): Boolean {
        val last = lastMessageAt ?: return false
        val read = lastReadAt
        return (read == null || last.isAfter(read)) && !lastMessageFromId.equals(myUserId, ignoreCase = true)
    }

    /** Human-readable title: topic, else the other members' names. */
    fun displayTitle(myUserId: String?): String {
        if (!topic.isNullOrBlank()) return topic
        val others = members.filter { !it.userId.equals(myUserId, ignoreCase = true) }
            .map { it.displayName }.filter { it.isNotBlank() }
        if (others.isEmpty()) return if (kind == ChatKind.OneOnOne) "Chat" else "Group chat"
        return if (others.size <= 4) others.joinToString(", ") else others.take(3).joinToString(", ") + " +${others.size - 3}"
    }

    /** The other participant of a 1:1 chat, if known. */
    fun peer(myUserId: String?): ChatMember? =
        if (kind == ChatKind.OneOnOne) members.firstOrNull { !it.userId.equals(myUserId, ignoreCase = true) } else null
}
