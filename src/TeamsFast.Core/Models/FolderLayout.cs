using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeamsFast.Core.Models;

/// <summary>
/// One folder in the synced layout. Every field carries the time it was last changed, so two PCs that edited different
/// fields of the same folder (one renamed it, the other collapsed it) both keep their change. Deletion is final: folder ids
/// are random and never reused, so a later rename on another PC does not bring a deleted folder back.
/// </summary>
public sealed record SyncedFolder
{
    public required string Id { get; init; }

    /// <summary>Null for the built-in Favorites folder, whose name is never stored.</summary>
    public string? Name { get; init; }

    public DateTimeOffset NameAt { get; init; }

    public int SortOrder { get; init; }

    public DateTimeOffset OrderAt { get; init; }

    public bool Collapsed { get; init; }

    public DateTimeOffset CollapsedAt { get; init; }

    /// <summary>Auto-assign rules (kinds, title text, person ids and names); null when none.</summary>
    public FolderRuleSet? Rules { get; init; }

    public DateTimeOffset RulesAt { get; init; }

    public bool Deleted { get; init; }

    public DateTimeOffset DeletedAt { get; init; }
}

/// <summary>A chat's folder (null: moved back to Recent) and when that was decided.</summary>
public sealed record SyncedAssignment(string ChatId, string? FolderId, DateTimeOffset UpdatedAt);

/// <summary>
/// The chat folder layout with per-item timestamps: what "Sync folders through OneDrive" stores in <c>folders.json</c>.
/// Merging is last-writer-wins per folder field and per chat assignment, commutative and idempotent, so the order in which
/// PCs pull and push never changes the result. Immutable; pure so it can be unit-tested.
/// </summary>
public sealed class FolderLayout
{
    public const int CurrentVersion = 1;

    /// <summary>Deleted folders and "back to Recent" assignments are forgotten after this long.</summary>
    public static readonly TimeSpan TombstoneLifetime = TimeSpan.FromDays(180);

    public FolderLayout(IEnumerable<SyncedFolder> folders, IEnumerable<SyncedAssignment> assignments, int version = CurrentVersion)
    {
        Folders = folders.GroupBy(f => f.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Aggregate(MergeFolder), StringComparer.Ordinal);
        Assignments = assignments.GroupBy(a => a.ChatId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Aggregate(MergeAssignment), StringComparer.Ordinal);
        Version = version;
    }

    public static FolderLayout Empty { get; } = new([], []);

    /// <summary>The file format version this layout was read from (<see cref="CurrentVersion"/> for local layouts).</summary>
    public int Version { get; }

    public IReadOnlyDictionary<string, SyncedFolder> Folders { get; }

    public IReadOnlyDictionary<string, SyncedAssignment> Assignments { get; }

    /// <summary>
    /// A layout for folders that existed before sync (or before this PC first synced). Everything is stamped <paramref name="at"/>,
    /// normally <see cref="DateTimeOffset.UnixEpoch"/> so that any real edit made on another PC wins over it.
    /// </summary>
    public static FolderLayout FromLocal(IEnumerable<ChatFolder> folders, IEnumerable<KeyValuePair<string, string>> assignments, DateTimeOffset at) =>
        new(folders.Select(f => Stamp(f, at)), assignments.Select(a => new SyncedAssignment(a.Key, a.Value, at)));

    /// <summary>Records the folder's current state, stamping only the fields that differ from the stored entry.</summary>
    public FolderLayout WithFolder(ChatFolder folder, DateTimeOffset at)
    {
        if (!Folders.TryGetValue(folder.Id, out var old))
        {
            return Replace(Stamp(folder, at));
        }

        var name = folder.IsBuiltIn ? null : folder.Name;
        var updated = old with
        {
            Name = name,
            NameAt = string.Equals(old.Name, name, StringComparison.Ordinal) ? old.NameAt : at,
            SortOrder = folder.SortOrder,
            OrderAt = old.SortOrder == folder.SortOrder ? old.OrderAt : at,
            Collapsed = folder.IsCollapsed,
            CollapsedAt = old.Collapsed == folder.IsCollapsed ? old.CollapsedAt : at,
            Rules = folder.Rules,
            RulesAt = Equals(old.Rules, folder.Rules) ? old.RulesAt : at,
        };
        return updated == old ? this : Replace(updated);
    }

    public FolderLayout WithFolderDeleted(string folderId, DateTimeOffset at)
    {
        var old = Folders.GetValueOrDefault(folderId) ?? new SyncedFolder { Id = folderId };
        return old.Deleted ? this : Replace(old with { Deleted = true, DeletedAt = at });
    }

    public FolderLayout WithAssignment(string chatId, string? folderId, DateTimeOffset at)
    {
        if (Assignments.TryGetValue(chatId, out var old) && old.FolderId == folderId)
        {
            return this;
        }

        var assignments = Assignments.Values.Where(a => a.ChatId != chatId).Append(new SyncedAssignment(chatId, folderId, at));
        return new FolderLayout(Folders.Values, assignments);
    }

    /// <summary>Last-writer-wins merge. Ties are broken by value so the result does not depend on argument order.</summary>
    public static FolderLayout Merge(FolderLayout a, FolderLayout b) =>
        new(a.Folders.Values.Concat(b.Folders.Values), a.Assignments.Values.Concat(b.Assignments.Values), Math.Max(a.Version, b.Version));

    /// <summary>Drops tombstones older than <see cref="TombstoneLifetime"/> (deleted folders, assignments back to Recent).</summary>
    public FolderLayout Prune(DateTimeOffset now)
    {
        var cutoff = now - TombstoneLifetime;
        var folders = Folders.Values.Where(f => !f.Deleted || f.DeletedAt >= cutoff).ToList();
        var live = folders.Where(f => !f.Deleted).Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var assignments = Assignments.Values.Where(a => a.FolderId is null ? a.UpdatedAt >= cutoff : live.Contains(a.FolderId) || a.UpdatedAt >= cutoff);
        return new FolderLayout(folders, assignments, Version);
    }

    /// <summary>Folders that are not deleted, as the sidebar shows them. Favorites is always present.</summary>
    public IReadOnlyList<ChatFolder> LiveFolders()
    {
        var list = Folders.Values.Where(f => !f.Deleted)
            .Select(f => new ChatFolder(
                f.Id,
                f.Id == ChatFolder.FavoritesId ? ChatFolder.FavoritesName : ChatFolder.NormalizeName(f.Name) ?? "Folder",
                f.Id == ChatFolder.FavoritesId ? 0 : f.SortOrder,
                f.Collapsed)
            {
                Rules = f.Rules is { IsEmpty: false } r ? r : null,
            })
            .ToList();
        if (!list.Exists(f => f.IsBuiltIn))
        {
            list.Add(new ChatFolder(ChatFolder.FavoritesId, ChatFolder.FavoritesName, 0, false));
        }

        return ChatSidebarLayout.Ordered(list);
    }

    /// <summary>
    /// The folder a chat belongs in: its assignment when that folder is live, null when it was moved back to Recent or its folder
    /// was deleted. <paramref name="known"/> is false when the layout says nothing about the chat.
    /// </summary>
    public string? FolderOf(string chatId, out bool known)
    {
        known = Assignments.TryGetValue(chatId, out var a);
        return a?.FolderId is { } fid && Folders.TryGetValue(fid, out var f) && !f.Deleted ? fid : null;
    }

    public bool ContentEquals(FolderLayout other) => Serialize().AsSpan().SequenceEqual(other.Serialize());

    /// <summary>
    /// Whether the user placed the chat by hand: in a live folder, or back in Recent. Folder rules only apply to other chats.
    /// A chat placed in a folder that was since deleted counts as not placed.
    /// </summary>
    public bool IsManuallyPlaced(string chatId) =>
        Assignments.TryGetValue(chatId, out var a)
        && (a.FolderId is null || (Folders.TryGetValue(a.FolderId, out var f) && !f.Deleted));

    /// <summary>Canonical JSON (sorted by id) for <c>folders.json</c>: folder names, rules and chat ids, never message content.</summary>
    public byte[] Serialize()
    {
        var file = new FolderLayoutFile
        {
            Version = CurrentVersion,
            Folders = [.. Folders.Values.OrderBy(f => f.Id, StringComparer.Ordinal)],
            Assignments = [.. Assignments.Values.OrderBy(a => a.ChatId, StringComparer.Ordinal)],
        };
        return JsonSerializer.SerializeToUtf8Bytes(file, FolderLayoutJsonContext.Default.FolderLayoutFile);
    }

    /// <summary>Parses <c>folders.json</c>; null when it is not a layout file. Entries without ids are skipped.</summary>
    public static FolderLayout? Deserialize(ReadOnlySpan<byte> json)
    {
        try
        {
            var file = JsonSerializer.Deserialize(json, FolderLayoutJsonContext.Default.FolderLayoutFile);
            if (file is null || file.Version < 1)
            {
                return null;
            }

            return new FolderLayout(
                (file.Folders ?? []).Where(f => !string.IsNullOrEmpty(f?.Id)),
                (file.Assignments ?? []).Where(a => !string.IsNullOrEmpty(a?.ChatId)),
                file.Version);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static SyncedFolder Stamp(ChatFolder f, DateTimeOffset at) => new()
    {
        Id = f.Id,
        Name = f.IsBuiltIn ? null : f.Name,
        NameAt = at,
        SortOrder = f.SortOrder,
        OrderAt = at,
        Collapsed = f.IsCollapsed,
        CollapsedAt = at,
        Rules = f.Rules,
        RulesAt = at,
    };

    private FolderLayout Replace(SyncedFolder folder) =>
        new(Folders.Values.Where(f => f.Id != folder.Id).Append(folder), Assignments.Values, Version);

    private static SyncedFolder MergeFolder(SyncedFolder a, SyncedFolder b)
    {
        var (name, nameAt) = Pick(a.Name, a.NameAt, b.Name, b.NameAt, (x, y) => string.CompareOrdinal(x, y));
        var (order, orderAt) = Pick(a.SortOrder, a.OrderAt, b.SortOrder, b.OrderAt, (x, y) => x.CompareTo(y));
        var (collapsed, collapsedAt) = Pick(a.Collapsed, a.CollapsedAt, b.Collapsed, b.CollapsedAt, (x, y) => x.CompareTo(y));
        var (rules, rulesAt) = Pick(a.Rules, a.RulesAt, b.Rules, b.RulesAt,
            (x, y) => string.CompareOrdinal(x?.CanonicalKey(), y?.CanonicalKey()));
        var deletedAt = (a.Deleted, b.Deleted) switch
        {
            (true, true) => a.DeletedAt > b.DeletedAt ? a.DeletedAt : b.DeletedAt,
            (true, false) => a.DeletedAt,
            (false, true) => b.DeletedAt,
            _ => default,
        };
        return new SyncedFolder
        {
            Id = a.Id,
            Name = name,
            NameAt = nameAt,
            SortOrder = order,
            OrderAt = orderAt,
            Collapsed = collapsed,
            CollapsedAt = collapsedAt,
            Rules = rules,
            RulesAt = rulesAt,
            Deleted = a.Deleted || b.Deleted,
            DeletedAt = deletedAt,
        };
    }

    private static SyncedAssignment MergeAssignment(SyncedAssignment a, SyncedAssignment b)
    {
        if (a.UpdatedAt != b.UpdatedAt)
        {
            return a.UpdatedAt > b.UpdatedAt ? a : b;
        }

        return string.CompareOrdinal(a.FolderId, b.FolderId) >= 0 ? a : b;
    }

    private static (T Value, DateTimeOffset At) Pick<T>(T a, DateTimeOffset aAt, T b, DateTimeOffset bAt, Comparison<T> tie)
    {
        if (aAt != bAt)
        {
            return aAt > bAt ? (a, aAt) : (b, bAt);
        }

        return tie(a, b) >= 0 ? (a, aAt) : (b, bAt);
    }
}

/// <summary>The <c>folders.json</c> file shape.</summary>
internal sealed class FolderLayoutFile
{
    public int Version { get; set; }

    public List<SyncedFolder>? Folders { get; set; }

    public List<SyncedAssignment>? Assignments { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(FolderLayoutFile))]
internal sealed partial class FolderLayoutJsonContext : JsonSerializerContext
{
}
