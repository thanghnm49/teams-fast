using TeamsFast.Core.Models;

namespace TeamsFast.Sync;

/// <summary>
/// Chat folders (Milestone G). TeamsFast-local: Graph has no API for Teams' custom chat sections, so folders live only in this
/// account's encrypted cache. Favorites is the built-in folder that replaced the old favorite flag.
/// </summary>
public sealed partial class SyncEngine
{
    /// <summary>kv key of the timestamped layout (<see cref="FolderLayout"/>) used to merge with other PCs.</summary>
    internal const string LayoutKey = "folders.layout";

    /// <summary>Assignments (from the cache or another PC) for chats this PC has not loaded yet; applied when the chat appears.</summary>
    private readonly Dictionary<string, string> _pendingAssignments = new(StringComparer.Ordinal);

    private List<ChatFolder> _folders = [new ChatFolder(ChatFolder.FavoritesId, ChatFolder.FavoritesName, 0, false)];

    /// <summary>Timestamped copy of the folders and assignments; every local edit stamps it, whether or not sync is on.</summary>
    private FolderLayout _layout = FolderLayout.Empty;

    /// <summary>Raised after folders were created, renamed, reordered, collapsed or deleted.</summary>
    public event EventHandler<IReadOnlyList<ChatFolder>>? FoldersUpdated;

    /// <summary>Raised after a local folder edit (not after merging another PC's layout); folder sync uploads on it.</summary>
    public event EventHandler? LayoutChanged;

    /// <summary>The timestamped folder layout as last stamped or merged.</summary>
    public FolderLayout Layout
    {
        get
        {
            lock (_gate)
            {
                return _layout;
            }
        }
    }

    /// <summary>All folders, Favorites first, then user folders in their order.</summary>
    public IReadOnlyList<ChatFolder> Folders
    {
        get
        {
            lock (_gate)
            {
                return ChatSidebarLayout.Ordered(_folders);
            }
        }
    }

    public async Task<ChatFolder> CreateFolderAsync(string name)
    {
        var normalized = ChatFolder.NormalizeName(name) ?? throw new ArgumentException("A folder needs a name.", nameof(name));
        ChatFolder folder;
        lock (_gate)
        {
            var next = _folders.Count == 0 ? 1 : _folders.Max(f => f.SortOrder) + 1;
            folder = new ChatFolder(Guid.NewGuid().ToString("N"), normalized, next, false);
            _folders.Add(folder);
            StampLayout(l => l.WithFolder(folder, Now));
        }

        await _db.UpsertFolderAsync(folder, _cts.Token).ConfigureAwait(false);
        await CommitLocalLayoutAsync().ConfigureAwait(false);
        RaiseFoldersUpdated();
        return folder;
    }

    public async Task RenameFolderAsync(string folderId, string name)
    {
        var normalized = ChatFolder.NormalizeName(name) ?? throw new ArgumentException("A folder needs a name.", nameof(name));
        if (UpdateFolder(folderId, f => f.IsBuiltIn ? f : f with { Name = normalized }) is { } updated)
        {
            await _db.UpsertFolderAsync(updated, _cts.Token).ConfigureAwait(false);
            await CommitLocalLayoutAsync().ConfigureAwait(false);
            RaiseFoldersUpdated();
        }
    }

    public async Task SetFolderCollapsedAsync(string folderId, bool collapsed)
    {
        if (UpdateFolder(folderId, f => f with { IsCollapsed = collapsed }) is { } updated)
        {
            await _db.UpsertFolderAsync(updated, _cts.Token).ConfigureAwait(false);
            await CommitLocalLayoutAsync().ConfigureAwait(false);
            RaiseFoldersUpdated();
        }
    }

    /// <summary>Moves a user folder up (negative) or down (positive) among the user folders. Favorites always stays first.</summary>
    public async Task MoveFolderAsync(string folderId, int delta)
    {
        List<(string Id, int SortOrder)> order;
        lock (_gate)
        {
            var user = ChatSidebarLayout.Ordered(_folders).Where(f => !f.IsBuiltIn).ToList();
            var index = user.FindIndex(f => f.Id == folderId);
            var target = Math.Clamp(index + delta, 0, user.Count - 1);
            if (index < 0 || target == index)
            {
                return;
            }

            var moving = user[index];
            user.RemoveAt(index);
            user.Insert(target, moving);
            order = user.Select((f, i) => (f.Id, i + 1)).ToList();
            var byId = order.ToDictionary(o => o.Id, o => o.SortOrder, StringComparer.Ordinal);
            _folders = _folders.Select(f => byId.TryGetValue(f.Id, out var o) ? f with { SortOrder = o } : f).ToList();
            StampLayout(l => _folders.Aggregate(l, (acc, f) => acc.WithFolder(f, Now)));
        }

        await _db.SetFolderOrderAsync(order, _cts.Token).ConfigureAwait(false);
        await CommitLocalLayoutAsync().ConfigureAwait(false);
        RaiseFoldersUpdated();
    }

    /// <summary>Deletes a user folder; its chats go back to Recent. Favorites cannot be deleted.</summary>
    public async Task DeleteFolderAsync(string folderId)
    {
        if (folderId == ChatFolder.FavoritesId)
        {
            throw new InvalidOperationException("The Favorites folder cannot be deleted.");
        }

        lock (_gate)
        {
            if (_folders.RemoveAll(f => f.Id == folderId) == 0)
            {
                return;
            }

            foreach (var c in _chats.Values.Where(c => c.FolderId == folderId).ToList())
            {
                _chats[c.Id] = c with { FolderId = null };
            }

            foreach (var pending in _pendingAssignments.Where(p => p.Value == folderId).ToList())
            {
                _pendingAssignments.Remove(pending.Key);
            }

            // The assignments stay in the layout: they resolve to Recent because the folder is now a tombstone.
            StampLayout(l => l.WithFolderDeleted(folderId, Now));
        }

        await _db.DeleteFolderAsync(folderId, _cts.Token).ConfigureAwait(false);
        await CommitLocalLayoutAsync().ConfigureAwait(false);
        RaiseFoldersUpdated();
        ChatsUpdated?.Invoke(this, SortedChats());
    }

    /// <summary>Files a chat into a folder, or returns it to Recent when <paramref name="folderId"/> is null.</summary>
    public async Task MoveChatToFolderAsync(string chatId, string? folderId)
    {
        lock (_gate)
        {
            if (folderId is not null && !_folders.Exists(f => f.Id == folderId))
            {
                throw new ArgumentException("Unknown folder.", nameof(folderId));
            }

            // Moving to Recent is also a manual placement: it stops folder rules from filing the chat.
            if (!_chats.TryGetValue(chatId, out var c) || (c.FolderId == folderId && (folderId is not null || _layout.IsManuallyPlaced(chatId))))
            {
                return;
            }

            _chats[chatId] = c with { FolderId = folderId };
            StampLayout(l => l.WithAssignment(chatId, folderId, Now));
        }

        await _db.SetChatFolderAsync(chatId, folderId, _cts.Token).ConfigureAwait(false);
        await CommitLocalLayoutAsync().ConfigureAwait(false);
        ChatsUpdated?.Invoke(this, SortedChats());
    }

    /// <summary>Replaces a folder's auto-assign rules (null or empty: none). Chats the user placed by hand are never moved.</summary>
    public async Task SetFolderRulesAsync(string folderId, FolderRuleSet? rules)
    {
        rules = rules is { IsEmpty: false } ? rules : null;
        if (UpdateFolder(folderId, f => Equals(f.Rules, rules) ? f : f with { Rules = rules }) is { } updated)
        {
            await _db.UpsertFolderAsync(updated, _cts.Token).ConfigureAwait(false);
            await CommitLocalLayoutAsync().ConfigureAwait(false);
            RaiseFoldersUpdated();
            ChatsUpdated?.Invoke(this, SortedChats());
        }
    }

    /// <summary>True when the user moved the chat by hand (into a folder, or back to Recent); folder rules skip it.</summary>
    public bool IsManuallyPlaced(string chatId)
    {
        lock (_gate)
        {
            return _layout.IsManuallyPlaced(chatId);
        }
    }

    /// <summary>"Toggle favorite": moves the chat into Favorites, or out of it back to Recent.</summary>
    public Task SetFavoriteAsync(string chatId, bool favorite)
    {
        var chat = GetChat(chatId);
        if (chat is null)
        {
            return Task.CompletedTask;
        }

        return favorite
            ? MoveChatToFolderAsync(chatId, ChatFolder.FavoritesId)
            : chat.IsFavorite ? MoveChatToFolderAsync(chatId, null) : Task.CompletedTask;
    }

    private ChatFolder? UpdateFolder(string folderId, Func<ChatFolder, ChatFolder> change)
    {
        lock (_gate)
        {
            var i = _folders.FindIndex(f => f.Id == folderId);
            if (i < 0)
            {
                return null;
            }

            var updated = change(_folders[i]);
            if (updated == _folders[i])
            {
                return null;
            }

            _folders[i] = updated;
            StampLayout(l => l.WithFolder(updated, Now));
            return updated;
        }
    }

    /// <summary>
    /// Merges another PC's layout into this one (last writer wins per folder field and per chat) and applies the result to the
    /// sidebar and the cache. The merge happens under the lock, so a local edit made meanwhile is never lost. Returns the merged
    /// layout, which is what folder sync uploads.
    /// </summary>
    public async Task<FolderLayout> MergeLayoutAsync(FolderLayout remote)
    {
        List<ChatFolder> upserts;
        List<string> deletes;
        var moves = new List<(string ChatId, string? FolderId)>();
        FolderLayout merged;
        lock (_gate)
        {
            merged = FolderLayout.Merge(_layout, remote);
            _layout = merged;
            var target = merged.LiveFolders();
            var current = _folders.ToDictionary(f => f.Id, StringComparer.Ordinal);
            upserts = target.Where(f => !current.TryGetValue(f.Id, out var c) || c != f).ToList();
            var live = target.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
            deletes = _folders.Where(f => !f.IsBuiltIn && !live.Contains(f.Id)).Select(f => f.Id).ToList();
            _folders = [.. target];

            foreach (var c in _chats.Values.ToList())
            {
                var folder = merged.FolderOf(c.Id, out var known);
                var wanted = known ? folder : c.FolderId is { } fid && live.Contains(fid) ? fid : null;
                if (wanted != c.FolderId)
                {
                    _chats[c.Id] = c with { FolderId = wanted };
                    moves.Add((c.Id, wanted));
                }
            }

            foreach (var a in merged.Assignments.Values.Where(a => !_chats.ContainsKey(a.ChatId)))
            {
                var folder = merged.FolderOf(a.ChatId, out _);
                if (_pendingAssignments.GetValueOrDefault(a.ChatId) == folder)
                {
                    continue;
                }

                if (folder is null)
                {
                    _pendingAssignments.Remove(a.ChatId);
                }
                else
                {
                    _pendingAssignments[a.ChatId] = folder;
                }

                moves.Add((a.ChatId, folder));
            }
        }

        foreach (var f in upserts)
        {
            await _db.UpsertFolderAsync(f, _cts.Token).ConfigureAwait(false);
        }

        foreach (var id in deletes)
        {
            await _db.DeleteFolderAsync(id, _cts.Token).ConfigureAwait(false);
        }

        foreach (var (chatId, folderId) in moves)
        {
            await _db.SetChatFolderAsync(chatId, folderId, _cts.Token).ConfigureAwait(false);
        }

        await SaveLayoutAsync().ConfigureAwait(false);
        if (upserts.Count > 0 || deletes.Count > 0)
        {
            RaiseFoldersUpdated();
        }

        // Folder changes can change rules, and with them where unplaced chats show.
        if (moves.Count > 0 || upserts.Count > 0 || deletes.Count > 0)
        {
            ChatsUpdated?.Invoke(this, SortedChats());
        }

        return merged;
    }

    /// <summary>
    /// Loads the stored layout at startup. Folders and assignments it does not know (a cache from before sync existed) are
    /// stamped with the Unix epoch, so any real edit made on another PC wins over them.
    /// </summary>
    private async Task LoadLayoutAsync(IReadOnlyList<ChatFolder> folders, CancellationToken ct)
    {
        var assignments = await _db.LoadChatFoldersAsync(ct).ConfigureAwait(false);
        var stored = await _db.GetValueAsync(LayoutKey, ct).ConfigureAwait(false) is { } json
            ? FolderLayout.Deserialize(System.Text.Encoding.UTF8.GetBytes(json))
            : null;
        var local = FolderLayout.FromLocal(folders, assignments, DateTimeOffset.UnixEpoch);
        lock (_gate)
        {
            _layout = stored is null ? local : FolderLayout.Merge(stored, local);
            foreach (var (chatId, folderId) in assignments)
            {
                if (!_chats.ContainsKey(chatId))
                {
                    _pendingAssignments[chatId] = folderId;
                }
            }
        }

        if (stored is null)
        {
            await SaveLayoutAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Rule evaluation for the current folders, or null when no folder has rules. Call under <see cref="_gate"/>.</summary>
    private FolderRuleResolver? RuleResolver() => FolderRuleResolver.Create(_folders, _me.UserId);

    /// <summary>Sets <see cref="ChatSummary.AutoFolderId"/> for a chat not placed by hand. Call under <see cref="_gate"/>.</summary>
    private ChatSummary WithAutoFolder(ChatSummary chat, FolderRuleResolver? rules)
    {
        var auto = rules is null || chat.FolderId is not null || _layout.IsManuallyPlaced(chat.Id) ? null : rules.Resolve(chat);
        return chat.AutoFolderId == auto ? chat : chat with { AutoFolderId = auto };
    }

    /// <summary>Applies a folder assignment that arrived before its chat did. Call under <see cref="_gate"/>.</summary>
    private ChatSummary WithPendingFolder(ChatSummary chat) =>
        chat.FolderId is null && _pendingAssignments.Remove(chat.Id, out var folderId) && _folders.Exists(f => f.Id == folderId)
            ? chat with { FolderId = folderId }
            : chat;

    private DateTimeOffset Now => _time.GetUtcNow();

    /// <summary>Call under <see cref="_gate"/>.</summary>
    private void StampLayout(Func<FolderLayout, FolderLayout> change) => _layout = change(_layout);

    private async Task SaveLayoutAsync()
    {
        var json = System.Text.Encoding.UTF8.GetString(Layout.Serialize());
        await _db.SetValueAsync(LayoutKey, json, _cts.Token).ConfigureAwait(false);
    }

    /// <summary>Persists a layout stamped by a local edit and tells folder sync to upload it.</summary>
    private async Task CommitLocalLayoutAsync()
    {
        await SaveLayoutAsync().ConfigureAwait(false);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseFoldersUpdated() => FoldersUpdated?.Invoke(this, Folders);
}
