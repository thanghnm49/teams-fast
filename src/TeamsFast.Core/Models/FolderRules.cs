using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace TeamsFast.Core.Models;

/// <summary>
/// One auto-assign rule of a folder. Every field that is set must match (AND); a folder's rules are alternatives (OR).
/// A rule with no field set matches nothing.
/// </summary>
public sealed record FolderRule
{
    public const int MaxTextLength = 64;

    /// <summary>Meeting, group or 1:1 chats only; null for any kind.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<ChatKind>))]
    public ChatKind? Kind { get; init; }

    /// <summary>Text the chat title must contain, ignoring case and diacritics ("du an" matches "Dự Án").</summary>
    public string? TitleContains { get; init; }

    /// <summary>Entra object id of a person who must be a member of the chat.</summary>
    public string? MemberId { get; init; }

    /// <summary>That person's display name, for the editor only (matching uses the id).</summary>
    public string? MemberName { get; init; }

    [JsonIgnore]
    public bool IsEmpty => Kind is null or ChatKind.Unknown && string.IsNullOrWhiteSpace(TitleContains) && string.IsNullOrWhiteSpace(MemberId);

    /// <summary>Trims and bounds the fields; null when nothing usable is left.</summary>
    public FolderRule? Normalize()
    {
        var title = TitleContains?.Trim().ReplaceLineEndings(" ");
        var rule = this with
        {
            Kind = Kind is ChatKind.Unknown ? null : Kind,
            TitleContains = string.IsNullOrEmpty(title) ? null : title.Length > MaxTextLength ? title[..MaxTextLength] : title,
            MemberId = string.IsNullOrWhiteSpace(MemberId) ? null : MemberId.Trim(),
            MemberName = string.IsNullOrWhiteSpace(MemberId) ? null : MemberName?.Trim(),
        };
        return rule.IsEmpty ? null : rule;
    }

    /// <summary>"Meeting chats · title contains “IMP.” · with Lan" for menus and tooltips.</summary>
    public string Describe()
    {
        var parts = new List<string>(3)
        {
            Kind switch
            {
                ChatKind.Meeting => "Meeting chats",
                ChatKind.Group => "Group chats",
                ChatKind.OneOnOne => "1:1 chats",
                _ => "Chats",
            },
        };
        if (TitleContains is { } t)
        {
            parts.Add("title contains “" + t + "”");
        }

        if (MemberId is not null)
        {
            parts.Add("with " + (MemberName ?? "a person"));
        }

        return string.Join(" · ", parts);
    }
}

/// <summary>A folder's rules with value equality (so folder records compare by content).</summary>
public sealed class FolderRuleSet : IEquatable<FolderRuleSet>
{
    public const int MaxRules = 10;

    [JsonConstructor]
    public FolderRuleSet(IReadOnlyList<FolderRule> items)
    {
        Items = (items ?? []).Select(r => r?.Normalize()).OfType<FolderRule>().Distinct().Take(MaxRules).ToList();
    }

    /// <remarks>Settable only so the cache's JSON context (IgnoreReadOnlyProperties) writes it; use the constructor.</remarks>
    public IReadOnlyList<FolderRule> Items { get; init; }

    [JsonIgnore]
    public bool IsEmpty => Items.Count == 0;

    /// <summary>Null for an empty set, so "no rules" has one representation.</summary>
    public static FolderRuleSet? Create(IEnumerable<FolderRule> rules)
    {
        var set = new FolderRuleSet([.. rules]);
        return set.IsEmpty ? null : set;
    }

    /// <summary>Stable text used to break merge ties.</summary>
    public string CanonicalKey() =>
        string.Join("\u001f", Items.Select(r => $"{r.Kind}\u001e{r.TitleContains}\u001e{r.MemberId}\u001e{r.MemberName}"));

    public bool Equals(FolderRuleSet? other) => other is not null && Items.SequenceEqual(other.Items);

    public override bool Equals(object? obj) => Equals(obj as FolderRuleSet);

    public override int GetHashCode() => Items.Aggregate(Items.Count, (h, r) => HashCode.Combine(h, r));
}

/// <summary>
/// Evaluates folder rules for chats the user has not placed by hand. Folders are tried in sidebar order; the first folder
/// with a matching rule wins. Pure and testable.
/// </summary>
public sealed class FolderRuleResolver
{
    private readonly List<(string FolderId, List<CompiledRule> Rules)> _folders;
    private readonly string? _myUserId;

    private FolderRuleResolver(List<(string, List<CompiledRule>)> folders, string? myUserId)
    {
        _folders = folders;
        _myUserId = myUserId;
    }

    /// <summary>Null when no folder has rules (the common case costs nothing).</summary>
    public static FolderRuleResolver? Create(IEnumerable<ChatFolder> folders, string? myUserId)
    {
        var compiled = ChatSidebarLayout.Ordered(folders)
            .Where(f => f.Rules is { IsEmpty: false })
            .Select(f => (f.Id, f.Rules!.Items.Select(r => new CompiledRule(r.Kind, r.TitleContains is { } t ? TextFold.Fold(t) : null, r.MemberId)).ToList()))
            .ToList();
        return compiled.Count == 0 ? null : new FolderRuleResolver(compiled, myUserId);
    }

    /// <summary>The folder whose rules match the chat, or null.</summary>
    public string? Resolve(ChatSummary chat)
    {
        string? foldedTitle = null;
        foreach (var (folderId, rules) in _folders)
        {
            foreach (var r in rules)
            {
                if (r.Kind is { } kind && chat.Kind != kind)
                {
                    continue;
                }

                if (r.MemberId is { } member && !chat.Members.Any(m => string.Equals(m.UserId, member, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (r.FoldedTitle is { } text && !(foldedTitle ??= TextFold.Fold(chat.DisplayTitle(_myUserId))).Contains(text, StringComparison.Ordinal))
                {
                    continue;
                }

                return folderId;
            }
        }

        return null;
    }

    private sealed record CompiledRule(ChatKind? Kind, string? FoldedTitle, string? MemberId);
}

/// <summary>Case- and diacritics-insensitive text folding, Vietnamese aware ("Đ"/"đ" become "d", "Ư" becomes "u").</summary>
public static class TextFold
{
    public static string Fold(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        var lastWasSpace = false;
        foreach (var ch in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                }

                lastWasSpace = true;
                continue;
            }

            lastWasSpace = false;
            sb.Append(ch switch
            {
                'đ' or 'Đ' or 'ð' or 'Ð' => 'd',
                _ => char.ToLowerInvariant(ch),
            });
        }

        return sb.ToString().TrimEnd();
    }
}
