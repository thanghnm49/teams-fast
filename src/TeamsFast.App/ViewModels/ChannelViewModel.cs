using Microsoft.Extensions.Logging;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Html;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Sync;

namespace TeamsFast.App.ViewModels;

/// <summary>An open channel: root posts in chronological order, each with a link to its thread (opened in the side pane).</summary>
public sealed partial class ChannelViewModel : MessageStreamViewModel
{
    private const int InitialPage = 60;
    private readonly ChannelService _service;
    private IReadOnlyList<ChatMember> _members = [];
    private bool _historyChecked;

    public ChannelViewModel(TeamInfo team, ChannelInfo channel, ChannelService service, ILogger logger)
        : base(service.Me.UserId, logger)
    {
        Team = team;
        Channel = channel;
        _service = service;
        Title = channel.DisplayName;
        Subtitle = string.IsNullOrWhiteSpace(channel.Description) ? team.DisplayName : $"{team.DisplayName} · {channel.Description}";
    }

    public TeamInfo Team { get; }

    public ChannelInfo Channel { get; }

    public override string Key => ConversationKey.ChannelPosts(Team.Id, Channel.Id);

    public override string ComposerPlaceholder => $"Start a new post in {Channel.DisplayName} — @ to mention, Shift+Enter for a new line";

    public override bool ShowsThreadLinks => true;

    public override bool SupportsSubject => true;

    protected override IReadOnlyList<ChatMember> MentionMembers => _members;

    protected override string? WebUrl => Channel.WebUrl;

    protected override string DeleteConfirmText => "Delete this post for everyone in the channel?";

    public async Task LoadAsync()
    {
        try
        {
            await ReplaceAllAsync(await _service.LoadCachedPostsAsync(Team.Id, Channel.Id, InitialPage));
            RequestScrollToEnd();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            Logger.LogWarning("Failed to read cached posts: {Kind}", ex.GetType().Name);
        }

        await _service.SetActiveChannelAsync(Team.Id, Channel.Id);
        _ = LoadMembersAsync();
    }

    public override PreparedMessages? Prepare(MessagesUpdate update) => base.Prepare(update) ?? Thread?.Prepare(update);

    public override void Apply(MessagesUpdate update, PreparedMessages? prepared = null)
    {
        base.Apply(update, prepared);
        Thread?.Apply(update, prepared);
        if (update.ChatId == Key && !_historyChecked)
        {
            _historyChecked = true;
            _ = CheckHistoryAsync();
        }
    }

    public override void BeginReply(MessageViewModel message) => OpenThread(message);

    public override void OpenThread(MessageViewModel message)
    {
        if (message.Model.IsLocal)
        {
            return;
        }

        if (Thread is ThreadViewModel open && open.RootId == message.Id)
        {
            open.FocusComposer();
            return;
        }

        var thread = new ThreadViewModel(Team, Channel, message.Model, _service, () => _members, Logger) { CanAttachFiles = CanAttachFiles, KnownPeopleProvider = KnownPeopleProvider };
        Thread = thread;
        _ = thread.LoadAsync();
    }

    /// <summary>Opens a thread by post id (toast activation, search), if the post is loaded or cached. Returns false otherwise.</summary>
    public async Task<bool> OpenThreadByIdAsync(string rootId)
    {
        if (FindMessage(rootId) is { } vm)
        {
            OpenThread(vm);
            return true;
        }

        if (await _service.GetCachedPostAsync(Team.Id, Channel.Id, rootId) is { } root)
        {
            var thread = new ThreadViewModel(Team, Channel, root, _service, () => _members, Logger) { KnownPeopleProvider = KnownPeopleProvider };
            Thread = thread;
            await thread.LoadAsync();
            return true;
        }

        return false;
    }

    private async Task LoadMembersAsync()
    {
        try
        {
            _members = await _service.GetMembersAsync(Team.Id, Channel.Id);
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or TaskCanceledException)
        {
            Logger.LogInformation("Channel members unavailable: {Kind}", ex.GetType().Name);
        }
    }

    private async Task CheckHistoryAsync()
    {
        try
        {
            HasMoreHistory = await _service.HasMoreHistoryAsync(Team.Id, Channel.Id);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            Logger.LogDebug("History state unavailable: {Kind}", ex.GetType().Name);
        }
    }

    protected override async Task<bool> ResolveNamesCoreAsync(IReadOnlyList<string> userIds) =>
        await _service.Names.ResolveAsync(userIds, People, CancellationToken.None);

    protected override Task<(IReadOnlyList<ChatMessageItem> Messages, bool HasMore)> LoadOlderCoreAsync(DateTimeOffset oldest) =>
        _service.LoadOlderPostsAsync(Team.Id, Channel.Id);

    protected override async Task SendCoreAsync(string text, IReadOnlyList<ComposerMention> mentions, ReplyQuote? quote,
        IReadOnlyList<OutgoingImage> images, IReadOnlyList<OutgoingFileReference> files)
    {
        var subject = string.IsNullOrWhiteSpace(ComposerSubject) ? null : ComposerSubject.Trim();
        ComposerSubject = string.Empty;
        await _service.SendPostAsync(Team.Id, Channel.Id, text, mentions, subject, images, files);
        _service.PollNow();
    }

    protected override Task<OutgoingFileReference> UploadFileCoreAsync(string name, Stream content, long length, IProgress<long> progress, CancellationToken ct) =>
        _service.UploadChannelFileAsync(Team.Id, Channel.Id, name, content, length, progress, ct);

    protected override Task EditCoreAsync(ChatMessageItem message, string text, IReadOnlyList<ComposerMention> mentions) =>
        _service.EditAsync(message, text, mentions);

    protected override Task DeleteCoreAsync(ChatMessageItem message) => _service.DeleteAsync(message);

    protected override Task ToggleReactionCoreAsync(ChatMessageItem message, string emoji) => _service.ToggleReactionAsync(message, emoji);

    protected override Task RetryCoreAsync(ChatMessageItem message) => _service.RetryAsync(message);

    protected override Task DiscardCoreAsync(ChatMessageItem message) => _service.DiscardAsync(message);
}

/// <summary>A channel thread: the root post followed by its replies, with a reply composer.</summary>
public sealed partial class ThreadViewModel : MessageStreamViewModel
{
    private readonly ChannelService _service;
    private readonly Func<IReadOnlyList<ChatMember>> _members;
    private readonly string _postsKey;

    public ThreadViewModel(TeamInfo team, ChannelInfo channel, ChatMessageItem root, ChannelService service, Func<IReadOnlyList<ChatMember>> members, ILogger logger)
        : base(service.Me.UserId, logger)
    {
        Team = team;
        Channel = channel;
        Root = root;
        _service = service;
        _members = members;
        _postsKey = ConversationKey.ChannelPosts(team.Id, channel.Id);
        HasMoreHistory = false;
        Title = "Thread";
        Subtitle = root.Subject ?? (root.FromDisplayName is { } n ? "Started by " + n : channel.DisplayName);
    }

    public TeamInfo Team { get; }

    public ChannelInfo Channel { get; }

    public ChatMessageItem Root { get; private set; }

    public string RootId => Root.Id;

    public override string Key => ConversationKey.Thread(Team.Id, Channel.Id, Root.Id);

    public override string ComposerPlaceholder => "Reply — @ to mention, Shift+Enter for a new line";

    public override bool IsThread => true;

    protected override IReadOnlyList<ChatMember> MentionMembers => _members();

    protected override string? WebUrl => Channel.WebUrl;

    public async Task LoadAsync()
    {
        try
        {
            var (replies, hasMore) = await _service.LoadCachedThreadAsync(Team.Id, Channel.Id, Root.Id);
            HasMoreHistory = hasMore;
            await ReplaceAllAsync(replies.Prepend(Root));
            RequestScrollToEnd();
            RequestComposerFocus();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            Logger.LogWarning("Failed to read cached replies: {Kind}", ex.GetType().Name);
        }

        try
        {
            await _service.RefreshThreadAsync(Team.Id, Channel.Id, Root.Id);
            await UpdateHasMoreAsync();
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or TaskCanceledException)
        {
            ErrorText = ex is AuthenticationRequiredException
                ? "Sign in again to load replies."
                : "Couldn't load all replies. Showing what is cached.";
        }
    }

    public void FocusComposer() => RequestComposerFocus();

    /// <summary>The root post is never trimmed away.</summary>
    protected override int PinnedHeadCount => Messages.Count > 0 && Messages[0].Id == Root.Id ? 1 : 0;

    /// <summary>Creation time of the oldest reply on screen (the root post is older than all of them and does not count).</summary>
    private DateTimeOffset? OldestReplyShown => Messages.FirstOrDefault(m => m.Id != Root.Id)?.CreatedAt;

    private async Task UpdateHasMoreAsync()
    {
        if (OldestReplyShown is not { } oldest)
        {
            return;
        }

        var (older, _) = await _service.LoadOlderRepliesAsync(Team.Id, Channel.Id, Root.Id, oldest, 1);
        HasMoreHistory = older.Count > 0;
    }

    /// <summary>Accepts reply updates for this thread and updates of the root post (edits, reactions, deletion).</summary>
    public override void Apply(MessagesUpdate update, PreparedMessages? prepared = null)
    {
        if (update.ChatId == _postsKey)
        {
            if (TryDefer(update, prepared))
            {
                return;
            }

            if (update.Upserted.FirstOrDefault(m => m.Id == Root.Id) is { } root)
            {
                Root = root;
                UpsertMessage(root, prepared);
            }

            return;
        }

        if (update.ChatId == Key && HasMoreHistory && OldestReplyShown is { } oldest)
        {
            // The reply refresh publishes every reply it fetched; the ones older than the page on screen stay in the cache until the user scrolls up.
            var shown = update.Upserted.Where(m => m.CreatedAt >= oldest || FindMessage(m.Id) is not null).ToList();
            if (shown.Count != update.Upserted.Count)
            {
                update = update with { Upserted = shown };
            }
        }

        base.Apply(update, prepared);
    }

    protected override async Task<bool> ResolveNamesCoreAsync(IReadOnlyList<string> userIds) =>
        await _service.Names.ResolveAsync(userIds, People, CancellationToken.None);

    protected override async Task<(IReadOnlyList<ChatMessageItem> Messages, bool HasMore)> LoadOlderCoreAsync(DateTimeOffset oldest)
    {
        var (older, hasMore) = await _service.LoadOlderRepliesAsync(Team.Id, Channel.Id, Root.Id, OldestReplyShown ?? oldest);
        return (older, hasMore);
    }

    protected override async Task SendCoreAsync(string text, IReadOnlyList<ComposerMention> mentions, ReplyQuote? quote,
        IReadOnlyList<OutgoingImage> images, IReadOnlyList<OutgoingFileReference> files)
    {
        await _service.SendReplyAsync(Team.Id, Channel.Id, Root.Id, text, mentions, quote, images, files);
        _service.PollNow();
    }

    protected override Task<OutgoingFileReference> UploadFileCoreAsync(string name, Stream content, long length, IProgress<long> progress, CancellationToken ct) =>
        _service.UploadChannelFileAsync(Team.Id, Channel.Id, name, content, length, progress, ct);

    protected override Task EditCoreAsync(ChatMessageItem message, string text, IReadOnlyList<ComposerMention> mentions) =>
        _service.EditAsync(message, text, mentions);

    protected override Task DeleteCoreAsync(ChatMessageItem message) => _service.DeleteAsync(message);

    protected override Task ToggleReactionCoreAsync(ChatMessageItem message, string emoji) => _service.ToggleReactionAsync(message, emoji);

    protected override Task RetryCoreAsync(ChatMessageItem message) => _service.RetryAsync(message);

    protected override Task DiscardCoreAsync(ChatMessageItem message) => _service.DiscardAsync(message);
}
