using TeamsFast.Core.Html;

namespace TeamsFast.Core.Models;

/// <summary>One Microsoft Search hit for a Teams message (chat or channel).</summary>
public sealed record MessageSearchHit
{
    public required string MessageId { get; init; }

    /// <summary>Chat id for chat messages. Channel messages also carry the channel thread id here; use <see cref="IsChannel"/>.</summary>
    public string? ChatId { get; init; }

    public string? TeamId { get; init; }

    public string? ChannelId { get; init; }

    /// <summary>Root post id when the hit is a channel reply (from <c>replyToId</c> or the web link's <c>parentMessageId</c>).</summary>
    public string? ReplyToId { get; init; }

    public string SenderName { get; init; } = string.Empty;

    public string? SenderEmail { get; init; }

    public DateTimeOffset? CreatedAt { get; init; }

    public string? Subject { get; init; }

    /// <summary>Team name from the web link, when Graph includes it (display fallback only).</summary>
    public string? TeamName { get; init; }

    /// <summary>Channel name from the web link, when Graph includes it (display fallback only).</summary>
    public string? ChannelName { get; init; }

    /// <summary>The hit summary as plain text runs; matched terms are <see cref="TextStyle.Bold"/>.</summary>
    public IReadOnlyList<TextInline> Snippet { get; init; } = [];

    public bool IsChannel => TeamId is { Length: > 0 } && ChannelId is { Length: > 0 };

    /// <summary>The channel thread to open: the root post for a reply, or the post itself.</summary>
    public string ThreadRootId => ReplyToId ?? MessageId;
}

/// <summary>A page of search hits. <see cref="NextFrom"/> is the <c>from</c> offset for the next page.</summary>
public sealed record MessageSearchPage(IReadOnlyList<MessageSearchHit> Hits, int Total, bool MoreAvailable, int NextFrom);
