using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using TeamsFast.Core.Models;

namespace TeamsFast.App.ViewModels;

public sealed partial class ChatListItemViewModel : SidebarItemViewModel
{
    public ChatListItemViewModel(ChatSummary chat, string? myUserId)
    {
        Id = chat.Id;
        Model = chat;
        Update(chat, myUserId);
    }

    public string Id { get; }

    public ChatSummary Model { get; private set; }

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Preview { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string TimeText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsUnread { get; set; }

    [ObservableProperty]
    public partial bool IsFavorite { get; set; }

    [ObservableProperty]
    public partial bool IsHidden { get; set; }

    [ObservableProperty]
    public partial string? AvatarUserId { get; set; }

    [ObservableProperty]
    public partial string? AvatarName { get; set; }

    [ObservableProperty]
    public partial string? Availability { get; set; }

    [ObservableProperty]
    public partial bool IsGroup { get; set; }

    [ObservableProperty]
    public partial bool IsMeeting { get; set; }

    /// <summary>What Narrator reads for the row: title, unread state, time and last message.</summary>
    public string AccessibleText => string.Join(", ", new[] { Title, IsUnread ? "unread" : null, TimeText, Preview }.Where(p => !string.IsNullOrEmpty(p)));

    public void Update(ChatSummary chat, string? myUserId)
    {
        Model = chat;
        Title = chat.DisplayTitle(myUserId);
        var from = string.Equals(chat.LastMessageFromId, myUserId, StringComparison.OrdinalIgnoreCase)
            ? "You: "
            : chat.Kind != ChatKind.OneOnOne && !string.IsNullOrEmpty(chat.LastMessageFromName) ? FirstName(chat.LastMessageFromName!) + ": " : string.Empty;
        Preview = string.IsNullOrEmpty(chat.LastMessagePreview) ? string.Empty : from + chat.LastMessagePreview.ReplaceLineEndings(" ");
        TimeText = FormatRelative(chat.LastMessageAt);
        IsUnread = chat.IsUnread(myUserId);
        IsFavorite = chat.IsFavorite;
        IsHidden = chat.IsHidden;
        IsGroup = chat.Kind is ChatKind.Group;
        IsMeeting = chat.Kind is ChatKind.Meeting;
        var peer = chat.Peer(myUserId);
        AvatarUserId = peer?.UserId;
        AvatarName = peer?.DisplayName ?? Title;
        OnPropertyChanged(nameof(AccessibleText));
    }

    public bool Matches(string filter) =>
        string.IsNullOrWhiteSpace(filter)
        || CultureInfo.CurrentCulture.CompareInfo.IndexOf(Title, filter.Trim(), CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    internal static string FormatRelative(DateTimeOffset? t)
    {
        if (t is null)
        {
            return string.Empty;
        }

        var local = t.Value.ToLocalTime();
        var now = DateTimeOffset.Now;
        if (local.Date == now.Date)
        {
            return local.ToString("t", CultureInfo.CurrentCulture);
        }

        if (local.Date == now.Date.AddDays(-1))
        {
            return "Yesterday";
        }

        if ((now - local).TotalDays < 7)
        {
            return local.ToString("ddd", CultureInfo.CurrentCulture);
        }

        return local.Year == now.Year
            ? local.ToString("d MMM", CultureInfo.CurrentCulture)
            : local.ToString("d", CultureInfo.CurrentCulture);
    }

    private static string FirstName(string name)
    {
        var i = name.IndexOf(' ', StringComparison.Ordinal);
        return i > 0 ? name[..i] : name;
    }
}
