using TeamsFast.Core.Models;

namespace TeamsFast.Sync;

/// <summary>
/// Chat folders (Milestone G). TeamsFast-local: Graph has no API for Teams' custom chat sections, so folders live only in this
/// account's encrypted cache. Favorites is the built-in folder that replaced the old favorite flag.
/// </summary>
public sealed partial class SyncEngine
{
    private List<ChatFolder> _folders = [new ChatFolder(ChatFolder.FavoritesId, ChatFolder.FavoritesName, 0, false)];

    /// <summary>Raised after folders were created, renamed, reordered, collapsed or deleted.</summary>
    public event EventHandler<IReadOnlyList<ChatFolder>>? FoldersUpdated;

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
        }

        await _db.UpsertFolderAsync(folder, _cts.Token).ConfigureAwait(false);
        RaiseFoldersUpdated();
        return folder;
    }

    public async Task RenameFolderAsync(string folderId, string name)
    {
        var normalized = ChatFolder.NormalizeName(name) ?? throw new ArgumentException("A folder needs a name.", nameof(name));
        if (UpdateFolder(folderId, f => f.IsBuiltIn ? f : f with { Name = normalized }) is { } updated)
        {
            await _db.UpsertFolderAsync(updated, _cts.Token).ConfigureAwait(false);
            RaiseFoldersUpdated();
        }
    }

    public async Task SetFolderCollapsedAsync(string folderId, bool collapsed)
    {
        if (UpdateFolder(folderId, f => f with { IsCollapsed = collapsed }) is { } updated)
        {
            await _db.UpsertFolderAsync(updated, _cts.Token).ConfigureAwait(false);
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
        }

        await _db.SetFolderOrderAsync(order, _cts.Token).ConfigureAwait(false);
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
        }

        await _db.DeleteFolderAsync(folderId, _cts.Token).ConfigureAwait(false);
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

            if (!_chats.TryGetValue(chatId, out var c) || c.FolderId == folderId)
            {
                return;
            }

            _chats[chatId] = c with { FolderId = folderId };
        }

        await _db.SetChatFolderAsync(chatId, folderId, _cts.Token).ConfigureAwait(false);
        ChatsUpdated?.Invoke(this, SortedChats());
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
            return updated;
        }
    }

    private void RaiseFoldersUpdated() => FoldersUpdated?.Invoke(this, Folders);
}
