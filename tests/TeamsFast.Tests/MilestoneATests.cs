using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsFast.Core.Configuration;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Graph.Http;
using TeamsFast.Storage;
using TeamsFast.Sync;

namespace TeamsFast.Tests;

/// <summary>Hide/unhide chats, optional channel scopes and member-list gating.</summary>
public sealed class MilestoneATests : IAsyncLifetime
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

    private static GraphClient CreateGraph(StubHandler stub)
    {
        var retry = new GraphRetryHandler(new RetryPolicy { MaxAttempts = 1 }, NullLogger.Instance) { InnerHandler = stub };
        var auth = new GraphAuthHandler(new FakeTokens()) { InnerHandler = retry };
        return new GraphClient(new HttpClient(auth) { BaseAddress = new Uri(GraphClient.BaseUrl) }, NullLogger<GraphClient>.Instance);
    }

    [Fact]
    public async Task Hide_and_unhide_post_to_the_right_paths_with_user_identity()
    {
        var stub = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent));
        var graph = CreateGraph(stub);

        await graph.SetChatHiddenAsync("19:a@thread.v2", "me", "tid", hidden: true, CancellationToken.None);
        await graph.SetChatHiddenAsync("19:a@thread.v2", "me", "tid", hidden: false, CancellationToken.None);

        Assert.Equal(
            ["POST /v1.0/chats/19:a@thread.v2/hideForUser", "POST /v1.0/chats/19:a@thread.v2/unhideForUser"],
            stub.Requests.Select(r => r.Method + " " + Uri.UnescapeDataString(r.Uri.AbsolutePath)));
        foreach (var r in stub.Requests)
        {
            Assert.Contains("\"user\":{\"id\":\"me\",\"tenantId\":\"tid\"}", r.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Hidden_chat_leaves_the_list_unless_hidden_chats_are_included()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1" }, new ChatSummary { Id = "c2" }]);
        var stub = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent));
        var engine = new SyncEngine(CreateGraph(stub), _db, new SyncIdentity("me", "Me", "tid"), new SyncOptions(), NullLogger<SyncEngine>.Instance);
        await engine.LoadCacheAsync();
        var updates = 0;
        engine.ChatsUpdated += (_, _) => updates++;

        await engine.SetHiddenAsync("c1", hidden: true);
        Assert.Equal(["c2"], engine.SortedChats().Select(c => c.Id));
        Assert.True(engine.GetChat("c1")!.IsHidden);

        engine.IncludeHidden = true;
        Assert.Equal(["c1", "c2"], engine.SortedChats().Select(c => c.Id).Order());

        // Already hidden: no second request.
        await engine.SetHiddenAsync("c1", hidden: true);
        await engine.SetHiddenAsync("c1", hidden: false);
        Assert.False(engine.GetChat("c1")!.IsHidden);

        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal(2, updates);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task Member_list_is_not_requested_without_ChannelMember_scope()
    {
        var stub = new StubHandler((_, _) => StubHandler.Json("""{"value":[{"userId":"u1","displayName":"A"}]}"""));
        var service = new ChannelService(CreateGraph(stub), _db, new SyncIdentity("me", "Me", "tid"),
            new ChannelSyncOptions { CanListMembers = false }, NullLogger<ChannelService>.Instance);

        Assert.Empty(await service.GetMembersAsync("t1", "c1"));
        Assert.Empty(stub.Requests);
        await service.DisposeAsync();
    }

    [Fact]
    public void Optional_teams_scopes_are_reported_separately_from_required_ones()
    {
        var config = AppConfigLoader.FromValues(new Dictionary<string, string>
        {
            ["AZURE_CLIENT_ID"] = "11111111-2222-3333-4444-555555555555",
            ["AZURE_TENANT_ID"] = "contoso.onmicrosoft.com",
            ["GRAPH_SCOPES"] = "User.Read Chat.ReadWrite Team.ReadBasic.All Channel.ReadBasic.All ChannelMessage.Read.All channelmessage.send",
        });

        Assert.True(config.HasTeamsAccess);
        Assert.True(config.HasScope("ChannelMessage.Send"));
        Assert.Equal(["ChannelMessage.ReadWrite", "ChannelMember.Read.All"], config.MissingOptionalTeamsScopes);
    }
}
