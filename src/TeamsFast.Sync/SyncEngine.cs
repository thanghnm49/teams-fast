using System.Net;
using Microsoft.Extensions.Logging;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Html;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Graph.Http;
using TeamsFast.Storage;

namespace TeamsFast.Sync;

public sealed record SyncIdentity(string UserId, string DisplayName, string TenantId);

public sealed record MessagesUpdate(string ChatId, IReadOnlyList<ChatMessageItem> Upserted, IReadOnlyList<string> RemovedIds);

public sealed record ChatActivity(ChatSummary Chat, string SenderName, string Preview);

public sealed class SyncOptions
{
    public TimeSpan ChatListIntervalForeground { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan ChatListIntervalBackground { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan ActiveChatIntervalForeground { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ActiveChatIntervalBackground { get; init; } = TimeSpan.FromSeconds(30);
    public int InitialChatPages { get; init; } = 6;
    public int MaxCachedMessagesPerChat { get; init; } = 2000;
    public int MaxChangePages { get; init; } = 5;
    public TimeSpan CursorOverlap { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// Local-first synchronization: cache is served immediately, Graph changes are merged in the background.
/// Without the optional relay there is no push channel, so the engine polls with adaptive intervals
/// (fast only for the visible chat while the window is focused) and backs off on errors/throttling.
/// </summary>
public sealed partial class SyncEngine : IThrottlingObserver, IAsyncDisposable
{
    private readonly GraphClient _graph;
    private readonly CacheDatabase _db;
    private readonly SyncIdentity _me;
    private readonly SyncOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly RetryPolicy _backoff = new() { BaseDelay = TimeSpan.FromSeconds(2), MaxDelay = TimeSpan.FromMinutes(2) };
    private readonly Dictionary<string, ChatSummary> _chats = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly SemaphoreSlim _activeChatSync = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, OutgoingMessage> _pendingOutgoing = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _reactionsInFlight = new(StringComparer.Ordinal);
    private Task? _loop;
    private DateTimeOffset _nextChatList = DateTimeOffset.MinValue;
    private DateTimeOffset _nextActiveChat = DateTimeOffset.MinValue;
    private DateTimeOffset _throttledUntil = DateTimeOffset.MinValue;
    private bool _initialListDone;
    private int _consecutiveFailures;
    private volatile string? _activeChatId;
    private volatile bool _foreground = true;
    private volatile bool _windowVisible = true;

    public SyncEngine(GraphClient graph, CacheDatabase db, SyncIdentity me, SyncOptions options, ILogger<SyncEngine> logger, TimeProvider? time = null)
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

    public event EventHandler<IReadOnlyList<ChatSummary>>? ChatsUpdated;

    public event EventHandler<MessagesUpdate>? MessagesUpdated;

    public event EventHandler<ConnectionState>? ConnectionChanged;

    public event EventHandler<ChatActivity>? IncomingActivity;

    public event EventHandler<string?>? AuthenticationRequired;

    public ConnectionState State { get; private set; } = ConnectionState.Connecting;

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
                    _nextChatList = DateTimeOffset.MinValue;
                    _nextActiveChat = DateTimeOffset.MinValue;
                    Wake();
                }
            }
        }
    }

    /// <summary>
    /// False while the window is hidden to the tray (not merely inactive or behind another window). The open chat is not polled then; the chat
    /// list still is, so new messages keep raising <see cref="IncomingActivity"/>. Becoming visible polls the open chat at once.
    /// </summary>
    public bool IsWindowVisible
    {
        get => _windowVisible;
        set
        {
            if (_windowVisible != value)
            {
                _windowVisible = value;
                if (value)
                {
                    _nextActiveChat = DateTimeOffset.MinValue;
                    Wake();
                }
            }
        }
    }

    public string? ActiveChatId => _activeChatId;

    /// <summary>The open chat is polled only while the window is visible and its next poll is due.</summary>
    internal static bool ActiveChatDue(string? activeChatId, bool windowVisible, DateTimeOffset now, DateTimeOffset nextActiveChat) =>
        activeChatId is not null && windowVisible && now >= nextActiveChat;

    /// <summary>When the loop should wake next: the open chat's poll only counts while it is being polled.</summary>
    internal static DateTimeOffset NextWake(string? activeChatId, bool windowVisible, DateTimeOffset nextChatList, DateTimeOffset nextActiveChat) =>
        activeChatId is null || !windowVisible || nextChatList < nextActiveChat ? nextChatList : nextActiveChat;

    // ---------------- Lifecycle ----------------

    public async Task<IReadOnlyList<ChatSummary>> StartAsync()
    {
        var chats = await LoadCacheAsync().ConfigureAwait(false);
        _loop = Task.Run(() => RunAsync(_cts.Token));
        return chats;
    }

    /// <summary>Loads cached chats and marks interrupted sends as failed. Does not start background sync.</summary>
    internal async Task<IReadOnlyList<ChatSummary>> LoadCacheAsync()
    {
        var cached = await _db.LoadChatsAsync(_cts.Token).ConfigureAwait(false);
        var folders = await _db.LoadFoldersAsync(_cts.Token).ConfigureAwait(false);
        lock (_gate)
        {
            _folders = folders.Any(f => f.IsBuiltIn) ? [.. folders] : [.. _folders.Where(f => f.IsBuiltIn), .. folders];
            foreach (var c in cached)
            {
                _chats[c.Id] = c;
            }

            _initialListDone = cached.Count > 0;
        }

        await LoadLayoutAsync(folders, _cts.Token).ConfigureAwait(false);

        // Pending sends interrupted by a previous exit become Failed (uncertain); reconciliation may resolve them.
        var unconfirmed = await _db.LoadUnconfirmedAsync(_cts.Token).ConfigureAwait(false);
        var stale = unconfirmed.Where(m => m.State == MessageState.Pending)
            .Select(m => m with { State = MessageState.Failed, ErrorMessage = "Sending was interrupted. It may or may not have been delivered." })
            .ToList();
        if (stale.Count > 0)
        {
            await _db.UpsertMessagesAsync(stale, _cts.Token).ConfigureAwait(false);
        }

        return SortedChats();
    }

    public void Wake() => _wake.Release();

    /// <summary>Call after the user re-authenticated.</summary>
    public void ResumeAfterAuthentication()
    {
        _consecutiveFailures = 0;
        SetState(ConnectionState.Connecting);
        _nextChatList = DateTimeOffset.MinValue;
        _nextActiveChat = DateTimeOffset.MinValue;
        Wake();
    }

    public void OnThrottled(TimeSpan delay)
    {
        _throttledUntil = _time.GetUtcNow() + delay;
        SetState(ConnectionState.Throttled);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        _cts.Dispose();
        _wake.Dispose();
        _activeChatSync.Dispose();
    }

    // ---------------- Queries ----------------

    /// <summary>When true, <see cref="SortedChats"/> also returns chats the user hid (shown in a "Hidden" section).</summary>
    public bool IncludeHidden { get; set; }

    public IReadOnlyList<ChatSummary> SortedChats()
    {
        lock (_gate)
        {
            var rules = RuleResolver();
            return _chats.Values
                .Where(c => IncludeHidden || !c.IsHidden)
                .OrderByDescending(c => c.LastMessageAt ?? DateTimeOffset.MinValue)
                .Select(c => WithAutoFolder(c, rules))
                .ToList();
        }
    }

    /// <summary>The chat as the sidebar sees it (with the folder its rules pick, if any).</summary>
    public ChatSummary? GetChat(string chatId)
    {
        lock (_gate)
        {
            return _chats.TryGetValue(chatId, out var c) ? WithAutoFolder(c, RuleResolver()) : null;
        }
    }

    public Task<IReadOnlyList<ChatMessageItem>> LoadCachedMessagesAsync(string chatId, int limit) =>
        _db.LoadMessagesAsync(chatId, limit, null, _cts.Token);

    public async Task SetActiveChatAsync(string? chatId)
    {
        _activeChatId = chatId;
        _nextActiveChat = DateTimeOffset.MinValue;
        Wake();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>Loads older history: cache first, then Graph ($filter=createdDateTime lt oldest).</summary>
    public async Task<(IReadOnlyList<ChatMessageItem> Messages, bool HasMore)> LoadOlderAsync(string chatId, DateTimeOffset oldest, int pageSize = GraphClient.MaxPageSize)
    {
        var cached = await _db.LoadMessagesAsync(chatId, pageSize, oldest, _cts.Token).ConfigureAwait(false);
        if (cached.Count >= pageSize)
        {
            return (cached, true);
        }

        var state = await _db.GetSyncStateAsync(chatId, _cts.Token).ConfigureAwait(false);
        if (!state.HasMoreHistory && cached.Count > 0)
        {
            return (cached, false);
        }

        var before = cached.Count > 0 ? cached[0].CreatedAt : oldest;
        var page = await _graph.GetMessagesBeforeAsync(chatId, before, pageSize, _cts.Token).ConfigureAwait(false);
        var fetched = page.Items.Select(m => GraphMapper.ToMessage(m, chatId)).ToList();
        await _db.UpsertMessagesAsync(fetched, _cts.Token).ConfigureAwait(false);
        var hasMore = page.NextLink is not null || fetched.Count >= pageSize;
        var oldestLoaded = fetched.Count > 0 ? fetched.Min(m => m.CreatedAt) : state.OldestLoaded;
        await _db.SetSyncStateAsync(chatId, state with { HasMoreHistory = hasMore, OldestLoaded = oldestLoaded }, _cts.Token).ConfigureAwait(false);

        var merged = cached.Concat(fetched)
            .GroupBy(m => m.Id)
            .Select(g => g.OrderByDescending(x => x.LastModifiedAt).First())
            .OrderBy(m => m.CreatedAt)
            .ToList();
        return (merged, hasMore);
    }

    // ---------------- Commands ----------------

    /// <summary>Optimistic send. The local message is shown immediately and replaced by the server copy on success.</summary>
    public async Task<ChatMessageItem> SendAsync(string chatId, string text, IReadOnlyList<ComposerMention>? mentions, ReplyQuote? reply,
        IReadOnlyList<OutgoingImage>? images = null, IReadOnlyList<OutgoingFileReference>? files = null)
    {
        var outgoing = OutgoingMessageBuilder.Build(text, mentions, reply, images ?? [], files ?? []);
        var clientId = Guid.NewGuid().ToString("N");
        var now = _time.GetUtcNow();
        var local = new ChatMessageItem
        {
            Id = ChatMessageItem.LocalId(clientId),
            ChatId = chatId,
            ClientId = clientId,
            Kind = MessageKind.Message,
            State = MessageState.Pending,
            FromUserId = _me.UserId,
            FromDisplayName = _me.DisplayName,
            CreatedAt = now,
            LastModifiedAt = now,
            BodyContentType = "html",
            BodyContent = outgoing.Html,
            Mentions = outgoing.Mentions.Select(m => new MessageMention(m.Id, m.MentionText, m.UserId)).ToList(),
        };

        if (outgoing.HasAttachments)
        {
            // Image bytes and attachment references live in memory only, so a failed send can be retried in this session.
            _pendingOutgoing[local.Id] = outgoing;
        }

        await _db.UpsertMessagesAsync([local], _cts.Token).ConfigureAwait(false);
        MessagesUpdated?.Invoke(this, new MessagesUpdate(chatId, [local], []));
        _ = Task.Run(() => SendCoreAsync(local, outgoing));
        return local;
    }

    public async Task RetrySendAsync(ChatMessageItem failed)
    {
        if (!failed.IsLocal)
        {
            return;
        }

        var pending = failed with { State = MessageState.Pending, ErrorMessage = null };
        await _db.UpsertMessagesAsync([pending], _cts.Token).ConfigureAwait(false);
        MessagesUpdated?.Invoke(this, new MessagesUpdate(failed.ChatId, [pending], []));
        var mentions = failed.Mentions.Select(m => new OutgoingMention(m.Id, m.Text, m.UserId ?? string.Empty, m.Text)).ToList();
        var outgoing = _pendingOutgoing.TryGetValue(failed.Id, out var kept) ? kept : new OutgoingMessage(failed.BodyContent, mentions);
        _ = Task.Run(() => SendCoreAsync(pending, outgoing));
    }

    public async Task DiscardLocalAsync(ChatMessageItem local)
    {
        if (!local.IsLocal)
        {
            return;
        }

        _pendingOutgoing.TryRemove(local.Id, out _);
        await _db.DeleteMessageAsync(local.ChatId, local.Id, _cts.Token).ConfigureAwait(false);
        MessagesUpdated?.Invoke(this, new MessagesUpdate(local.ChatId, [], [local.Id]));
    }

    /// <summary>
    /// Uploads a chat attachment to the user's OneDrive ("Microsoft Teams Chat Files", renamed on conflict) and grants the other chat
    /// members read access (invite without email), as Teams does. Returns the reference attachment to send. Files.ReadWrite.
    /// </summary>
    public async Task<OutgoingFileReference> UploadChatFileAsync(string chatId, string fileName, Stream content, long length, IProgress<long>? progress, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var name = AttachmentPolicy.UploadName(fileName);
        var item = await _graph.UploadChatFileAsync(name, content, length, progress, linked.Token).ConfigureAwait(false);
        var members = (GetChat(chatId)?.Members ?? [])
            .Select(m => m.UserId)
            .OfType<string>()
            .Where(id => !string.Equals(id, _me.UserId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (members.Count > 0 && item.ParentReference?.DriveId is { } driveId)
        {
            await _graph.GrantReadAccessAsync(driveId, item.Id, members, linked.Token).ConfigureAwait(false);
        }

        _logger.LogInformation("Chat file uploaded ({Size} bytes, shared with {Count} members)", length, members.Count);
        return new OutgoingFileReference(AttachmentPolicy.AttachmentIdFromETag(item.ETag), item.Name ?? name, item.WebUrl
            ?? throw new GraphServiceException(System.Net.HttpStatusCode.BadGateway, "noWebUrl", "The uploaded file has no web URL.", null));
    }

    public async Task EditAsync(ChatMessageItem message, string newText, IReadOnlyList<ComposerMention>? mentions)
    {
        var outgoing = OutgoingMessageBuilder.Build(newText, mentions);
        await _graph.UpdateMessageAsync(message.ChatId, message.Id, outgoing, _cts.Token).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var updated = message with
        {
            BodyContent = outgoing.Html,
            BodyContentType = "html",
            LastEditedAt = now,
            LastModifiedAt = now,
            Mentions = outgoing.Mentions.Select(m => new MessageMention(m.Id, m.MentionText, m.UserId)).ToList(),
        };
        await _db.UpsertMessagesAsync([updated], _cts.Token).ConfigureAwait(false);
        MessagesUpdated?.Invoke(this, new MessagesUpdate(message.ChatId, [updated], []));
    }

    public async Task DeleteAsync(ChatMessageItem message)
    {
        await _graph.SoftDeleteMessageAsync(_me.UserId, message.ChatId, message.Id, _cts.Token).ConfigureAwait(false);
        var now = _time.GetUtcNow();
        var updated = message with { DeletedAt = now, LastModifiedAt = now, BodyContent = string.Empty, Reactions = [] };
        await _db.UpsertMessagesAsync([updated], _cts.Token).ConfigureAwait(false);
        MessagesUpdated?.Invoke(this, new MessagesUpdate(message.ChatId, [updated], []));
    }

    /// <summary>
    /// Toggles the user's reaction. The change is stored and shown first and sent afterwards; a failed request restores the previous
    /// reactions and rethrows. A second toggle of the same reaction while the first is in flight is ignored (a fast double click
    /// would otherwise add the reaction twice, or remove it again before the server saw it).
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
            var reactions = ReactionKeys.Toggle(message.Reactions, reaction, _me.UserId, _me.DisplayName, _time.GetUtcNow(), out var nowMine);
            await _db.UpsertMessagesAsync([message with { Reactions = reactions }], _cts.Token).ConfigureAwait(false);
            MessagesUpdated?.Invoke(this, new MessagesUpdate(message.ChatId, [message with { Reactions = reactions }], []));
            try
            {
                if (nowMine)
                {
                    await _graph.SetReactionAsync(message.ChatId, message.Id, reaction, _cts.Token).ConfigureAwait(false);
                }
                else
                {
                    await _graph.UnsetReactionAsync(message.ChatId, message.Id, reaction, _cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                await _db.UpsertMessagesAsync([message], CancellationToken.None).ConfigureAwait(false);
                MessagesUpdated?.Invoke(this, new MessagesUpdate(message.ChatId, [message], []));
                throw;
            }
        }
        finally
        {
            _reactionsInFlight.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// Marks the chat read up to its newest message. The newest message is the later of the chat summary's and the newest one in the
    /// local cache: the chat list lags behind the open chat's own sync, and trusting it alone skipped the call (the chat stayed unread).
    /// </summary>
    public async Task MarkReadAsync(string chatId)
    {
        var chat = GetChat(chatId);
        if (chat is null)
        {
            return;
        }

        var newest = (await _db.LoadMessagesAsync(chatId, 8, null, _cts.Token).ConfigureAwait(false))
            .LastOrDefault(m => !m.IsLocal && m.Kind == MessageKind.Message);
        if (newest is not null && newest.CreatedAt > (chat.LastMessageAt ?? DateTimeOffset.MinValue))
        {
            chat = WithNewestMessage(chat, newest);
        }

        if (!chat.IsUnread(_me.UserId))
        {
            return;
        }

        await _graph.MarkChatReadAsync(chatId, _me.UserId, _me.TenantId, _cts.Token).ConfigureAwait(false);
        await StoreChatsAsync([chat with { LastReadAt = chat.LastMessageAt }]).ConfigureAwait(false);
    }

    /// <summary>The summary with its "last message" fields taken from a message the chat list has not reported yet.</summary>
    internal static ChatSummary WithNewestMessage(ChatSummary chat, ChatMessageItem message) => chat with
    {
        LastMessageId = message.Id,
        LastMessageAt = message.CreatedAt,
        LastMessageFromId = message.FromUserId,
        LastMessageFromName = message.FromDisplayName,
        LastMessagePreview = message.IsDeleted
            ? "This message has been deleted."
            : Preview(MessageSanitizer.ToPlainText(message.BodyContent, message.BodyContentType)),
    };

    private static string Preview(string text) => text.Length <= 160 ? text : text[..160] + "…";

    /// <summary>Hides or unhides a chat for the signed-in user on the server (all their devices), then updates the cache.</summary>
    public async Task SetHiddenAsync(string chatId, bool hidden)
    {
        var chat = GetChat(chatId);
        if (chat is null || chat.IsHidden == hidden)
        {
            return;
        }

        await _graph.SetChatHiddenAsync(chatId, _me.UserId, _me.TenantId, hidden, _cts.Token).ConfigureAwait(false);
        await StoreChatsAsync([chat with { IsHidden = hidden }]).ConfigureAwait(false);
    }

    /// <summary>Re-raises <see cref="ChatsUpdated"/>, e.g. after <see cref="IncludeHidden"/> changed.</summary>
    public void RefreshChatList() => ChatsUpdated?.Invoke(this, SortedChats());

    public async Task<ChatSummary> CreateChatAsync(IReadOnlyCollection<string> userIds, string? topic)
    {
        var created = await _graph.CreateChatAsync(_me.UserId, userIds, topic, _cts.Token).ConfigureAwait(false);
        var full = created.Members is { Count: > 0 } ? created : await _graph.GetChatAsync(created.Id, _cts.Token).ConfigureAwait(false);
        var chat = GraphMapper.ToChat(full, GetChat(full.Id));
        if (chat.LastMessageAt is null)
        {
            chat = chat with { LastMessageAt = _time.GetUtcNow() };
        }

        await StoreChatsAsync([chat]).ConfigureAwait(false);
        return chat;
    }

    // ---------------- Loop ----------------

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                if (State == ConnectionState.AuthenticationRequired)
                {
                    await _wake.WaitAsync(ct).ConfigureAwait(false);
                    continue;
                }

                var now = _time.GetUtcNow();
                if (now < _throttledUntil)
                {
                    wait = _throttledUntil - now;
                }
                else
                {
                    if (now >= _nextChatList)
                    {
                        await SyncChatListAsync(ct).ConfigureAwait(false);
                        _nextChatList = _time.GetUtcNow() + (_foreground ? _options.ChatListIntervalForeground : _options.ChatListIntervalBackground);
                    }

                    if (_activeChatId is { } active && ActiveChatDue(active, _windowVisible, _time.GetUtcNow(), _nextActiveChat))
                    {
                        await SyncChatMessagesAsync(active, ct).ConfigureAwait(false);
                        _nextActiveChat = _time.GetUtcNow() + (_foreground ? _options.ActiveChatIntervalForeground : _options.ActiveChatIntervalBackground);
                    }

                    _consecutiveFailures = 0;
                    SetState(ConnectionState.Online);
                    var next = NextWake(_activeChatId, _windowVisible, _nextChatList, _nextActiveChat);
                    wait = next - _time.GetUtcNow();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (AuthenticationRequiredException ex)
            {
                SetState(ConnectionState.AuthenticationRequired);
                AuthenticationRequired?.Invoke(this, ex.Claims);
                continue;
            }
            catch (Exception ex) when (IsConnectivityFailure(ex))
            {
                _consecutiveFailures++;
                wait = ex is GraphServiceException { RetryAfter: { } ra } ? ra : _backoff.ComputeBackoff(_consecutiveFailures);
                SetState(ex is GraphServiceException { IsThrottled: true } ? ConnectionState.Throttled : ConnectionState.Offline);
                _logger.LogInformation("Sync paused ({Kind}); retrying in {Delay}s", ex.GetType().Name, (int)wait.TotalSeconds);
            }
            catch (GraphServiceException ex)
            {
                // Non-transient (403/404/400): don't hammer the endpoint; continue with normal cadence.
                _logger.LogWarning("Sync request failed: {Status} {Code}", (int)ex.StatusCode, ex.Code);
                if (ex.IsNotFound && _activeChatId is { } a)
                {
                    _nextActiveChat = _time.GetUtcNow() + TimeSpan.FromMinutes(1);
                    _logger.LogInformation("Active chat not found; reduced polling. Chat={ChatHash}", a.GetHashCode());
                }

                wait = TimeSpan.FromSeconds(30);
                _nextChatList = _time.GetUtcNow() + wait;
            }

            if (wait < TimeSpan.FromMilliseconds(200))
            {
                wait = TimeSpan.FromMilliseconds(200);
            }

            await _wake.WaitAsync(wait, ct).ConfigureAwait(false);
        }
    }

    internal static bool HasMeaningfulChange(ChatSummary a, ChatSummary b) =>
        a.LastMessageId != b.LastMessageId
        || a.LastMessageAt != b.LastMessageAt
        || a.LastReadAt != b.LastReadAt
        || a.LastMessagePreview != b.LastMessagePreview
        || a.Topic != b.Topic
        || a.IsHidden != b.IsHidden
        || a.MeetingJoinUrl != b.MeetingJoinUrl
        || !a.Members.Select(m => m.UserId + "|" + m.DisplayName).SequenceEqual(b.Members.Select(m => m.UserId + "|" + m.DisplayName));

    internal static bool IsConnectivityFailure(Exception ex) =>
        ex is HttpRequestException
        || (ex is TaskCanceledException tce && tce.InnerException is TimeoutException)
        || (ex is GraphServiceException g && g.IsTransient);

    internal async Task SyncChatListAsync(CancellationToken ct)
    {
        var maxPages = _initialListDone ? 1 : _options.InitialChatPages;
        string? next = null;
        var fetched = new List<Graph.Dto.GraphChat>();
        for (var i = 0; i < maxPages; i++)
        {
            var page = await _graph.ListChatsAsync(next, GraphClient.MaxPageSize, ct).ConfigureAwait(false);
            fetched.AddRange(page.Items);
            next = page.NextLink;
            if (next is null)
            {
                break;
            }
        }

        var changed = new List<ChatSummary>();
        var activities = new List<ChatActivity>();
        var activeHasNews = false;
        lock (_gate)
        {
            foreach (var g in fetched)
            {
                _chats.TryGetValue(g.Id, out var existing);
                var mapped = GraphMapper.ToChat(g, existing);
                if (existing is null)
                {
                    mapped = WithPendingFolder(mapped);
                }
                if (existing is not null && !HasMeaningfulChange(existing, mapped))
                {
                    continue;
                }

                changed.Add(mapped);
                var isNewMessage = mapped.LastMessageId is not null && mapped.LastMessageId != existing?.LastMessageId;
                if (isNewMessage && g.Id == _activeChatId)
                {
                    activeHasNews = true;
                }

                // A chat first seen after the initial list (someone just started it) also counts, but only when its message is fresh:
                // an old chat scrolling into the first page must not toast.
                var isFresh = existing is not null || mapped.LastMessageAt >= _time.GetUtcNow().AddMinutes(-10);
                if (isNewMessage && _initialListDone && isFresh
                    && !string.Equals(mapped.LastMessageFromId, _me.UserId, StringComparison.OrdinalIgnoreCase)
                    && mapped.IsUnread(_me.UserId))
                {
                    activities.Add(new ChatActivity(mapped, mapped.LastMessageFromName ?? "New message", mapped.LastMessagePreview ?? string.Empty));
                }

                _chats[g.Id] = mapped;
            }

            _initialListDone = true;
        }

        if (changed.Count > 0)
        {
            await _db.UpsertChatsAsync(changed, ct).ConfigureAwait(false);
            ChatsUpdated?.Invoke(this, SortedChats());
        }

        foreach (var a in activities)
        {
            IncomingActivity?.Invoke(this, a);
        }

        if (activeHasNews)
        {
            _nextActiveChat = DateTimeOffset.MinValue;
        }
    }

    internal async Task SyncChatMessagesAsync(string chatId, CancellationToken ct)
    {
        await _activeChatSync.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var state = await _db.GetSyncStateAsync(chatId, ct).ConfigureAwait(false);
            var upserts = new List<ChatMessageItem>();
            bool? hasMore = null;
            if (state.Cursor is null)
            {
                var page = await _graph.GetLatestMessagesAsync(chatId, GraphClient.MaxPageSize, ct).ConfigureAwait(false);
                upserts.AddRange(page.Items.Select(m => GraphMapper.ToMessage(m, chatId)));
                hasMore = page.NextLink is not null;
            }
            else
            {
                var since = state.Cursor.Value - _options.CursorOverlap;
                var page = await _graph.GetMessagesModifiedSinceAsync(chatId, since, GraphClient.MaxPageSize, ct).ConfigureAwait(false);
                upserts.AddRange(page.Items.Select(m => GraphMapper.ToMessage(m, chatId)));
                for (var i = 1; i < _options.MaxChangePages && page.NextLink is not null; i++)
                {
                    page = await _graph.GetMessagesPageAsync(page.NextLink, ct).ConfigureAwait(false);
                    upserts.AddRange(page.Items.Select(m => GraphMapper.ToMessage(m, chatId)));
                }
            }

            // The cursor overlap returns the newest message(s) again on every poll: keep only what differs from the cache.
            var changed = await DropUnchangedAsync(chatId, upserts, ct).ConfigureAwait(false);
            var removed = await ReconcileLocalAsync(chatId, changed, ct).ConfigureAwait(false);
            if (changed.Count > 0)
            {
                await _db.UpsertMessagesAsync(changed, ct).ConfigureAwait(false);
            }

            var cursor = upserts.Count > 0 ? upserts.Max(m => m.LastModifiedAt) : state.Cursor;
            if (state.Cursor is not null && cursor < state.Cursor)
            {
                cursor = state.Cursor;
            }

            var oldest = state.OldestLoaded;
            if (upserts.Count > 0)
            {
                var min = upserts.Min(m => m.CreatedAt);
                oldest = oldest is null || min < oldest ? min : oldest;
            }

            // Ensure a chats row exists so sync state can be persisted.
            if (state.Cursor is null && GetChat(chatId) is { } chat)
            {
                await _db.UpsertChatsAsync([chat], ct).ConfigureAwait(false);
            }

            var newState = new ChatSyncState(cursor ?? _time.GetUtcNow(), hasMore ?? state.HasMoreHistory, oldest);
            if (newState != state)
            {
                await _db.SetSyncStateAsync(chatId, newState, ct).ConfigureAwait(false);
            }

            if (changed.Count > 0 || removed.Count > 0)
            {
                MessagesUpdated?.Invoke(this, new MessagesUpdate(chatId, changed, removed));
                await _db.PruneAsync(chatId, _options.MaxCachedMessagesPerChat, ct).ConfigureAwait(false);
                await UpdateSummaryFromMessagesAsync(chatId, changed).ConfigureAwait(false);
            }
        }
        finally
        {
            _activeChatSync.Release();
        }
    }

    /// <summary>
    /// The messages of a poll that are not already cached as they are (new, edited, deleted, reacted to, state changed). A copy older than
    /// the cached one is dropped too, as the cache would refuse it anyway.
    /// </summary>
    private async Task<List<ChatMessageItem>> DropUnchangedAsync(string chatId, List<ChatMessageItem> fetched, CancellationToken ct)
    {
        if (fetched.Count == 0)
        {
            return fetched;
        }

        var cached = await _db.GetMessagesAsync(chatId, fetched.Select(m => m.Id).ToList(), ct).ConfigureAwait(false);
        return fetched.Where(m => !cached.TryGetValue(m.Id, out var old)
            || (!old.ContentEquals(m) && (m.LastModifiedAt >= old.LastModifiedAt || m.State != old.State))).ToList();
    }

    /// <summary>
    /// The chat list only learns about a new message at its next poll (15 s). When the open chat's own sync sees a message newer than
    /// the summary, the summary (preview, sender, time) is updated at once and announced, so the sidebar, unread state and toasts do not lag.
    /// </summary>
    private async Task UpdateSummaryFromMessagesAsync(string chatId, IReadOnlyList<ChatMessageItem> upserts)
    {
        var newest = upserts
            .Where(m => !m.IsLocal && m.Kind == MessageKind.Message && m.State == MessageState.Sent)
            .OrderBy(m => m.CreatedAt)
            .LastOrDefault();
        var chat = GetChat(chatId);
        if (newest is null || chat is null || newest.CreatedAt <= (chat.LastMessageAt ?? DateTimeOffset.MinValue))
        {
            return;
        }

        var updated = WithNewestMessage(chat, newest);
        var fromMe = string.Equals(newest.FromUserId, _me.UserId, StringComparison.OrdinalIgnoreCase);
        if (fromMe)
        {
            updated = updated with { LastReadAt = GraphMapper.MaxDate(chat.LastReadAt, newest.CreatedAt) };
        }

        await StoreChatsAsync([updated]).ConfigureAwait(false);
        if (!fromMe && _initialListDone && updated.IsUnread(_me.UserId))
        {
            IncomingActivity?.Invoke(this, new ChatActivity(updated, updated.LastMessageFromName ?? "New message", updated.LastMessagePreview ?? string.Empty));
        }
    }

    /// <summary>
    /// Resolves "uncertain" failed local messages whose send actually succeeded (e.g. response lost):
    /// a server message from me with the same plain text within ±2 minutes replaces the local copy.
    /// </summary>
    internal async Task<List<string>> ReconcileLocalAsync(string chatId, IReadOnlyList<ChatMessageItem> serverMessages, CancellationToken ct)
    {
        var removed = new List<string>();
        var mine = serverMessages.Where(m => string.Equals(m.FromUserId, _me.UserId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (mine.Count == 0)
        {
            return removed;
        }

        var locals = (await _db.LoadUnconfirmedAsync(ct).ConfigureAwait(false))
            .Where(l => l.ChatId == chatId && l.State == MessageState.Failed)
            .ToList();
        foreach (var local in locals)
        {
            var text = MessageSanitizer.ToPlainText(local.BodyContent, local.BodyContentType);
            var match = mine.FirstOrDefault(s =>
                (s.CreatedAt - local.CreatedAt).Duration() < TimeSpan.FromMinutes(2)
                && MessageSanitizer.ToPlainText(s.BodyContent, s.BodyContentType) == text);
            if (match is not null)
            {
                await _db.DeleteMessageAsync(chatId, local.Id, ct).ConfigureAwait(false);
                removed.Add(local.Id);
            }
        }

        return removed;
    }

    private async Task SendCoreAsync(ChatMessageItem local, OutgoingMessage outgoing)
    {
        try
        {
            var sent = await _graph.SendMessageAsync(local.ChatId, outgoing, null, _cts.Token).ConfigureAwait(false);
            var server = GraphMapper.ToMessage(sent, local.ChatId) with { ClientId = local.ClientId };
            _pendingOutgoing.TryRemove(local.Id, out _);
            await _db.DeleteMessageAsync(local.ChatId, local.Id, _cts.Token).ConfigureAwait(false);
            await _db.UpsertMessagesAsync([server], _cts.Token).ConfigureAwait(false);
            MessagesUpdated?.Invoke(this, new MessagesUpdate(local.ChatId, [server], [local.Id]));

            if (GetChat(local.ChatId) is { } chat)
            {
                await StoreChatsAsync([chat with
                {
                    LastMessageId = server.Id,
                    LastMessageAt = server.CreatedAt,
                    LastMessageFromId = _me.UserId,
                    LastMessageFromName = _me.DisplayName,
                    LastMessagePreview = MessageSanitizer.ToPlainText(server.BodyContent, server.BodyContentType),
                    LastReadAt = server.CreatedAt,
                }]).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
            // Shutting down: the message stays Pending and becomes Failed on next start.
        }
        catch (Exception ex)
        {
            var message = ex switch
            {
                AuthenticationRequiredException => "Sign-in required. Sign in again, then retry.",
                GraphServiceException { StatusCode: HttpStatusCode.Forbidden } => "You don't have permission to send to this chat.",
                GraphServiceException g => g.Message,
                HttpRequestException => "Network unavailable. The message was not sent.",
                TaskCanceledException => "The request timed out. It may or may not have been delivered.",
                _ => "The message could not be sent.",
            };
            _logger.LogWarning("Send failed: {Kind}", ex.GetType().Name);
            var failed = local with { State = MessageState.Failed, ErrorMessage = message };
            try
            {
                await _db.UpsertMessagesAsync([failed]).ConfigureAwait(false);
            }
            catch (Microsoft.Data.Sqlite.SqliteException dbEx)
            {
                _logger.LogError(dbEx, "Failed to persist failed message state");
            }

            MessagesUpdated?.Invoke(this, new MessagesUpdate(local.ChatId, [failed], []));
            if (ex is AuthenticationRequiredException auth)
            {
                SetState(ConnectionState.AuthenticationRequired);
                AuthenticationRequired?.Invoke(this, auth.Claims);
            }
        }
    }

    private async Task StoreChatsAsync(IReadOnlyList<ChatSummary> chats)
    {
        lock (_gate)
        {
            foreach (var c in chats)
            {
                // Folder moves update _chats under the lock; a chat snapshot taken before one must not undo it.
                _chats[c.Id] = _chats.TryGetValue(c.Id, out var current) && current.FolderId != c.FolderId ? c with { FolderId = current.FolderId } : c;
            }
        }

        await _db.UpsertChatsAsync(chats, _cts.Token).ConfigureAwait(false);
        ChatsUpdated?.Invoke(this, SortedChats());
    }

    private void SetState(ConnectionState state)
    {
        if (State == state)
        {
            return;
        }

        State = state;
        ConnectionChanged?.Invoke(this, state);
    }
}
