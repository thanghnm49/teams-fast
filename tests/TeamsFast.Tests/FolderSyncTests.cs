using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Graph.Http;
using TeamsFast.Storage;
using TeamsFast.Sync;

namespace TeamsFast.Tests;

/// <summary>Milestone G2: the timestamped folder layout and its last-writer-wins merge.</summary>
public sealed class FolderLayoutTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);

    private static FolderLayout Base() =>
        FolderLayout.Empty
            .WithFolder(new ChatFolder("w", "Work", 1, false), T0)
            .WithAssignment("c1", "w", T0);

    [Fact]
    public void Edits_to_different_fields_on_two_PCs_are_both_kept()
    {
        var a = Base().WithFolder(new ChatFolder("w", "Work (team)", 1, false), T0.AddMinutes(2));
        var b = Base().WithFolder(new ChatFolder("w", "Work", 1, true), T0.AddMinutes(3));

        var merged = FolderLayout.Merge(a, b).LiveFolders().Single(f => f.Id == "w");

        Assert.Equal("Work (team)", merged.Name);
        Assert.True(merged.IsCollapsed);
    }

    [Fact]
    public void The_later_edit_of_the_same_field_wins()
    {
        var a = Base().WithFolder(new ChatFolder("w", "Older", 1, false), T0.AddMinutes(2));
        var b = Base().WithFolder(new ChatFolder("w", "Newer", 1, false), T0.AddMinutes(5));

        Assert.Equal("Newer", FolderLayout.Merge(a, b).LiveFolders().Single(f => f.Id == "w").Name);
        Assert.Equal("Newer", FolderLayout.Merge(b, a).LiveFolders().Single(f => f.Id == "w").Name);
    }

    [Fact]
    public void Merge_is_commutative_and_idempotent_even_on_timestamp_ties()
    {
        var a = Base().WithFolder(new ChatFolder("w", "A", 1, false), T0.AddMinutes(1)).WithAssignment("c2", "w", T0.AddMinutes(1));
        var b = Base().WithFolder(new ChatFolder("w", "B", 2, true), T0.AddMinutes(1)).WithAssignment("c2", null, T0.AddMinutes(1));

        var ab = FolderLayout.Merge(a, b);
        Assert.True(ab.ContentEquals(FolderLayout.Merge(b, a)));
        Assert.True(ab.ContentEquals(FolderLayout.Merge(ab, a)));
        Assert.True(ab.ContentEquals(FolderLayout.Merge(ab, ab)));
    }

    [Fact]
    public void Untouched_fields_are_not_restamped()
    {
        var layout = Base().WithFolder(new ChatFolder("w", "Work", 1, true), T0.AddMinutes(9));
        var w = layout.Folders["w"];
        Assert.Equal(T0, w.NameAt);
        Assert.Equal(T0, w.OrderAt);
        Assert.Equal(T0.AddMinutes(9), w.CollapsedAt);
        Assert.Same(layout, layout.WithFolder(new ChatFolder("w", "Work", 1, true), T0.AddMinutes(20)));
    }

    [Fact]
    public void Deleting_is_final_and_its_chats_go_back_to_Recent()
    {
        var deletedOnA = Base().WithFolderDeleted("w", T0.AddMinutes(1));
        var renamedLaterOnB = Base().WithFolder(new ChatFolder("w", "Renamed", 1, false), T0.AddMinutes(9));

        var merged = FolderLayout.Merge(deletedOnA, renamedLaterOnB);

        Assert.DoesNotContain(merged.LiveFolders(), f => f.Id == "w");
        Assert.Null(merged.FolderOf("c1", out var known));
        Assert.True(known);
    }

    [Fact]
    public void Chat_assignment_is_last_writer_wins()
    {
        var withProjects = Base().WithFolder(new ChatFolder("p", "Projects", 2, false), T0);
        var a = withProjects.WithAssignment("c1", "p", T0.AddMinutes(4));
        var b = withProjects.WithAssignment("c1", null, T0.AddMinutes(6));

        Assert.Null(FolderLayout.Merge(a, b).FolderOf("c1", out _));
        Assert.Equal("p", FolderLayout.Merge(a, withProjects).FolderOf("c1", out _));
        Assert.Null(Base().FolderOf("unknown", out var known));
        Assert.False(known);
    }

    [Fact]
    public void Favorites_is_always_present_and_its_name_is_never_stored()
    {
        var layout = FolderLayout.Empty.WithFolder(new ChatFolder(ChatFolder.FavoritesId, ChatFolder.FavoritesName, 0, true), T0);
        Assert.Null(layout.Folders[ChatFolder.FavoritesId].Name);
        Assert.Contains(FolderLayout.Empty.LiveFolders(), f => f.IsBuiltIn);
        Assert.True(layout.LiveFolders().Single(f => f.IsBuiltIn).IsCollapsed);
    }

    [Fact]
    public void File_round_trips_and_holds_only_folder_names_and_chat_ids()
    {
        var layout = Base().WithFolder(new ChatFolder("p", "Dự án \"Q4\"", 2, true), T0.AddMinutes(1)).WithFolderDeleted("old", T0);
        var json = Encoding.UTF8.GetString(layout.Serialize());

        var back = FolderLayout.Deserialize(Encoding.UTF8.GetBytes(json));

        Assert.NotNull(back);
        Assert.True(layout.ContentEquals(back));
        Assert.Contains("\"version\":1", json, StringComparison.Ordinal);
        Assert.Equal("Dự án \"Q4\"", back.LiveFolders().Single(f => f.Id == "p").Name);
        Assert.DoesNotContain("preview", json, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"version\":0}")]
    public void Garbage_is_not_a_layout(string json) => Assert.Null(FolderLayout.Deserialize(Encoding.UTF8.GetBytes(json)));

    [Fact]
    public void A_newer_file_version_is_read_and_reported()
    {
        var layout = FolderLayout.Deserialize("""{"version":7,"folders":[{"id":"x","name":"X","futureField":1}],"futureList":[]}"""u8);
        Assert.NotNull(layout);
        Assert.Equal(7, layout.Version);
        Assert.Contains(layout.LiveFolders(), f => f.Name == "X");
    }

    [Fact]
    public void Prune_forgets_old_tombstones_only()
    {
        var now = T0.AddDays(400);
        var layout = Base()
            .WithFolderDeleted("gone", T0)
            .WithFolderDeleted("recent", now.AddDays(-1))
            .WithAssignment("c9", null, T0)
            .WithAssignment("c8", null, now);

        var pruned = layout.Prune(now);

        Assert.False(pruned.Folders.ContainsKey("gone"));
        Assert.True(pruned.Folders.ContainsKey("recent"));
        Assert.True(pruned.Folders.ContainsKey("w"));
        Assert.False(pruned.Assignments.ContainsKey("c9"));
        Assert.True(pruned.Assignments.ContainsKey("c8"));
        Assert.True(pruned.Assignments.ContainsKey("c1"));
    }
}

/// <summary>Milestone G2: two PCs (two engines with their own caches) syncing through a shared fake app folder.</summary>
public sealed class FolderSyncServiceTests : IAsyncLifetime
{
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeLayoutStore _store = new();
    private readonly List<IAsyncDisposable> _owned = [];
    private SyncEngine _a = null!;
    private SyncEngine _b = null!;

    public async Task InitializeAsync()
    {
        _a = await NewPcAsync();
        _b = await NewPcAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var d in Enumerable.Reverse(_owned))
        {
            await d.DisposeAsync();
        }
    }

    [Fact]
    public async Task Folders_made_on_one_PC_appear_on_the_other()
    {
        var work = await _a.CreateFolderAsync("Work");
        await _a.MoveChatToFolderAsync("c1", work.Id);
        await _a.SetFavoriteAsync("c2", true);

        Assert.True(await Service(_a).SyncOnceAsync(default));
        Assert.Equal(1, _store.Uploads);
        Assert.Null(_store.LastIfMatch);

        Assert.True(await Service(_b).SyncOnceAsync(default));
        Assert.Contains(_b.Folders, f => f.Id == work.Id && f.Name == "Work");
        Assert.Equal(work.Id, _b.GetChat("c1")!.FolderId);
        Assert.True(_b.GetChat("c2")!.IsFavorite);
        Assert.Equal(1, _store.Uploads); // B had nothing new: no upload
    }

    [Fact]
    public async Task Concurrent_edits_merge_and_a_stale_upload_is_retried_not_clobbered()
    {
        var work = await _a.CreateFolderAsync("Work");
        await Service(_a).SyncOnceAsync(default);
        await Service(_b).SyncOnceAsync(default);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await _a.RenameFolderAsync(work.Id, "Work (team)");
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _b.SetFolderCollapsedAsync(work.Id, true);
        await _b.MoveChatToFolderAsync("c3", work.Id);

        // A uploads first; B's upload then carries a stale eTag, gets a conflict, merges and retries.
        await Service(_a).SyncOnceAsync(default);
        _store.ConflictBeforeNextUpload = true;
        await Service(_b).SyncOnceAsync(default);
        await Service(_a).SyncOnceAsync(default);

        foreach (var pc in new[] { _a, _b })
        {
            var f = pc.Folders.Single(x => x.Id == work.Id);
            Assert.Equal("Work (team)", f.Name);
            Assert.True(f.IsCollapsed);
            Assert.Equal(work.Id, pc.GetChat("c3")!.FolderId);
        }

        Assert.Equal(1, _store.Conflicts);
        Assert.True(_a.Layout.ContentEquals(_b.Layout));
    }

    [Fact]
    public async Task Deleting_on_one_PC_deletes_everywhere()
    {
        var work = await _a.CreateFolderAsync("Work");
        await _a.MoveChatToFolderAsync("c1", work.Id);
        await Service(_a).SyncOnceAsync(default);
        await Service(_b).SyncOnceAsync(default);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await _b.DeleteFolderAsync(work.Id);
        await Service(_b).SyncOnceAsync(default);
        await Service(_a).SyncOnceAsync(default);

        Assert.DoesNotContain(_a.Folders, f => f.Id == work.Id);
        Assert.Null(_a.GetChat("c1")!.FolderId);
    }

    [Fact]
    public async Task Folders_from_before_sync_lose_to_real_edits_from_another_PC()
    {
        // C filed c1 locally before sync existed (stamped with the epoch on load); A files it elsewhere with sync on.
        var c = await NewPcAsync(async db =>
        {
            await db.UpsertFolderAsync(new ChatFolder("local", "Local", 1, false));
            await db.SetChatFolderAsync("c1", "local");
            await db.SetChatFolderAsync("c2", "local");
        });
        Assert.Equal(DateTimeOffset.UnixEpoch, c.Layout.Assignments["c1"].UpdatedAt);
        var shared = await _a.CreateFolderAsync("Shared");
        await _a.MoveChatToFolderAsync("c1", shared.Id);
        await Service(_a).SyncOnceAsync(default);

        await Service(c).SyncOnceAsync(default);

        Assert.Equal(shared.Id, c.GetChat("c1")!.FolderId);
        Assert.Equal("local", c.GetChat("c2")!.FolderId);
        Assert.Contains(c.Folders, f => f.Id == "local");
    }

    [Fact]
    public async Task Assignments_for_chats_this_PC_has_not_loaded_are_kept_in_the_cache()
    {
        var work = await _a.CreateFolderAsync("Work");
        await _a.MoveChatToFolderAsync("c1", work.Id);
        var remote = _a.Layout.WithAssignment("only-on-a", work.Id, _clock.GetUtcNow());

        await _b.MergeLayoutAsync(remote);

        Assert.Equal(work.Id, (await DbOf(_b).LoadChatFoldersAsync())["only-on-a"]);
    }

    [Fact]
    public async Task A_layout_from_a_newer_version_is_read_but_never_overwritten()
    {
        _store.Seed("""{"version":2,"folders":[{"id":"n","name":"From newer","nameAt":"2026-11-27T08:00:00+00:00"}]}"""u8.ToArray());
        await _a.CreateFolderAsync("Mine");

        Assert.False(await Service(_a).SyncOnceAsync(default));

        Assert.Equal(0, _store.Uploads);
        Assert.Contains(_a.Folders, f => f.Name == "From newer");
    }

    [Fact]
    public async Task Local_edits_are_uploaded_after_the_debounce_while_running()
    {
        var service = new FolderSyncService(_a, _store, NullLogger<FolderSyncService>.Instance,
            new FolderSyncOptions { PullInterval = TimeSpan.FromHours(1), UploadDebounce = TimeSpan.FromMilliseconds(50) });
        _owned.Add(service);
        service.Start();
        await WaitUntilAsync(() => service.State == FolderSyncState.UpToDate);
        var before = _store.Uploads;

        await _a.CreateFolderAsync("One");
        await _a.CreateFolderAsync("Two");

        await WaitUntilAsync(() => _store.Uploads > before && service.State == FolderSyncState.UpToDate);
        var file = FolderLayout.Deserialize(_store.Content!)!;
        Assert.Contains(file.LiveFolders(), f => f.Name == "One");
        Assert.Contains(file.LiveFolders(), f => f.Name == "Two");
    }

    [Fact]
    public async Task Nothing_is_uploaded_unless_the_service_runs()
    {
        await _a.CreateFolderAsync("Private");
        await _a.MoveChatToFolderAsync("c1", ChatFolder.FavoritesId);
        await Task.Delay(50);
        Assert.Equal(0, _store.Uploads);
        Assert.Equal(0, _store.Downloads);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(25);
        }

        Assert.True(condition());
    }

    private readonly Dictionary<SyncEngine, CacheDatabase> _dbs = [];

    private CacheDatabase DbOf(SyncEngine engine) => _dbs[engine];

    private FolderSyncService Service(SyncEngine engine) =>
        new(engine, _store, NullLogger<FolderSyncService>.Instance, time: _clock);

    private async Task<SyncEngine> NewPcAsync(Func<CacheDatabase, Task>? seed = null)
    {
        var protector = new AesGcmCacheProtector(AesGcmCacheProtector.GenerateKey());
        var db = new CacheDatabase(null, protector);
        await db.InitializeAsync();
        await db.UpsertChatsAsync([
            new ChatSummary { Id = "c1", LastMessageAt = DateTimeOffset.UnixEpoch.AddMinutes(3) },
            new ChatSummary { Id = "c2", LastMessageAt = DateTimeOffset.UnixEpoch.AddMinutes(2) },
            new ChatSummary { Id = "c3", LastMessageAt = DateTimeOffset.UnixEpoch.AddMinutes(1) },
        ]);
        if (seed is not null)
        {
            await seed(db);
        }

        var stub = new StubHandler((_, _) => StubHandler.Json("{\"value\":[]}"));
        var auth = new GraphAuthHandler(new FakeTokens()) { InnerHandler = stub };
        var graph = new GraphClient(new HttpClient(auth) { BaseAddress = new Uri(GraphClient.BaseUrl) }, NullLogger<GraphClient>.Instance);
        var engine = new SyncEngine(graph, db, new SyncIdentity("me", "Me", "tid"), new SyncOptions(), NullLogger<SyncEngine>.Instance, _clock);
        await engine.LoadCacheAsync();
        _owned.Add(new AsyncDisposer(protector.Dispose));
        _owned.Add(db);
        _owned.Add(engine);
        _dbs[engine] = db;
        return engine;
    }

    private sealed class AsyncDisposer(Action dispose) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>An in-memory app folder with eTags, If-Match and create-only semantics like OneDrive's.</summary>
internal sealed class FakeLayoutStore : IFolderLayoutStore
{
    private readonly Lock _gate = new();
    private int _version;

    public byte[]? Content { get; private set; }

    public int Uploads { get; private set; }

    public int Downloads { get; private set; }

    public int Conflicts { get; private set; }

    public string? LastIfMatch { get; private set; }

    /// <summary>Simulates another PC writing between this PC's download and upload.</summary>
    public bool ConflictBeforeNextUpload { get; set; }

    public void Seed(byte[] content)
    {
        lock (_gate)
        {
            Content = content;
            _version++;
        }
    }

    public Task<(byte[] Content, string? ETag)?> DownloadAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            Downloads++;
            return Task.FromResult<(byte[], string?)?>(Content is null ? null : (Content, ETag));
        }
    }

    public Task<string?> UploadAsync(byte[] content, string? eTag, CancellationToken ct)
    {
        lock (_gate)
        {
            if (ConflictBeforeNextUpload)
            {
                ConflictBeforeNextUpload = false;
                _version++;
            }

            if (eTag is null ? Content is not null : eTag != ETag)
            {
                Conflicts++;
                throw new FolderLayoutConflictException();
            }

            LastIfMatch = eTag;
            Content = content;
            _version++;
            Uploads++;
            return Task.FromResult<string?>(ETag);
        }
    }

    private string ETag => "\"" + _version.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"";
}

internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>The OneDrive app-folder endpoints used by folder sync.</summary>
public sealed class AppFileGraphTests
{
    private static (GraphClient Client, StubHandler Stub) Create(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
    {
        var stub = new StubHandler(respond);
        var auth = new GraphAuthHandler(new FakeTokens()) { InnerHandler = stub };
        return (new GraphClient(new HttpClient(auth) { BaseAddress = new Uri(GraphClient.BaseUrl) }, NullLogger<GraphClient>.Instance), stub);
    }

    [Fact]
    public async Task Download_reads_metadata_then_the_pre_authenticated_url_without_the_token()
    {
        var (client, stub) = Create((req, _) => req.RequestUri!.Host == "dl.example.invalid"
            ? StubHandler.Json("{\"version\":1}")
            : StubHandler.Json("""{"id":"i","eTag":"\"e1\"","size":13,"@microsoft.graph.downloadUrl":"https://dl.example.invalid/f?tempauth=x"}"""));

        var file = await client.GetAppFileAsync("folders.json", default);

        Assert.NotNull(file);
        Assert.Equal("\"e1\"", file.Value.ETag);
        Assert.Equal("{\"version\":1}", Encoding.UTF8.GetString(file.Value.Content));
        Assert.Contains("/me/drive/special/approot:/folders.json", Uri.UnescapeDataString(stub.Requests[0].Uri.AbsolutePath), StringComparison.Ordinal);
        Assert.NotNull(stub.Requests[0].Auth);
        Assert.Null(stub.Requests[1].Auth);
    }

    [Fact]
    public async Task Missing_file_is_null()
    {
        var (client, _) = Create((_, _) => StubHandler.Json("""{"error":{"code":"itemNotFound"}}""", HttpStatusCode.NotFound));
        Assert.Null(await client.GetAppFileAsync("folders.json", default));
    }

    [Fact]
    public async Task Upload_uses_If_Match_or_create_only()
    {
        var ifMatch = new List<string?>();
        var (client, stub) = Create((req, _) =>
        {
            ifMatch.Add(req.Headers.TryGetValues("If-Match", out var v) ? v.Single() : null);
            return StubHandler.Json("""{"id":"i","eTag":"\"e2\""}""");
        });

        Assert.Equal("\"e2\"", await client.PutAppFileAsync("folders.json", "{}"u8.ToArray(), "\"e1\"", default));
        await client.PutAppFileAsync("folders.json", "{}"u8.ToArray(), null, default);

        Assert.Equal(["\"e1\"", null], ifMatch);
        Assert.Equal(HttpMethod.Put, stub.Requests[0].Method);
        Assert.EndsWith(":/content", Uri.UnescapeDataString(stub.Requests[0].Uri.AbsolutePath), StringComparison.Ordinal);
        Assert.Contains("conflictBehavior=fail", Uri.UnescapeDataString(stub.Requests[1].Uri.Query), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Precondition_failure_becomes_a_conflict()
    {
        var (client, _) = Create((_, _) => StubHandler.Json("""{"error":{"code":"resourceModified"}}""", HttpStatusCode.PreconditionFailed));
        await Assert.ThrowsAsync<FolderLayoutConflictException>(() => new OneDriveFolderLayoutStore(client).UploadAsync([1], "\"e\"", default));
    }
}
