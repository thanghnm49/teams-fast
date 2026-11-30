using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Graph.Http;
using TeamsFast.Storage;
using TeamsFast.Sync;

namespace TeamsFast.Tests;

public sealed class StorageTests : IAsyncLifetime
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("teamsfast-test");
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

    private static ChatMessageItem Msg(string id, int minute, string body = "hello", int modifiedMinute = -1) => new()
    {
        Id = id,
        ChatId = "c1",
        CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(minute),
        LastModifiedAt = DateTimeOffset.UnixEpoch.AddMinutes(modifiedMinute < 0 ? minute : modifiedMinute),
        BodyContent = body,
    };

    [Fact]
    public async Task Messages_round_trip_and_are_encrypted_at_rest()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1", LastMessagePreview = "SECRET-PREVIEW-Đặc-biệt" }]);
        await _db.UpsertMessagesAsync([Msg("m1", 1, "SECRET-BODY-Tiếng-Việt"), Msg("m2", 2)]);
        var loaded = await _db.LoadMessagesAsync("c1", 10);
        Assert.Equal(["m1", "m2"], loaded.Select(m => m.Id));
        Assert.Equal("SECRET-BODY-Tiếng-Việt", loaded[0].BodyContent);

        await _db.DisposeAsync();
        var raw = await File.ReadAllBytesAsync(DbPath);
        var walPath = DbPath + "-wal";
        if (File.Exists(walPath))
        {
            raw = [.. raw, .. await File.ReadAllBytesAsync(walPath)];
        }

        var text = Encoding.UTF8.GetString(raw);
        Assert.DoesNotContain("SECRET-BODY", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET-PREVIEW", text, StringComparison.Ordinal);
        _db = new CacheDatabase(DbPath, _protector);
    }

    [Fact]
    public async Task Upsert_deduplicates_and_ignores_stale_versions()
    {
        await _db.UpsertMessagesAsync([Msg("m1", 1, "v2", modifiedMinute: 5)]);
        await _db.UpsertMessagesAsync([Msg("m1", 1, "v1-stale", modifiedMinute: 3)]);
        await _db.UpsertMessagesAsync([Msg("m1", 1, "v3", modifiedMinute: 6)]);
        var loaded = await _db.LoadMessagesAsync("c1", 10);
        Assert.Equal("v3", Assert.Single(loaded).BodyContent);
    }

    [Fact]
    public async Task Paging_before_and_pruning()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1" }]);
        await _db.UpsertMessagesAsync(Enumerable.Range(0, 30).Select(i => Msg($"m{i}", i)));
        var older = await _db.LoadMessagesAsync("c1", 5, DateTimeOffset.UnixEpoch.AddMinutes(10));
        Assert.Equal(["m5", "m6", "m7", "m8", "m9"], older.Select(m => m.Id));
        var removed = await _db.PruneAsync("c1", 10);
        Assert.Equal(20, removed);
        Assert.Equal(10, await _db.CountMessagesAsync("c1"));
        Assert.True((await _db.GetSyncStateAsync("c1")).HasMoreHistory);
    }

    [Fact]
    public async Task Wrong_key_yields_cache_miss_not_crash()
    {
        await _db.UpsertMessagesAsync([Msg("m1", 1)]);
        using var other = new AesGcmCacheProtector(AesGcmCacheProtector.GenerateKey());
        await using var db2 = new CacheDatabase(DbPath, other);
        Assert.Empty(await db2.LoadMessagesAsync("c1", 10));
    }

    [Fact]
    public void Tampering_is_detected()
    {
        var data = _protector.Protect("hello"u8);
        data[^1] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() => _protector.Unprotect(data));
    }

    [Fact]
    public async Task In_memory_mode_works_when_offline_cache_disabled()
    {
        await using var mem = new CacheDatabase(null, _protector);
        await mem.InitializeAsync();
        await mem.SetValueAsync("k", "v");
        Assert.Equal("v", await mem.GetValueAsync("k"));
    }
}

public sealed class SyncEngineTests : IAsyncLifetime
{
    private readonly AesGcmCacheProtector _protector = new(AesGcmCacheProtector.GenerateKey());
    private CacheDatabase _db = null!;

    public async Task InitializeAsync()
    {
        _db = new CacheDatabase(null, _protector);
        await _db.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        _protector.Dispose();
    }

    private SyncEngine CreateEngine(Func<HttpRequestMessage, int, HttpResponseMessage> respond, out StubHandler stub)
    {
        stub = new StubHandler(respond);
        var retry = new GraphRetryHandler(new RetryPolicy { MaxAttempts = 1 }, NullLogger.Instance) { InnerHandler = stub };
        var auth = new GraphAuthHandler(new FakeTokens()) { InnerHandler = retry };
        var graph = new GraphClient(new HttpClient(auth) { BaseAddress = new Uri(GraphClient.BaseUrl) }, NullLogger<GraphClient>.Instance);
        return new SyncEngine(graph, _db, new SyncIdentity("me", "Me", "tid"), new SyncOptions(), NullLogger<SyncEngine>.Instance);
    }

    private static string MsgJson(string id, string created, string modified, string body, string from = "u2") =>
        "{\"id\":\"" + id + "\",\"messageType\":\"message\",\"createdDateTime\":\"" + created + "\",\"lastModifiedDateTime\":\"" + modified
        + "\",\"body\":{\"contentType\":\"html\",\"content\":\"" + body + "\"},\"from\":{\"user\":{\"id\":\"" + from + "\",\"displayName\":\"X\"}}}";

    [Fact]
    public async Task Initial_then_incremental_sync_merges_and_deduplicates()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1" }]);
        var engine = CreateEngine((req, n) =>
        {
            var q = Uri.UnescapeDataString(req.RequestUri!.Query);
            if (n == 1)
            {
                Assert.Contains("orderby=createdDateTime desc", q, StringComparison.Ordinal);
                return StubHandler.Json($$"""{"value":[{{MsgJson("m2", "2025-01-01T00:02:00Z", "2025-01-01T00:02:00Z", "two")}},{{MsgJson("m1", "2025-01-01T00:01:00Z", "2025-01-01T00:01:00Z", "one")}}]}""");
            }

            Assert.Contains("lastModifiedDateTime gt 2025-01-01T00:01:58.000Z", q, StringComparison.Ordinal);
            return StubHandler.Json($$"""{"value":[{{MsgJson("m3", "2025-01-01T00:03:00Z", "2025-01-01T00:03:00Z", "three")}},{{MsgJson("m2", "2025-01-01T00:02:00Z", "2025-01-01T00:04:00Z", "two-edited")}}]}""");
        }, out _);
        var updates = new List<MessagesUpdate>();
        engine.MessagesUpdated += (_, u) => updates.Add(u);

        await engine.SyncChatMessagesAsync("c1", CancellationToken.None);
        await engine.SyncChatMessagesAsync("c1", CancellationToken.None);

        var all = await _db.LoadMessagesAsync("c1", 50);
        Assert.Equal(["m1", "m2", "m3"], all.Select(m => m.Id));
        Assert.Equal("two-edited", all[1].BodyContent);
        Assert.Equal(2, updates.Count);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task Optimistic_send_is_replaced_by_server_message()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1" }]);
        var engine = CreateEngine((_, _) =>
            StubHandler.Json(MsgJson("srv1", "2025-01-01T00:00:00Z", "2025-01-01T00:00:00Z", "<p>hi</p>", from: "me"), HttpStatusCode.Created), out _);
        var done = new TaskCompletionSource<MessagesUpdate>();
        engine.MessagesUpdated += (_, u) =>
        {
            if (u.RemovedIds.Count > 0)
            {
                done.TrySetResult(u);
            }
        };

        var local = await engine.SendAsync("c1", "hi", null, null);
        Assert.Equal(MessageState.Pending, local.State);
        var update = await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(local.Id, Assert.Single(update.RemovedIds));
        Assert.Equal("srv1", Assert.Single(update.Upserted).Id);
        var stored = await _db.LoadMessagesAsync("c1", 10);
        Assert.Equal("srv1", Assert.Single(stored).Id);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task Failed_send_is_kept_and_later_reconciled()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1" }]);
        var call = 0;
        var engine = CreateEngine((_, _) =>
        {
            call++;
            return call == 1
                ? new HttpResponseMessage(HttpStatusCode.GatewayTimeout)
                : StubHandler.Json($$"""{"value":[{{MsgJson("srv9", DateTimeOffset.UtcNow.ToString("o"), DateTimeOffset.UtcNow.ToString("o"), "<p>hello</p>", from: "me")}}]}""");
        }, out _);
        var failed = new TaskCompletionSource<ChatMessageItem>();
        engine.MessagesUpdated += (_, u) =>
        {
            if (u.Upserted.FirstOrDefault(m => m.State == MessageState.Failed) is { } f)
            {
                failed.TrySetResult(f);
            }
        };

        await engine.SendAsync("c1", "hello", null, null);
        var f = await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(f.ErrorMessage);

        // Server actually delivered it (e.g. response lost): incremental sync reconciles the local copy.
        await engine.SyncChatMessagesAsync("c1", CancellationToken.None);
        var stored = await _db.LoadMessagesAsync("c1", 10);
        Assert.Equal("srv9", Assert.Single(stored).Id);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task Chat_list_sync_reports_new_incoming_activity()
    {
        var activities = new List<ChatActivity>();
        var engine2 = CreateEngine((_, _) => StubHandler.Json("""
            {"value":[{"id":"c1","chatType":"oneOnOne","viewpoint":{"lastMessageReadDateTime":"2025-01-01T00:00:00Z"},
              "lastMessagePreview":{"id":"b","createdDateTime":"2025-01-01T01:00:00Z","body":{"contentType":"text","content":"ping b"},"from":{"user":{"id":"u2","displayName":"Lan"}}},
              "members":[{"userId":"me","displayName":"Me"},{"userId":"u2","displayName":"Lan"}]}]}
            """), out _);
        engine2.IncomingActivity += (_, a) => activities.Add(a);
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1", Kind = ChatKind.OneOnOne, LastMessageId = "a", LastMessageAt = DateTimeOffset.Parse("2025-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture) }]);
        await engine2.LoadCacheAsync();
        await engine2.SyncChatListAsync(CancellationToken.None);
        await engine2.DisposeAsync();

        var a = Assert.Single(activities, x => x.Preview == "ping b");
        Assert.Equal("Lan", a.SenderName);
    }

    [Fact]
    public async Task Chat_list_sync_reports_a_brand_new_chat_after_the_initial_list()
    {
        var activities = new List<ChatActivity>();
        var fresh = DateTimeOffset.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
        var call = 0;
        var engine = CreateEngine((_, _) =>
        {
            call++;
            var c1 = """{"id":"c1","chatType":"oneOnOne","members":[{"userId":"me","displayName":"Me"},{"userId":"u2","displayName":"Lan"}]}""";
            var c2 = """
                {"id":"c2","chatType":"oneOnOne",
                  "lastMessagePreview":{"id":"m1","createdDateTime":"FRESH","body":{"contentType":"text","content":"hi there"},"from":{"user":{"id":"u3","displayName":"Minh"}}},
                  "members":[{"userId":"me","displayName":"Me"},{"userId":"u3","displayName":"Minh"}]}
                """.Replace("FRESH", fresh, StringComparison.Ordinal);
            return StubHandler.Json(call == 1 ? "{\"value\":[" + c1 + "]}" : "{\"value\":[" + c1 + "," + c2 + "]}");
        }, out _);
        engine.IncomingActivity += (_, a) => activities.Add(a);

        await engine.LoadCacheAsync();
        await engine.SyncChatListAsync(CancellationToken.None);
        Assert.Empty(activities);

        await engine.SyncChatListAsync(CancellationToken.None);
        await engine.DisposeAsync();

        var a = Assert.Single(activities);
        Assert.Equal("Minh", a.SenderName);
        Assert.Equal("hi there", a.Preview);
    }
}
