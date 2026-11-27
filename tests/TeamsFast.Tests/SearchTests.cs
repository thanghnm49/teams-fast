using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsFast.Core.Html;
using TeamsFast.Graph;
using TeamsFast.Graph.Http;

namespace TeamsFast.Tests;

/// <summary>Milestone B: message search through POST /search/query (entityTypes chatMessage).</summary>
public class SearchTests
{
    private const string ChatHit = """
        {"hitId":"h1","rank":1,"summary":"Can you check the <c0>deploy</c0>ment logs<ddd/>",
         "resource":{"@odata.type":"#microsoft.graph.chatMessage","id":"1700000000001","createdDateTime":"2025-03-04T05:06:07Z",
          "chatId":"19:abc@unq.gbl.spaces","webLink":"https://teams.microsoft.com/l/message/19%3Aabc%40unq.gbl.spaces/1700000000001?context=%7B%7D",
          "from":{"emailAddress":{"name":"Nguyễn Thị Lan","address":"lan@example.invalid"}},"etag":"1700000000001"}}
        """;

    private const string ChannelReplyHit = """
        {"hitId":"h2","rank":2,"summary":"<ddd/>rerun the <c0>deploy</c0> &amp; <c1>notify</c1>",
         "resource":{"@odata.type":"#microsoft.graph.chatMessage","id":"1700000000222","createdDateTime":"2025-03-04T06:00:00Z","subject":null,
          "chatId":"19:chan@thread.tacv2","channelIdentity":{"teamId":"team-1","channelId":"19:chan@thread.tacv2"},
          "webLink":"https://teams.microsoft.com/l/message/19%3Achan%40thread.tacv2/1700000000222?tenantId=t&groupId=team-1&parentMessageId=1700000000111&teamName=Eng%20Team&channelName=General&createdTime=1700000000222",
          "from":{"emailAddress":{"name":"Alex Morgan","address":"alex@example.invalid"}}}}
        """;

    private const string ChannelRootHit = """
        {"hitId":"h3","rank":3,"summary":"<c0>Deploy</c0> plan",
         "resource":{"@odata.type":"#microsoft.graph.chatMessage","id":"1700000000111","createdDateTime":"2025-03-04T04:00:00Z","subject":"Release 2.4",
          "channelIdentity":{"teamId":"team-1","channelId":"19:chan@thread.tacv2"},
          "webLink":"https://teams.microsoft.com/l/message/19%3Achan%40thread.tacv2/1700000000111?groupId=team-1&parentMessageId=1700000000111",
          "from":{"emailAddress":{"name":"Priya Raman","address":"priya@example.invalid"}}}}
        """;

    private static (GraphClient Client, StubHandler Stub) Create(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
    {
        var stub = new StubHandler(respond);
        var retry = new GraphRetryHandler(new RetryPolicy { BaseDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(5) }, NullLogger.Instance) { InnerHandler = stub };
        var auth = new GraphAuthHandler(new FakeTokens()) { InnerHandler = retry };
        var http = new HttpClient(auth) { BaseAddress = new Uri(GraphClient.BaseUrl) };
        return (new GraphClient(http, NullLogger<GraphClient>.Instance), stub);
    }

    private static string Response(int total, bool more, params string[] hits) =>
        $$"""{"value":[{"searchTerms":["deploy"],"hitsContainers":[{"hits":[{{string.Join(',', hits)}}],"total":{{total}},"moreResultsAvailable":{{(more ? "true" : "false")}}}]}]}""";

    [Fact]
    public async Task Search_posts_documented_request_shape()
    {
        var (client, stub) = Create((_, _) => StubHandler.Json(Response(0, false)));
        await client.SearchMessagesAsync("  deploy logs  ", 25, 25, CancellationToken.None);

        var req = Assert.Single(stub.Requests);
        Assert.Equal(HttpMethod.Post, req.Method);
        Assert.Equal("https://graph.microsoft.com/v1.0/search/query", req.Uri.ToString());
        Assert.Equal("Bearer token-1", req.Auth);
        using var doc = JsonDocument.Parse(req.Body!);
        var r = Assert.Single(doc.RootElement.GetProperty("requests").EnumerateArray());
        Assert.Equal(["chatMessage"], r.GetProperty("entityTypes").EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToArray());
        Assert.Equal("deploy logs", r.GetProperty("query").GetProperty("queryString").GetString());
        Assert.Equal(25, r.GetProperty("from").GetInt32());
        Assert.Equal(25, r.GetProperty("size").GetInt32());

        // No other properties (no region: that is for application permissions only).
        Assert.Equal(["entityTypes", "query", "from", "size"], r.EnumerateObject().Select(p => p.Name).ToArray());
    }

    [Fact]
    public async Task Search_clamps_paging_and_query_length_and_skips_empty_queries()
    {
        var (client, stub) = Create((_, _) => StubHandler.Json(Response(0, false)));
        var empty = await client.SearchMessagesAsync("   ", 0, 25, CancellationToken.None);
        Assert.Empty(stub.Requests);
        Assert.Empty(empty.Hits);
        Assert.False(empty.MoreAvailable);

        await client.SearchMessagesAsync(new string('x', 2000), -5, 1000, CancellationToken.None);
        using var doc = JsonDocument.Parse(Assert.Single(stub.Requests).Body!);
        var r = doc.RootElement.GetProperty("requests")[0];
        Assert.Equal(0, r.GetProperty("from").GetInt32());
        Assert.Equal(GraphClient.MaxPageSize, r.GetProperty("size").GetInt32());
        Assert.Equal(GraphClient.MaxSearchQueryLength, r.GetProperty("query").GetProperty("queryString").GetString()!.Length);
    }

    [Fact]
    public async Task Search_maps_chat_channel_root_and_reply_hits()
    {
        var (client, _) = Create((_, _) => StubHandler.Json(Response(3, false, ChatHit, ChannelReplyHit, ChannelRootHit)));
        var page = await client.SearchMessagesAsync("deploy", 0, 25, CancellationToken.None);
        Assert.Equal(3, page.Hits.Count);
        Assert.Equal(3, page.Total);
        Assert.False(page.MoreAvailable);

        var chat = page.Hits[0];
        Assert.False(chat.IsChannel);
        Assert.Equal("19:abc@unq.gbl.spaces", chat.ChatId);
        Assert.Equal("1700000000001", chat.MessageId);
        Assert.Equal("Nguyễn Thị Lan", chat.SenderName);
        Assert.Equal("lan@example.invalid", chat.SenderEmail);
        Assert.Equal(new DateTimeOffset(2025, 3, 4, 5, 6, 7, TimeSpan.Zero), chat.CreatedAt);
        Assert.Null(chat.TeamId);
        Assert.Null(chat.ReplyToId);

        // Channel reply: ids from channelIdentity; the root post id only exists in the web link (parentMessageId).
        var reply = page.Hits[1];
        Assert.True(reply.IsChannel);
        Assert.Equal("team-1", reply.TeamId);
        Assert.Equal("19:chan@thread.tacv2", reply.ChannelId);
        Assert.Equal("1700000000111", reply.ReplyToId);
        Assert.Equal("1700000000111", reply.ThreadRootId);
        Assert.Equal("Eng Team", reply.TeamName);
        Assert.Equal("General", reply.ChannelName);

        // Root post: parentMessageId equals its own id, so it is not a reply; the thread to open is the post itself.
        var root = page.Hits[2];
        Assert.True(root.IsChannel);
        Assert.Null(root.ReplyToId);
        Assert.Equal("1700000000111", root.ThreadRootId);
        Assert.Equal("Release 2.4", root.Subject);
    }

    [Fact]
    public async Task Search_prefers_replyToId_and_tolerates_missing_fields()
    {
        var (client, _) = Create((_, _) => StubHandler.Json(Response(2, false,
            """{"summary":"x","resource":{"id":"r1","replyToId":"root9","channelIdentity":{"teamId":"t","channelId":"c"},"from":{"user":{"displayName":"Bot"}}}}""",
            """{"summary":"no resource id","resource":{"chatId":"19:x"}}""")));
        var page = await client.SearchMessagesAsync("x", 0, 25, CancellationToken.None);
        var hit = Assert.Single(page.Hits);
        Assert.Equal("root9", hit.ReplyToId);
        Assert.Equal("Bot", hit.SenderName);
        Assert.Null(hit.CreatedAt);

        // The malformed hit is dropped but still counts for paging, so the next page doesn't repeat it.
        Assert.Equal(2, page.NextFrom);
    }

    [Fact]
    public async Task Search_pages_with_from_and_moreResultsAvailable()
    {
        var (client, stub) = Create((req, n) => StubHandler.Json(n == 1
            ? Response(3, true, ChatHit, ChannelReplyHit)
            : Response(3, false, ChannelRootHit)));
        var first = await client.SearchMessagesAsync("deploy", 0, 2, CancellationToken.None);
        Assert.True(first.MoreAvailable);
        Assert.Equal(2, first.NextFrom);

        var second = await client.SearchMessagesAsync("deploy", first.NextFrom, 2, CancellationToken.None);
        Assert.False(second.MoreAvailable);
        Assert.Equal(3, second.NextFrom);
        Assert.Equal("1700000000111", Assert.Single(second.Hits).MessageId);

        using var doc = JsonDocument.Parse(stub.Requests[1].Body!);
        Assert.Equal(2, doc.RootElement.GetProperty("requests")[0].GetProperty("from").GetInt32());
    }

    [Fact]
    public async Task Search_with_no_hits_container_is_an_empty_last_page()
    {
        var (client, _) = Create((_, _) => StubHandler.Json("""{"value":[{"searchTerms":["zzz"],"hitsContainers":[{"total":0,"moreResultsAvailable":false}]}]}"""));
        var page = await client.SearchMessagesAsync("zzz", 0, 25, CancellationToken.None);
        Assert.Empty(page.Hits);
        Assert.Equal(0, page.Total);
        Assert.False(page.MoreAvailable);
    }

    [Fact]
    public async Task Search_forbidden_surfaces_as_GraphServiceException()
    {
        var (client, _) = Create((_, _) => StubHandler.Json("""{"error":{"code":"Forbidden","message":"Access denied"}}""", HttpStatusCode.Forbidden));
        var ex = await Assert.ThrowsAsync<GraphServiceException>(() => client.SearchMessagesAsync("deploy", 0, 25, CancellationToken.None));
        Assert.True(ex.IsForbidden);
    }

    [Fact]
    public void Snippet_marks_highlights_and_decodes_entities()
    {
        var runs = SearchSnippet.Parse("<ddd/>rerun the <c0>deploy</c0> &amp; <c1>notify</c1><ddd/>");
        Assert.Equal("… rerun the deploy & notify …", SearchSnippet.ToPlainText(runs));
        Assert.Equal(["deploy", "notify"], runs.Where(r => r.Style == TextStyle.Bold).Select(r => r.Text).ToArray());
        Assert.All(runs.Where(r => r.Text is not "deploy" and not "notify"), r => Assert.Equal(TextStyle.None, r.Style));
    }

    [Fact]
    public void Snippet_never_renders_markup()
    {
        var runs = SearchSnippet.Parse("<b>bold</b> <script>alert(1)</script><img src=x onerror=alert(1)><a href=\"javascript:x\">link</a> &lt;c0&gt;fake&lt;/c0&gt; <c0>real</c0>");
        var text = SearchSnippet.ToPlainText(runs);
        Assert.Equal("bold link <c0>fake</c0> real", text);
        Assert.Equal("real", Assert.Single(runs, r => r.Style == TextStyle.Bold).Text);
        Assert.DoesNotContain("alert", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Snippet_collapses_whitespace_and_caps_length()
    {
        var runs = SearchSnippet.Parse("  line one\n\n\tline   <c0>two</c0>  ");
        Assert.Equal("line one line two", SearchSnippet.ToPlainText(runs));

        var longRuns = SearchSnippet.Parse(new string('a', 5000) + "<c0>x</c0>");
        Assert.True(SearchSnippet.ToPlainText(longRuns).Length <= SearchSnippet.MaxLength);
        Assert.Empty(SearchSnippet.Parse(null));
        Assert.Empty(SearchSnippet.Parse("   "));
    }

    [Theory]
    [InlineData("c0", true)]
    [InlineData("c12", true)]
    [InlineData("c", false)]
    [InlineData("code", false)]
    [InlineData("b", false)]
    public void Highlight_tags_are_c_followed_by_digits(string tag, bool expected) =>
        Assert.Equal(expected, SearchSnippet.IsHighlightTag(tag));
}
