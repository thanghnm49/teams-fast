using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeamsFast.Graph.Dto;

// DTOs mirror Microsoft Graph v1.0 resource shapes (only the properties this client uses).
// Unknown properties are ignored; enum-like strings are kept as strings to tolerate unknownFutureValue.

public sealed class GraphCollection<T>
{
    [JsonPropertyName("value")]
    public List<T> Value { get; set; } = [];

    [JsonPropertyName("@odata.nextLink")]
    public string? NextLink { get; set; }

    [JsonPropertyName("@odata.deltaLink")]
    public string? DeltaLink { get; set; }
}

public sealed class GraphUser
{
    public string Id { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string? Mail { get; set; }
    public string? UserPrincipalName { get; set; }
    public string? JobTitle { get; set; }
}

public sealed class GraphIdentity
{
    public string? Id { get; set; }
    public string? DisplayName { get; set; }
    public string? UserIdentityType { get; set; }
    public string? TenantId { get; set; }
}

public sealed class GraphIdentitySet
{
    public GraphIdentity? User { get; set; }
    public GraphIdentity? Application { get; set; }
    public GraphIdentity? Device { get; set; }
}

public sealed class GraphItemBody
{
    public string? ContentType { get; set; }
    public string? Content { get; set; }
}

public sealed class GraphChatViewpoint
{
    public bool? IsHidden { get; set; }
    public DateTimeOffset? LastMessageReadDateTime { get; set; }
}

public sealed class GraphChatMessageInfo
{
    public string? Id { get; set; }
    public DateTimeOffset? CreatedDateTime { get; set; }
    public bool? IsDeleted { get; set; }
    public string? MessageType { get; set; }
    public GraphItemBody? Body { get; set; }
    public GraphIdentitySet? From { get; set; }
}

public sealed class GraphOnlineMeetingInfo
{
    public string? CalendarEventId { get; set; }
    public string? JoinWebUrl { get; set; }
}

public sealed class GraphConversationMember
{
    public string? Id { get; set; }
    public string? DisplayName { get; set; }
    public string? UserId { get; set; }
    public string? Email { get; set; }
    public string? TenantId { get; set; }
    public List<string>? Roles { get; set; }
}

public sealed class GraphChat
{
    public string Id { get; set; } = string.Empty;
    public string? Topic { get; set; }
    public string? ChatType { get; set; }
    public DateTimeOffset? CreatedDateTime { get; set; }
    public DateTimeOffset? LastUpdatedDateTime { get; set; }
    public string? TenantId { get; set; }
    public string? WebUrl { get; set; }
    public GraphChatViewpoint? Viewpoint { get; set; }
    public GraphChatMessageInfo? LastMessagePreview { get; set; }
    public GraphOnlineMeetingInfo? OnlineMeetingInfo { get; set; }
    public List<GraphConversationMember>? Members { get; set; }
}

public sealed class GraphMentionedIdentitySet
{
    public GraphIdentity? User { get; set; }
    public GraphIdentity? Application { get; set; }
    public GraphIdentity? Conversation { get; set; }
}

public sealed class GraphChatMessageMention
{
    public int Id { get; set; }
    public string? MentionText { get; set; }
    public GraphMentionedIdentitySet? Mentioned { get; set; }
}

public sealed class GraphReactionIdentitySet
{
    public GraphIdentity? User { get; set; }
}

public sealed class GraphChatMessageReaction
{
    public string? ReactionType { get; set; }
    public string? DisplayName { get; set; }

    /// <summary>Custom reactions only: the image of the reaction.</summary>
    public string? ReactionContentUrl { get; set; }

    public DateTimeOffset? CreatedDateTime { get; set; }
    public GraphReactionIdentitySet? User { get; set; }
}

public sealed class GraphChatMessageAttachment
{
    public string? Id { get; set; }
    public string? ContentType { get; set; }
    public string? ContentUrl { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Content { get; set; }

    public string? Name { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThumbnailUrl { get; set; }
}

public sealed class GraphChatMessage
{
    public string Id { get; set; } = string.Empty;
    public string? ReplyToId { get; set; }
    public string? Etag { get; set; }
    public string? MessageType { get; set; }
    public DateTimeOffset? CreatedDateTime { get; set; }
    public DateTimeOffset? LastModifiedDateTime { get; set; }
    public DateTimeOffset? LastEditedDateTime { get; set; }
    public DateTimeOffset? DeletedDateTime { get; set; }
    public string? ChatId { get; set; }
    public string? Subject { get; set; }
    public GraphIdentitySet? From { get; set; }
    public GraphItemBody? Body { get; set; }
    public List<GraphChatMessageAttachment>? Attachments { get; set; }
    public List<GraphChatMessageMention>? Mentions { get; set; }
    public List<GraphChatMessageReaction>? Reactions { get; set; }

    /// <summary>Channel posts with <c>$expand=replies</c> only.</summary>
    public List<GraphChatMessage>? Replies { get; set; }

    /// <summary>Present when a post has more replies than were expanded.</summary>
    [JsonPropertyName("replies@odata.nextLink")]
    public string? RepliesNextLink { get; set; }
}

public sealed class GraphTeam
{
    public string Id { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string? Description { get; set; }
    public bool? IsArchived { get; set; }
}

public sealed class GraphChannel
{
    public string Id { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string? Description { get; set; }
    public string? MembershipType { get; set; }
    public string? WebUrl { get; set; }
}

public sealed class GraphPresence
{
    public string? Id { get; set; }
    public string? Availability { get; set; }
    public string? Activity { get; set; }
}

public sealed class GraphError
{
    public GraphErrorDetail? Error { get; set; }
}

public sealed class GraphErrorDetail
{
    public string? Code { get; set; }
    public string? Message { get; set; }
    public GraphInnerError? InnerError { get; set; }
}

public sealed class GraphInnerError
{
    [JsonPropertyName("request-id")]
    public string? RequestId { get; set; }

    [JsonPropertyName("client-request-id")]
    public string? ClientRequestId { get; set; }

    public string? Code { get; set; }
}

// ---- Request bodies ----

public sealed class SendMessageRequest
{
    public GraphItemBody Body { get; set; } = new();

    /// <summary>Channel posts only (optional subject line).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Subject { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<GraphChatMessageMention>? Mentions { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<GraphChatMessageAttachment>? Attachments { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<HostedContentUpload>? HostedContents { get; set; }
}

public sealed class HostedContentUpload
{
    [JsonPropertyName("@microsoft.graph.temporaryId")]
    public string TemporaryId { get; set; } = "1";

    public string ContentBytes { get; set; } = string.Empty;

    public string ContentType { get; set; } = "image/png";
}

public sealed class UpdateMessageRequest
{
    public GraphItemBody Body { get; set; } = new();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<GraphChatMessageMention>? Mentions { get; set; }
}

public sealed class ReactionRequest
{
    public string ReactionType { get; set; } = string.Empty;
}

public sealed class TeamworkUserIdentity
{
    public string Id { get; set; } = string.Empty;
    public string? TenantId { get; set; }
}

/// <summary>Body of markChatReadForUser, hideForUser and unhideForUser: <c>{ "user": teamworkUserIdentity }</c>.</summary>
public sealed class MarkChatReadRequest
{
    public TeamworkUserIdentity User { get; set; } = new();
}

public sealed class PresenceIdsRequest
{
    public List<string> Ids { get; set; } = [];
}

public sealed class PreferredPresenceRequest
{
    public string Availability { get; set; } = string.Empty;
    public string Activity { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpirationDuration { get; set; }
}

public sealed class SessionPresenceRequest
{
    public string SessionId { get; set; } = string.Empty;
    public string Availability { get; set; } = string.Empty;
    public string Activity { get; set; } = string.Empty;
    public string ExpirationDuration { get; set; } = "PT1H";
}

public sealed class ClearSessionPresenceRequest
{
    public string SessionId { get; set; } = string.Empty;
}

public sealed class CreateChatMember
{
    [JsonPropertyName("@odata.type")]
    public string ODataType { get; set; } = "#microsoft.graph.aadUserConversationMember";

    public List<string> Roles { get; set; } = ["owner"];

    [JsonPropertyName("user@odata.bind")]
    public string UserBind { get; set; } = string.Empty;
}

public sealed class CreateChatRequest
{
    public string ChatType { get; set; } = "oneOnOne";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Topic { get; set; }

    public List<CreateChatMember> Members { get; set; } = [];
}

public sealed class EmptyRequest
{
}

// ---- Microsoft Search (POST /search/query) ----

public sealed class SearchQueryRequest
{
    public List<SearchRequestItem> Requests { get; set; } = [];
}

public sealed class SearchRequestItem
{
    public List<string> EntityTypes { get; set; } = [];

    public SearchQueryString Query { get; set; } = new();

    public int From { get; set; }

    public int Size { get; set; }
}

public sealed class SearchQueryString
{
    public string QueryString { get; set; } = string.Empty;
}

public sealed class SearchQueryResponse
{
    public List<SearchResponseItem> Value { get; set; } = [];
}

public sealed class SearchResponseItem
{
    public List<string>? SearchTerms { get; set; }

    public List<SearchHitsContainer>? HitsContainers { get; set; }
}

public sealed class SearchHitsContainer
{
    public List<SearchHit>? Hits { get; set; }

    public int? Total { get; set; }

    public bool? MoreResultsAvailable { get; set; }
}

public sealed class SearchHit
{
    public string? HitId { get; set; }

    public int? Rank { get; set; }

    /// <summary>Snippet with <c>&lt;c0&gt;</c> match markers and <c>&lt;ddd/&gt;</c> truncation markers.</summary>
    public string? Summary { get; set; }

    public SearchChatMessageResource? Resource { get; set; }
}

/// <summary>The chatMessage resource as returned inside a search hit (a subset of chatMessage; <c>from</c> is an email address).</summary>
public sealed class SearchChatMessageResource
{
    public string? Id { get; set; }

    public DateTimeOffset? CreatedDateTime { get; set; }

    public DateTimeOffset? LastModifiedDateTime { get; set; }

    public string? Subject { get; set; }

    public string? WebLink { get; set; }

    public string? ChatId { get; set; }

    public string? ReplyToId { get; set; }

    public SearchMessageFrom? From { get; set; }

    public SearchChannelIdentity? ChannelIdentity { get; set; }
}

public sealed class SearchMessageFrom
{
    public SearchEmailAddress? EmailAddress { get; set; }

    public GraphIdentity? User { get; set; }
}

public sealed class SearchEmailAddress
{
    public string? Name { get; set; }

    public string? Address { get; set; }
}

public sealed class SearchChannelIdentity
{
    public string? TeamId { get; set; }

    public string? ChannelId { get; set; }
}

// ---- Calendar (GET /me/calendarView) ----

public sealed class GraphDateTimeTimeZone
{
    /// <summary>Local wall-clock time in <see cref="TimeZone"/>, without an offset (e.g. 2026-11-27T09:00:00.0000000).</summary>
    public string? DateTime { get; set; }

    public string? TimeZone { get; set; }
}

public sealed class GraphLocation
{
    public string? DisplayName { get; set; }
}

public sealed class GraphEmailAddress
{
    public string? Name { get; set; }

    public string? Address { get; set; }
}

public sealed class GraphRecipient
{
    public GraphEmailAddress? EmailAddress { get; set; }
}

public sealed class GraphOnlineMeeting
{
    public string? JoinUrl { get; set; }
}

public sealed class GraphEvent
{
    public string Id { get; set; } = string.Empty;
    public string? Subject { get; set; }
    public GraphDateTimeTimeZone? Start { get; set; }
    public GraphDateTimeTimeZone? End { get; set; }
    public bool? IsAllDay { get; set; }
    public bool? IsCancelled { get; set; }
    public bool? IsOnlineMeeting { get; set; }
    public string? ShowAs { get; set; }
    public string? WebLink { get; set; }
    public GraphLocation? Location { get; set; }
    public GraphRecipient? Organizer { get; set; }
    public GraphOnlineMeeting? OnlineMeeting { get; set; }
}

// ---- Files (OneDrive / SharePoint drive items) ----

public sealed class GraphDriveItemReference
{
    public string? DriveId { get; set; }
    public string? Id { get; set; }
}

public sealed class GraphFileFacet
{
    public string? MimeType { get; set; }
}

public sealed class GraphDriveItem
{
    public string Id { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? WebUrl { get; set; }
    public string? ETag { get; set; }
    public long? Size { get; set; }
    public GraphDriveItemReference? ParentReference { get; set; }

    /// <summary>Present for files (not folders); carries the mime type.</summary>
    public GraphFileFacet? File { get; set; }

    /// <summary>Short-lived pre-authenticated content URL (not on graph.microsoft.com; never gets the token).</summary>
    [JsonPropertyName("@microsoft.graph.downloadUrl")]
    public string? DownloadUrl { get; set; }
}

public sealed class CreateUploadSessionRequest
{
    public UploadSessionItem Item { get; set; } = new();
}

public sealed class UploadSessionItem
{
    [JsonPropertyName("@microsoft.graph.conflictBehavior")]
    public string ConflictBehavior { get; set; } = "rename";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; set; }
}

public sealed class GraphUploadSession
{
    public string? UploadUrl { get; set; }
    public DateTimeOffset? ExpirationDateTime { get; set; }
    public List<string>? NextExpectedRanges { get; set; }
}

public sealed class DriveInviteRequest
{
    public List<DriveRecipient> Recipients { get; set; } = [];
    public List<string> Roles { get; set; } = ["read"];
    public bool RequireSignIn { get; set; } = true;
    public bool SendInvitation { get; set; }
}

public sealed class DriveRecipient
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Email { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ObjectId { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    PropertyNameCaseInsensitive = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(GraphCollection<GraphChat>))]
[JsonSerializable(typeof(GraphCollection<GraphChatMessage>))]
[JsonSerializable(typeof(GraphCollection<GraphConversationMember>))]
[JsonSerializable(typeof(GraphCollection<GraphUser>))]
[JsonSerializable(typeof(GraphCollection<GraphPresence>))]
[JsonSerializable(typeof(GraphCollection<GraphTeam>))]
[JsonSerializable(typeof(GraphCollection<GraphChannel>))]
[JsonSerializable(typeof(GraphChat))]
[JsonSerializable(typeof(GraphChatMessage))]
[JsonSerializable(typeof(GraphUser))]
[JsonSerializable(typeof(GraphPresence))]
[JsonSerializable(typeof(GraphError))]
[JsonSerializable(typeof(SendMessageRequest))]
[JsonSerializable(typeof(UpdateMessageRequest))]
[JsonSerializable(typeof(ReactionRequest))]
[JsonSerializable(typeof(MarkChatReadRequest))]
[JsonSerializable(typeof(PresenceIdsRequest))]
[JsonSerializable(typeof(PreferredPresenceRequest))]
[JsonSerializable(typeof(SessionPresenceRequest))]
[JsonSerializable(typeof(ClearSessionPresenceRequest))]
[JsonSerializable(typeof(CreateChatRequest))]
[JsonSerializable(typeof(EmptyRequest))]
[JsonSerializable(typeof(SearchQueryRequest))]
[JsonSerializable(typeof(SearchQueryResponse))]
[JsonSerializable(typeof(GraphCollection<GraphEvent>))]
[JsonSerializable(typeof(GraphDriveItem))]
[JsonSerializable(typeof(CreateUploadSessionRequest))]
[JsonSerializable(typeof(GraphUploadSession))]
[JsonSerializable(typeof(DriveInviteRequest))]
[JsonSerializable(typeof(JsonElement))]
public sealed partial class GraphJsonContext : JsonSerializerContext
{
}
