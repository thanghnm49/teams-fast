namespace TeamsFast.Core.Models;

/// <summary>A signed-in account. <see cref="AccountKey"/> is a stable, filesystem-safe identifier used to isolate local data.</summary>
public sealed record AccountInfo(
    string HomeAccountId,
    string TenantId,
    string UserId,
    string Username,
    string? DisplayName)
{
    /// <summary>SHA-256 derived key (hex, 32 chars) used for per-account storage folders. Never contains the raw identifier.</summary>
    public string AccountKey { get; } = ComputeKey(HomeAccountId);

    private static string ComputeKey(string id)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }
}

public sealed record UserProfile(
    string Id,
    string DisplayName,
    string? Mail,
    string? UserPrincipalName,
    string? JobTitle);

public enum ChatKind
{
    Unknown = 0,
    OneOnOne = 1,
    Group = 2,
    Meeting = 3,
}

public sealed record ChatMember(string? UserId, string DisplayName, string? Email);

public sealed record ChatSummary
{
    public required string Id { get; init; }
    public ChatKind Kind { get; init; }
    public string? Topic { get; init; }
    public string? WebUrl { get; init; }
    public IReadOnlyList<ChatMember> Members { get; init; } = [];
    public string? LastMessageId { get; init; }
    public DateTimeOffset? LastMessageAt { get; init; }
    public string? LastMessagePreview { get; init; }
    public string? LastMessageFromId { get; init; }
    public string? LastMessageFromName { get; init; }
    public DateTimeOffset? LastReadAt { get; init; }
    public bool IsHidden { get; init; }

    /// <summary>The TeamsFast-local folder holding this chat (<see cref="ChatFolder"/>), or null for "Recent". Stored apart from the payload.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? FolderId { get; init; }

    /// <summary>The folder a folder rule puts this chat in, when the user has not placed it by hand. Computed, never stored.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? AutoFolderId { get; init; }

    /// <summary>Where the sidebar shows the chat: the folder it was moved to by hand, else the one its folder rules pick.</summary>
    public string? EffectiveFolderId => FolderId ?? AutoFolderId;

    public bool IsFavorite => FolderId == ChatFolder.FavoritesId;
    public string? MeetingJoinUrl { get; init; }

    /// <summary>
    /// Unread when the latest message is newer than the user's read marker and was not sent by the user.
    /// Derived from <c>chat.viewpoint.lastMessageReadDateTime</c> (Graph v1.0).
    /// </summary>
    public bool IsUnread(string? myUserId) =>
        LastMessageAt is { } last
        && (LastReadAt is null || last > LastReadAt.Value)
        && !string.Equals(LastMessageFromId, myUserId, StringComparison.OrdinalIgnoreCase);

    /// <summary>Human-readable title: topic, else other members' names.</summary>
    public string DisplayTitle(string? myUserId)
    {
        if (!string.IsNullOrWhiteSpace(Topic))
        {
            return Topic!;
        }

        var others = Members
            .Where(m => !string.Equals(m.UserId, myUserId, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.DisplayName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToList();
        if (others.Count == 0)
        {
            return Kind == ChatKind.OneOnOne ? "Chat" : "Group chat";
        }

        return others.Count <= 4
            ? string.Join(", ", others)
            : string.Join(", ", others.Take(3)) + $" +{others.Count - 3}";
    }

    /// <summary>The other participant of a 1:1 chat, if known.</summary>
    public ChatMember? Peer(string? myUserId) =>
        Kind == ChatKind.OneOnOne
            ? Members.FirstOrDefault(m => !string.Equals(m.UserId, myUserId, StringComparison.OrdinalIgnoreCase))
            : null;
}

public enum MessageKind
{
    Message = 0,
    SystemEvent = 1,
    Unknown = 2,
}

public enum MessageState
{
    /// <summary>Confirmed by Microsoft Graph.</summary>
    Sent = 0,
    /// <summary>Optimistic local message, request in flight.</summary>
    Pending = 1,
    /// <summary>Send failed; user may retry or discard.</summary>
    Failed = 2,
}

/// <param name="DisplayName">The reacting user's name when Graph sent one (it usually does not).</param>
/// <param name="ReactionName">Custom reactions only: the reaction's own name.</param>
/// <param name="ContentUrl">Custom reactions only: the image url.</param>
public sealed record MessageReaction(string ReactionType, string? UserId, string? DisplayName, DateTimeOffset? CreatedAt, string? ReactionName = null, string? ContentUrl = null);

public sealed record MessageMention(int Id, string Text, string? UserId);

public sealed record MessageAttachment(string? Id, string? ContentType, string? ContentUrl, string? Name, string? Content, string? ThumbnailUrl);

public sealed record ChatMessageItem
{
    /// <summary>Graph message id, or <c>local:{ClientId}</c> for optimistic messages.</summary>
    public required string Id { get; init; }
    public required string ChatId { get; init; }
    public string? ClientId { get; init; }
    public MessageKind Kind { get; init; }
    public MessageState State { get; init; }
    public string? ReplyToId { get; init; }
    public string? FromUserId { get; init; }
    public string? FromDisplayName { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset LastModifiedAt { get; init; }
    public DateTimeOffset? LastEditedAt { get; init; }
    public DateTimeOffset? DeletedAt { get; init; }
    public string BodyContentType { get; init; } = "html";
    public string BodyContent { get; init; } = string.Empty;
    public IReadOnlyList<MessageReaction> Reactions { get; init; } = [];
    public IReadOnlyList<MessageMention> Mentions { get; init; } = [];
    public IReadOnlyList<MessageAttachment> Attachments { get; init; } = [];
    public string? ErrorMessage { get; init; }

    /// <summary>Channel posts only: optional post subject.</summary>
    public string? Subject { get; init; }

    /// <summary>Channel posts only: number of (non-deleted) replies known locally.</summary>
    public int ReplyCount { get; init; }

    /// <summary>Channel posts only: Graph reported more replies than were returned, so <see cref="ReplyCount"/> is a lower bound.</summary>
    public bool HasMoreReplies { get; init; }

    /// <summary>Channel posts only: time of the newest known reply.</summary>
    public DateTimeOffset? LastReplyAt { get; init; }

    public bool IsDeleted => DeletedAt is not null;

    public static string LocalId(string clientId) => "local:" + clientId;

    public bool IsLocal => Id.StartsWith("local:", StringComparison.Ordinal);

    /// <summary>
    /// True when nothing a reader can see or a store keeps would change if <paramref name="other"/> replaced this message: same id, state,
    /// timestamps, body, subject, reply summary, reactions (type, user, name, time), mentions and attachments. Record equality is not
    /// enough because the lists compare by reference. Used to drop poll results that match what is already cached.
    /// </summary>
    public bool ContentEquals(ChatMessageItem? other) =>
        other is not null
        && (ReferenceEquals(this, other)
            || (Id == other.Id
                && ChatId == other.ChatId
                && ClientId == other.ClientId
                && Kind == other.Kind
                && State == other.State
                && ReplyToId == other.ReplyToId
                && FromUserId == other.FromUserId
                && FromDisplayName == other.FromDisplayName
                && CreatedAt == other.CreatedAt
                && LastModifiedAt == other.LastModifiedAt
                && LastEditedAt == other.LastEditedAt
                && DeletedAt == other.DeletedAt
                && ErrorMessage == other.ErrorMessage
                && Subject == other.Subject
                && ReplyCount == other.ReplyCount
                && HasMoreReplies == other.HasMoreReplies
                && LastReplyAt == other.LastReplyAt
                && string.Equals(BodyContentType, other.BodyContentType, StringComparison.Ordinal)
                && string.Equals(BodyContent, other.BodyContent, StringComparison.Ordinal)
                && Reactions.SequenceEqual(other.Reactions)
                && Mentions.SequenceEqual(other.Mentions)
                && Attachments.SequenceEqual(other.Attachments)));
}

public sealed record TeamInfo(string Id, string DisplayName, string? Description, bool IsArchived);

public enum ChannelMembership
{
    Standard = 0,
    Private = 1,
    Shared = 2,
}

public sealed record ChannelInfo(string Id, string TeamId, string DisplayName, string? Description, ChannelMembership Membership, string? WebUrl)
{
    /// <summary>The "General" channel of a team (Graph has no flag for it; Teams names it General in every locale's API response).</summary>
    public bool IsGeneral => string.Equals(DisplayName, "General", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Conversation keys used to store channel messages next to chat messages without colliding with chat ids.
/// Graph team/channel/message ids never contain '|'.
/// </summary>
public static class ConversationKey
{
    private const string ChannelPrefix = "channel|";
    private const string ThreadPrefix = "thread|";

    public static string ChannelPosts(string teamId, string channelId) => ChannelPrefix + teamId + "|" + channelId;

    public static string Thread(string teamId, string channelId, string rootId) => ThreadPrefix + teamId + "|" + channelId + "|" + rootId;

    public static bool IsChannelOrThread(string key) =>
        key.StartsWith(ChannelPrefix, StringComparison.Ordinal) || key.StartsWith(ThreadPrefix, StringComparison.Ordinal);

    /// <summary>Parses a channel or thread key. <paramref name="rootId"/> is null for channel post keys.</summary>
    public static bool TryParse(string key, out string teamId, out string channelId, out string? rootId)
    {
        teamId = channelId = string.Empty;
        rootId = null;
        string[] parts;
        if (key.StartsWith(ChannelPrefix, StringComparison.Ordinal))
        {
            parts = key[ChannelPrefix.Length..].Split('|');
            if (parts.Length != 2)
            {
                return false;
            }
        }
        else if (key.StartsWith(ThreadPrefix, StringComparison.Ordinal))
        {
            parts = key[ThreadPrefix.Length..].Split('|');
            if (parts.Length != 3)
            {
                return false;
            }

            rootId = parts[2];
        }
        else
        {
            return false;
        }

        teamId = parts[0];
        channelId = parts[1];
        return teamId.Length > 0 && channelId.Length > 0 && (rootId is null || rootId.Length > 0);
    }
}

public sealed record PresenceInfo(string UserId, string Availability, string Activity);

/// <summary>Availability values accepted by <c>setUserPreferredPresence</c> (Graph v1.0), paired with the required activity.</summary>
public static class PreferredPresence
{
    public static readonly IReadOnlyList<(string Availability, string Activity, string Label)> Options =
    [
        ("Available", "Available", "Available"),
        ("Busy", "Busy", "Busy"),
        ("DoNotDisturb", "DoNotDisturb", "Do not disturb"),
        ("BeRightBack", "BeRightBack", "Be right back"),
        ("Away", "Away", "Appear away"),
        ("Offline", "OffWork", "Appear offline"),
    ];
}

public enum ConnectionState
{
    Connecting = 0,
    Online = 1,
    Offline = 2,
    Throttled = 3,
    AuthenticationRequired = 4,
}
