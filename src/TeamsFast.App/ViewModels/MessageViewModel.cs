using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TeamsFast.Core.Html;
using TeamsFast.Core.Models;

namespace TeamsFast.App.ViewModels;

public interface IMessageActions
{
    Task ReactAsync(MessageViewModel message, string emoji);

    void BeginReply(MessageViewModel message);

    void BeginEdit(MessageViewModel message);

    Task DeleteAsync(MessageViewModel message);

    Task RetryAsync(MessageViewModel message);

    Task DiscardAsync(MessageViewModel message);

    /// <summary>Channel posts: opens the post's thread.</summary>
    void OpenThread(MessageViewModel message);
}

public sealed record ReactionGroup(string Emoji, int Count, bool IsMine, string Tooltip);

public sealed partial class MessageViewModel : ObservableObject
{
    public static readonly IReadOnlyList<string> QuickReactions = ["👍", "❤️", "😆", "😮", "😢", "😡"];

    private readonly IMessageActions _actions;
    private readonly string? _myUserId;
    private readonly bool _isChannelPost;

    /// <param name="isChannelPost">True in a channel's post list: the post always shows its header and a thread link.</param>
    public MessageViewModel(ChatMessageItem model, string? myUserId, IMessageActions actions, bool isChannelPost = false)
    {
        _actions = actions;
        _myUserId = myUserId;
        Services.LiveObjects.Track(this, "MessageViewModel");
        _isChannelPost = isChannelPost;
        Model = model;
        Apply(model);
        UpdateLayoutFlags();
    }

    public ChatMessageItem Model { get; private set; }

    public string Id => Model.Id;

    public DateTimeOffset CreatedAt => Model.CreatedAt;

    public IReadOnlyList<string> ReactionChoices => QuickReactions;

    /// <summary>True while the hover bar's "more" popup is open, which keeps the bar visible.</summary>
    [ObservableProperty]
    public partial bool IsActionsOpen { get; set; }

    [ObservableProperty]
    public partial string SenderName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? SenderId { get; set; }

    [ObservableProperty]
    public partial bool IsMine { get; set; }

    [ObservableProperty]
    public partial string TimeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FullTimeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial MessageDocument? Document { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<MessageAttachment> Attachments { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<ReactionGroup> Reactions { get; set; } = [];

    [ObservableProperty]
    public partial bool IsEdited { get; set; }

    [ObservableProperty]
    public partial bool IsDeleted { get; set; }

    [ObservableProperty]
    public partial bool IsPending { get; set; }

    [ObservableProperty]
    public partial bool IsFailed { get; set; }

    [ObservableProperty]
    public partial bool IsSystem { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial bool ShowHeader { get; set; } = true;

    [ObservableProperty]
    public partial bool ShowDateSeparator { get; set; }

    [ObservableProperty]
    public partial string DateText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string PlainText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? Subject { get; set; }

    /// <summary>Channel posts: show the "Reply" / "N replies" thread link.</summary>
    [ObservableProperty]
    public partial bool ShowThreadLink { get; set; }

    [ObservableProperty]
    public partial string ThreadSummaryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasReplies { get; set; }

    /// <summary>Channel root posts keep the card layout; chat messages and thread replies use bubbles.</summary>
    public bool IsChannelPost => _isChannelPost;

    // Layout flags for the message template. Precomputed here so a recycled row re-evaluates a few plain bindings
    // instead of many MultiDataTriggers (keeps per-row layout cost close to the pre-bubble template).

    /// <summary>My chat message or thread reply: right-aligned accent bubble without avatar or name.</summary>
    [ObservableProperty]
    public partial bool IsMineBubble { get; private set; }

    /// <summary>Avatar column: others' first message of a group, and every channel post.</summary>
    [ObservableProperty]
    public partial bool ShowAvatar { get; private set; }

    /// <summary>Name/time line above the bubble.</summary>
    [ObservableProperty]
    public partial bool ShowHeaderLine { get; private set; }

    /// <summary>Sender name in the header line (hidden on my bubbles).</summary>
    [ObservableProperty]
    public partial bool ShowSenderName { get; private set; }

    /// <summary>"You" tag on my channel posts.</summary>
    [ObservableProperty]
    public partial bool ShowYouTag { get; private set; }

    partial void OnIsMineChanged(bool value) => UpdateLayoutFlags();

    partial void OnIsSystemChanged(bool value) => UpdateLayoutFlags();

    partial void OnShowHeaderChanged(bool value) => UpdateLayoutFlags();

    private void UpdateLayoutFlags()
    {
        IsMineBubble = IsMine && !_isChannelPost;
        ShowAvatar = _isChannelPost || (ShowHeader && !IsMine && !IsSystem);
        ShowHeaderLine = ShowHeader && !IsSystem;
        ShowSenderName = !IsMine || _isChannelPost;
        ShowYouTag = IsMine && _isChannelPost;
    }

    /// <summary>What Narrator reads for the row: sender, time, text and state.</summary>
    public string AccessibleText
    {
        get
        {
            var who = IsMine ? "You" : SenderName;
            var text = IsDeleted ? "Message deleted" : PlainText;
            var parts = new List<string>(6) { who, FullTimeText };
            if (!string.IsNullOrEmpty(Subject))
            {
                parts.Add(Subject);
            }

            parts.Add(string.IsNullOrWhiteSpace(text) && Attachments.Count > 0 ? "Attachment" : text);
            if (IsEdited)
            {
                parts.Add("edited");
            }

            if (Reactions.Count > 0)
            {
                parts.Add(string.Join(" ", Reactions.Select(r => r.Emoji + " " + r.Count.ToString(CultureInfo.CurrentCulture))));
            }

            if (IsFailed)
            {
                parts.Add("not sent");
            }

            return string.Join(", ", parts);
        }
    }

    public bool CanEdit => IsMine && !IsDeleted && !IsSystem && !Model.IsLocal;

    public bool CanReact => !IsDeleted && !IsSystem && !Model.IsLocal;

    public void Update(ChatMessageItem model)
    {
        Model = model;
        Apply(model);
        OnPropertyChanged(nameof(AccessibleText));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(CanReact));
    }

    /// <summary>Discord-style grouping: consecutive messages from the same sender within 7 minutes share one header.</summary>
    public void UpdateGrouping(MessageViewModel? previous)
    {
        var local = CreatedAt.ToLocalTime();
        ShowDateSeparator = previous is null || previous.CreatedAt.ToLocalTime().Date != local.Date;
        DateText = local.Date == DateTime.Today ? "Today"
            : local.Date == DateTime.Today.AddDays(-1) ? "Yesterday"
            : local.ToString("D", CultureInfo.CurrentCulture);
        ShowHeader = ShowDateSeparator
            || _isChannelPost
            || previous is null
            || previous.IsSystem || IsSystem
            || !string.Equals(previous.SenderId, SenderId, StringComparison.OrdinalIgnoreCase)
            || (CreatedAt - previous.CreatedAt) > TimeSpan.FromMinutes(7);
    }

    [RelayCommand]
    private Task React(string emoji) => _actions.ReactAsync(this, emoji);

    [RelayCommand]
    private void Reply() => _actions.BeginReply(this);

    [RelayCommand]
    private void Edit() => _actions.BeginEdit(this);

    [RelayCommand]
    private Task Delete() => _actions.DeleteAsync(this);

    [RelayCommand]
    private void OpenThread() => _actions.OpenThread(this);

    [RelayCommand]
    private Task Retry() => _actions.RetryAsync(this);

    [RelayCommand]
    private Task Discard() => _actions.DiscardAsync(this);

    [RelayCommand]
    private void Copy()
    {
        try
        {
            Clipboard.SetText(PlainText);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Clipboard locked by another process; ignore.
        }
    }

    private void Apply(ChatMessageItem m)
    {
        SenderId = m.FromUserId;
        SenderName = m.FromDisplayName ?? (m.Kind == MessageKind.SystemEvent ? "System" : "Unknown sender");
        IsMine = string.Equals(m.FromUserId, _myUserId, StringComparison.OrdinalIgnoreCase);
        var local = m.CreatedAt.ToLocalTime();
        TimeText = local.ToString("t", CultureInfo.CurrentCulture);
        FullTimeText = local.ToString("F", CultureInfo.CurrentCulture);
        IsDeleted = m.IsDeleted;
        IsEdited = m.LastEditedAt is not null && !m.IsDeleted;
        IsPending = m.State == MessageState.Pending;
        IsFailed = m.State == MessageState.Failed;
        ErrorMessage = m.ErrorMessage;
        IsSystem = m.Kind == MessageKind.SystemEvent;
        Subject = m.IsDeleted ? null : m.Subject;
        ShowThreadLink = _isChannelPost && !m.IsLocal && !IsSystem;
        HasReplies = m.ReplyCount > 0;
        ThreadSummaryText = ThreadSummary(m);

        if (m.IsDeleted)
        {
            Document = MessageSanitizer.FromPlainText("This message has been deleted.");
            Attachments = [];
            PlainText = string.Empty;
        }
        else if (IsSystem)
        {
            Document = MessageSanitizer.FromPlainText(SystemText(m));
            Attachments = [];
            PlainText = Document.ToPlainText();
        }
        else
        {
            Document = MessageSanitizer.Sanitize(m.BodyContent, m.BodyContentType);
            Attachments = m.Attachments;
            PlainText = Document.ToPlainText();
        }

        Reactions = m.Reactions
            .GroupBy(r => r.ReactionType)
            .Select(g => new ReactionGroup(
                g.Key,
                g.Count(),
                g.Any(r => string.Equals(r.UserId, _myUserId, StringComparison.OrdinalIgnoreCase)),
                string.Join(", ", g.Select(r => r.DisplayName ?? (string.Equals(r.UserId, _myUserId, StringComparison.OrdinalIgnoreCase) ? "You" : "Someone")))))
            .ToList();
    }

    private static string ThreadSummary(ChatMessageItem m)
    {
        if (m.ReplyCount == 0)
        {
            return "Reply";
        }

        var count = m.ReplyCount.ToString(CultureInfo.CurrentCulture) + (m.HasMoreReplies ? "+" : string.Empty);
        var text = count + (m.ReplyCount == 1 && !m.HasMoreReplies ? " reply" : " replies");
        if (m.LastReplyAt is { } last)
        {
            var local = last.ToLocalTime();
            text += " · last " + (local.Date == DateTime.Today
                ? local.ToString("t", CultureInfo.CurrentCulture)
                : local.ToString("d", CultureInfo.CurrentCulture));
        }

        return text;
    }

    private static string SystemText(ChatMessageItem m)
    {
        // systemEventMessage bodies are usually empty in Graph; eventDetail is not modelled yet.
        var text = MessageSanitizer.ToPlainText(m.BodyContent, m.BodyContentType);
        return string.IsNullOrWhiteSpace(text) ? "Chat event (members or settings changed)" : text;
    }
}
