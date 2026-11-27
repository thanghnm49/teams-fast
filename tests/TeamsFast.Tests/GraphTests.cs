using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Html;
using TeamsFast.Graph;
using TeamsFast.Graph.Http;

namespace TeamsFast.Tests;

/// <summary>Test double for the network. Records requests and replays scripted responses. Test-only.</summary>
internal sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _respond;

    public StubHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) => _respond = respond;

    public List<(HttpMethod Method, Uri Uri, string? Auth, string? Body)> Requests { get; } = [];

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests)
        {
            Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
            var resp = _respond(request, Requests.Count);
            resp.RequestMessage = request;
            return resp;
        }
    }
}

internal sealed class FakeTokens : IAccessTokenProvider
{
    public List<(string? Claims, bool Force)> Calls { get; } = [];

    public Func<string?, string> Issue { get; set; } = claims => claims is null ? "token-1" : "token-claims";

    public Task<string> GetAccessTokenAsync(string? claims, bool forceRefresh, CancellationToken cancellationToken)
    {
        Calls.Add((claims, forceRefresh));
        return Task.FromResult(Issue(claims));
    }
}

public class GraphClientTests
{
    private static (GraphClient Client, StubHandler Stub, FakeTokens Tokens) Create(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
    {
        var stub = new StubHandler(respond);
        var tokens = new FakeTokens();
        var retry = new GraphRetryHandler(new RetryPolicy { BaseDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(5) }, NullLogger.Instance) { InnerHandler = stub };
        var auth = new GraphAuthHandler(tokens) { InnerHandler = retry };
        var http = new HttpClient(auth) { BaseAddress = new Uri(GraphClient.BaseUrl) };
        return (new GraphClient(http, NullLogger<GraphClient>.Instance), stub, tokens);
    }

    [Fact]
    public async Task ListChats_uses_documented_query_and_bearer_token()
    {
        var (client, stub, _) = Create((_, _) => StubHandler.Json("""
            {"value":[{"id":"19:abc@unq.gbl.spaces","chatType":"oneOnOne","viewpoint":{"isHidden":false,"lastMessageReadDateTime":"2025-01-01T00:00:00Z"},
             "lastMessagePreview":{"id":"1","createdDateTime":"2025-01-02T00:00:00Z","body":{"contentType":"html","content":"<p>hi</p>"},"from":{"user":{"id":"u2","displayName":"Lan"}}},
             "members":[{"userId":"u1","displayName":"Me"},{"userId":"u2","displayName":"Lan"}]}],
             "@odata.nextLink":"https://graph.microsoft.com/v1.0/me/chats?$skiptoken=x"}
            """));
        var page = await client.ListChatsAsync(null, 50, CancellationToken.None);
        var req = Assert.Single(stub.Requests);
        Assert.Equal("Bearer token-1", req.Auth);
        var query = Uri.UnescapeDataString(req.Uri.Query);
        Assert.Contains("$expand=members,lastMessagePreview", query, StringComparison.Ordinal);
        Assert.Contains("$orderby=lastMessagePreview/createdDateTime desc", query, StringComparison.Ordinal);
        Assert.Contains("$top=50", query, StringComparison.Ordinal);
        Assert.NotNull(page.NextLink);

        var chat = GraphMapper.ToChat(page.Items[0]);
        Assert.Equal("hi", chat.LastMessagePreview);
        Assert.True(chat.IsUnread("u1"));
        Assert.Equal("Lan", chat.DisplayTitle("u1"));
    }

    [Fact]
    public async Task Message_queries_follow_documented_filter_rules()
    {
        var (client, stub, _) = Create((_, _) => StubHandler.Json("""{"value":[]}"""));
        var t = new DateTimeOffset(2025, 3, 4, 5, 6, 7, 890, TimeSpan.Zero);
        await client.GetMessagesModifiedSinceAsync("c1", t, 50, CancellationToken.None);
        await client.GetMessagesBeforeAsync("c1", t, 50, CancellationToken.None);
        var q1 = Uri.UnescapeDataString(stub.Requests[0].Uri.Query);
        var q2 = Uri.UnescapeDataString(stub.Requests[1].Uri.Query);
        Assert.Contains("$orderby=lastModifiedDateTime desc", q1, StringComparison.Ordinal);
        Assert.Contains("$filter=lastModifiedDateTime gt 2025-03-04T05:06:07.890Z", q1, StringComparison.Ordinal);
        Assert.Contains("$orderby=createdDateTime desc", q2, StringComparison.Ordinal);
        Assert.Contains("$filter=createdDateTime lt 2025-03-04T05:06:07.890Z", q2, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Retries_429_honoring_retry_after()
    {
        var (client, stub, _) = Create((_, n) =>
        {
            if (n == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
                return r;
            }

            return StubHandler.Json("""{"id":"me","displayName":"Me"}""");
        });
        var me = await client.GetMeAsync(CancellationToken.None);
        Assert.Equal("me", me.Id);
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public async Task Post_is_not_retried_on_500()
    {
        var (client, stub, _) = Create((_, _) => StubHandler.Json("""{"error":{"code":"InternalServerError","message":"boom"}}""", HttpStatusCode.InternalServerError));
        var ex = await Assert.ThrowsAsync<GraphServiceException>(() =>
            client.SendMessageAsync("c1", OutgoingMessageBuilder.Build("hi"), null, CancellationToken.None));
        Assert.Single(stub.Requests);
        Assert.Equal("InternalServerError", ex.Code);
    }

    [Fact]
    public async Task Claims_challenge_is_decoded_and_passed_to_token_provider()
    {
        const string claimsJson = """{"access_token":{"nbf":{"essential":true,"value":"1700000000"}}}""";
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(claimsJson));
        var (client, stub, tokens) = Create((_, n) =>
        {
            if (n == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                r.Headers.WwwAuthenticate.Add(new AuthenticationHeaderValue("Bearer", $"realm=\"\", error=\"insufficient_claims\", claims=\"{b64}\""));
                return r;
            }

            return StubHandler.Json("""{"id":"me"}""");
        });
        await client.GetMeAsync(CancellationToken.None);
        Assert.Equal(claimsJson, tokens.Calls[1].Claims);
        Assert.Equal("Bearer token-claims", stub.Requests[1].Auth);
    }

    [Fact]
    public async Task Repeated_401_surfaces_authentication_required()
    {
        var (client, _, _) = Create((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        await Assert.ThrowsAsync<AuthenticationRequiredException>(() => client.GetMeAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Rejects_next_links_to_other_hosts()
    {
        var (client, stub, _) = Create((_, _) => StubHandler.Json("""{"value":[]}"""));
        await Assert.ThrowsAsync<GraphServiceException>(() => client.GetMessagesPageAsync("https://evil.example.com/v1.0/x", CancellationToken.None));
        await Assert.ThrowsAsync<GraphServiceException>(() => client.GetMessagesPageAsync("https://graph.microsoft.com.evil.com/v1.0/x", CancellationToken.None));
        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task Never_downloads_non_graph_content_with_token()
    {
        var (client, stub, _) = Create((_, _) => new HttpResponseMessage(HttpStatusCode.OK));
        await Assert.ThrowsAsync<ArgumentException>(() => client.DownloadGraphContentAsync(new Uri("https://cdn.example.com/a.png"), 1000, CancellationToken.None));
        Assert.Empty(stub.Requests);
    }

    [Fact]
    public async Task Send_message_body_matches_documented_shape()
    {
        var (client, stub, _) = Create((_, _) => StubHandler.Json("""{"id":"m1","messageType":"message","createdDateTime":"2025-01-01T00:00:00Z","body":{"contentType":"html","content":"<p>x</p>"}}""", HttpStatusCode.Created));
        var text = "hi @An";
        var msg = OutgoingMessageBuilder.Build(text, [new ComposerMention(3, 3, "u9", "An")]);
        await client.SendMessageAsync("19:c", msg, null, CancellationToken.None);
        var body = stub.Requests[0].Body!;
        Assert.Contains("\"contentType\":\"html\"", body, StringComparison.Ordinal);
        Assert.Contains("\"mentionText\":\"An\"", body, StringComparison.Ordinal);
        Assert.Contains("\"userIdentityType\":\"aadUser\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain("hostedContents", body, StringComparison.Ordinal);
        Assert.Equal("/v1.0/chats/19%3Ac/messages", stub.Requests[0].Uri.AbsolutePath);
    }

    [Fact]
    public async Task Photo_404_returns_null()
    {
        var (client, _, _) = Create((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
        Assert.Null(await client.GetUserPhotoAsync("u1", 48, CancellationToken.None));
    }

    [Fact]
    public void Message_mapping_handles_reactions_and_deleted()
    {
        var dto = new Graph.Dto.GraphChatMessage
        {
            Id = "1",
            MessageType = "message",
            CreatedDateTime = DateTimeOffset.UnixEpoch,
            DeletedDateTime = DateTimeOffset.UnixEpoch.AddDays(1),
            Reactions = [new() { ReactionType = "like", User = new() { User = new() { Id = "u1" } } }],
        };
        var m = GraphMapper.ToMessage(dto, "c");
        Assert.True(m.IsDeleted);
        Assert.Equal("👍", m.Reactions[0].ReactionType);
        Assert.Equal("c", m.ChatId);
    }
}

public class RetryPolicyTests
{
    [Fact]
    public void Backoff_grows_and_is_capped_with_jitter()
    {
        var p = new RetryPolicy { BaseDelay = TimeSpan.FromSeconds(1), MaxDelay = TimeSpan.FromSeconds(10) };
        var rnd = new Random(42);
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var d = p.ComputeBackoff(attempt, rnd);
            var full = Math.Min(10, Math.Pow(2, attempt));
            Assert.InRange(d.TotalSeconds, full / 2 - 0.001, full + 0.001);
        }
    }

    [Fact]
    public void Retry_after_date_and_cap()
    {
        var p = new RetryPolicy { MaxRetryAfter = TimeSpan.FromSeconds(30) };
        var now = DateTimeOffset.UtcNow;
        using var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        r.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddMinutes(10));
        Assert.Equal(TimeSpan.FromSeconds(30), p.GetRetryAfter(r, now));
        r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
        Assert.Equal(TimeSpan.FromSeconds(7), p.GetRetryAfter(r, now));
    }

    [Theory]
    [InlineData("GET", HttpStatusCode.InternalServerError, true)]
    [InlineData("GET", HttpStatusCode.NotFound, false)]
    [InlineData("POST", HttpStatusCode.TooManyRequests, true)]
    [InlineData("POST", HttpStatusCode.ServiceUnavailable, true)]
    [InlineData("POST", HttpStatusCode.GatewayTimeout, false)]
    [InlineData("PATCH", HttpStatusCode.InternalServerError, false)]
    public void Retry_safety_by_method(string method, HttpStatusCode status, bool expected) =>
        Assert.Equal(expected, RetryPolicy.IsSafeToRetry(new HttpMethod(method), status));

    [Fact]
    public void LogSafe_strips_ids_and_query()
    {
        var path = LogSafe.Path(new Uri("https://graph.microsoft.com/v1.0/chats/19:abc@thread.v2/messages?$filter=secret"));
        Assert.Equal("/v1.0/chats/{id}/messages", path);
    }
}
