using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsFast.Graph;
using TeamsFast.Graph.Http;

namespace TeamsFast.Tests;

public class PresenceSessionTests
{
    private static (GraphClient Client, StubHandler Stub) Create()
    {
        var stub = new StubHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent));
        var retry = new GraphRetryHandler(new RetryPolicy { BaseDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(5) }, NullLogger.Instance) { InnerHandler = stub };
        var auth = new GraphAuthHandler(new FakeTokens()) { InnerHandler = retry };
        var http = new HttpClient(auth) { BaseAddress = new Uri(GraphClient.BaseUrl) };
        return (new GraphClient(http, NullLogger<GraphClient>.Instance), stub);
    }

    [Fact]
    public async Task Set_session_presence_posts_session_id_and_expiration()
    {
        var (client, stub) = Create();
        await client.SetSessionPresenceAsync("u1", "client-guid", "Available", "Available", TimeSpan.FromHours(1), CancellationToken.None);

        var req = Assert.Single(stub.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.EndsWith("/users/u1/presence/setPresence", req.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Contains("\"sessionId\":\"client-guid\"", req.Body, StringComparison.Ordinal);
        Assert.Contains("\"availability\":\"Available\"", req.Body, StringComparison.Ordinal);
        Assert.Contains("\"expirationDuration\":\"PT1H\"", req.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Clear_session_presence_posts_session_id()
    {
        var (client, stub) = Create();
        await client.ClearSessionPresenceAsync("u1", "client-guid", CancellationToken.None);

        var req = Assert.Single(stub.Requests);
        Assert.EndsWith("/users/u1/presence/clearPresence", req.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Contains("\"sessionId\":\"client-guid\"", req.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preferred_presence_omits_expiration_when_none()
    {
        var (client, stub) = Create();
        await client.SetPreferredPresenceAsync("u1", "Busy", "Busy", null, CancellationToken.None);

        var req = Assert.Single(stub.Requests);
        Assert.EndsWith("/users/u1/presence/setUserPreferredPresence", req.Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.DoesNotContain("expirationDuration", req.Body, StringComparison.Ordinal);
    }
}
