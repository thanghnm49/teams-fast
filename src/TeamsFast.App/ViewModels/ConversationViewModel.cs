using Microsoft.Extensions.Logging;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Html;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Sync;

namespace TeamsFast.App.ViewModels;

/// <summary>One open chat (1:1, group or meeting chat).</summary>
public sealed partial class ConversationViewModel : MessageStreamViewModel
{
    private const int InitialPage = 60;
    private readonly SyncEngine _sync;

    public ConversationViewModel(ChatSummary chat, SyncEngine sync, ILogger logger)
        : base(sync.Me.UserId, logger)
    {
        Chat = chat;
        _sync = sync;
        UpdateChat(chat);
    }

    public ChatSummary Chat { get; private set; }

    public string ChatId => Chat.Id;

    public override string Key => Chat.Id;

    public string? PeerUserId { get; private set; }

    protected override IReadOnlyList<ChatMember> MentionMembers => Chat.Members;

    protected override string? WebUrl => Chat.WebUrl;

    public void UpdateChat(ChatSummary chat)
    {
        Chat = chat;
        Title = chat.DisplayTitle(_sync.Me.UserId);
        Subtitle = chat.Kind switch
        {
            ChatKind.OneOnOne => chat.Peer(_sync.Me.UserId)?.Email ?? string.Empty,
            ChatKind.Meeting => "Meeting chat",
            _ => $"{chat.Members.Count} members",
        };
        JoinUrl = chat.MeetingJoinUrl;
        PeerUserId = chat.Peer(_sync.Me.UserId)?.UserId;
    }

    public async Task LoadAsync()
    {
        try
        {
            ReplaceAll(await _sync.LoadCachedMessagesAsync(Chat.Id, InitialPage));
            RequestScrollToEnd();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            Logger.LogWarning("Failed to read cached messages: {Kind}", ex.GetType().Name);
        }

        await _sync.SetActiveChatAsync(Chat.Id);
        await MarkReadAsync();
    }

    public async Task MarkReadAsync()
    {
        try
        {
            await _sync.MarkReadAsync(Chat.Id);
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException)
        {
            Logger.LogDebug("markChatReadForUser failed: {Kind}", ex.GetType().Name);
        }
    }

    protected override Task<(IReadOnlyList<ChatMessageItem> Messages, bool HasMore)> LoadOlderCoreAsync(DateTimeOffset oldest) =>
        _sync.LoadOlderAsync(Chat.Id, oldest);

    protected override Task SendCoreAsync(string text, IReadOnlyList<ComposerMention> mentions, ReplyQuote? quote,
        IReadOnlyList<OutgoingImage> images, IReadOnlyList<OutgoingFileReference> files) =>
        _sync.SendAsync(Chat.Id, text, mentions, quote, images, files);

    protected override Task<OutgoingFileReference> UploadFileCoreAsync(string name, Stream content, long length, IProgress<long> progress, CancellationToken ct) =>
        _sync.UploadChatFileAsync(Chat.Id, name, content, length, progress, ct);

    protected override Task EditCoreAsync(ChatMessageItem message, string text, IReadOnlyList<ComposerMention> mentions) =>
        _sync.EditAsync(message, text, mentions);

    protected override Task DeleteCoreAsync(ChatMessageItem message) => _sync.DeleteAsync(message);

    protected override Task ToggleReactionCoreAsync(ChatMessageItem message, string emoji) => _sync.ToggleReactionAsync(message, emoji);

    protected override Task RetryCoreAsync(ChatMessageItem message) => _sync.RetrySendAsync(message);

    protected override Task DiscardCoreAsync(ChatMessageItem message) => _sync.DiscardLocalAsync(message);
}
