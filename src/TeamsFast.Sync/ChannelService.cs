using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Html;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Graph.Dto;
using TeamsFast.Graph.Http;
using TeamsFast.Storage;

namespace TeamsFast.Sync;

public sealed class ChannelSyncOptions
{
    public TimeSpan ActiveIntervalForeground { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan ActiveIntervalBackground { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Posts fetched (with replies expanded) on each poll of the open channel. Busy threads bubble to the top.</summary>
    public int PollPageSize { get; init; } = 15;

    /// <summary>Posts fetched when a channel is opened for the first time in a session.</summary>
    public int InitialPageSize { get; init; } = 50;

    public int MaxReplyPages { get; init; } = 20;

    /// <summary>ChannelMember.Read.All is in the configured scopes. When false the member list is never requested (no 403 noise); @mentions fall back to plain text.</summary>
    public bool CanListMembers { get; init; } = true;
}

/// <summary>A new channel message that concerns the signed-in user (mention, or reply to their post).</summary>
public sealed record ChannelActivity(string TeamId, string ChannelId, string ConversationKey, string? RootId, string SenderName, string Preview);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(List<TeamInfo>))]
[JsonSerializable(typeof(List<ChannelInfo>))]
[JsonSerializable(typeof(Dictionary<string, DateTimeOffset>))]
internal sealed partial class ChannelJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Teams and channels (Graph v1.0, delegated). Channel lists only support <c>$top</c> (≤ 50) and <c>$expand=replies</c>,
/// sorted by the newest activity of each reply chain, and there is no delegated delta API. So the open channel is polled
/// from its first page (any thread with new activity moves there), history is paged through <c>@odata.nextLink</c>,
/// and an open thread is completed through the replies endpoint. Only one channel is polled at a time.
/// </summary>
public sealed class ChannelService : IAsyncDisposable
{
    private const string TeamsKey = "teams";
    private static readonly ChannelJsonContext Json = ChannelJsonContext.Default;
    private readonly GraphClient _graph;
    private readonly CacheDatabase _db;
    private readonly SyncIdentity _me;
    private readonly ChannelSyncOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly RetryPolicy _backoff = new() { BaseDelay = TimeSpan.FromSeconds(5), MaxDelay = TimeSpan.FromMinutes(5) };
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _signatures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingSend> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<ChatMember>> _members = new(StringComparer.Ordinal);
    private readonly HashSet<string> _baselined = new(StringComparer.Ordinal);
    private SemaphoreSlim _wake = new(0, int.MaxValue);
    private CancellationTokenSource? _activeCts;
    private Task? _activeLoop;
    private volatile bool _foreground = true;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _reactionsInFlight = new(StringComparer.Ordinal);

    public ChannelService(GraphClient graph, CacheDatabase db, SyncIdentity me, ChannelSyncOptions options, ILogger<ChannelService> logger, TimeProvider? time = null)
    {
        _graph = graph;
        _db = db;
        _me = me;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        Names = new UserNameResolver(graph, logger);
    }

    /// <summary>Looks up display names Graph left out of reactions.</summary>
    public UserNameResolver Names { get; }

    /// <summary>Raised from background threads; <see cref="MessagesUpdate.ChatId"/> is a <see cref="ConversationKey"/>.</summary>
    public event EventHandler<MessagesUpdate>? MessagesUpdated;

    /// <summary>A new message in the open channel mentions the user or replies to one of their posts.</summary>
    public event EventHandler<ChannelActivity>? Activity;

    /// <summary>The open channel could not be read (permission missing, channel deleted). Argument is a user-facing message.</summary>
    public event EventHandler<string>? ChannelUnavailable;

    public SyncIdentity Me => _me;

    public bool IsForeground
    {
        get => _foreground;
        set
        {
            if (_foreground != value)
            {
                _foreground = value;
                if (value)
                {
                    _wake.Release();
                }
            }
        }
    }

    // ---------------- Teams & channels ----------------

    public async Task<IReadOnlyList<TeamInfo>> LoadCachedTeamsAsync() =>
        Deserialize(await _db.GetValueAsync(TeamsKey, _cts.Token).ConfigureAwait(false), Json.ListTeamInfo) ?? [];

    public async Task<IReadOnlyList<TeamInfo>> RefreshTeamsAsync()
    {
        var teams = (await _graph.ListJoinedTeamsAsync(_cts.Token).ConfigureAwait(false))
            .Select(GraphMapper.ToTeam)
            .OrderBy(t => t.IsArchived)
            .ThenBy(t => t.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        await _db.SetValueAsync(TeamsKey, JsonSerializer.Serialize(teams, Json.ListTeamInfo), _cts.Token).ConfigureAwait(false);
        return teams;
    }

    public async Task<IReadOnlyList<ChannelInfo>> LoadCachedChannelsAsync(string teamId) =>
        Deserialize(await _db.GetValueAsync(ChannelsKey(teamId), _cts.Token).ConfigureAwait(false), Json.ListChannelInfo) ?? [];

    public async Task<IReadOnlyList<ChannelInfo>> RefreshChannelsAsync(string teamId)
    {
        var channels = SortChannels((await _graph.ListChannelsAsync(teamId, _cts.Token).ConfigureAwait(false))
            .Select(c => GraphMapper.ToChannel(c, teamId)));
        await _db.SetValueAsync(ChannelsKey(teamId), JsonSerializer.Serialize(channels, Json.ListChannelInfo), _cts.Token).ConfigureAwait(false);
        return channels;
    }

    /// <summary>General first, then by name — the order Teams uses.</summary>
    public static List<ChannelInfo> SortChannels(IEnumerable<ChannelInfo> channels) =>
        channels
            .OrderByDescending(c => c.IsGeneral)
            .ThenBy(c => c.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    /// <summary>When the user last opened each channel of a team (local only; Graph has no channel read state).</summary>
    public async Task<IReadOnlyDictionary<string, DateTimeOffset>> GetLastViewedAsync(string teamId) =>
        Deserialize(await _db.GetValueAsync(ViewedKey(teamId), _cts.Token).ConfigureAwait(false), Json.DictionaryStringDateTimeOffset)
        ?? new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

    public async Task MarkChannelViewedAsync(string teamId, string channelId)
    {
        var map = new Dictionary<string, DateTimeOffset>(await GetLastViewedAsync(teamId).ConfigureAwait(false), StringComparer.Ordinal)
        {
            [channelId] = _time.GetUtcNow(),
        };
        await _db.SetValueAsync(ViewedKey(teamId), JsonSerializer.Serialize(map, Json.DictionaryStringDateTimeOffset), _cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Newest post/reply time in a channel: one request for the most recently active thread (lists are sorted by
    /// reply-chain activity). Returns null if the channel is empty or unreadable.
    /// </summary>
    public async Task<DateTimeOffset?> GetLatestActivityAsync(string teamId, string channelId)
    {
        try
        {
            var page = await _graph.GetChannelMessagesAsync(teamId, channelId, 1, expandReplies: true, _cts.Token).ConfigureAwait(false);
            return page.Items
                .SelectMany(p => (p.Replies ?? []).Append(p))
                .Where(m => m.MessageType == "message" && m.DeletedDateTime is null && m.CreatedDateTime is not null)
                .Select(m => m.CreatedDateTime)
                .Max();
        }
        catch (GraphServiceException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<ChatMember>> GetMembersAsync(string teamId, string channelId)
    {
        if (!_options.CanListMembers)
        {
            return [];
        }

        var key = ConversationKey.ChannelPosts(teamId, channelId);
        lock (_gate)
        {
            if (_members.TryGetValue(key, out var cached))
            {
                return cached;
            }
        }

        IReadOnlyList<ChatMember> members;
        try
        {
            members = (await _graph.ListChannelMembersAsync(teamId, channelId, _cts.Token).ConfigureAwait(false))
                .Where(m => m.UserId is not null)
                .Select(m => new ChatMember(m.UserId, m.DisplayName ?? m.Email ?? "Unknown", m.Email))
                .ToList();
        }
        catch (GraphServiceException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            // ChannelMember.Read.All not granted: @mentions fall back to plain text.
            members = [];
        }

        lock (_gate)
        {
            _members[key] = members;
        }

        return members;
    }

    // ---------------- Posts ----------------

    public async Task<IReadOnlyList<ChatMessageItem>> LoadCachedPostsAsync(string teamId, string channelId, int limit)
    {
        var posts = await _db.LoadMessagesAsync(ConversationKey.ChannelPosts(teamId, channelId), limit, null, _cts.Token).ConfigureAwait(false);
        Remember(posts);
        return posts;
    }

    public async Task<bool> HasMoreHistoryAsync(string teamId, string channelId) =>
        !string.IsNullOrEmpty(await _db.GetValueAsync(NextLinkKey(teamId, channelId), _cts.Token).ConfigureAwait(false));

    /// <summary>Starts polling the open channel (null stops polling). The first poll runs immediately.</summary>
    public async Task SetActiveChannelAsync(string? teamId, string? channelId)
    {
        if (_activeCts is { } old)
        {
            await old.CancelAsync().ConfigureAwait(false);
            if (_activeLoop is not null)
            {
                try
                {
                    await _activeLoop.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }

            old.Dispose();
            _activeCts = null;
            _activeLoop = null;
        }

        if (teamId is null || channelId is null || _cts.IsCancellationRequested)
        {
            return;
        }

        _wake = new SemaphoreSlim(0, int.MaxValue);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _activeCts = cts;
        _activeLoop = Task.Run(() => PollLoopAsync(teamId, channelId, cts.Token));
    }

    /// <summary>Requests an immediate poll of the open channel (e.g. after sending).</summary>
    public void PollNow() => _wake.Release();

    /// <summary>Next page of channel history (pages are in reply-chain activity order, so posts of any age can arrive).</summary>
    public async Task<(IReadOnlyList<ChatMessageItem> Posts, bool HasMore)> LoadOlderPostsAsync(string teamId, string channelId)
    {
        var next = await _db.GetValueAsync(NextLinkKey(teamId, channelId), _cts.Token).ConfigureAwait(false);
        if (string.IsNullOrEmpty(next))
        {
            return ([], false);
        }

        var page = await _graph.GetMessagesPageAsync(next, _cts.Token).ConfigureAwait(false);
        var posts = await StorePageAsync(teamId, channelId, page.Items, notify: false).ConfigureAwait(false);
        await _db.SetValueAsync(NextLinkKey(teamId, channelId), page.NextLink ?? string.Empty, _cts.Token).ConfigureAwait(false);
        return (posts, page.NextLink is not null);
    }

    // ---------------- Threads ----------------

    /// <summary>Replies shown when a thread opens, and the size of each page loaded by scrolling up.</summary>
    public const int ThreadPageSize = 60;

    /// <summary>The newest <paramref name="limit"/> cached replies of a thread (chronological) and whether older ones are cached too.</summary>
    public Task<(IReadOnlyList<ChatMessageItem> Replies, bool HasMore)> LoadCachedThreadAsync(string teamId, string channelId, string rootId, int limit = ThreadPageSize) =>
        LoadRepliesPageAsync(ConversationKey.Thread(teamId, channelId, rootId), limit, null);

    /// <summary>The page of cached replies just before <paramref name="oldest"/> (a reply's creation time), and whether still older ones exist.</summary>
    public Task<(IReadOnlyList<ChatMessageItem> Replies, bool HasMore)> LoadOlderRepliesAsync(string teamId, string channelId, string rootId, DateTimeOffset oldest, int limit = ThreadPageSize) =>
        LoadRepliesPageAsync(ConversationKey.Thread(teamId, channelId, rootId), limit, oldest);

    public Task<ChatMessageItem?> GetCachedPostAsync(string teamId, string channelId, string rootId) =>
        _db.GetMessageAsync(ConversationKey.ChannelPosts(teamId, channelId), rootId, _cts.Token);

    /// <summary>Fetches every reply of a thread through the replies endpoint and updates the post's reply summary.</summary>
    public async Task RefreshThreadAsync(string teamId, string channelId, string rootId)
    {
        var key = ConversationKey.Thread(teamId, channelId, rootId);
        var all = new List<ChatMessageItem>();
        var page = await _graph.GetChannelRepliesAsync(teamId, channelId, rootId, GraphClient.MaxPageSize, _cts.Token).ConfigureAwait(false);
        var pages = 1;
        while (true)
        {
            all.AddRange(page.Items.Select(r => GraphMapper.ToChannelReply(r, teamId, channelId, rootId)));
            if (page.NextLink is null || pages >= _options.MaxReplyPages)
            {
                break;
            }

            page = await _graph.GetMessagesPageAsync(page.NextLink, _cts.Token).ConfigureAwait(false);
            pages++;
        }

        var changed = FilterChanged(all);
        if (changed.Count > 0)
        {
            await _db.UpsertMessagesAsync(changed, _cts.Token).ConfigureAwait(false);
            MessagesUpdated?.Invoke(this, new MessagesUpdate(key, changed, []));
        }

        if (await GetCachedPostAsync(teamId, channelId, rootId).ConfigureAwait(false) is { } root)
        {
            var summarized = GraphMapper.WithReplySummary(root, all, hasMore: page.NextLink is not null);
            await StoreAndPublishAsync([summarized]).ConfigureAwait(false);
        }
    }

    // ---------------- Sending & editing ----------------

    /// <summary>Optimistic new post. The local copy is kept in memory only (never re-sent automatically after a restart).</summary>
    public Task<ChatMessageItem> SendPostAsync(string teamId, string channelId, string text, IReadOnlyList<ComposerMention>? mentions, string? subject = null,
        IReadOnlyList<OutgoingImage>? images = null, IReadOnlyList<OutgoingFileReference>? files = null) =>
        SendLocalAsync(ConversationKey.ChannelPosts(teamId, channelId), OutgoingMessageBuilder.Build(text, mentions, null, images ?? [], files ?? []), subject);

    public Task<ChatMessageItem> SendReplyAsync(string teamId, string channelId, string rootId, string text, IReadOnlyList<ComposerMention>? mentions, ReplyQuote? quote,
        IReadOnlyList<OutgoingImage>? images = null, IReadOnlyList<OutgoingFileReference>? files = null) =>
        SendLocalAsync(ConversationKey.Thread(teamId, channelId, rootId), OutgoingMessageBuilder.Build(text, mentions, quote, images ?? [], files ?? []), null);

    /// <summary>
    /// Uploads a file into the channel's SharePoint folder (GET …/filesFolder, then upload into that drive item; renamed on conflict).
    /// Channel members already have access. Needs Files.ReadWrite.All (optional scope, admin consent).
    /// </summary>
    public async Task<OutgoingFileReference> UploadChannelFileAsync(string teamId, string channelId, string fileName, Stream content, long length, IProgress<long>? progress, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var name = AttachmentPolicy.UploadName(fileName);
        var folder = await _graph.GetChannelFilesFolderAsync(teamId, channelId, linked.Token).ConfigureAwait(false);
        var driveId = folder.ParentReference?.DriveId
            ?? throw new GraphServiceException(HttpStatusCode.BadGateway, "noDrive", "The channel's files folder has no drive.", null);
        var item = await _graph.UploadToFolderAsync(driveId, folder.Id, name, content, length, progress, linked.Token).ConfigureAwait(false);
        _logger.LogInformation("Channel file uploaded ({Size} bytes)", length);
        return new OutgoingFileReference(AttachmentPolicy.AttachmentIdFromETag(item.ETag), item.Name ?? name, item.WebUrl
            ?? throw new GraphServiceException(HttpStatusCode.BadGateway, "noWebUrl", "The uploaded file has no web URL.", null));
    }

    public Task RetryAsync(ChatMessageItem failed)
    {
        PendingSend? send;
        lock (_gate)
        {
            _pending.TryGetValue(failed.Id, out send);
        }

        if (send is null)
        {
            return Task.CompletedTask;
        }

        var pending = failed with { State = MessageState.Pending, ErrorMessage = null };
        MessagesUpdated?.Invoke(this, new MessagesUpdate(failed.ChatId, [pending], []));
        return Task.Run(() => SendCoreAsync(pending, send));
    }

    public Task DiscardAsync(ChatMessageItem local)
    {
        lock (_gate)
        {
            _pending.Remove(local.Id);
        }

        MessagesUpdated?.Invoke(this, new MessagesUpdate(local.ChatId, [], [local.Id]));
        return Task.CompletedTask;
    }

    public async Task EditAsync(ChatMessageItem message, string newText, IReadOnlyList<ComposerMention>? mentions)
    {
        var (teamId, channelId, rootId) = Parse(message.ChatId);
        var outgoing = OutgoingMessageBuilder.Build(newText, mentions);
        await _graph.UpdateChannelMessageAsync(teamId, channelId, message.Id, rootId, outgoing, _cts.Token).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        await StoreAndPublishAsync([message with
        {
            BodyContent = outgoing.Html,
            BodyContentType = "html",
            LastEditedAt = now,
            LastModifiedAt = now,
            Mentions = outgoing.Mentions.Select(m => new MessageMention(m.Id, m.MentionText, m.UserId)).ToList(),
        }]).ConfigureAwait(false);
    }

    public async Task DeleteAsync(ChatMessageItem message)
    {
        var (teamId, channelId, rootId) = Parse(message.ChatId);
        await _graph.SoftDeleteChannelMessageAsync(teamId, channelId, message.Id, rootId, _cts.Token).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        await StoreAndPublishAsync([message with { DeletedAt = now, LastModifiedAt = now, BodyContent = string.Empty, Reactions = [] }]).ConfigureAwait(false);
    }

    /// <summary>
    /// Toggles the user's reaction: stored and shown first, sent afterwards, restored when the request fails. A second toggle of the
    /// same reaction while the first is in flight is ignored.
    /// </summary>
    public async Task ToggleReactionAsync(ChatMessageItem message, string reaction)
    {
        var key = message.Id + "|" + ReactionKeys.Normalize(reaction);
        if (!_reactionsInFlight.TryAdd(key, 0))
        {
            return;
        }

        try
        {
            var (teamId, channelId, rootId) = Parse(message.ChatId);
            var reactions = ReactionKeys.Toggle(message.Reactions, reaction, _me.UserId, _me.DisplayName, _time.GetUtcNow(), out var nowMine);
            await StoreAndPublishAsync([message with { Reactions = reactions }]).ConfigureAwait(false);
            try
            {
                await _graph.SetChannelReactionAsync(teamId, channelId, message.Id, rootId, reaction, set: nowMine, _cts.Token).ConfigureAwait(false);
            }
            catch
            {
                await StoreAndPublishAsync([message]).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _reactionsInFlight.TryRemove(key, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await SetActiveChannelAsync(null, null).ConfigureAwait(false);
        await _cts.CancelAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    // ---------------- Polling ----------------

    private async Task PollLoopAsync(string teamId, string channelId, CancellationToken ct)
    {
        var failures = 0;
        var wake = _wake;
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                await PollOnceAsync(teamId, channelId, ct).ConfigureAwait(false);
                failures = 0;
                wait = _foreground ? _options.ActiveIntervalForeground : _options.ActiveIntervalBackground;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (GraphServiceException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Unauthorized)
            {
                _logger.LogWarning("Channel unavailable: {Status} {Code}", (int)ex.StatusCode, ex.Code);
                ChannelUnavailable?.Invoke(this, ex.StatusCode == HttpStatusCode.NotFound
                    ? "This channel no longer exists or you are no longer a member."
                    : "Reading channel messages needs the ChannelMessage.Read.All permission (add it to GRAPH_SCOPES and grant consent).");
                return;
            }
            catch (AuthenticationRequiredException)
            {
                wait = TimeSpan.FromMinutes(1); // the shell shows the sign-in banner (raised by the chat sync engine)
            }
            catch (Exception ex) when (SyncEngine.IsConnectivityFailure(ex))
            {
                failures++;
                wait = ex is GraphServiceException { RetryAfter: { } ra } ? ra : _backoff.ComputeBackoff(failures);
                _logger.LogInformation("Channel poll failed ({Kind}); retrying in {Delay}s", ex.GetType().Name, (int)wait.TotalSeconds);
            }
            catch (GraphServiceException ex)
            {
                failures++;
                wait = _backoff.ComputeBackoff(failures);
                _logger.LogWarning("Channel poll failed: {Status} {Code}", (int)ex.StatusCode, ex.Code);
            }

            try
            {
                using var delay = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var woke = wake.WaitAsync(delay.Token);
                await Task.WhenAny(Task.Delay(wait, _time, delay.Token), woke).ConfigureAwait(false);
                await delay.CancelAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    internal async Task PollOnceAsync(string teamId, string channelId, CancellationToken ct)
    {
        var key = ConversationKey.ChannelPosts(teamId, channelId);
        bool first;
        lock (_gate)
        {
            first = _baselined.Add(key);
        }

        var page = await _graph.GetChannelMessagesAsync(teamId, channelId, first ? _options.InitialPageSize : _options.PollPageSize, expandReplies: true, ct).ConfigureAwait(false);
        await StorePageAsync(teamId, channelId, page.Items, notify: !first).ConfigureAwait(false);
        if (first && await _db.GetValueAsync(NextLinkKey(teamId, channelId), ct).ConfigureAwait(false) is null)
        {
            await _db.SetValueAsync(NextLinkKey(teamId, channelId), page.NextLink ?? string.Empty, ct).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<ChatMessageItem>> StorePageAsync(string teamId, string channelId, IReadOnlyList<GraphChatMessage> page, bool notify)
    {
        var posts = new List<ChatMessageItem>();
        var replies = new List<ChatMessageItem>();
        foreach (var g in page)
        {
            var (post, postReplies) = GraphMapper.ToChannelPost(g, teamId, channelId);
            posts.Add(post);
            replies.AddRange(postReplies);
        }

        var changedPosts = FilterChanged(posts, out var newPosts);
        var changedReplies = FilterChanged(replies, out var newReplies);
        if (changedPosts.Count + changedReplies.Count > 0)
        {
            await _db.UpsertMessagesAsync(changedPosts.Concat(changedReplies), _cts.Token).ConfigureAwait(false);
        }

        if (changedPosts.Count > 0)
        {
            MessagesUpdated?.Invoke(this, new MessagesUpdate(ConversationKey.ChannelPosts(teamId, channelId), changedPosts, []));
        }

        foreach (var thread in changedReplies.GroupBy(r => r.ChatId))
        {
            MessagesUpdated?.Invoke(this, new MessagesUpdate(thread.Key, thread.ToList(), []));
        }

        if (notify)
        {
            var byId = posts.ToDictionary(p => p.Id, StringComparer.Ordinal);
            foreach (var m in newPosts.Concat(newReplies))
            {
                var root = m.ReplyToId is { } r && byId.TryGetValue(r, out var p) ? p : null;
                if (ConcernsMe(m, root))
                {
                    Activity?.Invoke(this, new ChannelActivity(
                        teamId, channelId, m.ChatId, m.ReplyToId, m.FromDisplayName ?? "Someone",
                        MessageSanitizer.ToPlainText(m.BodyContent, m.BodyContentType)));
                }
            }
        }

        return posts;
    }

    private bool ConcernsMe(ChatMessageItem m, ChatMessageItem? root) =>
        !string.Equals(m.FromUserId, _me.UserId, StringComparison.OrdinalIgnoreCase)
        && m.Kind == MessageKind.Message
        && !m.IsDeleted
        && (m.Mentions.Any(x => string.Equals(x.UserId, _me.UserId, StringComparison.OrdinalIgnoreCase))
            || (root is not null && string.Equals(root.FromUserId, _me.UserId, StringComparison.OrdinalIgnoreCase)));

    // ---------------- Helpers ----------------

    private async Task<ChatMessageItem> SendLocalAsync(string key, OutgoingMessage outgoing, string? subject)
    {
        var clientId = Guid.NewGuid().ToString("N");
        var now = _time.GetUtcNow();
        _ = ConversationKey.TryParse(key, out _, out _, out var rootId);
        var local = new ChatMessageItem
        {
            Id = ChatMessageItem.LocalId(clientId),
            ChatId = key,
            ClientId = clientId,
            Kind = MessageKind.Message,
            State = MessageState.Pending,
            ReplyToId = rootId,
            FromUserId = _me.UserId,
            FromDisplayName = _me.DisplayName,
            CreatedAt = now,
            LastModifiedAt = now,
            BodyContentType = "html",
            BodyContent = outgoing.Html,
            Subject = subject,
            Mentions = outgoing.Mentions.Select(m => new MessageMention(m.Id, m.MentionText, m.UserId)).ToList(),
        };
        var send = new PendingSend(outgoing, subject);
        lock (_gate)
        {
            _pending[local.Id] = send;
        }

        MessagesUpdated?.Invoke(this, new MessagesUpdate(key, [local], []));
        await Task.Run(() => SendCoreAsync(local, send)).ConfigureAwait(false);
        return local;
    }

    private async Task SendCoreAsync(ChatMessageItem local, PendingSend send)
    {
        var (teamId, channelId, rootId) = Parse(local.ChatId);
        try
        {
            ChatMessageItem server;
            if (rootId is null)
            {
                var created = await _graph.SendChannelMessageAsync(teamId, channelId, send.Message, send.Subject, _cts.Token).ConfigureAwait(false);
                server = GraphMapper.ToChannelPost(created, teamId, channelId).Post;
            }
            else
            {
                var created = await _graph.SendChannelReplyAsync(teamId, channelId, rootId, send.Message, _cts.Token).ConfigureAwait(false);
                server = GraphMapper.ToChannelReply(created, teamId, channelId, rootId);
            }

            lock (_gate)
            {
                _pending.Remove(local.Id);
                _signatures[SignatureKey(server)] = Signature(server);
            }

            await _db.UpsertMessagesAsync([server], _cts.Token).ConfigureAwait(false);
            MessagesUpdated?.Invoke(this, new MessagesUpdate(local.ChatId, [server], [local.Id]));

            if (rootId is not null && await GetCachedPostAsync(teamId, channelId, rootId).ConfigureAwait(false) is { } root)
            {
                await StoreAndPublishAsync([root with
                {
                    ReplyCount = root.ReplyCount + 1,
                    LastReplyAt = server.CreatedAt,
                }]).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or TaskCanceledException)
        {
            if (_cts.IsCancellationRequested)
            {
                return;
            }

            var reason = ex switch
            {
                GraphServiceException { StatusCode: HttpStatusCode.Forbidden } => "Not allowed (ChannelMessage.Send permission or channel moderation).",
                GraphServiceException g => g.Message,
                AuthenticationRequiredException => "Sign in again to send.",
                _ => "Network error.",
            };
            _logger.LogWarning("Channel send failed: {Kind}", ex.GetType().Name);
            MessagesUpdated?.Invoke(this, new MessagesUpdate(local.ChatId, [local with { State = MessageState.Failed, ErrorMessage = reason }], []));
        }
    }

    private async Task StoreAndPublishAsync(IReadOnlyList<ChatMessageItem> items)
    {
        lock (_gate)
        {
            foreach (var m in items)
            {
                _signatures[SignatureKey(m)] = Signature(m);
            }
        }

        await _db.UpsertMessagesAsync(items, _cts.Token).ConfigureAwait(false);
        foreach (var g in items.GroupBy(m => m.ChatId))
        {
            MessagesUpdated?.Invoke(this, new MessagesUpdate(g.Key, g.ToList(), []));
        }
    }

    private async Task<(IReadOnlyList<ChatMessageItem> Replies, bool HasMore)> LoadRepliesPageAsync(string key, int limit, DateTimeOffset? before)
    {
        // One extra row tells whether there is another page without a second query.
        var rows = await _db.LoadMessagesAsync(key, limit + 1, before, _cts.Token).ConfigureAwait(false);
        var hasMore = rows.Count > limit;
        IReadOnlyList<ChatMessageItem> replies = hasMore ? [.. rows.Skip(rows.Count - limit)] : rows;
        Remember(replies);
        return (replies, hasMore);
    }

    private void Remember(IEnumerable<ChatMessageItem> items)
    {
        lock (_gate)
        {
            foreach (var m in items)
            {
                _signatures[SignatureKey(m)] = Signature(m);
            }
        }
    }

    private List<ChatMessageItem> FilterChanged(IEnumerable<ChatMessageItem> items) => FilterChanged(items, out _);

    /// <summary>Returns items whose content changed since last seen; <paramref name="added"/> are the never-seen ones.</summary>
    private List<ChatMessageItem> FilterChanged(IEnumerable<ChatMessageItem> items, out List<ChatMessageItem> added)
    {
        var changed = new List<ChatMessageItem>();
        added = [];
        lock (_gate)
        {
            foreach (var m in items)
            {
                var k = SignatureKey(m);
                var sig = Signature(m);
                if (!_signatures.TryGetValue(k, out var old))
                {
                    added.Add(m);
                }
                else if (old == sig)
                {
                    continue;
                }

                _signatures[k] = sig;
                changed.Add(m);
            }
        }

        return changed;
    }

    /// <summary>The set of (reaction, user) pairs, not just their number: changing an emoji or swapping who reacted must be noticed.</summary>
    internal static string ReactionSignature(IReadOnlyList<MessageReaction> reactions) => reactions.Count == 0
        ? "0"
        : reactions.Count.ToString(CultureInfo.InvariantCulture) + ":" + string.Join(
            ',',
            reactions.Select(r => ReactionKeys.GroupKey(r) + "@" + (r.UserId ?? string.Empty).ToUpperInvariant()).Order(StringComparer.Ordinal));

    private static string SignatureKey(ChatMessageItem m) => m.ChatId + "\n" + m.Id;

    internal static string Signature(ChatMessageItem m) => string.Join(
        '|',
        m.LastModifiedAt.UtcTicks.ToString(CultureInfo.InvariantCulture),
        m.LastEditedAt?.UtcTicks.ToString(CultureInfo.InvariantCulture),
        m.DeletedAt is null ? "0" : "1",
        ReactionSignature(m.Reactions),
        m.ReplyCount.ToString(CultureInfo.InvariantCulture),
        m.HasMoreReplies ? "1" : "0",
        m.LastReplyAt?.UtcTicks.ToString(CultureInfo.InvariantCulture));

    private static (string TeamId, string ChannelId, string? RootId) Parse(string key) =>
        ConversationKey.TryParse(key, out var t, out var c, out var r)
            ? (t, c, r)
            : throw new ArgumentException("Not a channel conversation key.", nameof(key));

    private static string ChannelsKey(string teamId) => "channels|" + teamId;

    private static string ViewedKey(string teamId) => "viewed|" + teamId;

    private static string NextLinkKey(string teamId, string channelId) => "next|" + ConversationKey.ChannelPosts(teamId, channelId);

    private static T? Deserialize<T>(string? json, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
        where T : class
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, type);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record PendingSend(OutgoingMessage Message, string? Subject);
}
