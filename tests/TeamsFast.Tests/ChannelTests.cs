using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsFast.Core.Configuration;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Graph.Dto;
using TeamsFast.Storage;
using TeamsFast.Sync;

namespace TeamsFast.Tests;

public class ConversationKeyTests
{
    [Fact]
    public void Channel_and_thread_keys_round_trip()
    {
        var posts = ConversationKey.ChannelPosts("team-1", "19:abc@thread.tacv2");
        Assert.True(ConversationKey.TryParse(posts, out var t, out var c, out var r));
        Assert.Equal(("team-1", "19:abc@thread.tacv2", (string?)null), (t, c, r));

        var thread = ConversationKey.Thread("team-1", "19:abc@thread.tacv2", "1700000000000");
        Assert.True(ConversationKey.TryParse(thread, out t, out c, out r));
        Assert.Equal(("team-1", "19:abc@thread.tacv2", "1700000000000"), (t, c, r));
        Assert.True(ConversationKey.IsChannelOrThread(thread));
    }

    [Theory]
    [InlineData("19:chat@unq.gbl.spaces")]
    [InlineData("channel|only-team")]
    [InlineData("thread|a|b")]
    [InlineData("thread|a||c")]
    public void Chat_ids_and_malformed_keys_are_not_channel_keys(string key)
    {
        Assert.False(ConversationKey.TryParse(key, out _, out _, out _));
    }

    [Fact]
    public void Teams_access_requires_read_scopes_only()
    {
        var baseConfig = new AppConfig { ClientId = Guid.NewGuid().ToString(), TenantId = "contoso.onmicrosoft.com" };
        Assert.False(baseConfig.HasTeamsAccess);
        Assert.Equal(AppConfig.TeamsReadScopes, baseConfig.MissingTeamsScopes);

        var withTeams = baseConfig with { Scopes = [.. AppConfig.DefaultScopes, "team.readbasic.all", "Channel.ReadBasic.All", "ChannelMessage.Read.All"] };
        Assert.True(withTeams.HasTeamsAccess);
    }
}

public class ChannelGraphTests
{
    private static (GraphClient Client, StubHandler Stub) Create(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
    {
        var stub = new StubHandler(respond);
        var http = GraphClient.CreateHttpClient(new FakeTokens(), NullLogger.Instance, null, stub);
        return (new GraphClient(http, NullLogger<GraphClient>.Instance), stub);
    }

    [Fact]
    public async Task Channel_messages_use_top_and_expand_only()
    {
        var (client, stub) = Create((_, _) => StubHandler.Json("""{"value":[]}"""));
        await client.GetChannelMessagesAsync("t1", "19:c@thread.tacv2", 80, expandReplies: true, CancellationToken.None);
        var uri = stub.Requests.Single().Uri;
        Assert.Equal("/v1.0/teams/t1/channels/19%3Ac%40thread.tacv2/messages", uri.AbsolutePath);
        Assert.Contains("$top=50", uri.Query, StringComparison.Ordinal);
        Assert.Contains("$expand=replies", uri.Query, StringComparison.Ordinal);
        Assert.DoesNotContain("$filter", uri.Query, StringComparison.Ordinal);
        Assert.DoesNotContain("$orderby", uri.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reply_operations_target_the_replies_segment()
    {
        var (client, stub) = Create((req, _) => req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/replies", StringComparison.Ordinal)
            ? StubHandler.Json("""{"id":"r9","replyToId":"p1","messageType":"message","createdDateTime":"2026-01-01T00:00:00Z","body":{"contentType":"html","content":"<p>x</p>"}}""", HttpStatusCode.Created)
            : new HttpResponseMessage(HttpStatusCode.NoContent));
        var message = new Core.Html.OutgoingMessage("<p>x</p>", []);

        await client.SendChannelReplyAsync("t1", "c1", "p1", message, CancellationToken.None);
        await client.UpdateChannelMessageAsync("t1", "c1", "r9", "p1", message, CancellationToken.None);
        await client.SoftDeleteChannelMessageAsync("t1", "c1", "r9", "p1", CancellationToken.None);
        await client.SetChannelReactionAsync("t1", "c1", "p1", null, "👍", set: false, CancellationToken.None);

        Assert.Equal(
            [
                "POST /v1.0/teams/t1/channels/c1/messages/p1/replies",
                "PATCH /v1.0/teams/t1/channels/c1/messages/p1/replies/r9",
                "POST /v1.0/teams/t1/channels/c1/messages/p1/replies/r9/softDelete",
                "POST /v1.0/teams/t1/channels/c1/messages/p1/unsetReaction",
            ],
            stub.Requests.Select(r => r.Method + " " + r.Uri.AbsolutePath));
    }

    [Fact]
    public async Task Post_subject_is_sent_only_when_present()
    {
        var (client, stub) = Create((_, _) => StubHandler.Json("""{"id":"p1","messageType":"message"}""", HttpStatusCode.Created));
        var message = new Core.Html.OutgoingMessage("<p>x</p>", []);
        await client.SendChannelMessageAsync("t1", "c1", message, "  Release  ", CancellationToken.None);
        await client.SendChannelMessageAsync("t1", "c1", message, null, CancellationToken.None);
        Assert.Contains("\"subject\":\"Release\"", stub.Requests[0].Body, StringComparison.Ordinal);
        Assert.DoesNotContain("subject", stub.Requests[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Joined_teams_follow_next_links()
    {
        var (client, stub) = Create((_, n) => n == 1
            ? StubHandler.Json("""{"value":[{"id":"a","displayName":"A"}],"@odata.nextLink":"https://graph.microsoft.com/v1.0/me/joinedTeams?$skiptoken=x"}""")
            : StubHandler.Json("""{"value":[{"id":"b","displayName":"B","isArchived":true}]}"""));
        var teams = await client.ListJoinedTeamsAsync(CancellationToken.None);
        Assert.Equal(["a", "b"], teams.Select(t => t.Id));
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public void Mapper_computes_reply_summary_from_expanded_replies()
    {
        var post = new GraphChatMessage
        {
            Id = "p1",
            MessageType = "message",
            Subject = " Weekly sync ",
            CreatedDateTime = DateTimeOffset.UnixEpoch,
            Replies =
            [
                new GraphChatMessage { Id = "r1", ReplyToId = "p1", MessageType = "message", CreatedDateTime = DateTimeOffset.UnixEpoch.AddMinutes(5) },
                new GraphChatMessage { Id = "r2", ReplyToId = "p1", MessageType = "message", CreatedDateTime = DateTimeOffset.UnixEpoch.AddMinutes(9), DeletedDateTime = DateTimeOffset.UnixEpoch.AddMinutes(10) },
                new GraphChatMessage { Id = "r3", ReplyToId = "p1", MessageType = "systemEventMessage", CreatedDateTime = DateTimeOffset.UnixEpoch.AddMinutes(12) },
            ],
            RepliesNextLink = "https://graph.microsoft.com/v1.0/next",
        };

        var (mapped, replies) = GraphMapper.ToChannelPost(post, "t1", "c1");

        Assert.Equal(ConversationKey.ChannelPosts("t1", "c1"), mapped.ChatId);
        Assert.Equal("Weekly sync", mapped.Subject);
        Assert.Equal(1, mapped.ReplyCount);
        Assert.True(mapped.HasMoreReplies);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(5), mapped.LastReplyAt);
        Assert.All(replies, r => Assert.Equal(ConversationKey.Thread("t1", "c1", "p1"), r.ChatId));
    }

    [Fact]
    public void Channels_sort_general_first_then_by_name()
    {
        var sorted = ChannelService.SortChannels(
        [
            new ChannelInfo("3", "t", "Zeta", null, ChannelMembership.Standard, null),
            new ChannelInfo("1", "t", "alpha", null, ChannelMembership.Private, null),
            new ChannelInfo("2", "t", "General", null, ChannelMembership.Standard, null),
        ]);
        Assert.Equal(["General", "alpha", "Zeta"], sorted.Select(c => c.DisplayName));
    }
}

public sealed class ChannelServiceTests : IAsyncLifetime
{
    private const string Me = "me-id";
    private readonly AesGcmCacheProtector _protector = new(AesGcmCacheProtector.GenerateKey());
    private readonly List<MessagesUpdate> _updates = [];
    private readonly List<ChannelActivity> _activity = [];
    private CacheDatabase _db = null!;
    private Func<HttpRequestMessage, int, HttpResponseMessage> _respond = (_, _) => StubHandler.Json("""{"value":[]}""");
    private StubHandler _stub = null!;
    private ChannelService _service = null!;

    public async Task InitializeAsync()
    {
        _db = new CacheDatabase(null, _protector);
        await _db.InitializeAsync();
        _stub = new StubHandler((r, n) => _respond(r, n));
        var http = GraphClient.CreateHttpClient(new FakeTokens(), NullLogger.Instance, null, _stub);
        _service = new ChannelService(new GraphClient(http, NullLogger<GraphClient>.Instance), _db, new SyncIdentity(Me, "Me", "tenant"),
            new ChannelSyncOptions(), NullLogger<ChannelService>.Instance);
        _service.MessagesUpdated += (_, u) => { lock (_updates) { _updates.Add(u); } };
        _service.Activity += (_, a) => { lock (_activity) { _activity.Add(a); } };
    }

    public async Task DisposeAsync()
    {
        await _service.DisposeAsync();
        await _db.DisposeAsync();
        _protector.Dispose();
    }

    private static string Message(string id, string? replyTo, int minute, string from, string mentionsJson = "[]", string extra = "") =>
        "{\"id\":\"" + id + "\",\"replyToId\":" + (replyTo is null ? "null" : "\"" + replyTo + "\"") +
        ",\"messageType\":\"message\",\"createdDateTime\":\"" + DateTimeOffset.UnixEpoch.AddMinutes(minute).ToString("o") +
        "\",\"lastModifiedDateTime\":\"" + DateTimeOffset.UnixEpoch.AddMinutes(minute).ToString("o") +
        "\",\"from\":{\"user\":{\"id\":\"" + from + "\",\"displayName\":\"" + from + "\"}},\"body\":{\"contentType\":\"html\",\"content\":\"<p>hi " + id +
        "</p>\"},\"mentions\":" + mentionsJson + extra + "}";

    private static HttpResponseMessage Page(params string[] posts) =>
        StubHandler.Json("{\"value\":[" + string.Join(',', posts) + "],\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/teams/t/channels/c/messages?$skiptoken=2\"}");

    [Fact]
    public async Task Poll_stores_posts_and_replies_and_only_reports_changes()
    {
        var page = Page(Message("p1", null, 1, "alice", extra: ",\"replies\":[" + Message("r1", "p1", 2, "bob") + "]"));
        _respond = (_, _) => page;

        await _service.PollOnceAsync("t", "c", CancellationToken.None);
        Assert.Contains(_updates, u => u.ChatId == ConversationKey.ChannelPosts("t", "c") && u.Upserted.Single().ReplyCount == 1);
        Assert.Contains(_updates, u => u.ChatId == ConversationKey.Thread("t", "c", "p1") && u.Upserted.Single().Id == "r1");
        Assert.True(await _service.HasMoreHistoryAsync("t", "c"));
        Assert.Single((await _service.LoadCachedThreadAsync("t", "c", "p1")).Replies);

        _updates.Clear();
        page = Page(Message("p1", null, 1, "alice", extra: ",\"replies\":[" + Message("r1", "p1", 2, "bob") + "]"));
        await _service.PollOnceAsync("t", "c", CancellationToken.None);
        Assert.Empty(_updates);
        Assert.Empty(_activity); // first poll is a baseline; nothing new afterwards
    }

    [Fact]
    public async Task New_reply_to_my_post_or_mention_raises_activity()
    {
        _respond = (_, _) => Page(Message("p1", null, 1, Me, extra: ",\"replies\":[]"));
        await _service.PollOnceAsync("t", "c", CancellationToken.None);

        var mention = "[{\"id\":0,\"mentionText\":\"Me\",\"mentioned\":{\"user\":{\"id\":\"" + Me + "\"}}}]";
        _respond = (_, _) => Page(
            Message("p2", null, 5, "carol", mention, ",\"replies\":[]"),
            Message("p1", null, 1, Me, extra: ",\"replies\":[" + Message("r1", "p1", 3, "bob") + "," + Message("r2", "p1", 4, Me) + "]"));
        await _service.PollOnceAsync("t", "c", CancellationToken.None);

        Assert.Equal(["p2", "r1"], _activity.Select(a => a.ConversationKey.EndsWith("p1", StringComparison.Ordinal) ? "r1" : "p2").Order());
        Assert.DoesNotContain(_activity, a => a.SenderName == Me);
    }

    [Fact]
    public async Task Sending_a_reply_replaces_the_local_copy_and_bumps_the_post_summary()
    {
        _respond = (_, _) => Page(Message("p1", null, 1, "alice", extra: ",\"replies\":[]"));
        await _service.PollOnceAsync("t", "c", CancellationToken.None);
        _updates.Clear();
        _respond = (req, _) => req.Method == HttpMethod.Post
            ? StubHandler.Json(Message("r7", "p1", 9, Me), HttpStatusCode.Created)
            : StubHandler.Json("""{"value":[]}""");

        var local = await _service.SendReplyAsync("t", "c", "p1", "xin chào", null, null);

        var thread = ConversationKey.Thread("t", "c", "p1");
        Assert.Equal(MessageState.Pending, _updates[0].Upserted.Single().State);
        Assert.Contains(_updates, u => u.ChatId == thread && u.RemovedIds.Contains(local.Id) && u.Upserted.Single().Id == "r7");
        var post = _updates.Last(u => u.ChatId == ConversationKey.ChannelPosts("t", "c")).Upserted.Single();
        Assert.Equal(1, post.ReplyCount);
        Assert.Equal("/v1.0/teams/t/channels/c/messages/p1/replies", _stub.Requests.Last().Uri.AbsolutePath);
    }

    [Fact]
    public async Task Failed_send_is_kept_in_memory_and_can_be_discarded()
    {
        _respond = (_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"error":{"code":"Forbidden","message":"denied"}}""", Encoding.UTF8, "application/json"),
        };

        var local = await _service.SendPostAsync("t", "c", "hello", null);
        var failed = _updates.Last().Upserted.Single();
        Assert.Equal(MessageState.Failed, failed.State);
        Assert.Contains("ChannelMessage.Send", failed.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(await _service.LoadCachedPostsAsync("t", "c", 10)); // never persisted

        await _service.DiscardAsync(failed);
        Assert.Contains(local.Id, _updates.Last().RemovedIds);
    }

    [Fact]
    public async Task Refreshing_a_thread_completes_replies_and_summary()
    {
        _respond = (_, _) => Page(Message("p1", null, 1, "alice", extra: ",\"replies\":[]"));
        await _service.PollOnceAsync("t", "c", CancellationToken.None);
        _respond = (req, _) => req.RequestUri!.AbsolutePath.EndsWith("/replies", StringComparison.Ordinal)
            ? StubHandler.Json("{\"value\":[" + Message("r1", "p1", 2, "bob") + "," + Message("r2", "p1", 6, "dan") + "]}")
            : StubHandler.Json("""{"value":[]}""");

        await _service.RefreshThreadAsync("t", "c", "p1");

        Assert.Equal(2, (await _service.LoadCachedThreadAsync("t", "c", "p1")).Replies.Count);
        var post = await _service.GetCachedPostAsync("t", "c", "p1");
        Assert.Equal(2, post!.ReplyCount);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(6), post.LastReplyAt);
    }

    [Fact]
    public async Task Team_list_is_cached_encrypted()
    {
        _respond = (_, _) => StubHandler.Json("""{"value":[{"id":"b","displayName":"Beta"},{"id":"a","displayName":"Alpha","isArchived":true}]}""");
        var teams = await _service.RefreshTeamsAsync();
        Assert.Equal(["Beta", "Alpha"], teams.Select(t => t.DisplayName)); // archived teams last
        Assert.Equal(teams, await _service.LoadCachedTeamsAsync());
    }
}

public sealed class KeyValueEncryptionTests : IAsyncLifetime
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("teamsfast-kv");
    private readonly AesGcmCacheProtector _protector = new(AesGcmCacheProtector.GenerateKey());

    private string DbPath => Path.Combine(_dir.FullName, "cache.db");

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        _protector.Dispose();
        CacheDatabase.DeleteAccountData(_dir.FullName);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Values_are_encrypted_and_legacy_plaintext_rows_are_purged()
    {
        var db = new CacheDatabase(DbPath, _protector);
        await db.InitializeAsync();
        await db.SetValueAsync("me", "{\"mail\":\"SECRET-MAIL@contoso.com\"}");
        Assert.Equal("{\"mail\":\"SECRET-MAIL@contoso.com\"}", await db.GetValueAsync("me"));
        await db.DisposeAsync();

        await using (var conn = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            await conn.OpenAsync();
            await using var check = conn.CreateCommand();
            check.CommandText = "SELECT typeof(value) FROM kv WHERE key = 'me'";
            Assert.Equal("blob", await check.ExecuteScalarAsync());
            await using var legacy = conn.CreateCommand();
            legacy.CommandText = "INSERT INTO kv(key, value) VALUES ('old', 'plaintext-from-0.1')";
            await legacy.ExecuteNonQueryAsync();
        }

        var reopened = new CacheDatabase(DbPath, _protector);
        await reopened.InitializeAsync();
        Assert.Null(await reopened.GetValueAsync("old"));
        Assert.NotNull(await reopened.GetValueAsync("me"));
        await reopened.DisposeAsync();

        var raw = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(DbPath)) +
            (File.Exists(DbPath + "-wal") ? Encoding.UTF8.GetString(await File.ReadAllBytesAsync(DbPath + "-wal")) : string.Empty);
        Assert.DoesNotContain("SECRET-MAIL", raw, StringComparison.Ordinal);
    }
}
