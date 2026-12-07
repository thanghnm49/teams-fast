using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using TeamsFast.App.Controls;
using TeamsFast.App.Services;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Html;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Sync;

namespace TeamsFast.App.ViewModels;

/// <summary>Why the view is asked to scroll to the end: <see cref="FromMe"/> is true when the user's own message was added (always scrolls).</summary>
public sealed class ScrollToEndEventArgs(bool fromMe) : EventArgs
{
    public static ScrollToEndEventArgs Others { get; } = new(false);

    public static ScrollToEndEventArgs Mine { get; } = new(true);

    public bool FromMe { get; } = fromMe;
}

/// <summary>
/// Shared behaviour of every message list with a composer: chats, channel posts and channel threads.
/// Owns the virtualized collection (incremental inserts, no resets), grouping, composer/reply/edit state and @mentions.
/// Subclasses supply the transport (chat sync engine or channel service).
/// </summary>
public abstract partial class MessageStreamViewModel : ObservableObject, IMessageActions
{
    private readonly Dictionary<string, MessageViewModel> _byId = new(StringComparer.Ordinal);
    private readonly List<ChatMember> _pendingMentions = [];
    private readonly HashSet<string> _lookedUpIds = new(StringComparer.OrdinalIgnoreCase);
    private int _chipsPeopleCount;
    private int _loadGeneration;
    private int _replacing;
    private readonly List<(MessagesUpdate Update, PreparedMessages? Prepared)> _deferred = [];

    protected MessageStreamViewModel(string myUserId, ILogger logger)
    {
        MyUserId = myUserId;
        Logger = logger;
        Services.LiveObjects.Track(this, "MessageStream");
    }

    /// <summary>Raised when the view should scroll to the newest message (after send / initial load).</summary>
    public event EventHandler<ScrollToEndEventArgs>? ScrollToEndRequested;

    /// <summary>More rows than this in an open conversation are trimmed (oldest first) once the user is back at the bottom.</summary>
    public const int MaxLiveMessages = 300;

    /// <summary>A trim keeps this many of the newest messages; older ones reload from the cache when the user scrolls up.</summary>
    public const int TrimToMessages = 200;

    /// <summary>Raised when the user asks to jump to the newest message even though they scrolled up.</summary>
    public event EventHandler? JumpToLatestRequested;

    /// <summary>Set by the view: the list is scrolled to the end. Trimming never happens while the user reads older messages.</summary>
    [ObservableProperty]
    public partial bool IsPinnedToBottom { get; set; } = true;

    /// <summary>Messages from other people that arrived while the list was scrolled up; shown on the jump-to-latest button.</summary>
    [ObservableProperty]
    public partial int NewBelowCount { get; set; }

    /// <summary>Names of the people in this conversation, used for reaction tooltips.</summary>
    public PeopleDirectory People { get; } = new();

    /// <summary>People known from other chats (set by the shell); a source of names for reactions.</summary>
    public Func<IReadOnlyList<ChatMember>>? KnownPeopleProvider { get; init; }

    partial void OnIsPinnedToBottomChanged(bool value)
    {
        if (value)
        {
            NewBelowCount = 0;
        }

        OnPinnedChanged(value);
    }

    /// <summary>The list reached the end (true) or was scrolled away from it (false).</summary>
    protected virtual void OnPinnedChanged(bool pinned)
    {
    }

    /// <summary>Messages from other people were added to the open list.</summary>
    protected virtual void OnIncomingFromOthers()
    {
    }

    [RelayCommand]
    private void JumpToLatest()
    {
        NewBelowCount = 0;
        JumpToLatestRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised when the composer should take focus.</summary>
    public event EventHandler? FocusComposerRequested;

    /// <summary>The conversation key: chat id, or a <see cref="ConversationKey"/> for channels and threads.</summary>
    public abstract string Key { get; }

    public ObservableCollection<MessageViewModel> Messages { get; } = [];

    public virtual string ComposerPlaceholder => "Message — @ to mention, Shift+Enter for a new line";

    /// <summary>True for channel post lists: every post shows its own header and a reply/thread link.</summary>
    public virtual bool ShowsThreadLinks => false;

    public virtual bool IsThread => false;

    protected string MyUserId { get; }

    protected ILogger Logger { get; }

    protected abstract IReadOnlyList<ChatMember> MentionMembers { get; }

    protected abstract string? WebUrl { get; }

    protected virtual string DeleteConfirmText => "Delete this message for everyone in the chat?";

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Subtitle { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string ComposerText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial MessageViewModel? ReplyTarget { get; set; }

    [ObservableProperty]
    public partial MessageViewModel? EditTarget { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingOlder { get; set; }

    [ObservableProperty]
    public partial bool HasMoreHistory { get; set; } = true;

    [ObservableProperty]
    public partial string? ErrorText { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial string? JoinUrl { get; set; }

    [ObservableProperty]
    public partial string? PeerAvailability { get; set; }

    /// <summary>The open thread of a channel (shown in the side pane). Always null for chats.</summary>
    [ObservableProperty]
    public partial MessageStreamViewModel? Thread { get; set; }

    public bool IsReplying => ReplyTarget is not null;

    public bool IsEditing => EditTarget is not null;

    /// <summary>Optional subject for a new channel post (Graph <c>chatMessage.subject</c>). Unused by chats and threads.</summary>
    [ObservableProperty]
    public partial string ComposerSubject { get; set; } = string.Empty;

    /// <summary>True for streams whose new messages can carry a subject (channel root posts).</summary>
    public virtual bool SupportsSubject => false;

    /// <summary>The subject box is shown for new posts only; editing never changes a subject.</summary>
    public bool ShowSubjectField => SupportsSubject && EditTarget is null;

    partial void OnEditTargetChanged(MessageViewModel? value) => OnPropertyChanged(nameof(ShowSubjectField));

    public bool CanOpenInTeams => WebUrl is not null;

    // ---------------- Attachments ----------------

    /// <summary>Images and files waiting to be sent with the next message (chips above the composer).</summary>
    public ObservableCollection<ComposerAttachmentViewModel> Attachments { get; } = [];

    /// <summary>True when files can be uploaded here (chat: Files.ReadWrite; channel: optional Files.ReadWrite.All). Images always work.</summary>
    public bool CanAttachFiles { get; init; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial bool IsSending { get; set; }

    /// <summary>Adds a validated inline image. Returns an error to show, or null.</summary>
    public string? AddImage(string name, OutgoingImage image, System.Windows.Media.ImageSource thumbnail)
    {
        if (EditTarget is not null)
        {
            return "Attachments can't be added while editing a message.";
        }

        if (Attachments.Count(a => a.IsImage) >= AttachmentPolicy.MaxImagesPerMessage)
        {
            return $"At most {AttachmentPolicy.MaxImagesPerMessage} images per message.";
        }

        Attachments.Add(ComposerAttachmentViewModel.ForImage(name, image, thumbnail));
        SendCommand.NotifyCanExecuteChanged();
        return null;
    }

    /// <summary>Adds a local file (validated: regular file, no links/devices, size limit). Returns an error to show, or null.</summary>
    public string? AddFile(string path)
    {
        if (!CanAttachFiles)
        {
            return "Files can't be attached here.";
        }

        if (EditTarget is not null)
        {
            return "Attachments can't be added while editing a message.";
        }

        if (Attachments.Count(a => !a.IsImage) >= AttachmentPolicy.MaxFilesPerMessage)
        {
            return $"At most {AttachmentPolicy.MaxFilesPerMessage} files per message.";
        }

        if (!AttachmentPolicy.TryValidateLocalFile(path, AttachmentPolicy.MaxFileBytes, out var file, out var error))
        {
            return error;
        }

        if (Attachments.Any(a => string.Equals(a.FilePath, file!.FullName, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        Attachments.Add(ComposerAttachmentViewModel.ForFile(file!));
        SendCommand.NotifyCanExecuteChanged();
        return null;
    }

    [RelayCommand]
    private void RemoveAttachment(ComposerAttachmentViewModel? item)
    {
        if (item is not null && !IsSending)
        {
            Attachments.Remove(item);
            SendCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>Uploads one file for this conversation and returns its reference attachment.</summary>
    protected virtual Task<OutgoingFileReference> UploadFileCoreAsync(string name, Stream content, long length, IProgress<long> progress, CancellationToken ct) =>
        Task.FromException<OutgoingFileReference>(new NotSupportedException("Files can't be attached here."));

    /// <summary>Uploads pending files (skipping ones already uploaded). Returns false and sets <see cref="ErrorText"/> on failure.</summary>
    private async Task<bool> UploadPendingFilesAsync()
    {
        foreach (var item in Attachments.Where(a => !a.IsImage && a.Uploaded is null).ToList())
        {
            if (!AttachmentPolicy.TryValidateLocalFile(item.FilePath, AttachmentPolicy.MaxFileBytes, out var file, out var error))
            {
                ErrorText = item.Name + ": " + error;
                return false;
            }

            item.IsUploading = true;
            item.Progress = 0;
            try
            {
                await using var stream = new FileStream(file!.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var length = stream.Length;
                var progress = new Progress<long>(sent => item.Progress = length == 0 ? 1 : (double)sent / length);
                item.Uploaded = await UploadFileCoreAsync(item.Name, stream, length, progress, CancellationToken.None);
                item.Progress = 1;
            }
            catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or IOException
                or UnauthorizedAccessException or OperationCanceledException or NotSupportedException or ArgumentException or System.Text.Json.JsonException)
            {
                Logger.LogInformation("Attachment upload failed: {Kind}", ex.GetType().Name);
                ErrorText = ex switch
                {
                    GraphServiceException { IsForbidden: true } => $"Couldn't upload {item.Name}: permission denied (files permission not granted).",
                    GraphServiceException g => $"Couldn't upload {item.Name}: {g.Message}",
                    IOException or UnauthorizedAccessException => $"Couldn't read {item.Name}.",
                    AuthenticationRequiredException => "Sign in again to upload files.",
                    _ => $"Couldn't upload {item.Name}. Check your connection and try again.",
                };
                return false;
            }
            finally
            {
                item.IsUploading = false;
            }
        }

        return true;
    }

    /// <summary>
    /// Builds the render models (sanitized document, plain text, reaction chips) of an update's messages. Safe to call from any thread;
    /// null when the update is not for this conversation. Pass the result to <see cref="Apply"/> on the UI thread.
    /// </summary>
    public virtual PreparedMessages? Prepare(MessagesUpdate update) => update.ChatId == Key ? Prepare(update.Upserted) : null;

    /// <summary>Builds renders for these messages. Safe to call from any thread.</summary>
    public PreparedMessages Prepare(IEnumerable<ChatMessageItem> items)
    {
        var list = items as IReadOnlyList<ChatMessageItem> ?? [.. items];
        LearnPeopleFromMessages(list);
        var renders = new Dictionary<string, MessageRender>(list.Count, StringComparer.Ordinal);
        foreach (var m in list)
        {
            renders[m.Id] = MessageRender.Build(m, MyUserId, People);
        }

        return new PreparedMessages(this, renders);
    }

    private Task<PreparedMessages> PrepareAsync(IReadOnlyList<ChatMessageItem> items) =>
        items.Count == 0 ? Task.FromResult(new PreparedMessages(this, new Dictionary<string, MessageRender>())) : Task.Run(() => Prepare(items));

    /// <summary>
    /// While the first load of the list is being prepared, updates are held back and replayed after it: the cache snapshot must not
    /// overwrite (or be overtaken by) a newer update that arrived in between. Returns true when the update was held.
    /// </summary>
    protected bool TryDefer(MessagesUpdate update, PreparedMessages? prepared)
    {
        if (_replacing == 0)
        {
            return false;
        }

        _deferred.Add((update, prepared));
        return true;
    }

    /// <summary>Applies an incremental update (called on the UI thread). Ignores updates for other conversations.</summary>
    public virtual void Apply(MessagesUpdate update, PreparedMessages? prepared = null)
    {
        if (update.ChatId != Key || TryDefer(update, prepared))
        {
            return;
        }

        var wasEmpty = Messages.Count == 0;
        var appendedNew = false;
        var appendedMine = false;
        var appendedOthers = false;
        foreach (var id in update.RemovedIds)
        {
            RemoveMessage(id);
        }

        LearnPeople(update.Upserted);
        foreach (var m in update.Upserted.OrderBy(m => m.CreatedAt))
        {
            if (UpsertMessage(m, prepared))
            {
                appendedNew = true;
                if (string.Equals(m.FromUserId, MyUserId, StringComparison.OrdinalIgnoreCase))
                {
                    appendedMine = true;
                }
                else
                {
                    appendedOthers = true;
                    if (!IsPinnedToBottom && !wasEmpty)
                    {
                        NewBelowCount++;
                    }
                }
            }
        }

        IsEmpty = Messages.Count == 0;
        if (appendedNew || wasEmpty)
        {
            RequestScrollToEnd(appendedMine);
        }

        if (appendedOthers)
        {
            OnIncomingFromOthers();
        }

        TrimIfPinned();
        _ = ResolveMissingNamesAsync();
    }

    /// <summary>
    /// Releases the oldest messages of a long-open conversation (history paged in by scrolling up, or hours of new messages) while
    /// the user is at the bottom. They stay in the local cache; scrolling up loads them again. Returns how many rows were released.
    /// </summary>
    public int TrimIfPinned()
    {
        if (!IsPinnedToBottom || Messages.Count <= MaxLiveMessages || EditTarget is not null)
        {
            return 0;
        }

        var head = Math.Min(PinnedHeadCount, Messages.Count);
        var drop = Messages.Count - TrimToMessages;
        for (var i = 0; i < drop; i++)
        {
            _byId.Remove(Messages[head].Id);
            Messages.RemoveAt(head);
        }

        Messages[head].UpdateGrouping(head > 0 ? Messages[head - 1] : null);
        HasMoreHistory = true;
        return drop;
    }

    /// <summary>Rows at the top that a trim never removes (a thread keeps its root post).</summary>
    protected virtual int PinnedHeadCount => 0;

    [RelayCommand]
    private async Task LoadOlder()
    {
        if (IsLoadingOlder || !HasMoreHistory)
        {
            return;
        }

        IsLoadingOlder = true;
        try
        {
            var oldest = Messages.Count > 0 ? Messages[0].CreatedAt : DateTimeOffset.UtcNow;
            var (older, hasMore) = await LoadOlderCoreAsync(oldest);
            HasMoreHistory = hasMore;
            LearnPeople(older);
            var prepared = await PrepareAsync(older);
            InsertOlderPage(older, prepared);
            IsEmpty = Messages.Count == 0;
            _ = ResolveMissingNamesAsync();
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or TaskCanceledException)
        {
            ErrorText = ex is AuthenticationRequiredException ? "Sign in again to load more history." : "Couldn't load older messages. Check your connection.";
        }
        finally
        {
            IsLoadingOlder = false;
        }
    }

    private bool CanSend() => !IsSending && (!string.IsNullOrWhiteSpace(ComposerText) || (Attachments.Count > 0 && EditTarget is null));

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task Send()
    {
        var text = ComposerText;
        if (string.IsNullOrWhiteSpace(text) && (Attachments.Count == 0 || EditTarget is not null))
        {
            return;
        }

        var mentions = ResolveMentions(text);
        ErrorText = null;
        if (EditTarget is { } edit)
        {
            ComposerText = string.Empty;
            EditTarget = null;
            OnPropertyChanged(nameof(IsEditing));
            try
            {
                await EditCoreAsync(edit.Model, text, mentions);
            }
            catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException)
            {
                ErrorText = "Couldn't edit the message: " + ex.Message;
                ComposerText = text;
            }

            return;
        }

        ReplyQuote? quote = ReplyTarget is { } r ? new ReplyQuote(r.Id, r.SenderName, r.PlainText) : null;
        IReadOnlyList<OutgoingImage> images = [];
        IReadOnlyList<OutgoingFileReference> files = [];
        if (Attachments.Count > 0)
        {
            IsSending = true;
            try
            {
                if (!await UploadPendingFilesAsync())
                {
                    return; // composer text and chips stay so the user can retry
                }
            }
            finally
            {
                IsSending = false;
            }

            images = [.. Attachments.Select(a => a.Image).OfType<OutgoingImage>()];
            files = [.. Attachments.Select(a => a.Uploaded).OfType<OutgoingFileReference>()];
            Attachments.Clear();
        }

        ComposerText = string.Empty;
        ReplyTarget = null;
        OnPropertyChanged(nameof(IsReplying));
        _pendingMentions.Clear();
        await SendCoreAsync(text, mentions, quote, images, files);
    }

    [RelayCommand]
    private void CancelComposerMode()
    {
        if (EditTarget is not null)
        {
            ComposerText = string.Empty;
        }

        ReplyTarget = null;
        EditTarget = null;
        OnPropertyChanged(nameof(IsReplying));
        OnPropertyChanged(nameof(IsEditing));
    }

    [RelayCommand]
    private void JoinMeeting()
    {
        if (JoinUrl is not null && Uri.TryCreate(JoinUrl, UriKind.Absolute, out var u))
        {
            MessageBodyView.OpenExternal(u);
        }
    }

    [RelayCommand]
    private void OpenInTeams()
    {
        if (WebUrl is not null && Uri.TryCreate(WebUrl, UriKind.Absolute, out var u))
        {
            MessageBodyView.OpenExternal(u);
        }
    }

    [RelayCommand]
    private void CloseThread() => Thread = null;

    /// <summary>Edits the user's most recent message (Up arrow in an empty composer).</summary>
    public bool EditLastOwnMessage()
    {
        var last = Messages.LastOrDefault(m => m.CanEdit);
        if (last is null)
        {
            return false;
        }

        BeginEdit(last);
        return true;
    }

    /// <summary>Registers a member picked from the @-mention popup so the send path can emit a Graph mention.</summary>
    public void AddMention(ChatMember member)
    {
        if (!_pendingMentions.Any(m => m.UserId == member.UserId))
        {
            _pendingMentions.Add(member);
        }
    }

    public IReadOnlyList<ChatMember> MentionCandidates(string query) =>
        MentionMembers
            .Where(m => m.UserId is not null && !string.Equals(m.UserId, MyUserId, StringComparison.OrdinalIgnoreCase))
            .Where(m => query.Length == 0 || m.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .Take(8)
            .ToList();

    // ---------------- IMessageActions ----------------

    public async Task ReactAsync(MessageViewModel message, string emoji)
    {
        if (!message.CanReact)
        {
            return;
        }

        try
        {
            await ToggleReactionCoreAsync(message.Model, emoji);
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException)
        {
            ErrorText = "Couldn't update the reaction: " + ex.Message;
        }
    }

    public virtual void BeginReply(MessageViewModel message)
    {
        EditTarget = null;
        ReplyTarget = message;
        OnPropertyChanged(nameof(IsReplying));
        OnPropertyChanged(nameof(IsEditing));
        RequestComposerFocus();
    }

    public void BeginEdit(MessageViewModel message)
    {
        if (!message.CanEdit)
        {
            return;
        }

        ReplyTarget = null;
        EditTarget = message;
        ComposerText = message.PlainText;
        foreach (var m in message.Model.Mentions)
        {
            var member = MentionMembers.FirstOrDefault(x => x.UserId == m.UserId);
            if (member is not null)
            {
                AddMention(member);
            }
        }

        OnPropertyChanged(nameof(IsReplying));
        OnPropertyChanged(nameof(IsEditing));
        RequestComposerFocus();
    }

    public async Task DeleteAsync(MessageViewModel message)
    {
        if (!message.CanEdit)
        {
            return;
        }

        var confirm = System.Windows.MessageBox.Show(
            DeleteConfirmText, "Delete message",
            System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Warning);
        if (confirm != System.Windows.MessageBoxResult.OK)
        {
            return;
        }

        try
        {
            await DeleteCoreAsync(message.Model);
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException)
        {
            ErrorText = "Couldn't delete the message: " + ex.Message;
        }
    }

    public Task RetryAsync(MessageViewModel message) => RetryCoreAsync(message.Model);

    public Task DiscardAsync(MessageViewModel message) => DiscardCoreAsync(message.Model);

    public virtual void OpenThread(MessageViewModel message)
    {
    }

    // ---------------- Transport ----------------

    protected abstract Task<(IReadOnlyList<ChatMessageItem> Messages, bool HasMore)> LoadOlderCoreAsync(DateTimeOffset oldest);

    protected abstract Task SendCoreAsync(string text, IReadOnlyList<ComposerMention> mentions, ReplyQuote? quote,
        IReadOnlyList<OutgoingImage> images, IReadOnlyList<OutgoingFileReference> files);

    protected abstract Task EditCoreAsync(ChatMessageItem message, string text, IReadOnlyList<ComposerMention> mentions);

    protected abstract Task DeleteCoreAsync(ChatMessageItem message);

    protected abstract Task ToggleReactionCoreAsync(ChatMessageItem message, string emoji);

    protected abstract Task RetryCoreAsync(ChatMessageItem message);

    protected abstract Task DiscardCoreAsync(ChatMessageItem message);

    // ---------------- Collection helpers ----------------

    protected void RequestComposerFocus() => FocusComposerRequested?.Invoke(this, EventArgs.Empty);

    protected void RequestScrollToEnd(bool fromMe = false) =>
        ScrollToEndRequested?.Invoke(this, fromMe ? ScrollToEndEventArgs.Mine : ScrollToEndEventArgs.Others);

    // ---------------- Reaction author names ----------------

    /// <summary>Looks up names Graph did not send (directory lookup). Returns true when it learned any. Default: none.</summary>
    protected virtual Task<bool> ResolveNamesCoreAsync(IReadOnlyList<string> userIds) => Task.FromResult(false);

    /// <summary>Remembers who sent and who reacted, so tooltips show names. Cheap: called with every update.</summary>
    private void LearnPeople(IEnumerable<ChatMessageItem> items)
    {
        People.AddRange(MentionMembers);
        LearnPeopleFromMessages(items);
    }

    /// <summary>The thread-safe part of <see cref="LearnPeople"/>: senders and reaction authors of these messages.</summary>
    private void LearnPeopleFromMessages(IEnumerable<ChatMessageItem> items)
    {
        foreach (var m in items)
        {
            People.Add(m.FromUserId, m.FromDisplayName);
            foreach (var r in m.Reactions)
            {
                People.Add(r.UserId, r.DisplayName);
            }
        }
    }

    private IReadOnlyList<string> UnresolvedReactionUsers() =>
        ReactionSummary.UnresolvedUserIds(Messages.SelectMany(m => m.Model.Reactions), MyUserId, People);

    /// <summary>Fills in reaction author names from known people first, then (once per id) from the directory. Refreshes the chips when names were learned.</summary>
    protected async Task ResolveMissingNamesAsync()
    {
        var missing = UnresolvedReactionUsers();
        if (missing.Count > 0 && KnownPeopleProvider is { } known)
        {
            People.AddRange(known());
            missing = UnresolvedReactionUsers();
        }

        RefreshChipsIfPeopleChanged();
        var toLookUp = missing.Where(_lookedUpIds.Add).ToList();
        if (toLookUp.Count == 0)
        {
            return;
        }

        try
        {
            await ResolveNamesCoreAsync(toLookUp);
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or TaskCanceledException)
        {
            Logger.LogDebug("Reaction author lookup failed: {Kind}", ex.GetType().Name);
        }

        RefreshChipsIfPeopleChanged();
    }

    private void RefreshChipsIfPeopleChanged()
    {
        if (People.Count == _chipsPeopleCount)
        {
            return;
        }

        _chipsPeopleCount = People.Count;
        foreach (var m in Messages.Where(m => m.Model.Reactions.Count > 0))
        {
            m.RefreshReactions();
        }
    }

    protected MessageViewModel? FindMessage(string id) => _byId.GetValueOrDefault(id);

    /// <summary>
    /// Replaces the list with these messages. The render models are built on the thread pool; the list is only touched afterwards, on the
    /// calling (UI) thread. A newer call supersedes an older one that has not finished, and updates that arrive meanwhile are applied after.
    /// </summary>
    protected async Task ReplaceAllAsync(IEnumerable<ChatMessageItem> items)
    {
        var generation = ++_loadGeneration;
        var list = items.ToList();
        LearnPeople(list);
        _replacing++;
        try
        {
            var prepared = await PrepareAsync(list);
            if (generation == _loadGeneration)
            {
                Messages.Clear();
                _byId.Clear();
                MessageViewModel? prev = null;
                foreach (var m in list.OrderBy(m => m.CreatedAt))
                {
                    if (_byId.ContainsKey(m.Id))
                    {
                        continue;
                    }

                    var vm = NewViewModel(m, prepared);
                    vm.UpdateGrouping(prev);
                    Messages.Add(vm);
                    _byId[m.Id] = vm;
                    prev = vm;
                }

                IsEmpty = Messages.Count == 0;
            }
        }
        finally
        {
            _replacing--;
        }

        if (_replacing == 0 && _deferred.Count > 0)
        {
            var held = _deferred.ToList();
            _deferred.Clear();
            foreach (var (update, prepared) in held)
            {
                Apply(update, prepared);
            }
        }

        _ = ResolveMissingNamesAsync();
    }

    private MessageViewModel NewViewModel(ChatMessageItem m, PreparedMessages? prepared) =>
        new(m, MyUserId, this, ShowsThreadLinks, People, prepared?.For(this, m));

    /// <summary>Inserts or updates one message in chronological position. Returns true if it was appended at the end.</summary>
    protected bool UpsertMessage(ChatMessageItem m, PreparedMessages? prepared = null)
    {
        if (_byId.TryGetValue(m.Id, out var existing))
        {
            // An older version that arrives after a newer one (two events applied out of order) must not win.
            if (m.LastModifiedAt < existing.Model.LastModifiedAt && m.State == existing.Model.State)
            {
                return false;
            }

            existing.Update(m, prepared?.For(this, m));
            return false;
        }

        var vm = NewViewModel(m, prepared);
        var index = FindInsertIndex(m.CreatedAt);
        Messages.Insert(index, vm);
        _byId[m.Id] = vm;
        RegroupAt(index);
        RegroupAt(index + 1);
        return index == Messages.Count - 1;
    }

    /// <summary>
    /// Adds a page of history above the first message: view models are built and grouped before they enter the list (no per-row regrouping
    /// of rows that are already bound), and only the old first message is regrouped afterwards. Anything that is not strictly older goes
    /// through <see cref="UpsertMessage"/>.
    /// </summary>
    private void InsertOlderPage(IEnumerable<ChatMessageItem> older, PreparedMessages? prepared)
    {
        var page = older.Where(m => !_byId.ContainsKey(m.Id)).DistinctBy(m => m.Id).OrderBy(m => m.CreatedAt).ToList();
        if (page.Count == 0)
        {
            return;
        }

        if (Messages.Count > 0 && page[^1].CreatedAt >= Messages[0].CreatedAt)
        {
            foreach (var m in page.AsEnumerable().Reverse())
            {
                UpsertMessage(m, prepared);
            }

            return;
        }

        var added = new List<MessageViewModel>(page.Count);
        using (PerfCounters.Measure("history.prepend_build"))
        {
            MessageViewModel? prev = null;
            foreach (var m in page)
            {
                var vm = NewViewModel(m, prepared);
                vm.UpdateGrouping(prev);
                added.Add(vm);
                prev = vm;
            }
        }

        using (PerfCounters.Measure("history.prepend_insert"))
        {
            for (var i = 0; i < added.Count; i++)
            {
                Messages.Insert(i, added[i]);
                _byId[page[i].Id] = added[i];
            }
        }

        if (Messages.Count > added.Count)
        {
            Messages[added.Count].UpdateGrouping(added[^1]);
        }
    }

    protected void RemoveMessage(string id)
    {
        if (_byId.Remove(id, out var vm))
        {
            var idx = Messages.IndexOf(vm);
            Messages.RemoveAt(idx);
            RegroupAt(idx);
        }
    }

    private List<ComposerMention> ResolveMentions(string text)
    {
        var result = new List<ComposerMention>();
        foreach (var member in _pendingMentions)
        {
            if (member.UserId is null)
            {
                continue;
            }

            var token = "@" + member.DisplayName;
            foreach (Match match in Regex.Matches(text, Regex.Escape(token)))
            {
                result.Add(new ComposerMention(match.Index, match.Length, member.UserId, member.DisplayName));
            }
        }

        return result;
    }

    private int FindInsertIndex(DateTimeOffset createdAt)
    {
        // Most inserts are appends (new messages) or prepends (history). A prepend is decided at once; the rest scans from the end.
        if (Messages.Count > 0 && createdAt < Messages[0].CreatedAt)
        {
            return 0;
        }

        var i = Messages.Count;
        while (i > 0 && Messages[i - 1].CreatedAt > createdAt)
        {
            i--;
        }

        return i;
    }

    private void RegroupAt(int index)
    {
        if (index >= 0 && index < Messages.Count)
        {
            Messages[index].UpdateGrouping(index > 0 ? Messages[index - 1] : null);
        }
    }
}
