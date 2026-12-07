using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Graph.Http;
using TeamsFast.Storage;
using TeamsFast.Sync;

namespace TeamsFast.Tests;

public class MessageContentEqualityTests
{
    private static ChatMessageItem Msg(IReadOnlyList<MessageReaction>? reactions = null, string body = "hi", MessageState state = MessageState.Sent) => new()
    {
        Id = "m1",
        ChatId = "c1",
        CreatedAt = DateTimeOffset.UnixEpoch,
        LastModifiedAt = DateTimeOffset.UnixEpoch,
        BodyContent = body,
        State = state,
        Reactions = reactions ?? [],
    };

    [Fact]
    public void Equal_content_in_different_list_instances_is_equal()
    {
        var a = Msg([new MessageReaction("👍", "u1", "A", DateTimeOffset.UnixEpoch)]);
        var b = Msg([new MessageReaction("👍", "u1", "A", DateTimeOffset.UnixEpoch)]);
        Assert.False(a.Equals(b)); // record equality compares the lists by reference
        Assert.True(a.ContentEquals(b));
    }

    [Fact]
    public void A_changed_reaction_body_or_state_is_a_change()
    {
        var a = Msg([new MessageReaction("👍", "u1", "A", DateTimeOffset.UnixEpoch)]);
        Assert.False(a.ContentEquals(Msg([new MessageReaction("❤️", "u1", "A", DateTimeOffset.UnixEpoch)])));
        Assert.False(a.ContentEquals(Msg([])));
        Assert.False(Msg().ContentEquals(Msg(body: "edited")));
        Assert.False(Msg().ContentEquals(Msg(state: MessageState.Failed)));
        Assert.False(Msg().ContentEquals(null));
    }
}

public sealed class PollNoOpTests : IAsyncLifetime
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("teamsfast-h3");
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

    private static SyncEngine CreateEngine(CacheDatabase db, Func<HttpRequestMessage, int, HttpResponseMessage> respond, SyncOptions? options = null, TimeProvider? time = null)
    {
        var stub = new StubHandler(respond);
        var retry = new GraphRetryHandler(new RetryPolicy { MaxAttempts = 1 }, NullLogger.Instance) { InnerHandler = stub };
        var auth = new GraphAuthHandler(new FakeTokens()) { InnerHandler = retry };
        var graph = new GraphClient(new HttpClient(auth) { BaseAddress = new Uri(GraphClient.BaseUrl) }, NullLogger<GraphClient>.Instance);
        return new SyncEngine(graph, db, new SyncIdentity("me", "Me", "tid"), options ?? new SyncOptions(), NullLogger<SyncEngine>.Instance, time);
    }

    private static string MsgJson(string id, int minute, string reactions = "[]") =>
        "{\"id\":\"" + id + "\",\"messageType\":\"message\",\"createdDateTime\":\"" + Stamp(minute) + "\",\"lastModifiedDateTime\":\"" + Stamp(minute)
        + "\",\"body\":{\"contentType\":\"html\",\"content\":\"<p>hi " + id + "</p>\"},\"from\":{\"user\":{\"id\":\"u2\",\"displayName\":\"X\"}},\"reactions\":" + reactions + "}";

    private static string Stamp(int minute) => DateTimeOffset.Parse("2025-01-01T00:00:00Z", CultureInfo.InvariantCulture).AddMinutes(minute).ToString("o", CultureInfo.InvariantCulture);

    private const string Like = "[{\"reactionType\":\"like\",\"createdDateTime\":\"2025-01-01T00:10:00Z\",\"user\":{\"user\":{\"id\":\"u3\",\"displayName\":\"Z\"}}}]";

    private byte[] RawPayload(string id)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload FROM messages WHERE chat_id = 'c1' AND id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return (byte[])cmd.ExecuteScalar()!;
    }

    [Fact]
    public async Task An_unchanged_poll_raises_no_event_and_writes_nothing_but_a_changed_reaction_does()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1" }]);
        var phase = 1;
        var engine = CreateEngine(_db, (_, _) => phase switch
        {
            1 => StubHandler.Json("{\"value\":[" + MsgJson("m2", 2) + "," + MsgJson("m1", 1) + "]}"),
            2 => StubHandler.Json("{\"value\":[" + MsgJson("m2", 2) + "]}"), // the cursor overlap hands the newest message back
            _ => StubHandler.Json("{\"value\":[" + MsgJson("m2", 2, Like) + "]}"), // same modified time, a reaction was added
        });
        var updates = new List<MessagesUpdate>();
        engine.MessagesUpdated += (_, u) => updates.Add(u);

        await engine.SyncChatMessagesAsync("c1", CancellationToken.None);
        Assert.Single(updates);
        var before = RawPayload("m2");
        var stateBefore = await _db.GetSyncStateAsync("c1");

        phase = 2;
        await engine.SyncChatMessagesAsync("c1", CancellationToken.None);
        Assert.Single(updates);
        Assert.Equal(before, RawPayload("m2")); // AES-GCM uses a fresh nonce per write: identical bytes mean the row was not rewritten
        Assert.Equal(stateBefore, await _db.GetSyncStateAsync("c1"));

        phase = 3;
        await engine.SyncChatMessagesAsync("c1", CancellationToken.None);
        Assert.Equal(2, updates.Count);
        var changed = Assert.Single(updates[1].Upserted);
        Assert.Equal("m2", changed.Id);
        Assert.Single(changed.Reactions);
        Assert.NotEqual(before, RawPayload("m2"));
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task A_hidden_window_stops_polling_the_open_chat_but_not_the_chat_list_and_showing_it_polls_at_once()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1" }]);
        var listCalls = 0;
        var messageCalls = 0;
        var options = new SyncOptions
        {
            ChatListIntervalForeground = TimeSpan.FromMilliseconds(100),
            ChatListIntervalBackground = TimeSpan.FromMilliseconds(100),
            ActiveChatIntervalForeground = TimeSpan.FromMilliseconds(100),
            ActiveChatIntervalBackground = TimeSpan.FromMilliseconds(100),
        };
        var engine = CreateEngine(_db, (req, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref messageCalls);
                return StubHandler.Json("{\"value\":[" + MsgJson("m1", 1) + "]}");
            }

            Interlocked.Increment(ref listCalls);
            return StubHandler.Json("""{"value":[]}""");
        }, options);
        await engine.StartAsync();
        await engine.SetActiveChatAsync("c1");
        await WaitUntilAsync(() => Volatile.Read(ref messageCalls) >= 3);

        engine.IsWindowVisible = false;
        await Task.Delay(400); // let a poll that was already running finish
        var messagesWhileHidden = Volatile.Read(ref messageCalls);
        var listWhileHidden = Volatile.Read(ref listCalls);
        await Task.Delay(700);
        Assert.Equal(messagesWhileHidden, Volatile.Read(ref messageCalls));
        Assert.True(Volatile.Read(ref listCalls) > listWhileHidden, "the chat list keeps polling while hidden");

        engine.IsWindowVisible = true;
        await WaitUntilAsync(() => Volatile.Read(ref messageCalls) > messagesWhileHidden);
        await engine.DisposeAsync();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(20);
        }
    }

    [Fact]
    public void The_open_chat_is_due_only_while_the_window_is_visible()
    {
        var clock = new ManualClock(DateTimeOffset.Parse("2025-01-01T00:00:00Z", CultureInfo.InvariantCulture));
        var next = clock.GetUtcNow().AddSeconds(5);

        Assert.False(SyncEngine.ActiveChatDue("c1", windowVisible: true, clock.GetUtcNow(), next));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.True(SyncEngine.ActiveChatDue("c1", windowVisible: true, clock.GetUtcNow(), next));
        Assert.False(SyncEngine.ActiveChatDue("c1", windowVisible: false, clock.GetUtcNow(), next));
        Assert.False(SyncEngine.ActiveChatDue(null, windowVisible: true, clock.GetUtcNow(), next));
    }

    [Fact]
    public void The_loop_sleeps_until_the_chat_list_while_the_window_is_hidden()
    {
        var list = DateTimeOffset.Parse("2025-01-01T00:01:00Z", CultureInfo.InvariantCulture);
        var active = list.AddSeconds(-55);

        Assert.Equal(active, SyncEngine.NextWake("c1", windowVisible: true, list, active));
        Assert.Equal(list, SyncEngine.NextWake("c1", windowVisible: false, list, active));
        Assert.Equal(list, SyncEngine.NextWake(null, windowVisible: true, list, active));
    }

    [Fact]
    public async Task Cache_calls_do_not_complete_on_the_calling_synchronization_context()
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        try
        {
            var pending = _db.SetValueAsync("k", "v");
            Assert.False(pending.IsCompleted); // the work was handed to the thread pool instead of running inline on the caller
            await pending;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.Equal("v", await _db.GetValueAsync("k"));
    }

    [Fact]
    public async Task Get_messages_returns_only_the_requested_cached_ids()
    {
        await _db.UpsertMessagesAsync(Enumerable.Range(1, 5).Select(i => new ChatMessageItem
        {
            Id = "m" + i,
            ChatId = "c1",
            CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(i),
            LastModifiedAt = DateTimeOffset.UnixEpoch.AddMinutes(i),
        }));

        var found = await _db.GetMessagesAsync("c1", ["m2", "m4", "missing"]);

        Assert.Equal(["m2", "m4"], found.Keys.Order());
        Assert.Empty(await _db.GetMessagesAsync("c1", []));
    }
}

public sealed class ThreadPagingTests : IAsyncLifetime
{
    private readonly AesGcmCacheProtector _protector = new(AesGcmCacheProtector.GenerateKey());
    private CacheDatabase _db = null!;
    private ChannelService _service = null!;

    public async Task InitializeAsync()
    {
        _db = new CacheDatabase(null, _protector);
        await _db.InitializeAsync();
        var http = GraphClient.CreateHttpClient(new FakeTokens(), NullLogger.Instance, null, new StubHandler((_, _) => StubHandler.Json("""{"value":[]}""")));
        _service = new ChannelService(new GraphClient(http, NullLogger<GraphClient>.Instance), _db, new SyncIdentity("me", "Me", "tid"),
            new ChannelSyncOptions(), NullLogger<ChannelService>.Instance);
    }

    public async Task DisposeAsync()
    {
        await _service.DisposeAsync();
        await _db.DisposeAsync();
        _protector.Dispose();
    }

    private async Task SeedRepliesAsync(int count)
    {
        var key = ConversationKey.Thread("t", "c", "p1");
        await _db.UpsertMessagesAsync(Enumerable.Range(1, count).Select(i => new ChatMessageItem
        {
            Id = "r" + i,
            ChatId = key,
            ReplyToId = "p1",
            CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(i),
            LastModifiedAt = DateTimeOffset.UnixEpoch.AddMinutes(i),
        }));
    }

    [Fact]
    public async Task A_thread_opens_with_its_newest_sixty_replies_and_pages_older_ones()
    {
        await SeedRepliesAsync(130);

        var (first, hasMore) = await _service.LoadCachedThreadAsync("t", "c", "p1");
        Assert.Equal(ChannelService.ThreadPageSize, first.Count);
        Assert.True(hasMore);
        Assert.Equal("r71", first[0].Id);
        Assert.Equal("r130", first[^1].Id);

        var (second, more2) = await _service.LoadOlderRepliesAsync("t", "c", "p1", first[0].CreatedAt);
        Assert.Equal(ChannelService.ThreadPageSize, second.Count);
        Assert.True(more2);
        Assert.Equal("r11", second[0].Id);
        Assert.Equal("r70", second[^1].Id);

        var (third, more3) = await _service.LoadOlderRepliesAsync("t", "c", "p1", second[0].CreatedAt);
        Assert.Equal(10, third.Count);
        Assert.False(more3);
        Assert.Equal("r1", third[0].Id);
    }

    [Fact]
    public async Task A_short_thread_loads_whole_without_more_history()
    {
        await SeedRepliesAsync(ChannelService.ThreadPageSize);

        var (replies, hasMore) = await _service.LoadCachedThreadAsync("t", "c", "p1");

        Assert.Equal(ChannelService.ThreadPageSize, replies.Count);
        Assert.False(hasMore);
    }
}
