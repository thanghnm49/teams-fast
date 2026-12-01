using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Graph.Http;
using TeamsFast.Storage;
using TeamsFast.Sync;

namespace TeamsFast.Tests;

/// <summary>Milestone G: TeamsFast-local chat folders (storage, sync engine operations, sidebar layout).</summary>
public sealed class FolderStorageTests : IAsyncLifetime
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("teamsfast-folders");
    private readonly AesGcmCacheProtector _protector = new(AesGcmCacheProtector.GenerateKey());
    private CacheDatabase _db = null!;

    private string DbPath => Path.Combine(_dir.FullName, "cache.db");

    public async Task InitializeAsync()
    {
        _db = new CacheDatabase(DbPath, _protector);
        await _db.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        _protector.Dispose();
        CacheDatabase.DeleteAccountData(_dir.FullName);
    }

    [Fact]
    public async Task Migration_moves_legacy_favorites_into_the_Favorites_folder()
    {
        var legacy = Path.Combine(_dir.FullName, "legacy", "cache.db");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        await using (var conn = new SqliteConnection("Data Source=" + legacy + ";Pooling=False"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE chats (id TEXT PRIMARY KEY, last_message_at INTEGER, favorite INTEGER NOT NULL DEFAULT 0, sync_cursor INTEGER,
                    oldest_loaded INTEGER, has_more INTEGER NOT NULL DEFAULT 1, payload BLOB NOT NULL);
                CREATE TABLE messages (chat_id TEXT NOT NULL, id TEXT NOT NULL, client_id TEXT, created_at INTEGER NOT NULL, modified_at INTEGER NOT NULL,
                    state INTEGER NOT NULL DEFAULT 0, payload BLOB NOT NULL, PRIMARY KEY (chat_id, id)) WITHOUT ROWID;
                CREATE TABLE kv (key TEXT PRIMARY KEY, value TEXT);
                INSERT INTO chats (id, last_message_at, favorite, payload) VALUES ('fav', 2, 1, $p1), ('plain', 1, 0, $p2);
                PRAGMA user_version = 1;
                """;
            cmd.Parameters.AddWithValue("$p1", _protector.Protect(Encoding.UTF8.GetBytes("{\"id\":\"fav\"}")));
            cmd.Parameters.AddWithValue("$p2", _protector.Protect(Encoding.UTF8.GetBytes("{\"id\":\"plain\"}")));
            await cmd.ExecuteNonQueryAsync();
        }

        await using var db = new CacheDatabase(legacy, _protector);
        await db.InitializeAsync();

        var chats = await db.LoadChatsAsync();
        Assert.Equal(ChatFolder.FavoritesId, chats.Single(c => c.Id == "fav").FolderId);
        Assert.True(chats.Single(c => c.Id == "fav").IsFavorite);
        Assert.Null(chats.Single(c => c.Id == "plain").FolderId);
        var folder = Assert.Single(await db.LoadFoldersAsync());
        Assert.True(folder.IsBuiltIn);
        Assert.Equal(ChatFolder.FavoritesName, folder.Name);
        Assert.Equal(3, db.SchemaVersion);
    }

    [Fact]
    public async Task Folder_crud_and_assignment_round_trip_with_encrypted_names()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1" }, new ChatSummary { Id = "c2" }]);
        await _db.UpsertFolderAsync(new ChatFolder("f1", "SECRET-FOLDER-Dự-án", 1, IsCollapsed: true));
        await _db.SetChatFolderAsync("c1", "f1");
        await _db.SetChatFolderAsync("c1", ChatFolder.FavoritesId);
        await _db.SetChatFolderAsync("c2", "f1");
        await _db.SetChatFolderAsync("c2", null);

        var folders = await _db.LoadFoldersAsync();
        var f1 = folders.Single(f => f.Id == "f1");
        Assert.Equal("SECRET-FOLDER-Dự-án", f1.Name);
        Assert.True(f1.IsCollapsed);
        var map = await _db.LoadChatFoldersAsync();
        Assert.Equal(ChatFolder.FavoritesId, map["c1"]);
        Assert.False(map.ContainsKey("c2"));

        await _db.UpsertFolderAsync(f1 with { Name = "Renamed", IsCollapsed = false });
        Assert.Equal("Renamed", (await _db.LoadFoldersAsync()).Single(f => f.Id == "f1").Name);

        await _db.DisposeAsync();
        var text = Encoding.UTF8.GetString([.. await File.ReadAllBytesAsync(DbPath), .. File.Exists(DbPath + "-wal") ? await File.ReadAllBytesAsync(DbPath + "-wal") : []]);
        Assert.DoesNotContain("SECRET-FOLDER", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Renamed", text, StringComparison.Ordinal);
        _db = new CacheDatabase(DbPath, _protector);
    }

    [Fact]
    public async Task Assigning_an_unknown_folder_fails()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1" }]);
        await Assert.ThrowsAsync<SqliteException>(() => _db.SetChatFolderAsync("c1", "missing"));
    }

    [Fact]
    public async Task Deleting_a_folder_returns_its_chats_to_Recent_and_Favorites_is_protected()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1" }]);
        await _db.UpsertFolderAsync(new ChatFolder("f1", "Work", 1, false));
        await _db.SetChatFolderAsync("c1", "f1");
        await _db.DeleteFolderAsync("f1");
        Assert.Null((await _db.LoadChatsAsync()).Single().FolderId);
        Assert.Empty(await _db.LoadChatFoldersAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => _db.DeleteFolderAsync(ChatFolder.FavoritesId));
    }

    [Fact]
    public async Task Pruning_and_resyncing_chats_keeps_folder_assignments()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1" }]);
        await _db.UpsertFolderAsync(new ChatFolder("f1", "Work", 1, false));
        await _db.SetChatFolderAsync("c1", "f1");
        await _db.UpsertMessagesAsync(Enumerable.Range(0, 20).Select(i => new ChatMessageItem
        {
            Id = "m" + i,
            ChatId = "c1",
            CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(i),
            LastModifiedAt = DateTimeOffset.UnixEpoch.AddMinutes(i),
        }));
        await _db.PruneAsync("c1", 5);
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1", Topic = "updated from Graph" }]);

        var chat = (await _db.LoadChatsAsync()).Single();
        Assert.Equal("f1", chat.FolderId);
        Assert.Equal("updated from Graph", chat.Topic);
    }

    [Fact]
    public async Task Clearing_the_account_cache_removes_folders()
    {
        await _db.UpsertFolderAsync(new ChatFolder("f1", "Work", 1, false));
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1" }]);
        await _db.SetChatFolderAsync("c1", "f1");
        await _db.DisposeAsync();

        CacheDatabase.DeleteAccountData(_dir.FullName);

        _db = new CacheDatabase(DbPath, _protector);
        await _db.InitializeAsync();
        Assert.Equal([ChatFolder.FavoritesId], (await _db.LoadFoldersAsync()).Select(f => f.Id));
        Assert.Empty(await _db.LoadChatFoldersAsync());
    }

    [Fact]
    public async Task Folder_order_is_written_in_one_batch()
    {
        await _db.UpsertFolderAsync(new ChatFolder("a", "A", 1, false));
        await _db.UpsertFolderAsync(new ChatFolder("b", "B", 2, false));
        await _db.SetFolderOrderAsync([("a", 2), ("b", 1)]);
        Assert.Equal(["favorites", "b", "a"], ChatSidebarLayout.Ordered(await _db.LoadFoldersAsync()).Select(f => f.Id));
    }
}

public sealed class FolderSyncEngineTests : IAsyncLifetime
{
    private readonly AesGcmCacheProtector _protector = new(AesGcmCacheProtector.GenerateKey());
    private CacheDatabase _db = null!;
    private SyncEngine _engine = null!;

    public async Task InitializeAsync()
    {
        _db = new CacheDatabase(null, _protector);
        await _db.InitializeAsync();
        await _db.UpsertChatsAsync([
            new ChatSummary { Id = "c1", LastMessageAt = DateTimeOffset.UnixEpoch.AddMinutes(3) },
            new ChatSummary { Id = "c2", LastMessageAt = DateTimeOffset.UnixEpoch.AddMinutes(2) },
            new ChatSummary { Id = "c3", LastMessageAt = DateTimeOffset.UnixEpoch.AddMinutes(1) },
        ]);
        var stub = new StubHandler((_, _) => StubHandler.Json("{\"value\":[]}"));
        var retry = new GraphRetryHandler(new RetryPolicy { MaxAttempts = 1 }, NullLogger.Instance) { InnerHandler = stub };
        var auth = new GraphAuthHandler(new FakeTokens()) { InnerHandler = retry };
        var graph = new GraphClient(new HttpClient(auth) { BaseAddress = new Uri(GraphClient.BaseUrl) }, NullLogger<GraphClient>.Instance);
        _engine = new SyncEngine(graph, _db, new SyncIdentity("me", "Me", "tid"), new SyncOptions(), NullLogger<SyncEngine>.Instance);
        await _engine.LoadCacheAsync();
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        await _db.DisposeAsync();
        _protector.Dispose();
    }

    [Fact]
    public async Task Create_move_and_toggle_favorite()
    {
        var work = await _engine.CreateFolderAsync("  Work  ");
        Assert.Equal("Work", work.Name);
        await _engine.MoveChatToFolderAsync("c1", work.Id);
        await _engine.SetFavoriteAsync("c2", true);

        Assert.Equal(work.Id, _engine.GetChat("c1")!.FolderId);
        Assert.True(_engine.GetChat("c2")!.IsFavorite);
        Assert.Equal(work.Id, (await _db.LoadChatFoldersAsync())["c1"]);

        // Un-favoriting a chat that is in another folder leaves it there; un-favoriting a favorite returns it to Recent.
        await _engine.SetFavoriteAsync("c1", false);
        Assert.Equal(work.Id, _engine.GetChat("c1")!.FolderId);
        await _engine.SetFavoriteAsync("c2", false);
        Assert.Null(_engine.GetChat("c2")!.FolderId);
        await Assert.ThrowsAsync<ArgumentException>(() => _engine.CreateFolderAsync("   "));
    }

    [Fact]
    public async Task Reorder_keeps_Favorites_first_and_persists()
    {
        var a = await _engine.CreateFolderAsync("A");
        var b = await _engine.CreateFolderAsync("B");
        var c = await _engine.CreateFolderAsync("C");
        await _engine.MoveFolderAsync(c.Id, -1);
        await _engine.MoveFolderAsync(c.Id, -1);
        await _engine.MoveFolderAsync(c.Id, -1); // already first: no-op
        await _engine.MoveFolderAsync(ChatFolder.FavoritesId, 1); // built-in: no-op

        Assert.Equal([ChatFolder.FavoritesId, c.Id, a.Id, b.Id], _engine.Folders.Select(f => f.Id));
        Assert.Equal([ChatFolder.FavoritesId, c.Id, a.Id, b.Id], ChatSidebarLayout.Ordered(await _db.LoadFoldersAsync()).Select(f => f.Id));
    }

    [Fact]
    public async Task Dragging_a_folder_several_places_renumbers_and_keeps_Favorites_first()
    {
        var a = await _engine.CreateFolderAsync("A");
        var b = await _engine.CreateFolderAsync("B");
        var c = await _engine.CreateFolderAsync("C");
        await _engine.MoveFolderAsync(a.Id, 2);
        Assert.Equal([ChatFolder.FavoritesId, b.Id, c.Id, a.Id], _engine.Folders.Select(f => f.Id));
        await _engine.MoveFolderAsync(a.Id, -2);
        Assert.Equal([ChatFolder.FavoritesId, a.Id, b.Id, c.Id], ChatSidebarLayout.Ordered(await _db.LoadFoldersAsync()).Select(f => f.Id));
    }

    [Fact]
    public async Task Delete_returns_chats_to_Recent_rename_and_collapse_persist()
    {
        var work = await _engine.CreateFolderAsync("Work");
        await _engine.MoveChatToFolderAsync("c1", work.Id);
        await _engine.RenameFolderAsync(work.Id, "Job");
        await _engine.SetFolderCollapsedAsync(work.Id, true);
        var stored = (await _db.LoadFoldersAsync()).Single(f => f.Id == work.Id);
        Assert.Equal("Job", stored.Name);
        Assert.True(stored.IsCollapsed);

        IReadOnlyList<ChatSummary>? raised = null;
        _engine.ChatsUpdated += (_, list) => raised = list;
        await _engine.DeleteFolderAsync(work.Id);

        Assert.Null(_engine.GetChat("c1")!.FolderId);
        Assert.Null(raised!.Single(ch => ch.Id == "c1").FolderId);
        Assert.Equal([ChatFolder.FavoritesId], _engine.Folders.Select(f => f.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.DeleteFolderAsync(ChatFolder.FavoritesId));
        await Assert.ThrowsAsync<ArgumentException>(() => _engine.MoveChatToFolderAsync("c2", work.Id));
    }

    [Fact]
    public async Task Folders_survive_a_restart_of_the_engine()
    {
        var work = await _engine.CreateFolderAsync("Work");
        await _engine.MoveChatToFolderAsync("c3", work.Id);

        var graph = new GraphClient(new HttpClient(new StubHandler((_, _) => StubHandler.Json("{}"))) { BaseAddress = new Uri(GraphClient.BaseUrl) }, NullLogger<GraphClient>.Instance);
        await using var second = new SyncEngine(graph, _db, new SyncIdentity("me", "Me", "tid"), new SyncOptions(), NullLogger<SyncEngine>.Instance);
        await second.LoadCacheAsync();
        Assert.Equal(work.Id, second.GetChat("c3")!.FolderId);
        Assert.Contains(second.Folders, f => f.Id == work.Id && f.Name == "Work");
    }
}

public sealed class ChatSidebarLayoutTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UnixEpoch;

    private static ChatSummary Chat(string id, int minute, string? folder = null, bool unread = false, bool hidden = false, string? topic = null) => new()
    {
        Id = id,
        Topic = topic ?? id,
        LastMessageAt = T0.AddMinutes(minute),
        LastReadAt = unread ? T0 : T0.AddMinutes(minute),
        LastMessageFromId = "someone",
        FolderId = folder,
        IsHidden = hidden,
    };

    private static readonly ChatFolder Favorites = new(ChatFolder.FavoritesId, ChatFolder.FavoritesName, 0, false);

    private static string Shape(IReadOnlyList<SidebarEntry> rows) => string.Join(" ", rows.Select(r => r switch
    {
        SidebarHeaderEntry h => "[" + h.Title + (h.IsCollapsed ? "+" : string.Empty) + (h.UnreadCount > 0 ? ":" + h.UnreadCount : string.Empty) + "]",
        SidebarChatEntry c => c.Chat.Id,
        _ => "?",
    }));

    [Fact]
    public void Without_folders_or_favorites_the_list_is_flat()
    {
        var rows = ChatSidebarLayout.Build([Chat("a", 3), Chat("b", 2)], [Favorites], "me");
        Assert.Equal("a b", Shape(rows));
    }

    [Fact]
    public void Sections_are_Favorites_then_folders_in_order_then_Recent_then_Hidden()
    {
        var folders = new[] { new ChatFolder("z", "Zeta", 2, false), Favorites, new ChatFolder("w", "Work", 1, false) };
        var chats = new[]
        {
            Chat("r1", 9), Chat("w1", 8, "w", unread: true), Chat("f1", 7, ChatFolder.FavoritesId), Chat("z1", 6, "z"),
            Chat("w2", 5, "w", unread: true), Chat("h1", 4, "w", hidden: true), Chat("r2", 3, "deleted-folder"),
        };

        var rows = ChatSidebarLayout.Build(chats, folders, "me");

        Assert.Equal("[Favorites] f1 [Work:2] w1 w2 [Zeta] z1 [Recent] r1 r2 [Hidden] h1", Shape(rows));
        var work = rows.OfType<SidebarHeaderEntry>().Single(h => h.FolderId == "w");
        Assert.False(work.CanMoveUp);
        Assert.True(work.CanMoveDown);
        var zeta = rows.OfType<SidebarHeaderEntry>().Single(h => h.FolderId == "z");
        Assert.True(zeta.CanMoveUp);
        Assert.False(zeta.CanMoveDown);
        Assert.False(rows.OfType<SidebarHeaderEntry>().Single(h => h.FolderId == ChatFolder.FavoritesId).CanMoveDown);
    }

    [Fact]
    public void Collapsed_folders_keep_their_header_and_unread_count()
    {
        var folders = new[] { Favorites, new ChatFolder("w", "Work", 1, IsCollapsed: true) };
        var rows = ChatSidebarLayout.Build([Chat("w1", 3, "w", unread: true), Chat("r1", 2)], folders, "me");
        Assert.Equal("[Favorites] [Work+:1] [Recent] r1", Shape(rows));
    }

    [Fact]
    public void Empty_user_folders_show_as_drop_targets_and_Favorites_too()
    {
        var folders = new[] { Favorites, new ChatFolder("w", "Work", 1, false) };
        Assert.Equal("[Favorites] [Work] [Recent] r1", Shape(ChatSidebarLayout.Build([Chat("r1", 2)], folders, "me")));
    }

    [Fact]
    public void A_filter_searches_all_folders_expands_matches_and_drops_empty_sections()
    {
        var folders = new[] { Favorites, new ChatFolder("w", "Work", 1, IsCollapsed: true), new ChatFolder("x", "Other", 2, false) };
        var chats = new[] { Chat("alpha-w", 4, "w"), Chat("beta-x", 3, "x"), Chat("alpha-r", 2), Chat("beta-r", 1) };

        var rows = ChatSidebarLayout.Build(chats, folders, "me", c => c.Id.StartsWith("alpha", StringComparison.Ordinal));

        Assert.Equal("[Work] alpha-w [Recent] alpha-r", Shape(rows));
        Assert.Equal("[Work] alpha-w", Shape(ChatSidebarLayout.Build(chats.Take(2).ToList(), folders, "me", c => c.Id.StartsWith("alpha", StringComparison.Ordinal))));
    }

    [Fact]
    public void Hidden_chats_without_folders_get_only_a_Hidden_header()
    {
        var rows = ChatSidebarLayout.Build([Chat("a", 2), Chat("h", 1, hidden: true)], [Favorites], "me");
        Assert.Equal("a [Hidden] h", Shape(rows));
    }

    [Fact]
    public void Accessible_names_describe_folder_state()
    {
        Assert.Equal("Folder Work, 3 unread, expanded", ChatSidebarLayout.AccessibleName(SidebarSectionKind.Folder, "Work", 3, false));
        Assert.Equal("Folder Work, collapsed", ChatSidebarLayout.AccessibleName(SidebarSectionKind.Folder, "Work", 0, true));
        Assert.Equal("Recent, 1 unread", ChatSidebarLayout.AccessibleName(SidebarSectionKind.Recent, "Recent", 1, false));
    }

    [Fact]
    public void Folder_names_are_trimmed_and_bounded()
    {
        Assert.Null(ChatFolder.NormalizeName("  \r\n "));
        Assert.Equal("a b", ChatFolder.NormalizeName(" a\nb "));
        Assert.Equal(ChatFolder.MaxNameLength, ChatFolder.NormalizeName(new string('x', 200))!.Length);
    }

    [Fact]
    public void Tabs_are_only_All_without_folders_and_otherwise_list_All_Favorites_then_folders()
    {
        var onlyAll = ChatSidebarLayout.Tabs([Chat("a", 1, unread: true)], [Favorites], "me");
        Assert.Equal(["all"], onlyAll.Select(t => t.Key));
        Assert.Equal([1], onlyAll.Select(t => t.UnreadCount));

        var folders = new[] { new ChatFolder("z", "Zeta", 2, false), Favorites, new ChatFolder("w", "Work", 1, false) };
        var chats = new[] { Chat("a", 4, "w", unread: true), Chat("b", 3), Chat("c", 2, "z"), Chat("h", 1, "w", unread: true, hidden: true) };
        var tabs = ChatSidebarLayout.Tabs(chats, folders, "me");
        Assert.Equal(["all", "favorites", "w", "z"], tabs.Select(t => t.Key));
        Assert.Equal([1, 0, 1, 0], tabs.Select(t => t.UnreadCount));
        Assert.Equal([false, false, true, true], tabs.Select(t => t.CanReorder));
    }

    [Fact]
    public void The_All_tab_is_flat_newest_first_with_Hidden_last_and_a_folder_tab_shows_only_its_chats()
    {
        var folders = new[] { Favorites, new ChatFolder("w", "Work", 1, false) };
        var chats = new[] { Chat("a", 4), Chat("b", 3, "w"), Chat("c", 2), Chat("h", 1, "w", hidden: true) };
        Assert.Equal("a b c [Hidden] h", Shape(ChatSidebarLayout.Build(chats, folders, "me", null, ChatSidebarLayout.AllKey)));
        Assert.Equal("b", Shape(ChatSidebarLayout.Build(chats, folders, "me", null, "w")));
        Assert.Equal("a b c [Hidden] h", Shape(ChatSidebarLayout.Build(chats, folders, "me", null, "deleted-folder")));
    }

    [Fact]
    public void Filtering_ignores_the_active_tab_and_stays_grouped()
    {
        var folders = new[] { Favorites, new ChatFolder("w", "Work", 1, false) };
        var chats = new[] { Chat("a", 3), Chat("b", 2, "w") };
        var rows = ChatSidebarLayout.Build(chats, folders, "me", c => true, "w");
        Assert.Equal("[Work] b [Recent] a", Shape(rows));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(-3, null)]
    [InlineData(5, "5")]
    [InlineData(99, "99")]
    [InlineData(100, "99+")]
    public void Unread_badge_text(int count, string? expected) => Assert.Equal(expected, UnreadBadge.Text(count));
}
