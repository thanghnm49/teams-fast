namespace TeamsFast.Core.Models;

/// <summary>One reaction chip under a message: everyone who used the same emoji (or the same custom reaction).</summary>
/// <param name="Key">Normalized grouping key (see <see cref="ReactionKeys.GroupKey"/>).</param>
/// <param name="Emoji">What the chip shows: the emoji, or a custom reaction's name.</param>
/// <param name="ReactionType">The value to send to Graph when the chip is toggled (empty for custom reactions, which cannot be toggled).</param>
/// <param name="Names">One display name per reaction, "You" for the signed-in user.</param>
public sealed record ReactionChip(string Key, string Emoji, string ReactionType, int Count, bool IsMine, bool IsCustom, string? ContentUrl, IReadOnlyList<string> Names)
{
    /// <summary>One line per person, each starting with the emoji.</summary>
    public string Tooltip => string.Join('\n', Names.Select(n => Emoji + " " + n));

    /// <summary>What a screen reader says for the chip.</summary>
    public string AccessibleName => $"{Emoji} {Count.ToString(System.Globalization.CultureInfo.InvariantCulture)}, reacted by {string.Join(", ", Names)}";
}

/// <summary>Comparing and toggling reactions. Graph returns the same emoji with and without the U+FE0F variation selector.</summary>
public static class ReactionKeys
{
    public const string CustomType = "custom";
    public const string MeLabel = "You";
    public const string UnknownUserLabel = "Unknown user";

    /// <summary>The reaction without variation selectors, so "❤️" and "❤" are one reaction.</summary>
    public static string Normalize(string? reaction) =>
        string.IsNullOrEmpty(reaction) ? string.Empty : reaction.Replace("️", string.Empty, StringComparison.Ordinal).Replace("︎", string.Empty, StringComparison.Ordinal).Trim();

    public static bool Same(string? a, string? b) => string.Equals(Normalize(a), Normalize(b), StringComparison.Ordinal);

    public static bool IsCustom(MessageReaction r) =>
        string.Equals(r.ReactionType, CustomType, StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(r.ContentUrl);

    /// <summary>The key reactions are grouped by: the normalized emoji, or the custom reaction's name (or url).</summary>
    public static string GroupKey(MessageReaction r) =>
        IsCustom(r) ? CustomType + ":" + (r.ReactionName ?? r.ContentUrl ?? string.Empty) : Normalize(r.ReactionType);

    public static bool IsSameUser(string? a, string? b) => !string.IsNullOrEmpty(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="myUserId"/> already reacted with <paramref name="reaction"/>.</summary>
    public static bool IsMine(IEnumerable<MessageReaction> reactions, string reaction, string? myUserId) =>
        reactions.Any(r => !IsCustom(r) && Same(r.ReactionType, reaction) && IsSameUser(r.UserId, myUserId));

    /// <summary>
    /// The reaction list after the user toggled <paramref name="reaction"/>: their reaction is removed when present, else added.
    /// Never leaves two of the same reaction for one user (a double click would otherwise show "You, You").
    /// </summary>
    public static IReadOnlyList<MessageReaction> Toggle(IReadOnlyList<MessageReaction> reactions, string reaction, string myUserId, string? myName, DateTimeOffset now, out bool nowMine)
    {
        var without = reactions.Where(r => IsCustom(r) || !Same(r.ReactionType, reaction) || !IsSameUser(r.UserId, myUserId)).ToList();
        nowMine = without.Count == reactions.Count;
        if (nowMine)
        {
            without.Add(new MessageReaction(reaction, myUserId, myName, now));
        }

        return without;
    }
}

/// <summary>Builds the chips of a message from its reactions and the people known so far.</summary>
public static class ReactionSummary
{
    public static IReadOnlyList<ReactionChip> Build(IReadOnlyList<MessageReaction> reactions, string? myUserId, PeopleDirectory? people)
    {
        if (reactions.Count == 0)
        {
            return [];
        }

        var chips = new List<ReactionChip>();
        foreach (var group in reactions.GroupBy(ReactionKeys.GroupKey))
        {
            // One reaction per person: a repeated (user, emoji) pair is a duplicate, not a second vote.
            var distinct = group
                .GroupBy(r => r.UserId is { Length: > 0 } id ? "u:" + id.ToUpperInvariant() : "n:" + Guid.NewGuid().ToString("N"))
                .Select(g => g.First())
                .ToList();
            var first = distinct[0];
            var custom = ReactionKeys.IsCustom(first);
            var emoji = custom ? first.ReactionName ?? "Custom reaction" : first.ReactionType;
            chips.Add(new ReactionChip(
                group.Key,
                emoji,
                custom ? string.Empty : first.ReactionType,
                distinct.Count,
                distinct.Any(r => ReactionKeys.IsSameUser(r.UserId, myUserId)),
                custom,
                first.ContentUrl,
                [.. distinct.Select(r => NameOf(r, myUserId, people))]));
        }

        return chips;
    }

    /// <summary>The name shown for one reaction: "You", the directory's name, the name Graph sent, else "Unknown user".</summary>
    public static string NameOf(MessageReaction r, string? myUserId, PeopleDirectory? people)
    {
        if (ReactionKeys.IsSameUser(r.UserId, myUserId))
        {
            return ReactionKeys.MeLabel;
        }

        if (people is not null && people.TryGetName(r.UserId, out var known))
        {
            return known;
        }

        return string.IsNullOrWhiteSpace(r.DisplayName) ? ReactionKeys.UnknownUserLabel : r.DisplayName.Trim();
    }

    /// <summary>User ids of reactions that have no name anywhere yet (candidates for a directory lookup). Never includes the signed-in user.</summary>
    public static IReadOnlyList<string> UnresolvedUserIds(IEnumerable<MessageReaction> reactions, string? myUserId, PeopleDirectory? people) =>
        [.. reactions
            .Where(r => !string.IsNullOrEmpty(r.UserId)
                && string.IsNullOrWhiteSpace(r.DisplayName)
                && !ReactionKeys.IsSameUser(r.UserId, myUserId)
                && (people is null || !people.TryGetName(r.UserId, out _)))
            .Select(r => r.UserId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
}
