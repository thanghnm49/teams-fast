namespace TeamsFast.Core.Models;

/// <summary>
/// A TeamsFast-local chat folder (Graph has no API for Teams' custom chat sections). Stored per account in the encrypted cache.
/// The built-in <see cref="FavoritesId"/> folder replaces the old favorite flag and cannot be renamed or deleted.
/// </summary>
public sealed record ChatFolder(string Id, string Name, int SortOrder, bool IsCollapsed)
{
    public const string FavoritesId = "favorites";

    public const string FavoritesName = "Favorites";

    public const int MaxNameLength = 64;

    public bool IsBuiltIn => Id == FavoritesId;

    /// <summary>Auto-assign rules for chats not placed by hand; null when the folder has none.</summary>
    public FolderRuleSet? Rules { get; init; }

    /// <summary>Trims and bounds a user-entered folder name; null when nothing usable is left.</summary>
    public static string? NormalizeName(string? name)
    {
        var trimmed = name?.Trim().ReplaceLineEndings(" ");
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        return trimmed.Length > MaxNameLength ? trimmed[..MaxNameLength] : trimmed;
    }
}

public enum SidebarSectionKind
{
    Folder = 0,
    Recent = 1,
    Hidden = 2,
}

/// <summary>A row of the built chat sidebar: either a section header or a chat.</summary>
public abstract record SidebarEntry;

/// <param name="Key">Stable identity for view-model reuse: the folder id, "recent" or "hidden".</param>
/// <param name="FolderId">The folder, or null for the Recent/Hidden sections.</param>
/// <param name="ChatCount">Chats in the section that pass the filter (shown or collapsed away).</param>
/// <param name="IsCollapsed">The effective state: a filter expands folders with matches without changing the stored state.</param>
public sealed record SidebarHeaderEntry(
    string Key,
    SidebarSectionKind Kind,
    string? FolderId,
    string Title,
    int UnreadCount,
    int ChatCount,
    bool IsCollapsed,
    bool CanMoveUp,
    bool CanMoveDown,
    string? RulesSummary = null) : SidebarEntry;

public sealed record SidebarChatEntry(ChatSummary Chat, string? SectionKey) : SidebarEntry;

/// <summary>One tab of the vertical folder strip (All chats, Favorites, a user folder).</summary>
/// <param name="Key">The folder id, or <see cref="ChatSidebarLayout.AllKey"/>.</param>
/// <param name="FolderId">The folder, or null for All.</param>
/// <param name="CanReorder">True for user folders: Favorites and All stay where they are.</param>
public sealed record FolderTabEntry(
    string Key,
    string? FolderId,
    string Title,
    int UnreadCount,
    bool IsBuiltIn,
    bool CanReorder,
    string? RulesSummary = null);

/// <summary>
/// Builds the chat sidebar: Favorites, then user folders in their order, then "Recent" (unfiled), then "Hidden".
/// Pure logic so it can be unit-tested without WPF.
/// </summary>
public static class ChatSidebarLayout
{
    public const string RecentKey = "recent";

    public const string HiddenKey = "hidden";

    public const string AllKey = "all";

    /// <summary>
    /// The folder tab strip: All chats, Favorites (while it has chats or user folders exist), then user folders in order.
    /// With nothing to switch between it is just All, so the list stays flat.
    /// </summary>
    public static IReadOnlyList<FolderTabEntry> Tabs(IReadOnlyList<ChatSummary> chats, IReadOnlyList<ChatFolder> folders, string? myUserId)
    {
        var ordered = Ordered(folders);
        var unread = ordered.ToDictionary(f => f.Id, _ => 0, StringComparer.Ordinal);
        var count = ordered.ToDictionary(f => f.Id, _ => 0, StringComparer.Ordinal);
        var allUnread = 0;
        foreach (var c in chats.Where(c => !c.IsHidden))
        {
            var u = c.IsUnread(myUserId) ? 1 : 0;
            allUnread += u;
            if (c.EffectiveFolderId is { } fid && unread.ContainsKey(fid))
            {
                unread[fid] += u;
                count[fid]++;
            }
        }

        var userFolders = ordered.Where(f => !f.IsBuiltIn).ToList();
        var favorites = ordered.FirstOrDefault(f => f.IsBuiltIn);
        var favoriteCount = favorites is null ? 0 : count[favorites.Id];
        var tabs = new List<FolderTabEntry> { new(AllKey, null, "All", allUnread, false, false) };
        if (userFolders.Count == 0 && favoriteCount == 0)
        {
            return tabs; // the nav column always shows All, even with nothing to switch between
        }

        foreach (var f in ordered)
        {
            if (f.IsBuiltIn && count[f.Id] == 0 && userFolders.Count == 0)
            {
                continue;
            }

            tabs.Add(new FolderTabEntry(f.Id, f.Id, f.IsBuiltIn ? ChatFolder.FavoritesName : f.Name, unread[f.Id], f.IsBuiltIn, !f.IsBuiltIn, RulesSummary(f.Rules)));
        }

        return tabs;
    }

    /// <param name="chats">Chats newest first (hidden ones only when the user shows hidden chats).</param>
    /// <param name="folders">All folders including Favorites, any order.</param>
    /// <param name="matches">Filter predicate, or null when not filtering.</param>
    public static IReadOnlyList<SidebarEntry> Build(
        IReadOnlyList<ChatSummary> chats,
        IReadOnlyList<ChatFolder> folders,
        string? myUserId,
        Func<ChatSummary, bool>? matches = null,
        string? activeTabKey = null)
    {
        var filtering = matches is not null;
        var ordered = Ordered(folders);
        var tabMode = !filtering && activeTabKey is not null && Tabs(chats, folders, myUserId).Count > 0;
        var byFolder = ordered.ToDictionary(f => f.Id, _ => new List<ChatSummary>(), StringComparer.Ordinal);
        var unreadByFolder = ordered.ToDictionary(f => f.Id, _ => 0, StringComparer.Ordinal);
        var recent = new List<ChatSummary>();
        var hidden = new List<ChatSummary>();
        var recentUnread = 0;
        var hiddenUnread = 0;
        foreach (var c in chats)
        {
            var unread = c.IsUnread(myUserId) ? 1 : 0;
            var visible = matches?.Invoke(c) ?? true;
            if (c.IsHidden)
            {
                hiddenUnread += unread;
                if (visible)
                {
                    hidden.Add(c);
                }
            }
            else if (c.EffectiveFolderId is { } fid && byFolder.TryGetValue(fid, out var list))
            {
                unreadByFolder[fid] += unread;
                if (visible)
                {
                    list.Add(c);
                }
            }
            else
            {
                recentUnread += unread;
                if (visible)
                {
                    recent.Add(c);
                }
            }
        }

        var userFolders = ordered.Where(f => !f.IsBuiltIn).ToList();
        var favorites = ordered.FirstOrDefault(f => f.IsBuiltIn);
        var favoriteCount = favorites is null ? 0 : byFolder[favorites.Id].Count;

        // Without folders (and no favorites) the list stays flat, as before folders existed.
        var useHeaders = userFolders.Count > 0 || favoriteCount > 0;
        if (tabMode)
        {
            return BuildForTab(activeTabKey!, chats, ordered, byFolder, hidden, hiddenUnread);
        }

        var rows = new List<SidebarEntry>(chats.Count + ordered.Count + 2);
        if (useHeaders)
        {
            for (var i = 0; i < ordered.Count; i++)
            {
                var f = ordered[i];
                var items = byFolder[f.Id];

                // Favorites only shows while it has chats or there are user folders; a filter hides folders without matches.
                if ((filtering && items.Count == 0) || (f.IsBuiltIn && items.Count == 0 && userFolders.Count == 0))
                {
                    continue;
                }

                var userIndex = userFolders.IndexOf(f);
                var collapsed = f.IsCollapsed && !filtering;
                rows.Add(new SidebarHeaderEntry(f.Id, SidebarSectionKind.Folder, f.Id, f.IsBuiltIn ? ChatFolder.FavoritesName : f.Name,
                    unreadByFolder[f.Id], items.Count, collapsed,
                    CanMoveUp: userIndex > 0, CanMoveDown: userIndex >= 0 && userIndex < userFolders.Count - 1,
                    RulesSummary: RulesSummary(f.Rules)));
                if (!collapsed)
                {
                    rows.AddRange(items.Select(c => new SidebarChatEntry(c, f.Id)));
                }
            }

            if (recent.Count > 0 || !filtering)
            {
                rows.Add(new SidebarHeaderEntry(RecentKey, SidebarSectionKind.Recent, null, "Recent", recentUnread, recent.Count, false, false, false));
            }
        }

        rows.AddRange(recent.Select(c => new SidebarChatEntry(c, useHeaders ? RecentKey : null)));
        if (hidden.Count > 0)
        {
            rows.Add(new SidebarHeaderEntry(HiddenKey, SidebarSectionKind.Hidden, null, "Hidden", hiddenUnread, hidden.Count, false, false, false));
            rows.AddRange(hidden.Select(c => new SidebarChatEntry(c, HiddenKey)));
        }

        return rows;
    }

    /// <summary>
    /// Tab mode: the active tab's chats as a flat list. A folder tab shows only its chats; All (or an unknown key, such as a
    /// deleted folder) shows every visible chat newest first, with the Hidden section at the bottom.
    /// </summary>
    private static List<SidebarEntry> BuildForTab(
        string activeTabKey,
        IReadOnlyList<ChatSummary> chats,
        IReadOnlyList<ChatFolder> ordered,
        Dictionary<string, List<ChatSummary>> byFolder,
        List<ChatSummary> hidden,
        int hiddenUnread)
    {
        var rows = new List<SidebarEntry>();
        if (activeTabKey != AllKey && byFolder.TryGetValue(activeTabKey, out var inFolder) && ordered.Any(f => f.Id == activeTabKey))
        {
            rows.AddRange(inFolder.Select(c => new SidebarChatEntry(c, activeTabKey)));
            return rows;
        }

        var all = chats.Where(c => !c.IsHidden).ToList();
        rows.AddRange(all.Select(c => new SidebarChatEntry(c, null)));
        if (hidden.Count > 0)
        {
            rows.Add(new SidebarHeaderEntry(HiddenKey, SidebarSectionKind.Hidden, null, "Hidden", hiddenUnread, hidden.Count, false, false, false));
            rows.AddRange(hidden.Select(c => new SidebarChatEntry(c, HiddenKey)));
        }

        return rows;
    }

    /// <summary>Header tooltip listing a folder's rules, or null when it has none.</summary>
    public static string? RulesSummary(FolderRuleSet? rules) =>
        rules is not { IsEmpty: false }
            ? null
            : "Chats not moved by hand come here when they match:\n" + string.Join("\n", rules.Items.Select(r => "• " + r.Describe()));

    /// <summary>What a screen reader announces for a header: "Folder Projects, 3 unread, expanded".</summary>
    public static string AccessibleName(SidebarSectionKind kind, string title, int unread, bool collapsed)
    {
        var parts = new List<string>(3) { kind == SidebarSectionKind.Folder ? "Folder " + title : title };
        if (unread > 0)
        {
            parts.Add(unread.ToString(System.Globalization.CultureInfo.CurrentCulture) + " unread");
        }

        if (kind == SidebarSectionKind.Folder)
        {
            parts.Add(collapsed ? "collapsed" : "expanded");
        }

        return string.Join(", ", parts);
    }

    /// <summary>Favorites first, then user folders by sort order (ties by name).</summary>
    public static IReadOnlyList<ChatFolder> Ordered(IEnumerable<ChatFolder> folders) =>
        folders
            .OrderBy(f => f.IsBuiltIn ? 0 : 1)
            .ThenBy(f => f.SortOrder)
            .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
}
