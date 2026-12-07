using TeamsFast.Core.Html;
using TeamsFast.Core.Models;
using TeamsFast.Graph.Dto;

namespace TeamsFast.Graph;

/// <summary>Maps Graph DTOs to domain models.</summary>
public static class GraphMapper
{
    public static UserProfile ToProfile(GraphUser u) =>
        new(u.Id, u.DisplayName ?? u.UserPrincipalName ?? u.Id, u.Mail, u.UserPrincipalName, u.JobTitle);

    public static ChatKind ToKind(string? chatType) => chatType switch
    {
        "oneOnOne" => ChatKind.OneOnOne,
        "group" => ChatKind.Group,
        "meeting" => ChatKind.Meeting,
        _ => ChatKind.Unknown,
    };

    public static ChatSummary ToChat(GraphChat c, ChatSummary? existing = null)
    {
        var preview = c.LastMessagePreview;
        if (preview?.CreatedDateTime is { } previewAt && existing?.LastMessageAt is { } known && previewAt < known)
        {
            // Graph's chat list lags behind a message the app already saw (it loaded or sent it): never move the summary back in time.
            preview = null;
        }

        var members = c.Members?
            .Select(m => new ChatMember(m.UserId, m.DisplayName ?? m.Email ?? "Unknown", m.Email))
            .ToList();

        return new ChatSummary
        {
            Id = c.Id,
            Kind = ToKind(c.ChatType),
            Topic = c.Topic,
            WebUrl = c.WebUrl,
            Members = members is { Count: > 0 } ? members : existing?.Members ?? [],
            LastMessageId = preview?.Id ?? existing?.LastMessageId,
            LastMessageAt = preview?.CreatedDateTime ?? existing?.LastMessageAt ?? c.LastUpdatedDateTime,
            LastMessagePreview = preview is null
                ? existing?.LastMessagePreview
                : preview.IsDeleted == true
                    ? "This message has been deleted."
                    : Truncate(MessageSanitizer.ToPlainText(preview.Body?.Content, preview.Body?.ContentType), 160),
            LastMessageFromId = preview is null ? existing?.LastMessageFromId : preview.From?.User?.Id,
            LastMessageFromName = preview is null ? existing?.LastMessageFromName : preview.From?.User?.DisplayName ?? preview.From?.Application?.DisplayName,
            LastReadAt = MaxDate(c.Viewpoint?.LastMessageReadDateTime, existing?.LastReadAt),
            IsHidden = c.Viewpoint?.IsHidden ?? existing?.IsHidden ?? false,
            FolderId = existing?.FolderId,
            MeetingJoinUrl = c.OnlineMeetingInfo?.JoinWebUrl ?? existing?.MeetingJoinUrl,
        };
    }

    /// <summary>
    /// The read marker only moves forward: the server's value can lag behind a mark made locally a moment ago, and a stale value must
    /// not turn a chat the user just read back into an unread one.
    /// </summary>
    public static DateTimeOffset? MaxDate(DateTimeOffset? a, DateTimeOffset? b) =>
        a is { } x && b is { } y ? (x >= y ? x : y) : a ?? b;

    internal static MessageReaction ToReaction(GraphChatMessageReaction r)
    {
        var custom = string.Equals(r.ReactionType, ReactionKeys.CustomType, StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(r.ReactionContentUrl);
        return new MessageReaction(
            custom ? ReactionKeys.CustomType : NormalizeReaction(r.ReactionType!),
            r.User?.User?.Id,
            r.User?.User?.DisplayName,
            r.CreatedDateTime,
            custom ? NullIfBlank(r.DisplayName) : null,
            custom ? NullIfBlank(r.ReactionContentUrl) : null);
    }

    public static ChatMessageItem ToMessage(GraphChatMessage m, string chatId)
    {
        var created = m.CreatedDateTime ?? DateTimeOffset.UnixEpoch;
        return new ChatMessageItem
        {
            Id = m.Id,
            ChatId = m.ChatId ?? chatId,
            Kind = m.MessageType switch
            {
                "message" => MessageKind.Message,
                "systemEventMessage" => MessageKind.SystemEvent,
                _ => MessageKind.Unknown,
            },
            State = MessageState.Sent,
            ReplyToId = m.ReplyToId,
            FromUserId = m.From?.User?.Id,
            FromDisplayName = m.From?.User?.DisplayName ?? m.From?.Application?.DisplayName ?? m.From?.Device?.DisplayName,
            CreatedAt = created,
            LastModifiedAt = m.LastModifiedDateTime ?? created,
            LastEditedAt = m.LastEditedDateTime,
            DeletedAt = m.DeletedDateTime,
            BodyContentType = m.Body?.ContentType ?? "text",
            BodyContent = m.Body?.Content ?? string.Empty,
            Reactions = m.Reactions?
                .Where(r => !string.IsNullOrEmpty(r.ReactionType))
                .Select(ToReaction)
                .ToList() ?? [],
            Mentions = m.Mentions?
                .Select(x => new MessageMention(x.Id, x.MentionText ?? string.Empty, x.Mentioned?.User?.Id))
                .ToList() ?? [],
            Attachments = m.Attachments?
                .Select(a => new MessageAttachment(a.Id, a.ContentType, a.ContentUrl, a.Name, a.Content, a.ThumbnailUrl))
                .ToList() ?? [],
        };
    }

    public static TeamInfo ToTeam(GraphTeam t) =>
        new(t.Id, string.IsNullOrWhiteSpace(t.DisplayName) ? "Team" : t.DisplayName!, t.Description, t.IsArchived ?? false);

    public static ChannelInfo ToChannel(GraphChannel c, string teamId) =>
        new(
            c.Id,
            teamId,
            string.IsNullOrWhiteSpace(c.DisplayName) ? "Channel" : c.DisplayName!,
            c.Description,
            c.MembershipType switch
            {
                "private" => ChannelMembership.Private,
                "shared" => ChannelMembership.Shared,
                _ => ChannelMembership.Standard,
            },
            c.WebUrl);

    /// <summary>
    /// Maps a channel post (and, when expanded, its replies). Root posts are keyed by
    /// <see cref="ConversationKey.ChannelPosts"/>, replies by <see cref="ConversationKey.Thread"/>.
    /// </summary>
    public static (ChatMessageItem Post, IReadOnlyList<ChatMessageItem> Replies) ToChannelPost(GraphChatMessage m, string teamId, string channelId)
    {
        if (m.ReplyToId is { Length: > 0 } parent)
        {
            return (ToChannelReply(m, teamId, channelId, parent), []);
        }

        var post = ToMessage(m, ConversationKey.ChannelPosts(teamId, channelId)) with { Subject = NullIfBlank(m.Subject) };
        if (m.Replies is null)
        {
            return (post, []);
        }

        var replies = m.Replies.Select(r => ToChannelReply(r, teamId, channelId, m.Id)).ToList();
        return (WithReplySummary(post, replies, m.RepliesNextLink is not null), replies);
    }

    public static ChatMessageItem ToChannelReply(GraphChatMessage m, string teamId, string channelId, string rootId) =>
        ToMessage(m, ConversationKey.Thread(teamId, channelId, rootId));

    /// <summary>Reply count/last reply are computed from the replies we have (Graph exposes no reply counter).</summary>
    public static ChatMessageItem WithReplySummary(ChatMessageItem post, IReadOnlyCollection<ChatMessageItem> replies, bool hasMore)
    {
        var visible = replies.Where(r => !r.IsDeleted && r.Kind == MessageKind.Message).ToList();
        return post with
        {
            ReplyCount = visible.Count,
            HasMoreReplies = hasMore,
            LastReplyAt = visible.Count == 0 ? null : visible.Max(r => r.CreatedAt),
        };
    }

    /// <summary>Maps a /search/query response (one request, chatMessage hits) to a page. Hits without a message id are skipped.</summary>
    public static MessageSearchPage ToSearchPage(SearchQueryResponse response, int from)
    {
        var containers = response.Value.SelectMany(v => v.HitsContainers ?? []).ToList();
        var raw = containers.SelectMany(c => c.Hits ?? []).ToList();
        var hits = raw.Select(ToSearchHit).OfType<MessageSearchHit>().ToList();
        var total = containers.Count == 0 ? 0 : containers.Max(c => c.Total ?? 0);
        var more = containers.Any(c => c.MoreResultsAvailable == true);

        // Advance by what Graph returned (not what we kept), so a skipped malformed hit never repeats a page.
        return new MessageSearchPage(hits, Math.Max(total, from + raw.Count), more && raw.Count > 0, from + raw.Count);
    }

    public static MessageSearchHit? ToSearchHit(SearchHit hit)
    {
        if (hit.Resource is not { Id: { Length: > 0 } id } r)
        {
            return null;
        }

        var link = ParseWebLink(r.WebLink);
        var teamId = NullIfBlank(r.ChannelIdentity?.TeamId) ?? link.GetValueOrDefault("groupId");
        var channelId = NullIfBlank(r.ChannelIdentity?.ChannelId);
        var replyTo = NullIfBlank(r.ReplyToId) ?? link.GetValueOrDefault("parentMessageId");
        if (replyTo == id)
        {
            replyTo = null; // Teams links of root posts carry parentMessageId = the post itself.
        }

        var isChannel = teamId is not null && channelId is not null;
        return new MessageSearchHit
        {
            MessageId = id,
            ChatId = NullIfBlank(r.ChatId),
            TeamId = isChannel ? teamId : null,
            ChannelId = isChannel ? channelId : null,
            ReplyToId = isChannel ? replyTo : null,
            SenderName = NullIfBlank(r.From?.EmailAddress?.Name) ?? NullIfBlank(r.From?.User?.DisplayName) ?? NullIfBlank(r.From?.EmailAddress?.Address) ?? "Unknown",
            SenderEmail = NullIfBlank(r.From?.EmailAddress?.Address),
            CreatedAt = r.CreatedDateTime,
            Subject = NullIfBlank(r.Subject),
            TeamName = isChannel ? link.GetValueOrDefault("teamName") : null,
            ChannelName = isChannel ? link.GetValueOrDefault("channelName") : null,
            Snippet = SearchSnippet.Parse(hit.Summary),
        };
    }

    /// <summary>Query parameters of a Teams deep link (parentMessageId, groupId, teamName, channelName). Data only; never navigated.</summary>
    internal static Dictionary<string, string> ParseWebLink(string? webLink)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (webLink is null || !Uri.TryCreate(webLink, UriKind.Absolute, out var uri) || uri.Query.Length <= 1)
        {
            return result;
        }

        foreach (var part in uri.Query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                continue;
            }

            try
            {
                var value = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' ')).Trim();
                if (value.Length is > 0 and <= 256)
                {
                    result.TryAdd(part[..eq], value);
                }
            }
            catch (UriFormatException)
            {
            }
        }

        return result;
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Legacy Teams reaction names (like, heart, laugh, surprised, sad, angry) mapped to the Unicode emoji used by setReaction.</summary>
    public static string NormalizeReaction(string reaction) => reaction switch
    {
        "like" => "👍",
        "heart" => "❤️",
        "laugh" => "😆",
        "surprised" => "😮",
        "sad" => "😢",
        "angry" => "😡",
        _ => reaction,
    };

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>
    /// Maps a calendarView event. start/end are wall-clock times in their <c>timeZone</c> (the Prefer header's zone); they are converted to
    /// absolute times with <paramref name="fallbackZone"/> when the zone name is unknown. Returns null for events without a parsable start.
    /// </summary>
    public static CalendarEvent? ToCalendarEvent(GraphEvent e, TimeZoneInfo fallbackZone)
    {
        if (string.IsNullOrEmpty(e.Id) || ToInstant(e.Start, fallbackZone) is not { } start)
        {
            return null;
        }

        var end = ToInstant(e.End, fallbackZone) ?? start;
        var join = e.OnlineMeeting?.JoinUrl;
        return new CalendarEvent
        {
            Id = e.Id,
            Subject = string.IsNullOrWhiteSpace(e.Subject) ? "(No title)" : Truncate(e.Subject.Trim(), 300),
            Start = start,
            End = end < start ? start : end,
            IsAllDay = e.IsAllDay ?? false,
            IsCancelled = e.IsCancelled ?? false,
            Location = string.IsNullOrWhiteSpace(e.Location?.DisplayName) ? null : Truncate(e.Location.DisplayName.Trim(), 200),
            OrganizerName = e.Organizer?.EmailAddress?.Name ?? e.Organizer?.EmailAddress?.Address,
            JoinUrl = UrlPolicy.TryGetSafeLink(join, out var u) ? u.AbsoluteUri : null,
            ShowAs = e.ShowAs,
            WebLink = UrlPolicy.TryGetSafeLink(e.WebLink, out var w) ? w.AbsoluteUri : null,
        };
    }

    private static DateTimeOffset? ToInstant(GraphDateTimeTimeZone? t, TimeZoneInfo fallbackZone)
    {
        if (t?.DateTime is not { } raw
            || !DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var wall))
        {
            return null;
        }

        var zone = CalendarAgenda.ResolveZone(t.TimeZone, fallbackZone);
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
        {
            wall = wall.AddHours(1);
        }

        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }
}
