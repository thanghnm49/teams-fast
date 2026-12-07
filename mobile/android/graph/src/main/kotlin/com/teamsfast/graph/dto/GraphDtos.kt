package com.teamsfast.graph.dto

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable

// DTOs mirror Microsoft Graph v1.0 resource shapes (only the properties this client uses).
// Unknown properties are ignored; enum-like values stay strings to tolerate unknownFutureValue; timestamps stay ISO-8601 strings.

@Serializable
data class GraphCollection<T>(
    val value: List<T> = emptyList(),
    @SerialName("@odata.nextLink") val nextLink: String? = null,
    @SerialName("@odata.deltaLink") val deltaLink: String? = null,
)

@Serializable
data class GraphUser(
    val id: String = "",
    val displayName: String? = null,
    val mail: String? = null,
    val userPrincipalName: String? = null,
    val jobTitle: String? = null,
)

@Serializable
data class GraphIdentity(
    val id: String? = null,
    val displayName: String? = null,
    val userIdentityType: String? = null,
    val tenantId: String? = null,
)

@Serializable
data class GraphIdentitySet(
    val user: GraphIdentity? = null,
    val application: GraphIdentity? = null,
    val device: GraphIdentity? = null,
)

@Serializable
data class GraphItemBody(val contentType: String? = null, val content: String? = null)

@Serializable
data class GraphChatViewpoint(
    val isHidden: Boolean? = null,
    val lastMessageReadDateTime: String? = null,
)

@Serializable
data class GraphChatMessageInfo(
    val id: String? = null,
    val createdDateTime: String? = null,
    val isDeleted: Boolean? = null,
    val messageType: String? = null,
    val body: GraphItemBody? = null,
    val from: GraphIdentitySet? = null,
)

@Serializable
data class GraphOnlineMeetingInfo(val calendarEventId: String? = null, val joinWebUrl: String? = null)

@Serializable
data class GraphConversationMember(
    val id: String? = null,
    val displayName: String? = null,
    val userId: String? = null,
    val email: String? = null,
    val tenantId: String? = null,
    val roles: List<String>? = null,
)

@Serializable
data class GraphChat(
    val id: String = "",
    val topic: String? = null,
    val chatType: String? = null,
    val createdDateTime: String? = null,
    val lastUpdatedDateTime: String? = null,
    val tenantId: String? = null,
    val webUrl: String? = null,
    val viewpoint: GraphChatViewpoint? = null,
    val lastMessagePreview: GraphChatMessageInfo? = null,
    val onlineMeetingInfo: GraphOnlineMeetingInfo? = null,
    val members: List<GraphConversationMember>? = null,
)

@Serializable
data class GraphErrorBody(val code: String? = null, val message: String? = null)

@Serializable
data class GraphError(val error: GraphErrorBody? = null)

@Serializable
data class GraphMentionedIdentitySet(
    val user: GraphIdentity? = null,
    val application: GraphIdentity? = null,
    val conversation: GraphIdentity? = null,
)

@Serializable
data class GraphChatMessageMention(
    val id: Int = 0,
    val mentionText: String? = null,
    val mentioned: GraphMentionedIdentitySet? = null,
)

@Serializable
data class GraphReactionIdentitySet(val user: GraphIdentity? = null)

@Serializable
data class GraphChatMessageReaction(
    val reactionType: String? = null,
    val displayName: String? = null,
    /** Custom reactions only: the image of the reaction. */
    val reactionContentUrl: String? = null,
    val createdDateTime: String? = null,
    val user: GraphReactionIdentitySet? = null,
)

@Serializable
data class GraphChatMessageAttachment(
    val id: String? = null,
    val contentType: String? = null,
    val contentUrl: String? = null,
    val content: String? = null,
    val name: String? = null,
    val thumbnailUrl: String? = null,
)

@Serializable
data class GraphChatMessage(
    val id: String = "",
    val replyToId: String? = null,
    val messageType: String? = null,
    val createdDateTime: String? = null,
    val lastModifiedDateTime: String? = null,
    val lastEditedDateTime: String? = null,
    val deletedDateTime: String? = null,
    val chatId: String? = null,
    val subject: String? = null,
    val from: GraphIdentitySet? = null,
    val body: GraphItemBody? = null,
    val attachments: List<GraphChatMessageAttachment>? = null,
    val mentions: List<GraphChatMessageMention>? = null,
    val reactions: List<GraphChatMessageReaction>? = null,
)

@Serializable
data class GraphPresence(
    val id: String? = null,
    val availability: String? = null,
    val activity: String? = null,
)
