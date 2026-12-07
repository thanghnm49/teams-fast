using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Files;
using TeamsFast.Core.Html;
using TeamsFast.Core.Models;
using TeamsFast.Graph.Dto;
using TeamsFast.Graph.Http;

namespace TeamsFast.Graph;

public sealed class GraphServiceException : Exception
{
    public GraphServiceException(HttpStatusCode status, string? code, string message, string? requestId, TimeSpan? retryAfter = null)
        : base(message)
    {
        StatusCode = status;
        Code = code;
        RequestId = requestId;
        RetryAfter = retryAfter;
    }

    public GraphServiceException()
        : this(HttpStatusCode.InternalServerError, null, "Graph error", null)
    {
    }

    public GraphServiceException(string message)
        : this(HttpStatusCode.InternalServerError, null, message, null)
    {
    }

    public GraphServiceException(string message, Exception inner)
        : base(message, inner)
    {
    }

    public HttpStatusCode StatusCode { get; }
    public string? Code { get; }
    public string? RequestId { get; }
    public TimeSpan? RetryAfter { get; }

    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;
    public bool IsForbidden => StatusCode == HttpStatusCode.Forbidden;
    public bool IsThrottled => StatusCode == HttpStatusCode.TooManyRequests;
    public bool IsTransient => RetryPolicy.IsTransient(StatusCode);
}

public sealed record GraphPage<T>(IReadOnlyList<T> Items, string? NextLink);

/// <summary>
/// Strongly typed Microsoft Graph v1.0 client covering the endpoints this app uses.
/// Every endpoint is documented in GRAPH_API_MATRIX.md with its delegated permission.
/// </summary>
public sealed class GraphClient
{
    public const string BaseUrl = "https://graph.microsoft.com/v1.0/";
    public const int MaxPageSize = 50;

    private static readonly GraphJsonContext Json = GraphJsonContext.Default;
    private readonly HttpClient _http;
    private readonly ILogger _logger;

    public GraphClient(HttpClient http, ILogger<GraphClient> logger)
    {
        _http = http;
        _logger = logger;
        _http.BaseAddress ??= new Uri(BaseUrl);
    }

    /// <summary>Creates the production HTTP pipeline: auth → retry → SocketsHttpHandler.</summary>
    public static HttpClient CreateHttpClient(IAccessTokenProvider tokens, ILogger logger, IThrottlingObserver? observer = null, HttpMessageHandler? inner = null)
    {
        inner ??= new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli | DecompressionMethods.Deflate,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        };
        var retry = new GraphRetryHandler(new RetryPolicy(), logger, observer) { InnerHandler = inner };
        var auth = new GraphAuthHandler(tokens) { InnerHandler = retry };
        var client = new HttpClient(auth)
        {
            BaseAddress = new Uri(BaseUrl),
            Timeout = TimeSpan.FromSeconds(90),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TeamsFast/0.1");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    // ---------------- User & directory ----------------

    /// <summary>GET /me — User.Read.</summary>
    public Task<GraphUser> GetMeAsync(CancellationToken ct) =>
        GetAsync("me?$select=id,displayName,mail,userPrincipalName,jobTitle", Json.GraphUser, ct);

    /// <summary>
    /// GET /users/{id}?$select=displayName — User.ReadBasic.All (already requested for avatars and people search).
    /// Returns null when the user is not found or the scope is not consented (404/403).
    /// </summary>
    public async Task<string?> GetUserDisplayNameAsync(string userId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"users/{Uri.EscapeDataString(userId)}?$select=id,displayName");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            return null;
        }

        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        var bytes = await ReadLimitedAsync(resp, 64 * 1024, ct).ConfigureAwait(false);
        var user = System.Text.Json.JsonSerializer.Deserialize(bytes, Json.GraphUser);
        return string.IsNullOrWhiteSpace(user?.DisplayName) ? null : user.DisplayName.Trim();
    }

    /// <summary>GET /users/{id}/photos/{size}/$value — User.ReadBasic.All (others) or User.Read (self). Returns null when no photo.</summary>
    public async Task<(byte[] Bytes, string ContentType)?> GetUserPhotoAsync(string userId, int size, CancellationToken ct)
    {
        int[] allowed = [48, 64, 96, 120, 240, 360, 432, 504, 648];
        var s = allowed.FirstOrDefault(a => a >= size, 96);
        var path = $"users/{Uri.EscapeDataString(userId)}/photos/{s}x{s}/$value";
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            return null;
        }

        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        var bytes = await ReadLimitedAsync(resp, 4 * 1024 * 1024, ct).ConfigureAwait(false);
        return (bytes, resp.Content.Headers.ContentType?.MediaType ?? "image/jpeg");
    }

    /// <summary>GET /users?$search — User.ReadBasic.All. Requires ConsistencyLevel: eventual.</summary>
    public async Task<IReadOnlyList<GraphUser>> SearchUsersAsync(string query, int top, CancellationToken ct)
    {
        query = query.Replace("\"", string.Empty, StringComparison.Ordinal).Replace("\\", string.Empty, StringComparison.Ordinal).Trim();
        if (query.Length == 0)
        {
            return [];
        }

        var search = Uri.EscapeDataString($"\"displayName:{query}\" OR \"mail:{query}\" OR \"userPrincipalName:{query}\"");
        var path = $"users?$search={search}&$select=id,displayName,mail,userPrincipalName,jobTitle&$top={Math.Clamp(top, 1, 50)}&$count=true";
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("ConsistencyLevel", "eventual");
        var page = await SendAsync(req, Json.GraphCollectionGraphUser, ct).ConfigureAwait(false);
        return page.Value;
    }

    // ---------------- Presence ----------------

    /// <summary>GET /me/presence — Presence.Read.</summary>
    public Task<GraphPresence> GetMyPresenceAsync(CancellationToken ct) =>
        GetAsync("me/presence", Json.GraphPresence, ct);

    /// <summary>POST /communications/getPresencesByUserId — Presence.Read.All. Max 650 ids per request.</summary>
    public async Task<IReadOnlyList<GraphPresence>> GetPresencesAsync(IEnumerable<string> userIds, CancellationToken ct)
    {
        var all = new List<GraphPresence>();
        foreach (var chunk in userIds.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(650))
        {
            var body = new PresenceIdsRequest { Ids = [.. chunk] };
            var result = await PostAsync("communications/getPresencesByUserId", body, Json.PresenceIdsRequest, Json.GraphCollectionGraphPresence, ct).ConfigureAwait(false);
            all.AddRange(result.Value);
        }

        return all;
    }

    /// <summary>POST /users/{id}/presence/setUserPreferredPresence — Presence.ReadWrite.</summary>
    public Task SetPreferredPresenceAsync(string myUserId, string availability, string activity, TimeSpan? expiration, CancellationToken ct)
    {
        var body = new PreferredPresenceRequest
        {
            Availability = availability,
            Activity = activity,
            ExpirationDuration = expiration is { } e ? System.Xml.XmlConvert.ToString(e) : null,
        };
        return PostNoContentAsync($"users/{Uri.EscapeDataString(myUserId)}/presence/setUserPreferredPresence", body, Json.PreferredPresenceRequest, ct);
    }

    /// <summary>POST /users/{id}/presence/clearUserPreferredPresence — Presence.ReadWrite.</summary>
    public Task ClearPreferredPresenceAsync(string myUserId, CancellationToken ct) =>
        PostNoContentAsync($"users/{Uri.EscapeDataString(myUserId)}/presence/clearUserPreferredPresence", new EmptyRequest(), Json.EmptyRequest, ct);

    /// <summary>
    /// POST /users/{id}/presence/setPresence — Presence.ReadWrite. Presence only reflects the preferred status while the user has a
    /// presence session; this app registers its own (sessionId = the app's client id) so the status works without another Teams client.
    /// </summary>
    public Task SetSessionPresenceAsync(string myUserId, string sessionId, string availability, string activity, TimeSpan expiration, CancellationToken ct)
    {
        var body = new SessionPresenceRequest
        {
            SessionId = sessionId,
            Availability = availability,
            Activity = activity,
            ExpirationDuration = System.Xml.XmlConvert.ToString(expiration),
        };
        return PostNoContentAsync($"users/{Uri.EscapeDataString(myUserId)}/presence/setPresence", body, Json.SessionPresenceRequest, ct);
    }

    /// <summary>POST /users/{id}/presence/clearPresence — Presence.ReadWrite.</summary>
    public Task ClearSessionPresenceAsync(string myUserId, string sessionId, CancellationToken ct) =>
        PostNoContentAsync($"users/{Uri.EscapeDataString(myUserId)}/presence/clearPresence", new ClearSessionPresenceRequest { SessionId = sessionId }, Json.ClearSessionPresenceRequest, ct);

    // ---------------- Chats ----------------

    /// <summary>
    /// GET /me/chats?$expand=members,lastMessagePreview&amp;$orderby=lastMessagePreview/createdDateTime desc — Chat.ReadBasic/Chat.Read.
    /// $top max 50; members expansion returns at most 25 members per chat.
    /// </summary>
    public Task<GraphPage<GraphChat>> ListChatsAsync(string? nextLink, int top, CancellationToken ct)
    {
        var path = nextLink ?? $"me/chats?$expand=members,lastMessagePreview&$orderby=lastMessagePreview/createdDateTime%20desc&$top={Math.Clamp(top, 1, MaxPageSize)}";
        return GetPageAsync(path, Json.GraphCollectionGraphChat, ct);
    }

    /// <summary>GET /chats/{id}?$expand=members — Chat.ReadBasic.</summary>
    public Task<GraphChat> GetChatAsync(string chatId, CancellationToken ct) =>
        GetAsync($"chats/{Esc(chatId)}?$expand=members", Json.GraphChat, ct);

    /// <summary>GET /chats/{id}/members — Chat.ReadBasic.</summary>
    public async Task<IReadOnlyList<GraphConversationMember>> ListChatMembersAsync(string chatId, CancellationToken ct)
    {
        var page = await GetAsync($"chats/{Esc(chatId)}/members", Json.GraphCollectionGraphConversationMember, ct).ConfigureAwait(false);
        return page.Value;
    }

    /// <summary>POST /chats — Chat.Create / Chat.ReadWrite. oneOnOne returns the existing chat if present.</summary>
    public Task<GraphChat> CreateChatAsync(string myUserId, IReadOnlyCollection<string> otherUserIds, string? topic, CancellationToken ct)
    {
        if (otherUserIds.Count == 0)
        {
            throw new ArgumentException("At least one other member is required.", nameof(otherUserIds));
        }

        var members = new List<CreateChatMember> { Member(myUserId) };
        members.AddRange(otherUserIds.Where(id => !string.Equals(id, myUserId, StringComparison.OrdinalIgnoreCase)).Distinct().Select(Member));
        var body = new CreateChatRequest
        {
            ChatType = members.Count == 2 && string.IsNullOrWhiteSpace(topic) ? "oneOnOne" : "group",
            Topic = members.Count > 2 && !string.IsNullOrWhiteSpace(topic) ? topic.Trim() : null,
            Members = members,
        };
        return PostAsync("chats", body, Json.CreateChatRequest, Json.GraphChat, ct);

        static CreateChatMember Member(string id) => new()
        {
            UserBind = $"https://graph.microsoft.com/v1.0/users('{Uri.EscapeDataString(id)}')",
        };
    }

    /// <summary>POST /chats/{id}/markChatReadForUser — Chat.ReadWrite.</summary>
    public Task MarkChatReadAsync(string chatId, string myUserId, string tenantId, CancellationToken ct) =>
        PostNoContentAsync($"chats/{Esc(chatId)}/markChatReadForUser",
            new MarkChatReadRequest { User = new TeamworkUserIdentity { Id = myUserId, TenantId = tenantId } },
            Json.MarkChatReadRequest, ct);

    /// <summary>
    /// POST /chats/{id}/hideForUser or …/unhideForUser — Chat.ReadWrite. Hiding is per user and server-side;
    /// Teams unhides the chat by itself when a new message arrives.
    /// </summary>
    public Task SetChatHiddenAsync(string chatId, string myUserId, string tenantId, bool hidden, CancellationToken ct) =>
        PostNoContentAsync($"chats/{Esc(chatId)}/{(hidden ? "hideForUser" : "unhideForUser")}",
            new MarkChatReadRequest { User = new TeamworkUserIdentity { Id = myUserId, TenantId = tenantId } },
            Json.MarkChatReadRequest, ct);

    // ---------------- Messages ----------------

    /// <summary>Newest messages: GET /chats/{id}/messages?$top=50&amp;$orderby=createdDateTime desc — Chat.Read.</summary>
    public Task<GraphPage<GraphChatMessage>> GetLatestMessagesAsync(string chatId, int top, CancellationToken ct) =>
        GetPageAsync($"chats/{Esc(chatId)}/messages?$top={Math.Clamp(top, 1, MaxPageSize)}&$orderby=createdDateTime%20desc", Json.GraphCollectionGraphChatMessage, ct);

    /// <summary>Older history: $orderby=createdDateTime desc with $filter=createdDateTime lt {before}. createdDateTime supports lt only.</summary>
    public Task<GraphPage<GraphChatMessage>> GetMessagesBeforeAsync(string chatId, DateTimeOffset before, int top, CancellationToken ct) =>
        GetPageAsync(
            $"chats/{Esc(chatId)}/messages?$top={Math.Clamp(top, 1, MaxPageSize)}&$orderby=createdDateTime%20desc&$filter=createdDateTime%20lt%20{FormatTime(before)}",
            Json.GraphCollectionGraphChatMessage, ct);

    /// <summary>Incremental changes (new, edited, deleted, reactions): $orderby=lastModifiedDateTime desc with $filter=lastModifiedDateTime gt {since}.</summary>
    public Task<GraphPage<GraphChatMessage>> GetMessagesModifiedSinceAsync(string chatId, DateTimeOffset since, int top, CancellationToken ct) =>
        GetPageAsync(
            $"chats/{Esc(chatId)}/messages?$top={Math.Clamp(top, 1, MaxPageSize)}&$orderby=lastModifiedDateTime%20desc&$filter=lastModifiedDateTime%20gt%20{FormatTime(since)}",
            Json.GraphCollectionGraphChatMessage, ct);

    /// <summary>Follows an @odata.nextLink for chat messages.</summary>
    public Task<GraphPage<GraphChatMessage>> GetMessagesPageAsync(string nextLink, CancellationToken ct) =>
        GetPageAsync(nextLink, Json.GraphCollectionGraphChatMessage, ct);

    /// <summary>POST /chats/{id}/messages — ChatMessage.Send / Chat.ReadWrite.</summary>
    public Task<GraphChatMessage> SendMessageAsync(string chatId, OutgoingMessage message, IReadOnlyList<HostedContentUpload>? hostedContents, CancellationToken ct)
    {
        var body = new SendMessageRequest
        {
            Body = new GraphItemBody { ContentType = "html", Content = message.Html },
            Mentions = ToMentions(message),
            HostedContents = hostedContents is { Count: > 0 } ? [.. hostedContents] : ToHostedContents(message),
            Attachments = ToAttachments(message),
        };
        return PostAsync($"chats/{Esc(chatId)}/messages", body, Json.SendMessageRequest, Json.GraphChatMessage, ct);
    }

    /// <summary>PATCH /chats/{id}/messages/{id} — Chat.ReadWrite. Only the sender may edit. 204 No Content.</summary>
    public async Task UpdateMessageAsync(string chatId, string messageId, OutgoingMessage message, CancellationToken ct)
    {
        var body = new UpdateMessageRequest
        {
            Body = new GraphItemBody { ContentType = "html", Content = message.Html },
            Mentions = ToMentions(message) ?? [],
        };
        using var req = new HttpRequestMessage(HttpMethod.Patch, $"chats/{Esc(chatId)}/messages/{Esc(messageId)}")
        {
            Content = JsonContent(body, Json.UpdateMessageRequest),
        };
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
    }

    /// <summary>POST /users/{userId}/chats/{chatId}/messages/{id}/softDelete — Chat.ReadWrite.</summary>
    public Task SoftDeleteMessageAsync(string myUserId, string chatId, string messageId, CancellationToken ct) =>
        PostNoContentAsync($"users/{Esc(myUserId)}/chats/{Esc(chatId)}/messages/{Esc(messageId)}/softDelete", new EmptyRequest(), Json.EmptyRequest, ct);

    /// <summary>POST /chats/{id}/messages/{id}/setReaction — ChatMessage.Send / Chat.ReadWrite. reactionType is a Unicode emoji.</summary>
    public Task SetReactionAsync(string chatId, string messageId, string reactionType, CancellationToken ct) =>
        PostNoContentAsync($"chats/{Esc(chatId)}/messages/{Esc(messageId)}/setReaction", new ReactionRequest { ReactionType = reactionType }, Json.ReactionRequest, ct);

    /// <summary>POST /chats/{id}/messages/{id}/unsetReaction.</summary>
    public Task UnsetReactionAsync(string chatId, string messageId, string reactionType, CancellationToken ct) =>
        PostNoContentAsync($"chats/{Esc(chatId)}/messages/{Esc(messageId)}/unsetReaction", new ReactionRequest { ReactionType = reactionType }, Json.ReactionRequest, ct);

    // ---------------- Teams & channels ----------------

    /// <summary>GET /me/joinedTeams — Team.ReadBasic.All. No OData query options are supported by this API.</summary>
    public Task<IReadOnlyList<GraphTeam>> ListJoinedTeamsAsync(CancellationToken ct) =>
        GetAllPagesAsync("me/joinedTeams", Json.GraphCollectionGraphTeam, maxPages: 20, ct);

    /// <summary>
    /// GET /teams/{id}/channels — Channel.ReadBasic.All. Private/shared channels the user is not a member of are not returned.
    /// </summary>
    public Task<IReadOnlyList<GraphChannel>> ListChannelsAsync(string teamId, CancellationToken ct) =>
        GetAllPagesAsync($"teams/{Esc(teamId)}/channels?$select=id,displayName,description,membershipType,webUrl", Json.GraphCollectionGraphChannel, maxPages: 20, ct);

    /// <summary>
    /// GET /teams/{t}/channels/{c}/messages?$top=n[&amp;$expand=replies] — ChannelMessage.Read.All.
    /// Root posts only, sorted by the last modification of the whole reply chain (newest first); $top ≤ 50; no $filter/$orderby.
    /// </summary>
    public Task<GraphPage<GraphChatMessage>> GetChannelMessagesAsync(string teamId, string channelId, int top, bool expandReplies, CancellationToken ct) =>
        GetPageAsync(
            $"teams/{Esc(teamId)}/channels/{Esc(channelId)}/messages?$top={Math.Clamp(top, 1, MaxPageSize)}" + (expandReplies ? "&$expand=replies" : string.Empty),
            Json.GraphCollectionGraphChatMessage, ct);

    /// <summary>GET /teams/{t}/channels/{c}/messages/{id}/replies?$top=50 — ChannelMessage.Read.All.</summary>
    public Task<GraphPage<GraphChatMessage>> GetChannelRepliesAsync(string teamId, string channelId, string messageId, int top, CancellationToken ct) =>
        GetPageAsync(
            $"teams/{Esc(teamId)}/channels/{Esc(channelId)}/messages/{Esc(messageId)}/replies?$top={Math.Clamp(top, 1, MaxPageSize)}",
            Json.GraphCollectionGraphChatMessage, ct);

    /// <summary>GET /teams/{t}/channels/{c}/members — ChannelMember.Read.All.</summary>
    public Task<IReadOnlyList<GraphConversationMember>> ListChannelMembersAsync(string teamId, string channelId, CancellationToken ct) =>
        GetAllPagesAsync($"teams/{Esc(teamId)}/channels/{Esc(channelId)}/members?$top=999", Json.GraphCollectionGraphConversationMember, maxPages: 5, ct);

    /// <summary>POST /teams/{t}/channels/{c}/messages — ChannelMessage.Send. 201 Created.</summary>
    public Task<GraphChatMessage> SendChannelMessageAsync(string teamId, string channelId, OutgoingMessage message, string? subject, CancellationToken ct)
    {
        var body = new SendMessageRequest
        {
            Body = new GraphItemBody { ContentType = "html", Content = message.Html },
            Subject = string.IsNullOrWhiteSpace(subject) ? null : subject.Trim(),
            Mentions = ToMentions(message),
            HostedContents = ToHostedContents(message),
            Attachments = ToAttachments(message),
        };
        return PostAsync($"teams/{Esc(teamId)}/channels/{Esc(channelId)}/messages", body, Json.SendMessageRequest, Json.GraphChatMessage, ct);
    }

    /// <summary>POST /teams/{t}/channels/{c}/messages/{id}/replies — ChannelMessage.Send. 201 Created.</summary>
    public Task<GraphChatMessage> SendChannelReplyAsync(string teamId, string channelId, string rootId, OutgoingMessage message, CancellationToken ct)
    {
        var body = new SendMessageRequest
        {
            Body = new GraphItemBody { ContentType = "html", Content = message.Html },
            Mentions = ToMentions(message),
            HostedContents = ToHostedContents(message),
            Attachments = ToAttachments(message),
        };
        return PostAsync($"{ChannelMessagePath(teamId, channelId, rootId, null)}/replies", body, Json.SendMessageRequest, Json.GraphChatMessage, ct);
    }

    /// <summary>PATCH a channel post or reply — ChannelMessage.ReadWrite. Only the sender may edit. 204 No Content.</summary>
    public async Task UpdateChannelMessageAsync(string teamId, string channelId, string messageId, string? rootId, OutgoingMessage message, CancellationToken ct)
    {
        var body = new UpdateMessageRequest
        {
            Body = new GraphItemBody { ContentType = "html", Content = message.Html },
            Mentions = ToMentions(message) ?? [],
        };
        using var req = new HttpRequestMessage(HttpMethod.Patch, ChannelMessagePath(teamId, channelId, messageId, rootId))
        {
            Content = JsonContent(body, Json.UpdateMessageRequest),
        };
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
    }

    /// <summary>POST …/softDelete on a channel post or reply — ChannelMessage.ReadWrite.</summary>
    public Task SoftDeleteChannelMessageAsync(string teamId, string channelId, string messageId, string? rootId, CancellationToken ct) =>
        PostNoContentAsync($"{ChannelMessagePath(teamId, channelId, messageId, rootId)}/softDelete", new EmptyRequest(), Json.EmptyRequest, ct);

    /// <summary>POST …/setReaction or …/unsetReaction on a channel post or reply — ChannelMessage.Send.</summary>
    public Task SetChannelReactionAsync(string teamId, string channelId, string messageId, string? rootId, string reactionType, bool set, CancellationToken ct) =>
        PostNoContentAsync(
            $"{ChannelMessagePath(teamId, channelId, messageId, rootId)}/{(set ? "setReaction" : "unsetReaction")}",
            new ReactionRequest { ReactionType = reactionType }, Json.ReactionRequest, ct);

    // ---------------- Search ----------------

    /// <summary>Page size used by message search (Graph's default page size for search).</summary>
    public const int SearchPageSize = 25;

    /// <summary>Longest query string sent to Microsoft Search.</summary>
    public const int MaxSearchQueryLength = 512;

    /// <summary>
    /// POST /search/query with entityTypes ["chatMessage"] — Chat.Read/Chat.ReadWrite (chats) and ChannelMessage.Read.All (channels).
    /// Searches the signed-in user's chats and channels. Paged with from/size; there is no $filter by chat, and the index lags new messages.
    /// </summary>
    public async Task<MessageSearchPage> SearchMessagesAsync(string query, int from, int size, CancellationToken ct)
    {
        query = query.Trim();
        if (query.Length == 0)
        {
            return new MessageSearchPage([], 0, false, 0);
        }

        if (query.Length > MaxSearchQueryLength)
        {
            query = query[..MaxSearchQueryLength];
        }

        from = Math.Max(0, from);
        size = Math.Clamp(size, 1, MaxPageSize);
        var body = new SearchQueryRequest
        {
            Requests =
            [
                new SearchRequestItem
                {
                    EntityTypes = ["chatMessage"],
                    Query = new SearchQueryString { QueryString = query },
                    From = from,
                    Size = size,
                },
            ],
        };
        var resp = await PostAsync("search/query", body, Json.SearchQueryRequest, Json.SearchQueryResponse, ct).ConfigureAwait(false);
        return GraphMapper.ToSearchPage(resp, from);
    }

    // ---------------- Calendar ----------------

    /// <summary>Fields requested from calendarView (keeps responses small).</summary>
    internal const string EventSelect = "id,subject,start,end,isAllDay,isCancelled,isOnlineMeeting,showAs,webLink,location,organizer,onlineMeeting";

    /// <summary>
    /// GET /me/calendarView?startDateTime&amp;endDateTime — Calendars.Read. Expands recurrences into occurrences, ordered by start.
    /// <c>Prefer: outlook.timezone</c> makes start/end come back in <paramref name="timeZone"/>; every page carries the header. Paged via nextLink.
    /// </summary>
    public async Task<IReadOnlyList<GraphEvent>> GetCalendarViewAsync(DateTimeOffset start, DateTimeOffset end, string timeZone, CancellationToken ct, int maxPages = 10)
    {
        var all = new List<GraphEvent>();
        string? next = $"me/calendarView?startDateTime={FormatTime(start)}&endDateTime={FormatTime(end)}&$select={EventSelect}&$orderby=start/dateTime&$top={MaxPageSize}";
        for (var page = 0; next is not null && page < maxPages; page++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ResolveUri(next));
            req.Headers.TryAddWithoutValidation("Prefer", $"outlook.timezone=\"{timeZone.Replace("\"", string.Empty, StringComparison.Ordinal)}\"");
            var col = await SendAsync(req, Json.GraphCollectionGraphEvent, ct).ConfigureAwait(false);
            all.AddRange(col.Value);
            next = col.NextLink;
        }

        return all;
    }

    // ---------------- Files ----------------

    /// <summary>
    /// Uploads into the signed-in user's OneDrive folder "Microsoft Teams Chat Files" (created on demand) — Files.ReadWrite.
    /// Name conflicts are renamed by OneDrive. Returns the drive item (id, webUrl, eTag, parentReference.driveId).
    /// </summary>
    public Task<GraphDriveItem> UploadChatFileAsync(string fileName, Stream content, long length, IProgress<long>? progress, CancellationToken ct) =>
        UploadAsync($"me/drive/root:/{Esc(AttachmentPolicy.ChatFilesFolder)}/{Esc(fileName)}:", content, length, progress, ct);

    /// <summary>Uploads into a folder of any drive (channel files folder) — Files.ReadWrite.All for SharePoint team sites.</summary>
    public Task<GraphDriveItem> UploadToFolderAsync(string driveId, string folderId, string fileName, Stream content, long length, IProgress<long>? progress, CancellationToken ct) =>
        UploadAsync($"drives/{Esc(driveId)}/items/{Esc(folderId)}:/{Esc(fileName)}:", content, length, progress, ct);

    /// <summary>GET /teams/{t}/channels/{c}/filesFolder — the channel's SharePoint folder (Files.ReadWrite.All to write into it).</summary>
    public Task<GraphDriveItem> GetChannelFilesFolderAsync(string teamId, string channelId, CancellationToken ct) =>
        GetAsync($"teams/{Esc(teamId)}/channels/{Esc(channelId)}/filesFolder", Json.GraphDriveItem, ct);

    /// <summary>
    /// POST /drives/{d}/items/{id}/invite — grants chat members read access to an uploaded chat file without sending an email
    /// (requireSignIn, sendInvitation false). Recipients are directory object ids. Files.ReadWrite.
    /// </summary>
    public async Task GrantReadAccessAsync(string driveId, string itemId, IReadOnlyCollection<string> userObjectIds, CancellationToken ct)
    {
        if (userObjectIds.Count == 0)
        {
            return;
        }

        var body = new DriveInviteRequest
        {
            Recipients = [.. userObjectIds.Distinct(StringComparer.OrdinalIgnoreCase).Select(id => new DriveRecipient { ObjectId = id })],
            Roles = ["read"],
            RequireSignIn = true,
            SendInvitation = false,
        };
        await PostAsync($"drives/{Esc(driveId)}/items/{Esc(itemId)}/invite", body, Json.DriveInviteRequest, Json.JsonElement, ct).ConfigureAwait(false);
    }

    /// <summary>Largest app-folder file TeamsFast reads or writes (folders.json is a few KB).</summary>
    public const int MaxAppFileBytes = 1024 * 1024;

    /// <summary>
    /// Reads a file from the app's OneDrive folder (<c>/me/drive/special/approot</c>, "Apps/&lt;app name&gt;") — Files.ReadWrite
    /// (or Files.ReadWrite.AppFolder). Returns null when the file does not exist yet. The content is fetched from the item's
    /// pre-authenticated download URL; the auth handler never sends the token to that host.
    /// </summary>
    public async Task<(byte[] Content, string? ETag)?> GetAppFileAsync(string fileName, CancellationToken ct)
    {
        GraphDriveItem item;
        try
        {
            item = await GetAsync($"me/drive/special/approot:/{Esc(fileName)}?$select=id,eTag,size,@microsoft.graph.downloadUrl", Json.GraphDriveItem, ct).ConfigureAwait(false);
        }
        catch (GraphServiceException ex) when (ex.IsNotFound)
        {
            return null;
        }

        if (item.Size > MaxAppFileBytes)
        {
            throw new GraphServiceException(HttpStatusCode.RequestEntityTooLarge, "contentTooLarge", "The app file is too large.", null);
        }

        if (item.DownloadUrl is null || !Uri.TryCreate(item.DownloadUrl, UriKind.Absolute, out var url)
            || url.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(url.UserInfo))
        {
            throw new GraphServiceException(HttpStatusCode.BadGateway, "invalidDownloadUrl", "The app file has no valid download URL.", null);
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        return (await ReadLimitedAsync(resp, MaxAppFileBytes, ct).ConfigureAwait(false), item.ETag);
    }

    /// <summary>
    /// Writes a small file into the app's OneDrive folder. With <paramref name="ifMatchETag"/> the write only succeeds if the file
    /// is unchanged since it was read (412 otherwise); without it, only if the file does not exist yet (409 otherwise).
    /// Either way a concurrent writer is never overwritten. Returns the new eTag.
    /// </summary>
    public async Task<string?> PutAppFileAsync(string fileName, byte[] content, string? ifMatchETag, CancellationToken ct)
    {
        if (content.Length > MaxAppFileBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(content));
        }

        var path = $"me/drive/special/approot:/{Esc(fileName)}:/content" + (ifMatchETag is null ? "?@microsoft.graph.conflictBehavior=fail" : string.Empty);
        using var req = new HttpRequestMessage(HttpMethod.Put, path) { Content = new ByteArrayContent(content) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (ifMatchETag is not null)
        {
            req.Headers.TryAddWithoutValidation("If-Match", ifMatchETag);
        }

        var item = await SendAsync(req, Json.GraphDriveItem, ct).ConfigureAwait(false);
        return item.ETag;
    }

    /// <summary>Most attempts per upload-session chunk before giving up.</summary>
    internal const int ChunkAttempts = 4;

    /// <summary>Chunk size for upload sessions (tests may lower it; must be a multiple of 320 KiB in production).</summary>
    internal int ChunkSize { get; set; } = AttachmentPolicy.UploadChunkSize;

    /// <summary>Delay between chunk retries (tests set zero).</summary>
    internal TimeSpan ChunkRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>≤ 4 MB: PUT {item}:/content?conflictBehavior=rename. Larger: createUploadSession, then chunked PUTs with retry and resume.</summary>
    private async Task<GraphDriveItem> UploadAsync(string itemPath, Stream content, long length, IProgress<long>? progress, CancellationToken ct)
    {
        if (length <= 0 || length > AttachmentPolicy.MaxFileBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }

        if (length <= AttachmentPolicy.SimpleUploadLimit)
        {
            var bytes = new byte[length];
            await content.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Put, $"{itemPath}/content?@microsoft.graph.conflictBehavior=rename")
            {
                Content = new ByteArrayContent(bytes),
            };
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var item = await SendAsync(req, Json.GraphDriveItem, ct).ConfigureAwait(false);
            progress?.Report(length);
            return item;
        }

        var session = await PostAsync($"{itemPath}/createUploadSession", new CreateUploadSessionRequest(), Json.CreateUploadSessionRequest, Json.GraphUploadSession, ct).ConfigureAwait(false);
        if (session.UploadUrl is null || !Uri.TryCreate(session.UploadUrl, UriKind.Absolute, out var uploadUrl)
            || uploadUrl.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uploadUrl.UserInfo))
        {
            throw new GraphServiceException(HttpStatusCode.BadGateway, "invalidUploadSession", "The upload session has no valid upload URL.", null);
        }

        try
        {
            return await UploadChunksAsync(uploadUrl, content, length, progress, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or OperationCanceledException)
        {
            // Best effort: release the partial upload on the server.
            try
            {
                using var del = new HttpRequestMessage(HttpMethod.Delete, uploadUrl);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var _ = await _http.SendAsync(del, cts.Token).ConfigureAwait(false);
            }
            catch (Exception cleanup) when (cleanup is HttpRequestException or OperationCanceledException)
            {
                _logger.LogDebug("Upload session cleanup failed: {Kind}", cleanup.GetType().Name);
            }

            throw;
        }
    }

    private async Task<GraphDriveItem> UploadChunksAsync(Uri uploadUrl, Stream content, long length, IProgress<long>? progress, CancellationToken ct)
    {
        // The upload URL is pre-authenticated and not on graph.microsoft.com: the auth handler never attaches the token to it.
        var buffer = new byte[Math.Min(ChunkSize, length)];
        long offset = 0;
        var canSeek = content.CanSeek;
        var bufferStart = -1L;
        var bufferCount = 0;
        while (true)
        {
            var count = (int)Math.Min(buffer.Length, length - offset);
            if (bufferStart != offset)
            {
                if (canSeek)
                {
                    content.Seek(offset, SeekOrigin.Begin);
                }
                else if (offset != bufferStart + bufferCount)
                {
                    throw new GraphServiceException(HttpStatusCode.Conflict, "uploadResumeUnsupported", "The upload can't resume from this position.", null);
                }

                await content.ReadExactlyAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                bufferStart = offset;
                bufferCount = count;
            }

            var (done, item, next) = await PutChunkWithRetryAsync(uploadUrl, buffer, count, offset, length, ct).ConfigureAwait(false);
            if (done)
            {
                progress?.Report(length);
                return item ?? throw new GraphServiceException(HttpStatusCode.BadGateway, "emptyResponse", "The upload finished without a drive item.", null);
            }

            if (next <= offset || next > length)
            {
                throw new GraphServiceException(HttpStatusCode.BadGateway, "invalidUploadRange", "The upload session returned an unexpected range.", null);
            }

            offset = next;
            progress?.Report(offset);
        }
    }

    /// <summary>PUTs one chunk; retries transient failures, then asks the session where to resume (nextExpectedRanges).</summary>
    private async Task<(bool Done, GraphDriveItem? Item, long Next)> PutChunkWithRetryAsync(Uri uploadUrl, byte[] buffer, int count, long offset, long length, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            HttpResponseMessage? resp = null;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Put, uploadUrl) { Content = new ByteArrayContent(buffer, 0, count) };
                req.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + count - 1, length);
                resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    return (true, await JsonSerializer.DeserializeAsync(stream, Json.GraphDriveItem, ct).ConfigureAwait(false), length);
                }

                if (resp.StatusCode == HttpStatusCode.Accepted)
                {
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    var status = await JsonSerializer.DeserializeAsync(stream, Json.GraphUploadSession, ct).ConfigureAwait(false);
                    return (false, null, NextOffset(status) ?? offset + count);
                }

                if (!RetryPolicy.IsTransient(resp.StatusCode) && resp.StatusCode != HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
                }
            }
            catch (HttpRequestException) when (attempt < ChunkAttempts)
            {
                // Network error: retried below.
            }
            catch (JsonException ex)
            {
                throw new GraphServiceException("The upload session returned an invalid response.", ex);
            }
            finally
            {
                resp?.Dispose();
            }

            if (attempt >= ChunkAttempts)
            {
                throw new GraphServiceException(HttpStatusCode.ServiceUnavailable, "uploadFailed", "The file upload failed after several attempts.", null);
            }

            _logger.LogInformation("Upload chunk retry {Attempt}", attempt);
            await Task.Delay(ChunkRetryDelay * attempt, ct).ConfigureAwait(false);

            // Ask the session which bytes it still expects; if it already has this chunk, move on.
            using var statusReq = new HttpRequestMessage(HttpMethod.Get, uploadUrl);
            using var statusResp = await _http.SendAsync(statusReq, ct).ConfigureAwait(false);
            if (statusResp.IsSuccessStatusCode)
            {
                await using var s = await statusResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var status = await JsonSerializer.DeserializeAsync(s, Json.GraphUploadSession, ct).ConfigureAwait(false);
                if (NextOffset(status) is { } next && next > offset)
                {
                    return (false, null, next);
                }
            }
        }
    }

    /// <summary>Start of the first nextExpectedRanges entry ("12345-" or "12345-67890").</summary>
    internal static long? NextOffset(GraphUploadSession? session) =>
        session?.NextExpectedRanges is [var first, ..] && long.TryParse(first.Split('-')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>teams/{t}/channels/{c}/messages/{id}, or …/messages/{root}/replies/{id} for a reply.</summary>
    internal static string ChannelMessagePath(string teamId, string channelId, string messageId, string? rootId) =>
        rootId is null
            ? $"teams/{Esc(teamId)}/channels/{Esc(channelId)}/messages/{Esc(messageId)}"
            : $"teams/{Esc(teamId)}/channels/{Esc(channelId)}/messages/{Esc(rootId)}/replies/{Esc(messageId)}";

    /// <summary>
    /// Downloads bytes from a Graph URL (e.g. chatMessage hostedContents/$value). Only graph.microsoft.com is permitted.
    /// </summary>
    public async Task<(byte[] Bytes, string? ContentType)> DownloadGraphContentAsync(Uri absoluteUri, long maxBytes, CancellationToken ct)
    {
        if (!UrlPolicy.IsGraphUri(absoluteUri))
        {
            throw new ArgumentException("Only Microsoft Graph URLs can be downloaded with the user's token.", nameof(absoluteUri));
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, absoluteUri);
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        var bytes = await ReadLimitedAsync(resp, maxBytes, ct).ConfigureAwait(false);
        return (bytes, resp.Content.Headers.ContentType?.MediaType);
    }

    // ---------------- File preview (OneDrive / SharePoint items) ----------------

    /// <summary>
    /// Resolves a file's sharing/web URL to its drive item (<c>GET /shares/{id}/driveItem</c>, Files.Read.All for other people's files).
    /// Returns null when the URL is not an https link or points at a folder.
    /// </summary>
    public async Task<DriveItemInfo?> ResolveSharedItemAsync(string webUrl, CancellationToken ct)
    {
        if (FilePreviewPolicy.EncodeSharingUrl(webUrl) is not { } shareId)
        {
            return null;
        }

        var item = await GetAsync($"shares/{Esc(shareId)}/driveItem?$select=id,name,size,file,parentReference,webUrl", Json.GraphDriveItem, ct).ConfigureAwait(false);
        return item.File is null || item.ParentReference?.DriveId is not { Length: > 0 } driveId || item.Id.Length == 0
            ? null
            : new DriveItemInfo(driveId, item.Id, item.Name ?? "file", item.Size ?? 0, item.File.MimeType, item.WebUrl);
    }

    /// <summary>Downloads a drive item's bytes, or its PDF rendering (Office formats) with <paramref name="asPdf"/>.</summary>
    public Task<(byte[] Bytes, string? ContentType)> DownloadDriveItemAsync(DriveItemInfo item, bool asPdf, long maxBytes, CancellationToken ct) =>
        GetContentFollowingRedirectsAsync($"drives/{Esc(item.DriveId)}/items/{Esc(item.ItemId)}/content{(asPdf ? "?format=pdf" : string.Empty)}", maxBytes, ct);

    /// <summary>A drive item's thumbnail ("medium" or "large"), or null when it has none.</summary>
    public async Task<(byte[] Bytes, string? ContentType)?> GetThumbnailAsync(DriveItemInfo item, string size, long maxBytes, CancellationToken ct)
    {
        try
        {
            return await GetContentFollowingRedirectsAsync($"drives/{Esc(item.DriveId)}/items/{Esc(item.ItemId)}/thumbnails/0/{Esc(size)}/content", maxBytes, ct).ConfigureAwait(false);
        }
        catch (GraphServiceException ex) when (ex.IsNotFound)
        {
            return null;
        }
    }

    private const int MaxContentRedirects = 3;

    /// <summary>
    /// GETs Graph content that answers with a redirect to a pre-authenticated storage URL. Redirects are followed by hand (https only, no
    /// credentials in the URL, at most <see cref="MaxContentRedirects"/>); the auth handler never sends the token to a non-Graph host.
    /// </summary>
    private async Task<(byte[] Bytes, string? ContentType)> GetContentFollowingRedirectsAsync(string pathOrUrl, long maxBytes, CancellationToken ct)
    {
        Uri? target = null;
        for (var hop = 0; hop <= MaxContentRedirects; hop++)
        {
            using var req = target is null ? new HttpRequestMessage(HttpMethod.Get, pathOrUrl) : new HttpRequestMessage(HttpMethod.Get, target);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Redirect or HttpStatusCode.RedirectKeepVerb or HttpStatusCode.PermanentRedirect)
            {
                var baseUri = resp.RequestMessage?.RequestUri ?? new Uri(BaseUrl);
                target = resp.Headers.Location is { } loc ? (loc.IsAbsoluteUri ? loc : new Uri(baseUri, loc)) : null;
                if (target is null || target.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(target.UserInfo))
                {
                    throw new GraphServiceException(HttpStatusCode.BadGateway, "invalidRedirect", "The file redirect was not a safe https URL.", RequestIdOf(resp));
                }

                continue;
            }

            await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
            return (await ReadLimitedAsync(resp, maxBytes, ct).ConfigureAwait(false), resp.Content.Headers.ContentType?.MediaType);
        }

        throw new GraphServiceException(HttpStatusCode.BadGateway, "tooManyRedirects", "The file redirected too many times.", null);
    }

    // ---------------- Plumbing ----------------

    internal static string FormatTime(DateTimeOffset t) =>
        t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string Esc(string id) => Uri.EscapeDataString(id);

    /// <summary>hostedContents for inline images: temporaryId n (1-based) matches ../hostedContents/n/$value in the body.</summary>
    internal static List<HostedContentUpload>? ToHostedContents(OutgoingMessage m) =>
        m.Images.Count == 0
            ? null
            : m.Images.Select((img, i) => new HostedContentUpload
            {
                TemporaryId = (i + 1).ToString(CultureInfo.InvariantCulture),
                ContentBytes = Convert.ToBase64String(img.Bytes),
                ContentType = img.ContentType,
            }).ToList();

    /// <summary>Reference attachments for uploaded files (id matches &lt;attachment id&gt; in the body).</summary>
    internal static List<GraphChatMessageAttachment>? ToAttachments(OutgoingMessage m) =>
        m.Files.Count == 0
            ? null
            : m.Files.Select(f => new GraphChatMessageAttachment { Id = f.Id, ContentType = "reference", ContentUrl = f.ContentUrl, Name = f.Name }).ToList();

    private static List<GraphChatMessageMention>? ToMentions(OutgoingMessage m) =>
        m.Mentions.Count == 0
            ? null
            : m.Mentions.Select(x => new GraphChatMessageMention
            {
                Id = x.Id,
                MentionText = x.MentionText,
                Mentioned = new GraphMentionedIdentitySet
                {
                    User = new GraphIdentity { Id = x.UserId, DisplayName = x.DisplayName, UserIdentityType = "aadUser" },
                },
            }).ToList();

    private async Task<IReadOnlyList<T>> GetAllPagesAsync<T>(string path, JsonTypeInfo<GraphCollection<T>> type, int maxPages, CancellationToken ct)
    {
        var all = new List<T>();
        string? next = path;
        for (var page = 0; next is not null && page < maxPages; page++)
        {
            var result = await GetPageAsync(next, type, ct).ConfigureAwait(false);
            all.AddRange(result.Items);
            next = result.NextLink;
        }

        return all;
    }

    private async Task<GraphPage<T>> GetPageAsync<T>(string pathOrNextLink, JsonTypeInfo<GraphCollection<T>> type, CancellationToken ct)
    {
        var uri = ResolveUri(pathOrNextLink);
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        var col = await SendAsync(req, type, ct).ConfigureAwait(false);
        return new GraphPage<T>(col.Value, col.NextLink);
    }

    /// <summary>Relative paths resolve against v1.0; absolute nextLinks must be Graph URLs (prevents token leakage).</summary>
    private static Uri ResolveUri(string pathOrLink)
    {
        if (Uri.TryCreate(pathOrLink, UriKind.Absolute, out var abs) && abs.Scheme is "https" or "http")
        {
            if (!UrlPolicy.IsGraphUri(abs))
            {
                throw new GraphServiceException(HttpStatusCode.BadRequest, "invalidNextLink", "Pagination link does not point to Microsoft Graph.", null);
            }

            return abs;
        }

        return new Uri(pathOrLink, UriKind.Relative);
    }

    private async Task<T> GetAsync<T>(string path, JsonTypeInfo<T> type, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        return await SendAsync(req, type, ct).ConfigureAwait(false);
    }

    private async Task<TResp> PostAsync<TReq, TResp>(string path, TReq body, JsonTypeInfo<TReq> reqType, JsonTypeInfo<TResp> respType, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent(body, reqType) };
        return await SendAsync(req, respType, ct).ConfigureAwait(false);
    }

    private async Task PostNoContentAsync<TReq>(string path, TReq body, JsonTypeInfo<TReq> reqType, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent(body, reqType) };
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
    }

    private static ByteArrayContent JsonContent<T>(T body, JsonTypeInfo<T> type)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, type);
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return content;
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage req, JsonTypeInfo<T> type, CancellationToken ct)
    {
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(resp, ct).ConfigureAwait(false);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var result = await JsonSerializer.DeserializeAsync(stream, type, ct).ConfigureAwait(false);
        return result ?? throw new GraphServiceException(resp.StatusCode, "emptyResponse", "Microsoft Graph returned an empty response.", RequestIdOf(resp));
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.IsSuccessStatusCode)
        {
            return;
        }

        string? code = null;
        var message = $"Microsoft Graph returned {(int)resp.StatusCode} {resp.ReasonPhrase}.";
        try
        {
            var bytes = await ReadLimitedAsync(resp, 64 * 1024, ct).ConfigureAwait(false);
            if (bytes.Length > 0)
            {
                var err = JsonSerializer.Deserialize(bytes, Json.GraphError);
                code = err?.Error?.Code;
                if (!string.IsNullOrWhiteSpace(err?.Error?.Message))
                {
                    message = err.Error.Message!;
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON error body; keep the generic message.
        }

        var requestId = RequestIdOf(resp);
        var retryAfter = resp.Headers.RetryAfter?.Delta;

        // Log status/code/request id only — never bodies, tokens or message content.
        _logger.LogWarning("Graph error {Status} {Code} on {Path} (request-id {RequestId})",
            (int)resp.StatusCode, code, LogSafe.Path(resp.RequestMessage?.RequestUri), requestId);
        throw new GraphServiceException(resp.StatusCode, code, message, requestId, retryAfter);
    }

    private static string? RequestIdOf(HttpResponseMessage resp) =>
        resp.Headers.TryGetValues("request-id", out var v) ? v.FirstOrDefault() : null;

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage resp, long maxBytes, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength is { } len && len > maxBytes)
        {
            throw new GraphServiceException(HttpStatusCode.RequestEntityTooLarge, "contentTooLarge", "Content exceeds the allowed size.", RequestIdOf(resp));
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + read > maxBytes)
            {
                throw new GraphServiceException(HttpStatusCode.RequestEntityTooLarge, "contentTooLarge", "Content exceeds the allowed size.", RequestIdOf(resp));
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    internal static string Utf8(byte[] b) => Encoding.UTF8.GetString(b);
}
